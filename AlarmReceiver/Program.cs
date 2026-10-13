using AlarmReceiver.Api;
using AlarmReceiver.Components;
using AlarmReceiver.Core;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Health;
using AlarmReceiver.Modules.Vds2465;
using AlarmReceiver.Security;
using AlarmReceiver.Ui;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var culture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;

var builder = WebApplication.CreateBuilder(args);

// Jeweils ohne Wirkung, wenn die App nicht als Windows-Dienst bzw. systemd-Unit läuft.
builder.Host.UseWindowsService(o => o.ServiceName = "AlarmReceiver");
builder.Host.UseSystemd();

var dataDir = builder.Configuration["AlarmReceiver:DataDirectory"];
if (string.IsNullOrWhiteSpace(dataDir))
    dataDir = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AlarmReceiver")
        : "/var/lib/alarmreceiver";
dataDir = Path.GetFullPath(dataDir, builder.Environment.ContentRootPath);
Directory.CreateDirectory(dataDir);
// Unter Linux schützen StateDirectoryMode/UMask der Unit bzw. KeyRingProtection das Verzeichnis.
var dataDirAclProblem = OperatingSystem.IsWindows() ? DataDirectoryAcl.Restrict(dataDir) : null;

// HTTPS: ohne eigenes Standardzertifikat (Kestrel:Certificates:Default) das selbstsignierte Erstzertifikat verwenden;
// ein Zertifikat direkt am Endpunkt hat ohnehin Vorrang.
if (!builder.Configuration.GetSection("Kestrel:Certificates:Default").Exists())
{
    var selfSigned = new Lazy<System.Security.Cryptography.X509Certificates.X509Certificate2>(() => HttpsCertificate.LoadOrCreate(dataDir));
    builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate ??= selfSigned.Value));
    builder.Services.AddSingleton(new AppServerCertificate(() => selfSigned.Value));
}
else
{
    builder.Services.AddSingleton(new AppServerCertificate(null));
}
var connectionString = builder.Configuration.GetConnectionString("AlarmDb")
    ?? $"Data Source={Path.Combine(dataDir, "alarmreceiver.db")};Cache=Shared;Default Timeout=30";

// eigener HTTPS-Port der App-API (Administration → App), festgelegt beim Start
var appPort = AppPort.Configure(builder, connectionString);

var keyDir = new DirectoryInfo(Path.Combine(dataDir, "keys"));
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("AlarmReceiver")
    .PersistKeysToFileSystem(keyDir);
if (OperatingSystem.IsWindows())
    dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
else
    KeyRingProtection.Configure(dataProtection, keyDir, builder.Configuration);
builder.Services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();

builder.Services.AddAlarmReceiverCore(connectionString, dataDir);

var backup = builder.Configuration.GetSection("AlarmReceiver:Backup").Get<BackupOptions>() ?? new BackupOptions();
backup.DataDirectory = dataDir;
if (!string.IsNullOrWhiteSpace(backup.Directory))
{
    backup.Directory = Path.GetFullPath(backup.Directory, builder.Environment.ContentRootPath);
    Directory.CreateDirectory(backup.Directory);
    // eigener Zielordner enthält den Schlüsselring: dieselben Rechte wie das Datenverzeichnis
    if (OperatingSystem.IsWindows()) dataDirAclProblem ??= DataDirectoryAcl.Restrict(backup.Directory);
}
builder.Services.AddSingleton(backup);
builder.Services.AddSingleton<DatabaseBackupService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DatabaseBackupService>());
builder.Services.AddVds2465Module(builder.Configuration);
builder.Services.AddAlarmReceiverHealth();

// Protokoll (Audit-Log): Handelnder je Blazor-Verbindung, Aufbewahrung, tägliche Bereinigung
builder.Services.AddScoped<CurrentActor>();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, CurrentActorCircuitHandler>();
builder.Services.AddSingleton(builder.Configuration.GetSection("AlarmReceiver:Audit").Get<AuditOptions>() ?? new AuditOptions());
builder.Services.AddSingleton<AuditLog>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AuditLog>());
Audit.FormatValue = CurrentActor.FormatValue;

// Ohne AlarmReceiver:AllowHttp nur HTTPS (HTTP nur für /health, sonst Umleitung), Cookies nur über HTTPS
var cookieSecure = HttpsOnly.CookiePolicy(builder.Configuration);
builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = cookieSecure);
builder.Services.Configure<CookiePolicyOptions>(o => o.Secure = cookieSecure);

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/login";
        o.AccessDeniedPath = "/access-denied";
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        o.Cookie.Name = "AlarmReceiver.Auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.Cookie.SecurePolicy = cookieSecure;
        o.Events.OnValidatePrincipal = UserPrincipal.ValidateAsync;
    })
    .AddCookie(LoginFlow.Scheme, o =>
    {
        // Zwischenstand der mehrstufigen Anmeldung (Code, Passwortwechsel, 2FA-Einrichtung)
        o.LoginPath = "/login";
        o.ExpireTimeSpan = LoginFlow.StepTimeout;
        o.SlidingExpiration = false;
        o.Cookie.Name = "AlarmReceiver.LoginStep";
        o.Cookie.Path = "/login";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.Cookie.SecurePolicy = cookieSecure;
    });
