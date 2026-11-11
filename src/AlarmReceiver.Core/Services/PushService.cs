using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlarmReceiver.AppContracts;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Dienstkonto eines Firebase-Projekts (JSON-Datei aus der Firebase-Konsole). Daraus entsteht das Zugriffstoken für
/// Firebase Cloud Messaging; der private Schlüssel verlässt den Dienst nicht.
/// </summary>
public sealed class FcmServiceAccount
{
    /// <summary>Fest vorgegeben, unabhängig von „token_uri“ in der Datei.</summary>
    public const string TokenUri = "https://oauth2.googleapis.com/token";
    public const string Scope = "https://www.googleapis.com/auth/firebase.messaging";

    private FcmServiceAccount(string projectId, string clientEmail, string? keyId, string privateKeyPem)
    {
        ProjectId = projectId;
        ClientEmail = clientEmail;
        KeyId = keyId;
        PrivateKeyPem = privateKeyPem;
    }

    public string ProjectId { get; }
    public string ClientEmail { get; }
    public string? KeyId { get; }
    private string PrivateKeyPem { get; }

    /// <summary>Liest und prüft die Datei; wirft <see cref="FormatException"/> mit Klartext.</summary>
    public static FcmServiceAccount Parse(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw new FormatException("Die Datei ist kein gültiges JSON.");
        }
        string? Get(string name) => root?[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

        if (Get("type") != "service_account")
            throw new FormatException("Das ist keine Dienstkonto-Datei (\"type\": \"service_account\" fehlt). Bitte in der Firebase-Konsole unter Projekteinstellungen → Dienstkonten einen privaten Schlüssel erzeugen.");
        var projectId = Get("project_id") ?? throw new FormatException("\"project_id\" fehlt.");
        var clientEmail = Get("client_email") ?? throw new FormatException("\"client_email\" fehlt.");
        var key = Get("private_key") ?? throw new FormatException("\"private_key\" fehlt.");
        if (projectId.Length > 100 || !projectId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new FormatException("\"project_id\" ist ungültig.");
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(key);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new FormatException("Der private Schlüssel in der Datei ist nicht lesbar.");
        }
        return new FcmServiceAccount(projectId, clientEmail, Get("private_key_id"), key);
    }

