using System.Text.Json;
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

// ---------------------------------------------------------------- Push-Benachrichtigungen

/// <summary>Meldungsarten, die als Push-Benachrichtigung hinausgehen können (nur „rote“ Meldungen, nur bei Auslösung).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppPushType>))]
public enum AppPushType
{
    Burglary,
    HoldUp,
    Tamper,
    Fire,
    Water,
    Gas,

    /// <summary>Alarmlinie ohne nähere Art.</summary>
    Alarm,

    /// <summary>Ausfall aller Übertragungswege.</summary>
    TotalFailure,

    /// <summary>Verletzung des Scharf/Unscharf-Zeitfensters.</summary>
    ArmWindow,
}

public static class AppPush
{
    /// <summary>Firebase Cloud Messaging (Android).</summary>
    public const string ProviderFcm = "fcm";

    /// <summary>Paketname der Android-App; unter diesem Namen wird sie im Firebase-Projekt registriert.</summary>
    public const string AndroidPackage = "de.tikayevent.alarmreceiver";

    /// <summary>Länge des Geräteschlüssels für die Inhaltsverschlüsselung (AES-256-GCM).</summary>
    public const int KeyLength = 32;

    /// <summary>Voreinstellung: Überfall, Einbruch, Sabotage.</summary>
    public static readonly IReadOnlyList<AppPushType> DefaultTypes = [AppPushType.HoldUp, AppPushType.Burglary, AppPushType.Tamper];

    /// <summary>Reihenfolge und Bezeichnung für Auswahllisten.</summary>
    public static readonly IReadOnlyList<(AppPushType Type, string Name)> Types =
    [
        (AppPushType.HoldUp, "Überfall"),
        (AppPushType.Burglary, "Einbruch"),
        (AppPushType.Tamper, "Sabotage"),
        (AppPushType.Fire, "Brand"),
        (AppPushType.Water, "Wasser"),
        (AppPushType.Gas, "Gas"),
        (AppPushType.Alarm, "Alarm (sonstige Alarmlinie)"),
        (AppPushType.TotalFailure, "Ausfall aller Übertragungswege"),
        (AppPushType.ArmWindow, "Zeitfensterverletzung"),
    ];

    public static string NameOf(AppPushType type) => Types.FirstOrDefault(t => t.Type == type).Name ?? type.ToString();

    /// <summary>Gültige Kennung einer Push-Registrierung (<see cref="AppPushRegistration.Handle"/>).</summary>
    public static bool IsValidHandle(string? handle) =>
        handle is { Length: >= 16 and <= 64 } h && h.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9');
}

/// <summary>Stand der Push-Benachrichtigungen dieses Geräts (<c>GET /push</c>).</summary>
/// <param name="ServerReady">Der Dienst ist für Push eingerichtet (Firebase-Dienstkonto hinterlegt).</param>
/// <param name="ProjectId">Firebase-Projekt des Dienstes.</param>
/// <param name="Registered">Dieses Gerät ist registriert und erhält Push-Benachrichtigungen.</param>
/// <param name="Types">Gewählte Meldungsarten (nicht registriert: Voreinstellung).</param>
/// <param name="Problem">Letzter Fehler der Zustellung an dieses Gerät, z. B. falsches Firebase-Projekt.</param>
/// <param name="Firebase">
/// Firebase-Konfiguration für die App (aus der google-services.json des Dienstes); null, solange sie im Dienst nicht
/// hinterlegt ist. Die App startet Firebase erst damit, wenn Push eingeschaltet wird – sie enthält selbst keine.
/// </param>
public sealed record AppPushStatus(bool ServerReady, string? ProjectId, bool Registered, IReadOnlyList<AppPushType> Types, string? Problem,
    AppPushFirebase? Firebase = null);

/// <summary>
/// Firebase-Konfiguration der Android-App eines Dienstes. Kein Geheimnis (steht sonst in jeder APK), aber an das
/// Firebase-Projekt des Betreibers gebunden.
/// </summary>
/// <param name="ProjectId">Projekt-ID, z. B. „alarmreceiver-a7298“.</param>
/// <param name="ApplicationId">„mobilesdk_app_id“ der Android-App <see cref="AppPush.AndroidPackage"/>.</param>
/// <param name="ApiKey">API-Schlüssel („current_key“).</param>
/// <param name="SenderId">Projektnummer („project_number“).</param>
public sealed record AppPushFirebase(string ProjectId, string ApplicationId, string ApiKey, string SenderId);

