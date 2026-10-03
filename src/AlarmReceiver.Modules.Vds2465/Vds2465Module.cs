using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AlarmReceiver.Core.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Modules.Vds2465;

/// <summary>
/// Empfangsmodul VdS 2465-S2 (TCP/IP). Unterstützt bedarfsgesteuerte und stehende Verbindungen,
/// jeweils unverschlüsselt (Schlüsselnummer 0) oder AES-verschlüsselt. Die Rolle (Primär-/Sekundärweg)
/// ergibt sich aus dem Empfangsport, über den die AÜE die Verbindung aufbaut.
/// </summary>
public sealed class Vds2465Module(
    IAlarmCore core,
    IOptions<Vds2465Options> options,
    ILoggerFactory loggerFactory,
    TimeProvider time) : IReceiverModule
{
    public const string ModuleId = "vds2465";

    private readonly ILogger _logger = loggerFactory.CreateLogger<Vds2465Module>();
    private readonly ILogger _sessionLogger = loggerFactory.CreateLogger<ReceiverSession>();
    private readonly ConcurrentDictionary<Guid, ReceiverSession> _sessions = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptLoops = [];
    private readonly ConcurrentDictionary<Guid, Task> _sessionTasks = new();
    private CancellationTokenSource? _cts;

    public string Id => ModuleId;
    public string DisplayName => "VdS 2465-S2 (TCP/IP)";
    public ModuleState State { get; private set; } = ModuleState.Stopped;
    public string? StatusText { get; private set; }

    public Task StartAsync(CancellationToken ct)
    {
        State = ModuleState.Starting;
        if (options.Value.EncryptedBlockLength is < 16 or > 272 || options.Value.EncryptedBlockLength % 16 != 0)
        {
            _logger.LogError("VdS 2465: EncryptedBlockLength {Value} ungültig (Vielfaches von 16, 16–272) – verwende 64", options.Value.EncryptedBlockLength);
            options.Value.EncryptedBlockLength = 64;
        }
        _cts = new CancellationTokenSource();
        var endpoints = core.GetEndpoints(ModuleId).Where(e => e.Enabled).ToList();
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
                active.Add($"{ep.BindAddress}:{ep.Port} ({(ep.Role == Core.Domain.PathRole.Primary ? "primär" : "sekundär")})");
                _logger.LogInformation("VdS 2465: Empfang auf {Address}:{Port} für {Role}", ep.BindAddress, ep.Port, ep.Role == Core.Domain.PathRole.Primary ? "Primärweg" : "Sekundärweg");
            }
            catch (Exception ex) when (ex is SocketException or FormatException)
            {
                errors.Add($"{ep.BindAddress}:{ep.Port}: {ex.Message}");
                _logger.LogError(ex, "VdS 2465: Port {Address}:{Port} konnte nicht geöffnet werden", ep.BindAddress, ep.Port);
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
            _logger.LogWarning("VdS 2465: nicht alle Verbindungen wurden rechtzeitig beendet");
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

    private async Task AcceptLoopAsync(TcpListener listener, Core.Domain.ReceiverEndpoint ep, CancellationToken ct)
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
                _logger.LogWarning(ex, "VdS 2465: Fehler beim Annehmen einer Verbindung");
                continue;
            }

            if (_sessions.Count >= options.Value.MaxConnections)
            {
                _logger.LogWarning("VdS 2465: max. Verbindungsanzahl erreicht, {Remote} abgewiesen", client.Client.RemoteEndPoint);
                client.Dispose();
                continue;
            }

            var session = new ReceiverSession(client, ep, core, options.Value, _sessionLogger, time, OnIdentified);
            _sessions[session.Id] = session;
            _logger.LogDebug("VdS 2465: Verbindung von {Remote} auf Port {Port}", session.Remote, ep.Port);
            _sessionTasks[session.Id] = Task.Run(async () =>
            {
                try { await session.RunAsync(ct); }
                finally
                {
                    _sessions.TryRemove(session.Id, out _);
                    _sessionTasks.TryRemove(session.Id, out _);
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>Eine AÜE hat je Weg nur eine Verbindung – ältere Verbindungen werden beendet.</summary>
    private void OnIdentified(ReceiverSession session)
    {
        foreach (var other in _sessions.Values)
        {
            if (other.Id != session.Id && other.Role == session.Role && other.Transmitter?.SiteId == session.Transmitter?.SiteId)
                other.Abort("Durch neue Verbindung derselben AÜE ersetzt.");
        }
    }
}

public static class Vds2465ServiceCollectionExtensions
{
    public static IServiceCollection AddVds2465Module(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        services.Configure<Vds2465Options>(configuration.GetSection(Vds2465Options.Section));
        services.AddSingleton<IReceiverModule, Vds2465Module>();
        return services;
    }
}
