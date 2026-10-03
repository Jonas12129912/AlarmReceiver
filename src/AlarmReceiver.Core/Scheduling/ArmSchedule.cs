using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Scheduling;

/// <summary>Für einen Kalendertag gültiges Zeitfenster und dessen Herkunft.</summary>
public sealed record DaySchedule(DateOnly Date, ArmWindowMode Mode, TimeOnly? DisarmFrom, TimeOnly? ArmBy, string Source)
{
    public override string ToString() => Mode switch
    {
        ArmWindowMode.Unmonitored => $"keine Überwachung ({Source})",
        ArmWindowMode.Closed => $"ganztägig scharf ({Source})",
        _ => $"unscharf {DisarmFrom:HH\\:mm}–{ArmBy:HH\\:mm} ({Source})",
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
            return Normalize(new DaySchedule(date, ov.Mode, ov.DisarmFrom, ov.ArmBy, src));
        }

        var entries = schedule as IList<ArmScheduleEntry> ?? schedule.ToList();
        var holiday = holidayName(date);
        if (holiday is not null)
        {
            var h = entries.FirstOrDefault(e => e.Kind == ScheduleDayKind.Holiday);
            if (h is not null)
                return Normalize(new DaySchedule(date, h.Mode, h.DisarmFrom, h.ArmBy, $"Feiertag: {holiday}"));
        }

        var w = entries.FirstOrDefault(e => e.Kind == ScheduleDayKind.Weekday && e.DayOfWeek == date.DayOfWeek);
        return w is null
            ? new DaySchedule(date, ArmWindowMode.Unmonitored, null, null, "nicht konfiguriert")
            : Normalize(new DaySchedule(date, w.Mode, w.DisarmFrom, w.ArmBy, "Wochenplan"));
    }

    /// <summary>Ein Fenster ohne gültige Zeiten wird als „ganztägig scharf“ behandelt.</summary>
    private static DaySchedule Normalize(DaySchedule s) =>
        s.Mode == ArmWindowMode.Window && (s.DisarmFrom is null || s.ArmBy is null || s.ArmBy <= s.DisarmFrom)
            ? s with { Mode = ArmWindowMode.Closed }
            : s;

    /// <summary>Darf das Objekt zum Zeitpunkt <paramref name="time"/> unscharf sein?</summary>
    public static bool DisarmAllowed(DaySchedule day, TimeOnly time, TimeSpan tolerance) => day.Mode switch
    {
        ArmWindowMode.Unmonitored => true,
        ArmWindowMode.Closed => false,
        _ => Within(time, day.DisarmFrom!.Value, day.ArmBy!.Value, tolerance),
    };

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
