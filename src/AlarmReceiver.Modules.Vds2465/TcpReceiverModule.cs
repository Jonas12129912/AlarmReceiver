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
/// Grenzen für noch nicht identifizierte Verbindungen (vor dem Aufruf von onIdentified). Schützt die
/// Verbindungsplätze vor Gegenstellen, die sich nie anmelden: eigenes, kleineres Kontingent, Begrenzung
/// je Absenderadresse und Höchstdauer bis zur Identifikation.
/// </summary>
public sealed record TcpConnectionLimits
{
    /// <summary>Max. gleichzeitige nicht identifizierte Verbindungen je Modul.</summary>
    public int MaxUnidentified { get; init; } = 250;

    /// <summary>Max. gleichzeitige nicht identifizierte Verbindungen je Absender-IP-Adresse.</summary>
    public int MaxUnidentifiedPerAddress { get; init; } = 20;

    /// <summary>Höchstdauer bis zur Identifikation; danach wird die Verbindung beendet.</summary>
    public TimeSpan UnidentifiedTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Gemeinsame Grundlage der TCP-Empfangsmodule: öffnet die konfigurierten Empfangsports, nimmt Verbindungen an
/// und verwaltet die Sitzungen. Die Rolle (Primär-/Sekundärweg) ergibt sich aus dem Empfangsport.
/// </summary>
public abstract class TcpReceiverModule(IAlarmCore core, ILogger logger, int maxConnections, TcpConnectionLimits? limits = null) : IReceiverModule
{
    private readonly ConcurrentDictionary<Guid, ITcpReceiverSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, Task> _sessionTasks = new();
    private readonly ConcurrentDictionary<Guid, ITcpReceiverSession> _identified = new();
    /// <summary>Noch nicht identifizierte Sitzungen mit Absenderadresse (Zugriff unter <see cref="_gate"/>).</summary>
    private readonly Dictionary<Guid, IPAddress> _unidentified = [];
    private readonly Lock _gate = new();
    private readonly TcpConnectionLimits _limits = limits ?? new TcpConnectionLimits();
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

            var address = RemoteAddress(client);
            ITcpReceiverSession session;
            lock (_gate)
            {
                var rejection = Admission(address);
                if (rejection is not null)
                {
                    logger.LogWarning("{Module}: {Reason}, {Remote} abgewiesen", DisplayName, rejection, client.Client.RemoteEndPoint);
                    client.Dispose();
                    continue;
                }
                session = CreateSession(client, ep, OnIdentified);
                _sessions[session.Id] = session;
                _unidentified[session.Id] = address;
            }
            logger.LogDebug("{Module}: Verbindung von {Remote} auf Port {Port}", DisplayName, session.Remote, ep.Port);

            // Erst registrieren, dann starten – sonst könnte eine sofort endende Sitzung ihren Eintrag
            // entfernen, bevor er angelegt ist.
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sessionTasks[session.Id] = Task.Run(async () =>
            {
                await start.Task;
                using var unidentifiedTimer = new CancellationTokenSource(_limits.UnidentifiedTimeout);
                using var registration = unidentifiedTimer.Token.Register(() => AbortIfUnidentified(session));
                try { await session.RunAsync(ct); }
                finally
                {
                    _sessions.TryRemove(session.Id, out _);
                    _identified.TryRemove(session.Id, out _);
                    lock (_gate) _unidentified.Remove(session.Id);
                    _sessionTasks.TryRemove(session.Id, out _);
                }
            }, CancellationToken.None);
            start.SetResult();
        }
    }

    /// <summary>Zulassungsprüfung einer neuen Verbindung (unter <see cref="_gate"/>); null = zulassen.</summary>
    private string? Admission(IPAddress address)
    {
        if (_sessions.Count >= maxConnections)
            return "max. Verbindungsanzahl erreicht";
        if (_unidentified.Count >= _limits.MaxUnidentified)
            return $"max. Anzahl nicht identifizierter Verbindungen ({_limits.MaxUnidentified}) erreicht";
        if (_unidentified.Values.Count(a => a.Equals(address)) >= _limits.MaxUnidentifiedPerAddress)
            return $"max. Anzahl nicht identifizierter Verbindungen je Adresse ({_limits.MaxUnidentifiedPerAddress}) erreicht";
        return null;
    }

    private static IPAddress RemoteAddress(TcpClient client)
    {
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private void AbortIfUnidentified(ITcpReceiverSession session)
    {
        bool pending;
        lock (_gate) pending = _unidentified.ContainsKey(session.Id);
        if (!pending) return;
        logger.LogWarning("{Module}: {Remote} hat sich nicht innerhalb von {Seconds:0} s identifiziert – Verbindung beendet",
            DisplayName, session.Remote, _limits.UnidentifiedTimeout.TotalSeconds);
        session.Abort($"Keine Identifikation innerhalb von {_limits.UnidentifiedTimeout.TotalSeconds:0} s.");
    }

    /// <summary>Besteht für das Objekt eine angemeldete Verbindung auf dem Primärweg?</summary>
    protected bool HasPrimaryConnection(int siteId) =>
        _identified.Values.Any(s => s.Role == PathRole.Primary && s.Transmitter?.SiteId == siteId);

    /// <summary>
    /// Die Sitzung hat sich identifiziert: aus dem Kontingent der nicht identifizierten Verbindungen nehmen.
    /// Eine ÜE hat je Weg nur eine Verbindung – ältere Verbindungen werden beendet.
    /// </summary>
    private void OnIdentified(ITcpReceiverSession session)
    {
        _identified[session.Id] = session;
        lock (_gate) _unidentified.Remove(session.Id);
        foreach (var other in _sessions.Values)
        {
            if (other.Id != session.Id && other.Role == session.Role && other.Transmitter?.SiteId == session.Transmitter?.SiteId)
                other.Abort("Durch neue Verbindung derselben ÜE ersetzt.");
        }
    }
}
