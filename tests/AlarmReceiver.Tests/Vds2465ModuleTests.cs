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

    private void AddTransmitter(string ident, ConnectionMode primary, bool encrypted, ConnectionMode? secondary = null, int pollSeconds = 1)
    {
        var paths = new List<PathConfig>
        {
            new(PathRole.Primary, primary, true, encrypted, encrypted ? 100 : null, encrypted ? Key : null, pollSeconds, Math.Max(3, pollSeconds * 3)),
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
    public async Task Same_key_number_on_several_sites_is_resolved_by_the_matching_key()
    {
        var otherKey = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        PathConfig Path(byte[] key) => new(PathRole.Primary, ConnectionMode.Standing, true, true, 1, key, 1, 3);
        _core.Transmitters.Add(new TransmitterConfig(1, "Objekt A", "1000", true, [Path(otherKey)]));
        _core.Transmitters.Add(new TransmitterConfig(2, "Objekt B", "2000", true, [Path(Key)]));

        await using var ate = new TransmitterSimulator("2000", 1, Key);
        await ate.ConnectAsync("127.0.0.1", _primaryPort);
        var test = await ate.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(test, r => r.Type == RecordType.TestAcknowledge);
        Assert.Contains(_core.Reports, r => r.Kind == ConnectionReportKind.Established && r.SiteId == 2);
        Assert.All(_core.Messages, m => Assert.Equal(2, m.SiteId));
    }

    [Fact]
    public async Task Manufacturer_record_is_reported_as_device_info_once_per_connection()
    {
        AddTransmitter("4711", ConnectionMode.Standing, encrypted: true);
        await using var ate = new TransmitterSimulator("4711", 100, Key);
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        var manufacturer = new VdsRecord(RecordType.Manufacturer, System.Text.Encoding.Latin1.GetBytes("NOVAR DS6750 ADS66.01.0V09.11"));
        await ate.SendRecordsAsync([manufacturer, new VdsRecord(RecordType.TestMessage, [])]).WaitAsync(TimeSpan.FromSeconds(5));
        await ate.SendRecordsAsync([manufacturer, new VdsRecord(RecordType.TestMessage, [])]).WaitAsync(TimeSpan.FromSeconds(5));

        var info = Assert.Single(_core.DeviceInfos);
        Assert.Equal((1, "NOVAR DS6750 ADS66.01.0V09.11", (int?)null), info);
    }

    [Fact]
    public void Generated_s2_keys_are_random_and_not_weak()
    {
        var keys = Enumerable.Range(0, 20).Select(_ => AlarmReceiver.Core.Services.SiteAdminService.GenerateS2Key()).ToList();
        Assert.All(keys, k => Assert.Matches("^[0-9A-F]{32}$", k));
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.NotNull(AlarmReceiver.Core.Services.SiteAdminService.WeakKeyReason(new byte[16]));
        Assert.NotNull(AlarmReceiver.Core.Services.SiteAdminService.WeakKeyReason(Convert.FromHexString("000102030405060708090A0B0C0D0E0F")));
        Assert.Null(AlarmReceiver.Core.Services.SiteAdminService.WeakKeyReason(Key));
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

    /// <summary>
    /// Telenot comXline hängt bei stehender S2-Verbindung FF an jede Datensendung und sendet danach weiter.
    /// Ein Abbau führte dazu, dass die ÜE dieselbe Meldung im Sekundentakt wiederholte.
    /// </summary>
    [Fact]
    public async Task Standing_connection_ignores_ff_of_transmitter()
    {
        AddTransmitter("777", ConnectionMode.Standing, encrypted: false);
        await using var ate = new TransmitterSimulator("777");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        var first = await ate.SendAlarmAsync(1, 0x22, endConnection: true).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(first, r => r.Type == RecordType.Acknowledge);
        Assert.DoesNotContain(first, r => r.Type == RecordType.EndOfConnection);

        var second = await ate.SendTestMessageAsync(endConnection: true).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(second, r => r.Type == RecordType.TestAcknowledge);
        Assert.False(ate.Closed);
        Assert.Equal(2, _core.Messages.Count);
        Assert.Single(_core.Reports, r => r.Kind == ConnectionReportKind.Established);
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

    [Fact]
    public async Task Lost_response_is_recovered_by_repetition()
    {
        AddTransmitter("4711", ConnectionMode.Standing, encrypted: true);
        await using var ate = new TransmitterSimulator("4711", 100, Key);
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        ate.DropNext = 1; // nächstes Polling der AE bleibt unbeantwortet → AE wiederholt nach t2
        var response = await ate.SendAlarmAsync(2, 0x21).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Contains(response, r => r.Type == RecordType.Acknowledge);
        Assert.Single(_core.Messages);
        Assert.DoesNotContain(_core.Reports, r => r.Kind == ConnectionReportKind.Timeout);
    }

    [Fact]
    public async Task Unknown_key_number_is_answered_with_FFFF()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _primaryPort);
        var stream = tcp.GetStream();

        var raw = await S2Codec.ReadRawAsync(stream, default);
        var sync = S2Codec.Decode(raw!.Value.KeyNumber, raw.Value.Block, null);
        var bogusKey = new byte[16];
        await stream.WriteAsync(S2Codec.Encode(new S2Frame(999, 42, sync.Tc + 1, Ik.SyncResponse, [0x01]), bogusKey));

        var answer = await S2Codec.ReadRawAsync(stream, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((ushort)0xFFFF, answer!.Value.KeyNumber);
        Assert.Equal(Ik.Poll, S2Codec.Decode(0, answer.Value.Block, null).Ik);
        Assert.Contains(_core.Problems, p => p.Kind == EventKind.UnknownTransmitter);
    }

    [Fact]
    public async Task Device_fault_is_not_mapped_to_a_line()
    {
        AddTransmitter("123456", ConnectionMode.OnDemand, encrypted: false);
        await using var ate = new TransmitterSimulator("123456");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        // Netzfehler: Adresserweiterung 10H, Adresse 03H, Meldungsart 32H (S1 8.2.7)
        var fault = new VdsMessage(RecordType.Message, 0, 0, 0x03, 0, 0x10, 0x32).ToRecord(RecordType.Message);
        var response = await ate.SendRecordsAsync([fault], endConnection: true).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(response, r => r.Type == RecordType.Acknowledge);
        var signal = Assert.Single(Assert.Single(_core.Messages).Signals);
        Assert.True(signal.IsDeviceMessage);
        Assert.Contains("Netzfehler", signal.Description);
    }

    [Fact]
    public async Task Unknown_record_type_and_request_for_supported_types_are_answered()
    {
        AddTransmitter("123456", ConnectionMode.Standing, encrypted: false);
        await using var ate = new TransmitterSimulator("123456");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        var unknown = await ate.SendRecordsAsync([new VdsRecord(0x99, [0x01])]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(unknown, r => r.Type == RecordType.Error && r.Data.SequenceEqual(new byte[] { 0x00, 0xFF, 0x99 }));

        var supported = await ate.SendRecordsAsync([new VdsRecord(RecordType.Request, [0x00, RecordType.SupportedTypes])])
            .WaitAsync(TimeSpan.FromSeconds(5));
        var types = Assert.Single(supported, r => r.Type == RecordType.SupportedTypes);
        Assert.Contains(RecordType.Message, types.Data);
        Assert.Contains(RecordType.IdentNumber, types.Data);
    }

    [Fact]
    public async Task On_demand_connection_is_released_by_receiver_with_FF()
    {
        AddTransmitter("123456", ConnectionMode.OnDemand, encrypted: false);
        await using var ate = new TransmitterSimulator("123456");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        await ate.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ate.Closed && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(ate.Closed, "Die AE muss die bedarfsgesteuerte Verbindung mit Satztyp FF freigeben.");
    }

    [Fact]
    public async Task Spontaneous_request_of_transmitter_is_answered_before_next_poll()
    {
        AddTransmitter("4711", ConnectionMode.Standing, encrypted: true, pollSeconds: 8);
        await using var ate = new TransmitterSimulator("4711", 100, Key);
        await ate.ConnectAsync("127.0.0.1", _primaryPort);
        await Task.Delay(500); // erstes Polling ist beantwortet, AE wartet t1 = 8 s

        var alarm = new VdsMessage(RecordType.Message, 1, 1, 9, 0, 0x01, 0x22).ToRecord(RecordType.Message);
        var started = DateTime.UtcNow;
        var response = await ate.SendSpontaneousAsync([alarm]).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(response, r => r.Type == RecordType.Acknowledge && r.Data[1] == 9);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Block_status_is_reported_as_state_sync()
    {
        AddTransmitter("123456", ConnectionMode.OnDemand, encrypted: false);
        await using var ate = new TransmitterSimulator("123456");
        await ate.ConnectAsync("127.0.0.1", _primaryPort);

        // Blockstatus ab Adresse 8: Bit 0 = 0 → Linie 8 ausgelöst, übrige Ruhe
        var block = new VdsRecord(BlockStatus.Block, [0x00, 0x08, 0x00, 0x01, 0xFE]);
        await ate.SendRecordsAsync([block, new VdsRecord(RecordType.TestMessage, [])], endConnection: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        var signals = Assert.Single(_core.Messages).Signals;
        Assert.Equal(8, signals.Count);
        Assert.All(signals, s => Assert.True(s.StatusOnly));
        Assert.True(signals.Single(s => s.LineNumber == 8).Active);
        Assert.False(signals.Single(s => s.LineNumber == 15).Active);
    }
}
