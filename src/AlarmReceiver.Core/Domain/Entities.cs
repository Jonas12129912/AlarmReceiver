using System.ComponentModel.DataAnnotations;

namespace AlarmReceiver.Core.Domain;

/// <summary>Überwachtes Objekt mit einer Alarmübertragungseinrichtung (AÜE).</summary>
public class Site
{
    public const int MaxContacts = 10;
    public const int MaxLines = 255;

    public int Id { get; set; }

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    /// <summary>Interne Objektnummer (frei).</summary>
    [MaxLength(50)]
    public string? SiteNumber { get; set; }

    /// <summary>Übertragungsprotokoll der AÜE.</summary>
    public ReceiverProtocol Protocol { get; set; } = ReceiverProtocol.Vds2465S2;

    /// <summary>Identifikationsnummer der AÜE (VdS 2465 Satztyp 56H), eindeutig – nur VdS 2465-S2.</summary>
    [MaxLength(32)]
    public string? IdentNumber { get; set; }

    // --- VdS-SecurIP (VdS 2465-2) ---

    /// <summary>Identifikator der ÜE (6 Byte, von der AE vergeben), eindeutig – nur SecurIP.</summary>
    public long? SecurIpIdentifier { get; set; }

    /// <summary>INIT_KEY für die Erstinbetriebnahme (geschützt), wird nach Übernahme des MASTER_KEY gelöscht.</summary>
    [MaxLength(1000)]
    public string? ProtectedInitKey { get; set; }

    /// <summary>MASTER_KEY der Beziehung ÜE–AE (geschützt).</summary>
    [MaxLength(1000)]
    public string? ProtectedMasterKey { get; set; }

    public DateTime? SecurIpCommissionedUtc { get; set; }

    /// <summary>Zuletzt gemeldete Geräteidentifikation (Satztyp 57H/58H).</summary>
    [MaxLength(500)]
    public string? DeviceInfo { get; set; }

    /// <summary>Zuletzt ermittelte Zeitabweichung der ÜE in Sekunden (ÜE − AE).</summary>
    public int? ClockOffsetSeconds { get; set; }

