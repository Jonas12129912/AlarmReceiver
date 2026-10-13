using System.Text.Json.Serialization;

namespace AlarmReceiver.AppContracts;

// Datenformat der App-API (/app/v1). Änderungen hier ändern den Vertrag zwischen Dienst und App – siehe docs/api/app-api.md.

public static class AppApi
{
    public const string BasePath = "/app/v1";

    /// <summary>Präfix der Geräteschlüssel („Authorization: Bearer ara_…“).</summary>
    public const string TokenPrefix = "ara_";

    /// <summary>Schema des QR-Codes zur Kopplung.</summary>
    public const string LinkScheme = "alarmreceiver";
}

/// <summary>
/// Inhalt des QR-Codes: <c>alarmreceiver://pair?url=&lt;Basis-URL&gt;&amp;code=&lt;Einmalcode&gt;[&amp;pin=&lt;SPKI-SHA-256, Base64&gt;]</c>.
/// </summary>
/// <param name="Url">Öffentliche Basis-URL der App-API ohne „/app/v1“, z. B. https://alarm.example.org:8443.</param>
/// <param name="Code">Einmalcode, 10 Minuten gültig.</param>
/// <param name="Pin">
/// Nur bei Direktzugriff ohne Reverse Proxy: SHA-256 des öffentlichen Schlüssels (SubjectPublicKeyInfo) des
/// Dienstzertifikats; die App akzeptiert dann nur dieses Zertifikat. Ohne Pin gilt die normale Zertifikatsprüfung.
/// </param>
public sealed record AppPairingLink(string Url, string Code, string? Pin)
{
    public string ToUri() =>
        $"{AppApi.LinkScheme}://pair?url={Uri.EscapeDataString(Url)}&code={Uri.EscapeDataString(Code)}"
        + (Pin is null ? "" : $"&pin={Uri.EscapeDataString(Pin)}");

    public static AppPairingLink? TryParse(string? text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != AppApi.LinkScheme || uri.Host != "pair") return null;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .GroupBy(p => p[0])
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]));
        if (!query.TryGetValue("url", out var url) || !query.TryGetValue("code", out var code)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps || code.Length == 0) return null;
        return new AppPairingLink(url.TrimEnd('/'), code, query.GetValueOrDefault("pin"));
    }
}

/// <param name="DeviceName">Anzeigename des Geräts, z. B. „T Phone 3 (Max)“.</param>
public sealed record AppPairRequest(string Code, string DeviceName, string? Platform = null, string? AppVersion = null);

/// <param name="Token">Geräteschlüssel; wird nur dieses eine Mal übermittelt.</param>
public sealed record AppPairResponse(string Token, AppSession Session);

/// <param name="InstanceId">Kennung der AlarmReceiver-Installation; erkennt doppelt eingerichtete Verbindungen.</param>
public sealed record AppSession(
    string InstanceId, string ServerName, string UserName, string DisplayName,
    int DeviceId, string DeviceName, DateTime ServerTimeUtc);

[JsonConverter(typeof(JsonStringEnumConverter<AppSeverity>))]
public enum AppSeverity
{
    /// <summary>grün bzw. neutral</summary>
    Normal,

    /// <summary>gelb: Störung</summary>
    Fault,

    /// <summary>rot: Alarm, Ausfall aller Wege</summary>
    Alarm,

    /// <summary>rot: Verletzung des Scharf/Unscharf-Zeitfensters</summary>
    ArmViolation,
}

public sealed record AppDashboardSummary(int Id, string Name);

/// <param name="PinAbnormalSites">Objekte mit Alarm oder Störung in einem eigenen Bereich oben anzeigen.</param>
/// <param name="Sites">In der eingestellten Reihenfolge.</param>
public sealed record AppDashboard(int Id, string Name, bool PinAbnormalSites, IReadOnlyList<AppSiteStatus> Sites);

