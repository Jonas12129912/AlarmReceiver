using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using AlarmReceiver.Modules.Vds2465.Protocol;
using AlarmReceiver.Modules.Vds2465.SecurIp;

namespace AlarmReceiver.Modules.Vds2465.Simulation;

/// <summary>
/// ÜE-Nachbildung für VdS-SecurIP (VdS 2465-2/-3) für Tests und Inbetriebnahme: Erstinbetriebnahme mit INIT_KEY,
/// Sitzungsschlüssel, Uhrzeitsynchronisation, Polling, Meldungen mit Quittung, Service Request (IK 07H).
/// </summary>
public sealed class SecurIpTransmitterSimulator : IAsyncDisposable
{
    private readonly TcpClient _client = new();
    private readonly long _identifier;
    private readonly byte _sessionKeyType;
    private readonly Channel<List<VdsRecord>> _pending = Channel.CreateUnbounded<List<VdsRecord>>();
    private readonly Queue<TaskCompletionSource<List<VdsRecord>>> _waiting = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private NetworkStream? _stream;
    private Task? _loop;

    private byte[] _key;
    private uint _tc;
    private uint _peerTc;
    private byte[] _ivSend = new byte[16];
    private byte[] _ivReceive = new byte[16];
    private byte[]? _prevIvReceive;
    private bool _idle;
    private bool _endAfterAck;
    private bool _closeOnNext;
    private bool _endSent;
    private uint _eventCounter;

    /// <param name="identifier">Identifikator der ÜE (6 Byte).</param>
    /// <param name="key">MASTER_KEY bzw. bei <paramref name="commissioning"/> der INIT_KEY.</param>
    /// <param name="sessionKeyType">Angeforderte Art des SESSION_KEY (01H = AES-128, 02H = AES-256).</param>
    public SecurIpTransmitterSimulator(long identifier, byte[] key, bool commissioning = false, byte sessionKeyType = EncryptionType.Aes256)
    {
        _identifier = identifier;
        _key = key;
        Commissioning = commissioning;
        _sessionKeyType = sessionKeyType;
    }

    public bool Commissioning { get; }

    /// <summary>Bei der Erstinbetriebnahme von der AE erhaltener MASTER_KEY.</summary>
    public byte[]? MasterKey { get; private set; }

    /// <summary>Die AE hat den Identifikator mit FFFFFFFFFFFFH abgewiesen.</summary>
    public bool Rejected { get; private set; }

    public bool Closed { get; private set; }

    /// <summary>Von der AE mitgeteilte Überwachungszeit (IK 03H) in Sekunden.</summary>
    public int? SupervisionSeconds { get; private set; }

    /// <summary>Uhrzeit der AE aus der letzten Uhrzeitsynchronisation.</summary>
    public DateTimeOffset? ReceiverTime { get; private set; }

    public int SessionKeyChanges { get; private set; }

    /// <summary>Nach einer Meldung einen Service Request (IK 07H) senden, statt auf das nächste Polling zu warten.</summary>
    public bool UseServiceRequest { get; set; } = true;

    /// <summary>Anzahl der nächsten Telegramme der AE, die nicht beantwortet werden (Übertragungsstörung).</summary>
    public int DropNext { get; set; }

    /// <summary>Simuliert eine gestörte ÜE: Telegramme der AE werden nicht mehr beantwortet.</summary>
    public bool Mute { get; set; }

    public int BlockLength { get; set; } = 64;

    public event Action<string>? Log;

    public Task Completion => _loop ?? Task.CompletedTask;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        await _client.ConnectAsync(host, port, ct);
        _client.NoDelay = true;
        _stream = _client.GetStream();

        var sync = await SecurIpCodec.ReadRawAsync(_stream, ct) ?? throw new IOException("Verbindung vor dem Sync Request geschlossen.");
        var request = SecurIpCodec.Decode(sync, null, null);
        if (request.Ik != SecurIpIk.SyncRequest || request.Payload.Length != 16)
            throw new InvalidOperationException($"Sync Request mit Prä-IV erwartet, IK {request.Ik:X2}H empfangen.");