    /// <summary>Signierte Anfrage (JWT, RS256) für das Zugriffstoken.</summary>
    public string CreateAssertion(DateTimeOffset now)
    {
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT" };
        if (KeyId is not null) header["kid"] = KeyId;
        var claims = new JsonObject
        {
            ["iss"] = ClientEmail,
            ["scope"] = Scope,
            ["aud"] = TokenUri,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddHours(1).ToUnixTimeSeconds(),
        };
        var unsigned = Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + Base64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(PrivateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return unsigned + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Eingerichteter Push-Versand (ohne Geheimnis).</summary>
public sealed record PushConfiguration(string ProjectId, string ClientEmail, DateTime? SavedUtc);

/// <summary>
/// Push-Benachrichtigungen an die App: Firebase-Dienstkonto (Administration → App), Registrierung der Geräte über die
/// App-API und Testbenachrichtigungen. Versand: <see cref="PushSender"/>, Auswahl der Meldungen: <see cref="PushPlanner"/>.
/// </summary>
public sealed class PushService(IDbContextFactory<AlarmDbContext> dbFactory, ISecretProtector protector, TimeProvider time)
{
    internal const string KeyAccount = "push.fcm.serviceAccount", KeyProjectId = "push.fcm.projectId",
        KeyClientEmail = "push.fcm.clientEmail", KeySaved = "push.fcm.savedUtc";

    public const int MaxServiceAccountLength = 20_000;

    private readonly object _lock = new();
    private (string Protected, FcmServiceAccount Account)? _account;

    /// <summary>Dienstkonto geändert oder entfernt (Zugriffstoken verwerfen).</summary>
    public event Action? ConfigurationChanged;

    public async Task<PushConfiguration?> GetConfigurationAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var values = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith("push.fcm.")).ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        if (values.GetValueOrDefault(KeyProjectId) is not { Length: > 0 } project || values.GetValueOrDefault(KeyAccount) is not { Length: > 0 }) return null;
        return new PushConfiguration(project, values.GetValueOrDefault(KeyClientEmail) ?? "",
            DateTime.TryParse(values.GetValueOrDefault(KeySaved), null, System.Globalization.DateTimeStyles.RoundtripKind, out var saved) ? saved : null);
    }

    /// <summary>Dienstkonto zum Versand; null = nicht eingerichtet. Wirft <see cref="CryptographicException"/>, wenn es nicht entschlüsselbar ist.</summary>
    public async Task<FcmServiceAccount?> GetAccountAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var stored = await db.Settings.AsNoTracking().Where(s => s.Key == KeyAccount).Select(s => s.Value).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(stored)) return null;
        lock (_lock)
            if (_account is { } cached && cached.Protected == stored) return cached.Account;
        var account = FcmServiceAccount.Parse(protector.Unprotect(stored));
        lock (_lock) _account = (stored, account);
        return account;
    }

    /// <summary>Speichert die Dienstkonto-Datei; liefert einen Fehlertext oder null.</summary>
    public async Task<string?> SaveServiceAccountAsync(string json, AuditActor actor, CancellationToken ct = default)
    {
        if (json.Length > MaxServiceAccountLength) return "Die Datei ist zu groß für eine Dienstkonto-Datei.";
        FcmServiceAccount account;
        try
        {
            account = FcmServiceAccount.Parse(json);
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Settings.Where(x => x.Key.StartsWith("push.fcm.")).ToDictionaryAsync(x => x.Key, ct);
        void Set(string key, string? value)
        {
            if (existing.TryGetValue(key, out var row)) row.Value = value;
            else db.Settings.Add(new AppSetting { Key = key, Value = value });
        }
        var now = time.GetUtcNow().UtcDateTime;
        var previous = existing.GetValueOrDefault(KeyProjectId)?.Value;
        Set(KeyAccount, protector.Protect(json));
        Set(KeyProjectId, account.ProjectId);
        Set(KeyClientEmail, account.ClientEmail);
        Set(KeySaved, now.ToString("O"));
        Audit.Add(db, actor, "App", previous is null || previous == account.ProjectId
            ? $"Firebase-Dienstkonto für Push hinterlegt (Projekt {account.ProjectId})"
            : $"Firebase-Dienstkonto für Push ersetzt (Projekt {previous} → {account.ProjectId})", now);
        await db.SaveChangesAsync(ct);
        lock (_lock) _account = null;
        ConfigurationChanged?.Invoke();
        return null;
    }

    public async Task RemoveServiceAccountAsync(AuditActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Settings.Where(x => x.Key.StartsWith("push.fcm.")).ToListAsync(ct);
        if (rows.Count == 0) return;
        db.Settings.RemoveRange(rows);
        Audit.Add(db, actor, "App", "Firebase-Dienstkonto für Push entfernt", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        lock (_lock) _account = null;
        ConfigurationChanged?.Invoke();
    }

    // ---------------------------------------------------------------- Geräte

    public async Task<AppPushStatus> GetStatusAsync(int deviceId, CancellationToken ct = default)
    {
        var config = await GetConfigurationAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var device = await db.AppDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        return Status(config, device);
    }

    private static AppPushStatus Status(PushConfiguration? config, AppDevice? device)
    {
        var registered = device?.PushToken is not null;
        var problem = device?.PushProblem;
        if (registered && config is not null && device!.PushProjectId != config.ProjectId)
            problem = MismatchText(device.PushProjectId, config.ProjectId);
        return new AppPushStatus(config is not null, config?.ProjectId, registered,
            registered ? ParseTypes(device!.PushTypes) : AppPush.DefaultTypes, problem);
    }

    private static string MismatchText(string? app, string server) =>
        $"Die App wurde mit dem Firebase-Projekt „{app}“ gebaut, dieser Dienst ist für „{server}“ eingerichtet. Push ist nur mit einer App aus demselben Projekt möglich.";

    /// <summary>Registriert das Gerät bzw. ändert Token und Meldungsarten. Liefert den neuen Stand oder einen Fehler.</summary>
    public async Task<(AppPushStatus? Status, string? Error)> RegisterAsync(AppDeviceAccess access, AppPushRegistration r, CancellationToken ct = default)
    {
        if (r.Provider != AppPush.ProviderFcm) return (null, $"Push-Dienst „{r.Provider}“ wird nicht unterstützt.");
        if (string.IsNullOrWhiteSpace(r.Token) || r.Token.Length > 1000 || r.Token.Any(char.IsWhiteSpace)) return (null, "Ungültiges Registrierungstoken.");
        if (!AppPush.IsValidHandle(r.Handle)) return (null, "Ungültige Kennung der Verbindung.");
        if (string.IsNullOrWhiteSpace(r.ProjectId) || r.ProjectId.Length > 100) return (null, "Firebase-Projekt fehlt.");
        byte[] key;
        try
        {
            key = Convert.FromBase64String(r.Key ?? "");
        }
        catch (FormatException)
        {
            key = [];
        }
        if (key.Length != AppPush.KeyLength) return (null, "Ungültiger Geräteschlüssel.");
        var types = (r.Types ?? []).Distinct().ToList();
        if (types.Count == 0 || types.Any(t => !Enum.IsDefined(t))) return (null, "Bitte mindestens eine Meldungsart wählen.");

        var config = await GetConfigurationAsync(ct);
        if (config is null) return (null, "Push-Benachrichtigungen sind auf diesem Dienst nicht eingerichtet (Administration → App).");
        if (r.ProjectId != config.ProjectId) return (null, MismatchText(r.ProjectId, config.ProjectId));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var device = await db.AppDevices.FirstOrDefaultAsync(d => d.Id == access.DeviceId, ct);
        if (device is null) return (null, "Gerät nicht gefunden.");
        var typeText = string.Join(",", types);
        var now = time.GetUtcNow().UtcDateTime;
        var wasRegistered = device.PushToken is not null;
        var typesChanged = device.PushTypes != typeText;
        // Den Geräteschlüssel nur ersetzen, wenn er sich geändert hat (Schutz erzeugt jedes Mal ein anderes Chiffrat).
        if (device.PushKey is null || !SameKey(device.PushKey, key)) device.PushKey = protector.Protect(Convert.ToBase64String(key));
        device.PushToken = r.Token;
        device.PushProjectId = r.ProjectId;
        device.PushHandle = r.Handle;
        device.PushTypes = typeText;
        device.PushProblem = null;
        device.PushRegisteredUtc = now;
        if (!wasRegistered || typesChanged)
            Audit.Add(db, access.Actor, "App", $"Push-Benachrichtigungen für App „{device.Name}“ {(wasRegistered ? "geändert" : "eingeschaltet")}: "
                + string.Join(", ", types.Select(AppPush.NameOf)), now);
        await db.SaveChangesAsync(ct);
        return (Status(config, device), null);
    }

    private bool SameKey(string protectedKey, byte[] key)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(protector.Unprotect(protectedKey)), key);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public async Task UnregisterAsync(AppDeviceAccess access, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var device = await db.AppDevices.FirstOrDefaultAsync(d => d.Id == access.DeviceId, ct);
        if (device?.PushToken is null) return;
        Clear(device);
        Audit.Add(db, access.Actor, "App", $"Push-Benachrichtigungen für App „{device.Name}“ ausgeschaltet", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
    }

    internal static void Clear(AppDevice device)
    {
        device.PushToken = null;
        device.PushKey = null;
        device.PushHandle = null;
        device.PushProjectId = null;
        device.PushRegisteredUtc = null;
    }

    /// <summary>Stellt eine Testbenachrichtigung in die Warteschlange; Fehlertext, wenn das Gerät nicht registriert ist.</summary>
    public async Task<string?> QueueTestAsync(int deviceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var device = await db.AppDevices.Include(d => d.User).FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (device?.PushToken is null) return "Für dieses Gerät sind keine Push-Benachrichtigungen eingeschaltet.";
        var serverName = await db.Settings.AsNoTracking().Where(s => s.Key == "app.serverName").Select(s => s.Value).FirstOrDefaultAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var message = new AppPushMessage(0, now, null, "Testbenachrichtigung",
            "Push-Benachrichtigungen von diesem AlarmReceiver kommen an.", null, serverName ?? "AlarmReceiver", Test: true);
        db.Outbox.Add(PushPlanner.Entry(device, message, null, now));
        await db.SaveChangesAsync(ct);
        return null;
    }

    public static IReadOnlyList<AppPushType> ParseTypes(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => Enum.TryParse<AppPushType>(t, out var v) ? v : (AppPushType?)null).OfType<AppPushType>().ToList();
}

/// <summary>
/// Wählt die Meldungen für Push aus: nur „rote“ Meldungen und nur bei Auslösung (Gefahrenmeldelinie, Ausfall aller
/// Wege, Zeitfensterverletzung), je Gerät nach den in der App gewählten Meldungsarten. Unabhängig von den
/// Benachrichtigungsregeln, ohne Verzögerung und ohne Sammeln.
/// </summary>
public static class PushPlanner
{
    public const string RecipientPrefix = "app:";

    /// <summary>Meldungsart für Push; null = wird nicht gepusht.</summary>
    public static AppPushType? TypeOf(AlarmEvent ev, NotificationTarget target)
    {
        if (ev.Severity is not (EventSeverity.Alarm or EventSeverity.ArmViolation)) return null;
        return target.Category switch
        {
            NotificationCategory.Line when ev.Kind == EventKind.LineActivated => ev.LineType switch
            {
                LineType.Burglary => AppPushType.Burglary,
                LineType.HoldUp => AppPushType.HoldUp,
                LineType.Tamper => AppPushType.Tamper,
                LineType.Fire => AppPushType.Fire,
                LineType.Water => AppPushType.Water,
                LineType.Gas => AppPushType.Gas,
                LineType.Alarm => AppPushType.Alarm,
                _ => null,
            },
            NotificationCategory.TotalFailure when ev.Kind == EventKind.TotalPathFailure => AppPushType.TotalFailure,
            NotificationCategory.ArmWindow when ev.Kind is EventKind.ArmWindowNotArmed or EventKind.ArmWindowNotDisarmed
                or EventKind.DisarmOutsideWindow or EventKind.ArmedInsideDisarmWindow => AppPushType.ArmWindow,
            _ => null,
        };
    }

    /// <summary>Stellt die Push-Benachrichtigungen zu einer Auslösung in die Warteschlange (im selben Arbeitsschritt gespeichert).</summary>
    public static async Task PlanAsync(AlarmDbContext db, Site site, AlarmEvent ev, NotificationTarget target, TimeZoneInfo tz,
        DateTime nowUtc, CancellationToken ct)
    {
        if (!site.Enabled || TypeOf(ev, target) is not { } type) return;
        var settings = await db.Settings.AsNoTracking()
            .Where(s => s.Key == "app.enabled" || s.Key == "app.serverName" || s.Key == PushService.KeyProjectId)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        if (settings.GetValueOrDefault("app.enabled") != "1" || settings.GetValueOrDefault(PushService.KeyProjectId) is not { Length: > 0 } project) return;

        var devices = await db.AppDevices.Include(d => d.User)
            .Where(d => d.PushToken != null && d.PushProjectId == project && d.User!.Enabled && d.User.AppAccessAllowed)
            .ToListAsync(ct);
        var receivers = devices.Where(d => PushService.ParseTypes(d.PushTypes).Contains(type)).ToList();
        if (receivers.Count == 0) return;

        var message = Message(site, ev, type, settings.GetValueOrDefault("app.serverName") ?? "AlarmReceiver", tz);
        foreach (var d in receivers) db.Outbox.Add(Entry(d, message, ev, nowUtc));
    }

    internal static AppPushMessage Message(Site site, AlarmEvent ev, AppPushType type, string serverName, TimeZoneInfo tz)
    {
        var what = type switch
        {
            AppPushType.TotalFailure or AppPushType.ArmWindow => NotificationPlanner.KindText(ev.Kind),
            _ => NotificationPlanner.KindText(ev.Kind, ev.LineType),
        };
        var details = new List<string>();
        if (ev.LineNumber is { } n && type is not AppPushType.TotalFailure)
            details.Add(string.IsNullOrWhiteSpace(ev.ConfiguredText) ? $"Linie {n}" : $"Linie {n} {ev.ConfiguredText}");
        if (!string.IsNullOrWhiteSpace(ev.TransmittedText) && ev.TransmittedText != ev.ConfiguredText) details.Add(ev.TransmittedText!);
        if (!string.IsNullOrWhiteSpace(ev.AreaName)) details.Add(ev.AreaName!);
        details.Add(TimeZoneInfo.ConvertTimeFromUtc(ev.ReceivedUtc, tz).ToString("dd.MM.yyyy HH:mm:ss"));
        return new AppPushMessage(0, ev.ReceivedUtc, type, $"{what} – {ev.SiteName ?? site.Name}", string.Join(" · ", details), site.Id, serverName);
    }

    internal static NotificationOutbox Entry(AppDevice device, AppPushMessage message, AlarmEvent? ev, DateTime nowUtc)
    {
        var recipient = $"{RecipientPrefix}{device.Id} {device.Name}" + (device.User is { } u ? $" ({u.UserName})" : "");
        return new NotificationOutbox
        {
            Event = ev,
            Channel = NotificationChannel.Push,
            Recipient = recipient.Length > 254 ? recipient[..254] : recipient,
            Subject = message.Title.Length > 500 ? message.Title[..500] : message.Title,
            Body = JsonSerializer.Serialize(message, AppPushJsonContext.Default.AppPushMessage),
            CreatedUtc = nowUtc,
            NextAttemptUtc = nowUtc,
        };
    }

    /// <summary>Geräte-Id aus dem Empfänger „app:&lt;Id&gt; …“.</summary>
    public static int? DeviceIdOf(string recipient)
    {
        if (!recipient.StartsWith(RecipientPrefix, StringComparison.Ordinal)) return null;
        var digits = new string(recipient[RecipientPrefix.Length..].TakeWhile(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, out var id) ? id : null;
    }
}
