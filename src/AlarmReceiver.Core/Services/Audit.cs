using System.Globalization;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>Wer eine Aktion ausführt: angemeldeter Benutzer, API-Zugang oder das System selbst.</summary>
public sealed record AuditActor(string Name, string? Remote)
{
    public static readonly AuditActor System = new("System", null);

    public static AuditActor Api(string client, string? remote) => new($"API: {client}", remote);
}

/// <summary>
/// Schreibt Protokolleinträge (Audit-Log). <see cref="Add"/> wird unmittelbar vor <c>SaveChanges</c> aufgerufen: Der
/// Eintrag wird in derselben Transaktion gespeichert wie die Änderung, und die geänderten Werte ergeben sich aus der
/// Änderungsverfolgung (alt → neu). Ohne tatsächliche Änderung entsteht kein Eintrag.
/// </summary>
public static class Audit
{
    public const int MaxDetails = 8000;

    /// <summary>Darstellung von Aufzählungswerten (vom Host gesetzt, z. B. „Einbruch“ statt „Burglary“).</summary>
    public static Func<object, string?>? FormatValue { get; set; }

    /// <summary>Fügt einen Eintrag mit den aktuell verfolgten Änderungen hinzu.</summary>
    /// <returns>false, wenn nichts geändert wurde (dann kein Eintrag).</returns>
    public static bool Add(AlarmDbContext db, AuditActor actor, string area, string action, DateTime nowUtc,
        Site? site = null, string? extra = null)
    {
        if (site is { Id: 0 })
            throw new InvalidOperationException("Neues Objekt hat noch keine Id – Audit.SaveNewSiteAsync verwenden.");
        var details = Describe(db.ChangeTracker);
        if (details is null && extra is null) return false;
        details = details is null ? extra : extra is null ? details : extra + "\n" + details;
        db.Audit.Add(Entry(actor, area, action, nowUtc, site?.Id, site?.Name, details));
        return true;
    }

    /// <summary>
    /// Speichert ein neu angelegtes Objekt und den Eintrag dazu in einer Transaktion; der Eintrag braucht die erst beim
    /// Speichern vergebene Id des Objekts.
    /// </summary>
    public static async Task SaveNewSiteAsync(AlarmDbContext db, AuditActor actor, string area, string action, DateTime nowUtc,
        Site site, CancellationToken ct = default)
    {
        var details = Describe(db.ChangeTracker);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        db.Audit.Add(Entry(actor, area, action, nowUtc, site.Id, site.Name, details));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Fügt einen Eintrag ohne Auswertung der Änderungsverfolgung hinzu (z. B. für ExecuteDelete).</summary>
    public static void AddExplicit(AlarmDbContext db, AuditActor actor, string area, string action, DateTime nowUtc,
        int? siteId = null, string? siteName = null, string? details = null) =>
        db.Audit.Add(Entry(actor, area, action, nowUtc, siteId, siteName, details));

    internal static AuditEntry Entry(AuditActor actor, string area, string action, DateTime nowUtc, int? siteId, string? siteName, string? details) => new()
    {
        TimeUtc = nowUtc,
        Actor = Cut(actor.Name, 120),
        Remote = actor.Remote is null ? null : Cut(actor.Remote, 64),
        Area = Cut(area, 60),
        Action = Cut(action, 300),
        SiteId = siteId,
        SiteName = siteName is null ? null : Cut(siteName, 200),
        Details = details is null ? null : Cut(details, MaxDetails),
    };

    /// <summary>Beschreibt alle hinzugefügten, geänderten und gelöschten Datensätze; null, wenn nichts geändert wurde.</summary>
    public static string? Describe(ChangeTracker tracker)
    {
        tracker.DetectChanges();
        // ohne Betriebsdaten und ohne reine Zuordnungstabellen (n:m), deren Inhalt der Aufrufer ausdrücklich beschreibt
        var entries = tracker.Entries()
            .Where(e => e.Entity is not (AuditEntry or AlarmEvent or NotificationOutbox) && !e.Metadata.IsPropertyBag)
            .ToList();

        // Listen, die beim Speichern gelöscht und neu angelegt werden (Benachrichtigungsregeln, Zeitplan): gleiche
        // Datensätze heben sich auf, nur echte Änderungen bleiben.
        var deleted = entries.Where(e => e.State == EntityState.Deleted).ToList();
        foreach (var added in entries.Where(e => e.State == EntityState.Added).ToList())
        {
            var twin = deleted.FirstOrDefault(d => d.Metadata == added.Metadata && SameValues(d, added));
            if (twin is null) continue;
            deleted.Remove(twin);
            entries.Remove(twin);
            entries.Remove(added);
        }

        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            switch (e.State)
            {
                case EntityState.Added:
                    var values = Properties(e).Select(p => (p, value: p.CurrentValue)).Where(x => !IsEmpty(x.value))
                        .Select(x => $"{Label(x.p.Metadata)}: {Value(x.p.Metadata, x.value)}").ToList();
                    sb.Append("+ ").Append(Describe(e));
                    if (values.Count > 0) sb.Append(" (").Append(string.Join("; ", values)).Append(')');
                    sb.Append('\n');
                    break;
                case EntityState.Deleted:
                    sb.Append("− ").Append(Describe(e)).Append('\n');
                    break;
                case EntityState.Modified:
                    var changes = Properties(e).Where(p => p.IsModified && !Equals(p.OriginalValue, p.CurrentValue))
                        .Select(p => IsSecret(p.Metadata)
                            ? $"{Label(p.Metadata)}: geändert"
                            : $"{Label(p.Metadata)}: {Value(p.Metadata, p.OriginalValue)} → {Value(p.Metadata, p.CurrentValue)}")
                        .ToList();
                    if (changes.Count > 0) sb.Append(Describe(e)).Append(": ").Append(string.Join("; ", changes)).Append('\n');
                    break;
            }
        }
        return sb.Length == 0 ? null : sb.ToString().TrimEnd('\n');
    }

