using System.Threading.RateLimiting;
using AlarmReceiver.Core.Portal;
using AlarmReceiver.Core.Services;
using Microsoft.AspNetCore.Authorization;

namespace AlarmReceiver.Api;

/// <summary>
/// REST-API für das Kundenportal (/api/v1): Ansprechpartner, Benachrichtigungen, Pausen, Wochenplan und
/// Kalenderänderungen. Dokumentation: docs/api/kundenportal-api.md, OpenAPI unter /api/v1/openapi.json.
/// </summary>
public static class PortalApi
{
    public const string Policy = "PortalApi";
    private const string RateLimit = "PortalApi";

    /// <summary>Anfragen je Minute und IP-Adresse; gilt auch für Anfragen mit ungültigem Schlüssel.</summary>
    public const int RequestsPerMinute = 300;

    public static IServiceCollection AddPortalApi(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
        services.AddAuthorizationBuilder().AddPolicy(Policy, p => p
            .AddAuthenticationSchemes(ApiKeyAuthenticationHandler.SchemeName)
            .RequireRole(ApiKeyAuthenticationHandler.Role));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (ctx, _) =>
            {
                ctx.HttpContext.Response.Headers.RetryAfter = "60";
                return ValueTask.CompletedTask;
            };
            o.AddPolicy(RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unbekannt",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = RequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));
        });
        services.AddOpenApi("v1", o =>
        {
            o.ShouldInclude = d => d.RelativePath?.StartsWith("api/v1/", StringComparison.Ordinal) == true;
            o.AddDocumentTransformer((doc, _, _) =>
            {
                doc.Info.Title = "AlarmReceiver – Kundenportal-API";
                doc.Info.Description = "Ansprechpartner, Benachrichtigungen, Pausen, Wochenplan und Kalenderänderungen. Authentifizierung: Authorization: Bearer <API-Schlüssel>.";
                return Task.CompletedTask;
            });
        });
        return services;
    }

    public static void MapPortalApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/v1")
            .RequireAuthorization(Policy)
            .RequireRateLimiting(RateLimit)
            .WithTags("Kundenportal")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapOpenApi("/api/{documentName}/openapi.json").RequireAuthorization(Policy);

        // Objekte
        api.MapGet("/sites", (HttpContext ctx, PortalService portal, CancellationToken ct) => portal.ListSitesAsync(Access(ctx), ct))
            .WithSummary("Freigegebene Objekte");
        api.MapGet("/sites/{siteId:int}", async (int siteId, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.GetSiteAsync(Access(ctx), siteId, ct)))
            .WithSummary("Objekt mit Sicherungsbereichen").Produces<PortalSite>().ProducesProblem(404);
        api.MapGet("/sites/{siteId:int}/notification-targets", async (int siteId, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.GetTargetsAsync(Access(ctx), siteId, ct)))
            .WithSummary("Ereignisse, für die Benachrichtigungen eingerichtet werden können").Produces<IReadOnlyList<PortalTarget>>().ProducesProblem(404);

        // Ansprechpartner
        var contacts = api.MapGroup("/sites/{siteId:int}/contacts");
        contacts.MapGet("", async (int siteId, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.ListContactsAsync(Access(ctx), siteId, ct)))
            .WithSummary("Ansprechpartner des Objekts").Produces<IReadOnlyList<PortalContact>>().ProducesProblem(404);
        contacts.MapGet("/{contactId:int}", async (int siteId, int contactId, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.GetContactAsync(Access(ctx), siteId, contactId, ct)))
            .WithSummary("Ansprechpartner").Produces<PortalContact>().ProducesProblem(404);
        contacts.MapPost("", async (int siteId, PortalContactInput input, HttpContext ctx, PortalService portal, CancellationToken ct) =>
            {
                var r = await portal.CreateContactAsync(Access(ctx), siteId, input, ct);
                return r.Value is { } c ? Results.Created($"/api/v1/sites/{siteId}/contacts/{c.Id}", c) : Http(r);
            })
            .WithSummary("Ansprechpartner anlegen").Produces<PortalContact>(201).ProducesProblem(400).ProducesProblem(404);
        contacts.MapPut("/{contactId:int}", async (int siteId, int contactId, PortalContactInput input, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.UpdateContactAsync(Access(ctx), siteId, contactId, input, ct)))
            .WithSummary("Ansprechpartner ändern (vollständig; notifications = null lässt die Benachrichtigungen unverändert)")
            .Produces<PortalContact>().ProducesProblem(400).ProducesProblem(404);
        contacts.MapDelete("/{contactId:int}", async (int siteId, int contactId, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                await portal.DeleteContactAsync(Access(ctx), siteId, contactId, ct) ? Results.NoContent() : NotFound())
            .WithSummary("Ansprechpartner löschen").Produces(204).ProducesProblem(404);
        contacts.MapPut("/{contactId:int}/pause", async (int siteId, int contactId, PortalPauseInput? input, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.SetPauseAsync(Access(ctx), siteId, contactId, true, input?.Until, ct)))
            .WithSummary("Ansprechpartner pausieren (until = letzter Tag der Pause, leer = bis zur Aufhebung)")
            .Produces<PortalContact>().ProducesProblem(400).ProducesProblem(404);
        contacts.MapDelete("/{contactId:int}/pause", async (int siteId, int contactId, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.SetPauseAsync(Access(ctx), siteId, contactId, false, null, ct)))
            .WithSummary("Pause aufheben").Produces<PortalContact>().ProducesProblem(404);

        // Wochenplan und Kalenderänderungen je Sicherungsbereich
        var area = api.MapGroup("/sites/{siteId:int}/areas/{areaNumber:int}");
        area.MapGet("/schedule", async (int siteId, int areaNumber, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.GetScheduleAsync(Access(ctx), siteId, areaNumber, ct)))
            .WithSummary("Wochenplan (Zeitfenster) des Sicherungsbereichs").Produces<PortalSchedule>().ProducesProblem(404);
        area.MapPut("/schedule", async (int siteId, int areaNumber, PortalSchedule input, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.SetScheduleAsync(Access(ctx), siteId, areaNumber, input, ct)))
            .WithSummary("Wochenplan ersetzen").Produces<PortalSchedule>().ProducesProblem(400).ProducesProblem(404);
        area.MapGet("/overrides", async (int siteId, int areaNumber, bool? includePast, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                Http(await portal.ListOverridesAsync(Access(ctx), siteId, areaNumber, includePast ?? false, ct)))
            .WithSummary("Kalenderänderungen (Ausnahmen), standardmäßig nur aktuelle und künftige")
            .Produces<IReadOnlyList<PortalOverride>>().ProducesProblem(404);
        area.MapPost("/overrides", async (int siteId, int areaNumber, PortalOverrideInput input, HttpContext ctx, PortalService portal, CancellationToken ct) =>
            {
                var r = await portal.AddOverrideAsync(Access(ctx), siteId, areaNumber, input, ct);
                return r.Value is { } o ? Results.Created($"/api/v1/sites/{siteId}/areas/{areaNumber}/overrides/{o.Id}", o) : Http(r);
            })
            .WithSummary("Kalenderänderung anlegen").Produces<PortalOverride>(201).ProducesProblem(400).ProducesProblem(404);
        area.MapDelete("/overrides/{overrideId:int}", async (int siteId, int areaNumber, int overrideId, HttpContext ctx, PortalService portal, CancellationToken ct) =>
                await portal.DeleteOverrideAsync(Access(ctx), siteId, areaNumber, overrideId, ct) ? Results.NoContent() : NotFound())
            .WithSummary("Kalenderänderung löschen").Produces(204).ProducesProblem(404);
    }

    private static ApiAccess Access(HttpContext ctx) =>
        ctx.Items[typeof(ApiAccess)] as ApiAccess ?? throw new InvalidOperationException("API-Zugang fehlt.");

    private static IResult NotFound() =>
        Results.Problem(title: "Nicht gefunden", detail: "Objekt, Sicherungsbereich oder Eintrag existiert nicht oder ist für diesen Zugang nicht freigegeben.",
            statusCode: StatusCodes.Status404NotFound);

    private static IResult Http<T>(PortalResult<T> r) =>
        r.NotFound ? NotFound()
        : r.Error is { } e ? Results.Problem(title: "Ungültige Eingabe", detail: e, statusCode: StatusCodes.Status400BadRequest)
        : Results.Ok(r.Value);
}
