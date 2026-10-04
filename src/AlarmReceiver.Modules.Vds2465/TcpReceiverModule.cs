using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Modules.Vds2465;

/// <summary>Sitzung einer TCP-Verbindung zu einer ÜE.</summary>
public interface ITcpReceiverSession
{
    Guid Id { get; }
    PathRole Role { get; }
    TransmitterConfig? Transmitter { get; }
    string Remote { get; }
    ModuleConnection Snapshot();
    Task RunAsync(CancellationToken stoppingToken);
    void Abort(string reason);
}

/// <summary>
/// Gemeinsame Grundlage der TCP-Empfangsmodule: öffnet die konfigurierten Empfangsports, nimmt Verbindungen an
/// und verwaltet die Sitzungen. Die Rolle (Primär-/Sekundärweg) ergibt sich aus dem Empfangsport.
/// </summary>
public abstract class TcpReceiverModule(IAlarmCore core, ILogger logger, int maxConnections) : IReceiverModule
{
    private readonly ConcurrentDictionary<Guid, ITcpReceiverSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, Task> _sessionTasks = new();
    private readonly ConcurrentDictionary<Guid, ITcpReceiverSession> _identified = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptLoops = [];
    private CancellationTokenSource? _cts;

    protected IAlarmCore Core { get; } = core;

    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public ModuleState State { get; private set; } = ModuleState.Stopped;
    public string? StatusText { get; private set; }

    /// <summary>Erzeugt die Protokollsitzung für eine angenommene Verbindung.</summary>
    protected abstract ITcpReceiverSession CreateSession(TcpClient client, ReceiverEndpoint endpoint, Action<ITcpReceiverSession> onIdentified);

    /// <summary>Prüft bzw. korrigiert Moduloptionen vor dem Start.</summary>
    protected virtual void ValidateOptions() { }

    public Task StartAsync(CancellationToken ct)
    {
        State = ModuleState.Starting;
        ValidateOptions();
        _cts = new CancellationTokenSource();
        var endpoints = Core.GetEndpoints(Id).Where(e => e.Enabled).ToList();
        var errors = new List<string>();
        var active = new List<string>();

        foreach (var ep in endpoints)
        {
            try
            {
                var address = IPAddress.Parse(ep.BindAddress);
                var listener = new TcpListener(address, ep.Port);
                if (address.Equals(IPAddress.IPv6Any)) listener.Server.DualMode = true;
                listener.Start(100);
                _listeners.Add(listener);
                _acceptLoops.Add(Task.Run(() => AcceptLoopAsync(listener, ep, _cts.Token), CancellationToken.None));
                var role = ep.Role == PathRole.Primary ? "Primärweg" : "Sekundärweg";
                active.Add($"{ep.BindAddress}:{ep.Port} ({role})");
                logger.LogInformation("{Module}: Empfang auf {Address}:{Port} für {Role}", DisplayName, ep.BindAddress, ep.Port, role);
            }
            catch (Exception ex) when (ex is SocketException or FormatException)
            {
                errors.Add($"{ep.BindAddress}:{ep.Port}: {ex.Message}");
                logger.LogError(ex, "{Module}: Port {Address}:{Port} konnte nicht geöffnet werden", DisplayName, ep.BindAddress, ep.Port);
            }
        }

        if (endpoints.Count == 0)
        {
            State = ModuleState.Running;
            StatusText = "Keine Empfangsports konfiguriert.";
        }
        else if (active.Count == 0)
        {
            State = ModuleState.Faulted;
            StatusText = string.Join("; ", errors);
        }
        else
        {
            State = errors.Count == 0 ? ModuleState.Running : ModuleState.Faulted;
            StatusText = "Empfang auf " + string.Join(", ", active) + (errors.Count > 0 ? " – Fehler: " + string.Join("; ", errors) : "");
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        foreach (var l in _listeners) l.Stop();
        try
        {
            await Task.WhenAll(_acceptLoops.Concat(_sessionTasks.Values)).WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("{Module}: nicht alle Verbindungen wurden rechtzeitig beendet", DisplayName);
        }
        _listeners.Clear();
        _acceptLoops.Clear();
        _cts.Dispose();
        _cts = null;
        State = ModuleState.Stopped;
        StatusText = null;
    }

    public IReadOnlyList<ModuleConnection> GetConnections() =>
        _sessions.Values.Select(s => s.Snapshot()).OrderBy(c => c.SiteName).ThenBy(c => c.Role).ToList();

    private async Task AcceptLoopAsync(TcpListener listener, ReceiverEndpoint ep, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                logger.LogWarning(ex, "{Module}: Fehler beim Annehmen einer Verbindung", DisplayName);
                continue;
            }

            if (_sessions.Count >= maxConnections)
            {
                logger.LogWarning("{Module}: max. Verbindungsanzahl erreicht, {Remote} abgewiesen", DisplayName, client.Client.RemoteEndPoint);
                client.Dispose();
                continue;
            }

            var session = CreateSession(client, ep, OnIdentified);
            _sessions[session.Id] = session;
            logger.LogDebug("{Module}: Verbindung von {Remote} auf Port {Port}", DisplayName, session.Remote, ep.Port);
            _sessionTasks[session.Id] = Task.Run(async () =>
            {
                try { await session.RunAsync(ct); }
                finally
                {
                    _sessions.TryRemove(session.Id, out _);
                    _identified.TryRemove(session.Id, out _);
                    _sessionTasks.TryRemove(session.Id, out _);
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>Eine ÜE hat je Weg nur eine Verbindung – ältere Verbindungen werden beendet.</summary>
    /// <summary>Besteht für das Objekt eine angemeldete Verbindung auf dem Primärweg?</summary>
    protected bool HasPrimaryConnection(int siteId) =>
        _identified.Values.Any(s => s.Role == PathRole.Primary && s.Transmitter?.SiteId == siteId);

    private void OnIdentified(ITcpReceiverSession session)
    {
        _identified[session.Id] = session;
        foreach (var other in _sessions.Values)
        {
            if (other.Id != session.Id && other.Role == session.Role && other.Transmitter?.SiteId == session.Transmitter?.SiteId)
                other.Abort("Durch neue Verbindung derselben ÜE ersetzt.");
        }
    }
}