builder.Services.AddAuthorization();
builder.Services.AddPortalApi();
builder.Services.AddAppApi();
// Anmeldeversuche je IP-Adresse begrenzen (Seiten /login und /login/next)
builder.Services.AddRateLimiter(o => o.AddPolicy<string, LoginRateLimitPolicy>(LoginRateLimitPolicy.Name));
builder.Services.AddCascadingAuthenticationState();
// offene Blazor-Verbindungen prüfen die Anmeldung minütlich gegen die Datenbank (gesperrt, Rolle/Passwort geändert)
builder.Services.AddScoped<AuthenticationStateProvider, CircuitAuthenticationStateProvider>();
builder.Services.AddHttpContextAccessor();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// Datenbankinitialisierung erst nach der Anmeldung beim Dienststeuerungs-Manager bzw. systemd, aber vor allen
// Hintergrunddiensten und dem Webserver (siehe StartupInitialization); als letzte Registrierung
var startup = new StartupInitialization();
builder.Services.AddStartupInitialization(startup);

var app = builder.Build();

if (dataDirAclProblem is not null) app.Logger.LogWarning("{Problem}", dataDirAclProblem);

startup.Work = async () =>
{
    await DatabaseInitializer.InitializeAsync(
        app.Services.GetRequiredService<IDbContextFactory<AlarmDbContext>>(),
        app.Services.GetRequiredService<UserService>(),
        app.Configuration["AlarmReceiver:InitialAdminPassword"] ?? "admin",
        app.Logger,
        Path.Combine(dataDir, "backups"));
    if (app.Configuration.GetValue<bool>("AlarmReceiver:SeedDemoData"))
        await DatabaseInitializer.SeedDemoAsync(app.Services.GetRequiredService<IDbContextFactory<AlarmDbContext>>());

    await AppPort.StartAsync(app, appPort);
};

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
}

app.UseAppPort(appPort);
app.UseHttpsOnly();
app.UseCookiePolicy();

// vor der Anmeldung, damit auch Versuche mit ungültigem Schlüssel begrenzt werden
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapPost("/account/logout", async (HttpContext ctx, IAntiforgery antiforgery, AuditLog audit) =>
{
    await antiforgery.ValidateRequestAsync(ctx);
    await audit.WriteAsync(CurrentActor.From(ctx), "Anmeldung", "Abgemeldet");
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
});

app.MapPortalApi();
app.MapAppApi();
app.MapAlarmReceiverHealth();
// Logo (Administration → Darstellung); öffentlich für die Anmeldeseite, Versionsparameter ?v= für den Browser-Cache
app.MapGet("/branding/logo", async (BrandingService branding, HttpContext ctx) =>
{
    var b = await branding.GetAsync(ctx.RequestAborted);
    ctx.Response.Headers.CacheControl = ctx.Request.Query.ContainsKey("v") ? "public, max-age=31536000, immutable" : "no-cache";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(b.Logo, b.LogoContentType);
}).AllowAnonymous();
app.MapGet("/api/events.csv", EventExport.ExportCsvAsync).RequireAuthorization();
app.MapGet("/api/events.xlsx", EventExport.ExportXlsxAsync).RequireAuthorization();
app.MapGet("/api/events.pdf", EventExport.ExportPdfAsync).RequireAuthorization();
app.MapGet("/api/events.json", EventExport.ExportJsonAsync).RequireAuthorization();
app.MapGet("/api/audit.csv", AuditExport.ExportCsvAsync).RequireAuthorization(p => p.RequireRole(Roles.Administrator));
app.MapGet("/api/audit.xlsx", AuditExport.ExportXlsxAsync).RequireAuthorization(p => p.RequireRole(Roles.Administrator));
app.MapGet("/api/audit.pdf", AuditExport.ExportPdfAsync).RequireAuthorization(p => p.RequireRole(Roles.Administrator));
app.MapGet("/api/audit.json", AuditExport.ExportJsonAsync).RequireAuthorization(p => p.RequireRole(Roles.Administrator));
// Sofort-Sicherung erstellen und herunterladen (Administration → Zustand): vollständiger Datenexport inkl. Schlüsselring,
// daher nur Administratoren, nur per HTTPS, mit Antiforgery-Prüfung und protokolliert.
app.MapPost("/admin/backup/download", async (HttpContext ctx, IAntiforgery antiforgery, DatabaseBackupService backup, AuditLog audit, ILogger<DatabaseBackupService> logger) =>
{
    if (!await antiforgery.IsRequestValidAsync(ctx)) return Results.BadRequest("Ungültige Anfrage, bitte die Seite neu laden.");
    if (!ctx.Request.IsHttps) return Results.BadRequest("Die Sicherung kann nur über HTTPS heruntergeladen werden.");
    var file = await backup.CreateAsync(ctx.RequestAborted);
    logger.LogWarning("Sicherung {File} von {User} ({Remote}) heruntergeladen",
        Path.GetFileName(file), ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress);
    await audit.WriteAsync(CurrentActor.From(ctx), "Sicherung", $"Sicherung {Path.GetFileName(file)} erstellt und heruntergeladen");
    return Results.File(file, "application/zip", Path.GetFileName(file));
}).RequireAuthorization(p => p.RequireRole(Roles.Administrator));
app.MapGet("/api/traces/{name}", (string name, TelegramTrace trace) =>
{
    // nur Dateien des Mitschnittverzeichnisses, keine Pfadangaben
    var file = trace.Files().FirstOrDefault(f => f.Name == name);
    return file is null
        ? Results.NotFound()
        : Results.Stream(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), "text/plain; charset=utf-8", file.Name);
}).RequireAuthorization(p => p.RequireRole(Roles.Administrator));

app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

try
{
    app.Run();
}
catch (Exception) when (startup.Failed)
{
    // bereits protokolliert (StartupInitialization)
    return 1;
}
return 0;
