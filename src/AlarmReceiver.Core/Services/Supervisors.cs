using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Überwacht alle Übertragungswege: Ausbleiben der Testmeldung (je Weg eigenes Intervall,
/// beim Sekundärweg ggf. verändertes Intervall bei Ausfall des Primärwegs) sowie Ausfall stehender Verbindungen.
/// </summary>
public sealed class PathSupervisor(AlarmProcessor processor, TimeProvider time, ILogger<PathSupervisor> logger) : BackgroundService
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await processor.RunAsync(ctx => CheckAsync(ctx, processor.StartedUtc), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Fehler in der Wegeüberwachung");
            }
        }
    }

    public static async Task CheckAsync(AlarmProcessor.WorkContext ctx, DateTime startedUtc)
    {
        var paths = await ctx.Db.Paths.Include(p => p.Site)
            .Where(p => p.Enabled && p.Site!.Enabled)
            .ToListAsync(ctx.Ct);

        foreach (var group in paths.GroupBy(p => p.SiteId))
        {
            var site = group.First().Site!;
            var primary = group.FirstOrDefault(p => p.Role == PathRole.Primary);
            var secondary = group.FirstOrDefault(p => p.Role == PathRole.Secondary);
            bool redundant = group.Count() > 1;

            foreach (var path in group.OrderBy(p => p.Role))
            {
                bool primaryFailed = path.Role == PathRole.Secondary && primary is { IsFailed: true };
                var reason = FailureReason(path, primaryFailed ? primary!.FailedSinceUtc : null, ctx.NowUtc, startedUtc);
                if (reason is null || path.IsFailed) continue;

                path.IsFailed = true;
                path.FailedSinceUtc = ctx.NowUtc;

                var details = reason;
                if (path.Role == PathRole.Primary && secondary is { IsFailed: false, TestIntervalPrimaryFailedSeconds: > 0 })
                    details += $" – Sekundärweg wird jetzt mit Testintervall {FormatInterval(secondary.TestIntervalPrimaryFailedSeconds.Value)} überwacht.";

                // Redundante Aufschaltung: Ausfall eines Wegs ist eine Störung; nicht redundant: Alarm.
                var e = ctx.AddEvent(new AlarmEvent
                {
                    Kind = EventKind.PathFailure,
                    SiteId = site.Id,
                    SiteName = site.Name,
                    Path = path.Role,
                    Details = details,
                    Severity = redundant ? EventSeverity.Fault : EventSeverity.Alarm,
                });
                await ctx.NotifyAsync(site, e, NotificationTarget.ForPath(site.Id, path.Role), activation: true);
                ctx.StateChanged = true;

                if (group.All(p => p.IsFailed))
                {
                    var total = ctx.AddEvent(new AlarmEvent
                    {
                        Kind = EventKind.TotalPathFailure,
                        SiteId = site.Id,
                        SiteName = site.Name,
                        Details = redundant ? "Alle Übertragungswege sind gestört." : "Der einzige Übertragungsweg ist gestört.",
                        Severity = EventSeverity.Alarm,
                    });
                    await ctx.NotifyAsync(site, total, NotificationTarget.TotalFailure(site.Id), activation: true);
                }
            }
        }
    }

    /// <summary>Liefert den Ausfallgrund oder null, wenn der Weg in Ordnung ist.</summary>
    public static string? FailureReason(TransmissionPath path, DateTime? primaryFailedSinceUtc, DateTime nowUtc, DateTime startedUtc)
    {
        if (path.Mode == ConnectionMode.Standing && !path.IsConnected)
        {
            var since = Max(path.StateChangedUtc ?? startedUtc, startedUtc);
            if (nowUtc - since >= TimeSpan.FromSeconds(path.StandingTimeoutSeconds))
                return "Stehende Verbindung ausgefallen";
        }

        var interval = path.EffectiveTestIntervalSeconds(primaryFailedSinceUtc.HasValue);
        if (interval <= 0) return null;

        // Bezugspunkt: letzte Meldung, frühestens Dienststart bzw. Umschaltung des Intervalls bei Primärausfall.
        var limit = TimeSpan.FromSeconds(interval + Math.Max(0, path.TestToleranceSeconds));
        var baseline = Max(path.LastActivityUtc ?? startedUtc, startedUtc);
        if (primaryFailedSinceUtc is { } pf && path.TestIntervalPrimaryFailedSeconds is > 0)
            baseline = Max(baseline, pf);
        // Lief die Frist ab, bevor die stehende Verbindung (wieder) aufgebaut war, und ist der Weg nicht gestört, fiel sie
        // in den Verbindungsausfall (bei bestehender Verbindung hätte die Überwachung den Weg gestört gemeldet): Die ÜE
        // konnte keine Testmeldung absetzen, der Wiederaufbau ist der neue Bezugspunkt (AlarmProcessor.HandleConnectionAsync).
        if (path.Mode == ConnectionMode.Standing && path.IsConnected && !path.IsFailed
            && path.StateChangedUtc is { } connectedSince && connectedSince - baseline > limit)
            baseline = connectedSince;

        return nowUtc - baseline > limit
            ? $"Testmeldung ausgeblieben (Intervall {FormatInterval(interval)})"
            : null;
    }

    public static string FormatInterval(int seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        if (seconds % 86400 == 0) return $"{t.TotalDays:0} Tag(e)";
        if (seconds % 3600 == 0) return $"{t.TotalHours:0} h";
        if (seconds % 60 == 0) return $"{t.TotalMinutes:0} min";
        return $"{seconds} s";
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}

