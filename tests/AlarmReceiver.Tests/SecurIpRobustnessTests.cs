using System.Net;
using System.Net.Sockets;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Modules.Vds2465.Protocol;
using AlarmReceiver.Modules.Vds2465.SecurIp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Tests;

/// <summary>
/// Angriffe und Störfälle bei VdS-SecurIP: unverschlüsselte Anmeldung, abgebrochene Erstinbetriebnahme, zu lange
/// Quittungen, Freigabe mit Meldungen, gekreuzter Schlüsselwechsel, unveränderte Wiederholung. Die Gegenstelle ist
/// bewusst von Hand nachgebildet (nicht der Simulator), damit jedes Telegramm gezielt gestaltet werden kann.
/// </summary>
public sealed class SecurIpRobustnessTests : IAsyncLifetime
{
    private const long Identifier = 0x00AABBCCDDEE;
    private readonly FakeCore _core = new();
    private SecurIpModule? _module;
    private int _port;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_module is not null) await _module.StopAsync(default);
    }

    private async Task StartAsync(ConnectionMode mode, byte[]? initKey, byte[]? masterKey, Action<SecurIpOptions>? configure = null)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        _core.Endpoints.Add(new ReceiverEndpoint { ModuleId = SecurIpModule.ModuleId, BindAddress = "127.0.0.1", Port = _port, Role = PathRole.Primary });
        var path = new PathConfig(PathRole.Primary, mode, true, true, null, null, 1, 3);
        lock (_core.Transmitters)
            _core.Transmitters.Add(new TransmitterConfig(1, "Objekt", "", true, [path], ReceiverProtocol.VdsSecurIp,
                new SecurIpCredentials(Identifier, initKey, masterKey)));
        var options = new SecurIpOptions
        {
            SyncDelayMinMilliseconds = 10, SyncDelayMaxMilliseconds = 20, ResponseTimeoutSeconds = 2, Retries = 1,
            OnDemandPollMilliseconds = 50, OnDemandReleaseAfterPolls = 1000, ExtraPollsMin = 0, ExtraPollsMax = 0,
        };
        configure?.Invoke(options);
        _module = new SecurIpModule(_core, Options.Create(options), NullLoggerFactory.Instance, TimeProvider.System);
        await _module.StartAsync(default);
    }

    private SecurIpCredentials Credentials
    {
        get { lock (_core.Transmitters) return _core.Transmitters[0].SecurIp!; }
    }

    private static byte[] Message(int address) => new SecurIpMessage(1, 1, address, 0x01, 0x22, (uint)address, new byte[5]).ToBytes();

    private static VdsRecord End => new(SecurIpRecordType.EndOfConnection, []);

    private static List<VdsRecord> Records(SecurIpFrame f) => f.Ik == SecurIpIk.Data ? VdsRecords.Parse(f.Payload) : [];

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    // ------------------------------------------------------------------ Finding 1: unverschlüsselte Telegramme

    [Fact]
    public void Codec_rejects_unencrypted_frame_when_a_key_is_given_and_unknown_encryption_types()
    {
        var key = SecurIpCrypto.GenerateKey(32);
        var iv = new byte[16];
        var (plain, _) = SecurIpCodec.Encode(new SecurIpFrame(EncryptionType.None, 1, 1, 1, SecurIpIk.Poll, []), null, null);
        var rawPlain = new SecurIpRaw(EncryptionType.None, 1, plain[SecurIpFrame.HeaderSize..]);
        Assert.Equal(SecurIpIk.Poll, SecurIpCodec.Decode(rawPlain, null, null).Ik); // Sync Request: ohne Schlüssel zulässig
        Assert.Throws<S2FrameException>(() => SecurIpCodec.Decode(rawPlain, key, iv));

        var (enc, _) = SecurIpCodec.Encode(new SecurIpFrame(EncryptionType.Aes256, 1, 1, 1, SecurIpIk.Poll, []), key, iv);
        var block = enc[SecurIpFrame.HeaderSize..];
        Assert.Equal(SecurIpIk.Poll, SecurIpCodec.Decode(new SecurIpRaw(EncryptionType.Aes256, 1, block), key, iv).Ik);
        Assert.Throws<S2FrameException>(() => SecurIpCodec.Decode(new SecurIpRaw(0x03, 1, block), key, iv));
        Assert.Throws<S2FrameException>(() => SecurIpCodec.Decode(new SecurIpRaw(0xFF, 1, block), key, iv));
        Assert.Throws<S2FrameException>(() => SecurIpCodec.Decode(new SecurIpRaw(EncryptionType.Aes128, 1, block), key, iv));
        Assert.Throws<S2FrameException>(() => SecurIpCodec.Decode(new SecurIpRaw(EncryptionType.Aes256, 1, block), null, null));
        Assert.Equal(0, EncryptionType.KeyLength(0x03));
    }

    [Fact]
    public async Task Unencrypted_login_without_key_is_rejected()
    {
        await StartAsync(ConnectionMode.Standing, null, SecurIpCrypto.GenerateKey(32));
        await using var peer = new Peer(Identifier);
        await peer.ConnectUnencryptedAsync(_port);

        // Die AE baut ab, ohne ein weiteres Telegramm zu senden
        await peer.AssertClosedAsync();
        await WaitUntilAsync(() => _core.Problems.Any(p => p.Kind == EventKind.ProtocolError));
        Assert.DoesNotContain(_core.Reports, r => r.Kind == ConnectionReportKind.Established);
        Assert.Empty(_core.Messages);
    }

    [Fact]
    public async Task Unencrypted_commissioning_cannot_be_hijacked()
    {
        var initKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.Standing, initKey, null);
        await using var peer = new Peer(Identifier);
        await peer.ConnectUnencryptedAsync(_port);

        await peer.AssertClosedAsync();
        await WaitUntilAsync(() => _core.Problems.Any(p => p.Kind == EventKind.ProtocolError));
        Assert.Empty(_core.StoredMasterKeys);
        Assert.Equal(initKey, Credentials.InitKey);
        Assert.Null(Credentials.MasterKey);
    }

    // ------------------------------------------------------------------ Finding 2: abgebrochene Erstinbetriebnahme

    [Fact]
    public async Task Commissioning_with_lost_confirm_is_completed_by_first_login_with_master_key()
    {
        var initKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.Standing, initKey, null);

        byte[] masterKey;
        await using (var peer = new Peer(Identifier))
        {
            await peer.ConnectAsync(_port, initKey);
            var send = await peer.ReceiveAsync();
            var (_, code, key) = SecurIpCrypto.ParseKeyChange(send.Payload);
            Assert.Equal(KeyChangeCode.MasterKeySend, code);
            masterKey = key;
            // Die ÜE übernimmt den MASTER_KEY, die Verbindung bricht vor der Bestätigung ab.
        }

        // MASTER_KEY ist schon gespeichert, der INIT_KEY noch nicht gelöscht
        await WaitUntilAsync(() => _core.StoredMasterKeys.ContainsKey(1));
        Assert.Equal(masterKey, Credentials.MasterKey);
        Assert.Equal(initKey, Credentials.InitKey);

        await using var ue = new Peer(Identifier);
        await ue.ConnectAsync(_port, masterKey);
        await ue.LoginAsync();
        await WaitUntilAsync(() => _core.CompletedCommissionings.Contains(1));
        Assert.Null(Credentials.InitKey);
        Assert.Equal(masterKey, Credentials.MasterKey);
    }

    [Fact]
    public async Task Commissioning_is_repeated_when_device_still_uses_init_key()
    {
        var initKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.Standing, initKey, null);

        byte[] firstMaster;
        await using (var peer = new Peer(Identifier))
        {
            await peer.ConnectAsync(_port, initKey);
            firstMaster = SecurIpCrypto.ParseKeyChange((await peer.ReceiveAsync()).Payload).Key;
            peer.Key = firstMaster;
            await peer.SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyConfirm(KeyChangeCode.MasterKeyConfirm, 32));
            Assert.Equal(SecurIpIk.Poll, (await peer.ReceiveAsync()).Ik);
            // ... die ÜE verwirft den MASTER_KEY aber (z. B. Neustart vor dem Speichern)
        }
        await WaitUntilAsync(() => _core.StoredMasterKeys.ContainsKey(1));

        // Neue Anmeldung mit dem INIT_KEY: MASTER_KEY wird nicht entschlüsselt, Rückfall auf den INIT_KEY
        await using var again = new Peer(Identifier);
        await again.ConnectAsync(_port, initKey);
        var send = await again.ReceiveAsync();
        var (_, code, secondMaster) = SecurIpCrypto.ParseKeyChange(send.Payload);
        Assert.Equal(KeyChangeCode.MasterKeySend, code);
        Assert.NotEqual(firstMaster, secondMaster);
        await WaitUntilAsync(() => Credentials.MasterKey?.AsSpan().SequenceEqual(secondMaster) == true);
        Assert.Equal(initKey, Credentials.InitKey);
        Assert.DoesNotContain(_core.Reports, r => r.Kind == ConnectionReportKind.Established);
    }

    // ------------------------------------------------------------------ Finding 3: Quittungen länger als ein Telegramm

    [Fact]
    public async Task Many_messages_in_one_telegram_are_all_acknowledged_in_several_telegrams()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.Standing, null, masterKey);
        await using var peer = new Peer(Identifier);
        await peer.ConnectAsync(_port, masterKey);
        await peer.LoginAsync();

        const int count = 58;
        var payload = VdsRecords.Build(Enumerable.Range(1, count).Select(i => new VdsRecord(SecurIpRecordType.Message, Message(i))));
        Assert.True(payload.Length <= SecurIpFrame.MaxPayloadLength);
        await peer.SendAsync(SecurIpIk.Data, payload);

        var acks = new List<VdsRecord>();
        int telegrams = 0;
        while (acks.Count < count)
        {
            var f = await peer.ReceiveAsync();
            Assert.Equal(SecurIpIk.Data, f.Ik);
            telegrams++;
            acks.AddRange(Records(f).Where(r => r.Type == SecurIpRecordType.Acknowledge));
            await peer.SendAsync(SecurIpIk.Poll, []);
        }

        Assert.True(telegrams >= 2);
        Assert.Equal(count, acks.Select(a => Convert.ToHexString(a.Data)).Distinct().Count());
        Assert.All(acks, a => Assert.Equal(AckCode.Positive, a.Data[0]));
        Assert.Single(_core.Messages);
        Assert.Equal(count, _core.Messages.Single().Signals.Count);
        Assert.Equal(SecurIpIk.Poll, (await peer.ReceiveAsync()).Ik); // Verbindung besteht weiter
    }

    // ------------------------------------------------------------------ Finding 4: Freigabe mit Meldungen

    [Fact]
    public async Task Messages_sent_with_ff_after_our_release_are_acknowledged()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.OnDemand, null, masterKey, o => o.OnDemandReleaseAfterPolls = 2);
        await using var peer = new Peer(Identifier);
        await peer.ConnectAsync(_port, masterKey);
        await peer.LoginAsync();

        await peer.AnswerPollsUntilReleaseAsync();
        await peer.SendAsync(SecurIpIk.Data, VdsRecords.Build([new VdsRecord(SecurIpRecordType.Message, Message(7)), End]));

        var answer = Records(await peer.ReceiveAsync());
        Assert.Contains(answer, r => r.Type == SecurIpRecordType.Acknowledge && r.Data[0] == AckCode.Positive);
        Assert.Contains(answer, r => r.Type == SecurIpRecordType.EndOfConnection);
        Assert.Single(_core.Messages);
    }

    [Fact]
    public async Task Messages_without_ff_after_our_release_are_acknowledged_and_released_again()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.OnDemand, null, masterKey, o => o.OnDemandReleaseAfterPolls = 2);
        await using var peer = new Peer(Identifier);
        await peer.ConnectAsync(_port, masterKey);
        await peer.LoginAsync();

        await peer.AnswerPollsUntilReleaseAsync();
        await peer.SendAsync(SecurIpIk.Data, VdsRecords.Build([new VdsRecord(SecurIpRecordType.Message, Message(8))]));

        var answer = Records(await peer.ReceiveAsync());
        Assert.Contains(answer, r => r.Type == SecurIpRecordType.Acknowledge && r.Data[0] == AckCode.Positive);
        Assert.DoesNotContain(answer, r => r.Type == SecurIpRecordType.EndOfConnection);
        await peer.SendAsync(SecurIpIk.Poll, []);

        // Erneute Freigabe; die ÜE bestätigt mit FFH, die AE baut ab
        await peer.AnswerPollsUntilReleaseAsync(answerFirst: false);
        await peer.SendAsync(SecurIpIk.Data, VdsRecords.Build([End]));
        await WaitUntilAsync(() => _core.Reports.Any(r => r.Kind == ConnectionReportKind.Closed));
        Assert.Single(_core.Messages);
    }

    // ------------------------------------------------------------------ Finding 5: Schlüsselwechsel

    [Fact]
    public async Task Service_request_crossing_session_key_change_does_not_break_the_change()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.OnDemand, null, masterKey, o => o.SessionKeyMaxTelegramPairs = 6);
        await using var peer = new Peer(Identifier);
        await peer.ConnectAsync(_port, masterKey);
        await peer.LoginAsync();
        await peer.SendAsync(SecurIpIk.Poll, []);

        // Polls beantworten, bis der zyklische SESSION_KEY-Wechsel kommt
        SecurIpRaw raw;
        while (true)
        {
            raw = (await peer.ReadRawAsync())!;
            if (peer.Peek(raw).Ik == SecurIpIk.KeyChange) break;
            peer.Apply(raw);
            await peer.SendAsync(SecurIpIk.Poll, []);
        }

        // Die ÜE sendet einen Service Request (noch mit dem bisherigen Schlüssel), bevor sie SESSION_KEY_SEND liest
        await peer.SendAsync(SecurIpIk.ServiceRequest, [], serviceRequest: true);
        var send = peer.Apply(raw);
        var (_, code, sessionKey) = SecurIpCrypto.ParseKeyChange(send.Payload);
        Assert.Equal(KeyChangeCode.SessionKeySend, code);
        peer.Key = sessionKey;
        await peer.SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyConfirm(KeyChangeCode.SessionKeyConfirm, sessionKey.Length));

        // Die AE setzt mit dem neuen Schlüssel fort; Laufzeit und Zähler beginnen neu (kein sofortiger neuer Wechsel)
        for (int i = 0; i < 3; i++)
        {
            var f = await peer.ReceiveAsync();
            Assert.Equal(SecurIpIk.Poll, f.Ik);
            await peer.SendAsync(SecurIpIk.Poll, []);
        }
        Assert.DoesNotContain(_core.Problems, p => p.Kind == EventKind.ProtocolError);
    }

    [Fact]
    public async Task Rejected_session_key_change_keeps_old_key_and_is_retried()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.OnDemand, null, masterKey, o => o.SessionKeyMaxTelegramPairs = 6);
        await using var peer = new Peer(Identifier);
        await peer.ConnectAsync(_port, masterKey);
        await peer.LoginAsync();
        await peer.SendAsync(SecurIpIk.Poll, []);

        int changes = 0;
        int pollsAfterRejection = 0;
        bool rejected = false;
        for (int i = 0; i < 40 && changes < 2; i++)
        {
            var f = await peer.ReceiveAsync();
            if (f.Ik == SecurIpIk.Poll && rejected) pollsAfterRejection++;
            if (f.Ik == SecurIpIk.KeyChange)
            {
                changes++;
                var key = SecurIpCrypto.ParseKeyChange(f.Payload).Key;
                if (!rejected)
                {
                    // Erster Wechsel: die ÜE übernimmt den Schlüssel nicht und antwortet mit dem bisherigen
                    rejected = true;
                    await peer.SendAsync(SecurIpIk.Poll, []);
                    continue;
                }
                peer.Key = key;
                await peer.SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyConfirm(KeyChangeCode.SessionKeyConfirm, key.Length));
                continue;
            }
            await peer.SendAsync(SecurIpIk.Poll, []);
        }

        Assert.Equal(2, changes);
        // Laufzeit und Zähler wurden mit dem abgelehnten Wechsel nicht zurückgesetzt: sofort neuer Versuch
        Assert.Equal(0, pollsAfterRejection);
        Assert.Equal(SecurIpIk.Poll, (await peer.ReceiveAsync()).Ik);
        Assert.DoesNotContain(_core.Problems, p => p.Kind == EventKind.ProtocolError);
    }

    // ------------------------------------------------------------------ Finding 6: unveränderte Wiederholung

    [Fact]
    public async Task Unchanged_repetition_by_device_is_answered_with_last_reply()
    {
        var masterKey = SecurIpCrypto.GenerateKey(32);
        await StartAsync(ConnectionMode.Standing, null, masterKey);
        await using var peer = new Peer(Identifier);
        await peer.ConnectAsync(_port, masterKey);
        await peer.LoginAsync();

        await peer.SendAsync(SecurIpIk.Data, VdsRecords.Build([new VdsRecord(SecurIpRecordType.Message, Message(3))]));
        await peer.RepeatLastAsync(); // Antwort der AE „zu spät“: unverändert wiederholen

        var first = (await peer.ReadRawAsync())!;
        var second = (await peer.ReadRawAsync())!;
        Assert.Equal(first.Block, second.Block); // Antwort ebenfalls unverändert wiederholt
        var ack = peer.Apply(first);
        Assert.Contains(Records(ack), r => r.Type == SecurIpRecordType.Acknowledge && r.Data[0] == AckCode.Positive);

        await peer.SendAsync(SecurIpIk.Poll, []);
        Assert.Equal(SecurIpIk.Poll, (await peer.ReceiveAsync()).Ik);
        Assert.Single(_core.Messages);
        Assert.DoesNotContain(_core.Problems, p => p.Kind == EventKind.ProtocolError);
    }

    /// <summary>Von Hand gesteuerte ÜE mit Verkettung je Richtung.</summary>
    private sealed class Peer(long identifier) : IAsyncDisposable
    {
        private readonly TcpClient _client = new();
        private NetworkStream _stream = default!;
        private uint _tc = 1000;
        private uint _peerTc;
        private byte[] _ivSend = new byte[16];
        private byte[] _ivReceive = new byte[16];
        private byte[] _lastSent = [];

        public byte[] Key { get; set; } = [];

        private async Task<SecurIpFrame> ConnectCoreAsync(int port)
        {
            await _client.ConnectAsync(IPAddress.Loopback, port);
            _stream = _client.GetStream();
            var request = SecurIpCodec.Decode((await ReadRawAsync())!, null, null);
            Assert.Equal(SecurIpIk.SyncRequest, request.Ik);
            _peerTc = request.Tc;
            return request;
        }

        public async Task ConnectAsync(int port, byte[] baseKey)
        {
            var request = await ConnectCoreAsync(port);
            Key = baseKey;
            _ivSend = _ivReceive = SecurIpCrypto.DeriveIv(baseKey, request.Payload);
            await SendAsync(SecurIpIk.SyncResponse, [EncryptionType.Aes256]);
        }

        /// <summary>Angreifer ohne Schlüssel: Sync Response unverschlüsselt.</summary>
        public async Task ConnectUnencryptedAsync(int port)
        {
            await ConnectCoreAsync(port);
            var (bytes, _) = SecurIpCodec.Encode(new SecurIpFrame(EncryptionType.None, identifier, ++_tc, _peerTc + 1,
                SecurIpIk.SyncResponse, [EncryptionType.Aes256]), null, null);
            await _stream.WriteAsync(bytes);
        }

        /// <summary>SESSION_KEY übernehmen, Uhrzeitsynchronisation und erstes Polling bis zur Meldungserlaubnis.</summary>
        public async Task LoginAsync()
        {
            var send = await ReceiveAsync();
            var (_, code, key) = SecurIpCrypto.ParseKeyChange(send.Payload);
            Assert.Equal(KeyChangeCode.SessionKeySend, code);
            Key = key;
            await SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyConfirm(KeyChangeCode.SessionKeyConfirm, key.Length));
            Assert.Equal(SecurIpIk.Data, (await ReceiveAsync()).Ik); // Uhrzeit
            await SendAsync(SecurIpIk.Poll, []);
            Assert.Equal(SecurIpIk.Poll, (await ReceiveAsync()).Ik); // Überwachungszeit
        }

        /// <summary>Polls beantworten, bis die AE mit Satztyp FFH freigibt.</summary>
        public async Task AnswerPollsUntilReleaseAsync(bool answerFirst = true)
        {
            if (answerFirst) await SendAsync(SecurIpIk.Poll, []);
            for (int i = 0; i < 50; i++)
            {
                var f = await ReceiveAsync();
                if (Records(f).Any(r => r.Type == SecurIpRecordType.EndOfConnection)) return;
                await SendAsync(SecurIpIk.Poll, []);
            }
            Assert.Fail("Keine Freigabe durch die AE.");
        }

        /// <summary>Die AE baut ab, ohne ein weiteres Telegramm zu senden.</summary>
        public async Task AssertClosedAsync()
        {
            try
            {
                Assert.Null(await ReadRawAsync());
            }
            catch (IOException)
            {
                // Verbindung zurückgesetzt
            }
        }

        public async Task<SecurIpRaw?> ReadRawAsync() =>
            await SecurIpCodec.ReadRawAsync(_stream, default).WaitAsync(TimeSpan.FromSeconds(10));

        public SecurIpFrame Peek(SecurIpRaw raw) => SecurIpCodec.Decode(raw, Key, _ivReceive);

        public SecurIpFrame Apply(SecurIpRaw raw)
        {
            var f = Peek(raw);
            _ivReceive = raw.LastCipherBlock;
            _peerTc = f.Tc;
            return f;
        }

        public async Task<SecurIpFrame> ReceiveAsync() => Apply(await ReadRawAsync() ?? throw new IOException("Verbindung von der AE beendet."));

        /// <param name="serviceRequest">Service Request: TC und RC des letzten Telegramms wiederholen (5.3.6).</param>
        public async Task SendAsync(byte ik, byte[] payload, bool serviceRequest = false)
        {
            if (!serviceRequest) _tc++;
            var frame = new SecurIpFrame(EncryptionType.For(Key), identifier, _tc, _peerTc + 1, ik, payload);
            var (bytes, last) = SecurIpCodec.Encode(frame, Key, _ivSend, 64);
            _ivSend = last;
            _lastSent = bytes;
            await _stream.WriteAsync(bytes);
        }

        public async Task RepeatLastAsync() => await _stream.WriteAsync(_lastSent);

        public ValueTask DisposeAsync()
        {
            _client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
