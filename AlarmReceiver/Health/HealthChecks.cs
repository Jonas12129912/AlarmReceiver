using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading.RateLimiting;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AlarmReceiver.Health;

/// <summary>Zustandsprüfungen für <c>/health</c> und den systemd-Watchdog.</summary>
public static class HealthEndpoints
{
    /// <summary>Kennzeichnet Prüfungen, deren Ausfall einen Neustart rechtfertigt (Watchdog).</summary>
    public const string LiveTag = "live";

    /// <summary>Abfragen von <c>/health</c> je IP-Adresse und Minute (externe Überwachung fragt typisch alle 10–60 s).</summary>
    public const int RequestsPerMinute = 60;
    private const string RateLimit = "Health";

    public static IServiceCollection AddAlarmReceiverHealth(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<ProcessingHealthCheck>("verarbeitung", tags: [LiveTag])
            .AddCheck<ModulesHealthCheck>("empfang")
            .AddCheck<EmailHealthCheck>("email")
            .AddCheck<SmsHealthCheck>("sms")
            .AddCheck<PushHealthCheck>("push")
            .AddCheck<BackupHealthCheck>("sicherung");
        services.AddSingleton<ProcessingProbe>();
        services.AddRateLimiter(o => o.AddPolicy(RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unbekannt",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = RequestsPerMinute, Window = TimeSpan.FromMinutes(1) })));
        services.AddSingleton<SystemdWatchdog>();
        services.AddHostedService(sp => sp.GetRequiredService<SystemdWatchdog>());
        return services;
    }

    /// <summary>
    /// Öffentlich für externe Überwachung: HTTP 200 bei „Healthy“/„Degraded“, 503 bei „Unhealthy“. Die Antwort enthält
    /// nur Zustände und Zähler, keine Fehlertexte oder Objektdaten. Je IP-Adresse höchstens
    /// <see cref="RequestsPerMinute"/> Abfragen pro Minute (danach HTTP 429).
    /// </summary>
    public static void MapAlarmReceiverHealth(this IEndpointRouteBuilder app) =>
        app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteAsync }).AllowAnonymous().RequireRateLimiting(RateLimit);

    /// <summary>Anzeigenamen der Prüfungen (Administration → Zustand).</summary>
    public static string Title(string check) => check switch
    {
        "verarbeitung" => "Meldungsverarbeitung",
        "empfang" => "Empfang",
        "email" => "E-Mail-Versand",
        "sms" => "SMS-Versand",
        "push" => "Push-Versand (App)",
        "sicherung" => "Sicherung",
        _ => check,
    };

    /// <summary>CSS-Klasse der Lampe (grün/gelb/rot).</summary>
    public static string Lamp(HealthStatus? s) => s switch
    {
        HealthStatus.Healthy => "green",
        HealthStatus.Degraded => "yellow",
        HealthStatus.Unhealthy => "red",
        _ => "",
    };

    public static string StatusText(HealthStatus s) => s switch
    {
        HealthStatus.Healthy => "in Ordnung",
        HealthStatus.Degraded => "eingeschränkt",
        _ => "gestört",
    };

    // Umlaute unverändert ausgeben (Standard wäre ö usw.)
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    private static Task WriteAsync(HttpContext ctx, HealthReport report)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(e => e.Key, e => new { status = e.Value.Status.ToString(), description = e.Value.Description }),
        }, Json));
    }
}

/// <summary>Die Meldungsverarbeitung nimmt einen Arbeitsschritt an und erreicht die Datenbank.</summary>
public sealed class ProcessingHealthCheck(ProcessingProbe probe) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) => probe.CheckAsync(ct);
}

/// <summary>
/// Probelauf durch die Warteschlange der Meldungsverarbeitung. Das Ergebnis gilt einige Sekunden, und es läuft höchstens
/// ein Probelauf gleichzeitig: Häufige Abfragen von <c>/health</c> stellen so keine Arbeitsschritte in großer Zahl ein.
/// </summary>
public sealed class ProcessingProbe(AlarmProcessor processor, TimeProvider time)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private Task<HealthCheckResult>? _running;
    private HealthCheckResult _last;
    private DateTimeOffset _lastAt = DateTimeOffset.MinValue;

    public Task<HealthCheckResult> CheckAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (time.GetUtcNow() - _lastAt < CacheDuration) return Task.FromResult(_last);
            _running ??= RunAsync();
            // Der Abbruch einer Anfrage beendet nur das Warten, nicht den gemeinsamen Probelauf
            return _running.WaitAsync(ct);
        }
    }

    private async Task<HealthCheckResult> RunAsync()
    {
        // nicht synchron innerhalb der Sperre weiterlaufen
        await Task.Yield();
        HealthCheckResult result;
        using var cts = new CancellationTokenSource(Timeout);
        try
        {
            await processor.RunAsync(w => w.Db.Settings.AnyAsync(w.Ct), cts.Token);
            result = HealthCheckResult.Healthy("Meldungsverarbeitung bereit");
        }
        catch (OperationCanceledException)
        {
            result = HealthCheckResult.Unhealthy($"Meldungsverarbeitung antwortet nicht innerhalb von {Timeout.TotalSeconds:0} s");
        }
        catch (Exception ex)
        {
            result = HealthCheckResult.Unhealthy("Meldungsverarbeitung oder Datenbank gestört", ex);
        }
        lock (_gate)
        {
            _last = result;
            _lastAt = time.GetUtcNow();
            _running = null;
        }
        return result;
    }
}

