using AlarmReceiver.Core.Services;

namespace AlarmReceiver.Tests;

public class AvailabilityTests
{
    private static readonly DateTime From = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(30);

    [Fact]
    public void No_failures_means_full_availability()
    {
        var r = PathAvailability.Calculate([], From, To);
        Assert.Equal(100, r.Percent);
        Assert.True(r.Sufficient);
    }

    [Fact]
    public void Downtime_is_summed_and_clipped_to_period()
    {
        var r = PathAvailability.Calculate(
        [
            (From.AddHours(-2), true), (From.AddHours(1), false),   // 1 h im Zeitraum
            (From.AddDays(10), true), (From.AddDays(10).AddHours(5), false),
            (To.AddHours(-3), true),                                // noch gestört
        ], From, To);

        Assert.Equal(TimeSpan.FromHours(9), r.Downtime);
        Assert.Equal(2, r.Failures);
        Assert.True(r.Sufficient);
    }

    [Fact]
    public void Less_than_97_percent_is_insufficient()
    {
        var r = PathAvailability.Calculate([(From.AddDays(1), true), (From.AddDays(2), false)], From, To);
        Assert.True(r.Percent < 97);
        Assert.False(r.Sufficient);
    }
}
