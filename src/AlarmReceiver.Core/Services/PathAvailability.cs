using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Verfügbarkeit eines Übertragungswegs aus den Ausfall-/Wiederherstellungsereignissen
/// (Nachweis ≥ 97 % nach VdS 2311 12.3 bzw. VdS 2471 Tabelle 5.01).
/// </summary>
public static class PathAvailability
{
    public const double RequiredPercent = 97.0;

    public sealed record Result(TimeSpan Period, TimeSpan Downtime, int Failures)
    {
        public double Percent => Period <= TimeSpan.Zero ? 100 : Math.Max(0, 100.0 * (1 - Downtime / Period));
        public bool Sufficient => Percent >= RequiredPercent;
    }

    /// <summary>Berechnet die Ausfallzeit im Zeitraum aus zeitlich sortierten Zustandswechseln (true = ausgefallen).</summary>
    public static Result Calculate(IEnumerable<(DateTime Utc, bool Failed)> transitions, DateTime fromUtc, DateTime toUtc)
    {
        bool failed = false;
        DateTime? failedSince = null;
        var downtime = TimeSpan.Zero;
        int failures = 0;

        foreach (var (utc, isFailure) in transitions.OrderBy(t => t.Utc))
        {
            if (utc > toUtc) break;
            if (isFailure && !failed)
            {
                failed = true;
                failedSince = utc < fromUtc ? fromUtc : utc;
                if (utc >= fromUtc) failures++;
            }
            else if (!isFailure && failed)
            {
                failed = false;
                if (utc > fromUtc) downtime += utc - failedSince!.Value;
                failedSince = null;
            }
        }
        if (failed) downtime += toUtc - failedSince!.Value;
        return new Result(toUtc - fromUtc, downtime, failures);
    }

    public static async Task<Result> CalculateAsync(AlarmDbContext db, int siteId, PathRole role, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        var events = await db.Events.AsNoTracking()
            .Where(e => e.SiteId == siteId && e.Path == role && e.ReceivedUtc <= toUtc
                        && (e.Kind == EventKind.PathFailure || e.Kind == EventKind.PathRestored))
            .OrderBy(e => e.ReceivedUtc)
            .Select(e => new { e.ReceivedUtc, e.Kind })
            .ToListAsync(ct);
        return Calculate(events.Select(e => (e.ReceivedUtc, e.Kind == EventKind.PathFailure)), fromUtc, toUtc);
    }
}
