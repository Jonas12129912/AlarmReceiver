using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Scheduling;

/// <summary>
/// Für einen Kalendertag gültiges Zeitfenster und dessen Herkunft. Bei <see cref="ArmWindowMode.Window"/> sind
/// „unscharf zulässig“ (DisarmFrom–ArmBy) und „muss unscharf“ (MustDisarmFrom–MustDisarmUntil) jeweils optional.
/// </summary>
public sealed record DaySchedule(DateOnly Date, ArmWindowMode Mode, TimeOnly? DisarmFrom, TimeOnly? ArmBy, string Source,
    TimeOnly? MustDisarmFrom = null, TimeOnly? MustDisarmUntil = null)
{
    public bool HasDisarmWindow => DisarmFrom is not null && ArmBy is not null;
    public bool HasMustDisarm => MustDisarmFrom is not null && MustDisarmUntil is not null;

    public override string ToString() => Mode switch
    {
        ArmWindowMode.Unmonitored => $"keine Überwachung ({Source})",
        ArmWindowMode.Closed => $"ganztägig scharf ({Source})",
        _ => string.Join(", ", new[]
        {
            HasDisarmWindow ? $"unscharf zulässig {DisarmFrom:HH\\:mm}–{ArmBy:HH\\:mm}" : null,
            HasMustDisarm ? $"muss unscharf {MustDisarmFrom:HH\\:mm}–{MustDisarmUntil:HH\\:mm}" : null,
        }.OfType<string>()) + $" ({Source})",
    };
}

/// <summary>
/// Ermittelt das gültige Zeitfenster eines Tages. Vorrang (hoch → niedrig):
/// Einzeltag-Überschreibung, Zeitraum-Überschreibung (kürzester Zeitraum zuerst),
/// Feiertag, Wochentag.
/// </summary>
public static class ArmScheduleResolver
{
    public static DaySchedule Resolve(
        DateOnly date,
        IEnumerable<ArmScheduleEntry> schedule,
        IEnumerable<CalendarOverride> overrides,
        Func<DateOnly, string?> holidayName)
    {
        var ov = overrides
            .Where(o => o.StartDate <= date && date <= o.EndDate)
            .OrderBy(o => o.EndDate.DayNumber - o.StartDate.DayNumber)
            .ThenByDescending(o => o.CreatedUtc)
            .FirstOrDefault();
        if (ov is not null)
        {
            var src = ov.IsSingleDay ? "Tagesänderung" : $"Zeitraum {ov.StartDate:dd.MM.}–{ov.EndDate:dd.MM.yyyy}";
            if (!string.IsNullOrWhiteSpace(ov.Comment)) src += $": {ov.Comment}";
            return Normalize(new DaySchedule(date, ov.Mode, ov.DisarmFrom, ov.ArmBy, src, ov.MustDisarmFrom, ov.MustDisarmUntil));
        }

        var entries = schedule as IList<ArmScheduleEntry> ?? schedule.ToList();
        var holiday = holidayName(date);
        if (holiday is not null)
        {
            var h = entries.FirstOrDefault(e => e.Kind == ScheduleDayKind.Holiday);
            if (h is not null)
                return Normalize(new DaySchedule(date, h.Mode, h.DisarmFrom, h.ArmBy, $"Feiertag: {holiday}", h.MustDisarmFrom, h.MustDisarmUntil));
        }

        var w = entries.FirstOrDefault(e => e.Kind == ScheduleDayKind.Weekday && e.DayOfWeek == date.DayOfWeek);
        return w is null
            ? new DaySchedule(date, ArmWindowMode.Unmonitored, null, null, "nicht konfiguriert")
            : Normalize(new DaySchedule(date, w.Mode, w.DisarmFrom, w.ArmBy, "Wochenplan", w.MustDisarmFrom, w.MustDisarmUntil));
    }

