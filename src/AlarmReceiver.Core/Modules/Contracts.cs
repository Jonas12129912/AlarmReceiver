using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Modules;

/// <summary>
/// Empfangsmodul (z. B. VdS 2465-S2). Wird vom Kerndienst gestartet, gestoppt und bei
/// Konfigurationsänderungen neu gestartet.
/// </summary>
public interface IReceiverModule
{
    /// <summary>Kurze, stabile Kennung, z. B. "vds2465".</summary>
    string Id { get; }

    string DisplayName { get; }

    ModuleState State { get; }

    string? StatusText { get; }

    Task StartAsync(CancellationToken ct);

    Task StopAsync(CancellationToken ct);

    IReadOnlyList<ModuleConnection> GetConnections();
}

public enum ModuleState
{
    Stopped,
    Starting,
    Running,
    Faulted,
}

public sealed record ModuleConnection(
    Guid ConnectionId,
    string Remote,
    string Local,
    PathRole Role,
    int? SiteId,
    string? SiteName,
    bool Encrypted,
    DateTime ConnectedUtc,
    DateTime LastTrafficUtc);

/// <summary>Schnittstelle des Kerndienstes für Empfangsmodule.</summary>
public interface IAlarmCore
{
    /// <summary>Konfigurierte Empfangsports eines Moduls.</summary>
    IReadOnlyList<ReceiverEndpoint> GetEndpoints(string moduleId);

    /// <summary>Sucht eine AÜE anhand ihrer Identnummer.</summary>
    TransmitterConfig? FindByIdent(string identNumber);

    /// <summary>
    /// Alle Übertragungswege mit dieser Schlüsselnummer (verschlüsselte Verbindungen). Schlüsselnummern sind
    /// objektbezogen; welcher Schlüssel passt, entscheidet die Entschlüsselung des ersten Telegramms. Wege mit
    /// <paramref name="preferredRole"/> stehen vorn.
    /// </summary>
    IReadOnlyList<(TransmitterConfig Transmitter, PathConfig Path)> FindByKeyNumber(int keyNumber, PathRole preferredRole);

    /// <summary>
    /// Übergibt empfangene Meldungen. Die Rückgabe erfolgt erst nach dauerhafter Speicherung,
    /// damit das Modul anschließend quittieren kann.
    /// </summary>
    Task SubmitAsync(IncomingMessage message, CancellationToken ct);

    /// <summary>Meldet Auf- bzw. Abbau / Ausfall einer Verbindung.</summary>
    Task ReportConnectionAsync(ConnectionReport report, CancellationToken ct);

    /// <summary>Meldet Protokollfehler, unbekannte Sender usw.</summary>
    Task ReportProblemAsync(ModuleProblem problem, CancellationToken ct);

    /// <summary>Sucht eine SecurIP-ÜE anhand ihres Identifikators (VdS 2465-2 5.3.4).</summary>
    TransmitterConfig? FindBySecurIpIdentifier(long identifier);

    /// <summary>
    /// Speichert den bei der Erstinbetriebnahme vergebenen MASTER_KEY dauerhaft, bevor er an die ÜE gesendet wird
    /// (VdS 2465-2 9.1). Der INIT_KEY bleibt erhalten, bis sich die ÜE mit dem MASTER_KEY angemeldet hat
    /// (<see cref="CompleteSecurIpCommissioningAsync"/>) – so bleibt eine ÜE, die den MASTER_KEY nicht übernommen hat,
    /// erreichbar. Die Rückgabe erfolgt erst nach dauerhafter Speicherung.
    /// </summary>
    Task StoreSecurIpMasterKeyAsync(int siteId, byte[] masterKey, CancellationToken ct);

    /// <summary>
    /// Erste Anmeldung mit dem MASTER_KEY: löscht den INIT_KEY, sofern noch <paramref name="masterKey"/> hinterlegt
    /// ist, und schließt die Erstinbetriebnahme ab.
    /// </summary>
    Task CompleteSecurIpCommissioningAsync(int siteId, byte[] masterKey, CancellationToken ct);

    /// <summary>Übermittelt Geräteidentifikation und ermittelte Zeitabweichung einer ÜE.</summary>
    Task ReportDeviceInfoAsync(int siteId, string? deviceInfo, int? clockOffsetSeconds, CancellationToken ct);
}

