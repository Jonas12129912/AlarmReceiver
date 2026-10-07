using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting.Systemd;

namespace AlarmReceiver.Health;

/// <summary>
/// systemd-Watchdog (<c>WatchdogSec=</c> in der Unit): meldet in halbem Watchdog-Intervall „WATCHDOG=1“, solange die
/// Meldungsverarbeitung antwortet. Bleibt sie hängen, bleibt die Meldung aus und systemd startet den Dienst neu.
/// Ohne systemd bzw. ohne Watchdog-Einstellung ohne Wirkung.
/// </summary>
public sealed class SystemdWatchdog(IServiceProvider services, HealthCheckService health, ILogger<SystemdWatchdog> logger) : BackgroundService
{
    /// <summary>Meldeabstand, wenn der Watchdog aktiv ist, sonst null.</summary>
    public TimeSpan? Interval { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // UseSystemd() registriert den Notifier nur beim Start durch systemd.
        if (services.GetService<ISystemdNotifier>() is not { IsEnabled: true } notifier
            || !long.TryParse(Environment.GetEnvironmentVariable("WATCHDOG_USEC"), out var usec) || usec <= 0) return;

        var interval = TimeSpan.FromMicroseconds(usec / 2.0);
        Interval = interval;
        logger.LogInformation("systemd-Watchdog aktiv, Meldung alle {Seconds:0} s", interval.TotalSeconds);
        var wasHealthy = true;
        using var timer = new PeriodicTimer(interval);
        do
        {
            var report = await health.CheckHealthAsync(c => c.Tags.Contains(HealthEndpoints.LiveTag), stoppingToken);
            var healthy = report.Status == HealthStatus.Healthy;
            if (healthy) notifier.Notify(new ServiceState("WATCHDOG=1"));
            else if (wasHealthy) logger.LogError("Meldungsverarbeitung gestört, Watchdog wird nicht mehr bedient – systemd startet den Dienst neu");
            wasHealthy = healthy;
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