    /// <summary>
    /// Ungültige Zeiträume (unvollständig oder Ende vor Beginn) entfallen. Ein Zeitfenster ohne gültigen Zeitraum
    /// wird als „ganztägig scharf“ behandelt; außerhalb von „Zeitfenster“ gelten keine Zeiten.
    /// </summary>
    private static DaySchedule Normalize(DaySchedule s)
    {
        if (s.Mode != ArmWindowMode.Window) return s with { DisarmFrom = null, ArmBy = null, MustDisarmFrom = null, MustDisarmUntil = null };
        if (!s.HasDisarmWindow || s.ArmBy <= s.DisarmFrom) s = s with { DisarmFrom = null, ArmBy = null };
        if (!s.HasMustDisarm || s.MustDisarmUntil <= s.MustDisarmFrom) s = s with { MustDisarmFrom = null, MustDisarmUntil = null };
        return s.HasDisarmWindow || s.HasMustDisarm ? s : s with { Mode = ArmWindowMode.Closed };
    }

    /// <summary>
    /// Darf der Bereich zum Zeitpunkt <paramref name="time"/> unscharf sein? Reicht die Toleranz über Mitternacht hinaus
    /// (z. B. scharf bis 23:55 mit 15 min Toleranz), gilt sie auch am Folgetag bzw. am Vortag, gleich welcher Plan dort
    /// gilt; dafür <paramref name="previous"/> (Vortag) bzw. <paramref name="next"/> (Folgetag) angeben.
    /// </summary>
    public static bool DisarmAllowed(DaySchedule day, TimeOnly time, TimeSpan tolerance, DaySchedule? previous = null, DaySchedule? next = null)
    {
        var t = time.ToTimeSpan();
        var fullDay = TimeSpan.FromDays(1);
        if (previous is { Mode: ArmWindowMode.Window, HasDisarmWindow: true } && t < previous.ArmBy!.Value.ToTimeSpan() + tolerance - fullDay)
            return true;
        if (next is { Mode: ArmWindowMode.Window, HasDisarmWindow: true } && t >= next.DisarmFrom!.Value.ToTimeSpan() - tolerance + fullDay)
            return true;
        return day.Mode switch
        {
            ArmWindowMode.Unmonitored => true,
            ArmWindowMode.Closed => false,
            _ => !day.HasDisarmWindow || Within(time, day.DisarmFrom!.Value, day.ArmBy!.Value, tolerance),
        };
    }

    /// <summary>Darf der Bereich zum Zeitpunkt <paramref name="time"/> scharf sein? Nur „muss unscharf“ verbietet das.</summary>
    public static bool ArmAllowed(DaySchedule day, TimeOnly time, TimeSpan tolerance)
    {
        if (day.Mode != ArmWindowMode.Window || !day.HasMustDisarm) return true;
        // Toleranz verkürzt die Pflichtzeit: zu Beginn Zeit zum Unscharfschalten, am Ende darf früher scharf geschaltet werden.
        var t = time.ToTimeSpan();
        return !(t >= day.MustDisarmFrom!.Value.ToTimeSpan() + tolerance && t < day.MustDisarmUntil!.Value.ToTimeSpan() - tolerance);
    }

    private static bool Within(TimeOnly t, TimeOnly from, TimeOnly to, TimeSpan tol)
    {
        var tt = t.ToTimeSpan();
        return tt >= from.ToTimeSpan() - tol && tt < to.ToTimeSpan() + tol;
    }
}

/// <summary>Feiertagsprüfung aus gesetzlichen und benutzerdefinierten Feiertagen.</summary>
public sealed class HolidayCalendar(string? region, IEnumerable<CustomHoliday> custom)
{
    private readonly Dictionary<int, Dictionary<DateOnly, string>> _cache = [];
    private readonly ILookup<DateOnly, string> _custom = custom.ToLookup(c => c.Date, c => c.Name);

    public string? NameOf(DateOnly date)
    {
        var c = _custom[date].FirstOrDefault();
        if (c is not null) return c;
        if (!_cache.TryGetValue(date.Year, out var year))
        {
            year = GermanHolidays.For(date.Year, region).ToDictionary(x => x.Date, x => x.Name);
            _cache[date.Year] = year;
        }
        return year.GetValueOrDefault(date);
    }
}
