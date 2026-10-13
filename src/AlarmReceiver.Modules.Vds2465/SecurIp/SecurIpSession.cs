using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Modules.Vds2465.Protocol;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Modules.Vds2465.SecurIp;

/// <summary>
/// Empfangsseitige (AE) Sitzung nach VdS 2465-2 (VdS-SecurIP) mit Satztypen nach VdS 2465-3.
/// <para>
/// Ablauf (VdS 2465-2 8.1): Sync Request (IK 01H, unverschlüsselt, mit Prä-IV) → Sync Response (IK 02H, mit
/// MASTER_KEY bzw. bei Erstinbetriebnahme INIT_KEY) → bei Erstinbetriebnahme MASTER_KEY_SEND/CONFIRM und Abbau,
/// sonst SESSION_KEY_SEND/CONFIRM → Uhrzeitsynchronisation (IK 04H mit Satz 50H) → Polling mit Mitteilung der
/// Überwachungszeit → Meldungserlaubnis. Die Verschlüsselung ist über alle Telegramme einer Verbindung verkettet
/// (CBC, VdS 2465-2 7), und zwar je Richtung: Jede Seite verschlüsselt mit dem letzten Chiffreblock ihres eigenen
/// vorigen Telegramms und entschlüsselt mit dem letzten Chiffreblock des vorigen Telegramms der Gegenseite; beide
/// Ketten beginnen mit dem aus dem Prä-IV abgeleiteten IV (mit Telenot comXline verifiziert).
/// </para>
/// </summary>
internal sealed class SecurIpSession(
    TcpClient client,
    ReceiverEndpoint endpoint,
    IAlarmCore core,
    SecurIpOptions options,
    ILogger logger,
    TimeProvider time,
    Action<ITcpReceiverSession> onIdentified,
    TelegramTrace? trace = null,
    Func<int, bool>? primaryConnected = null) : ITcpReceiverSession
{
    private const string ModuleId = SecurIpModule.ModuleId;

    private readonly Channel<SecurIpRaw> _incoming = Channel.CreateBounded<SecurIpRaw>(16);
    private readonly CancellationTokenSource _cts = new();
    private NetworkStream? _stream;

    private uint _myTc;
    private uint _peerTc;
    private long _identifier;
    private byte[]? _key;
    private byte[]? _previousKey;
    private byte[] _ivSend = new byte[16];
    private byte[] _ivReceive = new byte[16];
    private byte[] _preIv = [];
    private byte[] _initialIv = [];
    private byte[] _syncResponseLastBlock = [];
    private byte[]? _baseKey;
    private byte[] _lastSent = [];
    private byte[]? _lastReceivedBlock;
    private readonly List<VdsRecord> _outbox = [];

    private DateTime _sessionKeySince;
    private int _telegramPairs;
    private DateTime _lastTimeSync;
    private DateTimeOffset? _timeSyncSent;
    private bool _permitted;
    private bool _reportedEstablished;
    private ConnectionReportKind _closeKind = ConnectionReportKind.Closed;
    private string? _closeDetails;
    private bool _faulted;
    private bool _pathMismatchReported;
    private bool _usingPrimaryTiming;
    private string? _deviceId, _uuid, _features;

    public Guid Id { get; } = Guid.NewGuid();
    public string Remote { get; } = client.Client.RemoteEndPoint?.ToString() ?? "?";
    public string Local { get; } = client.Client.LocalEndPoint?.ToString() ?? "?";
    public DateTime ConnectedUtc { get; } = time.GetUtcNow().UtcDateTime;
    public DateTime LastTrafficUtc { get; private set; } = time.GetUtcNow().UtcDateTime;
    public PathRole Role => endpoint.Role;
    public TransmitterConfig? Transmitter { get; private set; }
    public PathConfig? Path { get; private set; }

    private ConnectionMode Mode => Path?.Mode ?? ConnectionMode.OnDemand;

    public ModuleConnection Snapshot() =>
        new(Id, Remote, Local, Role, Transmitter?.SiteId, Transmitter?.SiteName, true, ConnectedUtc, LastTrafficUtc);

    public void Abort(string reason)
    {
        _closeDetails = reason;
        _cts.Cancel();
    }

    // ------------------------------------------------------------------ Lebenszyklus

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
            await ProtocolAsync(ct);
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
            logger.LogWarning("SecurIP {Remote}: {Message}", Remote, ex.Message);
        }
        catch (Exception ex) when (ex is S2FrameException or ProtocolViolationException)
        {
            _faulted = true;
            _closeDetails = ex.Message;
            logger.LogWarning("SecurIP {Remote}: {Message}", Remote, ex.Message);
            await core.ReportProblemAsync(new ModuleProblem(ModuleId, EventKind.ProtocolError, ex.Message, Transmitter?.SiteId, Remote), CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ChannelClosedException or ObjectDisposedException)
        {
            _closeDetails = ex.InnerException?.Message ?? ex.Message;
            logger.LogInformation("SecurIP {Remote}: Verbindung beendet: {Message}", Remote, _closeDetails);
        }
        catch (Exception ex)
        {
            _closeDetails = ex.Message;
            _faulted = true;
            logger.LogError(ex, "SecurIP {Remote}: unerwarteter Fehler", Remote);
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

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var raw = await SecurIpCodec.ReadRawAsync(_stream!, ct);
                if (raw is null) break;
                LastTrafficUtc = time.GetUtcNow().UtcDateTime;
                await _incoming.Writer.WriteAsync(raw, ct);
            }
            _incoming.Writer.TryComplete(new IOException("Verbindung von der Gegenstelle beendet."));
        }
        catch (Exception ex)
        {
            _incoming.Writer.TryComplete(ex);
        }
    }

    // ------------------------------------------------------------------ Anmeldeverfahren

    private async Task ProtocolAsync(CancellationToken ct)
    {
        // 1. Sync Request mit Prä-IV (unverschlüsselt, Identifikator 0)
        _myTc = RandomCounter();
        var preIv = SecurIpCrypto.CreatePreIv(time.GetUtcNow().UtcDateTime);
        await SendUnencryptedAsync(0, SecurIpIk.SyncRequest, preIv, ct);

        var raw = await ReceiveRawAsync(TimeSpan.FromSeconds(options.SyncTimeoutSeconds), ct)
            ?? throw new SessionTimeoutException("Keine Sync Response (IK 02H) von der ÜE.");

        // 2. Identifikator auswerten
        var t = core.FindBySecurIpIdentifier(raw.Identifier);
        if (t?.SecurIp is not { } credentials || (credentials.MasterKey is null && credentials.InitKey is null))
        {
            await RejectUnknownIdentifierAsync(raw.Identifier, ct);
            return;
        }

        _identifier = raw.Identifier;
        Transmitter = t; // für Fehlermeldungen und Mitschnitt; Meldungserlaubnis erst nach vollständiger Anmeldung
        if (raw.EncryptionType == EncryptionType.None)
        {
            // Nur der Sync Request ist unverschlüsselt; eine unverschlüsselte Sync Response würde eine Anmeldung bzw.
            // Erstinbetriebnahme ohne Kenntnis des Schlüssels erlauben.
            TraceLine("!!", "Sync Response unverschlüsselt – abgewiesen");
            throw new S2FrameException($"Sync Response von {t.SiteName} unverschlüsselt (Verschlüsselungsart 00H) – abgewiesen.");
        }

        // MASTER_KEY zuerst; ist zusätzlich noch der INIT_KEY hinterlegt, hat die ÜE die letzte Erstinbetriebnahme
        // womöglich nicht übernommen – dann wird sie mit dem INIT_KEY wiederholt (VdS 2465-2 9.1).
        var (sync, baseKey, iv) = TryDecodeSync(raw, credentials.MasterKey, preIv) is { } m
            ? (m.Frame, credentials.MasterKey!, m.Iv)
            : TryDecodeSync(raw, credentials.InitKey, preIv) is { } i
                ? (i.Frame, credentials.InitKey!, i.Iv)
                : (null, credentials.MasterKey ?? credentials.InitKey!, null);
        bool commissioning = baseKey != credentials.MasterKey;
        if (sync is null || iv is null)
        {
            var keyName = credentials.MasterKey is null ? "INIT_KEY" : credentials.InitKey is null ? "MASTER_KEY" : "MASTER_KEY bzw. INIT_KEY";
            var hint = DiagnoseSyncResponse(raw, baseKey, preIv);
            TraceLine("!!", $"Sync Response nicht entschlüsselbar ({keyName}): {hint}");
            throw new S2FrameException($"Sync Response von {t.SiteName} nicht entschlüsselbar – {keyName} stimmt nicht mit der ÜE überein. {hint}".Trim());
        }
        if (commissioning && credentials.MasterKey is not null)
            TraceLine("··", "Sync Response mit dem INIT_KEY statt dem MASTER_KEY – die ÜE hat den MASTER_KEY nicht übernommen, Erstinbetriebnahme wird wiederholt");
        (_preIv, _initialIv, _baseKey, _syncResponseLastBlock) = (preIv, iv, baseKey, raw.LastCipherBlock);
        _key = baseKey;
        _lastReceivedBlock = raw.Block;
        TraceLine("<-", Describe(sync, raw.EncryptionType));
        if (sync.Ik != SecurIpIk.SyncResponse)
            throw new ProtocolViolationException($"Sync Response erwartet, IK {sync.Ik:X2}H empfangen.");
        if (sync.Pk != SecurIpFrame.PkVds24652)
            throw new ProtocolViolationException($"Protokollkennung {sync.Pk:X2}H wird nicht unterstützt (nur 03H).");
        if (sync.Rc != unchecked(_myTc + 1))
            throw new ProtocolViolationException("Empfangszähler der Sync Response ungültig.");

        // Verkettung je Richtung: Jede Seite setzt ihre eigene CBC-Kette fort (IV des nächsten Telegramms = letzter
        // Chiffreblock des eigenen vorigen Telegramms); beide Ketten beginnen mit dem aus dem Prä-IV abgeleiteten IV.
        // Mit Telenot comXline (FW 31) am 03.10.2026 so verifiziert.
        _peerTc = sync.Tc;
        _ivSend = iv;
        _ivReceive = raw.LastCipherBlock;
        Path = t.Path(Role);
        int sessionKeyLength = sync.Payload.Length > 0 && sync.Payload[0] == EncryptionType.Aes256 ? 32 : 16;

        if (!t.Enabled)
            throw new ProtocolViolationException($"Objekt {t.SiteName} ist deaktiviert – Verbindung abgewiesen.");
        if (!commissioning && (Path is null || !Path.Enabled))
            throw new ProtocolViolationException($"Objekt {t.SiteName}: Übertragungsweg {Role} ist nicht konfiguriert oder deaktiviert.");

        // 3. Verzögerung gegen das Durchprobieren von Identifikatoren (VdS 2465-2 8.2)
        await DelayAfterSyncAsync(ct);

        if (commissioning)
        {
            await CommissionAsync(t, ct);
            return;
        }

        // 4. SESSION_KEY aushandeln (VdS 2465-2 8.1)
        await ChangeSessionKeyAsync(sessionKeyLength, ct);

        // Erste Anmeldung mit dem MASTER_KEY: erst jetzt ist sicher, dass die ÜE ihn übernommen hat.
        if (credentials.InitKey is not null)
            await CompleteCommissioningAsync(t, credentials.MasterKey!, ct);

        // 5. Uhrzeitsynchronisation, Geräteidentifikation (VdS 2465-2 6.9, VdS 2465-3 4.2.1)
        await SendTimeSyncAsync(ct);
        var timeResponse = await ReceiveResponseAsync(ct);
        var initial = await HandleAsync(timeResponse, ct);

        // 6. Mitteilung der Überwachungszeit → Meldungserlaubnis
        _outbox.AddRange(initial.Replies);
        var next = _outbox.Count > 0 ? (SecurIpIk.Data, TakeReplies()) : (SecurIpIk.Poll, PollPayload());
        await SendAsync(next.Item1, next.Item2, ct);
        var frame = await ReceiveResponseAsync(ct);

        _permitted = true;
        onIdentified(this);
        _reportedEstablished = true;
        await core.ReportConnectionAsync(new ConnectionReport(ModuleId, Id, t.SiteId, Role, Mode,
            ConnectionReportKind.Established, Remote, LastTrafficUtc,
            $"VdS-SecurIP, SESSION_KEY AES-{sessionKeyLength * 8}"), ct);

        await MainLoopAsync(frame, sessionKeyLength, ct);
    }

    /// <summary>Unbekannter Identifikator: verzögert unverschlüsselten Sync Request mit FFFFFFFFFFFFH senden und trennen (8.5.1).</summary>
    private async Task RejectUnknownIdentifierAsync(long identifier, CancellationToken ct)
    {
        await DelayAfterSyncAsync(ct);
        await SendUnencryptedAsync(SecurIpFrame.UnknownIdentifier, SecurIpIk.SyncRequest, new byte[16], ct);
        _closeDetails = $"Unbekannter Identifikator {identifier:X12}.";
        _faulted = true;
        TraceLine("!!", $"Unbekannter Identifikator {identifier:X12} – mit FFFFFFFFFFFFH abgewiesen (Identifikator im Objekt prüfen)");
        await core.ReportProblemAsync(new ModuleProblem(ModuleId, EventKind.UnknownTransmitter,
            $"VdS-SecurIP: unbekannter Identifikator {identifier:X12} bzw. keine Schlüssel hinterlegt.", Remote: Remote), ct);
    }

    /// <summary>
    /// Erstinbetriebnahme: MASTER_KEY erzeugen, mit INIT_KEY übertragen, Bestätigung abwarten (8.1, 9.1). Der
    /// MASTER_KEY wird schon vor dem Senden gespeichert und der INIT_KEY bleibt bis zur ersten Anmeldung mit dem
    /// MASTER_KEY erhalten: Bricht die Verbindung zwischen Übernahme in der ÜE und Bestätigung ab, meldet sich die ÜE
    /// mit dem MASTER_KEY an; hat sie ihn nicht übernommen, wird die Erstinbetriebnahme mit dem INIT_KEY wiederholt.
    /// </summary>
    private async Task CommissionAsync(TransmitterConfig t, CancellationToken ct)
    {
        var masterKey = SecurIpCrypto.GenerateKey(32, t.SecurIp!.InitKey);
        await core.StoreSecurIpMasterKeyAsync(t.SiteId, masterKey, ct);
        await SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyChange(KeyChangeCode.MasterKeySend, masterKey), ct);

        _previousKey = _key;
        _key = masterKey; // die Bestätigung wird bereits mit dem MASTER_KEY verschlüsselt
        var confirm = await ReceiveResponseAsync(ct);
        if (_key != masterKey) // Antwort noch mit dem INIT_KEY: Accept hat den Wechsel verworfen
            throw new ProtocolViolationException("MASTER_KEY_CONFIRM erwartet – die ÜE antwortet weiter mit dem INIT_KEY.");
        var (_, code, _) = confirm.Ik == SecurIpIk.KeyChange
            ? SecurIpCrypto.ParseKeyChange(confirm.Payload)
            : throw new ProtocolViolationException($"MASTER_KEY_CONFIRM erwartet, IK {confirm.Ik:X2}H empfangen.");
        if (code != KeyChangeCode.MasterKeyConfirm)
            throw new ProtocolViolationException($"MASTER_KEY_CONFIRM erwartet, Kennung {code:X2}H empfangen.");

        logger.LogInformation("SecurIP {Remote}: MASTER_KEY von {Site} bestätigt", Remote, t.SiteName);

        await SendAsync(SecurIpIk.Poll, PollPayload(), ct);
        _closeDetails = "MASTER_KEY übertragen – die ÜE verbindet sich neu mit dem MASTER_KEY, danach wird der INIT_KEY gelöscht.";
        try
        {
            await ReceiveRawAsync(TimeSpan.FromSeconds(options.ResponseTimeoutSeconds), ct);
        }
        catch (Exception ex) when (ex is IOException or ChannelClosedException)
        {
            // Abbau durch die ÜE erwartet
        }
    }

    /// <summary>SESSION_KEY senden und Bestätigung (bereits mit dem neuen Schlüssel) abwarten.</summary>
    private async Task ChangeSessionKeyAsync(int length, CancellationToken ct)
    {
        var sessionKey = SecurIpCrypto.GenerateKey(length, _key);
        await SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyChange(KeyChangeCode.SessionKeySend, sessionKey), ct);
        _previousKey = _key; // bis zur Bestätigung beibehalten (VdS 2465-2 8.1)
        _key = sessionKey;
        var confirm = await ReceiveResponseAsync(ct);
        // Accept verwirft den bisherigen Schlüssel und setzt Laufzeit und Zähler erst mit der Bestätigung zurück.
        if (_key != sessionKey || _previousKey is not null || !IsKeyConfirm(confirm, KeyChangeCode.SessionKeyConfirm))
            throw new ProtocolViolationException("SESSION_KEY_CONFIRM erwartet.");
    }

    /// <summary>Erste Anmeldung mit dem MASTER_KEY: INIT_KEY löschen, Erstinbetriebnahme abschließen.</summary>
    private async Task CompleteCommissioningAsync(TransmitterConfig t, byte[] masterKey, CancellationToken ct)
    {
        try
        {
            await core.CompleteSecurIpCommissioningAsync(t.SiteId, masterKey, ct);
            TraceLine("··", "Erste Anmeldung mit dem MASTER_KEY – Erstinbetriebnahme abgeschlossen, INIT_KEY gelöscht");
            logger.LogInformation("SecurIP {Remote}: Erstinbetriebnahme für {Site} abgeschlossen", Remote, t.SiteName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Kein Grund, die Verbindung abzuweisen: der INIT_KEY wird bei der nächsten Anmeldung gelöscht.
            logger.LogError(ex, "SecurIP {Remote}: INIT_KEY für {Site} konnte nicht gelöscht werden", Remote, t.SiteName);
        }
    }

    private static bool IsKeyConfirm(SecurIpFrame f, byte code) =>
        f.Ik == SecurIpIk.KeyChange && f.Payload.Length >= 3 && f.Payload[2] == code;

    /// <summary>
    /// Mit dem bisherigen Schlüssel entschlüsselbar, obwohl ein neuer gesendet wurde: Eine ÜE, die den Wechsel nicht
    /// übernommen hat, antwortet mit dem bisherigen Schlüssel – dann gilt dieser weiter. Bestätigt sie mit dem neuen
    /// Schlüssel, wird der bisherige verworfen; erst dann beginnen Laufzeit und Telegrammzähler des SESSION_KEY neu.
    /// </summary>
    private void TrackKeyChange(SecurIpFrame frame, bool withPreviousKey)
    {
        if (_previousKey is null) return;
        if (withPreviousKey)
        {
            TraceLine("!!", "Antwort noch mit dem bisherigen Schlüssel – Schlüsselwechsel von der ÜE nicht übernommen");
            logger.LogWarning("SecurIP {Remote}: Schlüsselwechsel von der ÜE nicht übernommen", Remote);
            (_key, _previousKey) = (_previousKey, null);
        }
        else if (IsKeyConfirm(frame, KeyChangeCode.SessionKeyConfirm) || IsKeyConfirm(frame, KeyChangeCode.MasterKeyConfirm))
        {
            _previousKey = null;
            _sessionKeySince = time.GetUtcNow().UtcDateTime;
            _telegramPairs = 0;
        }
    }

    /// <summary>Entschlüsselt die Sync Response mit dem aus dem Prä-IV abgeleiteten IV des Schlüssels.</summary>
    private static (SecurIpFrame Frame, byte[] Iv)? TryDecodeSync(SecurIpRaw raw, byte[]? key, byte[] preIv)
    {
        if (key is null) return null;
        var iv = SecurIpCrypto.DeriveIv(key, preIv);
        return TryDecode(raw, key, iv) is { } f ? (f, iv) : null;
    }

    // ------------------------------------------------------------------ Betrieb

    private async Task MainLoopAsync(SecurIpFrame frame, int sessionKeyLength, CancellationToken ct)
    {
        int extraPolls = 0;
        int idlePolls = 0;
        bool releaseSent = false;
        bool endRequested = false;
        bool spontaneous = false;

        while (true)
        {
            var result = await HandleAsync(frame, ct);
            _outbox.AddRange(result.Replies);
            if (result.HadData || result.ServiceRequest)
            {
                // Zufällige Anzahl zusätzlicher Pollingzyklen, damit Meldungen nicht erkennbar sind (8.7)
                extraPolls = Math.Max(extraPolls, RandomNumberGenerator.GetInt32(options.ExtraPollsMin, options.ExtraPollsMax + 1));
                idlePolls = 0;
            }

            if (releaseSent && !result.EndRequested)
            {
                // Die ÜE hat unsere Freigabe nicht mit FFH beantwortet (z. B. weil noch Meldungen anstanden):
                // Verbindung fortsetzen und frühestens nach weiteren Pollingzyklen erneut freigeben.
                releaseSent = false;
                idlePolls = 0;
            }

            if (result.EndRequested || endRequested)
            {
                // Verbindungsende (FFH, VdS 2465-3 4.2.27): ausstehende Quittungen werden trotzdem gesendet, FFH im
                // letzten Telegramm. Nach unserer eigenen Freigabe ist FFH der ÜE bereits die Bestätigung – dann nur
                // noch Quittungen (mit FFH), sofern die ÜE mit der Bestätigung Meldungen geschickt hat.
                endRequested = true;
                var replies = TakeReplies(EndRecordLength);
                if (_outbox.Count > 0)
                {
                    await SendAsync(SecurIpIk.Data, replies, ct);
                    frame = await ReceiveResponseAsync(ct);
                    continue;
                }
                if (!releaseSent || replies.Length > 0)
                    await SendAsync(SecurIpIk.Data, [.. replies, .. EndRecord()], ct);
                _closeDetails = "Bedarfsgesteuerte Verbindung beendet (Satztyp FFH).";
                await WaitForCloseAsync(ct);
                return;
            }

            (byte Ik, byte[] Payload) next;
            bool immediate = spontaneous || result.BlockStatusPending || extraPolls > 0 || _outbox.Count > 0 || result.ReplyIk is not null;
            spontaneous = false;

            if (result.ReplyIk is { } replyIk)
            {
                next = (replyIk, []);
            }
            else if (_outbox.Count > 0)
            {
                // Passen nicht alle Antwortsätze in ein Telegramm, folgen die übrigen in den nächsten (Quittungen sind
                // länger als die Meldungen, die sie quittieren).
                next = (SecurIpIk.Data, TakeReplies());
            }
            else
            {
                if (extraPolls > 0) extraPolls--;
                if (!immediate)
                {
                    idlePolls++;
                    if (Mode == ConnectionMode.OnDemand && !releaseSent && idlePolls >= options.OnDemandReleaseAfterPolls)
                    {
                        // Bedarfsgesteuert: Freigabe frühestens nach zehn Pollingzyklen (VdS 2465-3 4.2.27)
                        await SendAsync(SecurIpIk.Data, EndRecord(), ct);
                        releaseSent = true;
                        frame = await ReceiveResponseAsync(ct);
                        continue;
                    }

                    // Ruhephase: die ÜE darf einen Service Request (IK 07H) senden. Verworfene Telegramme
                    // (Wiederholungen) verlängern die Ruhephase.
                    SecurIpFrame? incoming = null;
                    while (incoming is null && await WaitIdleAsync(ct) is { } raw)
                        incoming = await AcceptAsync(raw, ct);
                    if (incoming is not null)
                    {
                        frame = incoming;
                        spontaneous = true;
                        continue;
                    }
                }

                if (SessionKeyDue())
                {
                    await RenewSessionKeyAsync(sessionKeyLength, ct);
                    frame = await ReceiveResponseAsync(ct);
                    continue;
                }
                if (TimeSyncDue())
                {
                    await SendTimeSyncAsync(ct);
                    frame = await ReceiveResponseAsync(ct);
                    continue;
                }
                next = (SecurIpIk.Poll, PollPayload());
            }

            await SendAsync(next.Ik, next.Payload, ct);
            frame = await ReceiveResponseAsync(ct);
        }
    }

    private TimeSpan IdleDelay => Mode == ConnectionMode.Standing && TimingPath is { } p
        ? TimeSpan.FromSeconds(Math.Max(1, p.PollIntervalSeconds))
        : TimeSpan.FromMilliseconds(options.OnDemandPollMilliseconds);

    /// <summary>
    /// Zeiten für Polling und Überwachungszeit. Fehlt der Erstweg, gelten dessen Meldungszeiten für den stehenden
    /// Zweitweg; die AE pollt ihn dann schneller und teilt das der ÜE mit (VdS 2465-2 8.6).
    /// </summary>
    private PathConfig? TimingPath
    {
        get
        {
            var usePrimary = Role == PathRole.Secondary && Mode == ConnectionMode.Standing && Transmitter is { } t &&
                             primaryConnected is not null && !primaryConnected(t.SiteId) &&
                             t.Path(PathRole.Primary) is { Enabled: true, Mode: ConnectionMode.Standing };
            if (usePrimary != _usingPrimaryTiming)
            {
                _usingPrimaryTiming = usePrimary;
                var p = usePrimary ? Transmitter!.Path(PathRole.Primary)! : Path!;
                TraceLine("··", usePrimary
                    ? $"Erstweg nicht verbunden – Zweitweg mit den Zeiten des Erstwegs (Poll {p.PollIntervalSeconds} s, Überwachungszeit {SupervisionSeconds(p)} s)"
                    : $"Erstweg wieder verbunden – Zweitweg mit eigenen Zeiten (Poll {p.PollIntervalSeconds} s, Überwachungszeit {SupervisionSeconds(p)} s)");
            }
            return usePrimary ? Transmitter!.Path(PathRole.Primary) : Path;
        }
    }

    /// <summary>Ruhephase in kurzen Abschnitten, damit ein Wechsel auf die Zeiten des Erstwegs sofort greift.</summary>
    private async Task<SecurIpRaw?> WaitIdleAsync(CancellationToken ct)
    {
        var start = time.GetUtcNow();
        while (true)
        {
            var remaining = IdleDelay - (time.GetUtcNow() - start);
            if (remaining <= TimeSpan.Zero) return null;
            var raw = await ReceiveRawAsync(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), ct);
            if (raw is not null) return raw;
        }
    }

    private static int SupervisionSeconds(PathConfig p) => Math.Max(p.StandingTimeoutSeconds, p.PollIntervalSeconds + 2);

    /// <summary>Überwachungszeit für die ÜE (IK 03H, 6.3): muss über dem Abfragezyklus liegen.</summary>
    private byte[] PollPayload()
    {
        int seconds = Mode == ConnectionMode.Standing && TimingPath is { } p
            ? SupervisionSeconds(p)
            : 60;
        var payload = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)Math.Min(seconds, ushort.MaxValue));
        return payload;
    }

    private bool SessionKeyDue() =>
        _telegramPairs >= options.SessionKeyMaxTelegramPairs ||
        time.GetUtcNow().UtcDateTime - _sessionKeySince >= TimeSpan.FromHours(options.SessionKeyLifetimeHours);

    private bool TimeSyncDue() =>
        time.GetUtcNow().UtcDateTime - _lastTimeSync >= TimeSpan.FromHours(options.TimeSyncIntervalHours);

    /// <summary>
    /// Zyklischer Wechsel des SESSION_KEY, initiiert von der AE (8.1, 9.6). Der bisherige Schlüssel bleibt bis zur
    /// Bestätigung gültig (<see cref="TrackKeyChange"/>); lehnt die ÜE ab, wird der Wechsel beim nächsten Mal wiederholt.
    /// </summary>
    private async Task RenewSessionKeyAsync(int length, CancellationToken ct)
    {
        var sessionKey = SecurIpCrypto.GenerateKey(length, _key);
        await SendAsync(SecurIpIk.KeyChange, SecurIpCrypto.BuildKeyChange(KeyChangeCode.SessionKeySend, sessionKey), ct);
        _previousKey = _key;
        _key = sessionKey;
        logger.LogDebug("SecurIP {Remote}: SESSION_KEY gesendet", Remote);
    }

    private async Task SendTimeSyncAsync(CancellationToken ct)
    {
        var now = time.GetLocalNow();
        _timeSyncSent = now;
        _lastTimeSync = now.UtcDateTime;
        await SendAsync(SecurIpIk.Data, VdsRecords.Build([SecurIpRecords.EncodeDateTime(now)]), ct);
    }

    private async Task WaitForCloseAsync(CancellationToken ct)
    {
        try
        {
            await ReceiveRawAsync(TimeSpan.FromSeconds(options.ResponseTimeoutSeconds), ct);
        }
        catch (Exception ex) when (ex is IOException or ChannelClosedException)
        {
            // Abbau durch die ÜE
        }
    }

    // ------------------------------------------------------------------ Senden / Empfangen

    private async Task SendUnencryptedAsync(long identifier, byte ik, byte[] payload, CancellationToken ct)
    {
        var frame = new SecurIpFrame(EncryptionType.None, identifier, _myTc, 0, ik, payload);
        var (bytes, _) = SecurIpCodec.Encode(frame, null, null);
        _lastSent = bytes;
        TraceLine("->", Describe(frame, EncryptionType.None));
        await _stream!.WriteAsync(bytes, ct);
    }

    private async Task SendAsync(byte ik, byte[] payload, CancellationToken ct)
    {
        _myTc = unchecked(_myTc + 1);
        var frame = new SecurIpFrame(EncryptionType.For(_key), _identifier, _myTc, unchecked(_peerTc + 1), ik, payload);
        var (bytes, last) = SecurIpCodec.Encode(frame, _key, _ivSend, options.BlockLength);
        _ivSend = last;
        _lastSent = bytes;
        logger.LogTrace("SecurIP {Remote} -> IK {Ik:X2} TC={Tc:X8}", Remote, ik, frame.Tc);
        TraceLine("->", Describe(frame, frame.EncryptionType));
        await _stream!.WriteAsync(bytes, ct);
    }

    private async Task<SecurIpRaw?> ReceiveRawAsync(TimeSpan timeout, CancellationToken ct)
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

    /// <summary>Wartet auf die Antwort; unbeantwortete Telegramme werden unverändert wiederholt.</summary>
    private async Task<SecurIpFrame> ReceiveResponseAsync(CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(options.ResponseTimeoutSeconds);
        for (int repetition = 0; ; repetition++)
        {
            var raw = await ReceiveRawAsync(timeout, ct);
            if (raw is not null)
            {
                if (await AcceptAsync(raw, ct) is not { } frame)
                {
                    repetition--;
                    continue;
                }
                _telegramPairs++;
                return frame;
            }

            if (repetition >= options.Retries)
                throw new SessionTimeoutException($"Keine Antwort der ÜE ({repetition} Wiederholungen) – Verbindungsüberwachung ausgelöst.");
            logger.LogDebug("SecurIP {Remote}: keine Antwort, Wiederholung {Repetition}", Remote, repetition + 1);
            TraceLine("->", $"keine Antwort nach {timeout.TotalSeconds:0} s – Wiederholung {repetition + 1} (unverändert)");
            await _stream!.WriteAsync(_lastSent, ct);
        }
    }

    /// <summary>
    /// Entschlüsselt ein Telegramm, prüft Identifikator und Zähler und schreibt die IV-Verkettung fort. Null, wenn das
    /// Telegramm verworfen wird (gekreuzter Service Request, unveränderte Wiederholung).
    /// </summary>
    private async Task<SecurIpFrame?> AcceptAsync(SecurIpRaw raw, CancellationToken ct)
    {
        if (raw.Identifier != _identifier)
            throw new ProtocolViolationException($"Identifikator wechselt innerhalb der Verbindung ({raw.Identifier:X12}).");

        if (_lastReceivedBlock is not null && raw.Block.AsSpan().SequenceEqual(_lastReceivedBlock))
        {
            // Unveränderte Wiederholung: unsere Antwort kam bei der ÜE nicht (rechtzeitig) an – sie wird ebenfalls
            // unverändert wiederholt. Die Kette bleibt unverändert, da das Telegramm schon verarbeitet ist.
            TraceLine("<-", "Telegramm unverändert wiederholt – letzte Antwort wird wiederholt");
            logger.LogDebug("SecurIP {Remote}: Wiederholung der ÜE, letzte Antwort erneut gesendet", Remote);
            await _stream!.WriteAsync(_lastSent, ct);
            return null;
        }

        SecurIpFrame frame;
        bool withPreviousKey = false;
        try
        {
            frame = SecurIpCodec.Decode(raw, _key, _ivReceive);
        }
        catch (S2FrameException) when (_previousKey is not null && TryDecode(raw, _previousKey, _ivReceive) is { } old)
        {
            // Schlüsselwechsel noch nicht bestätigt: Telegramm noch mit dem bisherigen Schlüssel (8.1)
            frame = old;
            withPreviousKey = true;
        }
        catch (S2FrameException ex)
        {
            var hint = DiagnoseFrame(raw);
            TraceLine("!!", $"Telegramm nicht entschlüsselbar: {ex.Message} {hint} TL={raw.Block.Length}");
            throw new S2FrameException($"{ex.Message} {hint}".Trim());
        }

        _ivReceive = raw.LastCipherBlock; // Kette der ÜE fortschreiben, auch wenn das Telegramm verworfen wird
        _lastReceivedBlock = raw.Block;

        if (frame.Ik == SecurIpIk.ServiceRequest && frame.Tc == _peerTc && frame.Rc == _myTc)
        {
            // Service Request hat sich mit unserem Telegramm gekreuzt (RC bezieht sich auf das vorige) – verwerfen,
            // die Antwort auf unser Telegramm folgt. Ein laufender Schlüsselwechsel bleibt offen: der Service Request
            // ist noch mit dem bisherigen Schlüssel verschlüsselt, die Bestätigung folgt mit dem neuen.
            TraceLine("<-", "IK 07H Service Request (gekreuzt mit unserem Telegramm, verworfen)");
            return null;
        }

        if (frame.Ik == SecurIpIk.ServiceRequest)
        {
            // Service Request wiederholt TC und RC des letzten Telegramms (5.3.6)
            if (frame.Tc != _peerTc || frame.Rc != unchecked(_myTc + 1))
                throw new ProtocolViolationException("Zählerstände des Service Request passen nicht zum letzten Telegramm.");
        }
        else
        {
            // Hinweis: VdS 2465-2 8.5.1 nennt „TC_RX == RC_TX → Abbau“; gemeint ist die Abweichung vom erwarteten Wert.
            if (frame.Tc != unchecked(_peerTc + 1))
                throw new ProtocolViolationException($"Sendezähler ungültig (TC={frame.Tc:X8}, erwartet {unchecked(_peerTc + 1):X8}).");
            if (frame.Rc != unchecked(_myTc + 1))
                throw new ProtocolViolationException($"Empfangszähler ungültig (RC={frame.Rc:X8}, erwartet {unchecked(_myTc + 1):X8}).");
            _peerTc = frame.Tc;
        }

        TrackKeyChange(frame, withPreviousKey);
        logger.LogTrace("SecurIP {Remote} <- IK {Ik:X2} TC={Tc:X8}", Remote, frame.Ik, frame.Tc);
        TraceLine("<-", Describe(frame, raw.EncryptionType));
        return frame;
    }

    // ------------------------------------------------------------------ Auswertung

    private sealed class HandleResult
    {
        public List<VdsRecord> Replies { get; } = [];
        public byte? ReplyIk { get; set; }
        public bool HadData { get; set; }
        public bool ServiceRequest { get; set; }
        public bool EndRequested { get; set; }
        public bool BlockStatusPending { get; set; }
    }

    private async Task<HandleResult> HandleAsync(SecurIpFrame frame, CancellationToken ct)
    {
        var result = new HandleResult();
        if (frame.Pk != SecurIpFrame.PkVds24652)
        {
            result.ReplyIk = SecurIpIk.PkUnknown;
            return result;
        }

        switch (frame.Ik)
        {
            case SecurIpIk.Poll:
                break;
            case SecurIpIk.ServiceRequest:
                result.ServiceRequest = true;
                break;
            case SecurIpIk.Data:
                await ProcessRecordsAsync(frame, result, ct);
                break;
            case SecurIpIk.KeyChange:
                var (_, code, _) = SecurIpCrypto.ParseKeyChange(frame.Payload);
                if (code != KeyChangeCode.SessionKeyConfirm)
                    logger.LogWarning("SecurIP {Remote}: unerwartete Schlüsselwechsel-Kennung {Code:X2}H", Remote, code);
                break;
            case SecurIpIk.IkUnknown:
            case SecurIpIk.PkUnknown:
                logger.LogWarning("SecurIP {Remote}: ÜE meldet IK {Ik:X2}H (unbekannt)", Remote, frame.Ik);
                break;
            default:
                result.ReplyIk = SecurIpIk.IkUnknown;
                break;
        }
        return result;
    }

    private async Task ProcessRecordsAsync(SecurIpFrame frame, HandleResult result, CancellationToken ct)
    {
        var records = VdsRecords.Parse(frame.Payload);
        var t = Transmitter!;
        var signals = new List<LineSignal>();
        var messagesToAck = new List<byte[]>();
        var texts = new List<string>();
        DateTimeOffset? eventTime = null;
        bool test = false;
        string? deviceId = null, uuid = null, features = null;

        foreach (var r in records)
        {
            switch (r.Type)
            {
                case SecurIpRecordType.Message:
                    if (SecurIpMessage.Parse(r.Data) is { } m)
                    {
                        messagesToAck.Add(r.Data);
                        if (m.IsTestMessage) test = true;
                        else signals.Add(ToSignal(m, statusOnly: false));
                    }
                    break;
                case SecurIpRecordType.Status:
                    if (SecurIpRecords.ParseStatus(r.Data) is { } s) signals.Add(ToSignal(s, statusOnly: true));
                    break;
                case SecurIpRecordType.BlockStatus:
                    var (last, elements) = SecurIpRecords.ParseBlockStatus(r.Data);
                    signals.AddRange(elements.Select(e => ToSignal(e, statusOnly: true)));
                    result.BlockStatusPending = !last;
                    break;
                case SecurIpRecordType.MeasuredValue:
                    if (SecurIpMessage.Parse(r.Data) is { } v)
                        signals.Add(new LineSignal(v.Address, false, null, null,
                            $"Messwert {Convert.ToHexString(r.Data.AsSpan(Math.Min(15, r.Data.Length)))}: {v.Describe()}", IsDeviceMessage: true));
                    break;
                case SecurIpRecordType.Text:
                    texts.Add(SecurIpRecords.Text(r.Data));
                    break;
                case SecurIpRecordType.Transponder:
                    texts.Add("Transponder " + SecurIpRecords.Text(r.Data));
                    break;
                case SecurIpRecordType.Person:
                    texts.Add("Person " + SecurIpRecords.Text(r.Data));
                    break;
                case SecurIpRecordType.DateTime:
                    eventTime = SecurIpRecords.ParseDateTime(r.Data);
                    break;
                case SecurIpRecordType.DeviceIdentification:
                    deviceId = SecurIpRecords.ParseDeviceIdentification(r.Data);
                    break;
                case SecurIpRecordType.DeviceUuid:
                    uuid = SecurIpRecords.ParseUuid(r.Data);
                    break;
                case SecurIpRecordType.DeviceFeatures:
                    features = SecurIpRecords.ParseDeviceFeatures(r.Data);
                    break;
                case SecurIpRecordType.TransportService:
                    CheckTransportPath(r.Data);
                    break;
                case SecurIpRecordType.Request:
                    result.Replies.Add(AnswerRequest(r));
                    break;
                case SecurIpRecordType.Error:
                    logger.LogWarning("SecurIP {Remote}: Fehlersatz der ÜE {Data}", Remote, Convert.ToHexString(r.Data));
                    break;
                case SecurIpRecordType.EndOfConnection:
                    result.EndRequested = true;
                    break;
                default:
                    if (!SecurIpRecordType.IsKnown(r.Type))
                        result.Replies.Add(SecurIpRecords.Error(0xFF, r.Type));
                    break;
            }
        }

        // Antwort auf die Uhrzeitsynchronisation (6.9): Abweichung nur bei Laufzeit ≤ 2 s auswerten
        int? clockOffset = null;
        if (_timeSyncSent is { } sent && eventTime is { } ueTime && messagesToAck.Count == 0 && signals.Count == 0)
        {
            var roundTrip = time.GetLocalNow() - sent;
            if (roundTrip <= TimeSpan.FromSeconds(2))
                clockOffset = (int)Math.Round((ueTime - sent).TotalSeconds);
            _timeSyncSent = null;
        }
        if (deviceId is not null || uuid is not null || features is not null || clockOffset is not null)
        {
            // Die ÜE verteilt 57H/58H und 59H auf verschiedene Telegramme (hiplex, comXline) – je Verbindung sammeln.
            _deviceId = deviceId ?? _deviceId;
            _uuid = uuid ?? _uuid;
            _features = features ?? _features;
            var parts = new[] { _deviceId, _uuid is null ? null : $"UUID {_uuid}", _features }.OfType<string>().ToList();
            var info = _deviceId is null && _features is null ? null : string.Join(", ", parts);
            await core.ReportDeviceInfoAsync(t.SiteId, info, clockOffset, ct);
        }

        if (signals.Count == 0 && !test)
        {
            result.HadData = result.Replies.Count > 0;
            return;
        }
        result.HadData = true;
        if (!_permitted)
            logger.LogWarning("SecurIP {Remote}: Meldung vor Meldungserlaubnis empfangen", Remote);

        var text = texts.Count > 0 ? string.Join("; ", texts) : null;
        signals = signals.Select(s => s.IsDeviceMessage || s.StatusOnly ? s : s with { Text = text }).ToList();
        var raw = Convert.ToHexString(frame.Payload);

        byte ackCode = AckCode.Positive;
        try
        {
            await core.SubmitAsync(new IncomingMessage(ModuleId, t.SiteId, Role, Remote, eventTime, test, signals, raw), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Negative Quittung: die ÜE versucht den Zweitweg bzw. eine andere AE (8.7)
            logger.LogError(ex, "SecurIP {Remote}: Meldung konnte nicht gespeichert werden", Remote);
            ackCode = AckCode.Negative;
        }

        foreach (var data in messagesToAck)
            result.Replies.Add(SecurIpMessage.Acknowledge(data, ackCode));
    }

    private static LineSignal ToSignal(SecurIpMessage m, bool statusOnly) =>
        new(m.Address, m.Active, m.IsArmStateCode ? m.Active : null, null, m.Describe(), m.IsDeviceMessage, statusOnly, m.MessageCode,
            DeviceCondition(m), m.Area, m.IsInformation, statusOnly ? 0 : m.EventCounter);

    /// <summary>Störungen/Zustände der ÜE bzw. Zentrale (Adresserweiterung 10H oder Adresse 0) für Linie 0.</summary>
    private static string? DeviceCondition(SecurIpMessage m) =>
        m.IsDeviceMessage && (m.AddressExtension == 0x10 || m.Address == 0) && !m.IsArmStateCode && !m.IsInformation
            ? $"{m.AddressExtension:X2}:{m.Address}:{m.BaseCode:X2}"
            : null;

    private static VdsRecord AnswerRequest(VdsRecord request)
    {
        byte requested = request.Data.Length > 0 ? request.Data[^1] : (byte)0;
        return requested == SecurIpRecordType.SupportedTypes
            ? new VdsRecord(SecurIpRecordType.SupportedTypes, [0x00, .. SecurIpRecordType.SupportedByReceiver])
            : SecurIpRecords.Error(0x00);
    }

    private const int EndRecordLength = 2;

    private static byte[] EndRecord() => new VdsRecord(SecurIpRecordType.EndOfConnection, []).ToBytes();

    /// <summary>
    /// Entnimmt ausstehende Antwortsätze in aufsteigender Reihenfolge (VdS 2465-3 4.1), so viele in ein Telegramm
    /// passen (höchstens 0400H); die übrigen bleiben für die nächsten Telegramme stehen. So wird jede gespeicherte
    /// Meldung quittiert, auch wenn die Quittungen zusammen länger sind als ein Telegramm.
    /// </summary>
    private byte[] TakeReplies(int reserve = 0)
    {
        var sorted = _outbox.OrderBy(r => r.Type).ToList();
        _outbox.Clear();
        var payload = new List<byte>();
        foreach (var r in sorted)
        {
            var bytes = r.ToBytes();
            if (_outbox.Count == 0 && (payload.Count == 0 || payload.Count + bytes.Length + reserve <= SecurIpFrame.MaxPayloadLength))
                payload.AddRange(bytes);
            else
                _outbox.Add(r);
        }
        return [.. payload];
    }

    private async Task DelayAfterSyncAsync(CancellationToken ct)
    {
        int min = Math.Max(0, options.SyncDelayMinMilliseconds);
        int max = Math.Max(min, options.SyncDelayMaxMilliseconds);
        await Task.Delay(TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(min, max + 1)), time, ct);
    }

    private static uint RandomCounter() => (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

    // ------------------------------------------------------------------ Diagnose

    private void TraceLine(string direction, string text)
    {
        if (trace is not { IsEnabled: true }) return;
        var site = Transmitter?.SiteName ?? (_identifier != 0 ? $"ID {_identifier:X12}" : null);
        trace.Write(ModuleId, Id, Remote, site, direction, text);
    }

    /// <summary>Klartextdarstellung eines Telegramms für den Mitschnitt; Schlüssel (IK 08H) werden nie ausgegeben.</summary>
    internal static string Describe(SecurIpFrame f, byte encryptionType)
    {
        var enc = encryptionType switch { EncryptionType.None => "unverschl.", EncryptionType.Aes128 => "AES-128", _ => "AES-256" };
        var head = $"IK {f.Ik:X2}H {IkName(f.Ik)} [{enc}] TC={f.Tc:X8} RC={f.Rc:X8} PK={f.Pk:X2} L={f.Payload.Length}";
        string body;
        if (f.Ik == SecurIpIk.KeyChange && f.Payload.Length >= 3)
        {
            var (bits, code, key) = SecurIpCrypto.ParseKeyChange(f.Payload);
            body = $"Kennung {code:X2}H, {bits} Bit{(key.Length > 0 ? ", Schlüssel ***" : "")}";
        }
        else if (f.Ik == SecurIpIk.Data)
        {
            try
            {
                body = string.Join(" ", VdsRecords.Parse(f.Payload).Select(DescribeRecord));
            }
            catch (Exception ex) when (ex is S2FrameException or ArgumentException or IndexOutOfRangeException)
            {
                body = "Sätze nicht lesbar: " + Convert.ToHexString(f.Payload);
            }
        }
        else
        {
            body = f.Payload.Length == 0 ? "" : Convert.ToHexString(f.Payload);
        }
        return body.Length == 0 ? head : $"{head} | {body}";
    }

    /// <summary>Der in 61H gemeldete Verbindungsweg muss zum Empfangsport passen – sonst wird der falsche Weg überwacht.</summary>
    private void CheckTransportPath(byte[] data)
    {
        if (_pathMismatchReported || data.Length < 2 || data[1] is not (0x01 or 0x02)) return;
        var reported = data[1] == 0x01 ? PathRole.Primary : PathRole.Secondary;
        if (reported == Role) return;
        _pathMismatchReported = true;
        var msg = $"ÜE meldet {(reported == PathRole.Primary ? "Erstweg" : "Zweitweg")}, die Verbindung kam aber auf dem Port des " +
                  $"{(Role == PathRole.Primary ? "Primärwegs" : "Sekundärwegs")} an – Zielport in der ÜE prüfen.";
        TraceLine("!!", msg);
        logger.LogWarning("SecurIP {Remote}: {Message}", Remote, msg);
    }

    private static string DescribeRecord(VdsRecord r)
    {
        var hex = Convert.ToHexString(r.Data);
        var text = r.Type switch
        {
            SecurIpRecordType.Message or SecurIpRecordType.MeasuredValue => SecurIpMessage.Parse(r.Data)?.Describe(),
            SecurIpRecordType.Acknowledge when r.Data.Length > 0 => r.Data[0] == AckCode.Positive ? "Quittung positiv" : $"Quittung negativ {r.Data[0]:X2}H",
            SecurIpRecordType.Status => SecurIpRecords.ParseStatus(r.Data)?.Describe(),
            SecurIpRecordType.BlockStatus => DescribeBlockStatus(r.Data),
            SecurIpRecordType.DateTime => SecurIpRecords.ParseDateTime(r.Data)?.ToString("dd.MM.yyyy HH:mm:ss zzz"),
            SecurIpRecordType.Text or SecurIpRecordType.Transponder or SecurIpRecordType.Person => $"\"{SecurIpRecords.Text(r.Data)}\"",
            SecurIpRecordType.DeviceIdentification => SecurIpRecords.ParseDeviceIdentification(r.Data),
            SecurIpRecordType.DeviceUuid => SecurIpRecords.ParseUuid(r.Data),
            SecurIpRecordType.DeviceFeatures => SecurIpRecords.ParseDeviceFeatures(r.Data),
            SecurIpRecordType.TransportService => SecurIpRecords.DescribeTransport(r.Data),
            SecurIpRecordType.EndOfConnection => "Verbindungsende",
            _ => null,
        };
        return text is null ? $"[{r.Type:X2}H {hex}]" : $"[{r.Type:X2}H {hex} = {text}]";
    }

    private static string DescribeBlockStatus(byte[] data)
    {
        var (last, elements) = SecurIpRecords.ParseBlockStatus(data);
        return $"{elements.Count} Elemente{(last ? ", letzter Block" : ", weitere folgen")}";
    }

    private static string IkName(byte ik) => ik switch
    {
        SecurIpIk.SyncRequest => "Sync Request",
        SecurIpIk.SyncResponse => "Sync Response",
        SecurIpIk.Poll => "Poll",
        SecurIpIk.Data => "Daten",
        SecurIpIk.IkUnknown => "IK unbekannt",
        SecurIpIk.PkUnknown => "PK unbekannt",
        SecurIpIk.ServiceRequest => "Service Request",
        SecurIpIk.KeyChange => "Schlüsselwechsel",
        _ => "?",
    };

    /// <summary>
    /// Prüft bei einer nicht entschlüsselbaren Sync Response naheliegende Abweichungen (Bytereihenfolge des Schlüssels,
    /// IV-Bildung), damit eine abweichende Implementierung der ÜE bei der Inbetriebnahme erkannt wird.
    /// </summary>
    private static SecurIpFrame? TryDecode(SecurIpRaw raw, byte[]? key, byte[]? iv)
    {
        if (key is null || iv is null || iv.Length != 16) return null;
        try
        {
            return SecurIpCodec.Decode(raw, key, iv);
        }
        catch (S2FrameException)
        {
            return null;
        }
    }

    /// <summary>
    /// Probiert bei einem nicht entschlüsselbaren Telegramm alle naheliegenden Kombinationen aus Schlüssel und IV
    /// (abweichende Verkettung, IV neu abgeleitet, Schlüsselwechsel noch nicht wirksam) und benennt die passende.
    /// </summary>
    private string DiagnoseFrame(SecurIpRaw raw)
    {
        var keys = new List<(string, byte[]?)> { ("aktueller Schlüssel", _key), ("vorheriger Schlüssel", _previousKey), ("Basisschlüssel der Anmeldung", _baseKey) };
        foreach (var (keyName, key) in keys.Where(k => k.Item2 is not null).DistinctBy(k => Convert.ToHexString(k.Item2!)))
        {
            var ivs = new (string, byte[]?)[]
            {
                ("letzter Chiffreblock des vorigen Telegramms der ÜE", _ivReceive),
                ("letzter Chiffreblock unseres letzten Telegramms", _ivSend),
                ("IV der Anmeldung (aus Prä-IV)", _initialIv),
                ("letzter Chiffreblock der Sync Response", _syncResponseLastBlock),
                ("IV neu aus Prä-IV mit diesem Schlüssel", key!.Length == 32 || key.Length == 16 ? SecurIpCrypto.DeriveIv(key, _preIv) : null),
                ("Prä-IV", _preIv),
                ("IV = 0", new byte[16]),
            };
            foreach (var (ivName, iv) in ivs)
            {
                if (TryDecode(raw, key, iv) is { } f)
                    return $"Diagnose: entschlüsselbar mit {keyName} und IV = {ivName} (IK {f.Ik:X2}H, TC={f.Tc:X8}, RC={f.Rc:X8}, L={f.Payload.Length}) – bitte an die Entwicklung melden.";
            }
        }
        return "Diagnose: mit keiner Kombination aus Schlüssel und IV entschlüsselbar.";
    }

    internal static string DiagnoseSyncResponse(SecurIpRaw raw, byte[] key, byte[] preIv)
    {
        var reversed = key.Reverse().ToArray();
        var variants = new (string Name, byte[] Key, byte[] Iv)[]
        {
            ("Schlüssel in umgekehrter Bytereihenfolge", reversed, SecurIpCrypto.DeriveIv(reversed, preIv)),
            ("IV = Prä-IV (ohne AES)", key, preIv),
            ("IV = 0", key, new byte[16]),
            ("Schlüssel umgekehrt und IV = Prä-IV", reversed, preIv),
        };
        foreach (var (name, k, iv) in variants)
        {
            try
            {
                if (SecurIpCodec.Decode(raw, k, iv).Ik == SecurIpIk.SyncResponse)
                    return $"Diagnose: Entschlüsselung gelingt mit Variante „{name}“ – bitte an die Entwicklung melden.";
            }
            catch (S2FrameException)
            {
                // nächste Variante
            }
        }
        return "Diagnose: auch mit umgekehrter Bytereihenfolge und anderen IV-Varianten nicht entschlüsselbar – vermutlich anderer Schlüssel.";
    }
}
