using System.Security.Claims;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace AlarmReceiver.Security;

public enum LoginStep
{
    /// <summary>Code der Authenticator-App bzw. Wiederherstellungscode.</summary>
    Code,

    /// <summary>Vom Administrator vergebenes Passwort ersetzen.</summary>
    ChangePassword,

    /// <summary>Vorgeschriebene Zwei-Faktor-Anmeldung einrichten.</summary>
    SetupTwoFactor,
    Done,
}

/// <summary>Zwischenstand einer Anmeldung zwischen Passwort und vollständiger Anmeldung.</summary>
public sealed record LoginState(bool Remember, bool CodeVerified, string? PendingSecret, string ReturnUrl);

/// <summary>
/// Mehrstufige Anmeldung: nach dem Passwort ggf. Code, Pflicht-Passwortwechsel und 2FA-Einrichtung. Der Zwischenstand liegt
/// in einem eigenen, verschlüsselten Cookie (10 Minuten gültig); das Anmelde-Cookie gibt es erst nach dem letzten Schritt.
/// </summary>
public static class LoginFlow
{
    public const string Scheme = "AlarmReceiver.LoginStep";
    public const string StepPath = "/login/next";
    public static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// <paramref name="url"/>, wenn es eine Adresse dieser Anwendung ist (wie <c>Url.IsLocalUrl</c>: beginnt mit genau
    /// einem „/“, kein „//“ oder „/\“, keine Steuerzeichen), sonst „/“. Verhindert Weiterleitungen auf fremde Seiten.
    /// </summary>
    public static string LocalUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || url[0] != '/') return "/";
        if (url.Length > 1 && url[1] is '/' or '\\') return "/";
        return url.AsSpan().ContainsAnyInRange('\0', '\x1F') || url.Contains('\x7F') ? "/" : url;
    }

    /// <summary>Hinweis bei gesperrter Anmeldung mit Restdauer (aufgerundet auf Minuten).</summary>
    public static string RetryText(TimeSpan? lockedFor)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling((lockedFor ?? TimeSpan.FromMinutes(1)).TotalMinutes));
        return minutes == 1 ? "in einer Minute" : $"in {minutes} Minuten";
    }

    public static LoginStep Next(AppUser user, bool codeVerified) =>
        user.HasTotp && !codeVerified ? LoginStep.Code
        : user.MustChangePassword ? LoginStep.ChangePassword
        : user.TwoFactorRequired && !user.HasTotp ? LoginStep.SetupTwoFactor
        : LoginStep.Done;

    /// <summary>Meldet vollständig an, wenn kein Schritt mehr offen ist, sonst wird der Zwischenstand gespeichert.</summary>
    public static async Task<LoginStep> ContinueAsync(HttpContext ctx, AppUser user, LoginState state)
    {
        var step = Next(user, state.CodeVerified);
        if (step != LoginStep.Done)
        {
            await SaveAsync(ctx, user, state);
            return step;
        }

        await ctx.SignOutAsync(Scheme);
        var properties = state.Remember
            ? new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.Add(UserPrincipal.RememberMeDuration) }
            : null;
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, UserPrincipal.Create(user), properties);
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(LoginFlow)).LogInformation("Benutzer {User} angemeldet", user.UserName);
        await ctx.RequestServices.GetRequiredService<AuditLog>().WriteAsync(CurrentActor.From(ctx, user.UserName), "Anmeldung",
            state.Remember ? "Angemeldet (angemeldet bleiben)" : "Angemeldet");
        return step;
    }

    public static Task SaveAsync(HttpContext ctx, AppUser user, LoginState state)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new("pwd_stamp", UserPrincipal.Stamp(user)),
            new("remember", state.Remember ? "1" : "0"),
            new("code_ok", state.CodeVerified ? "1" : "0"),
            new("return", state.ReturnUrl),
        };
        if (state.PendingSecret is { } secret) claims.Add(new Claim("totp_secret", secret));
        return ctx.SignInAsync(Scheme, new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.Add(StepTimeout) });
    }

    /// <summary>Zwischenstand und aktueller Benutzer; null, wenn abgelaufen oder der Benutzer inzwischen geändert wurde.</summary>
    public static async Task<(AppUser User, LoginState State)?> ResumeAsync(HttpContext ctx)
    {
        var result = await ctx.AuthenticateAsync(Scheme);
        if (!result.Succeeded || result.Principal.UserId() is not { } id) return null;
        var user = await ctx.RequestServices.GetRequiredService<UserService>().GetAsync(id);
        var p = result.Principal;
        if (user is not { Enabled: true } || p.FindFirstValue("pwd_stamp") != UserPrincipal.Stamp(user)) return null;
        return (user, new LoginState(p.FindFirstValue("remember") == "1", p.FindFirstValue("code_ok") == "1",
            p.FindFirstValue("totp_secret"), LocalUrl(p.FindFirstValue("return"))));
    }
}