    [MaxLength(200)] public string? Street { get; set; }
    [MaxLength(20)] public string? HouseNumber { get; set; }
    [MaxLength(10)] public string? PostalCode { get; set; }
    [MaxLength(100)] public string? City { get; set; }
    [MaxLength(100)] public string? Country { get; set; } = "Deutschland";
    [MaxLength(2000)] public string? Notes { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Zustandsabgleich (Status 20H, Blockstatus 24H/26H) auswerten. Bei einer ÜE an einer EMZ (z. B. com2BUS)
    /// überschneiden sich die Adressen verschiedener Meldungsarten im Blockstatus – dann abschalten.
    /// </summary>
    public bool StatusSyncEnabled { get; set; } = true;

    /// <summary>Bundesland-Kürzel für gesetzliche Feiertage (z. B. "NW"); null = globale Einstellung.</summary>
    [MaxLength(4)]
    public string? HolidayRegion { get; set; }

    public List<ArmArea> Areas { get; set; } = [];
    public List<Contact> Contacts { get; set; } = [];
    public List<Line> Lines { get; set; } = [];
    public List<TransmissionPath> Paths { get; set; } = [];
    public List<ArmScheduleEntry> Schedule { get; set; } = [];
    public List<CalendarOverride> Overrides { get; set; } = [];
    public List<NotificationRule> NotificationRules { get; set; } = [];

    public string AddressLine =>
        string.Join(", ", new[]
        {
            string.Join(" ", new[] { Street, HouseNumber }.Where(s => !string.IsNullOrWhiteSpace(s))),
            string.Join(" ", new[] { PostalCode, City }.Where(s => !string.IsNullOrWhiteSpace(s))),
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

public class Contact
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    [MaxLength(100)] public string? Function { get; set; }
    [MaxLength(254), EmailAddress] public string? Email { get; set; }
    [MaxLength(40)] public string? MobilePhone { get; set; }
    public int SortOrder { get; set; }

    /// <summary>Benachrichtigungen pausiert (z. B. Urlaub), die Zuordnungen bleiben erhalten.</summary>
    public bool Paused { get; set; }

    /// <summary>Pause endet nach diesem Tag automatisch (null = bis zur Aufhebung).</summary>
    public DateOnly? PausedUntil { get; set; }

    /// <summary>
    /// Alarmmeldungen sammeln (<see cref="Services.AlarmCollector"/>): Nach der ersten Auslösung wird gewartet, ob weitere
    /// folgen, dann geht eine Sammelbenachrichtigung hinaus. Rücksetzungen dieser Meldungen werden bis dahin zurückgehalten.
    /// </summary>
    public bool CollectAlarms { get; set; }

    public bool IsPausedOn(DateOnly date) => Paused && (PausedUntil is null || date <= PausedUntil);
}

/// <summary>Sicherungsbereich eines Objekts mit eigenem Scharf/Unscharf-Zeitplan. Jedes Objekt hat mindestens einen.</summary>
public class ArmArea
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    /// <summary>Nummer des Sicherungsbereichs (1, 2, …).</summary>
    public int Number { get; set; }

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    /// <summary>Überwachung des Scharf/Unscharf-Zeitfensters aktiv.</summary>
    public bool ArmMonitoringEnabled { get; set; }

    /// <summary>Toleranz in Minuten, bevor eine Zeitfensterverletzung gemeldet wird.</summary>
    public int ArmMonitoringToleranceMinutes { get; set; } = 5;

    public List<ArmScheduleEntry> Schedule { get; set; } = [];
    public List<CalendarOverride> Overrides { get; set; } = [];

    public string Label => $"SB {Number}" + (string.IsNullOrWhiteSpace(Name) ? "" : $" {Name}");
}

/// <summary>Meldelinie 1–255 eines Objekts inkl. aktuellem Zustand.</summary>
public class Line
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    [Range(0, Site.MaxLines)] // Linie 0: Sammellinie für Störungen der ÜE bzw. Zentrale
    public int Number { get; set; }

    public LineType Type { get; set; }

    /// <summary>Sicherungsbereich; null = gehört zu allen Bereichen (bereichsübergreifend).</summary>
    public int? AreaId { get; set; }
    public ArmArea? Area { get; set; }

    [MaxLength(200)]
    public string Text { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Speichernd: Eine Auslösung bleibt bis zur Quittierung stehen, auch wenn die ÜE vorher zurücksetzt (dann gilt die
    /// Rücksetzung mit der Quittierung). Ereignisse ohne Zustand (z. B. Abschaltung 51H) halten die Linie ebenso.
    /// Nicht bei Scharf/Unscharf-Linien und allgemeinen Meldungen.
    /// </summary>
    public bool Latching { get; set; }

    // --- Laufzeitzustand ---

    /// <summary>Linie ausgelöst (bzw. bei Scharf/Unscharf-Linien: scharf).</summary>
    public bool IsActive { get; set; }

    /// <summary>
    /// Auslösung (Alarm, Störung) bzw. Zeitfensterverletzung noch nicht quittiert: Die Lampe blinkt, das Objekt steht im
    /// Bereich „Alarm / Störung“. Jede neue Auslösung setzt das wieder.
    /// </summary>
    public bool Unacknowledged { get; set; }

    /// <summary>Speichernde Linie: Die ÜE hat zurückgesetzt; die Linie geht mit der Quittierung in Ruhe.</summary>
    public bool ResetPending { get; set; }

    public DateTime? LastChangeUtc { get; set; }

    /// <summary>Linie 0: aktive Störungen (Schlüssel je Störung), die Linie bleibt aktiv, bis alle zurückgesetzt sind.</summary>
    [MaxLength(500)] public string? ActiveConditions { get; set; }

    [MaxLength(500)]
    public string? LastTransmittedText { get; set; }

    /// <summary>Nur Scharf/Unscharf-Linien: aktuell bestehende Zeitfensterverletzung.</summary>
    public bool ArmViolation { get; set; }

    /// <summary>Sicherungsbereich, dessen Zeitfenster verletzt ist (bei bereichsübergreifenden Linien maßgeblich für die Benachrichtigung).</summary>
    public int? ArmViolationAreaId { get; set; }

    public List<NotificationRule> NotificationRules { get; set; } = [];
}

/// <summary>Übertragungsweg (primär/sekundär) einer AÜE.</summary>
public class TransmissionPath
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public PathRole Role { get; set; }
    public ConnectionMode Mode { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Verschlüsselung (AES) gefordert.</summary>
    public bool Encrypted { get; set; }

    /// <summary>VdS-Schlüsselnummer (1–65535), nur bei Verschlüsselung.</summary>
    public int? KeyNumber { get; set; }

    /// <summary>AES-Schlüssel, geschützt gespeichert (siehe ISecretProtector).</summary>
    [MaxLength(1000)]
    public string? ProtectedKey { get; set; }

    /// <summary>Erwartetes Testmeldungsintervall in Sekunden.</summary>
    public int TestIntervalSeconds { get; set; } = 25 * 3600;

    /// <summary>Nur Sekundärweg: Testmeldungsintervall bei Ausfall des Primärwegs (null = unverändert).</summary>
    public int? TestIntervalPrimaryFailedSeconds { get; set; }

    /// <summary>Zuschlag auf das Testintervall, bevor ein Ausfall gemeldet wird.</summary>
    public int TestToleranceSeconds { get; set; } = 60;

    /// <summary>Nur stehende Verbindung: max. Zeit ohne Protokollverkehr, bevor die Verbindung als ausgefallen gilt.</summary>
    public int StandingTimeoutSeconds { get; set; } = 20;

    /// <summary>Nur stehende Verbindung: Poll-Intervall der Empfangsseite.</summary>
    public int PollIntervalSeconds { get; set; } = 8;

    // --- Laufzeitzustand ---
    public bool IsConnected { get; set; }
    public bool IsFailed { get; set; }
    public DateTime? FailedSinceUtc { get; set; }
    public DateTime? LastActivityUtc { get; set; }
    public DateTime? LastTestMessageUtc { get; set; }
    public DateTime? StateChangedUtc { get; set; }

    [MaxLength(100)]
    public string? RemoteEndPoint { get; set; }

    /// <summary>Effektives Testintervall unter Berücksichtigung eines ausgefallenen Primärwegs.</summary>
    public int EffectiveTestIntervalSeconds(bool primaryFailed) =>
        Role == PathRole.Secondary && primaryFailed && TestIntervalPrimaryFailedSeconds is > 0
            ? TestIntervalPrimaryFailedSeconds.Value
            : TestIntervalSeconds;
}

/// <summary>Regelmäßiges Zeitfenster je Wochentag bzw. für Feiertage eines Sicherungsbereichs.</summary>
public class ArmScheduleEntry
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public int AreaId { get; set; }
    public ArmArea? Area { get; set; }

    public ScheduleDayKind Kind { get; set; }

    /// <summary>Nur bei Kind = Weekday.</summary>
    public DayOfWeek? DayOfWeek { get; set; }

    public ArmWindowMode Mode { get; set; } = ArmWindowMode.Unmonitored;

    /// <summary>Beginn des Zeitfensters, in dem unscharf geschaltet sein darf (optional).</summary>
    public TimeOnly? DisarmFrom { get; set; }

    /// <summary>Ende des Zeitfensters; danach muss scharf geschaltet sein.</summary>
    public TimeOnly? ArmBy { get; set; }

    /// <summary>Beginn der Zeit, in der unscharf geschaltet sein muss (optional).</summary>
    public TimeOnly? MustDisarmFrom { get; set; }

    /// <summary>Ende der Pflicht-Unscharfzeit.</summary>
    public TimeOnly? MustDisarmUntil { get; set; }
}

/// <summary>Abweichung vom Regelzeitplan eines Sicherungsbereichs für einen Kalendertag oder einen Zeitraum.</summary>
public class CalendarOverride
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public int AreaId { get; set; }
    public ArmArea? Area { get; set; }

    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }

