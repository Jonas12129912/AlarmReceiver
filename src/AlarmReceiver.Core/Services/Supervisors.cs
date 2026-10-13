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
        var baseline = Max(path.LastActivityUtc ?? startedUtc, startedUtc);
        if (primaryFailedSinceUtc is { } pf && path.TestIntervalPrimaryFailedSeconds is > 0)
            baseline = Max(baseline, pf);

        return nowUtc - baseline > TimeSpan.FromSeconds(interval + Math.Max(0, path.TestToleranceSeconds))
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
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await processor.RunAsync(CheckAsync, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Fehler in der Zeitfensterüberwachung");
            }
        }
    }

    public static async Task CheckAsync(AlarmProcessor.WorkContext ctx)
    {
        // Nur Linien mit bekanntem Zustand prüfen, sonst würden neu angelegte Linien sofort als Verletzung gelten.
        var lines = await ctx.Db.Lines.Include(l => l.Site).ThenInclude(s => s!.Areas).Include(l => l.Area)
            .Where(l => l.Type == LineType.ArmState && l.Enabled && l.LastChangeUtc != null && !l.ArmViolation
                        && l.Site!.Enabled && l.Site.Areas.Any(a => a.ArmMonitoringEnabled))
            .ToListAsync(ctx.Ct);

        foreach (var line in lines)
        {
            var site = line.Site!;
            if (await FindViolationAsync(ctx, site, line, armed: line.IsActive) is not { } v) continue;

            line.ArmViolation = true;
            line.ArmViolationAreaId = v.Area.Id;
            line.Unacknowledged = true;
            var e = ctx.AddEvent(new AlarmEvent
            {
                Kind = line.IsActive ? EventKind.ArmWindowNotDisarmed : EventKind.ArmWindowNotArmed,
                SiteId = site.Id,
                SiteName = site.Name,
                AreaName = v.Area.Label,
                LineNumber = line.Number,
                LineType = line.Type,
                ConfiguredText = line.Text,
                Details = $"Zeitfenster heute: {v.Day}",
                Severity = EventSeverity.ArmViolation,
            });
            await ctx.NotifyAsync(site, e, NotificationTarget.ArmWindow(v.Area.Id, line.Id), activation: true);
            ctx.StateChanged = true;
        }
    }

    /// <summary>
    /// Prüft den Zustand einer Scharf/Unscharf-Linie gegen die Zeitfenster ihrer Sicherungsbereiche (bereichsübergreifende
    /// Linien gegen alle Bereiche) und liefert die erste Verletzung. <paramref name="site"/> muss mit Bereichen geladen sein.
    /// </summary>
    public static async Task<(ArmArea Area, DaySchedule Day)?> FindViolationAsync(AlarmProcessor.WorkContext ctx, Site site, Line line, bool armed)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(ctx.NowUtc, ctx.TimeZone);
        var time = TimeOnly.FromDateTime(local);
        var areas = site.Areas.Where(a => a.ArmMonitoringEnabled && (line.AreaId is null || a.Id == line.AreaId)).OrderBy(a => a.Number);
        foreach (var area in areas)
        {
            var day = await ResolveAsync(ctx.Db, site, area, DateOnly.FromDateTime(local), ctx.Ct);
            var tolerance = TimeSpan.FromMinutes(area.ArmMonitoringToleranceMinutes);
            bool allowed = armed ? ArmScheduleResolver.ArmAllowed(day, time, tolerance) : ArmScheduleResolver.DisarmAllowed(day, time, tolerance);
            if (!allowed) return (area, day);
        }
        return null;
    }

    public static async Task<DaySchedule> ResolveAsync(Data.AlarmDbContext db, Site site, ArmArea area, DateOnly date, CancellationToken ct)
    {
        var schedule = await db.ScheduleEntries.AsNoTracking().Where(e => e.AreaId == area.Id).ToListAsync(ct);
        var overrides = await db.CalendarOverrides.AsNoTracking()
            .Where(o => o.AreaId == area.Id && o.StartDate <= date && o.EndDate >= date).ToListAsync(ct);
        var custom = await db.CustomHolidays.AsNoTracking()
            .Where(h => h.Date == date && (h.SiteId == null || h.SiteId == site.Id)).ToListAsync(ct);
        var region = site.HolidayRegion;
        if (string.IsNullOrEmpty(region))
            region = (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == AlarmProcessor.HolidayRegionSetting, ct))?.Value;

        var holidays = new HolidayCalendar(region, custom);
        return ArmScheduleResolver.Resolve(date, schedule, overrides, holidays.NameOf);
    }
}
