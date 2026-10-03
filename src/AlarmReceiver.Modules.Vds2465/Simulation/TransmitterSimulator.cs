using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using AlarmReceiver.Modules.Vds2465.Protocol;

namespace AlarmReceiver.Modules.Vds2465.Simulation;

/// <summary>
/// Einfache AÜE-Nachbildung (Sendeseite) für Tests und Inbetriebnahme. Antwortet auf jedes Telegramm der
/// Empfangsseite mit IK3 bzw. – wenn eine Meldung ansteht – mit IK4.
/// </summary>
public sealed class TransmitterSimulator : IAsyncDisposable
{
    private readonly TcpClient _client = new();
    private readonly ushort _keyNumber;
    private readonly byte[]? _key;
    private readonly string _ident;
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<List<VdsRecord>> _responses = Channel.CreateUnbounded<List<VdsRecord>>();
    private readonly CancellationTokenSource _cts = new();
    private NetworkStream? _stream;
    private Task? _loop;
    private uint _tc;
    private uint _peerTc;
    private byte[] _lastSent = [];
    private bool _endRequested;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public TransmitterSimulator(string ident, ushort keyNumber = 0, byte[]? key = null)
    {
        _ident = ident;
        _keyNumber = keyNumber;
        _key = key;
    }

    /// <summary>Simuliert eine gestörte AÜE: Telegramme der Empfangsseite werden nicht mehr beantwortet.</summary>
    public bool Mute { get; set; }

    public bool Closed { get; private set; }

    /// <summary>Anzahl der nächsten Telegramme der Empfangsseite, die nicht beantwortet werden (Übertragungsstörung).</summary>
    public int DropNext { get; set; }

    /// <summary>Konstante Satzlänge der ÜE bei verschlüsselter Übertragung.</summary>
    public int EncryptedBlockLength { get; set; } = 160;

    public event Action<string>? Log;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        await _client.ConnectAsync(host, port, ct);
        _client.NoDelay = true;
        _stream = _client.GetStream();

        var sync = await ReadFrameAsync(ct) ?? throw new IOException("Verbindung vor Sync geschlossen.");
        if (sync.Ik != Ik.SyncRequest) throw new InvalidOperationException($"IK1 erwartet, {sync.Ik} empfangen.");
        _peerTc = sync.Tc;
        _tc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        await SendAsync(Ik.SyncResponse, [0x01], ct);
        _loop = Task.Run(() => LoopAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>Meldung (Satz 02) senden und auf die Antwort der Empfangsseite warten.</summary>
    public Task<List<VdsRecord>> SendAlarmAsync(int line, byte messageCode, string? text = null, bool endConnection = false, CancellationToken ct = default)
    {
        var records = new List<VdsRecord>
        {
            new VdsMessage(RecordType.Message, 1, 1, line, 0, 0x01, messageCode).ToRecord(RecordType.Message),
            VdsRecords.EncodeDateTime(DateTime.Now),
        };
        if (text is not null) records.Add(VdsRecords.EncodeText(text));
        return SendRecordsAsync(records, endConnection, ct);
    }

    public Task<List<VdsRecord>> SendTestMessageAsync(bool endConnection = false, CancellationToken ct = default) =>
        SendRecordsAsync([new VdsRecord(RecordType.TestMessage, [])], endConnection, ct);

    public async Task<List<VdsRecord>> SendRecordsAsync(IEnumerable<VdsRecord> records, bool endConnection = false, CancellationToken ct = default)
    {
        var all = new List<VdsRecord>(records) { new(RecordType.IdentNumber, VdsRecords.EncodeIdent(_ident)) };
        if (endConnection)
        {
            all.Add(new VdsRecord(RecordType.EndOfConnection, []));
            _endRequested = true;
        }
        // Satztypen in aufsteigender Reihenfolge, FF zuletzt.
        await _outgoing.Writer.WriteAsync(VdsRecords.Build(all.OrderBy(r => r.Type)), ct);
        return await _responses.Reader.ReadAsync(ct);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(ct);
                if (frame is null) break;
                if (Mute) continue;
                if (DropNext > 0)
                {
                    // Gestörte Übertragung simulieren: Telegramm „geht verloren“.
                    DropNext--;
                    continue;
                }
                if (frame.Rc == _tc && frame.Tc == _peerTc)
                {
                    // Wiederholungsanforderung (S2 9.4.2): letzte Antwort unverändert erneut senden.
                    await _stream!.WriteAsync(_lastSent, ct);
                    continue;
                }
                _peerTc = frame.Tc;

                if (frame.Ik == Ik.Data && frame.Payload.Length > 0)
                {
                    var records = VdsRecords.Parse(frame.Payload);
                    await _responses.Writer.WriteAsync(records, ct);
                    if (records.Any(r => r.Type == RecordType.EndOfConnection))
                    {
                        // Trennfreigabe der AE bestätigen (sofern nicht selbst angefordert) und als Master abbauen.
                        if (!_endRequested)
                            await SendAsync(Ik.Data, VdsRecords.Build([new VdsRecord(RecordType.EndOfConnection, [])]), ct);
                        _client.Close();
                        break;
                    }
                }

                if (_outgoing.Reader.TryRead(out var payload))
                    await SendAsync(Ik.Data, payload, ct);
                else
                    await SendAsync(Ik.Poll, [], ct);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            Log?.Invoke($"Verbindung beendet: {ex.Message}");
        }
        finally
        {
            Closed = true;
            _responses.Writer.TryComplete();
        }
    }

    private async Task SendAsync(Ik ik, byte[] payload, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var frame = new S2Frame(_keyNumber, ++_tc, unchecked(_peerTc + 1), ik, payload);
            Log?.Invoke($"-> {ik} {Convert.ToHexString(payload)}");
            _lastSent = S2Codec.Encode(frame, _key, _keyNumber == 0 ? 0 : EncryptedBlockLength);
            await _stream!.WriteAsync(_lastSent, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Meldung ohne Abwarten des nächsten Polls senden (eigene Anfrage der ÜE, z. B. TAS „Abfrage TO“).
    /// Nur zwischen zwei Abfragezyklen verwenden.
    /// </summary>
    public async Task<List<VdsRecord>> SendSpontaneousAsync(IEnumerable<VdsRecord> records, CancellationToken ct = default)
    {
        var all = new List<VdsRecord>(records) { new(RecordType.IdentNumber, VdsRecords.EncodeIdent(_ident)) };
        await SendAsync(Ik.Data, VdsRecords.Build(all.OrderBy(r => r.Type)), ct);
        return await _responses.Reader.ReadAsync(ct);
    }

    private async Task<S2Frame?> ReadFrameAsync(CancellationToken ct)
    {
        var raw = await S2Codec.ReadRawAsync(_stream!, ct);
        if (raw is null) return null;
        var frame = S2Codec.Decode(raw.Value.KeyNumber, raw.Value.Block, raw.Value.KeyNumber == 0 ? null : _key);
        Log?.Invoke($"<- {frame.Ik} {Convert.ToHexString(frame.Payload)}");
        return frame;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _client.Dispose();
        if (_loop is not null)
        {
            try { await _loop; } catch { /* beendet */ }
        }
        _cts.Dispose();
    }
}
