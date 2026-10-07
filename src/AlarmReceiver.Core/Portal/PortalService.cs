using System.Globalization;
using System.Text.RegularExpressions;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Portal;

/// <summary>
/// Änderungen über die Kundenportal-API: Ansprechpartner (inkl. Benachrichtigung, Sammeln, Pause), Wochenplan und
/// Kalenderänderungen je Sicherungsbereich. Jeder Zugriff ist auf die freigegebenen Objekte des API-Zugangs beschränkt;
/// fremde Objekte gelten als nicht vorhanden. Die Prüfungen von Zeitfenstern und Kalenderänderungen entsprechen der Oberfläche.
/// </summary>
public sealed partial class PortalService(
    IDbContextFactory<AlarmDbContext> dbFactory,
    SiteAdminService admin,
    TimeProvider time,
    ILogger<PortalService> logger)
{
    private sealed record RowKey(NotificationCategory Category, int? LineId, int? AreaId);
    private sealed record Target(PortalTarget Dto, RowKey Row);

    private static readonly string[] DayKeys = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];

    private DateOnly Today => DateOnly.FromDateTime(time.GetLocalNow().DateTime);

    // ---------------------------------------------------------------- Objekte

    public async Task<IReadOnlyList<PortalSiteSummary>> ListSitesAsync(ApiAccess access, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sites = await db.Sites.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        return [.. sites.Where(s => access.CanAccess(s.Id)).Select(s => new PortalSiteSummary(s.Id, s.Name, s.SiteNumber, s.Enabled))];
    }

    public async Task<PortalResult<PortalSite>> GetSiteAsync(ApiAccess access, int siteId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return PortalResult<PortalSite>.Missing();
        return PortalResult<PortalSite>.Ok(new PortalSite(site.Id, site.Name, site.SiteNumber, site.Enabled,
            string.IsNullOrWhiteSpace(site.AddressLine) ? null : site.AddressLine,
            [.. site.Areas.OrderBy(a => a.Number).Select(a => new PortalArea(a.Number, a.Name, a.ArmMonitoringEnabled, a.ArmMonitoringToleranceMinutes))]));
    }

    public async Task<PortalResult<IReadOnlyList<PortalTarget>>> GetTargetsAsync(ApiAccess access, int siteId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return PortalResult<IReadOnlyList<PortalTarget>>.Missing();
        return PortalResult<IReadOnlyList<PortalTarget>>.Ok([.. Targets(site).Select(t => t.Dto)]);
    }

    // ---------------------------------------------------------------- Ansprechpartner

    public async Task<PortalResult<IReadOnlyList<PortalContact>>> ListContactsAsync(ApiAccess access, int siteId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return PortalResult<IReadOnlyList<PortalContact>>.Missing();
        var rules = await db.NotificationRules.AsNoTracking().Where(r => r.SiteId == siteId).ToListAsync(ct);
        var contacts = await db.Contacts.AsNoTracking().Where(c => c.SiteId == siteId).OrderBy(c => c.SortOrder).ToListAsync(ct);
        return PortalResult<IReadOnlyList<PortalContact>>.Ok([.. contacts.Select(c => ToDto(site, c, rules))]);
    }

    public async Task<PortalResult<PortalContact>> GetContactAsync(ApiAccess access, int siteId, int contactId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return PortalResult<PortalContact>.Missing();
        var contact = await db.Contacts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == contactId && c.SiteId == siteId, ct);
        if (contact is null) return PortalResult<PortalContact>.Missing();
        var rules = await db.NotificationRules.AsNoTracking().Where(r => r.SiteId == siteId).ToListAsync(ct);
        return PortalResult<PortalContact>.Ok(ToDto(site, contact, rules));
    }

    public async Task<PortalResult<PortalContact>> CreateContactAsync(ApiAccess access, int siteId, PortalContactInput input, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return PortalResult<PortalContact>.Missing();
        var contacts = await db.Contacts.Where(c => c.SiteId == siteId).ToListAsync(ct);
        if (contacts.Count >= Site.MaxContacts) return PortalResult<PortalContact>.Invalid($"Maximal {Site.MaxContacts} Ansprechpartner je Objekt.");

        var contact = new Contact { SiteId = siteId, SortOrder = contacts.Count == 0 ? 0 : contacts.Max(c => c.SortOrder) + 1 };
        if (Apply(contact, input) is { } error) return PortalResult<PortalContact>.Invalid(error);
        db.Contacts.Add(contact);
        var rules = await db.NotificationRules.Where(r => r.SiteId == siteId).ToListAsync(ct);
        if (ApplyNotifications(db, site, contact, input.Notifications ?? [], rules) is { } nerr) return PortalResult<PortalContact>.Invalid(nerr);

        Audit.Add(db, access.Actor, "Ansprechpartner", "Ansprechpartner angelegt (Kundenportal)", time.GetUtcNow().UtcDateTime, site);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("API {Client}: Ansprechpartner {Contact} ({Id}) für Objekt {Site} angelegt", access.Name, contact.Name, contact.Id, site.Name);
        return PortalResult<PortalContact>.Ok(ToDto(site, contact, await db.NotificationRules.AsNoTracking().Where(r => r.SiteId == siteId).ToListAsync(ct)));
    }

    public async Task<PortalResult<PortalContact>> UpdateContactAsync(ApiAccess access, int siteId, int contactId, PortalContactInput input, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return PortalResult<PortalContact>.Missing();
        var contact = await db.Contacts.FirstOrDefaultAsync(c => c.Id == contactId && c.SiteId == siteId, ct);
        if (contact is null) return PortalResult<PortalContact>.Missing();

        var rules = await db.NotificationRules.Where(r => r.SiteId == siteId).ToListAsync(ct);
        if (Apply(contact, input, hasRules: input.Notifications is null && rules.Any(r => r.ContactId == contactId && r.Channel == NotificationChannel.Email)) is { } error)
            return PortalResult<PortalContact>.Invalid(error);
        if (input.Notifications is { } n && ApplyNotifications(db, site, contact, n, rules) is { } nerr)
            return PortalResult<PortalContact>.Invalid(nerr);

        Audit.Add(db, access.Actor, "Ansprechpartner", "Ansprechpartner geändert (Kundenportal)", time.GetUtcNow().UtcDateTime, site);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("API {Client}: Ansprechpartner {Contact} ({Id}) in Objekt {Site} geändert", access.Name, contact.Name, contact.Id, site.Name);
        return PortalResult<PortalContact>.Ok(ToDto(site, contact, await db.NotificationRules.AsNoTracking().Where(r => r.SiteId == siteId).ToListAsync(ct)));
    }

    public async Task<bool> DeleteContactAsync(ApiAccess access, int siteId, int contactId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return false;
        var contact = await db.Contacts.FirstOrDefaultAsync(c => c.Id == contactId && c.SiteId == siteId, ct);
        if (contact is null) return false;
        db.Contacts.Remove(contact); // Benachrichtigungsregeln werden kaskadierend gelöscht
        Audit.Add(db, access.Actor, "Ansprechpartner", "Ansprechpartner gelöscht (Kundenportal, mit seinen Benachrichtigungen)", time.GetUtcNow().UtcDateTime, site);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("API {Client}: Ansprechpartner {Contact} ({Id}) in Objekt {Site} gelöscht", access.Name, contact.Name, contact.Id, site.Name);
        return true;
    }

    /// <summary>Pausiert den Ansprechpartner; <paramref name="until"/> = letzter Tag der Pause, null = bis zur Aufhebung.</summary>
    public async Task<PortalResult<PortalContact>> SetPauseAsync(ApiAccess access, int siteId, int contactId, bool paused, DateOnly? until, CancellationToken ct = default)
    {
        if (paused && until < Today) return PortalResult<PortalContact>.Invalid("Das Ende der Pause liegt in der Vergangenheit.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadSiteAsync(db, access, siteId, ct) is not { } site) return PortalResult<PortalContact>.Missing();
        var contact = await db.Contacts.FirstOrDefaultAsync(c => c.Id == contactId && c.SiteId == siteId, ct);
        if (contact is null) return PortalResult<PortalContact>.Missing();

        contact.Paused = paused;
        contact.PausedUntil = paused ? until : null;
        Audit.Add(db, access.Actor, "Ansprechpartner", paused ? "Ansprechpartner pausiert (Kundenportal)" : "Pause aufgehoben (Kundenportal)", time.GetUtcNow().UtcDateTime, site);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("API {Client}: Ansprechpartner {Contact} ({Id}) in Objekt {Site} {Action}", access.Name, contact.Name, contact.Id, site.Name,
            paused ? $"pausiert{(until is { } u ? $" bis {u:dd.MM.yyyy}" : "")}" : "Pause aufgehoben");
        return PortalResult<PortalContact>.Ok(ToDto(site, contact, await db.NotificationRules.AsNoTracking().Where(r => r.SiteId == siteId).ToListAsync(ct)));
    }

    // ---------------------------------------------------------------- Wochenplan und Kalenderänderungen

    public async Task<PortalResult<PortalSchedule>> GetScheduleAsync(ApiAccess access, int siteId, int areaNumber, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadAreaAsync(db, access, siteId, areaNumber, ct) is not { } area) return PortalResult<PortalSchedule>.Missing();
        var entries = await db.ScheduleEntries.AsNoTracking().Where(e => e.AreaId == area.Id).ToListAsync(ct);
        return PortalResult<PortalSchedule>.Ok(ToDto(entries));
    }

    public async Task<PortalResult<PortalSchedule>> SetScheduleAsync(ApiAccess access, int siteId, int areaNumber, PortalSchedule input, CancellationToken ct = default)
    {
        if (input.Weekdays is null) return PortalResult<PortalSchedule>.Invalid("„weekdays“ fehlt.");
        var unknown = input.Weekdays.Keys.Where(k => !DayKeys.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0) return PortalResult<PortalSchedule>.Invalid($"Unbekannter Wochentag: {string.Join(", ", unknown)} (erlaubt: {string.Join(", ", DayKeys)}).");
        var days = input.Weekdays.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value);
        if (DayKeys.FirstOrDefault(d => !days.ContainsKey(d)) is { } missing) return PortalResult<PortalSchedule>.Invalid($"Wochentag „{missing}“ fehlt; alle sieben Tage sind anzugeben.");

        var entries = new List<DayEntry>();
        for (int i = 0; i < DayKeys.Length; i++)
        {
            var dow = (DayOfWeek)((i + 1) % 7); // monday = 1 … sunday = 0
            var parsed = ParseDay(days[DayKeys[i]], DayKeys[i]);
            if (parsed is null) return PortalResult<PortalSchedule>.Invalid($"{DayKeys[i]}: Angabe fehlt.");
            if (parsed.Error is { } dayError) return PortalResult<PortalSchedule>.Invalid(dayError);
            entries.Add(parsed.Entry! with { Kind = ScheduleDayKind.Weekday, DayOfWeek = dow });
        }
        if (input.Holiday is { } h)
        {
            var parsed = ParseDay(h, "holiday")!;
            if (parsed.Error is not null) return PortalResult<PortalSchedule>.Invalid(parsed.Error);
            entries.Add(parsed.Entry! with { Kind = ScheduleDayKind.Holiday, DayOfWeek = null });
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadAreaAsync(db, access, siteId, areaNumber, ct) is not { } area) return PortalResult<PortalSchedule>.Missing();
        if (await admin.SaveScheduleAsync(siteId, area.Id, [.. entries.Select(e => e.ToEntity())], access.Actor, ct) is { } error)
            return PortalResult<PortalSchedule>.Invalid(error);
        logger.LogInformation("API {Client}: Wochenplan {Area} in Objekt {Site} geändert", access.Name, area.Label, area.Site!.Name);
        return await GetScheduleAsync(access, siteId, areaNumber, ct);
    }

    /// <param name="includePast">auch bereits abgelaufene Kalenderänderungen.</param>
    public async Task<PortalResult<IReadOnlyList<PortalOverride>>> ListOverridesAsync(ApiAccess access, int siteId, int areaNumber, bool includePast, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadAreaAsync(db, access, siteId, areaNumber, ct) is not { } area) return PortalResult<IReadOnlyList<PortalOverride>>.Missing();
        var today = Today;
        var q = db.CalendarOverrides.AsNoTracking().Where(o => o.AreaId == area.Id);
        if (!includePast) q = q.Where(o => o.EndDate >= today);
        var list = await q.OrderBy(o => o.StartDate).ThenBy(o => o.Id).ToListAsync(ct);
        return PortalResult<IReadOnlyList<PortalOverride>>.Ok([.. list.Select(ToDto)]);
    }

    public async Task<PortalResult<PortalOverride>> AddOverrideAsync(ApiAccess access, int siteId, int areaNumber, PortalOverrideInput input, CancellationToken ct = default)
    {
        var end = input.EndDate ?? input.StartDate;
        if (end < Today) return PortalResult<PortalOverride>.Invalid("Der Zeitraum liegt in der Vergangenheit.");
        if (input.Comment is { Length: > 500 }) return PortalResult<PortalOverride>.Invalid("Der Kommentar darf höchstens 500 Zeichen lang sein.");
        var day = ParseDay(new PortalDay(input.Mode, input.DisarmFrom, input.ArmBy, input.MustDisarmFrom, input.MustDisarmUntil), "Kalenderänderung")!;
        if (day.Error is not null) return PortalResult<PortalOverride>.Invalid(day.Error);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadAreaAsync(db, access, siteId, areaNumber, ct) is not { } area) return PortalResult<PortalOverride>.Missing();
        var e = day.Entry!;
        var ov = new CalendarOverride
        {
            StartDate = input.StartDate, EndDate = end, Mode = e.Mode, DisarmFrom = e.DisarmFrom, ArmBy = e.ArmBy,
            MustDisarmFrom = e.MustDisarmFrom, MustDisarmUntil = e.MustDisarmUntil, Comment = input.Comment,
        };
        if (await admin.AddOverrideAsync(siteId, area.Id, ov, access.Actor, ct) is { } error) return PortalResult<PortalOverride>.Invalid(error);
        logger.LogInformation("API {Client}: Kalenderänderung {Start:dd.MM.yyyy}–{End:dd.MM.yyyy} für {Area} in Objekt {Site} angelegt",
            access.Name, ov.StartDate, ov.EndDate, area.Label, area.Site!.Name);
        var stored = await db.CalendarOverrides.AsNoTracking().FirstAsync(o => o.Id == ov.Id, ct);
        return PortalResult<PortalOverride>.Ok(ToDto(stored));
    }

    public async Task<bool> DeleteOverrideAsync(ApiAccess access, int siteId, int areaNumber, int overrideId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await LoadAreaAsync(db, access, siteId, areaNumber, ct) is not { } area) return false;
        if (!await db.CalendarOverrides.AnyAsync(o => o.Id == overrideId && o.AreaId == area.Id, ct)) return false;
        await admin.DeleteOverrideAsync(siteId, overrideId, access.Actor, ct);
        logger.LogInformation("API {Client}: Kalenderänderung {Id} für {Area} in Objekt {Site} gelöscht", access.Name, overrideId, area.Label, area.Site!.Name);
        return true;
    }

    // ---------------------------------------------------------------- Hilfsfunktionen

    private static async Task<Site?> LoadSiteAsync(AlarmDbContext db, ApiAccess access, int siteId, CancellationToken ct)
    {
        if (!access.CanAccess(siteId)) return null;
        return await db.Sites.AsNoTracking()
            .Include(s => s.Lines).Include(s => s.Areas).Include(s => s.Paths)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == siteId, ct);
    }

    private static async Task<ArmArea?> LoadAreaAsync(AlarmDbContext db, ApiAccess access, int siteId, int areaNumber, CancellationToken ct)
    {
        if (!access.CanAccess(siteId)) return null;
        return await db.Areas.AsNoTracking().Include(a => a.Site)
            .FirstOrDefaultAsync(a => a.SiteId == siteId && a.Number == areaNumber, ct);
    }

    /// <summary>Ereigniszeilen wie in der Benachrichtigungsmatrix der Oberfläche.</summary>
    private static List<Target> Targets(Site site)
    {
        var list = new List<Target>();
        var paths = site.Paths.Where(p => p.Enabled).ToList();
        if (paths.Any(p => p.Role == PathRole.Primary))
            list.Add(new(new("path-primary", "system", "Störung Primärweg", null, null, false), new(NotificationCategory.PathPrimary, null, null)));
        if (paths.Any(p => p.Role == PathRole.Secondary))
            list.Add(new(new("path-secondary", "system", "Störung Sekundärweg", null, null, false), new(NotificationCategory.PathSecondary, null, null)));
        list.Add(new(new("total-failure", "system", "Gesamtausfall (alle Wege)", null, null, false), new(NotificationCategory.TotalFailure, null, null)));
        foreach (var a in site.Areas.OrderBy(a => a.Number))
            list.Add(new(new($"arm-window:{a.Number}", "system", $"Zeitfensterverletzung {a.Label}", null, a.Number, false), new(NotificationCategory.ArmWindow, null, a.Id)));
        list.Add(new(new("device", "system", "Gerätemeldungen ÜE/Zentrale", null, null, false), new(NotificationCategory.Device, null, null)));
        foreach (var l in site.Lines.OrderBy(l => l.Number))
        {
            var area = site.Areas.FirstOrDefault(a => a.Id == l.AreaId);
            list.Add(new(new($"line:{l.Number}", "line", $"{l.Number} – {l.Text}", LineTypeKey(l.Type), area?.Number,
                    LineTypes.SeverityOf(l.Type) == EventSeverity.Alarm),
                new(NotificationCategory.Line, l.Id, null)));
        }
        return list;
    }

    private static string LineTypeKey(LineType t) => char.ToLowerInvariant(t.ToString()[0]) + t.ToString()[1..];

    private PortalContact ToDto(Site site, Contact c, IReadOnlyList<NotificationRule> rules)
    {
        var byRow = Targets(site).ToDictionary(t => t.Row, t => t.Dto.Key);
        var notifications = rules
            .Where(r => r.ContactId == c.Id && r.Channel == NotificationChannel.Email && (r.OnActivation || r.OnRestore))
            .Select(r => byRow.TryGetValue(new RowKey(r.Category, r.LineId, r.AreaId), out var key) ? new PortalNotification(key, r.OnActivation, r.OnRestore) : null)
            .OfType<PortalNotification>()
            .OrderBy(n => n.Target, StringComparer.Ordinal)
            .ToList();
        bool paused = c.IsPausedOn(Today);
        return new PortalContact(c.Id, c.Name, c.Function, c.Email, c.MobilePhone, c.CollectAlarms, paused, paused ? c.PausedUntil : null, notifications);
    }

    [GeneratedRegex(@"^\+?[0-9 ()/\-]{5,40}$")]
    private static partial Regex PhonePattern();

    /// <param name="hasRules">Benachrichtigungen bleiben unverändert und bestehen bereits (E-Mail erforderlich).</param>
    private string? Apply(Contact c, PortalContactInput input, bool hasRules = false)
    {
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name)) return "Bitte einen Namen angeben.";
        if (name.Length > 200) return "Der Name darf höchstens 200 Zeichen lang sein.";
        var email = string.IsNullOrWhiteSpace(input.Email) ? null : input.Email.Trim();
        var phone = string.IsNullOrWhiteSpace(input.MobilePhone) ? null : input.MobilePhone.Trim();
        if (email is null && phone is null) return "Bitte E-Mail-Adresse und/oder Rufnummer angeben.";
        if (email is not null && (email.Length > 254 || !MimeKit.MailboxAddress.TryParse(email, out var mb) || !mb.Address.Contains('@')))
            return $"Ungültige E-Mail-Adresse: {email}";
        if (phone is not null && (!PhonePattern().IsMatch(phone) || phone.Count(char.IsAsciiDigit) < 5))
            return $"Ungültige Rufnummer: {phone}";
        if (input.Function is { Length: > 100 }) return "Die Funktion darf höchstens 100 Zeichen lang sein.";
        if (input.Paused && input.PausedUntil < Today) return "Das Ende der Pause liegt in der Vergangenheit.";
        bool notifies = input.Notifications is { } n ? n.Any(x => x.OnActivation || x.OnRestore) : hasRules;
        if (email is null && notifies)
            return "Benachrichtigungen werden per E-Mail versendet (SMS ist noch nicht verfügbar) – bitte eine E-Mail-Adresse angeben.";

        c.Name = name;
        c.Function = string.IsNullOrWhiteSpace(input.Function) ? null : input.Function.Trim();
        c.Email = email;
        c.MobilePhone = phone;
        c.CollectAlarms = input.CollectAlarms;
        c.Paused = input.Paused;
        c.PausedUntil = input.Paused ? input.PausedUntil : null;
        return null;
    }

    /// <summary>Ersetzt die E-Mail-Benachrichtigungen des Ansprechpartners; die Verzögerung je Zeile bleibt erhalten.</summary>
    private static string? ApplyNotifications(AlarmDbContext db, Site site, Contact contact, IReadOnlyList<PortalNotification> input, List<NotificationRule> siteRules)
    {
        var targets = Targets(site).ToDictionary(t => t.Dto.Key, t => t.Row, StringComparer.OrdinalIgnoreCase);
        foreach (var n in input)
        {
            if (string.IsNullOrWhiteSpace(n.Target) || !targets.ContainsKey(n.Target.Trim()))
                return $"Unbekanntes Ereignis „{n.Target}“ – gültige Werte liefert GET …/notification-targets.";
        }
        var duplicate = input.GroupBy(n => n.Target.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) return $"Ereignis „{duplicate.Key}“ ist mehrfach angegeben.";

        var delays = siteRules.GroupBy(r => new RowKey(r.Category, r.LineId, r.AreaId)).ToDictionary(g => g.Key, g => g.Max(r => r.DelayMinutes));
        if (contact.Id != 0)
            db.NotificationRules.RemoveRange(siteRules.Where(r => r.ContactId == contact.Id && r.Channel == NotificationChannel.Email));
        foreach (var n in input.Where(n => n.OnActivation || n.OnRestore))
        {
            var row = targets[n.Target.Trim()];
            db.NotificationRules.Add(new NotificationRule
            {
                SiteId = site.Id, Contact = contact, Category = row.Category, LineId = row.LineId, AreaId = row.AreaId,
                Channel = NotificationChannel.Email, OnActivation = n.OnActivation, OnRestore = n.OnRestore,
                DelayMinutes = delays.GetValueOrDefault(row),
            });
        }
        return null;
    }

    private sealed record DayEntry(ScheduleDayKind Kind, DayOfWeek? DayOfWeek, ArmWindowMode Mode,
        TimeOnly? DisarmFrom, TimeOnly? ArmBy, TimeOnly? MustDisarmFrom, TimeOnly? MustDisarmUntil)
    {
        public ArmScheduleEntry ToEntity() => new()
        {
            Kind = Kind, DayOfWeek = DayOfWeek, Mode = Mode, DisarmFrom = DisarmFrom, ArmBy = ArmBy,
            MustDisarmFrom = MustDisarmFrom, MustDisarmUntil = MustDisarmUntil,
        };
    }

    private sealed record ParsedDay(DayEntry? Entry, string? Error);

    private static ParsedDay? ParseDay(PortalDay? day, string label)
    {
        if (day is null) return null;
        ArmWindowMode? mode = day.Mode?.Trim().ToLowerInvariant() switch
        {
            "window" => ArmWindowMode.Window,
            "closed" => ArmWindowMode.Closed,
            "unmonitored" => ArmWindowMode.Unmonitored,
            _ => null,
        };
        if (mode is null) return new(null, $"{label}: Unbekannter Modus „{day.Mode}“ (erlaubt: window, closed, unmonitored).");

        string? error = null;
        TimeOnly? Time(string? v, string field)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            if (TimeOnly.TryParseExact(v.Trim(), ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
            error ??= $"{label}: Ungültige Uhrzeit „{v}“ in „{field}“ (Format HH:mm).";
            return null;
        }
        var e = new DayEntry(ScheduleDayKind.Weekday, null, mode.Value,
            Time(day.DisarmFrom, "disarmFrom"), Time(day.ArmBy, "armBy"), Time(day.MustDisarmFrom, "mustDisarmFrom"), Time(day.MustDisarmUntil, "mustDisarmUntil"));
        if (error is not null) return new(null, error);
        if (SiteAdminService.ValidateWindow(e.Mode, e.DisarmFrom, e.ArmBy, e.MustDisarmFrom, e.MustDisarmUntil) is { } verr)
            return new(null, $"{label}: {verr}");
        return mode == ArmWindowMode.Window ? new(e, null) : new(e with { DisarmFrom = null, ArmBy = null, MustDisarmFrom = null, MustDisarmUntil = null }, null);
    }

    private static string ModeKey(ArmWindowMode m) => m switch
    {
        ArmWindowMode.Window => "window",
        ArmWindowMode.Closed => "closed",
        _ => "unmonitored",
    };

    private static string? Hm(TimeOnly? t) => t?.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static PortalDay ToDay(ArmWindowMode mode, TimeOnly? from, TimeOnly? to, TimeOnly? mustFrom, TimeOnly? mustUntil) =>
        mode == ArmWindowMode.Window ? new(ModeKey(mode), Hm(from), Hm(to), Hm(mustFrom), Hm(mustUntil)) : new(ModeKey(mode)); // Zeiten gelten nur im Zeitfenster

    private static PortalSchedule ToDto(List<ArmScheduleEntry> entries)
    {
        var days = new Dictionary<string, PortalDay>();
        for (int i = 0; i < DayKeys.Length; i++)
        {
            var dow = (DayOfWeek)((i + 1) % 7);
            var e = entries.FirstOrDefault(x => x.Kind == ScheduleDayKind.Weekday && x.DayOfWeek == dow);
            days[DayKeys[i]] = e is null ? new PortalDay("unmonitored") : ToDay(e.Mode, e.DisarmFrom, e.ArmBy, e.MustDisarmFrom, e.MustDisarmUntil);
        }
        var h = entries.FirstOrDefault(x => x.Kind == ScheduleDayKind.Holiday);
        return new PortalSchedule(days, h is null ? null : ToDay(h.Mode, h.DisarmFrom, h.ArmBy, h.MustDisarmFrom, h.MustDisarmUntil));
    }

    private static PortalOverride ToDto(CalendarOverride o) => new(
        o.Id, o.StartDate, o.EndDate, ModeKey(o.Mode), Hm(o.DisarmFrom), Hm(o.ArmBy), Hm(o.MustDisarmFrom), Hm(o.MustDisarmUntil),
        o.Comment, o.CreatedBy, o.CreatedUtc);
}