    public ArmWindowMode Mode { get; set; } = ArmWindowMode.Window;
    public TimeOnly? DisarmFrom { get; set; }
    public TimeOnly? ArmBy { get; set; }
    public TimeOnly? MustDisarmFrom { get; set; }
    public TimeOnly? MustDisarmUntil { get; set; }

    [MaxLength(500)]
    public string? Comment { get; set; }

    [MaxLength(100)]
    public string? CreatedBy { get; set; }

    public DateTime CreatedUtc { get; set; }

    public bool IsSingleDay => StartDate == EndDate;
}

/// <summary>Zusätzlicher (nicht gesetzlicher) Feiertag, global oder je Objekt.</summary>
public class CustomHoliday
{
    public int Id { get; set; }
    public DateOnly Date { get; set; }

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    /// <summary>null = gilt für alle Objekte.</summary>
    public int? SiteId { get; set; }
    public Site? Site { get; set; }
}

/// <summary>
/// Benachrichtigung eines Ansprechpartners für eine Zeile der Matrix: eine Meldelinie (Category = Line, LineId)
/// oder ein Systemereignis (Wegausfall je Weg, Gesamtausfall, Zeitfenster je Sicherungsbereich, Gerätemeldungen).
/// </summary>
public class NotificationRule
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public NotificationCategory Category { get; set; }

    public int? LineId { get; set; }
    public Line? Line { get; set; }

    /// <summary>Nur Category = ArmWindow: Sicherungsbereich.</summary>
    public int? AreaId { get; set; }
    public ArmArea? Area { get; set; }

    /// <summary>
    /// Verzögerung der Benachrichtigung bei Auslösung in Minuten (gilt für die ganze Zeile). Wird das Ereignis
    /// vorher zurückgesetzt, entfallen Auslöse- und Rücksetzbenachrichtigung.
    /// </summary>
    public int DelayMinutes { get; set; }

    public int ContactId { get; set; }
    public Contact? Contact { get; set; }

    public NotificationChannel Channel { get; set; } = NotificationChannel.Email;

    public bool OnActivation { get; set; } = true;
    public bool OnRestore { get; set; }
}

