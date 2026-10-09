using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>Einstellungen der App-Funktion (Administration → App).</summary>
/// <param name="Enabled">App-Funktion insgesamt; aus = eigener Port wird nicht geöffnet (nach Neustart).</param>
/// <param name="Port">Eigener HTTPS-Port der App-API (Änderung nach Neustart).</param>
/// <param name="PublicUrl">Öffentliche Basis-URL, unter der die App den Dienst erreicht (ggf. über Reverse Proxy).</param>
/// <param name="PinCertificate">Fingerabdruck des Dienstzertifikats an die App übergeben (nur bei Direktzugriff ohne Proxy).</param>
/// <param name="TrustedProxies">IP-Adressen der Reverse Proxys, deren X-Forwarded-For übernommen wird (Änderung nach Neustart).</param>
/// <param name="ServerName">Anzeigename dieses Dienstes in der App.</param>
public sealed record AppAccessSettings(bool Enabled, int Port, string? PublicUrl, bool PinCertificate, string? TrustedProxies, string ServerName)
{
    public const int DefaultPort = 5444;

    public static AppAccessSettings Default { get; } = new(false, DefaultPort, null, false, null, "AlarmReceiver");

    public IReadOnlyList<IPAddress> ProxyAddresses() =>
        (TrustedProxies ?? "").Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => IPAddress.TryParse(s, out var ip) ? ip : null).OfType<IPAddress>().ToList();
}

/// <summary>Authentifizierte App: Gerät und Benutzer.</summary>
public sealed record AppDeviceAccess(int DeviceId, string DeviceName, int UserId, string UserName, string DisplayName, string? Remote)
{
    /// <summary>Handelnder für das Protokoll: Benutzer mit Zusatz „(App)“ und IP-Adresse.</summary>
    public AuditActor Actor => new($"{UserName} (App)", Remote);
}

public enum AppPairingError
{
    None,

    /// <summary>Code unbekannt, abgelaufen oder bereits verwendet.</summary>
    InvalidCode,

    /// <summary>App-Funktion aus, Benutzer deaktiviert oder für die App nicht freigegeben.</summary>
    NotAllowed,

    /// <summary>Höchstzahl gekoppelter Geräte erreicht.</summary>
    TooManyDevices,
}

public sealed record AppPairingResult(AppPairingError Error, string? Token = null, AppDeviceAccess? Access = null);

/// <summary>
/// App-Zugang: Einstellungen, Kopplung per Einmalcode (QR-Code unter „Mein Konto“), Geräteschlüssel und Verwaltung der
/// Geräte. Geräteschlüssel: „ara_“ + 32 Zufallsbytes (Base64url), nur bei der Kopplung übertragen; gespeichert wird der
/// SHA-256-Hash. Nicht genutzte Geräte werden nach <see cref="InactiveAfter"/> gelöscht.
/// </summary>
public sealed class AppAccessService(IDbContextFactory<AlarmDbContext> dbFactory, TimeProvider time)
{
    public const string TokenPrefix = "ara_";
    public const int MaxDevicesPerUser = 3;
    public static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan InactiveAfter = TimeSpan.FromDays(180);

    private const string KeyEnabled = "app.enabled", KeyPort = "app.port", KeyPublicUrl = "app.publicUrl",
        KeyPin = "app.pinCertificate", KeyProxies = "app.trustedProxies", KeyServerName = "app.serverName",
        KeyInstanceId = "app.instanceId";

    /// <summary>Letzte Nutzung höchstens so oft speichern, damit nicht jeder Aufruf schreibt.</summary>
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (int UserId, DateTimeOffset Expires)> _codes = new();
    private AppAccessSettings _settings = AppAccessSettings.Default;

    public AppAccessSettings Settings => _settings;

    public string InstanceId { get; private set; } = "";

    /// <summary>Port, auf dem die App-API seit dem Start erreichbar ist (null = nicht geöffnet).</summary>
    public int? ActivePort { get; private set; }

    /// <summary>Seit dem Start übernommene Reverse Proxys.</summary>
    public string? ActiveTrustedProxies { get; private set; }

    /// <summary>Vom Host beim Start gesetzt: so ist der Port tatsächlich geöffnet.</summary>
    public void MarkStarted(int? port, string? trustedProxies)
    {
        ActivePort = port;
        ActiveTrustedProxies = trustedProxies;
    }