/// <summary>Überwacht die Scharf/Unscharf-Zeitfenster aller Objekte mit aktivierter Überwachung.</summary>
public sealed class ArmWindowMonitor(AlarmProcessor processor, TimeProvider time, ILogger<ArmWindowMonitor> logger) : BackgroundService
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval, time);
        CheckState? state = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                CheckState? next = null;
                await processor.RunAsync(async ctx => next = await CheckAsync(ctx, state), stoppingToken);
                state = next;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Fehler in der Zeitfensterüberwachung");
            }
        }
    }

    /// <summary>Ergebnis eines gespeicherten Prüflaufs: Zeitpunkt und die Linien, deren Verletzung danach andauerte.</summary>
    public sealed record CheckState(DateTime CheckedUtc, IReadOnlySet<int> ViolatingLineIds);

    public static Task CheckAsync(AlarmProcessor.WorkContext ctx) => CheckAsync(ctx, null);

    /// <summary>Meldungen einer Zeitfensterverletzung (Beginn der aktuellen Verletzung).</summary>
    private static readonly EventKind[] ViolationKinds =
        [EventKind.ArmWindowNotArmed, EventKind.DisarmOutsideWindow, EventKind.ArmWindowNotDisarmed, EventKind.ArmedInsideDisarmWindow];

    /// <summary>So weit wird höchstens zurückgeschaut, ob eine andauernde Verletzung zwischenzeitlich zulässig war.</summary>
    public const int MaxLookbackDays = 14;

    /// <summary>
    /// Meldet Verletzungen und beendet sie, sobald der Zustand wieder zulässig ist (z. B. „nicht scharf geschaltet“ am
    /// nächsten Morgen im Unscharf-Zeitfenster) – nur so wird die Verletzung am nächsten Abend erneut gemeldet und
    /// signalisiert. War der Zustand seit Beginn der Verletzung zwischenzeitlich zulässig, ohne dass eine Prüfung in
    /// diese Zeit fiel (Dienst angehalten), gilt die alte Verletzung als beendet und die jetzige als neue.
    /// </summary>
    /// <param name="previous">
    /// Voriger Prüflauf: Bestand die Verletzung einer Linie schon damals, wird erst ab diesem Zeitpunkt nach einer
    /// Unterbrechung gesucht – sonst durchsuchte jeder Lauf alle Tage seit Beginn der Verletzung. Null = ab Beginn.
    /// </param>
    public static async Task<CheckState> CheckAsync(AlarmProcessor.WorkContext ctx, CheckState? previous)
    {
        // Nur Linien mit bekanntem Zustand prüfen, sonst würden neu angelegte Linien sofort als Verletzung gelten.
        var lines = await ctx.Db.Lines.Include(l => l.Site).ThenInclude(s => s!.Areas).Include(l => l.Area)
            .Where(l => l.Type == LineType.ArmState && l.Enabled && l.LastChangeUtc != null
                        && l.Site!.Enabled && l.Site.Areas.Any(a => a.ArmMonitoringEnabled))
            .ToListAsync(ctx.Ct);

        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(ctx.NowUtc, ctx.TimeZone);
        var days = new DayCache(ctx.Db, ctx.Ct);
        foreach (var line in lines)
        {
            var site = line.Site!;
            var v = await ViolationAtAsync(days, site, line, line.IsActive, nowLocal);
            if (line.ArmViolation)
            {
                var checkedSince = previous is not null && previous.ViolatingLineIds.Contains(line.Id) ? previous.CheckedUtc : (DateTime?)null;
                bool interrupted = v is not null && await PermittedSinceViolationAsync(ctx, days, site, line, nowLocal, checkedSince);
                if (v is not null && !interrupted) continue; // dieselbe Verletzung dauert an
                await AlarmProcessor.ClearArmViolationAsync(ctx, site, line, new AlarmEvent
                {
                    Details = interrupted
                        ? "Zustand war zwischenzeitlich zulässig"
                        : $"{(line.IsActive ? "Scharf" : "Unscharf")} jetzt zulässig",
                });
                if (v is null) continue;
            }
            else if (v is null) continue;

            var (area, day) = v.Value;
            line.ArmViolation = true;
            line.ArmViolationAreaId = area.Id;
            line.Unacknowledged = true;
            var e = ctx.AddEvent(new AlarmEvent
            {
                Kind = line.IsActive ? EventKind.ArmWindowNotDisarmed : EventKind.ArmWindowNotArmed,
                SiteId = site.Id,
                SiteName = site.Name,
                AreaName = area.Label,
                LineNumber = line.Number,
                LineType = line.Type,
                ConfiguredText = line.Text,
                Details = $"Zeitfenster heute: {day}",
                Severity = EventSeverity.ArmViolation,
            });
            await ctx.NotifyAsync(site, e, NotificationTarget.ArmWindow(area.Id, line.Id), activation: true);
            ctx.StateChanged = true;
        }
        return new CheckState(ctx.NowUtc, lines.Where(l => l.ArmViolation).Select(l => l.Id).ToHashSet());
    }

    /// <summary>
    /// Prüft den Zustand einer Scharf/Unscharf-Linie gegen die Zeitfenster ihrer Sicherungsbereiche (bereichsübergreifende
    /// Linien gegen alle Bereiche) und liefert die erste Verletzung. <paramref name="site"/> muss mit Bereichen geladen sein.
    /// </summary>
    public static Task<(ArmArea Area, DaySchedule Day)?> FindViolationAsync(AlarmProcessor.WorkContext ctx, Site site, Line line, bool armed) =>
        ViolationAtAsync(new DayCache(ctx.Db, ctx.Ct), site, line, armed, TimeZoneInfo.ConvertTimeFromUtc(ctx.NowUtc, ctx.TimeZone));

    private static IEnumerable<ArmArea> MonitoredAreas(Site site, Line line) =>
        site.Areas.Where(a => a.ArmMonitoringEnabled && (line.AreaId is null || a.Id == line.AreaId)).OrderBy(a => a.Number);

    /// <summary>Verletzung zur Ortszeit <paramref name="local"/>; eine über Mitternacht reichende Toleranz des Vor- bzw. Folgetags zählt mit.</summary>
    private static async Task<(ArmArea Area, DaySchedule Day)?> ViolationAtAsync(DayCache days, Site site, Line line, bool armed, DateTime local)
    {
        var date = DateOnly.FromDateTime(local);
        var time = TimeOnly.FromDateTime(local);
        foreach (var area in MonitoredAreas(site, line))
        {
            var day = await days.GetAsync(site, area, date);
            var tolerance = Tolerance(area);
            bool allowed;
            if (armed) allowed = ArmScheduleResolver.ArmAllowed(day, time, tolerance);
            else
            {
                var t = time.ToTimeSpan();
                var previous = t < tolerance ? await days.GetAsync(site, area, date.AddDays(-1)) : null;
                var next = t >= TimeSpan.FromDays(1) - tolerance ? await days.GetAsync(site, area, date.AddDays(1)) : null;
                allowed = ArmScheduleResolver.DisarmAllowed(day, time, tolerance, previous, next);
            }
            if (!allowed) return (area, day);
        }
        return null;
    }

    private static TimeSpan Tolerance(ArmArea area) => TimeSpan.FromMinutes(Math.Max(0, area.ArmMonitoringToleranceMinutes));

    /// <summary>
    /// War der Zustand seit Beginn der aktuellen Verletzung (letzte Verletzungsmeldung der Linie) zu irgendeinem Zeitpunkt
    /// zulässig? Geprüft werden die Zeitpunkte, an denen ein zulässiger Zeitraum beginnen kann: Tagesbeginn, Beginn des
    /// Unscharf-Zeitfensters abzüglich Toleranz und Ende der Pflicht-Unscharfzeit abzüglich Toleranz.
    /// </summary>
    /// <param name="checkedSinceUtc">Bis hierhin wurde die andauernde Verletzung schon geprüft; null = ab ihrem Beginn.</param>
    private static async Task<bool> PermittedSinceViolationAsync(AlarmProcessor.WorkContext ctx, DayCache days, Site site, Line line,
        DateTime nowLocal, DateTime? checkedSinceUtc)
    {
        var sinceUtc = checkedSinceUtc ?? await ctx.Db.Events
            .Where(e => e.SiteId == site.Id && e.LineNumber == line.Number && ViolationKinds.Contains(e.Kind))
            .MaxAsync(e => (DateTime?)e.ReceivedUtc, ctx.Ct) ?? line.LastChangeUtc;
        if (sinceUtc is null) return false;
        var sinceLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(sinceUtc.Value, DateTimeKind.Utc), ctx.TimeZone);
        var lastDate = DateOnly.FromDateTime(nowLocal);
        var firstDate = DateOnly.FromDateTime(sinceLocal);
        if (lastDate.DayNumber - firstDate.DayNumber > MaxLookbackDays) firstDate = lastDate.AddDays(-MaxLookbackDays);

        var candidates = new SortedSet<DateTime>();
        for (var date = firstDate; date <= lastDate.AddDays(1); date = date.AddDays(1))
        {
            var start = date.ToDateTime(TimeOnly.MinValue);
            candidates.Add(start);
            foreach (var area in MonitoredAreas(site, line))
            {
                var day = await days.GetAsync(site, area, date);
                var tolerance = Tolerance(area);
                if (day.HasDisarmWindow) candidates.Add(start + day.DisarmFrom!.Value.ToTimeSpan() - tolerance);
                if (day.HasMustDisarm) candidates.Add(start + day.MustDisarmUntil!.Value.ToTimeSpan() - tolerance);
            }
        }
        foreach (var c in candidates.Where(c => c > sinceLocal && c < nowLocal))
            if (await ViolationAtAsync(days, site, line, line.IsActive, c) is null) return true;
        return false;
    }

    /// <summary>
    /// Zeitfenster je Bereich und Tag, innerhalb eines Prüflaufs nur einmal ermittelt; Wochenplan je Bereich und die
    /// Feiertagsregion werden ebenfalls nur einmal gelesen.
    /// </summary>
    private sealed class DayCache(Data.AlarmDbContext db, CancellationToken ct)
    {
        private readonly Dictionary<(int AreaId, DateOnly Date), DaySchedule> _days = [];
        private readonly Dictionary<int, List<ArmScheduleEntry>> _schedules = [];
        private string? _defaultRegion;
        private bool _defaultRegionLoaded;

        public async Task<DaySchedule> GetAsync(Site site, ArmArea area, DateOnly date)
        {
            if (_days.TryGetValue((area.Id, date), out var day)) return day;
            if (!_schedules.TryGetValue(area.Id, out var schedule))
                _schedules[area.Id] = schedule = await db.ScheduleEntries.AsNoTracking().Where(e => e.AreaId == area.Id).ToListAsync(ct);
            var region = site.HolidayRegion;
            if (string.IsNullOrEmpty(region))
            {
                if (!_defaultRegionLoaded) (_defaultRegion, _defaultRegionLoaded) = (await DefaultRegionAsync(db, ct), true);
                region = _defaultRegion;
            }
            return _days[(area.Id, date)] = await ResolveAsync(db, site, area, date, schedule, region, ct);
        }
    }

    public static async Task<DaySchedule> ResolveAsync(Data.AlarmDbContext db, Site site, ArmArea area, DateOnly date, CancellationToken ct)
    {
        var schedule = await db.ScheduleEntries.AsNoTracking().Where(e => e.AreaId == area.Id).ToListAsync(ct);
        var region = string.IsNullOrEmpty(site.HolidayRegion) ? await DefaultRegionAsync(db, ct) : site.HolidayRegion;
        return await ResolveAsync(db, site, area, date, schedule, region, ct);
    }

    private static async Task<DaySchedule> ResolveAsync(Data.AlarmDbContext db, Site site, ArmArea area, DateOnly date,
        List<ArmScheduleEntry> schedule, string? region, CancellationToken ct)
    {
        var overrides = await db.CalendarOverrides.AsNoTracking()
            .Where(o => o.AreaId == area.Id && o.StartDate <= date && o.EndDate >= date).ToListAsync(ct);
        var custom = await db.CustomHolidays.AsNoTracking()
            .Where(h => h.Date == date && (h.SiteId == null || h.SiteId == site.Id)).ToListAsync(ct);
        var holidays = new HolidayCalendar(region, custom);
        return ArmScheduleResolver.Resolve(date, schedule, overrides, holidays.NameOf);
    }

    private static async Task<string?> DefaultRegionAsync(Data.AlarmDbContext db, CancellationToken ct) =>
        (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == AlarmProcessor.HolidayRegionSetting, ct))?.Value;
}