/// <summary>
/// Schlüsselmaterial einer SecurIP-ÜE. Sind beide Schlüssel gesetzt, ist die Erstinbetriebnahme noch nicht durch eine
/// Anmeldung mit dem MASTER_KEY abgeschlossen.
/// </summary>
public sealed record SecurIpCredentials(long Identifier, byte[]? InitKey, byte[]? MasterKey);

public sealed record TransmitterConfig(
    int SiteId,
    string SiteName,
    string IdentNumber,
    bool Enabled,
    IReadOnlyList<PathConfig> Paths,
    ReceiverProtocol Protocol = ReceiverProtocol.Vds2465S2,
    SecurIpCredentials? SecurIp = null)
{
    public PathConfig? Path(PathRole role) => Paths.FirstOrDefault(p => p.Role == role);
}

public sealed record PathConfig(
    PathRole Role,
    ConnectionMode Mode,
    bool Enabled,
    bool Encrypted,
    int? KeyNumber,
    byte[]? Key,
    int PollIntervalSeconds,
    int StandingTimeoutSeconds);

/// <summary>Normalisierte Meldung einer Linie.</summary>
/// <param name="LineNumber">Linie 1–255.</param>
/// <param name="Active">Ausgelöst (true) bzw. zurückgesetzt (false).</param>
/// <param name="Armed">Gesetzt, wenn die Meldung explizit Scharf (true) / Unscharf (false) bedeutet.</param>
/// <param name="Text">Vom Sender übertragener Text, sofern vorhanden.</param>
/// <param name="Description">Protokollspezifische Beschreibung (z. B. Meldungsart).</param>
/// <param name="IsDeviceMessage">Meldung betrifft das Gerät (Störung, Ausgang, gesamte Zentrale) und keine Meldelinie.</param>
/// <param name="StatusOnly">Zustandsabgleich (Status/Blockstatus): nur bei tatsächlicher Änderung ein Ereignis erzeugen.</param>
/// <param name="MessageCode">Meldungsart nach VdS 2465 Teil 1 (Bit 7 = Rücksetzung), sofern bekannt – Schlüssel in die Eventcodetabelle VdS 2465-5.</param>
/// <param name="DeviceCondition">Störung bzw. Zustand der ÜE/Zentrale als eindeutiger Schlüssel (gleich für Auslösung und Rücksetzung) – wird auf Linie 0 geführt, sofern diese angelegt ist.</param>
/// <param name="Area">Bereich aus der Meldung (VdS 2465), 0 = ohne Angabe. Bei einer EMZ = Sicherungsbereich der Scharf/Unscharf-Meldung.</param>
/// <param name="IsInformation">Einmaliges Ereignis ohne Zustand (Abschaltung bei Notschärfung, Rücksetzen, Neustart): neutral, ändert keinen Linienzustand (auch nicht Linie 0).</param>
/// <param name="EventCounter">Ereigniszähler der ÜE (VdS 2465-3), 0 = keiner bzw. nach Neustart nicht fortgeführt.</param>
public sealed record LineSignal(int LineNumber, bool Active, bool? Armed, string? Text, string? Description, bool IsDeviceMessage = false, bool StatusOnly = false, byte? MessageCode = null, string? DeviceCondition = null, int Area = 0, bool IsInformation = false, uint EventCounter = 0);

public sealed record IncomingMessage(
    string ModuleId,
    int SiteId,
    PathRole Role,
    string? Remote,
    DateTimeOffset? TransmitterTimestamp,
    bool IsTestMessage,
    IReadOnlyList<LineSignal> Signals,
    string? Raw);

public enum ConnectionReportKind
{
    /// <summary>Verbindung aufgebaut und AÜE identifiziert.</summary>
    Established,

    /// <summary>Verbindung regulär beendet bzw. vom Sender getrennt.</summary>
    Closed,

    /// <summary>Überwachungszeit ohne Protokollverkehr überschritten.</summary>
    Timeout,
}

public sealed record ConnectionReport(
    string ModuleId,
    Guid ConnectionId,
    int SiteId,
    PathRole Role,
    ConnectionMode Mode,
    ConnectionReportKind Kind,
    string? Remote,
    DateTime LastTrafficUtc,
    string? Details = null);

public sealed record ModuleProblem(string ModuleId, EventKind Kind, string Message, int? SiteId = null, string? Remote = null, string? Raw = null);
