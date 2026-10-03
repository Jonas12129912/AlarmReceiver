using System.Net;
using System.Net.Sockets;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Modules.Vds2465.Protocol;
using AlarmReceiver.Modules.Vds2465.SecurIp;
using AlarmReceiver.Modules.Vds2465.Simulation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Tests;

public sealed class SecurIpCodecTests
{
    [Fact]
    public async Task Encrypted_frame_roundtrips_with_chained_iv()
    {
        var key = SecurIpCrypto.GenerateKey(32);
        var iv = SecurIpCrypto.DeriveIv(key, SecurIpCrypto.CreatePreIv(DateTime.UtcNow));
        var frame = new SecurIpFrame(EncryptionType.Aes256, 0x0102030405, 7, 9, SecurIpIk.Data, [0x02, 0x10, 1, 2, 3]);

        var (bytes, last) = SecurIpCodec.Encode(frame, key, iv, 64);
        Assert.Equal(12 + 64, bytes.Length);
        Assert.Equal(bytes[^16..], last);

        using var ms = new MemoryStream(bytes);
        var raw = (await SecurIpCodec.ReadRawAsync(ms, default))!;
        Assert.Equal(0x0102030405, raw.Identifier);
        var decoded = SecurIpCodec.Decode(raw, key, iv);
        Assert.Equal(frame.Payload, decoded.Payload);
        Assert.Equal((7u, 9u, SecurIpIk.Data), (decoded.Tc, decoded.Rc, decoded.Ik));

        // Falscher IV (Verkettung gestört) muss erkannt werden
        Assert.Throws<S2FrameException>(() => SecurIpCodec.Decode(raw, key, new byte[16]));
    }

    [Fact]
    public void Unencrypted_frame_has_no_padding()
    {
        var (bytes, _) = SecurIpCodec.Encode(new SecurIpFrame(EncryptionType.None, 0, 1, 0, SecurIpIk.SyncRequest, new byte[16]), null, null);
        Assert.Equal(12 + 16 + 16, bytes.Length);
    }

    [Fact]
    public void Padding_is_at_least_eight_bytes()
    {
        var key = SecurIpCrypto.GenerateKey(16);
        var (bytes, _) = SecurIpCodec.Encode(new SecurIpFrame(EncryptionType.Aes128, 1, 1, 1, SecurIpIk.Data, new byte[10]), key, new byte[16]);
        Assert.Equal(48, bytes.Length - 12); // 16 + 10 + 8 → 34 → 48
    }

    [Fact]
    public void Init_key_display_roundtrips_with_checksum()
    {
        var key = SecurIpCrypto.GenerateKey(32);
        var text = SecurIpCrypto.FormatInitKey(key);
        Assert.Equal(68, text.Length);
        Assert.True(SecurIpCrypto.TryParseInitKey(text, out var parsed));
        Assert.Equal(key, parsed);
        var broken = (text[0] == '0' ? "1" : "0") + text[1..];
        Assert.False(SecurIpCrypto.TryParseInitKey(broken, out _));

        // Die Oberfläche (Kerndienst) muss dieselbe Darstellung erzeugen wie das Modul.
        Assert.Equal(text, AlarmReceiver.Core.Services.SiteAdminService.FormatInitKey(key));
        Assert.True(AlarmReceiver.Core.Services.SiteAdminService.TryParseInitKey(text.ToLowerInvariant(), out var parsed2));
        Assert.Equal(key, parsed2);
    }

    [Fact]
    public void Device_features_are_parsed_like_telenot_sends_them()
    {
        // Aufbau wie von einer comXline beobachtet (Werte erfunden): GMA, dann je Länge, Typ (2 Byte), ASCII-Wert
        static byte[] Element(int type, string value) =>
            [(byte)(value.Length + 2), (byte)(type >> 8), (byte)type, .. System.Text.Encoding.ASCII.GetBytes(value)];
        byte[] data = [0x00, .. Element(0x0001, "00-11-22-33-44-55"), .. Element(0x0102, "123456789012345"), .. Element(0x0202, "8949000000000000001")];

        Assert.Equal("MAC 00-11-22-33-44-55, IMEI 123456789012345, SIM 8949000000000000001", SecurIpRecords.ParseDeviceFeatures(data));
    }

    [Fact]
    public void Device_fault_of_the_transmitter_is_named()
    {
        var m = SecurIpMessage.Parse([0x00, 0x00, 0x00, 0x00, 0x10, 0x32, 0, 0, 0, 9, 0, 0, 0, 0, 0])!;
        Assert.True(m.IsDeviceMessage);
        Assert.StartsWith("ÜE: ", m.Describe());
    }

    [Fact]
    public void Datetime_record_roundtrips_with_offset()
    {
        var t = new DateTimeOffset(2026, 3, 29, 1, 59, 30, TimeSpan.FromHours(1));
        var r = SecurIpRecords.EncodeDateTime(t);
        Assert.Equal(t, SecurIpRecords.ParseDateTime(r.Data));
        Assert.Equal(TimeSpan.FromHours(1), SecurIpRecords.ParseDateTime(r.Data)!.Value.Offset);
    }
}

