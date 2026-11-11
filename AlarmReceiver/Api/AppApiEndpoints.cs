using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using AlarmReceiver.AppContracts;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Security;
using AlarmReceiver.Ui;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Api;

/// <summary>
/// Authentifizierung der App-API mit Geräteschlüssel („Authorization: Bearer ara_…“). Gilt ausschließlich für /app/v1;
/// geprüft werden bei jedem Aufruf App-Funktion, Benutzerstatus und Freigabe des Benutzers.
/// </summary>
public sealed class AppDeviceAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    AppAccessService access) : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    public const string SchemeName = "AppDevice";
    public const string Role = "AppDevice";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();

        var remote = CurrentActor.Address(Context.Connection.RemoteIpAddress);
        var device = await access.AuthenticateAsync(header[7..].Trim(), remote, Context.RequestAborted);
        if (device is null)
        {
            Logger.LogWarning("App: ungültiger oder gesperrter Geräteschlüssel von {Remote}", remote);
            return AuthenticateResult.Fail("Ungültiger oder gesperrter Geräteschlüssel.");
        }

        Context.Items[typeof(AppDeviceAccess)] = device;
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, device.UserId.ToString()),
            new Claim(ClaimTypes.Name, device.UserName),
            new Claim(ClaimTypes.Role, Role),
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        await Results.Problem(title: "Nicht angemeldet",
            detail: "Die App-Verbindung ist ungültig oder wurde entfernt. Bitte die App neu verbinden.",
            statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(Context);
    }
}

/// <summary>
/// App-API (/app/v1) für die AlarmReceiver-App: nur lesender Einblick in Übersicht, Meldungen und Objekte. Erreichbar
/// ausschließlich über den eigenen HTTPS-Port der App-Funktion. Dokumentation: docs/api/app-api.md.
/// </summary>
public static class AppApiEndpoints
{
    public const string Policy = "AppApi";
    private const string RateLimit = "AppApi", PairRateLimit = "AppPair";

    /// <summary>Anfragen je Minute und IP-Adresse.</summary>
    public const int RequestsPerMinute = 300;

    /// <summary>Kopplungsversuche je Minute und IP-Adresse.</summary>
    public const int PairingsPerMinute = 10;

    public const int MaxEventsPerPage = 200;