/// <summary>Gespeicherte Meldung bzw. Ereignis.</summary>
public class AlarmEvent
{
    public long Id { get; set; }

    public int? SiteId { get; set; }
    public Site? Site { get; set; }

    public EventKind Kind { get; set; }

    public int? LineNumber { get; set; }
    public LineType? LineType { get; set; }
    public PathRole? Path { get; set; }

    [MaxLength(200)] public string? SiteName { get; set; }

    /// <summary>Sicherungsbereich der Linie bzw. des Zeitfensters (Anzeige), null = alle Bereiche bzw. ohne Bezug.</summary>
    [MaxLength(220)] public string? AreaName { get; set; }

    [MaxLength(200)] public string? ConfiguredText { get; set; }
    [MaxLength(500)] public string? TransmittedText { get; set; }
    [MaxLength(1000)] public string? Details { get; set; }

    /// <summary>Übertragene Meldungsart nach VdS 2465 Teil 1 (Klartext über die Eventcodetabelle VdS 2465-5).</summary>
    public byte? MessageCode { get; set; }

    /// <summary>Zeitstempel aus der Übertragung (sofern übermittelt).</summary>
    public DateTimeOffset? TransmitterTimestamp { get; set; }

    /// <summary>Lokaler Empfangszeitpunkt (UTC).</summary>
    public DateTime ReceivedUtc { get; set; }

    [MaxLength(50)] public string? ModuleId { get; set; }
    [MaxLength(100)] public string? RemoteEndPoint { get; set; }
    [MaxLength(4000)] public string? Raw { get; set; }

    /// <summary>Einstufung für Farbe und Signalton.</summary>
    public EventSeverity Severity { get; set; }
}

