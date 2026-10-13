using System.Security.Claims;
using AlarmReceiver.Core.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Security;

/// <summary>
/// Anmeldezustand einer Blazor-Verbindung (Circuit). Das Anmelde-Cookie wird nur bei HTTP-Anfragen geprüft; eine offene
/// Verbindung prüft daher jede Minute gegen die Datenbank, ob der Benutzer noch aktiv und unverändert ist (Passwort,
/// Rolle, Status). Andernfalls gilt die Verbindung als abgemeldet und die Seite leitet zur Anmeldung um.
/// </summary>
public sealed class CircuitAuthenticationStateProvider(ILoggerFactory loggerFactory, IDbContextFactory<AlarmDbContext> dbFactory)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger = loggerFactory.CreateLogger<CircuitAuthenticationStateProvider>();

    protected override TimeSpan RevalidationInterval => Interval;

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken ct)
    {
        try
        {
            var valid = await UserPrincipal.IsCurrentAsync(dbFactory, state.User, ct);
            if (!valid) _logger.LogInformation("Anmeldung von {User} in offener Verbindung nicht mehr gültig, Verbindung abgemeldet", state.User.Identity?.Name);
            return valid;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception ex)
        {
            // Datenbank vorübergehend nicht erreichbar: nicht abmelden (Leitstand bleibt bedienbar), beim nächsten Mal erneut prüfen
            _logger.LogWarning(ex, "Anmeldung von {User} konnte nicht geprüft werden", state.User.Identity?.Name);
            return true;
        }
    }

    /// <summary>Meldet die Verbindung sofort ab (ohne das Cookie zu ändern; das prüft die nächste HTTP-Anfrage).</summary>
    public void SignOutCircuit() =>
        SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))));
}
