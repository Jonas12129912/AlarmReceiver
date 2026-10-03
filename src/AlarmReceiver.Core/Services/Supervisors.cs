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

            foreach (var path in group.OrderBy(p => p.Role))
            {
                bool primaryFailed = path.Role == PathRole.Secondary && primary is { IsFailed: true };
                var reason = FailureReason(path, primaryFailed ? primary!.FailedSinceUtc : null, ctx.NowUtc, startedUtc);
                if (reason is null || path.IsFailed) continue;

                path.IsFailed = true;
                path.FailedSinceUtc = ctx.NowUtc;

                var details = reason;
                if (path.Role == PathRole.Primary && secondary is { Enabled: true })
                {
                    details += secondary.IsFailed
                        ? " – Gesamtausfall: auch der Sekundärweg ist gestört."
                        : secondary.TestIntervalPrimaryFailedSeconds is > 0
                            ? $" – Sekundärweg wird jetzt mit Testintervall {FormatInterval(secondary.TestIntervalPrimaryFailedSeconds.Value)} überwacht."
                            : "";
                }
                else if (path.Role == PathRole.Secondary && primary is { IsFailed: true })
                {
                    details += " – Gesamtausfall: auch der Primärweg ist gestört.";
                }

                var e = ctx.AddEvent(new AlarmEvent
                {
                    Kind = EventKind.PathFailure,
                    SiteId = site.Id,
                    SiteName = site.Name,
                    Path = path.Role,
                    Details = details,
                    IsCritical = true,
                });
                await ctx.NotifyAsync(site, e, null, activation: true);
                ctx.StateChanged = true;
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
        var lines = await ctx.Db.Lines.Include(l => l.Site)
            .Where(l => l.Type == LineType.ArmState && l.Enabled && l.LastChangeUtc != null
                        && l.Site!.Enabled && l.Site.ArmMonitoringEnabled)
            .ToListAsync(ctx.Ct);

        var localTime = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(ctx.NowUtc, ctx.TimeZone));
        foreach (var group in lines.GroupBy(l => l.SiteId))
        {
            var site = group.First().Site!;
            var day = await ResolveTodayAsync(ctx, site);
            bool allowed = ArmScheduleResolver.DisarmAllowed(day, localTime, TimeSpan.FromMinutes(site.ArmMonitoringToleranceMinutes));
            if (allowed) continue;

            foreach (var line in group.Where(l => !l.IsActive && !l.ArmViolation))
            {
                line.ArmViolation = true;
                var e = ctx.AddEvent(new AlarmEvent
                {
                    Kind = EventKind.ArmWindowNotArmed,
                    SiteId = site.Id,
                    SiteName = site.Name,
                    LineNumber = line.Number,
                    LineType = line.Type,
                    ConfiguredText = line.Text,
                    Details = $"Zeitfenster heute: {day}",
                    IsCritical = true,
                });
                await ctx.NotifyAsync(site, e, null, activation: true);
                ctx.StateChanged = true;
            }
        }
    }

    /// <summary>Ermittelt das heutige Zeitfenster eines Objekts (lokale Zeit).</summary>
    public static async Task<DaySchedule> ResolveTodayAsync(AlarmProcessor.WorkContext ctx, Site site)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(ctx.NowUtc, ctx.TimeZone));
        return await ResolveAsync(ctx.Db, site, today, ctx.Ct);
    }

    public static async Task<DaySchedule> ResolveAsync(Data.AlarmDbContext db, Site site, DateOnly date, CancellationToken ct)
    {
        var schedule = await db.ScheduleEntries.AsNoTracking().Where(e => e.SiteId == site.Id).ToListAsync(ct);
        var overrides = await db.CalendarOverrides.AsNoTracking()
            .Where(o => o.SiteId == site.Id && o.StartDate <= date && o.EndDate >= date).ToListAsync(ct);
        var custom = await db.CustomHolidays.AsNoTracking()
            .Where(h => h.Date == date && (h.SiteId == null || h.SiteId == site.Id)).ToListAsync(ct);
        var region = site.HolidayRegion;
        if (string.IsNullOrEmpty(region))
            region = (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == AlarmProcessor.HolidayRegionSetting, ct))?.Value;

        var holidays = new HolidayCalendar(region, custom);
        return ArmScheduleResolver.Resolve(date, schedule, overrides, holidays.NameOf);
    }
}