public class AppUser
{
    public int Id { get; set; }

    [Required, MaxLength(100)]
    public string UserName { get; set; } = "";

    [MaxLength(200)]
    public string? DisplayName { get; set; }

    [Required]
    public string PasswordHash { get; set; } = "";

    public UserRole Role { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastLoginUtc { get; set; }

    /// <summary>Anmeldung nur mit zweitem Faktor (TOTP); ohne eingerichteten Faktor wird er bei der Anmeldung eingerichtet.</summary>
    public bool TwoFactorRequired { get; set; } = true;

    /// <summary>Bei der nächsten Anmeldung muss ein neues Passwort gesetzt werden (vom Administrator vergebenes Passwort).</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>TOTP-Schlüssel (Base32), verschlüsselt; null = kein zweiter Faktor eingerichtet.</summary>
    public string? ProtectedTotpSecret { get; set; }

    /// <summary>Zuletzt angenommener TOTP-Zeitschritt; schützt vor erneuter Verwendung desselben Codes.</summary>
    public long TotpLastStep { get; set; }

    /// <summary>SHA-256 der noch unbenutzten Wiederherstellungscodes, durch „;“ getrennt.</summary>
    public string? RecoveryCodesHash { get; set; }

    /// <summary>Darf Apps koppeln (wirkt nur, wenn die App-Funktion insgesamt eingeschaltet ist).</summary>
    public bool AppAccessAllowed { get; set; } = true;

    public bool HasTotp => ProtectedTotpSecret is not null;
}

public class Dashboard
{
    public int Id { get; set; }

    [Required, MaxLength(100)]
    public string Name { get; set; } = "";

    public int SortOrder { get; set; }
    public bool ShowEventLog { get; set; } = true;
    public bool ShowTestMessages { get; set; }

    /// <summary>Objekte mit Alarm oder Störung in einem eigenen Bereich oben anzeigen.</summary>
    public bool PinAbnormalSites { get; set; }

