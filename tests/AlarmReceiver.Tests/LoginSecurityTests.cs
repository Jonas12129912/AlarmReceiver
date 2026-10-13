using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Security;
using AlarmReceiver.Ui;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

/// <summary>Anmeldung: Sperre nach Fehlversuchen, Erstadministrator, Rücksprungadressen, HTTPS-Umleitung, CSV-Export.</summary>
public sealed class LoginSecurityTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 13, 8, 0, 0, TimeSpan.Zero));
    private DbFactory _factory = default!;
    private UserService _users = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        _users = new UserService(_factory, _time);
        await DatabaseInitializer.InitializeAsync(_factory, _users, "admin", NullLogger.Instance);
        await using var db = _factory.CreateDbContext();
        var user = new AppUser { UserName = "tkoch", CreatedUtc = _time.GetUtcNow().UtcDateTime };
        user.PasswordHash = _users.Hash(user, "richtig-123");
        db.Users.Add(user);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task InitialAdminMustChangePassword()
    {
        var (result, admin) = await _users.SignInAsync("admin", "admin");
        Assert.Equal(LoginResult.Ok, result);
        Assert.True(admin!.MustChangePassword);
        Assert.Equal(LoginStep.ChangePassword, LoginFlow.Next(admin, codeVerified: false));
    }

    [Fact]
    public async Task LocksUserNameAfterTooManyFailures()
    {
        for (var i = 1; i < UserService.MaxLoginFailures; i++)
            Assert.Equal(LoginResult.Wrong, (await _users.SignInAsync("tkoch", "falsch")).Result);
        Assert.Equal(LoginResult.Locked, (await _users.SignInAsync("TKoch ", "falsch")).Result);   // Schreibweise egal
        // gesperrt: auch das richtige Passwort wird abgewiesen
        Assert.Equal(LoginResult.Locked, (await _users.SignInAsync("tkoch", "richtig-123")).Result);
        Assert.Equal(UserService.LoginLockDuration, _users.LoginLockedFor("tkoch"));
        // andere Benutzer sind nicht betroffen
        Assert.Equal(LoginResult.Ok, (await _users.SignInAsync("admin", "admin")).Result);

        _time.Advance(UserService.LoginLockDuration);
        Assert.Equal(LoginResult.Ok, (await _users.SignInAsync("tkoch", "richtig-123")).Result);
        Assert.Null(_users.LoginLockedFor("tkoch"));
    }

    [Fact]
    public async Task RepeatedLocksGrowLonger()
    {
        for (var i = 0; i < UserService.MaxLoginFailures; i++) await _users.SignInAsync("tkoch", "falsch");
        Assert.Equal(UserService.LoginLockDuration, _users.LoginLockedFor("tkoch"));
        _time.Advance(UserService.LoginLockDuration);
        for (var i = 0; i < UserService.MaxLoginFailures; i++) await _users.SignInAsync("tkoch", "falsch");
        Assert.Equal(UserService.LoginLockDuration * 2, _users.LoginLockedFor("tkoch"));
    }

    [Fact]
    public async Task UnknownUserNamesBehaveLikeKnownOnes()
    {
        for (var i = 1; i < UserService.MaxLoginFailures; i++)
            Assert.Equal(LoginResult.Wrong, (await _users.SignInAsync("gibtsnicht", "falsch")).Result);
        Assert.Equal(LoginResult.Locked, (await _users.SignInAsync("gibtsnicht", "falsch")).Result);
    }

    [Fact]
    public async Task ParallelAttemptsCannotExceedLimit()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => _users.SignInAsync("tkoch", "falsch"))));
        Assert.True(results.Count(r => r.Result == LoginResult.Wrong) < UserService.MaxLoginFailures);
        Assert.Equal(UserService.LoginLockDuration, _users.LoginLockedFor("tkoch"));

        // je Sperrzeitraum werden höchstens maxFailures Versuche überhaupt geprüft
        var throttle = new AttemptThrottle<string>(5, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), _time);
        var started = await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => Task.Run(() => throttle.TryBegin("x"))));
        Assert.Equal(5, started.Count(s => s));
    }

    [Fact]
    public void AttemptThrottleCapsLockDuration()
    {
        var throttle = new AttemptThrottle<int>(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), _time);
        var durations = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            Assert.True(throttle.TryBegin(1));
            durations.Add(throttle.LockedFor(1)!.Value);
            Assert.False(throttle.TryBegin(1));
            _time.Advance(durations[^1]);
        }
        Assert.Equal([5, 10, 20, 30, 30], durations.Select(d => (int)d.TotalMinutes));

        // nach einem Tag ohne Fehlversuch beginnt die Verlängerung von vorn
        _time.Advance(AttemptThrottle<int>.ForgetAfter + TimeSpan.FromMinutes(1));
        Assert.True(throttle.TryBegin(1));
        Assert.Equal(TimeSpan.FromMinutes(5), throttle.LockedFor(1));
    }

    [Theory]
    [InlineData("/sites/3?tab=2", "/sites/3?tab=2")]
    [InlineData("/", "/")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("/\t/evil.example", "/")]
    [InlineData("https://evil.example/", "/")]
    [InlineData("evil", "/")]
    [InlineData("\\\\evil.example", "/")]
    public void ReturnUrlMustBeLocal(string? url, string expected) => Assert.Equal(expected, LoginFlow.LocalUrl(url));

    [Fact]
    public void HttpRequestsAreRedirectedToHttpsPort()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kestrel:Endpoints:Http:Url"] = "http://0.0.0.0:5080",
            ["Kestrel:Endpoints:Https:Url"] = "https://0.0.0.0:5443",
        }).Build();
        Assert.Equal(5443, HttpsOnly.HttpsPort(config));
        Assert.False(HttpsOnly.AllowHttp(config));
        Assert.Equal(CookieSecurePolicy.Always, HttpsOnly.CookiePolicy(config));

        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "http";
        ctx.Request.Host = new HostString("leitstand.local", 5080);
        ctx.Request.Path = "/events";
        ctx.Request.QueryString = new QueryString("?site=4");
        Assert.Equal("https://leitstand.local:5443/events?site=4", HttpsOnly.RedirectUrl(ctx.Request, 5443));
        ctx.Request.Host = new HostString("[::1]:5080");
        Assert.Equal("https://[::1]:5443/events?site=4", HttpsOnly.RedirectUrl(ctx.Request, 5443));
        Assert.Equal("https://[::1]/events?site=4", HttpsOnly.RedirectUrl(ctx.Request, 443));

        var allow = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [HttpsOnly.AllowHttpKey] = "true" }).Build();
        Assert.True(HttpsOnly.AllowHttp(allow));
        Assert.Null(HttpsOnly.HttpsPort(allow));
        Assert.Equal(CookieSecurePolicy.SameAsRequest, HttpsOnly.CookiePolicy(allow));
    }

    [Theory]
    [InlineData("=SUMME(A1)", "'=SUMME(A1)")]
    [InlineData("\t=1+1", "'\t=1+1")]
    [InlineData("\r=1+1", "\"'\r=1+1\"")]
    [InlineData("Zeile\rzwei", "\"Zeile\rzwei\"")]
    [InlineData("a;b", "\"a;b\"")]
    [InlineData("sagt \"hallo\"", "\"sagt \"\"hallo\"\"\"")]
    [InlineData("Einbruch", "Einbruch")]
    [InlineData(null, "")]
    public void CsvFieldsAreEscaped(string? value, string expected) => Assert.Equal(expected, EventExport.CsvField(value));
}
