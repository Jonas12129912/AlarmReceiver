using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AlarmReceiver.AppContracts;
using AlarmReceiver.Core.Services;
using Microsoft.AspNetCore.HttpOverrides;

namespace AlarmReceiver.Api;

/// <summary>Zertifikat des App-Ports für das Anheften in der App; null, wenn ein eigenes Standardzertifikat konfiguriert ist.</summary>
public sealed class AppServerCertificate(Func<X509Certificate2>? certificate)
{
    /// <summary>SHA-256 des öffentlichen Schlüssels (SubjectPublicKeyInfo), Base64 – bleibt bei Zertifikatserneuerung mit demselben Schlüssel gleich.</summary>
    public string? Pin => certificate is null ? null
        : Convert.ToBase64String(SHA256.HashData(certificate().PublicKey.ExportSubjectPublicKeyInfo()));
}

/// <summary>Beim Start festgelegter Zustand des App-Ports.</summary>
/// <param name="Port">geöffneter Port, null = App-API aus</param>
/// <param name="Problem">Grund, warum der eingestellte Port nicht geöffnet wurde</param>
public sealed record AppPortStartup(AppAccessSettings Settings, int? Port, string? Problem);

/// <summary>Eigener HTTPS-Port der App-API: Öffnen beim Start, Reverse Proxy, Trennung von der Weboberfläche.</summary>
public static class AppPort
{
    /// <summary>
    /// Liest die Einstellungen vor dem Aufbau des Webservers und bindet ggf. den Port. Ein belegter Port schaltet nur die
    /// App-Funktion ab, damit der Dienst (und der Alarmempfang) trotzdem startet.
    /// </summary>
    public static AppPortStartup Configure(WebApplicationBuilder builder, string connectionString)
    {
        var settings = AppAccessService.ReadAtStartup(connectionString);
        int? port = null;
        string? problem = null;
        if (settings.Enabled)
        {
            if (IsFree(settings.Port)) port = settings.Port;
            else problem = $"App-API: Port {settings.Port} ist belegt; die App-Funktion bleibt bis zum nächsten Start aus.";
        }
        if (port is { } p) builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(p, l => l.UseHttps()));
        return new AppPortStartup(settings, port, problem);
    }

    /// <summary>Nach der Datenbankinitialisierung: Einstellungen in den Dienst laden und den Startzustand vermerken.</summary>
    public static async Task StartAsync(WebApplication app, AppPortStartup startup)
    {
        var access = app.Services.GetRequiredService<AppAccessService>();
        await access.LoadAsync();
        access.MarkStarted(startup.Port, startup.Port is null ? null : startup.Settings.TrustedProxies);
        if (startup.Problem is not null) app.Logger.LogError("{Problem}", startup.Problem);
        if (startup.Port is { } port) app.Logger.LogInformation("App-API auf HTTPS-Port {Port}", port);
    }

    /// <summary>
    /// X-Forwarded-For/-Proto nur auf dem App-Port und nur von den eingetragenen Reverse Proxys übernehmen; die App-API
    /// ist nur über diesen Port erreichbar, und dort ist nichts anderes erreichbar.
    /// </summary>
    public static void UseAppPort(this WebApplication app, AppPortStartup startup)
    {
        var port = startup.Port;
        var proxies = startup.Settings.ProxyAddresses();
        // Ohne eingetragenen Proxy wird X-Forwarded-For gar nicht ausgewertet: Sind die Listen bekannter Proxys leer,
        // vertraut die Middleware jedem Absender.
        if (port is { } p && proxies.Count > 0)
        {
            var forwarded = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardLimit = 1,
            };
            // Standardeinträge (Loopback) entfernen, es gelten nur die eingetragenen Adressen
            forwarded.KnownIPNetworks.Clear();
#pragma warning disable ASPDEPR005 // KnownNetworks: veraltet, wird aber noch ausgewertet
            forwarded.KnownNetworks.Clear();
#pragma warning restore ASPDEPR005
            forwarded.KnownProxies.Clear();
            foreach (var ip in proxies)
            {
                forwarded.KnownProxies.Add(ip);
                if (ip.AddressFamily == AddressFamily.InterNetwork) forwarded.KnownProxies.Add(ip.MapToIPv6());
            }
            app.UseWhen(ctx => ctx.Connection.LocalPort == p, b => b.UseForwardedHeaders(forwarded));
        }

        app.Use(async (ctx, next) =>
        {
            var onAppPort = port is { } ap && ctx.Connection.LocalPort == ap;
            if (onAppPort != ctx.Request.Path.StartsWithSegments(AppApi.BasePath))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });
    }

    /// <summary>Ports der Weboberfläche aus Kestrel:Endpoints.</summary>
    public static IReadOnlyList<int> WebPorts(IConfiguration config) =>
        config.GetSection("Kestrel:Endpoints").GetChildren()
            .Select(e => e["Url"]?.Replace("://*", "://localhost").Replace("://+", "://localhost"))
            .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri.Port : 0)
            .Where(p => p > 0).Distinct().ToList();

    /// <summary>Wie Kestrel (ListenAnyIP): IPv6 mit IPv4, ohne IPv6-Unterstützung nur IPv4.</summary>
    private static bool IsFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.IPv6Any, port);
            listener.Server.DualMode = true;
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressFamilyNotSupported)
        {
            return IsFreeIPv4(port);
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool IsFreeIPv4(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
