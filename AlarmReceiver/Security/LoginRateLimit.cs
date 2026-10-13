using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace AlarmReceiver.Security;

/// <summary>
/// Begrenzt Anmeldeversuche (POST auf <c>/login</c> und <c>/login/next</c>) je IP-Adresse. Ergänzt die Sperre je
/// Benutzername (<see cref="Core.Services.UserService"/>) und je Benutzer beim Bestätigungscode.
/// Das Aufrufen der Seiten (GET) ist nicht begrenzt.
/// </summary>
public sealed class LoginRateLimitPolicy : IRateLimiterPolicy<string>
{
    public const string Name = "Login";
    public const int PostsPerMinute = 20;

    public RateLimitPartition<string> GetPartition(HttpContext ctx) =>
        HttpMethods.IsPost(ctx.Request.Method)
            ? RateLimitPartition.GetFixedWindowLimiter(CurrentActor.Address(ctx.Connection.RemoteIpAddress) ?? "unbekannt",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = PostsPerMinute, Window = TimeSpan.FromMinutes(1) })
            : RateLimitPartition.GetNoLimiter("");

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected { get; } = async (ctx, ct) =>
    {
        var http = ctx.HttpContext;
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = "60";
        http.Response.ContentType = "text/html; charset=utf-8";
        http.RequestServices.GetRequiredService<ILogger<LoginRateLimitPolicy>>()
            .LogWarning("Zu viele Anmeldeversuche von {Ip}, Anfrage abgewiesen", http.Connection.RemoteIpAddress);
        await http.Response.WriteAsync(
            "<!DOCTYPE html><html lang=\"de\"><head><meta charset=\"utf-8\"><title>Anmeldung – AlarmReceiver</title></head><body>" +
            "<p>Zu viele Anmeldeversuche. Bitte in einer Minute <a href=\"/login\">erneut versuchen</a>.</p></body></html>", ct);
    };
}
