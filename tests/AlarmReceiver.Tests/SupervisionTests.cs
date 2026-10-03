using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;

namespace AlarmReceiver.Tests;

public class SupervisionTests
{
    private static readonly DateTime Start = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void On_demand_path_fails_after_interval_plus_tolerance()
    {
        var p = new TransmissionPath { Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 3600, TestToleranceSeconds = 60, LastActivityUtc = Start };
        Assert.Null(PathSupervisor.FailureReason(p, null, Start.AddSeconds(3660), Start));
        Assert.NotNull(PathSupervisor.FailureReason(p, null, Start.AddSeconds(3661), Start));
    }

    [Fact]
    public void Service_start_is_the_earliest_baseline()
    {
        var p = new TransmissionPath { Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 3600, TestToleranceSeconds = 0, LastActivityUtc = Start.AddDays(-3) };
        Assert.Null(PathSupervisor.FailureReason(p, null, Start.AddMinutes(30), Start));
    }

    [Fact]
    public void Secondary_uses_changed_interval_when_primary_failed()
    {
        var s = new TransmissionPath
        {
            Role = PathRole.Secondary, Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 86400,
            TestIntervalPrimaryFailedSeconds = 600, TestToleranceSeconds = 0, LastActivityUtc = Start,
        };
        var primaryFailedAt = Start.AddHours(5);

        Assert.Null(PathSupervisor.FailureReason(s, null, Start.AddHours(6), Start));
        // Nach Primärausfall läuft das kurze Intervall ab dem Ausfallzeitpunkt.
        Assert.Null(PathSupervisor.FailureReason(s, primaryFailedAt, primaryFailedAt.AddSeconds(600), Start));
        Assert.NotNull(PathSupervisor.FailureReason(s, primaryFailedAt, primaryFailedAt.AddSeconds(601), Start));
        Assert.Equal(600, s.EffectiveTestIntervalSeconds(true));
        Assert.Equal(86400, s.EffectiveTestIntervalSeconds(false));
    }

    [Fact]
    public void Standing_path_fails_when_disconnected_longer_than_timeout()
    {
        var p = new TransmissionPath
        {
            Mode = ConnectionMode.Standing, IsConnected = false, StateChangedUtc = Start.AddMinutes(10),
            StandingTimeoutSeconds = 30, TestIntervalSeconds = 86400, LastActivityUtc = Start,
        };
        Assert.Null(PathSupervisor.FailureReason(p, null, Start.AddMinutes(10).AddSeconds(29), Start));
        Assert.Equal("Stehende Verbindung ausgefallen", PathSupervisor.FailureReason(p, null, Start.AddMinutes(10).AddSeconds(30), Start));

        p.IsConnected = true;
        Assert.Null(PathSupervisor.FailureReason(p, null, Start.AddMinutes(20), Start));
    }
}
