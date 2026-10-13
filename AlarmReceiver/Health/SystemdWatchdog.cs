using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting.Systemd;

namespace AlarmReceiver.Health;

/// <summary>
/// systemd-Watchdog (<c>WatchdogSec=</c> in der Unit): meldet alle <see cref="Divisor"/>-tel Watchdog-Intervall
/// „WATCHDOG=1“, solange die Meldungsverarbeitung antwortet. Erst nach <see cref="FailuresBeforeStop"/> gestörten
/// Prüfungen in Folge bleibt die Meldung aus und systemd startet den Dienst neu – ein einzelner Ausreißer trennt so nicht
/// alle stehenden Verbindungen. Hängt der Prozess (auch die Prüfung selbst), bleibt die Meldung ebenfalls aus.
/// Ohne systemd bzw. ohne Watchdog-Einstellung ohne Wirkung.
/// </summary>
public sealed class SystemdWatchdog(IServiceProvider services, HealthCheckService health, ILogger<SystemdWatchdog> logger) : BackgroundService
{
    /// <summary>Meldungen je Watchdog-Intervall: Raum für eine langsame Prüfung und einen einzelnen Fehlschlag.</summary>
    public const int Divisor = 3;

    /// <summary>So viele gestörte Prüfungen in Folge, bevor der Watchdog nicht mehr bedient wird.</summary>
    public const int FailuresBeforeStop = 2;

    /// <summary>Meldeabstand, wenn der Watchdog aktiv ist, sonst null.</summary>
    public TimeSpan? Interval { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // UseSystemd() registriert den Notifier nur beim Start durch systemd; WATCHDOG_USEC setzt systemd bei WatchdogSec=.
        if (services.GetService<ISystemdNotifier>() is not { IsEnabled: true } notifier
            || !long.TryParse(Environment.GetEnvironmentVariable("WATCHDOG_USEC"), out var usec) || usec <= 0) return;

        var interval = TimeSpan.FromMicroseconds(usec / (double)Divisor);
        Interval = interval;
        logger.LogInformation("systemd-Watchdog aktiv, Meldung alle {Seconds:0} s", interval.TotalSeconds);
        var failures = 0;
        using var timer = new PeriodicTimer(interval);
        do
        {
            var report = await health.CheckHealthAsync(c => c.Tags.Contains(HealthEndpoints.LiveTag), stoppingToken);
            if (report.Status == HealthStatus.Healthy)
            {
                if (failures >= FailuresBeforeStop) logger.LogInformation("Meldungsverarbeitung antwortet wieder, Watchdog wird wieder bedient");
                failures = 0;
                notifier.Notify(new ServiceState("WATCHDOG=1"));
                continue;
            }
            failures++;
            if (failures < FailuresBeforeStop)
            {
                logger.LogWarning("Meldungsverarbeitung gestört, Watchdog wird vorerst weiter bedient");
                notifier.Notify(new ServiceState("WATCHDOG=1"));
            }
            else if (failures == FailuresBeforeStop)
            {
                logger.LogError("Meldungsverarbeitung weiterhin gestört, Watchdog wird nicht mehr bedient – systemd startet den Dienst neu");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
