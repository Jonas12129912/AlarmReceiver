using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Modules.Vds2465.Protocol;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Modules.Vds2465;

/// <summary>
/// Empfangsseitige (AE) Sitzung einer VdS 2465-S2 Verbindung.
/// Ablauf: IK1 (Sync-Anforderung, unverschlüsselt) → IK2 (Sync-Antwort der AÜE, ggf. verschlüsselt) →
/// wechselseitig IK3 (Poll) / IK4 (Daten) mit der Empfangsseite als Master.
/// Bei stehenden Verbindungen wird im Poll-Intervall gepollt, unbeantwortete Telegramme werden wiederholt;
/// bleibt die Antwort aus, wird die Verbindung als ausgefallen gemeldet.
/// </summary>
internal sealed class ReceiverSession(
    TcpClient client,
    ReceiverEndpoint endpoint,
    IAlarmCore core,
    Vds2465Options options,
    ILogger logger,
    TimeProvider time,
    Action<ReceiverSession> onIdentified)
{
    private const string ModuleId = Vds2465Module.ModuleId;

    private readonly Channel<S2Frame> _incoming = Channel.CreateBounded<S2Frame>(16);
    private readonly CancellationTokenSource _cts = new();
    private NetworkStream? _stream;
    private uint _myTc;
    private uint _peerTc;
    private byte[] _lastSent = [];
    private bool _reportedEstablished;
    private bool _unknownReported;
    private ConnectionReportKind _closeKind = ConnectionReportKind.Closed;
    private string? _closeDetails;

    public Guid Id { get; } = Guid.NewGuid();
    public string Remote { get; } = client.Client.RemoteEndPoint?.ToString() ?? "?";
    public string Local { get; } = client.Client.LocalEndPoint?.ToString() ?? "?";
    public DateTime ConnectedUtc { get; } = time.GetUtcNow().UtcDateTime;
    public DateTime LastTrafficUtc { get; private set; } = time.GetUtcNow().UtcDateTime;
    public PathRole Role => endpoint.Role;
    public TransmitterConfig? Transmitter { get; private set; }
    public PathConfig? Path { get; private set; }
    public ushort KeyNumber { get; private set; }
    private byte[]? _key;

    private ConnectionMode Mode => Path?.Mode ?? ConnectionMode.OnDemand;

    public ModuleConnection Snapshot() =>
        new(Id, Remote, Local, Role, Transmitter?.SiteId, Transmitter?.SiteName, KeyNumber != 0, ConnectedUtc, LastTrafficUtc);

    /// <summary>Beendet die Sitzung (z. B. bei Ersatz durch eine neuere Verbindung derselben AÜE).</summary>
    public void Abort(string reason)
    {
        _closeDetails = reason;
        _cts.Cancel();
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _cts.Token);
        var ct = linked.Token;
        client.NoDelay = true;
        _stream = client.GetStream();
        var reader = Task.Run(() => ReadLoopAsync(ct), CancellationToken.None);

        try
        {
            await ProtocolLoopAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _closeDetails ??= stoppingToken.IsCancellationRequested ? "Dienst wird beendet" : "Verbindung abgebrochen";
        }
        catch (SessionTimeoutException ex)
        {
            _closeKind = ConnectionReportKind.Timeout;
            _closeDetails = ex.Message;
            logger.LogWarning("VdS {Remote}: {Message}", Remote, ex.Message);
        }
        catch (Exception ex) when (ex is S2FrameException or ProtocolViolationException or UnknownKeyException)
        {
            _closeDetails = ex.Message;
            logger.LogWarning("VdS {Remote}: {Message}", Remote, ex.Message);
            await core.ReportProblemAsync(new ModuleProblem(ModuleId,
                ex is UnknownKeyException ? EventKind.UnknownTransmitter : EventKind.ProtocolError,
                ex.Message, Transmitter?.SiteId, Remote), CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ChannelClosedException)
        {
            _closeDetails = ex.InnerException?.Message ?? ex.Message;
            logger.LogInformation("VdS {Remote}: Verbindung beendet: {Message}", Remote, _closeDetails);
        }
        catch (Exception ex)
        {
            _closeDetails = ex.Message;
            logger.LogError(ex, "VdS {Remote}: unerwarteter Fehler", Remote);
        }
        finally
        {
            await _cts.CancelAsync();
            client.Dispose();
            try { await reader; } catch { /* Lesefehler sind bereits behandelt */ }

            if (_reportedEstablished && Transmitter is not null)
            {
                await core.ReportConnectionAsync(new ConnectionReport(ModuleId, Id, Transmitter.SiteId, Role, Mode,
                    _closeKind, Remote, LastTrafficUtc, _closeDetails), CancellationToken.None);
            }
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var raw = await S2Codec.ReadRawAsync(_stream!, ct);
                if (raw is null) break;
                var (keyNumber, block) = raw.Value;
                var frame = S2Codec.Decode(keyNumber, block, ResolveKey(keyNumber));
                LastTrafficUtc = time.GetUtcNow().UtcDateTime;
                logger.LogTrace("VdS {Remote} <- {Ik} TC={Tc} RC={Rc} {Payload}", Remote, frame.Ik, frame.Tc, frame.Rc, Convert.ToHexString(frame.Payload));
                await _incoming.Writer.WriteAsync(frame, ct);
            }
            _incoming.Writer.TryComplete(new IOException("Verbindung von der Gegenstelle beendet."));
        }
        catch (Exception ex)
        {
            _incoming.Writer.TryComplete(ex);
        }
    }

    private byte[]? ResolveKey(ushort keyNumber)
    {
        if (keyNumber == 0) return null;
        if (KeyNumber != 0)
        {
            return keyNumber == KeyNumber
                ? _key
                : throw new ProtocolViolationException($"Schlüsselnummer wechselt innerhalb der Verbindung ({KeyNumber} → {keyNumber}).");
        }

        var match = core.FindByKeyNumber(keyNumber, Role)
            ?? throw new UnknownKeyException($"Unbekannte Schlüsselnummer {keyNumber} von {Remote}.");
        if (match.Path.Key is not { Length: 16 })
            throw new UnknownKeyException($"Für Schlüsselnummer {keyNumber} ist kein gültiger AES-128-Schlüssel hinterlegt.");

        KeyNumber = keyNumber;
        _key = match.Path.Key;
        Transmitter = match.Transmitter;
        Path = match.Path;
        return _key;
    }

    private async Task ProtocolLoopAsync(CancellationToken ct)
    {
        // 1. Synchronisation
        _myTc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        await SendAsync(new S2Frame(0, _myTc, 0, Ik.SyncRequest, [0x01]), ct);

        var sync = await ReceiveAsync(TimeSpan.FromSeconds(options.SyncTimeoutSeconds), ct)
            ?? throw new SessionTimeoutException("Keine Sync-Antwort (IK2) von der AÜE.");
        if (sync.Ik != Ik.SyncResponse)
            throw new ProtocolViolationException($"Sync-Antwort erwartet, {sync.Ik} empfangen.");
        CheckRc(sync);
        _peerTc = sync.Tc;

        if (Transmitter is not null)
            await OnIdentifiedAsync(ct);

        // 2. Poll/Daten-Wechsel
        var lastData = time.GetUtcNow();
        int burst = 0;
        var next = NewFrame(Ik.Poll, []);
        while (true)
        {
            await SendAsync(next, ct);
            var frame = await ReceiveResponseAsync(ct);

            while (true)
            {
                var result = await HandleAsync(frame, ct);
                if (result.HadData) lastData = time.GetUtcNow();
                if (result.ServiceRequest) burst = options.ServiceRequestPolls;

                if (result.EndRequested)
                {
                    result.Replies.Add(new VdsRecord(RecordType.EndOfConnection, []));
                    await SendAsync(NewFrame(Ik.Data, VdsRecords.Build(result.Replies)), ct);
                    _closeDetails = "Verbindung von der AÜE beendet (nicht mehr benötigt).";
                    return;
                }

                if (result.ReplyIk is { } replyIk)
                {
                    next = NewFrame(replyIk, []);
                    break;
                }
                if (result.Replies.Count > 0)
                {
                    next = NewFrame(Ik.Data, VdsRecords.Build(result.Replies));
                    break;
                }

                next = NewFrame(Ik.Poll, []);
                if (result.HadData || burst > 0)
                {
                    if (burst > 0) burst--;
                    break;
                }

                if (Mode == ConnectionMode.OnDemand &&
                    time.GetUtcNow() - lastData > TimeSpan.FromSeconds(options.OnDemandIdleTimeoutSeconds))
                {
                    _closeDetails = "Bedarfsgesteuerte Verbindung ohne weitere Daten beendet.";
                    return;
                }

                // Ruhephase bis zum nächsten Poll; die AÜE darf währenddessen eine Service-Anforderung (IK7) senden.
                var spontaneous = await ReceiveAsync(IdleDelay, ct);
                if (spontaneous is null) break;
                frame = spontaneous;
            }
        }
    }

    private TimeSpan IdleDelay => Mode == ConnectionMode.Standing && Path is not null
        ? TimeSpan.FromSeconds(Math.Max(1, Path.PollIntervalSeconds))
        : TimeSpan.FromMilliseconds(options.OnDemandPollMilliseconds);

    private S2Frame NewFrame(Ik ik, byte[] payload) => new(KeyNumber, ++_myTc, unchecked(_peerTc + 1), ik, payload);

    private async Task SendAsync(S2Frame frame, CancellationToken ct)
    {
        _myTc = frame.Tc;
        _lastSent = S2Codec.Encode(frame, frame.KeyNumber == 0 ? null : _key);
        logger.LogTrace("VdS {Remote} -> {Ik} TC={Tc} RC={Rc} {Payload}", Remote, frame.Ik, frame.Tc, frame.Rc, Convert.ToHexString(frame.Payload));
        await _stream!.WriteAsync(_lastSent, ct);
    }

    /// <summary>Wartet auf die Antwort zum zuletzt gesendeten Telegramm; wiederholt bei Ausbleiben.</summary>
    private async Task<S2Frame> ReceiveResponseAsync(CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(options.ResponseTimeoutSeconds);
        var standingLimit = Mode == ConnectionMode.Standing && Path is not null
            ? TimeSpan.FromSeconds(Path.StandingTimeoutSeconds)
            : TimeSpan.MaxValue;

        for (int attempt = 0; ; attempt++)
        {
            var frame = await ReceiveAsync(timeout, ct);
            if (frame is not null)
            {
                if (frame.Ik != Ik.ServiceRequest && frame.Tc == _peerTc)
                {
                    // Wiederholung eines bereits verarbeiteten Telegramms – verwerfen, weiter auf Antwort warten.
                    attempt--;
                    continue;
                }
                return frame;
            }

            var silent = time.GetUtcNow().UtcDateTime - LastTrafficUtc;
            if (attempt >= options.Retries || silent >= standingLimit)
                throw new SessionTimeoutException(
                    $"Keine Antwort der AÜE seit {silent.TotalSeconds:0} s – Verbindungsüberwachung ausgelöst.");

            logger.LogDebug("VdS {Remote}: keine Antwort, Wiederholung {Attempt}", Remote, attempt + 1);
            await _stream!.WriteAsync(_lastSent, ct);
        }
    }

    private async Task<S2Frame?> ReceiveAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await _incoming.Reader.ReadAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ChannelClosedException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    private void CheckRc(S2Frame frame)
    {
        if (frame.Rc != unchecked(_myTc + 1))
            throw new ProtocolViolationException($"Folgezähler ungültig: RC={frame.Rc}, erwartet {unchecked(_myTc + 1)}.");
    }

    private sealed class HandleResult
    {
        public List<VdsRecord> Replies { get; } = [];
        public Ik? ReplyIk { get; set; }
        public bool HadData { get; set; }
        public bool EndRequested { get; set; }
        public bool ServiceRequest { get; set; }
    }

    private async Task<HandleResult> HandleAsync(S2Frame frame, CancellationToken ct)
    {
        var result = new HandleResult();

        if (frame.Ik != Ik.ServiceRequest)
            CheckRc(frame);
        _peerTc = frame.Tc;

        if (frame.Pk != S2Frame.PkVds2465)
        {
            result.ReplyIk = Ik.PkUnknown;
            return result;
        }

        switch (frame.Ik)
        {
            case Ik.Poll:
            case Ik.SyncResponse:
                break;
            case Ik.ServiceRequest:
                result.ServiceRequest = true;
                if (frame.Payload.Length > 0) await ProcessRecordsAsync(frame, result, ct);
                break;
            case Ik.Data:
                await ProcessRecordsAsync(frame, result, ct);
                break;
            case Ik.IkUnknown:
            case Ik.PkUnknown:
                logger.LogWarning("VdS {Remote}: AÜE meldet unbekannte {Ik}", Remote, frame.Ik);
                break;
            default:
                result.ReplyIk = Ik.IkUnknown;
                break;
        }
        return result;
    }

    private async Task ProcessRecordsAsync(S2Frame frame, HandleResult result, CancellationToken ct)
    {
        var records = VdsRecords.Parse(frame.Payload);
        if (records.Count == 0) return;

        string? ident = null, text = null;
        DateTime? stamp = null;
        bool test = false;
        var messages = new List<VdsMessage>();

        foreach (var r in records)
        {
            switch (r.Type)
            {
                case RecordType.IdentNumber: ident = VdsRecords.DecodeIdent(r.Data); break;
                case RecordType.Text: text = VdsRecords.DecodeText(r.Data); break;
                case RecordType.DateTime: stamp = VdsRecords.DecodeDateTime(r.Data); break;
                case RecordType.TestMessage: test = true; break;
                case RecordType.EndOfConnection: result.EndRequested = true; break;
                case RecordType.Message or RecordType.MessageNoAck or RecordType.Status:
                    if (VdsMessage.Parse(r) is { } m) messages.Add(m);
                    break;
                case RecordType.Error:
                    logger.LogWarning("VdS {Remote}: Fehlersatz der AÜE {Data}", Remote, Convert.ToHexString(r.Data));
                    break;
            }
        }

        if (ident is not null)
            await IdentifyAsync(ident, ct);

        if (messages.Count == 0 && !test) return;
        result.HadData = true;
        var raw = Convert.ToHexString(frame.Payload);

        if (Transmitter is null)
        {
            if (!_unknownReported)
            {
                _unknownReported = true;
                await core.ReportProblemAsync(new ModuleProblem(ModuleId, EventKind.UnknownTransmitter,
                    "Meldung von nicht identifizierter AÜE abgewiesen (keine Identnummer übertragen).", Remote: Remote, Raw: raw), ct);
            }
            result.Replies.Add(NegativeAck());
            result.Replies.Add(new VdsRecord(RecordType.Request, [0x00, RecordType.IdentNumber]));
            return;
        }

        var signals = messages.Select(m => new LineSignal(
            m.Address,
            m.Active,
            m.IsArmStateCode ? m.Active : null,
            text,
            m.Describe())).ToList();

        DateTimeOffset? txTime = stamp is { } s ? new DateTimeOffset(s, TimeZoneInfo.Local.GetUtcOffset(s)) : null;

        try
        {
            await core.SubmitAsync(new IncomingMessage(ModuleId, Transmitter.SiteId, Role, Remote, txTime, test, signals, raw), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ohne gesicherte Speicherung keine Quittung – die AÜE wiederholt die Meldung.
            logger.LogError(ex, "VdS {Remote}: Meldung konnte nicht gespeichert werden", Remote);
            result.Replies.Add(NegativeAck());
            return;
        }

        foreach (var m in messages.Where(m => m.Type == RecordType.Message))
            result.Replies.Add(m.ToRecord(RecordType.Acknowledge));
        if (test)
        {
            result.Replies.Add(new VdsRecord(RecordType.TestAcknowledge, []));
            result.Replies.Add(VdsRecords.EncodeDateTime(time.GetLocalNow().DateTime));
        }
    }

    private static VdsRecord NegativeAck() => new(RecordType.Error, [0x00, 0x03]);

    private async Task IdentifyAsync(string ident, CancellationToken ct)
    {
        if (Transmitter is not null)
        {
            if (!string.Equals(Transmitter.IdentNumber, ident, StringComparison.Ordinal))
                throw new ProtocolViolationException(
                    $"Identnummer {ident} passt nicht zu Objekt {Transmitter.SiteName} (erwartet {Transmitter.IdentNumber}).");
            return;
        }

        var t = core.FindByIdent(ident);
        if (t is null)
        {
            if (!_unknownReported)
            {
                _unknownReported = true;
                await core.ReportProblemAsync(new ModuleProblem(ModuleId, EventKind.UnknownTransmitter,
                    $"Unbekannte Identnummer {ident}.", Remote: Remote), ct);
            }
            return;
        }

        Transmitter = t;
        Path = t.Path(Role);
        await OnIdentifiedAsync(ct);
    }

    private async Task OnIdentifiedAsync(CancellationToken ct)
    {
        var t = Transmitter!;
        if (!t.Enabled)
            throw new ProtocolViolationException($"Objekt {t.SiteName} ist deaktiviert – Verbindung abgewiesen.");
        if (Path is null || !Path.Enabled)
            throw new ProtocolViolationException($"Objekt {t.SiteName}: Übertragungsweg {Role} ist nicht konfiguriert oder deaktiviert.");
        if (Path.Encrypted && KeyNumber == 0)
            throw new ProtocolViolationException($"Objekt {t.SiteName}: unverschlüsselte Verbindung, Verschlüsselung ist gefordert.");

        onIdentified(this);
        _reportedEstablished = true;
        await core.ReportConnectionAsync(new ConnectionReport(ModuleId, Id, t.SiteId, Role, Path.Mode,
            ConnectionReportKind.Established, Remote, LastTrafficUtc,
            KeyNumber != 0 ? $"verschlüsselt (Schlüssel {KeyNumber})" : "unverschlüsselt"), ct);
    }
}

internal sealed class SessionTimeoutException(string message) : Exception(message);

internal sealed class ProtocolViolationException(string message) : Exception(message);

internal sealed class UnknownKeyException(string message) : Exception(message);
