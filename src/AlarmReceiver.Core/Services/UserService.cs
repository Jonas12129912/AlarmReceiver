using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

public enum LoginResult
{
    Ok,
    Wrong,

    /// <summary>Zu viele Fehlversuche für diesen Benutzernamen; vorübergehend gesperrt.</summary>
    Locked,
}

public sealed class UserService(IDbContextFactory<AlarmDbContext> dbFactory, TimeProvider time)
{
    public const int MinPasswordLength = 8;

    /// <summary>Fehlversuche je Benutzername bis zur Sperre; jede weitere Sperre dauert doppelt so lang (höchstens 1 Stunde).</summary>
    public const int MaxLoginFailures = 10;
    public static readonly TimeSpan LoginLockDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxLoginLockDuration = TimeSpan.FromHours(1);

    private readonly PasswordHasher<AppUser> _hasher = new();

    // Nur im Speicher; gilt auch für unbekannte Benutzernamen, damit die Sperre nichts über deren Existenz verrät.
    private readonly AttemptThrottle<string> _throttle = new(MaxLoginFailures, LoginLockDuration, MaxLoginLockDuration, time);

    // Vergleichswert für unbekannte oder gesperrte Konten: gleiche Rechenzeit wie bei einem echten Passwort-Hash
    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<AppUser>().HashPassword(new AppUser(), Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))));

    public async Task<AppUser?> ValidateAsync(string userName, string password, CancellationToken ct = default) =>
        (await SignInAsync(userName, password, ct)).User;

    /// <summary>
    /// Prüft Benutzername und Passwort. Nach <see cref="MaxLoginFailures"/> Fehlversuchen wird der Benutzername
    /// vorübergehend gesperrt (auch das richtige Passwort wird dann abgewiesen).
    /// </summary>
    public async Task<(LoginResult Result, AppUser? User)> SignInAsync(string userName, string password, CancellationToken ct = default)
    {
        var name = userName.Trim();
        var key = name.ToLowerInvariant();
        // Versuch vorab als Fehlversuch zählen, damit parallele Anfragen die Sperre nicht umgehen
        if (!_throttle.TryBegin(key)) return (LoginResult.Locked, null);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName == name, ct);
        var result = _hasher.VerifyHashedPassword(user ?? new AppUser(), user?.PasswordHash ?? DummyHash.Value, password);
        if (user is not { Enabled: true } || result == PasswordVerificationResult.Failed)
            return (_throttle.IsLocked(key) ? LoginResult.Locked : LoginResult.Wrong, null);

        _throttle.Succeeded(key);
        if (result == PasswordVerificationResult.SuccessRehashNeeded)
            user.PasswordHash = _hasher.HashPassword(user, password);
        user.LastLoginUtc = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return (LoginResult.Ok, user);
    }

    /// <summary>Restdauer der Sperre eines Benutzernamens, null ohne Sperre.</summary>
    public TimeSpan? LoginLockedFor(string userName) => _throttle.LockedFor(userName.Trim().ToLowerInvariant());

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

/// <summary>
/// Begrenzt Fehlversuche je Schlüssel (Benutzername, Benutzer-ID) im Speicher. Ein Versuch wird vor der Prüfung als
/// Fehlversuch gezählt (<see cref="TryBegin"/>) und erst bei Erfolg verworfen; so können parallele Anfragen die Grenze
/// nicht überschreiten. Nach <c>maxFailures</c> Fehlversuchen folgt eine Sperre, die sich bei jeder weiteren Sperre
/// verdoppelt (bis <c>maxLock</c>). Ein Neustart hebt Sperren auf.
/// </summary>
public sealed class AttemptThrottle<TKey>(int maxFailures, TimeSpan baseLock, TimeSpan maxLock, TimeProvider time) where TKey : notnull
{
    /// <summary>Ohne Fehlversuch in dieser Zeit beginnt die Zählung (auch die Verlängerung der Sperre) von vorn.</summary>
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromHours(24);

    private const int PruneThreshold = 10_000;

    private sealed class Entry
    {
        public int Failures;
        public int Locks;
        public DateTimeOffset LockedUntil;
        public DateTimeOffset LastFailure;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<TKey, Entry> _entries = new();

    /// <summary>
    /// false, wenn gesperrt. Sonst wird der Versuch als Fehlversuch vorgemerkt; erreicht er die Grenze, beginnt die Sperre
    /// sofort (der laufende Versuch darf noch geprüft werden).
    /// </summary>
    public bool TryBegin(TKey key)
    {
        var now = time.GetUtcNow();
        if (_entries.Count > PruneThreshold) Prune(now);
        var e = _entries.GetOrAdd(key, _ => new Entry());
        lock (e)
        {
            if (e.LockedUntil > now) return false;
            if (now - e.LastFailure > ForgetAfter) e.Failures = e.Locks = 0;
            e.LastFailure = now;
            if (++e.Failures >= maxFailures)
            {
                var factor = Math.Pow(2, Math.Min(e.Locks, 16));
                e.LockedUntil = now + TimeSpan.FromTicks((long)Math.Min(baseLock.Ticks * factor, maxLock.Ticks));
                e.Locks++;
                e.Failures = 0;
            }
            return true;
        }
    }

    /// <summary>Erfolgreicher Versuch: Zähler und Sperren zurücksetzen.</summary>
    public void Succeeded(TKey key) => _entries.TryRemove(key, out _);

    public bool IsLocked(TKey key) => LockedFor(key) is not null;

    public TimeSpan? LockedFor(TKey key)
    {
        if (!_entries.TryGetValue(key, out var e)) return null;
        var now = time.GetUtcNow();
        lock (e) return e.LockedUntil > now ? e.LockedUntil - now : null;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, e) in _entries)
        {
            bool stale;
            lock (e) stale = e.LockedUntil <= now && now - e.LastFailure > TimeSpan.FromMinutes(15);
            if (stale) _entries.TryRemove(key, out _);
        }
    }
}