/// <param name="Severity">Gesamtzustand des Objekts (schlechtester Weg bzw. schlechteste Linie).</param>
/// <param name="Acknowledged">
/// Alle Auslösungen und Zeitfensterverletzungen sind quittiert und kein Weg ist gestört: Das Objekt behält seine Farbe,
/// gehört aber nicht mehr in den Bereich „Alarm / Störung“. Ältere Dienste liefern das Feld nicht (false).
/// </param>
public sealed record AppSiteStatus(
    int Id, string Name, string? SiteNumber, string? Address, bool Enabled, AppSeverity Severity,
    IReadOnlyList<AppPathStatus> Paths, IReadOnlyList<AppLineStatus> Lines, bool Acknowledged = false);

[JsonConverter(typeof(JsonStringEnumConverter<AppPathRole>))]
public enum AppPathRole { Primary, Secondary }

/// <param name="Standing">stehende Verbindung (sonst bedarfsgesteuert)</param>
public sealed record AppPathStatus(
    AppPathRole Role, bool Standing, bool Connected, bool Failed, DateTime? FailedSinceUtc, DateTime? LastActivityUtc,
    int TestIntervalSeconds, bool Encrypted, AppSeverity Severity);

[JsonConverter(typeof(JsonStringEnumConverter<AppLineState>))]
public enum AppLineState
{
    /// <summary>Ruhe</summary>
    Idle,

    /// <summary>ausgelöst</summary>
    Active,

    /// <summary>Scharf/Unscharf-Linie: scharf</summary>
    Armed,

    /// <summary>Scharf/Unscharf-Linie: unscharf</summary>
    Disarmed,
}

/// <param name="Type">Linienart als Text, z. B. „Einbruch“.</param>
/// <param name="Area">Sicherungsbereich („SB 1“, „Alle“), nur bei Objekten mit mehreren Bereichen.</param>
/// <param name="Known">false, solange für die Linie noch keine Meldung empfangen wurde.</param>
/// <param name="Unacknowledged">Auslösung bzw. Zeitfensterverletzung noch nicht quittiert.</param>
public sealed record AppLineStatus(
    int Number, string Type, string? Text, string? Area, AppLineState State, bool ArmViolation, AppSeverity Severity,
    bool Known, DateTime? LastChangeUtc, string? LastTransmittedText, bool Unacknowledged = false);

public sealed record AppArea(int Number, string Name);

/// <param name="Protocol">„VdS 2465-S2“ oder „VdS-SecurIP“.</param>
public sealed record AppSiteDetail(AppSiteStatus Status, string Protocol, string? DeviceInfo, IReadOnlyList<AppArea> Areas);

[JsonConverter(typeof(JsonStringEnumConverter<AppEventStyle>))]
public enum AppEventStyle { Normal, Critical, Fault, Restore, Info, Warning }

/// <param name="Status">Art der Meldung, z. B. „Einbruch (Primär)“.</param>
/// <param name="MessageType">Klartext der übertragenen Meldungsart (Eventcodetabelle), falls vorhanden.</param>
/// <param name="Details">Zusatzangaben, z. B. Inhalt von Systemmeldungen.</param>
public sealed record AppEvent(
    long Id, DateTime ReceivedUtc, DateTimeOffset? TransmitterTime, int? SiteId, string? SiteName, int? LineNumber,
    string Status, string? MessageType, string? LineText, string? TransmittedText, string? Area,
    AppSeverity Severity, AppEventStyle Style, string? Details = null);

/// <param name="NextBefore">Für die nächste Seite als „before“ übergeben; null = keine weiteren Meldungen.</param>
public sealed record AppEventPage(IReadOnlyList<AppEvent> Items, long? NextBefore);

[JsonConverter(typeof(JsonStringEnumConverter<AppEventCategory>))]
public enum AppEventCategory { All, Critical, Lines, ArmState, Paths, System, AtypicalArm, AtypicalDisarm }
