using System.Text.Json;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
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

    public static IServiceCollection AddAlarmReceiverHealth(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<ProcessingHealthCheck>("verarbeitung", tags: [LiveTag])
            .AddCheck<ModulesHealthCheck>("empfang")
            .AddCheck<EmailHealthCheck>("email");
        services.AddHostedService<SystemdWatchdog>();
        return services;
    }

    /// <summary>
    /// Öffentlich für externe Überwachung: HTTP 200 bei „Healthy“/„Degraded“, 503 bei „Unhealthy“. Die Antwort enthält
    /// nur Zustände und Zähler, keine Fehlertexte oder Objektdaten.
    /// </summary>
    public static void MapAlarmReceiverHealth(this IEndpointRouteBuilder app) =>
        app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteAsync }).AllowAnonymous();

    private static Task WriteAsync(HttpContext ctx, HealthReport report)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(e => e.Key, e => new { status = e.Value.Status.ToString(), description = e.Value.Description }),
        }));
    }
}

/// <summary>Die Meldungsverarbeitung nimmt einen Arbeitsschritt an und erreicht die Datenbank.</summary>
public sealed class ProcessingHealthCheck(AlarmProcessor processor) : IHealthCheck
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try
        {
            await processor.RunAsync(w => w.Db.Settings.AnyAsync(w.Ct), cts.Token);
            return HealthCheckResult.Healthy("Meldungsverarbeitung bereit");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy($"Meldungsverarbeitung antwortet nicht innerhalb von {Timeout.TotalSeconds:0} s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Meldungsverarbeitung oder Datenbank gestört", ex);
        }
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
public sealed class EmailHealthCheck(IDbContextFactory<AlarmDbContext> dbFactory, TimeProvider time) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var smtp = await db.SmtpSettings.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
        var mails = db.Outbox.Where(o => o.Channel == NotificationChannel.Email && o.SentUtc == null);
        var since = time.GetUtcNow().UtcDateTime.AddHours(-24);

        var waiting = await mails.CountAsync(o => !o.Abandoned, ct);
        if (smtp is null || !smtp.Enabled || string.IsNullOrWhiteSpace(smtp.Host) || string.IsNullOrWhiteSpace(smtp.FromAddress))
            return waiting > 0
                ? HealthCheckResult.Degraded($"E-Mail-Versand nicht eingerichtet, {waiting} Nachricht(en) warten")
                : HealthCheckResult.Healthy("E-Mail-Versand nicht eingerichtet");

        var failing = await mails.CountAsync(o => !o.Abandoned && o.Attempts > 0, ct);
        var abandoned = await mails.CountAsync(o => o.Abandoned && o.CreatedUtc >= since, ct);
        if (failing > 0 || abandoned > 0)
            return HealthCheckResult.Degraded($"E-Mail-Versand gestört: {failing} Nachricht(en) in Wiederholung, {abandoned} in 24 h aufgegeben");
        return HealthCheckResult.Healthy(waiting > 0 ? $"{waiting} Nachricht(en) in Zustellung" : "E-Mail-Versand bereit");
    }
}