    /// <summary>Alle Werte außer dem Primärschlüssel gleich (Fremdschlüssel zählen mit).</summary>
    private static bool SameValues(EntityEntry deleted, EntityEntry added) =>
        added.Properties.Where(p => !p.Metadata.IsPrimaryKey())
            .All(p => Equals(deleted.Property(p.Metadata.Name).OriginalValue, p.CurrentValue));

    private static IEnumerable<PropertyEntry> Properties(EntityEntry e) => e.Properties.Where(p =>
        !p.Metadata.IsPrimaryKey() && !p.Metadata.IsForeignKey() && !p.Metadata.IsShadowProperty() && !Ignored.Contains(p.Metadata.Name));

    /// <summary>Betriebszustand und Zeitstempel, keine Einstellungen.</summary>
    private static readonly HashSet<string> Ignored =
    [
        "IsActive", "LastChangeUtc", "LastTransmittedText", "ArmViolation", "Unacknowledged", "ResetPending", "IsConnected", "IsFailed", "FailedSinceUtc",
        "LastActivityUtc", "LastTestMessageUtc", "StateChangedUtc", "RemoteEndPoint", "DeviceInfo", "ClockOffsetSeconds",
        "LastLoginUtc", "LastUsedUtc", "CreatedUtc", "UpdatedUtc", "LogoUpdatedUtc", "SecurIpCommissionedUtc", "TotpLastStep", "LastUsedFrom",
    ];

    private static bool IsSecret(IProperty p) =>
        p.Name.StartsWith("Protected", StringComparison.Ordinal) || p.Name.EndsWith("Hash", StringComparison.Ordinal)
        || p.Name.Contains("Token", StringComparison.Ordinal) || p.ClrType == typeof(byte[]);

    private static bool IsEmpty(object? v) => v is null || v is string { Length: 0 } || v is false;

