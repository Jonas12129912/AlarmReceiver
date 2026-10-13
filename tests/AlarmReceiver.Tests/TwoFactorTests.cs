using System.Security.Cryptography;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

public sealed class TwoFactorTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 9, 8, 0, 10, TimeSpan.Zero));
    private readonly AuditActor _actor = new("tkoch", "10.0.0.5");
    private DbFactory _factory = default!;
    private TwoFactorService _service = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    /// <summary>Kennzeichnet den Schlüssel, damit der Test die Verschlüsselung erkennt.</summary>
    private sealed class MarkingProtector : ISecretProtector
    {
        public string Protect(string plain) => "enc:" + plain;
        public string Unprotect(string protectedValue) => protectedValue["enc:".Length..];
    }

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        await using var db = _factory.CreateDbContext();
        await db.Database.MigrateAsync();
        _service = new TwoFactorService(_factory, new MarkingProtector(), _time);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    private async Task<int> AddUserAsync(string name = "mmuster")
    {
        await using var db = _factory.CreateDbContext();
        var user = new AppUser { UserName = name, PasswordHash = "x", CreatedUtc = _time.GetUtcNow().UtcDateTime };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task<AppUser> UserAsync(int id)
    {
        await using var db = _factory.CreateDbContext();
        return await db.Users.AsNoTracking().FirstAsync(u => u.Id == id);
    }

    private string CodeAt(string secret, TimeSpan offset = default) =>
        Totp.Code(Totp.FromBase32(secret), Totp.Step(_time.GetUtcNow() + offset));

    /// <summary>Richtet 2FA ein und lässt die Zeit danach um einen Schritt weiterlaufen.</summary>
    private async Task<(string Secret, IReadOnlyList<string> Codes)> EnableAsync(int userId)
    {
        var secret = Totp.NewSecret();
        var codes = await _service.EnableAsync(userId, secret, CodeAt(secret), _actor);
        Assert.NotNull(codes);
        _time.Advance(TimeSpan.FromSeconds(Totp.PeriodSeconds));
        return (secret, codes);
    }

    [Theory]
    // RFC 6238, Anhang B (SHA-1, 8 Ziffern)
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(1111111111, "14050471")]
    [InlineData(1234567890, "89005924")]
    [InlineData(2000000000, "69279037")]
    [InlineData(20000000000, "65353130")]
    public void Codes_match_the_rfc_6238_test_vectors(long unixTime, string expected)
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(expected, Totp.Code(key, Totp.Step(DateTimeOffset.FromUnixTimeSeconds(unixTime)), 8));
    }

    [Theory]
    // RFC 4648, Abschnitt 10 (ohne Auffüllzeichen)
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32_matches_rfc_4648(string plain, string encoded)
    {
        Assert.Equal(encoded, Totp.ToBase32(Encoding.ASCII.GetBytes(plain)));
        Assert.Equal(plain, Encoding.ASCII.GetString(Totp.FromBase32(encoded.ToLowerInvariant() + "===")));
    }

    [Fact]
    public void Authenticator_uri_and_grouping()
    {
        Assert.Equal("otpauth://totp/AlarmReceiver:m%20muster?secret=ABCDEFGH&issuer=AlarmReceiver&algorithm=SHA1&digits=6&period=30",
            Totp.AuthenticatorUri("ABCDEFGH", "m muster", "AlarmReceiver"));
        Assert.Equal("ABCD EFGH IJ", Totp.Grouped("ABCDEFGHIJ"));
        Assert.Equal(32, Totp.NewSecret().Length);
    }

    [Fact]
    public async Task Enabling_needs_a_matching_code_and_stores_the_secret_encrypted()
    {
        var id = await AddUserAsync();
        var secret = Totp.NewSecret();

        Assert.Null(await _service.EnableAsync(id, secret, "000000" == CodeAt(secret) ? "111111" : "000000", _actor));
        Assert.False((await UserAsync(id)).HasTotp);

        var codes = await _service.EnableAsync(id, secret, CodeAt(secret), _actor);
        Assert.Equal(TwoFactorService.RecoveryCodeCount, codes!.Count);
        Assert.All(codes, c => Assert.Matches("^[a-z2-9]{5}-[a-z2-9]{5}$", c));
        var user = await UserAsync(id);
        Assert.Equal("enc:" + secret, user.ProtectedTotpSecret);
        Assert.Equal(TwoFactorService.RecoveryCodeCount, TwoFactorService.RecoveryCodesLeft(user));
        Assert.DoesNotContain(codes[0], user.RecoveryCodesHash);

        await using var db = _factory.CreateDbContext();
        var entry = await db.Audit.OrderBy(a => a.Id).LastAsync();
        Assert.Equal("Zwei-Faktor-Anmeldung eingerichtet (mmuster)", entry.Action);
        Assert.DoesNotContain(secret, entry.Details);
    }

    [Fact]
    public async Task A_code_is_accepted_only_once_even_by_parallel_requests()
    {
        var id = await AddUserAsync();
        var (secret, codes) = await EnableAsync(id);

        var code = CodeAt(secret);
        var totp = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => _service.VerifyAsync(id, code, _actor))));
        Assert.Single(totp, r => r == TwoFactorResult.Ok);

        var recovery = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => _service.VerifyAsync(id, codes[0], _actor))));
        Assert.Single(recovery, r => r == TwoFactorResult.OkRecoveryCode);
    }

    [Fact]
    public async Task A_code_is_accepted_once_and_only_within_one_step_of_the_clock()
    {
        var id = await AddUserAsync();
        var (secret, _) = await EnableAsync(id);

        var code = CodeAt(secret);
        Assert.Equal(TwoFactorResult.Ok, await _service.VerifyAsync(id, code[..3] + " " + code[3..], _actor));
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, code, _actor));     // Wiederverwendung

        // Uhr des Handys 30 s vor: nächster Schritt wird angenommen, zwei Schritte daneben nicht
        Assert.Equal(TwoFactorResult.Ok, await _service.VerifyAsync(id, CodeAt(secret, TimeSpan.FromSeconds(30)), _actor));
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, CodeAt(secret, TimeSpan.FromSeconds(-90)), _actor));
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, CodeAt(secret, TimeSpan.FromSeconds(90)), _actor));
        Assert.Equal(TwoFactorResult.Ok, await _service.VerifyAsync(id, CodeAt(secret, TimeSpan.FromSeconds(-30)), _actor));
    }

    [Fact]
    public async Task Recovery_codes_work_once_and_can_be_renewed()
    {
        var id = await AddUserAsync();
        var (_, codes) = await EnableAsync(id);

        Assert.Equal(TwoFactorResult.OkRecoveryCode, await _service.VerifyAsync(id, codes[3].ToUpperInvariant().Replace("-", " "), _actor));
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, codes[3], _actor));
        Assert.Equal(TwoFactorService.RecoveryCodeCount - 1, TwoFactorService.RecoveryCodesLeft(await UserAsync(id)));

        var renewed = await _service.RenewRecoveryCodesAsync(id, _actor);
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, codes[4], _actor));
        Assert.Equal(TwoFactorResult.OkRecoveryCode, await _service.VerifyAsync(id, renewed[0], _actor));
    }

    [Fact]
    public async Task Too_many_wrong_codes_lock_the_user_for_a_while()
    {
        var id = await AddUserAsync();
        var (secret, _) = await EnableAsync(id);
        var wrong = CodeAt(secret) == "123456" ? "654321" : "123456";

        for (var i = 1; i < TwoFactorService.MaxFailures; i++)
            Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, wrong, _actor));
        Assert.Equal(TwoFactorResult.Locked, await _service.VerifyAsync(id, wrong, _actor));
        Assert.Equal(TwoFactorResult.Locked, await _service.VerifyAsync(id, CodeAt(secret), _actor));   // auch der richtige

        _time.Advance(TwoFactorService.LockDuration);
        Assert.Equal(TwoFactorResult.Ok, await _service.VerifyAsync(id, CodeAt(secret), _actor));
    }

    [Fact]
    public async Task Without_2fa_or_after_removal_no_code_is_accepted()
    {
        var id = await AddUserAsync();
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, "123456", _actor));

        var (secret, codes) = await EnableAsync(id);
        await _service.RemoveAsync(id, _actor, "Zwei-Faktor-Anmeldung zurückgesetzt");
        var user = await UserAsync(id);
        Assert.False(user.HasTotp);
        Assert.Null(user.RecoveryCodesHash);
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, CodeAt(secret), _actor));
        Assert.Equal(TwoFactorResult.Wrong, await _service.VerifyAsync(id, codes[0], _actor));
    }

    private sealed class LostKeyRing : ISecretProtector
    {
        public string Protect(string plain) => "enc:" + plain;
        public string Unprotect(string protectedValue) => throw new CryptographicException("Schlüssel nicht gefunden");
    }

    [Fact]
    public async Task With_a_lost_key_ring_recovery_codes_still_work()
    {
        var id = await AddUserAsync();
        var (secret, codes) = await EnableAsync(id);
        var service = new TwoFactorService(_factory, new LostKeyRing(), _time);

        Assert.Equal(TwoFactorResult.Wrong, await service.VerifyAsync(id, CodeAt(secret), _actor));
        Assert.Equal(TwoFactorResult.OkRecoveryCode, await service.VerifyAsync(id, codes[0], _actor));
    }

    [Fact]
    public async Task Required_password_change_needs_a_new_password_and_clears_the_flag()
    {
        var users = new UserService(_factory, _time);
        int id;
        await using (var db = _factory.CreateDbContext())
        {
            var user = new AppUser { UserName = "neu", MustChangePassword = true, CreatedUtc = _time.GetUtcNow().UtcDateTime };
            user.PasswordHash = users.Hash(user, "vom-admin-1");
            db.Users.Add(user);
            await db.SaveChangesAsync();
            id = user.Id;
        }

        Assert.Equal("Das neue Passwort muss sich vom bisherigen unterscheiden.", await users.ChangeRequiredPasswordAsync(id, "vom-admin-1", _actor));
        Assert.NotNull(await users.ChangeRequiredPasswordAsync(id, "kurz", _actor));
        Assert.Null(await users.ChangeRequiredPasswordAsync(id, "mein-eigenes-1", _actor));

        Assert.False((await UserAsync(id)).MustChangePassword);
        Assert.NotNull(await users.ValidateAsync("neu", "mein-eigenes-1"));
        Assert.Equal("Kein Passwortwechsel erforderlich.", await users.ChangeRequiredPasswordAsync(id, "noch-eins-12", _actor));
    }

    [Fact]
    public void New_users_require_2fa_by_default()
    {
        var user = new AppUser();
        Assert.True(user.TwoFactorRequired);
        Assert.False(user.MustChangePassword);
        Assert.False(user.HasTotp);
    }
}

public sealed class TwoFactorMigrationTests : IDisposable
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-migration-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
    }

    [Fact]
    public async Task Existing_users_require_2fa_except_the_initial_admin()
    {
        await using var db = new AlarmDbContext(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={_dbFile};Pooling=False").Options);
        await db.GetService<IMigrator>().MigrateAsync("20261009163844_DashboardPinAbnormalSites");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO Users (UserName, PasswordHash, Role, Enabled, CreatedUtc) VALUES
              ('admin', 'x', 2, 1, '2026-10-01 00:00:00'),
              ('tkoch', 'x', 2, 1, '2026-10-01 00:00:00'),
              ('leser', 'x', 0, 1, '2026-10-01 00:00:00');
            """);

        await db.Database.MigrateAsync();

        var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.UserName);
        Assert.False(users["admin"].TwoFactorRequired);
        Assert.True(users["tkoch"].TwoFactorRequired);
        Assert.True(users["leser"].TwoFactorRequired);
        Assert.All(users.Values, u => Assert.False(u.MustChangePassword || u.HasTotp));
    }
}