/// <summary>Alle Empfangsmodule lauschen auf ihren Ports.</summary>
public sealed class ModulesHealthCheck(ModuleManager modules) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var faulted = modules.Modules.Count(m => m.State == ModuleState.Faulted);
        var notRunning = modules.Modules.Count(m => m.State != ModuleState.Running);
        return Task.FromResult(
            faulted > 0 ? HealthCheckResult.Unhealthy($"{faulted} Empfangsmodul(e) gestört")
            : notRunning > 0 ? HealthCheckResult.Degraded($"{notRunning} Empfangsmodul(e) nicht gestartet")
            : HealthCheckResult.Healthy($"{modules.Modules.Count} Empfangsmodul(e) aktiv"));
    }
}

/// <summary>E-Mail-Benachrichtigungen gehen hinaus: keine aufgegebenen oder wiederholt fehlschlagenden Nachrichten.</summary>
public sealed class EmailHealthCheck(EmailSender email) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var s = await email.GetStatusAsync(ct);
        if (s.NotConfiguredButWaiting) return HealthCheckResult.Degraded($"E-Mail-Versand nicht eingerichtet, {s.Waiting} Nachricht(en) warten");
        if (!s.Configured) return HealthCheckResult.Healthy("E-Mail-Versand nicht eingerichtet");
        if (s.HasProblem)
            return HealthCheckResult.Degraded($"E-Mail-Versand gestört: {s.Retrying} Nachricht(en) in Wiederholung, {s.AbandonedLast24h} in 24 h aufgegeben");
        return HealthCheckResult.Healthy(s.Waiting > 0 ? $"{s.Waiting} Nachricht(en) in Zustellung" : "E-Mail-Versand bereit");
    }
}

/// <summary>SMS-Benachrichtigungen gehen hinaus: keine aufgegebenen oder wiederholt fehlschlagenden Nachrichten.</summary>
public sealed class SmsHealthCheck(SmsSender sms) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var s = await sms.GetStatusAsync(ct);
        if (s.NotConfiguredButWaiting) return HealthCheckResult.Degraded($"SMS-Versand nicht eingerichtet, {s.Waiting} Nachricht(en) warten");
        if (!s.Configured) return HealthCheckResult.Healthy("SMS-Versand nicht eingerichtet");
        if (s.HasProblem)
            return HealthCheckResult.Degraded($"SMS-Versand gestört: {s.Retrying} Nachricht(en) in Wiederholung, {s.AbandonedLast24h} in 24 h aufgegeben");
        return HealthCheckResult.Healthy(s.Waiting > 0 ? $"{s.Waiting} Nachricht(en) in Zustellung" : "SMS-Versand bereit");
    }
}

/// <summary>Push-Benachrichtigungen gehen hinaus: keine aufgegebenen oder wiederholt fehlschlagenden Nachrichten.</summary>
public sealed class PushHealthCheck(PushSender push) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var s = await push.GetStatusAsync(ct);
        if (!s.Configured) return HealthCheckResult.Healthy("Push-Versand nicht eingerichtet");
        if (s.HasProblem)
            return HealthCheckResult.Degraded($"Push-Versand gestört: {s.Retrying} Nachricht(en) in Wiederholung, {s.AbandonedLast24h} in 24 h aufgegeben");
        return HealthCheckResult.Healthy(s.Waiting > 0 ? $"{s.Waiting} Nachricht(en) in Zustellung" : "Push-Versand bereit");
    }
}

/// <summary>Die tägliche Sicherung läuft: letzte Sicherung erfolgreich und höchstens 26 Stunden alt.</summary>
public sealed class BackupHealthCheck(DatabaseBackupService backup, TimeProvider time) : IHealthCheck
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(26);

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var s = backup.GetStatus();
        var now = time.GetUtcNow().UtcDateTime;
        return Task.FromResult(
            !s.Enabled ? HealthCheckResult.Healthy("Sicherung abgeschaltet")
            : s.LastError is not null ? HealthCheckResult.Degraded("Letzte Sicherung fehlgeschlagen")
            : s.LastBackupUtc is null
                ? now - s.StartedUtc < TimeSpan.FromHours(1)
                    ? HealthCheckResult.Healthy("Noch keine Sicherung, folgt in Kürze")
                    : HealthCheckResult.Degraded("Keine Sicherung vorhanden")
            : now - s.LastBackupUtc > MaxAge
                ? HealthCheckResult.Degraded($"Letzte Sicherung vor {(now - s.LastBackupUtc.Value).TotalHours:0} h")
                : HealthCheckResult.Healthy($"Letzte Sicherung {s.LastBackupUtc.Value.ToLocalTime():dd.MM.yyyy HH:mm}"));
    }
}