public sealed class SecurIpModuleTests : IAsyncLifetime
{
    private const long Identifier = 0x00A1B2C3D4E5;
    private readonly FakeCore _core = new();
    private SecurIpModule _module = default!;
    private int _primaryPort;

    public async Task InitializeAsync()
    {
        _primaryPort = FreePort();
        _core.Endpoints.Add(new ReceiverEndpoint { ModuleId = SecurIpModule.ModuleId, BindAddress = "127.0.0.1", Port = _primaryPort, Role = PathRole.Primary });
        _module = new SecurIpModule(_core, Options.Create(new SecurIpOptions
        {
            SyncDelayMinMilliseconds = 10, SyncDelayMaxMilliseconds = 20, OnDemandPollMilliseconds = 50,
            ResponseTimeoutSeconds = 2, Retries = 1, SyncTimeoutSeconds = 2,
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

    private void AddSite(ConnectionMode mode, byte[]? initKey = null, byte[]? masterKey = null, int pollSeconds = 1)
    {
        var path = new PathConfig(PathRole.Primary, mode, true, true, null, null, pollSeconds, Math.Max(3, pollSeconds * 3));
        lock (_core.Transmitters)
            _core.Transmitters.Add(new TransmitterConfig(1, "SecurIP-Objekt", "", true, [path], ReceiverProtocol.VdsSecurIp,
                new SecurIpCredentials(Identifier, initKey, masterKey)));
    }

    private async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    [Fact]
    public async Task Commissioning_transfers_master_key_and_stores_it()
    {
        var initKey = SecurIpCrypto.GenerateKey(32);
        AddSite(ConnectionMode.Standing, initKey: initKey);

        await using var ue = new SecurIpTransmitterSimulator(Identifier, initKey, commissioning: true);
        await ue.ConnectAsync("127.0.0.1", _primaryPort);
        await ue.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(ue.MasterKey);
        Assert.Equal(32, ue.MasterKey!.Length);
        Assert.Equal(ue.MasterKey, _core.StoredMasterKeys[1]);
        Assert.NotEqual(initKey, ue.MasterKey);
        Assert.Empty(_core.Messages);

        // Neuverbindung mit dem MASTER_KEY: Sitzungsschlüssel, Uhrzeitsynchronisation, Meldungserlaubnis
        await using var ue2 = new SecurIpTransmitterSimulator(Identifier, ue.MasterKey);
        await ue2.ConnectAsync("127.0.0.1", _primaryPort);
        var ack = await ue2.SendTestMessageAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(ack, r => r.Type == SecurIpRecordType.Acknowledge && r.Data[0] == AckCode.Positive);
        Assert.Equal(1, ue2.SessionKeyChanges);
    }

    [Fact]
    public async Task Standing_connection_session_time_sync_and_alarm()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        AddSite(ConnectionMode.Standing, masterKey: masterKey);

        await using var ue = new SecurIpTransmitterSimulator(Identifier, masterKey, sessionKeyType: EncryptionType.Aes128);
        await ue.ConnectAsync("127.0.0.1", _primaryPort);
        await WaitUntilAsync(() => _core.Reports.Any(r => r.Kind == ConnectionReportKind.Established));

        Assert.Equal(1, ue.SessionKeyChanges);
        Assert.NotNull(ue.ReceiverTime);
        Assert.True(ue.SupervisionSeconds >= 3);
        await WaitUntilAsync(() => _core.DeviceInfos.Any(d => d.Info?.Contains("Simulator") == true));

        var ack = await ue.SendAlarmAsync(12, 0x22, "Einbruch Lager").WaitAsync(TimeSpan.FromSeconds(10));
        var record = Assert.Single(ack, r => r.Type == SecurIpRecordType.Acknowledge);
        Assert.Equal(AckCode.Positive, record.Data[0]);
        Assert.Equal(SecurIpMessage.Length, record.Data.Length - 1);

        var msg = Assert.Single(_core.Messages);
        var signal = Assert.Single(msg.Signals);
        Assert.Equal(12, signal.LineNumber);
        Assert.True(signal.Active);
        Assert.Equal("Einbruch Lager", signal.Text);
        Assert.NotNull(msg.TransmitterTimestamp);

        // Restore über die laufende Verbindung, ohne Service Request (nächstes Polling)
        ue.UseServiceRequest = false;
        await ue.SendAlarmAsync(12, 0xA2).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(_core.Messages.Last().Signals.Single().Active);
        Assert.False(ue.Closed);
    }

    [Fact]
    public async Task On_demand_test_message_ends_with_ff()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        AddSite(ConnectionMode.OnDemand, masterKey: masterKey);

        await using var ue = new SecurIpTransmitterSimulator(Identifier, masterKey);
        await ue.ConnectAsync("127.0.0.1", _primaryPort);
        await ue.SendTestMessageAsync(endConnection: true).WaitAsync(TimeSpan.FromSeconds(10));
        await ue.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(Assert.Single(_core.Messages).IsTestMessage);
        await WaitUntilAsync(() => _core.Reports.Any(r => r.Kind == ConnectionReportKind.Closed));
    }

    [Fact]
    public async Task Unknown_identifier_is_rejected_with_ffff()
    {
        await using var ue = new SecurIpTransmitterSimulator(0x123, SecurIpCrypto.GenerateKey(32));
        await ue.ConnectAsync("127.0.0.1", _primaryPort);
        await ue.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(ue.Rejected);
        Assert.Contains(_core.Problems, p => p.Kind == EventKind.UnknownTransmitter);
    }

    [Fact]
    public async Task Wrong_master_key_is_a_protocol_error()
    {
        AddSite(ConnectionMode.Standing, masterKey: SecurIpCrypto.GenerateKey(32));
        await using var ue = new SecurIpTransmitterSimulator(Identifier, SecurIpCrypto.GenerateKey(32));
        await ue.ConnectAsync("127.0.0.1", _primaryPort);
        await ue.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(_core.Problems, p => p.Kind == EventKind.ProtocolError);
        Assert.DoesNotContain(_core.Reports, r => r.Kind == ConnectionReportKind.Established);
    }

    /// <summary>
    /// Verkettung je Richtung, wie mit einer Telenot comXline beobachtet: Die ÜE verschlüsselt ihr zweites Telegramm
    /// mit dem letzten Chiffreblock ihrer eigenen Sync Response; die Kette der AE beginnt mit dem abgeleiteten IV.
    /// Bewusst ohne Simulator nachgebildet, damit Simulator und Empfänger nicht dieselbe Fehlannahme teilen.
    /// </summary>
    [Fact]
    public async Task Commissioning_uses_separate_cbc_chain_per_direction()
    {
        var initKey = SecurIpCrypto.GenerateKey(32);
        AddSite(ConnectionMode.Standing, initKey: initKey);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _primaryPort);
        var stream = client.GetStream();

        // 1. Sync Request (unverschlüsselt) mit Prä-IV
        var syncRequest = SecurIpCodec.Decode((await SecurIpCodec.ReadRawAsync(stream, default))!, null, null);
        var iv = SecurIpCrypto.DeriveIv(initKey, syncRequest.Payload);

        // 2. Sync Response mit dem abgeleiteten IV
        uint tc = 1000;
        var (syncResponse, ueChain) = SecurIpCodec.Encode(
            new SecurIpFrame(EncryptionType.Aes256, Identifier, tc, syncRequest.Tc + 1, SecurIpIk.SyncResponse, [EncryptionType.Aes256]),
            initKey, iv, 64);
        await stream.WriteAsync(syncResponse);

        // 3. MASTER_KEY_SEND der AE: deren Kette beginnt ebenfalls mit dem abgeleiteten IV
        var mkRaw = (await SecurIpCodec.ReadRawAsync(stream, default).WaitAsync(TimeSpan.FromSeconds(5)))!;
        var mkSend = SecurIpCodec.Decode(mkRaw, initKey, iv);
        var (_, code, masterKey) = SecurIpCrypto.ParseKeyChange(mkSend.Payload);
        Assert.Equal(KeyChangeCode.MasterKeySend, code);
        var aeChain = mkRaw.LastCipherBlock;

        // 4. MASTER_KEY_CONFIRM: mit MASTER_KEY, IV = letzter Chiffreblock der eigenen Sync Response
        var (confirm, _) = SecurIpCodec.Encode(
            new SecurIpFrame(EncryptionType.Aes256, Identifier, ++tc, mkSend.Tc + 1, SecurIpIk.KeyChange,
                SecurIpCrypto.BuildKeyConfirm(KeyChangeCode.MasterKeyConfirm, 32)),
            masterKey, ueChain, 64);
        await stream.WriteAsync(confirm);

        // 5. AE speichert den MASTER_KEY und pollt – entschlüsselbar mit ihrer fortgesetzten Kette
        var pollRaw = (await SecurIpCodec.ReadRawAsync(stream, default).WaitAsync(TimeSpan.FromSeconds(5)))!;
        Assert.Equal(SecurIpIk.Poll, SecurIpCodec.Decode(pollRaw, masterKey, aeChain).Ik);
        await WaitUntilAsync(() => _core.StoredMasterKeys.ContainsKey(1));
        Assert.Equal(masterKey, _core.StoredMasterKeys[1]);
    }

    [Fact]
    public async Task Lost_response_is_repeated()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        AddSite(ConnectionMode.Standing, masterKey: masterKey);
        await using var ue = new SecurIpTransmitterSimulator(Identifier, masterKey);
        await ue.ConnectAsync("127.0.0.1", _primaryPort);
        await WaitUntilAsync(() => _core.Reports.Any(r => r.Kind == ConnectionReportKind.Established));

        ue.DropNext = 1;
        await ue.SendAlarmAsync(5, 0x22).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Single(_core.Messages);
        Assert.False(ue.Closed);
    }
}