        _peerTc = request.Tc;
        _tc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var iv = SecurIpCrypto.DeriveIv(_key, request.Payload);
        _ivSend = iv;
        await SendAsync(SecurIpIk.SyncResponse, [_sessionKeyType], ct);
        // Die Sync Response geht nicht in die Verkettung ein: die AE verschlüsselt ihr nächstes Telegramm mit dem IV.
        _ivReceive = iv;
        _prevIvReceive = null;
        _loop = Task.Run(() => LoopAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>Meldung (Satz 02H) senden und die Quittungssätze (03H) der AE abwarten.</summary>
    public Task<List<VdsRecord>> SendAlarmAsync(int address, byte messageCode, string? text = null, bool endConnection = false,
        byte addressExtension = 0x01, CancellationToken ct = default)
    {
        var message = new SecurIpMessage(1, 1, address, addressExtension, messageCode, ++_eventCounter, new byte[5]);
        var records = new List<VdsRecord>
        {
            new(SecurIpRecordType.Message, message.ToBytes()),
            SecurIpRecords.EncodeDateTime(DateTimeOffset.Now),
        };
        if (text is not null) records.Add(new VdsRecord(SecurIpRecordType.Text, System.Text.Encoding.Latin1.GetBytes(text)));
        return SendRecordsAsync(records, endConnection, ct);
    }

    /// <summary>Testmeldung: Satz 02H mit GMA 0, Adresse 0, Adresserweiterung 10H, Meldungsart 02H.</summary>
    public Task<List<VdsRecord>> SendTestMessageAsync(bool endConnection = false, CancellationToken ct = default)
    {
        var message = new SecurIpMessage(0, 0, 0, 0x10, 0x02, ++_eventCounter, new byte[5]);
        return SendRecordsAsync([new VdsRecord(SecurIpRecordType.Message, message.ToBytes())], endConnection, ct);
    }

    public async Task<List<VdsRecord>> SendRecordsAsync(IEnumerable<VdsRecord> records, bool endConnection = false, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<List<VdsRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiting) _waiting.Enqueue(tcs);
        await _pending.Writer.WriteAsync([.. records.OrderBy(r => r.Type)], ct);
        if (endConnection) _endAfterAck = true;

        if (UseServiceRequest)
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                if (_idle && !Closed)
                {
                    // Service Request wiederholt TC/RC des letzten Telegramms (VdS 2465-2 5.3.6)
                    _tc--;
                    await SendCoreAsync(SecurIpIk.ServiceRequest, [], ct);
                    Log?.Invoke("ÜE -> IK 07H (Service Request)");
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        using var reg = ct.Register(() => tcs.TrySetCanceled());
        return await tcs.Task;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var raw = await SecurIpCodec.ReadRawAsync(_stream!, ct);
                if (raw is null) break;
                if (raw.EncryptionType == EncryptionType.None && raw.Identifier == SecurIpFrame.UnknownIdentifier)
                {
                    Rejected = true;
                    Log?.Invoke("AE: Identifikator unbekannt (FFFFFFFFFFFFH)");
                    break;
                }
                if (Mute) continue;
                if (DropNext > 0)
                {
                    DropNext--;
                    continue;
                }

                await _sendLock.WaitAsync(ct);
                try
                {
                    _idle = false;
                    var frame = Decode(raw);
                    _peerTc = frame.Tc;
                    _ivSend = raw.LastCipherBlock;
                    if (_closeOnNext) break;
                    if (!await HandleAsync(frame, ct)) break;
                    _idle = true;
                }
                finally
                {
                    _sendLock.Release();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            Log?.Invoke("Verbindung beendet: " + ex.Message);
        }
        finally
        {
            Closed = true;
            _client.Dispose();
            lock (_waiting)
            {
                while (_waiting.TryDequeue(out var w)) w.TrySetException(new IOException("Verbindung beendet."));
            }
        }
    }

    private SecurIpFrame Decode(SecurIpRaw raw)
    {
        try
        {
            return SecurIpCodec.Decode(raw, _key, _ivReceive);
        }
        catch (S2FrameException) when (_prevIvReceive is not null)
        {
            // Unser Service Request hat sich mit dem Telegramm der AE gekreuzt.
            return SecurIpCodec.Decode(raw, _key, _prevIvReceive);
        }
    }

    /// <returns>false, wenn die Verbindung beendet werden soll.</returns>
    private async Task<bool> HandleAsync(SecurIpFrame frame, CancellationToken ct)
    {
        Log?.Invoke($"AE -> IK {frame.Ik:X2}H {Convert.ToHexString(frame.Payload)}");
        switch (frame.Ik)
        {
            case SecurIpIk.KeyChange:
            {
                var (_, code, key) = SecurIpCrypto.ParseKeyChange(frame.Payload);
                if (code == KeyChangeCode.MasterKeySend)
                {
                    MasterKey = key;
                    _key = key;
                    await SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyConfirm(KeyChangeCode.MasterKeyConfirm, key.Length), ct);
                    _closeOnNext = true; // nach dem nächsten Telegramm der AE abbauen (VdS 2465-2 8.1)
                }
                else if (code == KeyChangeCode.SessionKeySend)
                {
                    _key = key;
                    SessionKeyChanges++;
                    await SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyConfirm(KeyChangeCode.SessionKeyConfirm, key.Length), ct);
                }
                return true;
            }
            case SecurIpIk.Poll:
                if (frame.Payload.Length >= 2) SupervisionSeconds = BinaryPrimitives.ReadUInt16BigEndian(frame.Payload);
                await AnswerAsync([], ct);
                return true;
            case SecurIpIk.Data:
            {
                var records = VdsRecords.Parse(frame.Payload);
                var replies = new List<VdsRecord>();
                var acks = records.Where(r => r.Type == SecurIpRecordType.Acknowledge).ToList();
                if (acks.Count > 0)
                {
                    lock (_waiting)
                    {
                        if (_waiting.TryDequeue(out var w)) w.TrySetResult(records);
                    }
                }
                if (records.FirstOrDefault(r => r.Type == SecurIpRecordType.DateTime) is { } time)
                {
                    ReceiverTime = SecurIpRecords.ParseDateTime(time.Data);
                    replies.Add(SecurIpRecords.EncodeDateTime(DateTimeOffset.Now));
                    replies.Add(SecurIpRecords.EncodeDeviceIdentification("4711", "Simulator", "SecurIP-ÜE", "1.0"));
                    replies.Add(new VdsRecord(SecurIpRecordType.DeviceUuid, [4, 0xDE, 0xAD, 0xBE, 0xEF]));
                    replies.Add(SecurIpRecords.EncodeTransport(0x90, 0x01, standing: !_endAfterAck));
                }
                if (records.Any(r => r.Type == SecurIpRecordType.EndOfConnection))
                {
                    if (!_endSent)
                    {
                        // Freigabe durch die AE bestätigen
                        await SendAsync(SecurIpIk.Data, VdsRecords.Build([new VdsRecord(SecurIpRecordType.EndOfConnection, [])]), ct);
                    }
                    return false;
                }
                if (acks.Count > 0 && _endAfterAck && _pending.Reader.Count == 0)
                {
                    _endSent = true;
                    await SendAsync(SecurIpIk.Data, VdsRecords.Build([new VdsRecord(SecurIpRecordType.EndOfConnection, [])]), ct);
                    return true;
                }
                await AnswerAsync(replies, ct);
                return true;
            }
            default:
                await AnswerAsync([], ct);
                return true;
        }
    }

    /// <summary>Antwort auf ein Telegramm der AE: anstehende Meldung, Antwortsätze oder Poll-Antwort.</summary>
    private async Task AnswerAsync(List<VdsRecord> replies, CancellationToken ct)
    {
        if (replies.Count == 0 && _pending.Reader.TryRead(out var pending)) replies = pending;
        if (replies.Count > 0)
            await SendAsync(SecurIpIk.Data, VdsRecords.Build(replies), ct);
        else
            await SendAsync(SecurIpIk.Poll, [], ct);
    }

    private async Task SendAsync(byte ik, byte[] payload, CancellationToken ct)
    {
        await SendCoreAsync(ik, payload, ct);
    }

    private async Task SendCoreAsync(byte ik, byte[] payload, CancellationToken ct)
    {
        _tc = unchecked(_tc + 1);
        var frame = new SecurIpFrame(EncryptionType.For(_key), _identifier, _tc, unchecked(_peerTc + 1), ik, payload);
        var (bytes, last) = SecurIpCodec.Encode(frame, _key, _ivSend, BlockLength);
        _prevIvReceive = _ivReceive;
        _ivReceive = last;
        await _stream!.WriteAsync(bytes, ct);
    }

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _cts.CancelAsync();
        _client.Dispose();
        if (_loop is not null)
        {
            try { await _loop; } catch { /* beendet */ }
        }
        _cts.Dispose();
    }
}
