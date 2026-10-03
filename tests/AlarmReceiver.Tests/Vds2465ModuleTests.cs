using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Modules.Vds2465;
using AlarmReceiver.Modules.Vds2465.Protocol;
using AlarmReceiver.Modules.Vds2465.Simulation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Tests;

public sealed class Vds2465ModuleTests : IAsyncLifetime
{
    private static readonly byte[] Key = Convert.FromHexString("2B7E151628AED2A6ABF7158809CF4F3C");

    private readonly FakeCore _core = new();
    private Vds2465Module _module = default!;
    private int _primaryPort, _secondaryPort;

    public async Task InitializeAsync()
    {
        _primaryPort = FreePort();
        _secondaryPort = FreePort();
        _core.Endpoints.Add(new ReceiverEndpoint { ModuleId = "vds2465", BindAddress = "127.0.0.1", Port = _primaryPort, Role = PathRole.Primary });
        _core.Endpoints.Add(new ReceiverEndpoint { ModuleId = "vds2465", BindAddress = "127.0.0.1", Port = _secondaryPort, Role = PathRole.Secondary });

        _module = new Vds2465Module(_core, Options.Create(new Vds2465Options
        {
            OnDemandPollMilliseconds = 50, ResponseTimeoutSeconds = 1, Retries = 1, SyncTimeoutSeconds = 2,
        }), NullLoggerFactory.Instance, TimeProvider.System);
        await _module.StartAsync(default);
        Assert.Equal(ModuleState.Running, _module.State);
    }

    public async Task DisposeAsync() => await _module.StopAsync(default);

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private void AddTransmitter(string ident, ConnectionMode primary, bool encrypted, ConnectionMode? secondary = null)
    {
        var paths = new List<PathConfig>
        {
            new(PathRole.Primary, primary, true, encrypted, encrypted ? 100 : null, encrypted ? Key : null, 1, 3),
        };
        if (secondary is { } s) paths.Add(new PathConfig(PathRole.Secondary, s, true, false, null, null, 1, 3));
        _core.Transmitters.Add(new TransmitterConfig(1, "Testobjekt", ident, true, paths));
    }

    [Fact]
    public async Task On_demand_unencrypted_alarm_is_acknowledged_and_submitted()
    {
        AddTransmitter("123456", ConnectionMode.OnDemand, encrypted: false);
        await using var ate = new TransmitterSimulator("123456");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        var response = await ate.SendAlarmAsync(7, 0x22, "Einbruch Halle", endConnection: true).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(response, r => r.Type == RecordType.Acknowledge && r.Data[1] == 7);
        Assert.Contains(response, r => r.Type == RecordType.EndOfConnection);
        var msg = Assert.Single(_core.Messages);
        Assert.Equal(PathRole.Primary, msg.Role);
        var signal = Assert.Single(msg.Signals);
        Assert.Equal(7, signal.LineNumber);
        Assert.True(signal.Active);
        Assert.Equal("Einbruch Halle", signal.Text);
        Assert.NotNull(msg.TransmitterTimestamp);
    }

    [Fact]
    public async Task Encrypted_standing_connection_handles_test_and_arm_messages()
    {
        AddTransmitter("4711", ConnectionMode.Standing, encrypted: true);
        await using var ate = new TransmitterSimulator("4711", 100, Key);
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        var test = await ate.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(test, r => r.Type == RecordType.TestAcknowledge);
        Assert.Contains(test, r => r.Type == RecordType.DateTime);

        await ate.SendAlarmAsync(3, 0xE1).WaitAsync(TimeSpan.FromSeconds(5));
        var disarm = _core.Messages.Last().Signals.Single();
        Assert.False(disarm.Armed);

        Assert.Contains(_core.Reports, r => r.Kind == ConnectionReportKind.Established && r.Mode == ConnectionMode.Standing);
        Assert.True(_core.Messages.First().IsTestMessage);
    }

    [Fact]
    public async Task Standing_connection_reports_timeout_when_transmitter_stops_answering()
    {
        AddTransmitter("4711", ConnectionMode.Standing, encrypted: true);
        await using var ate = new TransmitterSimulator("4711", 100, Key);
        await ate.ConnectAsync("127.0.0.1", _primaryPort);
        await ate.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));

        ate.Mute = true;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !_core.Reports.Any(r => r.Kind == ConnectionReportKind.Timeout))
            await Task.Delay(100);

        Assert.Contains(_core.Reports, r => r.Kind == ConnectionReportKind.Timeout);
    }

    [Fact]
    public async Task Secondary_port_assigns_secondary_role()
    {
        AddTransmitter("555", ConnectionMode.Standing, encrypted: false, secondary: ConnectionMode.OnDemand);
        await using var ate = new TransmitterSimulator("555");
        await ate.ConnectAsync("127.0.0.1", _secondaryPort);
        await ate.SendTestMessageAsync(endConnection: true).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(PathRole.Secondary, Assert.Single(_core.Messages).Role);
    }

    [Fact]
    public async Task Unknown_transmitter_gets_negative_acknowledgement()
    {
        await using var ate = new TransmitterSimulator("999999");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);
        var response = await ate.SendAlarmAsync(1, 0x22).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(response, r => r.Type == RecordType.Error && r.Data[1] == 0x03);
        Assert.Empty(_core.Messages);
        Assert.Contains(_core.Problems, p => p.Kind == EventKind.UnknownTransmitter);
    }

    [Fact]
    public async Task Unencrypted_connection_is_rejected_when_encryption_required()
    {
        AddTransmitter("4711", ConnectionMode.Standing, encrypted: true);
        await using var ate = new TransmitterSimulator("4711");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);
        try { await ate.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { /* Verbindung wird getrennt */ }

        Assert.Empty(_core.Messages);
        Assert.Contains(_core.Problems, p => p.Message.Contains("Verschlüsselung"));
    }

    private sealed class FakeCore : IAlarmCore
    {
        public List<ReceiverEndpoint> Endpoints { get; } = [];
        public List<TransmitterConfig> Transmitters { get; } = [];
        public ConcurrentQueue<IncomingMessage> Messages { get; } = new();
        public ConcurrentQueue<ConnectionReport> Reports { get; } = new();
        public ConcurrentQueue<ModuleProblem> Problems { get; } = new();

        public IReadOnlyList<ReceiverEndpoint> GetEndpoints(string moduleId) => Endpoints;

        public TransmitterConfig? FindByIdent(string identNumber) => Transmitters.FirstOrDefault(t => t.IdentNumber == identNumber);

        public (TransmitterConfig Transmitter, PathConfig Path)? FindByKeyNumber(int keyNumber, PathRole preferredRole)
        {
            foreach (var t in Transmitters)
            foreach (var p in t.Paths)
                if (p.KeyNumber == keyNumber) return (t, p);
            return null;
        }

        public Task SubmitAsync(IncomingMessage message, CancellationToken ct) { Messages.Enqueue(message); return Task.CompletedTask; }

        public Task ReportConnectionAsync(ConnectionReport report, CancellationToken ct) { Reports.Enqueue(report); return Task.CompletedTask; }

        public Task ReportProblemAsync(ModuleProblem problem, CancellationToken ct) { Problems.Enqueue(problem); return Task.CompletedTask; }
    }
}
