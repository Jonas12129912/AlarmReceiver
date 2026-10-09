using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

public sealed class UserService(IDbContextFactory<AlarmDbContext> dbFactory, TimeProvider time)
{
    public const int MinPasswordLength = 8;
    private readonly PasswordHasher<AppUser> _hasher = new();

    public async Task<AppUser?> ValidateAsync(string userName, string password, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName == userName.Trim(), ct);
        if (user is not { Enabled: true }) return null;

        var result = _hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (result == PasswordVerificationResult.Failed) return null;
        if (result == PasswordVerificationResult.SuccessRehashNeeded)
            user.PasswordHash = _hasher.HashPassword(user, password);
        user.LastLoginUtc = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return user;
    }

    public string Hash(AppUser user, string password) => _hasher.HashPassword(user, password);

    public static string? ValidatePassword(string? password) =>
        string.IsNullOrEmpty(password) || password.Length < MinPasswordLength
            ? $"Das Passwort muss mindestens {MinPasswordLength} Zeichen lang sein."
            : null;

    public async Task<string?> ChangePasswordAsync(int userId, string current, string next, AuditActor actor, CancellationToken ct = default)
    {
        if (ValidatePassword(next) is { } error) return error;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FindAsync([userId], ct);
        if (user is null) return "Benutzer nicht gefunden.";
        if (_hasher.VerifyHashedPassword(user, user.PasswordHash, current) == PasswordVerificationResult.Failed)
            return "Das aktuelle Passwort ist falsch.";
        user.PasswordHash = _hasher.HashPassword(user, next);
        user.MustChangePassword = false;
        Audit.Add(db, actor, "Benutzer", $"Eigenes Passwort geändert ({user.UserName})", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>
    /// Pflichtwechsel bei der Anmeldung (vom Administrator vergebenes Passwort); das bisherige Passwort wurde unmittelbar
    /// vorher geprüft und darf nicht wiederverwendet werden.
    /// </summary>
    public async Task<string?> ChangeRequiredPasswordAsync(int userId, string next, AuditActor actor, CancellationToken ct = default)
    {
        if (ValidatePassword(next) is { } error) return error;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FindAsync([userId], ct);
        if (user is not { MustChangePassword: true }) return "Kein Passwortwechsel erforderlich.";
        if (_hasher.VerifyHashedPassword(user, user.PasswordHash, next) != PasswordVerificationResult.Failed)
            return "Das neue Passwort muss sich vom bisherigen unterscheiden.";
        user.PasswordHash = _hasher.HashPassword(user, next);
        user.MustChangePassword = false;
        Audit.Add(db, actor, "Benutzer", $"Passwort bei der Anmeldung geändert ({user.UserName})", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<AppUser?> GetAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
    }
}
