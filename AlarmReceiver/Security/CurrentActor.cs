using System.Net;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Ui;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace AlarmReceiver.Security;

/// <summary>
/// Handelnder für das Protokoll in der Weboberfläche: angemeldeter Benutzer und IP-Adresse der Verbindung. Je
/// Blazor-Verbindung (Circuit) eine Instanz; die Adresse wird beim Aufbau der Verbindung übernommen.
/// </summary>
public sealed class CurrentActor(AuthenticationStateProvider auth)
{
    public string? Remote { get; set; }

    public async Task<AuditActor> GetAsync()
    {
        var user = (await auth.GetAuthenticationStateAsync()).User;
        return new AuditActor(user.Identity?.Name ?? "unbekannt", Remote);
    }

    /// <summary>Für Endpunkte außerhalb von Blazor (Anmeldung, Abmeldung, Downloads).</summary>
    public static AuditActor From(HttpContext ctx, string? userName = null) =>
        new(userName ?? ctx.User.Identity?.Name ?? "unbekannt", Address(ctx.Connection.RemoteIpAddress));

    public static string? Address(IPAddress? ip) => ip is null ? null : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

    /// <summary>Deutsche Bezeichnungen für Aufzählungswerte in den Protokolleinträgen.</summary>
    public static string? FormatValue(object value) => value switch
    {
        LineType t => Format.LineType(t),
        PathRole r => Format.Role(r),
        ConnectionMode m => Format.Mode(m),
        ArmWindowMode m => Format.WindowMode(m),
        DayOfWeek d => SiteAdminService.DayName(d),
        ScheduleDayKind k => k == ScheduleDayKind.Holiday ? "Feiertag" : "Wochentag",
        UserRole r => Roles.Display(r),
        NotificationChannel c => NotificationTemplates.ChannelName(c),
        NotificationTemplateKind k => NotificationTemplates.KindName(k),
        NotificationCategory c => c switch
        {
            NotificationCategory.Line => "Meldelinie",
            NotificationCategory.PathPrimary => "Störung Primärweg",
            NotificationCategory.PathSecondary => "Störung Sekundärweg",
            NotificationCategory.TotalFailure => "Gesamtausfall",
            NotificationCategory.ArmWindow => "Zeitfensterverletzung",
            NotificationCategory.Device => "Gerätemeldungen",
            _ => c.ToString(),
        },
        ReceiverProtocol p => p == ReceiverProtocol.VdsSecurIp ? "VdS-SecurIP" : "VdS 2465-S2",
        SmtpSecurity s => s switch
        {
            SmtpSecurity.None => "keine",
            SmtpSecurity.StartTls => "STARTTLS",
            SmtpSecurity.SslOnConnect => "SSL/TLS",
            _ => "automatisch",
        },
        _ => null,
    };
}

/// <summary>Übernimmt beim Aufbau der Blazor-Verbindung die IP-Adresse des Browsers.</summary>
public sealed class CurrentActorCircuitHandler(CurrentActor actor, IHttpContextAccessor http) : CircuitHandler
{
    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        actor.Remote ??= CurrentActor.Address(http.HttpContext?.Connection.RemoteIpAddress);
        return Task.CompletedTask;
    }
}
