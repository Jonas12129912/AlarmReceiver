using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Modules.Vds2465.Protocol;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Modules.Vds2465;

/// <summary>
/// Empfangsseitige (AE) Sitzung einer VdS 2465-S2 Verbindung.
/// <para>
/// Ablauf (S2 9.5): AE sendet SYNC-Request (IK 01, unverschlüsselt) → ÜE antwortet mit SYNC-Response
/// (IK 02, bei gesicherter Übertragung erstes verschlüsseltes Telegramm, Schlüsselnummer im Kopf) →
/// danach wechselseitig Request/Response (IK 03) bzw. Daten (IK 04). Die AE ist immer Kommunikationsmaster
/// (S2 9) und pollt bei stehenden Verbindungen im Abstand t1.
/// </para>
/// <para>
/// Fehlerbehandlung (S2 9.4.1): Ablauf t2 → unverändertes Wiederholen, nach n1 Wiederholungen Abbau;
/// RC ≠ TC+1 bzw. TC ≠ zuletzt gesendeter RC → Telegramm verwerfen; Zählerstände außerhalb des
/// zulässigen Bereichs oder Prüfsummenfehler → Abbau (S2 6.3.5, 9.3).
/// </para>
/// </summary>
internal sealed class ReceiverSession(
    TcpClient client,
    ReceiverEndpoint endpoint,
    IAlarmCore core,
    Vds2465Options options,
    ILogger logger,
    TimeProvider time,
    Action<ITcpReceiverSession> onIdentified,
    TelegramTrace? trace = null) : ITcpReceiverSession
{
    private const string ModuleId = Vds2465Module.ModuleId;
    private const ushort UnknownKeyNumber = 0xFFFF;

    private readonly Channel<S2Frame> _incoming = Channel.CreateBounded<S2Frame>(16);
    private readonly CancellationTokenSource _cts = new();
    private NetworkStream? _stream;
    private uint _myTc;
    private uint _peerTc;
    private byte[] _lastSent = [];
    private bool _reportedEstablished;
    private bool _unknownReported;
    private string? _reportedManufacturer;
    private ConnectionReportKind _closeKind = ConnectionReportKind.Closed;
    private string? _closeDetails;
    private bool _faulted;
    private byte[]? _key;
    /// <summary>Schlüsselnummer der SYNC-Response; -1 bis zur Synchronisation. Danach ist jede Abweichung ein Protokollfehler.</summary>
    private volatile int _syncKeyNumber = -1;
    /// <summary>Noch zu sendende Quittungen/Antworten, die nicht mehr in das letzte Telegramm passten.</summary>
    private readonly Queue<VdsRecord> _pendingReplies = new();
    private int _unidentifiedTelegrams;

    public Guid Id { get; } = Guid.NewGuid();
    public string Remote { get; } = client.Client.RemoteEndPoint?.ToString() ?? "?";
    public string Local { get; } = client.Client.LocalEndPoint?.ToString() ?? "?";
    public DateTime ConnectedUtc { get; } = time.GetUtcNow().UtcDateTime;
    public DateTime LastTrafficUtc { get; private set; } = time.GetUtcNow().UtcDateTime;
    public PathRole Role => endpoint.Role;
    public TransmitterConfig? Transmitter { get; private set; }
    public PathConfig? Path { get; private set; }
    public ushort KeyNumber { get; private set; }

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
        TraceLine("··", $"Verbindung angenommen auf {Local} ({(Role == PathRole.Primary ? "Primärweg" : "Sekundärweg")})");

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
            _faulted = true;
            _closeKind = ConnectionReportKind.Timeout;
            _closeDetails = ex.Message;
            logger.LogWarning("VdS {Remote}: {Message}", Remote, ex.Message);
        }
        catch (UnknownKeyException ex)
        {
            _faulted = true;
            _closeDetails = ex.Message;
            logger.LogWarning("VdS {Remote}: {Message}", Remote, ex.Message);
            await SendUnknownKeyResponseAsync();
            await core.ReportProblemAsync(new ModuleProblem(ModuleId, EventKind.UnknownTransmitter, ex.Message, null, Remote), CancellationToken.None);
        }
        catch (Exception ex) when (ex is S2FrameException or ProtocolViolationException)
        {
            _faulted = true;
            _closeDetails = ex.Message;
            logger.LogWarning("VdS {Remote}: {Message}", Remote, ex.Message);
            await core.ReportProblemAsync(new ModuleProblem(ModuleId, EventKind.ProtocolError, ex.Message, Transmitter?.SiteId, Remote), CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ChannelClosedException or ObjectDisposedException)
        {
            // Nach regulärem Ende (z. B. Satztyp FF) bleibt der bereits gesetzte Grund erhalten.
            _closeDetails ??= ex.InnerException?.Message ?? ex.Message;
            logger.LogInformation("VdS {Remote}: Verbindung beendet: {Message}", Remote, _closeDetails);
        }
        catch (Exception ex)
        {
            _closeDetails = ex.Message;
            _faulted = true;
            logger.LogError(ex, "VdS {Remote}: unerwarteter Fehler", Remote);
        }
        finally
        {
            TraceLine(_faulted ? "!!" : "··", $"Verbindung beendet: {_closeDetails ?? "durch die ÜE"}");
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

    // ------------------------------------------------------------------ Lesen

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var raw = await S2Codec.ReadRawAsync(_stream!, ct);
                if (raw is null) break;
                var (keyNumber, block) = raw.Value;
                LastTrafficUtc = time.GetUtcNow().UtcDateTime;
                if (keyNumber != 0 && KeyNumber == 0 && _syncKeyNumber < 0 && SelectKeyByTrial(keyNumber, block) is { } first)
                {
                    _syncKeyNumber = keyNumber;
                    TraceLine("<-", Describe(first));
                    await _incoming.Writer.WriteAsync(first, ct);
                    continue;
                }
                var key = ResolveKey(keyNumber);
                S2Frame frame;
                try
                {
                    frame = S2Codec.Decode(keyNumber, block, key);
                }
                catch (S2FrameException ex) when (key is not null)
                {
                    var hint = DiagnoseKey(keyNumber, block, key);
                    TraceLine("!!", $"Schlüssel {keyNumber}: {ex.Message} {hint} Block {Convert.ToHexString(block)}");
                    throw new S2FrameException($"{ex.Message} {hint}".Trim());
                }
                // Die SYNC-Response legt die Schlüsselnummer der Verbindung fest (gleiche Bedingung wie im Protokollablauf).
                if (_syncKeyNumber < 0 && frame.Ik == Ik.SyncResponse && frame.Rc == unchecked(_myTc + 1))
                    _syncKeyNumber = keyNumber;
                logger.LogTrace("VdS {Remote} <- {Ik} TC={Tc:X8} RC={Rc:X8}", Remote, frame.Ik, frame.Tc, frame.Rc);
                TraceLine("<-", Describe(frame));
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
        // Nach der Synchronisation ist jede Abweichung ein Protokollfehler – auch der Wechsel zwischen
        // verschlüsselt und unverschlüsselt (0 ↔ ≠ 0), da sonst die Prüfungen bei der Anmeldung umgangen würden.
        if (_syncKeyNumber >= 0 && keyNumber != _syncKeyNumber)
            throw new ProtocolViolationException($"Schlüsselnummer wechselt innerhalb der Verbindung ({_syncKeyNumber} → {keyNumber}).");
        if (KeyNumber != 0)
        {
            return keyNumber == KeyNumber
                ? _key
                : throw new ProtocolViolationException($"Schlüsselnummer wechselt innerhalb der Verbindung ({KeyNumber} → {keyNumber}).");
        }
        if (keyNumber == 0) return null;

        var candidates = KeyCandidates(keyNumber);
        if (candidates.Count == 0)
            throw new UnknownKeyException($"Unbekannte Schlüsselnummer {keyNumber} von {Remote}.");
        var match = candidates[0];
        if (match.Path.Key is not { Length: 16 })
            throw new UnknownKeyException($"Für Schlüsselnummer {keyNumber} ist kein gültiger AES-128-Schlüssel hinterlegt.");

        UseKey(keyNumber, match);
        return _key;
    }

    /// <summary>
    /// Schlüsselnummern gehören zu einem Übertragungsweg: berücksichtigt werden nur Wege der Rolle dieser
    /// Verbindung (Empfangsport), damit Freigabe, Betriebsart und Abfragezyklus des richtigen Wegs gelten.
    /// </summary>
    private List<(TransmitterConfig Transmitter, PathConfig Path)> KeyCandidates(ushort keyNumber) =>
        core.FindByKeyNumber(keyNumber, Role).Where(c => c.Path.Role == Role).ToList();

    private void UseKey(ushort keyNumber, (TransmitterConfig Transmitter, PathConfig Path) match)
    {
        KeyNumber = keyNumber;
        _key = match.Path.Key;
        Transmitter = match.Transmitter;
        Path = match.Path;
    }

    /// <summary>
    /// Schlüsselnummern sind objektbezogen: Nutzen mehrere Objekte dieselbe Nummer, entscheidet das erste Telegramm.
    /// Passend ist nur der Schlüssel, mit dem es fehlerfrei entschlüsselt (Prüfsumme) und als SYNC-Response auf
    /// unseren Zähler antwortet (RC = TC + 1). Bei nur einem Kandidaten null – dann gilt der normale Weg mit Diagnose.
    /// </summary>
    private S2Frame? SelectKeyByTrial(ushort keyNumber, byte[] block)
    {
        var candidates = KeyCandidates(keyNumber).Where(c => c.Path.Key is { Length: 16 }).ToList();
        if (candidates.Count <= 1) return null;

        foreach (var c in candidates)
        {
            S2Frame frame;
            try { frame = S2Codec.Decode(keyNumber, block, c.Path.Key); }
            catch (S2FrameException) { continue; }
            if (frame.Ik != Ik.SyncResponse || frame.Rc != unchecked(_myTc + 1)) continue;

            UseKey(keyNumber, c);
            TraceLine("··", $"Schlüsselnummer {keyNumber} ist {candidates.Count} Objekten zugeordnet – Schlüssel von {c.Transmitter.SiteName} passt");
            return frame;
        }
        TraceLine("!!", $"Schlüsselnummer {keyNumber}: keiner der {candidates.Count} hinterlegten Schlüssel passt ({string.Join(", ", candidates.Select(c => c.Transmitter.SiteName))}).");
        throw new S2FrameException($"Schlüsselnummer {keyNumber}: keiner der {candidates.Count} hinterlegten Schlüssel passt.");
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

    // ------------------------------------------------------------------ Protokollablauf

    private async Task ProtocolLoopAsync(CancellationToken ct)
    {
        // 1. Synchronisation (S2 9.5)
        _myTc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        await SendAsync(new S2Frame(0, _myTc, 0, Ik.SyncRequest, [0x01]), ct);

        S2Frame? sync = null;
        var syncDeadline = time.GetUtcNow() + TimeSpan.FromSeconds(options.SyncTimeoutSeconds);
        while (sync is null)
        {
            var remaining = syncDeadline - time.GetUtcNow();
            var frame = remaining > TimeSpan.Zero ? await ReceiveAsync(remaining, ct) : null;
            if (frame is null) throw new SessionTimeoutException("Keine SYNC-Response (IK 02) von der ÜE.");
            if (frame.Ik == Ik.SyncResponse && frame.Rc == unchecked(_myTc + 1)) sync = frame;
            else logger.LogDebug("VdS {Remote}: Telegramm {Ik} vor SYNC-Response verworfen", Remote, frame.Ik);
        }
        _peerTc = sync.Tc;

        if (Transmitter is not null)
            await OnIdentifiedAsync(ct);

        // 2. Request/Response bzw. Datenaustausch (S2 9.6, 9.7)
        var connectedAt = time.GetUtcNow();
        bool dataExchanged = false;
        bool releaseSent = false;
        var next = NewFrame(Ik.Poll, []);
        while (true)
        {
            await SendAsync(next, ct);
            var frame = await ReceiveResponseAsync(ct);
            bool spontaneousFrame = false;

            while (true)
            {
                // Nicht identifizierte Gegenstellen dürfen die Verbindung nicht beliebig lange halten.
                if (Transmitter is null && ++_unidentifiedTelegrams > options.UnidentifiedMaxTelegrams)
                    throw new ProtocolViolationException(
                        $"ÜE nach {options.UnidentifiedMaxTelegrams} Telegrammen nicht identifiziert – Verbindung beendet.");

                var result = await HandleAsync(frame, ct);
                dataExchanged |= result.HadData;

                if (result.EndRequested && Mode == ConnectionMode.Standing && !releaseSent)
                {
                    // Stehender Weg: Telenot comXline hängt auch bei stehender Verbindung Satztyp FF an ihre Daten an
                    // und sendet danach weiter. Ein Abbau würde die ÜE die Meldung endlos wiederholen lassen –
                    // daher nur quittieren und die Verbindung halten.
                    result.EndRequested = false;
                    TraceLine("··", "Satztyp FF der ÜE bei stehender Verbindung – Verbindung bleibt bestehen");
                }

                EnqueueReplies(result.Replies);

                if (result.EndRequested)
                {
                    if (releaseSent && _pendingReplies.Count == 0)
                    {
                        // ÜE bestätigt unsere Trennfreigabe – Abbau erfolgt durch die ÜE.
                        _closeDetails = "Bedarfsgesteuerte Verbindung beendet (Satztyp FF bestätigt).";
                        await ReceiveAsync(TimeSpan.FromSeconds(options.ResponseTimeoutSeconds), ct);
                        return;
                    }

                    if (PendingRepliesFit(reserve: 2))
                    {
                        // ÜE benötigt die Verbindung nicht mehr – offene Quittungen mit FF bestätigen, Abbau durch
                        // die ÜE (VdS 2465 8.2.32). Gilt auch, wenn die ÜE auf unsere Trennfreigabe noch neue
                        // Meldungen mit FF schickt (Telenot comXline) – ohne Quittung würde sie diese wiederholen.
                        var payload = VdsRecords.Build([.. TakePendingReplies(), new VdsRecord(RecordType.EndOfConnection, [])]);
                        await SendAsync(NewFrame(Ik.Data, payload), ct);
                        _closeDetails = releaseSent
                            ? "Bedarfsgesteuerte Verbindung beendet (Satztyp FF bestätigt)."
                            : "Verbindung von der ÜE nicht mehr benötigt (Satztyp FF).";
                        await ReceiveAsync(TimeSpan.FromSeconds(options.ResponseTimeoutSeconds), ct);
                        return;
                    }

                    // Quittungen passen nicht in ein Telegramm: zuerst ohne FF quittieren, die Trennfreigabe
                    // folgt nach der letzten Quittung.
                    releaseSent = false;
                    next = NewFrame(Ik.Data, VdsRecords.Build(TakePendingReplies()));
                    break;
                }

                if (result.ReplyIk is { } replyIk)
                {
                    next = NewFrame(replyIk, []);
                    break;
                }
                if (_pendingReplies.Count > 0)
                {
                    // Quittung unmittelbar als nächstes Telegramm (Fenstergröße 1). Hat die ÜE nach unserer
                    // Trennfreigabe noch Daten gesendet, wird nach den Quittungen erneut freigegeben.
                    releaseSent = false;
                    next = NewFrame(Ik.Data, VdsRecords.Build(TakePendingReplies()));
                    break;
                }

                next = NewFrame(Ik.Poll, []);
                if (result.HadData || spontaneousFrame) break;

                if (Mode == ConnectionMode.OnDemand && !releaseSent &&
                    (dataExchanged || time.GetUtcNow() - connectedAt > TimeSpan.FromSeconds(options.OnDemandIdleTimeoutSeconds)))
                {
                    // Bedarfsgesteuert: keine weiteren Daten – Trennfreigabe mit Satztyp FF (TAS/Honeywell erwarten dies).
                    next = NewFrame(Ik.Data, VdsRecords.Build([new VdsRecord(RecordType.EndOfConnection, [])]));
                    releaseSent = true;
                    break;
                }
                if (releaseSent)
                {
                    _closeDetails = "Bedarfsgesteuerte Verbindung beendet (Trennfreigabe nicht bestätigt).";
                    return;
                }

                // Ruhephase bis zum nächsten Abfragezyklus t1. Hat die ÜE eine Meldung, darf sie vorzeitig
                // selbst eine Anfrage senden (z. B. TAS „Abfrage TO“) – diese wird sofort beantwortet.
                var spontaneous = await ReceiveAsync(IdleDelay, ct);
                if (spontaneous is null || !IsExpected(spontaneous)) break;
                frame = spontaneous;
                spontaneousFrame = true;
            }
        }
    }

    /// <summary>Abfragezyklus t1: stehend aus der Wegkonfiguration, sonst kurz (bedarfsgesteuert bzw. noch unbekannt).</summary>
    private TimeSpan IdleDelay => Mode == ConnectionMode.Standing && Path is not null
        ? TimeSpan.FromSeconds(Math.Max(1, Path.PollIntervalSeconds))
        : TimeSpan.FromMilliseconds(options.OnDemandPollMilliseconds);

    private S2Frame NewFrame(Ik ik, byte[] payload) => new(KeyNumber, unchecked(_myTc + 1), unchecked(_peerTc + 1), ik, payload);

    /// <summary>Antworten in aufsteigender Satztyp-Reihenfolge (VdS 2465 8.4) einreihen; gleiche Satztypen behalten ihre Folge.</summary>
    private void EnqueueReplies(List<VdsRecord> replies)
    {
        foreach (var r in replies.OrderBy(r => r.Type))
            _pendingReplies.Enqueue(r);
    }

    private bool PendingRepliesFit(int reserve) =>
        _pendingReplies.Sum(r => r.Data.Length + 2) + reserve <= S2Frame.MaxPayload;

    /// <summary>
    /// Entnimmt so viele Antworten, wie in ein Telegramm passen (max. 255 Byte Nutzdaten); der Rest folgt in
    /// den nächsten Telegrammen. So scheitert das Senden nie an der Länge – auch nicht nach dem Speichern.
    /// </summary>
    private List<VdsRecord> TakePendingReplies()
    {
        var chunk = new List<VdsRecord>();
        int size = 0;
        while (_pendingReplies.TryPeek(out var r))
        {
            int length = r.Data.Length + 2;
            if (length > S2Frame.MaxPayload)
            {
                _pendingReplies.Dequeue();
                logger.LogWarning("VdS {Remote}: Antwortsatz {Type:X2}H zu lang ({Length} Byte) – verworfen", Remote, r.Type, length);
                continue;
            }
            if (size + length > S2Frame.MaxPayload) break;
            chunk.Add(_pendingReplies.Dequeue());
            size += length;
        }
        if (_pendingReplies.Count > 0)
            TraceLine("··", $"Antwort zu lang für ein Telegramm – {_pendingReplies.Count} Sätze folgen im nächsten Telegramm");
        return chunk;
    }

    private async Task SendAsync(S2Frame frame, CancellationToken ct)
    {
        _myTc = frame.Tc;
        _lastSent = S2Codec.Encode(frame, frame.KeyNumber == 0 ? null : _key, options.EncryptedBlockLength);
        logger.LogTrace("VdS {Remote} -> {Ik} TC={Tc:X8} RC={Rc:X8}", Remote, frame.Ik, frame.Tc, frame.Rc);
        TraceLine("->", Describe(frame));
        await _stream!.WriteAsync(_lastSent, ct);
    }

    /// <summary>S2 6.3.1: unbekannte Schlüsselnummer mit unverschlüsseltem Request/Response und K = FFFF melden.</summary>
    private async Task SendUnknownKeyResponseAsync()
    {
        try
        {
            var frame = new S2Frame(UnknownKeyNumber, unchecked(_myTc + 1), 0, Ik.Poll, []);
            TraceLine("->", "unbekannte Schlüsselnummer – " + Describe(frame) + " (unverschlüsselt, K = FFFF)");
            await _stream!.WriteAsync(S2Codec.EncodeUnencryptedWithKeyNumber(frame));
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // Verbindung bereits getrennt
        }
    }

    /// <summary>
    /// Wartet auf die Antwort zum zuletzt gesendeten Telegramm. Ungültige Zählerstände werden verworfen,
    /// nach Ablauf von t2 wird das Telegramm unverändert wiederholt, nach n1 Wiederholungen abgebaut.
    /// </summary>
    private async Task<S2Frame> ReceiveResponseAsync(CancellationToken ct)
    {
        // VdS 2471 A.13.7: t2 < t1
        var t2 = TimeSpan.FromSeconds(Mode == ConnectionMode.Standing
            ? Math.Max(1, Math.Min(options.ResponseTimeoutSeconds, (int)IdleDelay.TotalSeconds - 1))
            : options.ResponseTimeoutSeconds);
        var t3 = Mode == ConnectionMode.Standing && Path is not null
            ? TimeSpan.FromSeconds(Path.StandingTimeoutSeconds)
            : TimeSpan.MaxValue;
        int repetitions = 0;
        var deadline = time.GetUtcNow() + t2;

        while (true)
        {
            var remaining = deadline - time.GetUtcNow();
            var frame = remaining > TimeSpan.Zero ? await ReceiveAsync(remaining, ct) : null;
            if (frame is not null)
            {
                if (IsExpected(frame)) return frame;
                continue;
            }

            var silent = time.GetUtcNow().UtcDateTime - LastTrafficUtc;
            if (repetitions >= options.Retries || silent >= t3)
                throw new SessionTimeoutException(
                    $"Keine Antwort der ÜE seit {silent.TotalSeconds:0} s ({repetitions} Wiederholungen) – Verbindungsüberwachung ausgelöst.");

            repetitions++;
            logger.LogDebug("VdS {Remote}: keine Antwort innerhalb t2, Wiederholung {Repetition}", Remote, repetitions);
            TraceLine("->", $"keine Antwort innerhalb t2 = {t2.TotalSeconds:0} s – Wiederholung {repetitions} (unverändert)");
            await _stream!.WriteAsync(_lastSent, ct);
            deadline = time.GetUtcNow() + t2;
        }
    }

    /// <summary>Zählerprüfung nach S2 6.3.5 / 9.4.1.</summary>
    private bool IsExpected(S2Frame frame)
    {
        uint rcDelta = unchecked(frame.Rc - _myTc);
        if (rcDelta > 1)
            throw new ProtocolViolationException(
                $"Empfangszähler außerhalb des zulässigen Bereichs (RC={frame.Rc:X8}, gesendeter TC={_myTc:X8}).");
        if (rcDelta == 0)
        {
            logger.LogDebug("VdS {Remote}: Telegramm mit RC = TC (Wiederholung) verworfen", Remote);
            return false;
        }
        if (frame.Tc != unchecked(_peerTc + 1))
        {
            logger.LogDebug("VdS {Remote}: Telegramm mit unerwartetem TC={Tc:X8} verworfen", Remote, frame.Tc);
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ Auswertung

    private sealed class HandleResult
    {
        public List<VdsRecord> Replies { get; } = [];
        public Ik? ReplyIk { get; set; }
        public bool HadData { get; set; }
        public bool EndRequested { get; set; }
    }

    private async Task<HandleResult> HandleAsync(S2Frame frame, CancellationToken ct)
    {
        _peerTc = frame.Tc;
        var result = new HandleResult();

        if (frame.Pk != S2Frame.PkVds2465)
        {
            result.ReplyIk = Ik.PkUnknown;
            return result;
        }

        switch (frame.Ik)
        {
            case Ik.Poll:
                break;
            case Ik.Data:
                await ProcessRecordsAsync(frame, result, ct);
                break;
            case Ik.IkUnknown:
            case Ik.PkUnknown:
                logger.LogWarning("VdS {Remote}: ÜE meldet {Ik}", Remote, frame.Ik);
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

        string? ident = null, text = null, manufacturer = null;
        DateTime? stamp = null;
        bool test = false;
        var messages = new List<VdsMessage>();
        var blockStates = new List<(int Line, bool Active)>();
        var answeredRequests = new HashSet<byte>();
        bool unknownTypeReported = false;

        foreach (var r in records)
        {
            switch (r.Type)
            {
                case RecordType.IdentNumber: ident = VdsRecords.DecodeIdent(r.Data); break;
                case RecordType.Text: text = VdsRecords.DecodeText(r.Data); break;
                case RecordType.Manufacturer:
                    var name = VdsRecords.DecodeText(r.Data).Trim();
                    if (name.Length > 0) manufacturer = name;
                    break;
                case RecordType.DateTime: stamp = VdsRecords.DecodeDateTime(r.Data); break;
                case RecordType.TestMessage: test = true; break;
                case RecordType.EndOfConnection: result.EndRequested = true; break;
                case RecordType.Message or RecordType.MessageNoAck or RecordType.Status:
                    if (VdsMessage.Parse(r) is { } m) messages.Add(m);
                    break;
                case BlockStatus.Block or BlockStatus.BlockAll:
                    blockStates.AddRange(BlockStatus.Inputs(r));
                    break;
                case RecordType.Request:
                    // Je angefragtem Satztyp nur eine Antwort
                    if (answeredRequests.Add(RequestedType(r)))
                        result.Replies.Add(AnswerRequest(r));
                    break;
                case RecordType.Error:
                    logger.LogWarning("VdS {Remote}: Fehlersatz der ÜE {Data}", Remote, Convert.ToHexString(r.Data));
                    break;
                default:
                    // Unbekannte Satztypen: ein Fehlersatz je Telegramm genügt (nennt den ersten unbekannten Typ)
                    if (!RecordType.IsKnown(r.Type) && !unknownTypeReported)
                    {
                        unknownTypeReported = true;
                        result.Replies.Add(new VdsRecord(RecordType.Error, [0x00, ErrorCode.UnknownRecordType, r.Type]));
                    }
                    break;
            }
        }

        if (ident is not null)
            await IdentifyAsync(ident, ct);

        // Herstellerkennung 51H (z. B. „TNT comXline 3516-2 GSM V32.75“) als Geräteinformation, je Verbindung einmal
        if (manufacturer is not null && Transmitter is { } device && manufacturer != _reportedManufacturer)
        {
            _reportedManufacturer = manufacturer;
            await core.ReportDeviceInfoAsync(device.SiteId, manufacturer, null, ct);
        }

        if (messages.Count == 0 && blockStates.Count == 0 && !test)
        {
            result.HadData = result.Replies.Count > 0;
            return;
        }
        result.HadData = true;
        var raw = Convert.ToHexString(frame.Payload);

        if (Transmitter is null)
        {
            if (!_unknownReported)
            {
                _unknownReported = true;
                await core.ReportProblemAsync(new ModuleProblem(ModuleId, EventKind.UnknownTransmitter,
                    "Meldung von nicht identifizierter ÜE abgewiesen (keine Identnummer übertragen).", Remote: Remote, Raw: raw), ct);
            }
            result.Replies.Add(NegativeAck());
            result.Replies.Add(new VdsRecord(RecordType.Request, [0x00, RecordType.IdentNumber]));
            return;
        }

        var signals = messages.Select(m => new LineSignal(
            m.LineNumber,
            m.Active,
            m.IsArmStateCode ? m.Active : null,
            text,
            m.Describe(),
            m.IsDeviceMessage,
            StatusOnly: m.Type == RecordType.Status,
            MessageCode: m.MessageCode,
            DeviceCondition: m.IsDeviceMessage && (m.IsFault || m.Address == 0) && !m.IsArmStateCode && !m.IsInformation
                ? $"{m.AddressExtension:X2}:{m.Address}:{m.BaseCode:X2}"
                : null,
            Area: m.Area,
            IsInformation: m.IsInformation)).ToList();
        signals.AddRange(blockStates.Select(b => new LineSignal(b.Line, b.Active, null, null, "Blockstatus", StatusOnly: true)));

        DateTimeOffset? txTime = null;
        if (stamp is { } s)
        {
            // Zeitstempel am Rand des darstellbaren Bereichs (UTC vor Jahr 1 bzw. nach 9999) verwerfen statt abbrechen
            try { txTime = new DateTimeOffset(s, TimeZoneInfo.Local.GetUtcOffset(s)); }
            catch (ArgumentException) { txTime = null; }
        }

        try
        {
            await core.SubmitAsync(new IncomingMessage(ModuleId, Transmitter.SiteId, Role, Remote, txTime, test, signals, raw), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ohne gesicherte Speicherung keine Quittung – die ÜE wiederholt die Meldung.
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
        // Sortierung in aufsteigender Satztyp-Reihenfolge (VdS 2465 8.4) beim Einreihen (EnqueueReplies)
    }

    private static byte RequestedType(VdsRecord request) => request.Data.Length > 0 ? request.Data[^1] : (byte)0;

    /// <summary>Abfrage (Satztyp 10H) der ÜE beantworten: unterstützte Satztypen, sonst „nicht erfüllbar“.</summary>
    private static VdsRecord AnswerRequest(VdsRecord request)
    {
        byte requested = RequestedType(request);
        return requested == RecordType.SupportedTypes
            ? new VdsRecord(RecordType.SupportedTypes, [0x00, .. RecordType.SupportedByReceiver])
            : new VdsRecord(RecordType.Error, [0x00, ErrorCode.NotPossible]);
    }

    private static VdsRecord NegativeAck() => new(RecordType.Error, [0x00, ErrorCode.NegativeAck]);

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

    // ------------------------------------------------------------------ Diagnose

    private void TraceLine(string direction, string text)
    {
        if (trace is not { IsEnabled: true }) return;
        var site = Transmitter?.SiteName ?? (KeyNumber != 0 ? $"Schlüssel {KeyNumber}" : null);
        trace.Write(ModuleId, Id, Remote, site, direction, text);
    }

    internal static string Describe(S2Frame f)
    {
        var head = $"{f.Ik} [{(f.KeyNumber == 0 ? "unverschl." : $"Schlüssel {f.KeyNumber}")}] TC={f.Tc:X8} RC={f.Rc:X8} PK={f.Pk:X2} L={f.Payload.Length}";
        if (f.Payload.Length == 0) return head;
        try
        {
            var records = VdsRecords.Parse(f.Payload).Select(r =>
            {
                var text = r.Type switch
                {
                    RecordType.Message or RecordType.Acknowledge or RecordType.MessageNoAck or RecordType.Status => VdsMessage.Parse(r)?.Describe(),
                    RecordType.DateTime => VdsRecords.DecodeDateTime(r.Data)?.ToString("dd.MM.yyyy HH:mm:ss"),
                    RecordType.Text => $"\"{VdsRecords.DecodeText(r.Data)}\"",
                    RecordType.Manufacturer => $"Hersteller \"{VdsRecords.DecodeText(r.Data).Trim()}\"",
                    RecordType.IdentNumber => "Identnummer " + VdsRecords.DecodeIdent(r.Data),
                    RecordType.TestMessage => "Testmeldung",
                    RecordType.TestAcknowledge => "Quittung Testmeldung",
                    RecordType.EndOfConnection => "Verbindungsende",
                    _ => null,
                };
                return text is null ? $"[{r.Type:X2}H {Convert.ToHexString(r.Data)}]" : $"[{r.Type:X2}H {Convert.ToHexString(r.Data)} = {text}]";
            });
            return $"{head} | {string.Join(" ", records)}";
        }
        catch (Exception ex) when (ex is S2FrameException or ArgumentException or IndexOutOfRangeException)
        {
            return $"{head} | Sätze nicht lesbar: {Convert.ToHexString(f.Payload)}";
        }
    }

    /// <summary>Prüft bei Prüfsummenfehlern, ob der Schlüssel in umgekehrter Bytereihenfolge passt.</summary>
    internal static string DiagnoseKey(ushort keyNumber, byte[] block, byte[] key)
    {
        try
        {
            S2Codec.Decode(keyNumber, block, key.Reverse().ToArray());
            return "Diagnose: Entschlüsselung gelingt mit dem Schlüssel in umgekehrter Bytereihenfolge – bitte an die Entwicklung melden.";
        }
        catch (S2FrameException)
        {
            return "Diagnose: auch mit umgekehrter Bytereihenfolge nicht entschlüsselbar – vermutlich anderer Schlüssel.";
        }
    }
}

internal sealed class SessionTimeoutException(string message) : Exception(message);

internal sealed class ProtocolViolationException(string message) : Exception(message);

internal sealed class UnknownKeyException(string message) : Exception(message);
