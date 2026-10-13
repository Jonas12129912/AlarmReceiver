using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Modules.Vds2465;
using AlarmReceiver.Modules.Vds2465.Protocol;
using AlarmReceiver.Modules.Vds2465.Simulation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Tests;

/// <summary>
/// Robustheit der S2-Empfangsseite: Quittungen nach Trennfreigabe, lange Antworten, Schlüsselnummernwechsel,
/// Wegrolle, Zeitstempel am Bereichsrand sowie Schutz der Verbindungsplätze vor nicht identifizierten Gegenstellen.
/// </summary>
public sealed class Vds2465HardeningTests : IAsyncLifetime
{
    private static readonly byte[] Key = Convert.FromHexString("2B7E151628AED2A6ABF7158809CF4F3C");

    private readonly FakeCore _core = new();
    private readonly List<Vds2465Module> _modules = [];
    private int _primaryPort, _secondaryPort;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var m in _modules) await m.StopAsync(default);
    }

    private async Task<Vds2465Module> StartAsync(Action<Vds2465Options>? configure = null)
    {
        _primaryPort = FreePort();
        _secondaryPort = FreePort();
        _core.Endpoints.Add(new ReceiverEndpoint { ModuleId = "vds2465", BindAddress = "127.0.0.1", Port = _primaryPort, Role = PathRole.Primary });
        _core.Endpoints.Add(new ReceiverEndpoint { ModuleId = "vds2465", BindAddress = "127.0.0.1", Port = _secondaryPort, Role = PathRole.Secondary });
        var options = new Vds2465Options { OnDemandPollMilliseconds = 50, ResponseTimeoutSeconds = 1, Retries = 1, SyncTimeoutSeconds = 2 };
        configure?.Invoke(options);
        var module = new Vds2465Module(_core, Options.Create(options), NullLoggerFactory.Instance, TimeProvider.System);
        await module.StartAsync(default);
        Assert.Equal(ModuleState.Running, module.State);
        _modules.Add(module);
        return module;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private void AddTransmitter(string ident, params PathConfig[] paths) =>
        _core.Transmitters.Add(new TransmitterConfig(1, "Testobjekt", ident, true, paths));

    private static PathConfig OnDemandPath(PathRole role = PathRole.Primary) =>
        new(role, ConnectionMode.OnDemand, true, false, null, null, 1, 3);

    private static PathConfig EncryptedStandingPath(PathRole role = PathRole.Primary, bool enabled = true) =>
        new(role, ConnectionMode.Standing, enabled, true, 100, Key, 1, 3);

    private static VdsRecord Ident(string ident) => new(RecordType.IdentNumber, VdsRecords.EncodeIdent(ident));

    private static VdsRecord Msg(int line) => new VdsMessage(RecordType.Message, 1, 1, line, 0, 0x01, 0x22).ToRecord(RecordType.Message);

    private static readonly VdsRecord End = new(RecordType.EndOfConnection, []);

    /// <summary>Minimale ÜE auf Telegrammebene, um beliebige (auch fehlerhafte) Abläufe nachzubilden.</summary>
    private sealed class RawTransmitter : IDisposable
    {
        private readonly TcpClient _client = new();
        private NetworkStream _stream = default!;
        public uint Tc = 5000;
        public uint PeerTc;
        public ushort LastKeyNumber;

        public static async Task<RawTransmitter> ConnectAsync(int port, ushort keyNumber = 0, byte[]? key = null, bool sync = true)
        {
            var t = new RawTransmitter();
            await t._client.ConnectAsync("127.0.0.1", port);
            t._stream = t._client.GetStream();
            if (!sync) return t;
            var request = await t.ReadAsync() ?? throw new IOException("Kein SYNC-Request");
            Assert.Equal(Ik.SyncRequest, request.Ik);
            await t.SendAsync(Ik.SyncResponse, [], keyNumber, key);
            return t;
        }

        /// <summary>Liest das nächste Telegramm; null bei Verbindungsende oder Zeitablauf.</summary>
        public async Task<S2Frame?> ReadAsync(byte[]? key = null, int timeoutMs = 3000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                var raw = await S2Codec.ReadRawAsync(_stream, cts.Token);
                if (raw is null) return null;
                LastKeyNumber = raw.Value.KeyNumber;
                var frame = S2Codec.Decode(raw.Value.KeyNumber == 0xFFFF ? (ushort)0 : raw.Value.KeyNumber, raw.Value.Block,
                    raw.Value.KeyNumber is 0 or 0xFFFF ? null : key);
                PeerTc = frame.Tc;
                return frame;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { return null; }
        }

        public Task SendAsync(Ik ik, IEnumerable<VdsRecord> records, ushort keyNumber = 0, byte[]? key = null) =>
            _stream.WriteAsync(S2Codec.Encode(new S2Frame(keyNumber, ++Tc, unchecked(PeerTc + 1), ik, VdsRecords.Build(records)), key)).AsTask();

        public void Dispose() => _client.Dispose();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && !condition()) await Task.Delay(20);
    }

    // ------------------------------------------------------------------ Befund 1 / 7

    /// <summary>
    /// Telenot comXline beantwortet unsere Trennfreigabe (FF) mit einer neuen Meldung samt FF. Die Meldung ist
    /// bereits gespeichert und muss quittiert werden – sonst wiederholt die ÜE sie (doppelte Auslösung).
    /// </summary>
    [Fact]
    public async Task Message_with_ff_after_release_is_acknowledged_and_close_reason_is_kept()
    {
        AddTransmitter("123456", OnDemandPath());
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);

        Assert.Equal(Ik.Poll, (await ue.ReadAsync())?.Ik);
        await ue.SendAsync(Ik.Data, [Msg(1), Ident("123456")]);
        var ack1 = await ue.ReadAsync();
        Assert.Contains(VdsRecords.Parse(ack1!.Payload), r => r.Type == RecordType.Acknowledge && r.Data[1] == 1);

        await ue.SendAsync(Ik.Poll, []);
        var release = await ue.ReadAsync();
        Assert.Equal([End], VdsRecords.Parse(release!.Payload));

        await ue.SendAsync(Ik.Data, [Msg(2), Ident("123456"), End]);
        var ack2 = await ue.ReadAsync();
        Assert.NotNull(ack2);
        var records = VdsRecords.Parse(ack2.Payload);
        Assert.Contains(records, r => r.Type == RecordType.Acknowledge && r.Data[1] == 2);
        Assert.Equal(RecordType.EndOfConnection, records[^1].Type);
        Assert.Equal(2, _core.Messages.Count);

        // ÜE baut ab – der Grund „FF bestätigt“ darf nicht durch den Lesefehler ersetzt werden.
        ue.Dispose();
        await WaitUntilAsync(() => _core.Reports.Any(r => r.Kind == ConnectionReportKind.Closed));
        var closed = Assert.Single(_core.Reports, r => r.Kind == ConnectionReportKind.Closed);
        Assert.Equal("Bedarfsgesteuerte Verbindung beendet (Satztyp FF bestätigt).", closed.Details);
    }

    // ------------------------------------------------------------------ Befund 3

    [Fact]
    public async Task Many_unknown_record_types_yield_a_single_error_record()
    {
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);
        await ue.ReadAsync();

        await ue.SendAsync(Ik.Data, Enumerable.Range(0, 60).Select(i => new VdsRecord((byte)(i % 2 == 0 ? 0x99 : 0x98), [])));
        var reply = await ue.ReadAsync();

        Assert.NotNull(reply);
        Assert.Equal(Ik.Data, reply.Ik);
        var error = Assert.Single(VdsRecords.Parse(reply.Payload));
        Assert.Equal([0x00, ErrorCode.UnknownRecordType, 0x99], error.Data);
    }

    /// <summary>
    /// Quittungen für viele Meldungen plus Test- und Abfrageantwort übersteigen 255 Byte: sie werden auf mehrere
    /// Telegramme verteilt statt die Verbindung nach dem Speichern abzubrechen.
    /// </summary>
    [Fact]
    public async Task Replies_longer_than_one_telegram_are_split()
    {
        AddTransmitter("123456", OnDemandPath());
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);
        await ue.ReadAsync();
        await ue.SendAsync(Ik.Data, [Ident("123456")]);
        Assert.Equal(Ik.Poll, (await ue.ReadAsync())?.Ik);

        var lines = Enumerable.Range(1, 34).ToList();
        var records = lines.Select(Msg).Append(new VdsRecord(RecordType.Request, [0x00, RecordType.SupportedTypes]))
            .Append(new VdsRecord(RecordType.TestMessage, [])).ToList();
        Assert.True(VdsRecords.Build(records).Length <= S2Frame.MaxPayload);
        await ue.SendAsync(Ik.Data, records);

        var received = new List<VdsRecord>();
        int telegrams = 0;
        while (true)
        {
            var reply = await ue.ReadAsync();
            Assert.NotNull(reply);
            if (reply.Ik != Ik.Data || VdsRecords.Parse(reply.Payload) is var rs && rs.Any(r => r.Type == RecordType.EndOfConnection)) break;
            telegrams++;
            Assert.True(reply.Payload.Length <= S2Frame.MaxPayload);
            received.AddRange(VdsRecords.Parse(reply.Payload));
            await ue.SendAsync(Ik.Poll, []);
        }

        Assert.True(telegrams >= 2);
        Assert.Equal(lines, received.Where(r => r.Type == RecordType.Acknowledge).Select(r => (int)r.Data[1]));
        Assert.Contains(received, r => r.Type == RecordType.TestAcknowledge);
        Assert.Contains(received, r => r.Type == RecordType.SupportedTypes);
        Assert.Single(_core.Messages);
        Assert.DoesNotContain(_core.Problems, p => p.Kind == EventKind.ProtocolError);
    }

    /// <summary>Passen die Quittungen samt FF nicht in ein Telegramm, wird zuerst quittiert und danach freigegeben.</summary>
    [Fact]
    public async Task Ff_with_replies_longer_than_one_telegram_is_released_after_last_acknowledgement()
    {
        AddTransmitter("123456", OnDemandPath());
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);
        await ue.ReadAsync();
        await ue.SendAsync(Ik.Data, [Ident("123456")]);
        await ue.ReadAsync();

        var records = Enumerable.Range(1, 33).Select(Msg).Append(new VdsRecord(RecordType.Request, [0x00, RecordType.SupportedTypes]))
            .Append(new VdsRecord(RecordType.TestMessage, [])).Append(End).ToList();
        await ue.SendAsync(Ik.Data, records);

        var acks = new List<int>();
        for (int i = 0; i < 5; i++)
        {
            var reply = await ue.ReadAsync();
            Assert.NotNull(reply);
            var rs = VdsRecords.Parse(reply.Payload);
            acks.AddRange(rs.Where(r => r.Type == RecordType.Acknowledge).Select(r => (int)r.Data[1]));
            if (rs.Any(r => r.Type == RecordType.EndOfConnection))
            {
                await ue.SendAsync(Ik.Data, [End]);
                break;
            }
            await ue.SendAsync(Ik.Poll, []);
        }

        Assert.Equal(Enumerable.Range(1, 33), acks);
        await WaitUntilAsync(() => _core.Reports.Any(r => r.Kind == ConnectionReportKind.Closed));
        Assert.Contains(_core.Reports, r => r.Kind == ConnectionReportKind.Closed && r.Details!.Contains("FF"));
    }

    // ------------------------------------------------------------------ Befund 4

    [Fact]
    public async Task Unencrypted_telegram_in_encrypted_session_is_a_protocol_violation()
    {
        AddTransmitter("4711", EncryptedStandingPath());
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort, 100, Key);
        Assert.Equal(Ik.Poll, (await ue.ReadAsync(Key))?.Ik);
        Assert.Contains(_core.Reports, r => r.Kind == ConnectionReportKind.Established);

        await ue.SendAsync(Ik.Data, [Msg(1)]);

        Assert.Null(await ue.ReadAsync(Key));
        Assert.Empty(_core.Messages);
        await WaitUntilAsync(() => _core.Problems.Any(p => p.Kind == EventKind.ProtocolError));
        Assert.Contains(_core.Problems, p => p.Kind == EventKind.ProtocolError && p.Message.Contains("Schlüsselnummer wechselt"));
    }

    [Fact]
    public async Task Encrypted_telegram_in_unencrypted_session_is_a_protocol_violation()
    {
        // Objekt A: unverschlüsselt per Identnummer; Objekt B: Schlüsselnummer 100 auf dem Primärweg
        AddTransmitter("123456", OnDemandPath());
        _core.Transmitters.Add(new TransmitterConfig(2, "Objekt B", "4711", true, [EncryptedStandingPath()]));
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);
        await ue.ReadAsync();
        await ue.SendAsync(Ik.Data, [Ident("123456")]);
        Assert.Equal(Ik.Poll, (await ue.ReadAsync())?.Ik);

        await ue.SendAsync(Ik.Data, [Msg(1)], 100, Key);

        Assert.Null(await ue.ReadAsync());
        Assert.Empty(_core.Messages);
        await WaitUntilAsync(() => _core.Problems.Any(p => p.Kind == EventKind.ProtocolError));
        Assert.Contains(_core.Problems, p => p.Kind == EventKind.ProtocolError && p.Message.Contains("Schlüsselnummer wechselt"));
        Assert.DoesNotContain(_core.Reports, r => r.SiteId == 2);
    }

    // ------------------------------------------------------------------ Befund 5

    [Fact]
    public async Task Key_number_of_other_path_role_is_not_accepted()
    {
        // Primärweg deaktiviert, Schlüsselnummer 100 nur auf dem Sekundärweg
        AddTransmitter("4711", EncryptedStandingPath(PathRole.Primary, enabled: false) with { KeyNumber = 200 },
            EncryptedStandingPath(PathRole.Secondary));
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort, 100, Key);

        var answer = await ue.ReadAsync(Key);

        Assert.NotNull(answer);
        Assert.Equal((ushort)0xFFFF, ue.LastKeyNumber);
        await WaitUntilAsync(() => _core.Problems.Any(p => p.Kind == EventKind.UnknownTransmitter));
        Assert.Contains(_core.Problems, p => p.Kind == EventKind.UnknownTransmitter);
        Assert.DoesNotContain(_core.Reports, r => r.Kind == ConnectionReportKind.Established);
    }

    [Fact]
    public async Task Key_number_on_own_path_role_is_accepted_with_that_path()
    {
        AddTransmitter("4711", EncryptedStandingPath(PathRole.Primary, enabled: false) with { KeyNumber = 200 },
            EncryptedStandingPath(PathRole.Secondary));
        await StartAsync();
        await using var ate = new TransmitterSimulator("4711", 100, Key);
        await ate.ConnectAsync("127.0.0.1", _secondaryPort);
        var test = await ate.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(test, r => r.Type == RecordType.TestAcknowledge);
        Assert.Contains(_core.Reports, r => r.Kind == ConnectionReportKind.Established && r.Role == PathRole.Secondary && r.Mode == ConnectionMode.Standing);
    }

    // ------------------------------------------------------------------ Befund 6

    [Fact]
    public async Task Date_time_at_range_boundary_does_not_prevent_delivery()
    {
        AddTransmitter("123456", OnDemandPath());
        await StartAsync();
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);
        await ue.ReadAsync();

        await ue.SendAsync(Ik.Data, [Msg(5), new VdsRecord(RecordType.DateTime, [0x01, 0x00, 0x01, 0x01, 0x00, 0x1E]), Ident("123456")]);
        var reply = await ue.ReadAsync();

        Assert.NotNull(reply);
        Assert.Contains(VdsRecords.Parse(reply.Payload), r => r.Type == RecordType.Acknowledge && r.Data[1] == 5);
        var message = Assert.Single(_core.Messages);
        Assert.Null(message.TransmitterTimestamp);
    }

    // ------------------------------------------------------------------ Befund 2

    [Fact]
    public async Task Unidentified_request_loop_is_ended_after_telegram_limit()
    {
        await StartAsync(o => o.UnidentifiedMaxTelegrams = 10);
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);
        await ue.ReadAsync();

        int answers = 0;
        while (answers < 100)
        {
            await ue.SendAsync(Ik.Data, [new VdsRecord(RecordType.Request, [0x00, RecordType.SupportedTypes])]);
            if (await ue.ReadAsync() is null) break;
            answers++;
        }

        Assert.True(answers <= 10, $"{answers} Antworten");
        await WaitUntilAsync(() => _core.Problems.Any(p => p.Kind == EventKind.ProtocolError));
        Assert.Contains(_core.Problems, p => p.Message.Contains("nicht identifiziert"));
    }

    [Fact]
    public async Task Unidentified_connection_is_ended_after_timeout_even_when_answering()
    {
        var module = await StartAsync(o => { o.UnidentifiedTimeoutSeconds = 1; o.UnidentifiedMaxTelegrams = 100_000; });
        using var ue = await RawTransmitter.ConnectAsync(_primaryPort);

        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(5))
        {
            if (await ue.ReadAsync() is null) break;
            await ue.SendAsync(Ik.Poll, []);
        }

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
        await WaitUntilAsync(() => module.GetConnections().Count == 0);
        Assert.Empty(module.GetConnections());
    }

    [Fact]
    public async Task Unidentified_connections_per_address_are_limited_but_identified_ones_do_not_count()
    {
        AddTransmitter("4711", EncryptedStandingPath());
        var module = await StartAsync(o => { o.MaxUnidentifiedConnectionsPerAddress = 2; o.SyncTimeoutSeconds = 10; });

        // Identifizierte Verbindung belegt kein Kontingent der nicht identifizierten
        await using var ate = new TransmitterSimulator("4711", 100, Key);
        await ate.ConnectAsync("127.0.0.1", _primaryPort);
        await ate.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));

        using var a = await RawTransmitter.ConnectAsync(_primaryPort, sync: false);
        using var b = await RawTransmitter.ConnectAsync(_primaryPort, sync: false);
        Assert.Equal(Ik.SyncRequest, (await a.ReadAsync())?.Ik);
        Assert.Equal(Ik.SyncRequest, (await b.ReadAsync())?.Ik);

        using var c = await RawTransmitter.ConnectAsync(_primaryPort, sync: false);
        Assert.Null(await c.ReadAsync(timeoutMs: 2000));
        Assert.Equal(3, module.GetConnections().Count);
        Assert.False(ate.Closed);
    }

    [Fact]
    public async Task Unidentified_connections_have_their_own_quota()
    {
        var module = await StartAsync(o => { o.MaxUnidentifiedConnections = 1; o.SyncTimeoutSeconds = 10; });
        using var a = await RawTransmitter.ConnectAsync(_primaryPort, sync: false);
        Assert.Equal(Ik.SyncRequest, (await a.ReadAsync())?.Ik);

        using var b = await RawTransmitter.ConnectAsync(_primaryPort, sync: false);
        Assert.Null(await b.ReadAsync(timeoutMs: 2000));
        Assert.Single(module.GetConnections());
    }

    // ------------------------------------------------------------------ Befund 8

    [Fact]
    public async Task Immediately_closed_connections_leave_no_session_entries()
    {
        var module = await StartAsync();
        for (int i = 0; i < 30; i++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", _primaryPort);
        }

        var tasks = (ConcurrentDictionary<Guid, Task>)typeof(TcpReceiverModule)
            .GetField("_sessionTasks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
        await WaitUntilAsync(() => tasks.IsEmpty && module.GetConnections().Count == 0);
        Assert.Empty(tasks);
        Assert.Empty(module.GetConnections());
    }
}