    public List<DashboardSite> Sites { get; set; } = [];
}

public class DashboardSite
{
    public int Id { get; set; }
    public int DashboardId { get; set; }
    public Dashboard? Dashboard { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>Empfangsport eines Empfangsmoduls.</summary>
public class ReceiverEndpoint
{
    public int Id { get; set; }

    [Required, MaxLength(50)]
    public string ModuleId { get; set; } = "";

    [MaxLength(100)]
    public string Name { get; set; } = "";

    [Required, MaxLength(64)]
    public string BindAddress { get; set; } = "0.0.0.0";

    [Range(1, 65535)]
    public int Port { get; set; }

    public PathRole Role { get; set; }
    public bool Enabled { get; set; } = true;
}

public class SmtpSettings
{
    public int Id { get; set; }
    public bool Enabled { get; set; }
    [MaxLength(200)] public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;
    [MaxLength(200)] public string? UserName { get; set; }
    [MaxLength(1000)] public string? ProtectedPassword { get; set; }
    [MaxLength(254)] public string? FromAddress { get; set; }
    [MaxLength(200)] public string? FromName { get; set; } = "AlarmReceiver";
    [MaxLength(200)] public string? SubjectPrefix { get; set; } = "[Alarm]";

    /// <summary>HTML-Mail (mit automatisch erzeugter Textfassung) statt reiner Textmail.</summary>
    public bool HtmlMail { get; set; } = true;

    /// <summary>Signatur als HTML, wird an jede E-Mail angehängt; die Textfassung entsteht automatisch.</summary>
    [MaxLength(4000)] public string? SignatureHtml { get; set; }
}

/// <summary>Ausgangswarteschlange für Benachrichtigungen (mit Wiederholung).</summary>
public class NotificationOutbox
{
    public long Id { get; set; }
    public long? EventId { get; set; }
    public AlarmEvent? Event { get; set; }
    public NotificationChannel Channel { get; set; }
    [MaxLength(254)] public string Recipient { get; set; } = "";
    [MaxLength(500)] public string Subject { get; set; } = "";
    public string Body { get; set; } = "";

    /// <summary>Body ist HTML (E-Mail); sonst reiner Text (SMS, ältere Einträge).</summary>
    public bool IsHtml { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime? SentUtc { get; set; }
    public DateTime? NextAttemptUtc { get; set; }

    /// <summary>Verzögerte Auslösebenachrichtigung: frühester Versand. Wird vorher zurückgesetzt, wird sie verworfen.</summary>
    public DateTime? DelayedUntilUtc { get; set; }

    /// <summary>Zustand, auf den sich die Benachrichtigung bezieht (z. B. „line:12“) – verknüpft Auslösung und Rücksetzung.</summary>
    [MaxLength(100)] public string? ConditionKey { get; set; }

    /// <summary>Sammelbenachrichtigung: Beginn der Sammelzeit (erste Auslösung); null = Einzelbenachrichtigung.</summary>
    public DateTime? CollectStartUtc { get; set; }

    /// <summary>Sammelbenachrichtigung: gesammelte Meldungen (JSON), daraus werden Betreff und Text erzeugt.</summary>
    public string? CollectedItems { get; set; }

    /// <summary>Rücksetzung, die bis zum Versand dieser Sammelbenachrichtigung zurückgehalten wird.</summary>
    public long? HeldByOutboxId { get; set; }
    public NotificationOutbox? HeldBy { get; set; }
    public int Attempts { get; set; }
    [MaxLength(1000)] public string? LastError { get; set; }
    public bool Abandoned { get; set; }

    /// <summary>SMS: Name des Versandwegs, über den die Nachricht hinausging.</summary>
    [MaxLength(100)] public string? SentVia { get; set; }

    /// <summary>
    /// SMS in Teilen: so viele Zeichen des (getrimmten) Texts sind bereits hinausgegangen. Ein neuer Versuch – auch über
    /// einen anderen Versandweg – sendet nur noch den Rest, damit der Empfänger keine Teile doppelt erhält.
    /// </summary>
    public int SmsSentChars { get; set; }
}

/// <summary>
/// SMS-Versandweg: ein frei konfigurierbarer HTTP-Aufruf (SMS-Anbieter, Mobilfunkrouter o. Ä.). Adresse, Kopfzeilen und
/// Inhalt sind Vorlagen mit Platzhaltern (<see cref="Services.SmsGatewayRequest.Placeholders"/>). Mehrere Versandwege
/// werden in der Reihenfolge <see cref="SortOrder"/> versucht, bis einer die Nachricht annimmt.
/// </summary>
public class SmsGateway
{
    public int Id { get; set; }
    [Required, MaxLength(100)] public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }

    public SmsHttpMethod Method { get; set; } = SmsHttpMethod.Post;
    [Required, MaxLength(1000)] public string Url { get; set; } = "";

    /// <summary>Zusätzliche Kopfzeilen, je Zeile „Name: Wert“.</summary>
    [MaxLength(2000)] public string? Headers { get; set; }

    public SmsBodyFormat BodyFormat { get; set; } = SmsBodyFormat.Json;
    [MaxLength(4000)] public string? Body { get; set; }

    /// <summary>Benutzer und Passwort als HTTP-Basic-Anmeldung senden.</summary>
    public bool BasicAuth { get; set; }
    [MaxLength(200)] public string? UserName { get; set; }

    /// <summary>Passwort bzw. API-Token, verschlüsselt (Platzhalter {{Token}}).</summary>
    [MaxLength(1000)] public string? ProtectedSecret { get; set; }

    /// <summary>Absenderkennung (Platzhalter {{Absender}}).</summary>
    [MaxLength(20)] public string? SenderId { get; set; }

    public SmsNumberFormat NumberFormat { get; set; } = SmsNumberFormat.Plus;

    /// <summary>Landesvorwahl für Nummern ohne internationale Vorwahl (z. B. 0151…).</summary>
    [MaxLength(4)] public string CountryCode { get; set; } = "49";

    /// <summary>Höchstlänge je Anfrage in Zeichen; 0 = unbegrenzt (die Gegenstelle teilt selbst auf).</summary>
    public int MaxLength { get; set; }
    public SmsLongText LongText { get; set; } = SmsLongText.Split;

    /// <summary>Erfolg nur, wenn dieses JSON-Feld der Antwort (z. B. „errorCode“ oder „messages.0.status“) den Wert hat.</summary>
    [MaxLength(200)] public string? SuccessJsonPath { get; set; }
    [MaxLength(200)] public string? SuccessJsonValue { get; set; }

    /// <summary>Erfolg nur, wenn die Antwort diesen Text enthält.</summary>
    [MaxLength(200)] public string? SuccessContains { get; set; }

    /// <summary>
    /// SHA-256-Fingerabdruck des Serverzertifikats (Hex). Gesetzt: genau dieses Zertifikat wird akzeptiert, auch
    /// selbstsigniert (z. B. Router im eigenen Netz); leer: normale Zertifikatsprüfung.
    /// </summary>
    [MaxLength(100)] public string? CertificateSha256 { get; set; }
}

/// <summary>
/// Zugang eines externen Systems (z. B. Kundenportal) zur REST-API unter /api/v1. Authentifizierung mit einem
/// zufälligen Schlüssel als Bearer-Token; gespeichert wird nur dessen SHA-256-Hash.
/// </summary>
public class ApiClient
{
    public int Id { get; set; }

    [Required, MaxLength(100)]
    public string Name { get; set; } = "";

    [MaxLength(500)]
    public string? Description { get; set; }

    /// <summary>SHA-256 des Schlüssels (hex).</summary>
    [Required, MaxLength(64)]
    public string TokenHash { get; set; } = "";

    /// <summary>Anfang des Schlüssels zur Wiedererkennung in der Oberfläche.</summary>
    [MaxLength(16)]
    public string TokenPrefix { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Zugriff auf alle Objekte; sonst nur auf <see cref="Sites"/>.</summary>
    public bool AllSites { get; set; }
    public List<Site> Sites { get; set; } = [];

    public DateTime CreatedUtc { get; set; }

    /// <summary>Schlüssel gilt bis zu diesem Zeitpunkt (null = unbefristet).</summary>
    public DateTime? ExpiresUtc { get; set; }

    public DateTime? LastUsedUtc { get; set; }
    [MaxLength(100)] public string? LastUsedFrom { get; set; }
}

/// <summary>
/// Mit einem Benutzer gekoppelte App (nur lesender Zugriff über /app/v1). Authentifizierung mit einem zufälligen
/// Geräteschlüssel als Bearer-Token; gespeichert wird nur dessen SHA-256-Hash.
/// </summary>
public class AppDevice
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public AppUser? User { get; set; }

    [Required, MaxLength(100)]
    public string Name { get; set; } = "";

    [MaxLength(50)] public string? Platform { get; set; }
    [MaxLength(50)] public string? AppVersion { get; set; }

    /// <summary>SHA-256 des Geräteschlüssels (hex).</summary>
    [Required, MaxLength(64)]
    public string TokenHash { get; set; } = "";

    public DateTime CreatedUtc { get; set; }

    /// <summary>Letzte Nutzung; nach <c>AppAccessService.InactiveAfter</c> ohne Nutzung wird das Gerät gelöscht.</summary>
    public DateTime LastUsedUtc { get; set; }
    [MaxLength(100)] public string? LastUsedFrom { get; set; }

    /// <summary>Registrierungstoken beim Push-Dienst; null = keine Push-Benachrichtigungen.</summary>
    [MaxLength(1000)] public string? PushToken { get; set; }

    /// <summary>Firebase-Projekt, mit dem die App gebaut wurde.</summary>
    [MaxLength(100)] public string? PushProjectId { get; set; }

    /// <summary>Geräteschlüssel für die Inhaltsverschlüsselung, geschützt gespeichert (siehe ISecretProtector).</summary>
    [MaxLength(500)] public string? PushKey { get; set; }

    /// <summary>Kennung der Verbindung in der App (steht unverschlüsselt in der Benachrichtigung).</summary>
    [MaxLength(64)] public string? PushHandle { get; set; }

    /// <summary>Gewählte Meldungsarten (AppPushType, durch Komma getrennt).</summary>
    [MaxLength(200)] public string? PushTypes { get; set; }

    public DateTime? PushRegisteredUtc { get; set; }

    /// <summary>Letzter dauerhafter Zustellfehler an dieses Gerät (z. B. falsches Firebase-Projekt); null = in Ordnung.</summary>
    [MaxLength(500)] public string? PushProblem { get; set; }
}

/// <summary>Angepasste Benachrichtigungsvorlage; ohne Eintrag gilt die eingebaute Standardvorlage.</summary>
public class NotificationTemplate
{
    public int Id { get; set; }
    public NotificationChannel Channel { get; set; }
    public NotificationTemplateKind Kind { get; set; }

    /// <summary>Betreff (nur E-Mail).</summary>
    [MaxLength(500)] public string? Subject { get; set; }

    [MaxLength(8000)] public string Body { get; set; } = "";

    public DateTime UpdatedUtc { get; set; }
    [MaxLength(100)] public string? UpdatedBy { get; set; }
}

/// <summary>Darstellung: Logo und Farben der Oberfläche und der HTML-Mails (eine Zeile).</summary>
public class BrandingSettings
{
    public const string DefaultAccent = "#164194";

    public int Id { get; set; }

    /// <summary>Akzentfarbe (#RRGGBB): Schaltflächen, Links, Auswahl, Kopfzeile der HTML-Mails.</summary>
    [MaxLength(7)] public string AccentColor { get; set; } = DefaultAccent;

    /// <summary>Hintergrund der Kopfzeile der Oberfläche.</summary>
    [MaxLength(7)] public string HeaderColor { get; set; } = DefaultAccent;

    /// <summary>Schrift der Kopfzeile.</summary>
    [MaxLength(7)] public string HeaderTextColor { get; set; } = "#ffffff";

    /// <summary>Eigenes Logo (PNG, JPEG, GIF oder WebP); null = Platzhalterlogo.</summary>
    public byte[]? LogoData { get; set; }
    [MaxLength(50)] public string? LogoContentType { get; set; }
    public DateTime? LogoUpdatedUtc { get; set; }
}

/// <summary>Globale Einstellung als Schlüssel/Wert.</summary>
public class AppSetting
{
    [Key, MaxLength(100)]
    public string Key { get; set; } = "";
    [MaxLength(2000)]
    public string? Value { get; set; }
}

/// <summary>
/// Protokolleintrag einer Benutzer-, API- oder Systemaktion (Audit-Log). Wird nur angefügt; ein Datenbank-Trigger
/// verhindert nachträgliche Änderungen, gelöscht wird nur nach Ablauf der Aufbewahrungsfrist.
/// </summary>
public class AuditEntry
{
    public long Id { get; set; }
    public DateTime TimeUtc { get; set; }

    /// <summary>Benutzername, „API: &lt;Zugang&gt;“ oder „System“.</summary>
    [MaxLength(120)] public string Actor { get; set; } = "";
    [MaxLength(64)] public string? Remote { get; set; }

    /// <summary>Bereich, z. B. „Objekt“, „Benutzer“, „Anmeldung“.</summary>
    [MaxLength(60)] public string Area { get; set; } = "";

    /// <summary>Kurzbeschreibung der Aktion.</summary>
    [MaxLength(300)] public string Action { get; set; } = "";

    /// <summary>Betroffenes Objekt; Name zusätzlich gespeichert, da das Objekt später gelöscht sein kann.</summary>
    public int? SiteId { get; set; }
    [MaxLength(200)] public string? SiteName { get; set; }

    /// <summary>Geänderte Werte (alt → neu), Geheimnisse nur als „geändert“.</summary>
    public string? Details { get; set; }
}
