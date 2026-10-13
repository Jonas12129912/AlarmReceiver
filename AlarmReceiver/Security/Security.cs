using System.Security.Claims;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Security;

/// <summary>Rollennamen. Höhere Rollen erhalten die Rollenclaims der niedrigeren zusätzlich.</summary>
public static class Roles
{
    public const string Administrator = nameof(UserRole.Administrator);
    public const string Operator = nameof(UserRole.Operator);
    public const string ReadOnly = nameof(UserRole.ReadOnly);

    public static string Display(UserRole r) => r switch
    {
        UserRole.Administrator => "Administrator",
        UserRole.Operator => "Bediener",
        _ => "Nur Lesen",
    };
}

public static class UserPrincipal
{
    /// <summary>Gültigkeit bei „Angemeldet bleiben“; verlängert sich bei Nutzung (gleitender Ablauf).</summary>
    public static readonly TimeSpan RememberMeDuration = TimeSpan.FromDays(30);

    public static ClaimsPrincipal Create(AppUser user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.UserName),
            new("display_name", user.DisplayName ?? user.UserName),
            new("pwd_stamp", Stamp(user)),
        };
        foreach (var role in Enum.GetValues<UserRole>().Where(r => r <= user.Role))
            claims.Add(new Claim(ClaimTypes.Role, role.ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public static int? UserId(this ClaimsPrincipal p) =>
        int.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    /// <summary>
    /// Ändert sich bei Passwort-, Rollen- oder Statusänderung sowie bei neu verlangtem Passwortwechsel oder 2FA und macht
    /// bestehende Anmeldungen ungültig.
    /// </summary>
    public static string Stamp(AppUser u) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{u.PasswordHash}|{u.Role}|{u.Enabled}|{u.TwoFactorRequired}|{u.MustChangePassword}")))[..16];

    /// <summary>
    /// Die Anmeldung gilt noch: Benutzer vorhanden, aktiv und unverändert (Passwort, Rolle, Status, Pflichtwechsel, 2FA-Pflicht).
    /// </summary>
    public static async Task<bool> IsCurrentAsync(IDbContextFactory<AlarmDbContext> factory, ClaimsPrincipal principal, CancellationToken ct = default)
    {
        if (principal.UserId() is not { } id) return false;
        await using var db = await factory.CreateDbContextAsync(ct);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
        return user is { Enabled: true } && principal.FindFirstValue("pwd_stamp") == Stamp(user);
    }

    public static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        var factory = ctx.HttpContext.RequestServices.GetRequiredService<IDbContextFactory<AlarmDbContext>>();
        if (ctx.Principal is null || !await IsCurrentAsync(factory, ctx.Principal))
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }
}

public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("AlarmReceiver.Secrets.v1");

    public string Protect(string plain) => _protector.Protect(plain);

    public string Unprotect(string protectedValue) => _protector.Unprotect(protectedValue);
}
