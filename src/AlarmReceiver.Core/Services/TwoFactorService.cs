using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Zeitbasierte Einmalcodes nach RFC 6238 (HMAC-SHA1, 6 Ziffern, 30 s), kompatibel mit üblichen Authenticator-Apps.
/// Rein lokal: Server und App kennen denselben Schlüssel, ein externer Dienst ist nicht beteiligt.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Neuer Schlüssel mit 160 bit (Base32).</summary>
    public static string NewSecret() => ToBase32(RandomNumberGenerator.GetBytes(20));

    public static long Step(DateTimeOffset time) => time.ToUnixTimeSeconds() / PeriodSeconds;

    public static string Code(byte[] key, long step, int digits = Digits)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, counter, hash);
        var offset = hash[^1] & 0x0F;
        var binary = (hash[offset] & 0x7F) << 24 | hash[offset + 1] << 16 | hash[offset + 2] << 8 | hash[offset + 3];
        var modulo = 1;
        for (var i = 0; i < digits; i++) modulo *= 10;
        return (binary % modulo).ToString("D" + digits);
    }

    /// <summary>
    /// Zeitschritt, zu dem <paramref name="code"/> passt (aktueller Schritt ±1 wegen Uhrabweichung), oder null. Schritte bis
    /// einschließlich <paramref name="lastUsedStep"/> werden nicht mehr angenommen.
    /// </summary>
    public static long? Match(string secret, string code, DateTimeOffset now, long lastUsedStep)
    {
        if (code.Length != Digits) return null;
        var key = FromBase32(secret);
        var given = Encoding.ASCII.GetBytes(code);
        var current = Step(now);
        for (var step = current - 1; step <= current + 1; step++)
        {
            if (step > lastUsedStep && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, step)), given))
                return step;
        }
        return null;
    }

    /// <summary>Inhalt des QR-Codes für die Authenticator-App.</summary>
    public static string AuthenticatorUri(string secret, string account, string issuer) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={secret}" +
        $"&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";

    /// <summary>Schlüssel in Vierergruppen zum Abtippen.</summary>
    public static string Grouped(string secret) =>
        string.Join(' ', Enumerable.Range(0, (secret.Length + 3) / 4).Select(i => secret.Substring(i * 4, Math.Min(4, secret.Length - i * 4))));

    public static string ToBase32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) sb.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] FromBase32(string text)
    {
        var result = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            if (c is ' ' or '=') continue;
            var value = Base32Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (value < 0) throw new FormatException($"Ungültiges Zeichen „{c}“ im Base32-Schlüssel.");
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                result.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
                buffer &= (1 << bits) - 1;
            }
        }
        return [.. result];
    }
}

public enum TwoFactorResult
{
    Ok,

    /// <summary>Angenommen über einen Wiederherstellungscode (dieser ist damit verbraucht).</summary>
    OkRecoveryCode,
    Wrong,

    /// <summary>Zu viele Fehlversuche; vorübergehend gesperrt.</summary>
    Locked,
}

/// <summary>Zwei-Faktor-Anmeldung (TOTP) mit Wiederherstellungscodes.</summary>
public sealed class TwoFactorService(IDbContextFactory<AlarmDbContext> dbFactory, ISecretProtector protector, TimeProvider time)
{
    public const string Issuer = "AlarmReceiver";
    public const int RecoveryCodeCount = 10;
    public const int MaxFailures = 5;

    /// <summary>Dauer der ersten Sperre; jede weitere verdoppelt sich bis <see cref="MaxLockDuration"/>.</summary>
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxLockDuration = TimeSpan.FromHours(1);

    // Fehlversuche nur im Speicher: ein Neustart hebt eine Sperre auf, die Anmeldung bleibt durch das Passwort geschützt.
    // Jeder Versuch wird vor der Prüfung gezählt, damit parallele Anfragen die Sperre nicht umgehen.
    private readonly AttemptThrottle<int> _failures = new(MaxFailures, LockDuration, MaxLockDuration, time);

    // Prüfung und Verbrauch eines Codes je Benutzer nacheinander: sonst würde derselbe TOTP- bzw.
    // Wiederherstellungscode bei gleichzeitigen Anfragen mehrfach angenommen.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> _verifyLocks = new();

    /// <summary>Restdauer einer Sperre nach zu vielen falschen Codes, null ohne Sperre.</summary>
    public TimeSpan? LockedFor(int userId) => _failures.LockedFor(userId);