    /// <summary>Gespeicherte Einstellungen weichen vom laufenden Stand ab; wirksam nach Neustart des Dienstes.</summary>
    public bool RestartRequired =>
        (_settings.Enabled ? _settings.Port : (int?)null) != ActivePort
        || (_settings.Enabled && (_settings.TrustedProxies ?? "") != (ActiveTrustedProxies ?? ""));

    /// <summary>Gekoppelte Geräte eines Benutzers haben sich geändert (für die Anzeige unter „Mein Konto“).</summary>
    public event Action<int>? DevicesChanged;

    public async Task<AppAccessSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var values = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith("app.")).ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        if (values.GetValueOrDefault(KeyInstanceId) is not { Length: > 0 } instance)
        {
            instance = Guid.NewGuid().ToString("N");
            db.Settings.Add(new AppSetting { Key = KeyInstanceId, Value = instance });
            await db.SaveChangesAsync(ct);
        }
        InstanceId = instance;
        return _settings = Parse(values);
    }

    /// <summary>
    /// Liest die Einstellungen beim Start, bevor Dienste und Webserver aufgebaut sind (der Port muss vorher feststehen);
    /// ohne Datenbank bzw. Tabelle gelten die Standardwerte (aus).
    /// </summary>
    public static AppAccessSettings ReadAtStartup(string connectionString)
    {
        try
        {
            // eigener Cache und kein Pool: eine im gemeinsamen Cache (Cache=Shared) verbliebene Nur-Lese-Verbindung würde
            // alle späteren Verbindungen schreibgeschützt machen
            var readOnly = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString)
            {
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Cache = Microsoft.Data.Sqlite.SqliteCacheMode.Private,
                Pooling = false,
            };
            using var db = new AlarmDbContext(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite(readOnly.ToString()).Options);
            return Parse(db.Settings.AsNoTracking().Where(s => s.Key.StartsWith("app.")).ToDictionary(s => s.Key, s => s.Value));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return AppAccessSettings.Default;
        }
    }

    private static AppAccessSettings Parse(Dictionary<string, string?> values)
    {
        var d = AppAccessSettings.Default;
        return new AppAccessSettings(
            values.GetValueOrDefault(KeyEnabled) == "1",
            int.TryParse(values.GetValueOrDefault(KeyPort), out var port) ? port : d.Port,
            values.GetValueOrDefault(KeyPublicUrl),
            values.GetValueOrDefault(KeyPin) == "1",
            values.GetValueOrDefault(KeyProxies),
            values.GetValueOrDefault(KeyServerName) is { Length: > 0 } name ? name : d.ServerName);
    }

    public static string? Validate(AppAccessSettings s)
    {
        // unter Linux ohne Berechtigung für Ports unter 1024 (CapabilityBoundingSet der Unit leer)
        if (s.Port is < 1024 or > 65535) return "Der Port muss zwischen 1024 und 65535 liegen.";
        if (string.IsNullOrWhiteSpace(s.ServerName)) return "Bitte einen Anzeigenamen angeben.";
        if (!string.IsNullOrWhiteSpace(s.PublicUrl)
            && (!Uri.TryCreate(s.PublicUrl.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
                || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment)))
            return "Die öffentliche URL muss mit https:// beginnen und darf keine Parameter enthalten, z. B. https://alarm.example.org:8443.";
        if (s.Enabled && string.IsNullOrWhiteSpace(s.PublicUrl)) return "Für die App-Funktion wird die öffentliche URL benötigt.";
        var invalid = (s.TrustedProxies ?? "").Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !IPAddress.TryParse(p, out _)).ToList();
        if (invalid.Count > 0) return $"Keine gültige IP-Adresse: {string.Join(", ", invalid)}";
        return null;
    }

    /// <param name="webPorts">Ports der Weboberfläche; dürfen wie die Empfangsports nicht doppelt belegt werden.</param>
    public async Task<string?> SaveSettingsAsync(AppAccessSettings input, AuditActor actor, IReadOnlyCollection<int> webPorts,
        CancellationToken ct = default)
    {
        var s = input with
        {
            PublicUrl = string.IsNullOrWhiteSpace(input.PublicUrl) ? null : input.PublicUrl.Trim().TrimEnd('/'),
            TrustedProxies = string.Join(", ", input.ProxyAddresses()) is { Length: > 0 } p ? p : null,
            ServerName = input.ServerName.Trim(),
        };
        if (Validate(input with { PublicUrl = s.PublicUrl }) is { } error) return error;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (webPorts.Contains(s.Port)) return $"Port {s.Port} wird bereits von der Weboberfläche verwendet.";
        if (await db.Endpoints.AnyAsync(e => e.Port == s.Port, ct)) return $"Port {s.Port} ist bereits als Empfangsport vergeben.";
        var existing = await db.Settings.Where(x => x.Key.StartsWith("app.")).ToDictionaryAsync(x => x.Key, ct);
        void Set(string key, string? value)
        {
            if (existing.TryGetValue(key, out var row)) row.Value = value;
            else db.Settings.Add(new AppSetting { Key = key, Value = value });
        }
        Set(KeyEnabled, s.Enabled ? "1" : "0");
        Set(KeyPort, s.Port.ToString());
        Set(KeyPublicUrl, s.PublicUrl);
        Set(KeyPin, s.PinCertificate ? "1" : "0");
        Set(KeyProxies, s.TrustedProxies);
        Set(KeyServerName, s.ServerName);
        Audit.Add(db, actor, "App", "Einstellungen der App-Funktion gespeichert", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        _settings = s;
        if (!s.Enabled) _codes.Clear();
        return null;
    }

    // ---------------------------------------------------------------- Kopplung

    /// <summary>Einmalcode für den QR-Code; ein früherer, noch nicht verwendeter Code des Benutzers wird ungültig.</summary>
    public async Task<(string? Code, string? Error)> CreatePairingCodeAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (!_settings.Enabled || user is not { Enabled: true, AppAccessAllowed: true }) return (null, "Die App-Funktion ist für Ihr Konto nicht freigegeben.");
        if (string.IsNullOrEmpty(_settings.PublicUrl)) return (null, "Die öffentliche URL der App-Funktion ist nicht eingestellt.");
        if (await db.AppDevices.CountAsync(d => d.UserId == userId, ct) >= MaxDevicesPerUser)
            return (null, $"Es sind bereits {MaxDevicesPerUser} Geräte verbunden. Bitte zuerst ein Gerät entfernen.");

        foreach (var old in _codes.Where(c => c.Value.UserId == userId || c.Value.Expires <= time.GetUtcNow()).ToList())
            _codes.TryRemove(old.Key, out _);
        var code = Base64Url(RandomNumberGenerator.GetBytes(24));
        _codes[ApiClientService.Hash(code)] = (userId, time.GetUtcNow() + PairingCodeLifetime);
        return (code, null);
    }

    /// <summary>Verwirft einen angezeigten, noch nicht verwendeten Code (z. B. beim Schließen der Anzeige).</summary>
    public void CancelPairingCode(string code) => _codes.TryRemove(ApiClientService.Hash(code), out _);

    /// <summary>Löst den Einmalcode gegen einen Geräteschlüssel ein.</summary>
    public async Task<AppPairingResult> PairAsync(string? code, string? deviceName, string? platform, string? appVersion, string? remote,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 100
            || !_codes.TryRemove(ApiClientService.Hash(code), out var pending) || pending.Expires <= time.GetUtcNow())
            return new AppPairingResult(AppPairingError.InvalidCode);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == pending.UserId, ct);
        if (!_settings.Enabled || user is not { Enabled: true, AppAccessAllowed: true }) return new AppPairingResult(AppPairingError.NotAllowed);
        if (await db.AppDevices.CountAsync(d => d.UserId == user.Id, ct) >= MaxDevicesPerUser) return new AppPairingResult(AppPairingError.TooManyDevices);

        var now = time.GetUtcNow().UtcDateTime;
        var token = TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var device = new AppDevice
        {
            UserId = user.Id,
            Name = Cut(string.IsNullOrWhiteSpace(deviceName) ? "App" : deviceName.Trim(), 100)!,
            Platform = Cut(platform?.Trim(), 50),
            AppVersion = Cut(appVersion?.Trim(), 50),
            TokenHash = ApiClientService.Hash(token),
            CreatedUtc = now,
            LastUsedUtc = now,
            LastUsedFrom = Cut(remote, 100),
        };
        db.AppDevices.Add(device);
        var actor = new AuditActor(user.UserName, remote);
        Audit.Add(db, actor, "App", $"App „{device.Name}“ verbunden ({user.UserName})", now);
        await db.SaveChangesAsync(ct);
        DevicesChanged?.Invoke(user.Id);
        return new AppPairingResult(AppPairingError.None, token,
            new AppDeviceAccess(device.Id, device.Name, user.Id, user.UserName, user.DisplayName ?? user.UserName, remote));
    }

    // ---------------------------------------------------------------- Anmeldung der App

    /// <summary>Prüft den Geräteschlüssel; null bei unbekanntem Gerät, abgeschalteter App-Funktion oder gesperrtem Benutzer.</summary>
    public async Task<AppDeviceAccess?> AuthenticateAsync(string token, string? remote, CancellationToken ct = default)
    {
        if (!_settings.Enabled || !token.StartsWith(TokenPrefix, StringComparison.Ordinal) || token.Length > 100) return null;
        var hash = ApiClientService.Hash(token);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var device = await db.AppDevices.Include(d => d.User).FirstOrDefaultAsync(d => d.TokenHash == hash, ct);
        if (device?.User is not { Enabled: true, AppAccessAllowed: true } user) return null;

        var now = time.GetUtcNow().UtcDateTime;
        if (now - device.LastUsedUtc > LastUsedResolution || device.LastUsedFrom != remote)
        {
            device.LastUsedUtc = now;
            device.LastUsedFrom = Cut(remote, 100);
            await db.SaveChangesAsync(ct);
        }
        return new AppDeviceAccess(device.Id, device.Name, user.Id, user.UserName, user.DisplayName ?? user.UserName, remote);
    }

    // ---------------------------------------------------------------- Verwaltung

    /// <summary>Gekoppelte Geräte, mit Benutzer; <paramref name="userId"/> null = alle.</summary>
    public async Task<List<AppDevice>> ListAsync(int? userId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.AppDevices.AsNoTracking().Include(d => d.User).AsQueryable();
        if (userId is { } id) q = q.Where(d => d.UserId == id);
        return await q.OrderBy(d => d.UserId).ThenBy(d => d.CreatedUtc).ToListAsync(ct);
    }

    /// <summary>Entfernt ein Gerät; mit <paramref name="userId"/> nur, wenn es diesem Benutzer gehört.</summary>
    public async Task<bool> RemoveAsync(int deviceId, AuditActor actor, string action, int? userId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var device = await db.AppDevices.Include(d => d.User).FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (device is null || (userId is { } id && device.UserId != id)) return false;
        db.AppDevices.Remove(device);
        Audit.Add(db, actor, "App", $"{action}: „{device.Name}“ ({device.User?.UserName})", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        DevicesChanged?.Invoke(device.UserId);
        return true;
    }

    /// <summary>Löscht Geräte, die seit <see cref="InactiveAfter"/> nicht genutzt wurden.</summary>
    public async Task<int> PurgeInactiveAsync(CancellationToken ct = default)
    {
        var limit = time.GetUtcNow().UtcDateTime - InactiveAfter;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var stale = await db.AppDevices.Include(d => d.User).Where(d => d.LastUsedUtc < limit).ToListAsync(ct);
        if (stale.Count == 0) return 0;
        db.AppDevices.RemoveRange(stale);
        Audit.AddExplicit(db, AuditActor.System, "App",
            $"{stale.Count} App-Verbindung(en) nach {InactiveAfter.TotalDays:0} Tagen ohne Nutzung gelöscht",
            time.GetUtcNow().UtcDateTime, details: string.Join(", ", stale.Select(d => $"„{d.Name}“ ({d.User?.UserName})")));
        await db.SaveChangesAsync(ct);
        foreach (var user in stale.Select(d => d.UserId).Distinct()) DevicesChanged?.Invoke(user);
        return stale.Count;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Cut(string? s, int max) => s is { Length: > 0 } v && v.Length > max ? v[..max] : string.IsNullOrEmpty(s) ? null : s;
}

/// <summary>Löscht regelmäßig App-Verbindungen, die seit <see cref="AppAccessService.InactiveAfter"/> nicht genutzt wurden.</summary>
public sealed class AppDeviceCleanup(AppAccessService access, ILogger<AppDeviceCleanup> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                if (await access.PurgeInactiveAsync(stoppingToken) is > 0 and var n)
                    logger.LogInformation("{Count} inaktive App-Verbindung(en) gelöscht", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Bereinigung der App-Verbindungen fehlgeschlagen");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
