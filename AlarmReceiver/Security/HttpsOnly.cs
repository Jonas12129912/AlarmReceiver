using Microsoft.AspNetCore.Http.Extensions;

namespace AlarmReceiver.Security;

/// <summary>
/// Weboberfläche nur über HTTPS: Der HTTP-Endpunkt beantwortet nur <c>/health</c> und leitet alles andere auf den
/// HTTPS-Endpunkt (Kestrel:Endpoints) um; Cookies werden nur über HTTPS gesendet. <c>AlarmReceiver:AllowHttp = true</c>
/// stellt den Betrieb über HTTP wieder her (z. B. hinter einem Reverse Proxy mit TLS). Ist die Auswertung von
/// X-Forwarded-Proto eingeschaltet (ASPNETCORE_FORWARDEDHEADERS_ENABLED), gilt eine dort als HTTPS gemeldete Anfrage als HTTPS.
/// </summary>
public static class HttpsOnly
{
    public const string AllowHttpKey = "AlarmReceiver:AllowHttp";
    public const string HealthPath = "/health";

    public static bool AllowHttp(IConfiguration config) => config.GetValue<bool>(AllowHttpKey);

    /// <summary>Port des ersten HTTPS-Endpunkts aus Kestrel:Endpoints, null ohne HTTPS-Endpunkt.</summary>
    public static int? HttpsPort(IConfiguration config) =>
        config.GetSection("Kestrel:Endpoints").GetChildren()
            .Select(e => e["Url"]?.Replace("://*", "://localhost").Replace("://+", "://localhost"))
            .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.Port : (int?)null)
            .FirstOrDefault(p => p is > 0);

    /// <summary>Ziel der Umleitung einer HTTP-Anfrage auf den HTTPS-Port (gleicher Host, Pfad und Query).</summary>
    public static string RedirectUrl(HttpRequest request, int httpsPort) =>
        UriHelper.BuildAbsolute(Uri.UriSchemeHttps,
            httpsPort == 443 ? new HostString(request.Host.Host) : new HostString(request.Host.Host, httpsPort),
            request.PathBase, request.Path, request.QueryString);

    /// <summary>Cookies (Anmeldung, Antiforgery) nur über HTTPS, solange HTTP nicht ausdrücklich erlaubt ist.</summary>
    public static CookieSecurePolicy CookiePolicy(IConfiguration config) =>
        AllowHttp(config) ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

    public static void UseHttpsOnly(this WebApplication app)
    {
        if (AllowHttp(app.Configuration)) return;
        var port = HttpsPort(app.Configuration);
        if (port is null)
            app.Logger.LogWarning("Kein HTTPS-Endpunkt in Kestrel:Endpoints: über HTTP ist nur {Health} erreichbar. " +
                                  "Für den Betrieb über HTTP (z. B. hinter einem Reverse Proxy) {Key} = true setzen.", HealthPath, AllowHttpKey);

        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.IsHttps || ctx.Request.Path.StartsWithSegments(HealthPath))
            {
                await next(ctx);
                return;
            }
            if (port is not { } p)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync($"Die Weboberfläche ist nur über HTTPS erreichbar ({AllowHttpKey}).");
                return;
            }
            // GET/HEAD vorübergehend (307), sonst 308: Methode und Inhalt bleiben erhalten
            ctx.Response.StatusCode = HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)
                ? StatusCodes.Status307TemporaryRedirect
                : StatusCodes.Status308PermanentRedirect;
            ctx.Response.Headers.Location = RedirectUrl(ctx.Request, p);
        });
    }
}