    private static string Value(IProperty p, object? v)
    {
        if (IsSecret(p)) return v is null ? "–" : "gesetzt";
        return v switch
        {
            null => "–",
            bool b => b ? "ja" : "nein",
            string s => $"„{(s.Length > 200 ? s[..200] + "…" : s)}“",
            DateTime d => d.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.GetCultureInfo("de-DE")),
            DateOnly d => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
            TimeOnly t => t.ToString("HH:mm", CultureInfo.InvariantCulture),
            Enum en => FormatValue?.Invoke(en) ?? en.ToString(),
            _ => Convert.ToString(v, CultureInfo.GetCultureInfo("de-DE")) ?? "–",
        };
    }

    /// <summary>
    /// Datensatz mit Art und Bezeichnung, z. B. „Linie 3 „Einbruch Halle““; bei Datensätzen ohne eigenen Namen (etwa
    /// Benachrichtigungsregeln) zusätzlich die geladenen Bezüge, z. B. „Benachrichtigung – Ansprechpartner „Wache“, Linie 3“.
    /// </summary>
    private static string Describe(EntityEntry e, bool withReferences = true)
    {
        var type = e.Metadata.HasSharedClrType ? e.Metadata.Name : e.Metadata.ClrType.Name;
        string? Prop(string name) => e.Metadata.FindProperty(name) is not null
            ? Convert.ToString(e.Property(name).CurrentValue ?? e.Property(name).OriginalValue, CultureInfo.InvariantCulture)
            : null;
        var label = TypeLabels.GetValueOrDefault(type, type);
        var number = Prop("Number");
        var name = Prop("Name") ?? Prop("UserName") ?? Prop("Text") ?? (Prop("Key") is { } key ? SettingLabels.GetValueOrDefault(key, key) : null);
        // Datensätze ohne Namen: kennzeichnendes Feld (Weg, Wochentag, Art, Datum) mit angeben
        var qualifier = number is null && name is not { Length: > 0 }
            ? new[] { "Role", "DayOfWeek", "Kind", "Date", "StartDate" }
                .Select(n => e.Metadata.FindProperty(n) is { } p && (e.Property(n).CurrentValue ?? e.Property(n).OriginalValue) is { } v ? Value(p, v) : null)
                .FirstOrDefault(v => v is not null)
            : null;
        var own = (number, name) switch
        {
            ({ } n, { Length: > 0 } t) => $"{label} {n} „{t}“",
            ({ } n, _) => $"{label} {n}",
            (_, { Length: > 0 } t) => $"{label} „{t}“",
            _ when qualifier is not null => $"{label} {qualifier}",
            _ => label,
        };
        if (!withReferences || name is { Length: > 0 }) return own;

        // Bezüge (ohne das Objekt selbst, das im Eintrag ohnehin steht), soweit im Kontext geladen
        var refs = e.References
            .Where(r => (r.Metadata.TargetEntityType.ClrType != typeof(Site) || e.Entity is DashboardSite) && r.TargetEntry is not null)
            .Select(r => Describe(r.TargetEntry!, withReferences: false))
            .ToList();
        return refs.Count == 0 ? own : $"{own} – {string.Join(", ", refs)}";
    }

    private static string Label(IProperty p) => PropertyLabels.GetValueOrDefault(p.Name, p.Name);

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Anzeigenamen gespeicherter Einstellungen (AppSetting.Key).</summary>
    private static readonly Dictionary<string, string> SettingLabels = new()
    {
        ["app.enabled"] = "App-Funktion", ["app.port"] = "App-Port", ["app.publicUrl"] = "öffentliche URL der App",
        ["app.pinCertificate"] = "Zertifikat in der App anheften", ["app.trustedProxies"] = "Reverse Proxys der App",
        ["app.serverName"] = "Anzeigename in der App", ["app.instanceId"] = "Kennung der Installation",
    };

    private static readonly Dictionary<string, string> TypeLabels = new()
    {
        ["Site"] = "Objekt", ["Contact"] = "Ansprechpartner", ["Line"] = "Linie", ["TransmissionPath"] = "Übertragungsweg",
        ["ArmArea"] = "Sicherungsbereich", ["ArmScheduleEntry"] = "Zeitfenster", ["CalendarOverride"] = "Kalenderausnahme",
        ["NotificationRule"] = "Benachrichtigung", ["AppUser"] = "Benutzer", ["ApiClient"] = "API-Zugang",
        ["SmtpSettings"] = "E-Mail-Versand", ["NotificationTemplate"] = "Vorlage", ["BrandingSettings"] = "Darstellung",
        ["ReceiverEndpoint"] = "Empfangsport", ["CustomHoliday"] = "Feiertag", ["Dashboard"] = "Ansicht",
        ["DashboardSite"] = "Objekt in Ansicht", ["AppSetting"] = "Einstellung", ["ApiClientSite"] = "Objektfreigabe",
        ["AppDevice"] = "App-Verbindung",
    };

    private static readonly Dictionary<string, string> PropertyLabels = new()
    {
        ["Name"] = "Name", ["SiteNumber"] = "Objektnummer", ["Protocol"] = "Protokoll", ["IdentNumber"] = "Identnummer",
        ["SecurIpIdentifier"] = "SecurIP-Identifikator", ["ProtectedInitKey"] = "INIT_KEY", ["ProtectedMasterKey"] = "MASTER_KEY",
        ["Street"] = "Straße", ["HouseNumber"] = "Hausnummer", ["PostalCode"] = "PLZ", ["City"] = "Ort", ["Country"] = "Land",
        ["Remarks"] = "Bemerkungen", ["Enabled"] = "aktiv", ["StatusSyncEnabled"] = "Zustandsabgleich", ["HolidayRegion"] = "Feiertage",
        ["Function"] = "Funktion", ["Email"] = "E-Mail", ["MobilePhone"] = "Mobilnummer", ["SortOrder"] = "Reihenfolge",
        ["Paused"] = "pausiert", ["PausedUntil"] = "pausiert bis", ["CollectAlarms"] = "Alarme sammeln",
        ["Number"] = "Nummer", ["Type"] = "Typ", ["Text"] = "Text", ["Role"] = "Weg/Rolle", ["Mode"] = "Betriebsart",
        ["Encrypted"] = "verschlüsselt", ["KeyNumber"] = "Schlüsselnummer", ["ProtectedKey"] = "AES-Schlüssel",
        ["TestIntervalSeconds"] = "Testintervall (s)", ["TestIntervalPrimaryFailedSeconds"] = "Testintervall bei Ausfall Erstweg (s)",
        ["TestToleranceSeconds"] = "Toleranz (s)", ["StandingTimeoutSeconds"] = "Zeitüberwachung stehend (s)",
        ["PollIntervalSeconds"] = "Abfrageintervall (s)", ["ArmMonitoringEnabled"] = "Zeitfensterüberwachung",
        ["ArmMonitoringToleranceMinutes"] = "Toleranz (min)", ["Kind"] = "Art", ["DayOfWeek"] = "Wochentag",
        ["DisarmFrom"] = "unscharf ab", ["ArmBy"] = "scharf bis", ["MustDisarmFrom"] = "muss unscharf ab",
        ["MustDisarmUntil"] = "muss unscharf bis", ["StartDate"] = "von", ["EndDate"] = "bis", ["Comment"] = "Bemerkung",
        ["CreatedBy"] = "angelegt von", ["Category"] = "Ereignis", ["DelayMinutes"] = "Verzögerung (min)", ["Channel"] = "Kanal",
        ["OnActivation"] = "bei Auslösung", ["OnRestore"] = "bei Rücksetzung", ["UserName"] = "Benutzername",
        ["DisplayName"] = "Anzeigename", ["PasswordHash"] = "Passwort", ["Description"] = "Beschreibung",
        ["TokenHash"] = "Schlüssel", ["TokenPrefix"] = "Schlüsselanfang", ["AllSites"] = "alle Objekte", ["ExpiresUtc"] = "gültig bis",
        ["Host"] = "Server", ["Port"] = "Port", ["Security"] = "Sicherheit", ["ProtectedPassword"] = "Passwort",
        ["FromAddress"] = "Absenderadresse", ["FromName"] = "Absendername", ["SubjectPrefix"] = "Betreff-Präfix",
        ["HtmlMail"] = "HTML-Mail", ["SignatureHtml"] = "Signatur", ["Subject"] = "Betreff", ["Body"] = "Text",
        ["AccentColor"] = "Akzentfarbe", ["HeaderColor"] = "Kopfzeile", ["HeaderTextColor"] = "Schrift der Kopfzeile",
        ["LogoData"] = "Logo", ["LogoContentType"] = "Logo-Format", ["ModuleId"] = "Modul", ["BindAddress"] = "IP-Adresse",
        ["Date"] = "Datum", ["ShowEventLog"] = "Meldungsliste anzeigen", ["ShowTestMessages"] = "Testmeldungen anzeigen",
        ["PinAbnormalSites"] = "Objekte mit Alarm/Störung oben",
        ["TwoFactorRequired"] = "2FA erforderlich", ["MustChangePassword"] = "Passwortwechsel erforderlich",
        ["ProtectedTotpSecret"] = "2FA-Schlüssel", ["RecoveryCodesHash"] = "Wiederherstellungscodes",
        ["AppAccessAllowed"] = "App erlaubt", ["Platform"] = "Plattform", ["AppVersion"] = "App-Version",
        ["Key"] = "Schlüssel", ["Value"] = "Wert", ["Latching"] = "speichernd",
        ["Method"] = "Methode", ["Url"] = "Adresse", ["Headers"] = "Kopfzeilen", ["BodyFormat"] = "Inhaltsformat",
        ["BasicAuth"] = "Basic-Anmeldung", ["ProtectedSecret"] = "Passwort/Token", ["SenderId"] = "Absenderkennung",
        ["NumberFormat"] = "Nummernformat", ["CountryCode"] = "Landesvorwahl", ["MaxLength"] = "Höchstlänge",
        ["LongText"] = "längere Texte", ["SuccessJsonPath"] = "JSON-Feld", ["SuccessJsonValue"] = "erwarteter Wert",
        ["SuccessContains"] = "Antwort enthält", ["CertificateSha256"] = "Zertifikat (SHA-256)",
    };
}