/// <summary>Push-Registrierung bzw. Änderung der Meldungsarten (<c>PUT /push</c>).</summary>
/// <param name="Provider"><see cref="AppPush.ProviderFcm"/></param>
/// <param name="ProjectId">Firebase-Projekt, mit dem die App Firebase gestartet hat.</param>
/// <param name="Token">Registrierungstoken des Geräts beim Push-Dienst.</param>
/// <param name="Key">Geräteschlüssel (Base64, <see cref="AppPush.KeyLength"/> Bytes): Der Dienst verschlüsselt damit den Inhalt.</param>
/// <param name="Handle">Zufällige Kennung dieser Verbindung in der App (16–64 Zeichen a–z, 0–9); steht unverschlüsselt in jeder Benachrichtigung.</param>
public sealed record AppPushRegistration(string Provider, string ProjectId, string Token, string Key, string Handle, IReadOnlyList<AppPushType> Types);

/// <summary>Inhalt einer Push-Benachrichtigung; wird verschlüsselt übertragen (<see cref="AppPushCrypto"/>).</summary>
/// <param name="EventId">Meldung in der Meldungsliste; 0 bei einer Testbenachrichtigung.</param>
/// <param name="Title">z. B. „Einbruch – Lager Nord“</param>
/// <param name="Text">z. B. „Linie 3 Halle hinten · SB 1“</param>
public sealed record AppPushMessage(
    long EventId, DateTime TimeUtc, AppPushType? Type, string Title, string Text, int? SiteId, string? ServerName, bool Test = false);

/// <summary>
/// Verschlüsselung des Push-Inhalts mit AES-256-GCM und dem Geräteschlüssel. Die Benachrichtigung enthält als Daten
/// <c>v</c> (Version, „1“), <c>h</c> (Handle der Verbindung), <c>n</c> (Nonce, Base64) und <c>d</c> (Chiffrat mit Tag,
/// Base64). Der Handle ist zugleich zusätzlich authentisierte Daten. Der Push-Dienst sieht nur diese Werte.
/// </summary>
public static class AppPushCrypto
{
    public const string Version = "1";
    public const string FieldVersion = "v", FieldHandle = "h", FieldNonce = "n", FieldData = "d";
    private const int NonceLength = 12, TagLength = 16;

    public static IReadOnlyDictionary<string, string> Seal(byte[] key, string handle, byte[] plaintext)
    {
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(NonceLength);
        var output = new byte[plaintext.Length + TagLength];
        using (var aes = new System.Security.Cryptography.AesGcm(key, TagLength))
            aes.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), System.Text.Encoding.UTF8.GetBytes(handle));
        return new Dictionary<string, string>
        {
            [FieldVersion] = Version,
            [FieldHandle] = handle,
            [FieldNonce] = Convert.ToBase64String(nonce),
            [FieldData] = Convert.ToBase64String(output),
        };
    }

    /// <summary>Entschlüsselt; null bei fremdem Format, falschem Schlüssel oder veränderten Daten.</summary>
    public static byte[]? Open(byte[] key, IReadOnlyDictionary<string, string> data)
    {
        try
        {
            if (data.GetValueOrDefault(FieldVersion) != Version || data.GetValueOrDefault(FieldHandle) is not { } handle
                || data.GetValueOrDefault(FieldNonce) is not { } n || data.GetValueOrDefault(FieldData) is not { } d) return null;
            var nonce = Convert.FromBase64String(n);
            var sealedData = Convert.FromBase64String(d);
            if (nonce.Length != NonceLength || sealedData.Length < TagLength) return null;
            var plaintext = new byte[sealedData.Length - TagLength];
            using var aes = new System.Security.Cryptography.AesGcm(key, TagLength);
            aes.Decrypt(nonce, sealedData.AsSpan(0, plaintext.Length), sealedData.AsSpan(plaintext.Length), plaintext, System.Text.Encoding.UTF8.GetBytes(handle));
            return plaintext;
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AppPushMessage))]
[JsonSerializable(typeof(AppPushFirebase))]
public sealed partial class AppPushJsonContext : JsonSerializerContext;
