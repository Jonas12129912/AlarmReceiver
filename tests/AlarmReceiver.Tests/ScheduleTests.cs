using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Scheduling;

namespace AlarmReceiver.Tests;

public class ScheduleTests
{
    private static readonly List<ArmScheduleEntry> Week =
    [
        .. Enum.GetValues<DayOfWeek>().Select(d => new ArmScheduleEntry
        {
            Kind = ScheduleDayKind.Weekday, DayOfWeek = d,
            Mode = d is DayOfWeek.Saturday or DayOfWeek.Sunday ? ArmWindowMode.Closed : ArmWindowMode.Window,
            DisarmFrom = new TimeOnly(7, 0), ArmBy = new TimeOnly(18, 0),
        }),
        new ArmScheduleEntry { Kind = ScheduleDayKind.Holiday, Mode = ArmWindowMode.Window, DisarmFrom = new TimeOnly(9, 0), ArmBy = new TimeOnly(12, 0) },
    ];

    private static string? NoHoliday(DateOnly _) => null;

    [Fact]
    public void Weekday_window_applies()
    {
        var monday = new DateOnly(2026, 10, 5);
        var day = ArmScheduleResolver.Resolve(monday, Week, [], NoHoliday);
        Assert.Equal(ArmWindowMode.Window, day.Mode);
        Assert.True(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(10, 0), TimeSpan.Zero));
        Assert.False(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(18, 30), TimeSpan.Zero));
        Assert.True(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(18, 4), TimeSpan.FromMinutes(5)));
        Assert.False(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(6, 0), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Holiday_overrides_weekday()
    {
        var unity = new DateOnly(2026, 10, 3); // Samstag, aber Feiertag
        var calendar = new HolidayCalendar("NW", []);
        var day = ArmScheduleResolver.Resolve(unity, Week, [], calendar.NameOf);
        Assert.Equal(new TimeOnly(9, 0), day.DisarmFrom);
        Assert.Contains("Tag der Deutschen Einheit", day.Source);
    }

    [Fact]
    public void Single_day_override_beats_range_and_holiday()
    {
        var date = new DateOnly(2026, 12, 24);
        var overrides = new List<CalendarOverride>
        {
            new() { StartDate = new DateOnly(2026, 12, 20), EndDate = new DateOnly(2027, 1, 6), Mode = ArmWindowMode.Closed, Comment = "Betriebsferien" },
            new() { StartDate = date, EndDate = date, Mode = ArmWindowMode.Window, DisarmFrom = new TimeOnly(8, 0), ArmBy = new TimeOnly(10, 0) },
        };
        var day = ArmScheduleResolver.Resolve(date, Week, overrides, NoHoliday);
        Assert.Equal(new TimeOnly(10, 0), day.ArmBy);

        var other = ArmScheduleResolver.Resolve(new DateOnly(2026, 12, 28), Week, overrides, NoHoliday);
        Assert.Equal(ArmWindowMode.Closed, other.Mode);
        Assert.Contains("Betriebsferien", other.Source);
    }

    [Fact]
    public void Shorter_range_wins_over_longer_range()
    {
        var overrides = new List<CalendarOverride>
        {
            new() { StartDate = new DateOnly(2026, 7, 1), EndDate = new DateOnly(2026, 8, 31), Mode = ArmWindowMode.Closed },
            new() { StartDate = new DateOnly(2026, 7, 10), EndDate = new DateOnly(2026, 7, 12), Mode = ArmWindowMode.Unmonitored },
        };
        Assert.Equal(ArmWindowMode.Unmonitored, ArmScheduleResolver.Resolve(new DateOnly(2026, 7, 11), Week, overrides, NoHoliday).Mode);
        Assert.Equal(ArmWindowMode.Closed, ArmScheduleResolver.Resolve(new DateOnly(2026, 7, 20), Week, overrides, NoHoliday).Mode);
    }

    [Fact]
    public void Invalid_window_is_treated_as_closed()
    {
        var entries = new List<ArmScheduleEntry>
        {
            new() { Kind = ScheduleDayKind.Weekday, DayOfWeek = DayOfWeek.Monday, Mode = ArmWindowMode.Window, DisarmFrom = new TimeOnly(18, 0), ArmBy = new TimeOnly(7, 0) },
        };
        Assert.Equal(ArmWindowMode.Closed, ArmScheduleResolver.Resolve(new DateOnly(2026, 10, 5), entries, [], NoHoliday).Mode);
    }

    [Fact]
    public void Must_disarm_only_monitors_arming_inside_its_window()
    {
        var entries = new List<ArmScheduleEntry>
        {
            new() { Kind = ScheduleDayKind.Weekday, DayOfWeek = DayOfWeek.Monday, Mode = ArmWindowMode.Window, MustDisarmFrom = new TimeOnly(9, 0), MustDisarmUntil = new TimeOnly(17, 0) },
        };
        var day = ArmScheduleResolver.Resolve(new DateOnly(2026, 10, 5), entries, [], NoHoliday);
        Assert.Equal(ArmWindowMode.Window, day.Mode);
        Assert.True(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(3, 0), TimeSpan.Zero)); // kein „unscharf zulässig“ → unscharf frei
        Assert.True(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(8, 59), TimeSpan.Zero));
        Assert.False(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(9, 0), TimeSpan.Zero));
        Assert.True(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(9, 4), TimeSpan.FromMinutes(5))); // Toleranz zu Beginn
        Assert.True(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(16, 56), TimeSpan.FromMinutes(5))); // früher scharf zulässig
        Assert.True(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(17, 0), TimeSpan.Zero));
        Assert.Contains("muss unscharf 09:00–17:00", day.ToString());
    }

    [Fact]
    public void Both_windows_are_monitored()
    {
        var entries = new List<ArmScheduleEntry>
        {
            new()
            {
                Kind = ScheduleDayKind.Weekday, DayOfWeek = DayOfWeek.Monday, Mode = ArmWindowMode.Window,
                DisarmFrom = new TimeOnly(6, 0), ArmBy = new TimeOnly(20, 0), MustDisarmFrom = new TimeOnly(8, 0), MustDisarmUntil = new TimeOnly(17, 0),
            },
        };
        var day = ArmScheduleResolver.Resolve(new DateOnly(2026, 10, 5), entries, [], NoHoliday);
        Assert.False(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(21, 0), TimeSpan.Zero));
        Assert.False(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(12, 0), TimeSpan.Zero));
        Assert.True(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(18, 0), TimeSpan.Zero));
        Assert.True(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(18, 0), TimeSpan.Zero));
    }

    [Fact]
    public void Unmonitored_and_closed_ignore_must_disarm()
    {
        var entries = new List<ArmScheduleEntry>
        {
            new() { Kind = ScheduleDayKind.Weekday, DayOfWeek = DayOfWeek.Monday, Mode = ArmWindowMode.Unmonitored, MustDisarmFrom = new TimeOnly(9, 0), MustDisarmUntil = new TimeOnly(17, 0) },
        };
        var day = ArmScheduleResolver.Resolve(new DateOnly(2026, 10, 5), entries, [], NoHoliday);
        Assert.True(ArmScheduleResolver.ArmAllowed(day, new TimeOnly(12, 0), TimeSpan.Zero));
        Assert.True(ArmScheduleResolver.DisarmAllowed(day, new TimeOnly(12, 0), TimeSpan.Zero));
    }

    [Theory]
    [InlineData(null, null, null, null, true)]
    [InlineData(7, 18, null, null, false)]
    [InlineData(null, null, 9, 17, false)]
    [InlineData(7, 18, 9, 17, false)]
    [InlineData(7, 18, 6, 17, true)]   // Pflichtzeit außerhalb des zulässigen Fensters
    [InlineData(7, null, null, null, true)]
    public void Window_validation(int? from, int? to, int? mustFrom, int? mustUntil, bool error)
    {
        static TimeOnly? T(int? h) => h is { } v ? new TimeOnly(v, 0) : null;
        var result = AlarmReceiver.Core.Services.SiteAdminService.ValidateWindow(ArmWindowMode.Window, T(from), T(to), T(mustFrom), T(mustUntil));
        Assert.Equal(error, result is not null);
    }

    [Theory]
    [InlineData(2026, 4, 5)]
    [InlineData(2027, 3, 28)]
    [InlineData(2025, 4, 20)]
    public void Easter_is_computed(int y, int m, int d) =>
        Assert.Equal(new DateOnly(y, m, d), GermanHolidays.EasterSunday(y));

    [Fact]
    public void Regional_holidays_differ()
    {
        Assert.Contains(GermanHolidays.For(2026, "BY"), h => h.Name == "Fronleichnam");
        Assert.DoesNotContain(GermanHolidays.For(2026, "NI"), h => h.Name == "Fronleichnam");
        Assert.Contains(GermanHolidays.For(2026, "SN"), h => h.Date == new DateOnly(2026, 11, 18));
    }
}