/// <summary>Einstellungen des Protokolls (<c>AlarmReceiver:Audit</c>).</summary>
public sealed class AuditOptions
{
    /// <summary>Aufbewahrung in Tagen; ältere Einträge werden täglich entfernt (0 = unbegrenzt).</summary>
    public int RetentionDays { get; set; } = 730;
}

/// <summary>Filter für Protokollseite und Export.</summary>
public sealed record AuditQuery(DateOnly? From, DateOnly? To, string? Actor, int? SiteId, string? Area, string? Text);

/// <summary>Einzelaktionen ohne Datenänderung, Abfrage und tägliche Bereinigung des Protokolls.</summary>
public sealed class AuditLog(IDbContextFactory<AlarmDbContext> dbFactory, TimeProvider time, AuditOptions options, ILogger<AuditLog> logger)
    : BackgroundService
{
    /// <summary>Protokolliert eine Aktion ohne Datenänderung (z. B. Anmeldung, Test-E-Mail, Sicherung).</summary>
    public async Task WriteAsync(AuditActor actor, string area, string action, int? siteId = null, string? siteName = null,
        string? details = null, CancellationToken ct = default)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.Audit.Add(Audit.Entry(actor, area, action, time.GetUtcNow().UtcDateTime, siteId, siteName, details));
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Die Aktion selbst ist bereits erfolgt; der Eintrag darf sie nicht nachträglich scheitern lassen.
            logger.LogError(ex, "Protokolleintrag nicht gespeichert: {Actor} {Area} {Action}", actor.Name, area, action);
        }
    }

    public IQueryable<AuditEntry> Filter(AlarmDbContext db, AuditQuery q)
    {
        var src = db.Audit.AsNoTracking();
        var tz = time.LocalTimeZone;
        if (q.From is { } from)
        {
            var fromUtc = TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), tz);
            src = src.Where(a => a.TimeUtc >= fromUtc);
        }
        if (q.To is { } to)
        {
            var toUtc = TimeZoneInfo.ConvertTimeToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), tz);
            src = src.Where(a => a.TimeUtc < toUtc);
        }
        if (!string.IsNullOrWhiteSpace(q.Actor)) src = src.Where(a => a.Actor == q.Actor);
        if (q.SiteId is { } site) src = src.Where(a => a.SiteId == site);
        if (!string.IsNullOrWhiteSpace(q.Area)) src = src.Where(a => a.Area == q.Area);
        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            var t = q.Text.Trim();
            src = src.Where(a => EF.Functions.Like(a.Action, $"%{t}%") || EF.Functions.Like(a.Details ?? "", $"%{t}%")
                                 || EF.Functions.Like(a.SiteName ?? "", $"%{t}%"));
        }
        return src.OrderByDescending(a => a.TimeUtc).ThenByDescending(a => a.Id);
    }

    /// <summary>Entfernt Einträge älter als die Aufbewahrungsfrist und protokolliert das.</summary>
    public async Task<int> PurgeAsync(CancellationToken ct = default)
    {
        if (options.RetentionDays <= 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var removed = await db.Audit.Where(a => a.TimeUtc < now.AddDays(-options.RetentionDays)).ExecuteDeleteAsync(ct);
        if (removed > 0)
        {
            db.Audit.Add(Audit.Entry(AuditActor.System, "Protokoll", $"{removed} Einträge älter als {options.RetentionDays} Tage entfernt",
                now, null, null, null));
            await db.SaveChangesAsync(ct);
        }
        return removed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24), time);
        do
        {
            try
            {
                await PurgeAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Bereinigung des Protokolls fehlgeschlagen");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