    public static IServiceCollection AddAppApi(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, AppDeviceAuthenticationHandler>(AppDeviceAuthenticationHandler.SchemeName, null);
        services.AddAuthorizationBuilder().AddPolicy(Policy, p => p
            .AddAuthenticationSchemes(AppDeviceAuthenticationHandler.SchemeName)
            .RequireRole(AppDeviceAuthenticationHandler.Role));
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unbekannt",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = RequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy(PairRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unbekannt",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = PairingsPerMinute, Window = TimeSpan.FromMinutes(1) }));
        });
        return services;
    }

    public static void MapAppApi(this IEndpointRouteBuilder app)
    {
        var root = app.MapGroup(AppApi.BasePath).WithTags("App");

        root.MapPost("/pair", PairAsync).AllowAnonymous().RequireRateLimiting(PairRateLimit);

        var api = root.MapGroup("").RequireAuthorization(Policy).RequireRateLimiting(RateLimit);
        api.MapGet("/me", SessionAsync);
        api.MapDelete("/me", UnpairAsync);
        api.MapGet("/logo", async (BrandingService branding, CancellationToken ct) =>
        {
            var b = await branding.GetAsync(ct);
            return Results.File(b.Logo, b.LogoContentType);
        });
        api.MapGet("/dashboards", ListDashboardsAsync);
        api.MapGet("/dashboards/{id:int}", GetDashboardAsync);
        api.MapGet("/sites", ListSitesAsync);
        api.MapGet("/sites/{id:int}", GetSiteAsync);
        api.MapGet("/events", ListEventsAsync);

        api.MapGet("/push", (HttpContext ctx, PushService push) => push.GetStatusAsync(Device(ctx).DeviceId, ctx.RequestAborted));
        api.MapPut("/push", RegisterPushAsync);
        api.MapDelete("/push", async (HttpContext ctx, PushService push) =>
        {
            await push.UnregisterAsync(Device(ctx), ctx.RequestAborted);
            return Results.NoContent();
        });
        api.MapPost("/push/test", TestPushAsync);
    }

    private static AppDeviceAccess Device(HttpContext ctx) => (AppDeviceAccess)ctx.Items[typeof(AppDeviceAccess)]!;

    private static AppSession Session(AppAccessService access, AppDeviceAccess d) =>
        new(access.InstanceId, access.Settings.ServerName, d.UserName, d.DisplayName, d.DeviceId, d.DeviceName, DateTime.UtcNow);

    // ---------------------------------------------------------------- Kopplung und Sitzung

    private static async Task<IResult> PairAsync(AppPairRequest request, HttpContext ctx, AppAccessService access, ILoggerFactory logs)
    {
        var remote = CurrentActor.Address(ctx.Connection.RemoteIpAddress);
        var result = await access.PairAsync(request.Code, request.DeviceName, request.Platform, request.AppVersion, remote, ctx.RequestAborted);
        var log = logs.CreateLogger(typeof(AppApiEndpoints));
        switch (result.Error)
        {
            case AppPairingError.None:
                log.LogInformation("App „{Device}“ für {User} verbunden ({Remote})", result.Access!.DeviceName, result.Access.UserName, remote);
                return Results.Ok(new AppPairResponse(result.Token!, Session(access, result.Access)));
            case AppPairingError.TooManyDevices:
                return Results.Problem(title: "Zu viele Geräte",
                    detail: $"Mit diesem Benutzer sind bereits {AppAccessService.MaxDevicesPerUser} Geräte verbunden. Bitte zuerst eines entfernen.",
                    statusCode: StatusCodes.Status409Conflict);
            case AppPairingError.NotAllowed:
                return Results.Problem(title: "Nicht freigegeben", detail: "Die App-Funktion ist für diesen Benutzer nicht freigegeben.",
                    statusCode: StatusCodes.Status403Forbidden);
            default:
                log.LogWarning("App: ungültiger oder abgelaufener Kopplungscode von {Remote}", remote);
                return Results.Problem(title: "Ungültiger Code",
                    detail: "Der QR-Code ist ungültig, abgelaufen oder wurde bereits verwendet. Bitte unter „Mein Konto“ einen neuen anzeigen.",
                    statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static AppSession SessionAsync(HttpContext ctx, AppAccessService access) => Session(access, Device(ctx));

    private static async Task<IResult> UnpairAsync(HttpContext ctx, AppAccessService access)
    {
        var d = Device(ctx);
        await access.RemoveAsync(d.DeviceId, d.Actor, "App-Verbindung von der App aus getrennt", d.UserId, ctx.RequestAborted);
        return Results.NoContent();
    }

    // ---------------------------------------------------------------- Push-Benachrichtigungen

    private static async Task<IResult> RegisterPushAsync(AppPushRegistration registration, HttpContext ctx, PushService push)
    {
        var (status, error) = await push.RegisterAsync(Device(ctx), registration, ctx.RequestAborted);
        return status is not null
            ? Results.Ok(status)
            : Results.Problem(title: "Push nicht möglich", detail: error, statusCode: StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> TestPushAsync(HttpContext ctx, PushService push, PushSender sender)
    {
        if (await push.QueueTestAsync(Device(ctx).DeviceId, ctx.RequestAborted) is { } error)
            return Results.Problem(title: "Push nicht möglich", detail: error, statusCode: StatusCodes.Status409Conflict);
        sender.Wake();
        return Results.Accepted();
    }

    // ---------------------------------------------------------------- Übersicht und Objekte

    private static async Task<List<AppDashboardSummary>> ListDashboardsAsync(IDbContextFactory<AlarmDbContext> dbFactory, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Dashboards.AsNoTracking().OrderBy(d => d.SortOrder).ThenBy(d => d.Name)
            .Select(d => new AppDashboardSummary(d.Id, d.Name)).ToListAsync(ct);
    }

    private static async Task<IResult> GetDashboardAsync(int id, IDbContextFactory<AlarmDbContext> dbFactory, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var dashboard = await db.Dashboards.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (dashboard is null) return Results.NotFound();
        var order = await db.DashboardSites.AsNoTracking().Where(x => x.DashboardId == id)
            .OrderBy(x => x.SortOrder).Select(x => x.SiteId).ToListAsync(ct);
        var sites = await LoadSites(db).Where(s => order.Contains(s.Id)).ToListAsync(ct);
        var status = order.Select(sid => sites.FirstOrDefault(s => s.Id == sid)).OfType<Site>().Select(SiteStatus).ToList();
        return Results.Ok(new AppDashboard(dashboard.Id, dashboard.Name, dashboard.PinAbnormalSites, status));
    }

    private static async Task<List<AppSiteStatus>> ListSitesAsync(IDbContextFactory<AlarmDbContext> dbFactory, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sites = await LoadSites(db).ToListAsync(ct);
        return sites.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).Select(SiteStatus).ToList();
    }

    private static async Task<IResult> GetSiteAsync(int id, IDbContextFactory<AlarmDbContext> dbFactory, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var site = await LoadSites(db).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (site is null) return Results.NotFound();
        return Results.Ok(new AppSiteDetail(
            SiteStatus(site),
            site.Protocol == ReceiverProtocol.VdsSecurIp ? "VdS-SecurIP" : "VdS 2465-S2",
            site.DeviceInfo,
            site.Areas.OrderBy(a => a.Number).Select(a => new AppArea(a.Number, a.Name)).ToList()));
    }

    private static IQueryable<Site> LoadSites(AlarmDbContext db) =>
        db.Sites.AsNoTracking().Include(s => s.Lines).Include(s => s.Paths).Include(s => s.Areas).AsSplitQuery();

    private static AppSiteStatus SiteStatus(Site s)
    {
        var areas = s.Areas.Count > 1 ? s.Areas : null;
        return new AppSiteStatus(
            s.Id, s.Name, s.SiteNumber, string.IsNullOrWhiteSpace(s.AddressLine) ? null : s.AddressLine, s.Enabled,
            Severity(Format.SiteSeverity(s)),
            s.Paths.Where(p => p.Enabled).OrderBy(p => p.Role).Select(p => new AppPathStatus(
                p.Role == PathRole.Primary ? AppPathRole.Primary : AppPathRole.Secondary,
                p.Mode == ConnectionMode.Standing, p.IsConnected, p.IsFailed, p.FailedSinceUtc, p.LastActivityUtc,
                p.TestIntervalSeconds, p.Encrypted, Severity(Format.PathSeverity(p, s.Paths)))).ToList(),
            s.Lines.Where(l => l.Enabled).OrderBy(l => l.Number).Select(l => new AppLineStatus(
                l.Number, Format.LineType(l.Type), l.Text,
                areas is null ? null : l.AreaId is { } aid ? $"SB {areas.FirstOrDefault(a => a.Id == aid)?.Number}" : "Alle",
                l.Type == LineType.ArmState ? (l.IsActive ? AppLineState.Armed : AppLineState.Disarmed)
                    : l.IsActive ? AppLineState.Active : AppLineState.Idle,
                l.ArmViolation, Severity(Format.LineSeverity(l)), l.LastChangeUtc is not null, l.LastChangeUtc,
                l.LastTransmittedText, Format.NeedsAcknowledgement(l))).ToList(),
            Acknowledged: !Format.NeedsAttention(s));
    }

    private static AppSeverity Severity(EventSeverity s) => s switch
    {
        EventSeverity.Alarm => AppSeverity.Alarm,
        EventSeverity.ArmViolation => AppSeverity.ArmViolation,
        EventSeverity.Fault => AppSeverity.Fault,
        _ => AppSeverity.Normal,
    };

    // ---------------------------------------------------------------- Meldungen

    /// <param name="before">Nur Meldungen mit kleinerer Id (Fortsetzung, siehe <see cref="AppEventPage.NextBefore"/>).</param>
    private static async Task<IResult> ListEventsAsync(
        IDbContextFactory<AlarmDbContext> dbFactory, EventCodeCatalog eventCodes, CancellationToken ct,
        int? siteId = null, AppEventCategory category = AppEventCategory.All, DateOnly? from = null, DateOnly? to = null,
        string? text = null, bool includeTests = false, long? before = null, int take = 50)
    {
        take = Math.Clamp(take, 1, MaxEventsPerPage);
        var query = new EventQuery
        {
            SiteId = siteId,
            From = from,
            To = to,
            Category = Enum.Parse<EventCategory>(category.ToString()),
            IncludeTests = includeTests,
            Text = text,
        };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = await query.ApplyAsync(db.Events.AsNoTracking(), TimeZoneInfo.Local, ct);
        if (before is { } b) q = q.Where(e => e.Id < b);
        var events = await q.Take(take + 1).ToListAsync(ct);
        var codes = eventCodes.Current;
        var items = events.Take(take).Select(e => new AppEvent(
            e.Id, e.ReceivedUtc, e.TransmitterTimestamp, e.SiteId, e.SiteName, e.LineNumber,
            Format.Kind(e) + (e.Path is { } p ? $" ({Format.Role(p)})" : ""),
            e.MessageCode is { } mc ? codes.ForVds2465(mc)?.DisplayText : null,
            e.ConfiguredText, e.TransmittedText, e.AreaName, Severity(e.Severity), Style(e), e.Details)).ToList();
        return Results.Ok(new AppEventPage(items, events.Count > take ? items[^1].Id : null));
    }

    private static AppEventStyle Style(AlarmEvent e) => Format.EventCss(e) switch
    {
        "ev-critical" => AppEventStyle.Critical,
        "ev-fault" => AppEventStyle.Fault,
        "ev-restore" => AppEventStyle.Restore,
        "ev-info" => AppEventStyle.Info,
        "ev-warn" => AppEventStyle.Warning,
        _ => AppEventStyle.Normal,
    };
}