    /// <summary>Prüft einen Code der Authenticator-App oder einen Wiederherstellungscode.</summary>
    public async Task<TwoFactorResult> VerifyAsync(int userId, string? code, AuditActor actor, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        if (!_failures.TryBegin(userId)) return TwoFactorResult.Locked;

        var gate = _verifyLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await VerifyCoreAsync(userId, code, actor, now, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<TwoFactorResult> VerifyCoreAsync(int userId, string? code, AuditActor actor, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FindAsync([userId], ct);
        if (user is { Enabled: true, ProtectedTotpSecret: { } secret })
        {
            var input = Normalize(code);
            if (input.All(char.IsAsciiDigit) && TryUnprotect(secret) is { } plain && Totp.Match(plain, input, now, user.TotpLastStep) is { } step)
            {
                user.TotpLastStep = step;
                await db.SaveChangesAsync(ct);
                _failures.Succeeded(userId);
                return TwoFactorResult.Ok;
            }
            if (input.Length > Totp.Digits && RemoveRecoveryCode(user, input) is { } left)
            {
                Audit.Add(db, actor, "Benutzer", $"Wiederherstellungscode verwendet ({user.UserName}), noch {left} übrig", now.UtcDateTime);
                await db.SaveChangesAsync(ct);
                _failures.Succeeded(userId);
                return TwoFactorResult.OkRecoveryCode;
            }
        }

        // Fehlversuch ist bereits gezählt; mit diesem Versuch erreichte Grenze = gesperrt
        return _failures.IsLocked(userId) ? TwoFactorResult.Locked : TwoFactorResult.Wrong;
    }

    /// <summary>
    /// Richtet <paramref name="secret"/> ein (ersetzt einen bisherigen Schlüssel), wenn <paramref name="code"/> dazu passt.
    /// Liefert die neuen Wiederherstellungscodes oder null bei falschem Code.
    /// </summary>
    public async Task<IReadOnlyList<string>?> EnableAsync(int userId, string secret, string? code, AuditActor actor, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        if (Totp.Match(secret, Normalize(code), now, 0) is not { } step) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FindAsync([userId], ct);
        if (user is null) return null;
        var replaced = user.HasTotp;
        user.ProtectedTotpSecret = protector.Protect(secret);
        user.TotpLastStep = step;
        var codes = NewRecoveryCodes(user);
        Audit.Add(db, actor, "Benutzer", $"Zwei-Faktor-Anmeldung {(replaced ? "neu eingerichtet" : "eingerichtet")} ({user.UserName})", now.UtcDateTime);
        await db.SaveChangesAsync(ct);
        return codes;
    }

    /// <summary>Ersetzt die Wiederherstellungscodes; die bisherigen werden ungültig.</summary>
    public async Task<IReadOnlyList<string>> RenewRecoveryCodesAsync(int userId, AuditActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
        var codes = NewRecoveryCodes(user);
        Audit.Add(db, actor, "Benutzer", $"Neue Wiederherstellungscodes erzeugt ({user.UserName})", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        return codes;
    }

    /// <summary>Entfernt den zweiten Faktor (Abschalten durch den Benutzer oder Zurücksetzen durch einen Administrator).</summary>
    public async Task RemoveAsync(int userId, AuditActor actor, string action, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
        user.ProtectedTotpSecret = null;
        user.RecoveryCodesHash = null;
        user.TotpLastStep = 0;
        Audit.Add(db, actor, "Benutzer", $"{action} ({user.UserName})", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        _failures.Succeeded(userId);
    }

    /// <summary>
    /// null, wenn der Schlüssel nicht mehr entschlüsselt werden kann (Schlüsselring verloren); Wiederherstellungscodes
    /// (nur als Hash gespeichert) funktionieren dann weiterhin.
    /// </summary>
    private string? TryUnprotect(string protectedSecret)
    {
        try
        {
            return protector.Unprotect(protectedSecret);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static int RecoveryCodesLeft(AppUser user) =>
        string.IsNullOrEmpty(user.RecoveryCodesHash) ? 0 : user.RecoveryCodesHash.Split(';').Length;

    private static List<string> NewRecoveryCodes(AppUser user)
    {
        // ohne leicht verwechselbare Zeichen (0/o, 1/l/i)
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var codes = Enumerable.Range(0, RecoveryCodeCount)
            .Select(_ => RandomNumberGenerator.GetString(alphabet, 10).Insert(5, "-"))
            .ToList();
        user.RecoveryCodesHash = string.Join(';', codes.Select(c => HashCode(Normalize(c))));
        return codes;
    }

    /// <summary>Entfernt den passenden Code und liefert die Anzahl der übrigen, oder null, wenn keiner passt.</summary>
    private static int? RemoveRecoveryCode(AppUser user, string normalized)
    {
        var hashes = (user.RecoveryCodesHash ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!hashes.Remove(HashCode(normalized))) return null;
        user.RecoveryCodesHash = hashes.Count == 0 ? null : string.Join(';', hashes);
        return hashes.Count;
    }

    private static string HashCode(string normalized) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

    private static string Normalize(string? code) =>
        new string((code ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToLowerInvariant();
}
