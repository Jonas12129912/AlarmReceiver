using System.Security.Claims;
using System.Text.Encodings.Web;
using AlarmReceiver.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Api;

/// <summary>
/// Authentifizierung der REST-API mit API-Schlüssel: „Authorization: Bearer ar_…“ (alternativ Kopfzeile „X-Api-Key“).
/// Gilt ausschließlich für /api/v1; Anmeldungen der Weboberfläche (Cookie) haben dort keinen Zugriff und umgekehrt.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    ApiClientService clients) : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string Role = "ApiClient";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? token = null;
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = header[7..].Trim();
        else if (Request.Headers.TryGetValue("X-Api-Key", out var key)) token = key.ToString().Trim();
        if (string.IsNullOrEmpty(token)) return AuthenticateResult.NoResult();

        var remote = Context.Connection.RemoteIpAddress?.ToString();
        var access = await clients.AuthenticateAsync(token, remote, Context.RequestAborted);
        if (access is null)
        {
            Logger.LogWarning("API: ungültiger, gesperrter oder abgelaufener Schlüssel von {Remote}", remote);
            return AuthenticateResult.Fail("Ungültiger, gesperrter oder abgelaufener API-Schlüssel.");
        }

        Context.Items[typeof(ApiAccess)] = access;
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, access.ClientId.ToString()),
            new Claim(ClaimTypes.Name, access.Name),
            new Claim(ClaimTypes.Role, Role),
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        await Results.Problem(title: "Nicht authentifiziert",
            detail: "Bitte einen gültigen API-Schlüssel als „Authorization: Bearer <Schlüssel>“ übergeben.",
            statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(Context);
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Results.Problem(title: "Kein Zugriff", statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(Context);
    }
}
