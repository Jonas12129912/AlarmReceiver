using AlarmReceiver.AppContracts;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

public sealed class AppAccessTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 9, 8, 0, 0, TimeSpan.Zero));
    private readonly AuditActor _actor = new("admin", "10.0.0.5");
    private static readonly int[] WebPorts = [5080, 5443];
    private DbFactory _factory = default!;
    private AppAccessService _service = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    private static readonly AppAccessSettings Enabled =
        new(true, 5444, "https://alarm.example.org:8443", false, null, "Leitstelle");

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        await using (var db = _factory.CreateDbContext()) await db.Database.MigrateAsync();
        _service = new AppAccessService(_factory, _time);
        await _service.LoadAsync();
        Assert.Null(await _service.SaveSettingsAsync(Enabled, _actor, WebPorts));
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    private async Task<int> AddUserAsync(string name = "mmuster", bool appAllowed = true)
    {
        await using var db = _factory.CreateDbContext();
        var user = new AppUser { UserName = name, DisplayName = "Max Muster", PasswordHash = "x", AppAccessAllowed = appAllowed, CreatedUtc = _time.GetUtcNow().UtcDateTime };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task<AppPairingResult> PairAsync(int userId, string device = "T Phone 3")
    {
        var (code, error) = await _service.CreatePairingCodeAsync(userId);
        Assert.Null(error);
        return await _service.PairAsync(code, device, "Android 15", "1.0", "192.0.2.10");
    }

    [Fact]
    public async Task Pairing_returns_a_token_that_authenticates_the_device()
    {
        var id = await AddUserAsync();
        var result = await PairAsync(id);

        Assert.Equal(AppPairingError.None, result.Error);
        Assert.StartsWith(AppApi.TokenPrefix, result.Token);
        var access = await _service.AuthenticateAsync(result.Token!, "192.0.2.11");
        Assert.Equal(("mmuster", "Max Muster", "T Phone 3"), (access!.UserName, access.DisplayName, access.DeviceName));
        Assert.Null(await _service.AuthenticateAsync(result.Token! + "x", null));
        Assert.Null(await _service.AuthenticateAsync("ar_" + result.Token![4..], null));

        var device = Assert.Single(await _service.ListAsync(id));
        Assert.NotEqual(result.Token, device.TokenHash);
        Assert.Equal("192.0.2.11", device.LastUsedFrom);
        await using var db = _factory.CreateDbContext();
        Assert.Contains(await db.Audit.Select(a => a.Action).ToListAsync(), a => a == "App „T Phone 3“ verbunden (mmuster)");
    }

    [Fact]
    public async Task A_pairing_code_works_once_and_only_for_ten_minutes()
    {
        var id = await AddUserAsync();
        var (code, _) = await _service.CreatePairingCodeAsync(id);
        Assert.Equal(AppPairingError.None, (await _service.PairAsync(code, "A", null, null, null)).Error);
        Assert.Equal(AppPairingError.InvalidCode, (await _service.PairAsync(code, "B", null, null, null)).Error);

        var (late, _) = await _service.CreatePairingCodeAsync(id);
        _time.Advance(AppAccessService.PairingCodeLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(AppPairingError.InvalidCode, (await _service.PairAsync(late, "C", null, null, null)).Error);

        // ein neuer Code macht den vorherigen ungültig
        var (first, _) = await _service.CreatePairingCodeAsync(id);
        var (second, _) = await _service.CreatePairingCodeAsync(id);
        Assert.Equal(AppPairingError.InvalidCode, (await _service.PairAsync(first, "D", null, null, null)).Error);
        Assert.Equal(AppPairingError.None, (await _service.PairAsync(second, "E", null, null, null)).Error);

        var (cancelled, _) = await _service.CreatePairingCodeAsync(id);
        _service.CancelPairingCode(cancelled!);
        Assert.Equal(AppPairingError.InvalidCode, (await _service.PairAsync(cancelled, "F", null, null, null)).Error);
        Assert.Equal(AppPairingError.InvalidCode, (await _service.PairAsync("", "G", null, null, null)).Error);
    }

    [Fact]
    public async Task At_most_three_devices_per_user()
    {
        var id = await AddUserAsync();
        for (var i = 1; i <= AppAccessService.MaxDevicesPerUser; i++) Assert.Equal(AppPairingError.None, (await PairAsync(id, $"Gerät {i}")).Error);

        var (code, error) = await _service.CreatePairingCodeAsync(id);
        Assert.Null(code);
        Assert.Contains("bereits 3 Geräte", error);

        var other = await AddUserAsync("anderer");
        Assert.Equal(AppPairingError.None, (await PairAsync(other)).Error);
        var device = (await _service.ListAsync(id))[0];
        Assert.False(await _service.RemoveAsync(device.Id, _actor, "entfernt", userId: other));   // fremdes Gerät
        Assert.True(await _service.RemoveAsync(device.Id, _actor, "entfernt", userId: id));
        Assert.Equal(AppPairingError.None, (await PairAsync(id, "Gerät 4")).Error);
    }

    [Fact]
    public async Task Disabled_users_users_without_permission_and_a_switched_off_function_are_rejected()
    {
        var id = await AddUserAsync();
        var token = (await PairAsync(id)).Token!;
        var notAllowed = await AddUserAsync("ohneapp", appAllowed: false);
        Assert.NotNull((await _service.CreatePairingCodeAsync(notAllowed)).Error);

        await SetUserAsync(id, u => u.AppAccessAllowed = false);
        Assert.Null(await _service.AuthenticateAsync(token, null));
        await SetUserAsync(id, u => { u.AppAccessAllowed = true; u.Enabled = false; });
        Assert.Null(await _service.AuthenticateAsync(token, null));
        await SetUserAsync(id, u => u.Enabled = true);
        Assert.NotNull(await _service.AuthenticateAsync(token, null));

        // Code angezeigt, dann Funktion abgeschaltet
        var (code, _) = await _service.CreatePairingCodeAsync(id);
        Assert.Null(await _service.SaveSettingsAsync(Enabled with { Enabled = false }, _actor, WebPorts));
        Assert.Null(await _service.AuthenticateAsync(token, null));
        Assert.Equal(AppPairingError.InvalidCode, (await _service.PairAsync(code, "X", null, null, null)).Error);
        Assert.NotNull((await _service.CreatePairingCodeAsync(id)).Error);
    }

    private async Task SetUserAsync(int id, Action<AppUser> change)
    {
        await using var db = _factory.CreateDbContext();
        change(await db.Users.FirstAsync(u => u.Id == id));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Devices_unused_for_180_days_are_deleted()
    {
        var id = await AddUserAsync();
        var used = (await PairAsync(id, "genutzt")).Token!;
        await PairAsync(id, "liegt in der Schublade");

        _time.Advance(TimeSpan.FromDays(100));
        Assert.NotNull(await _service.AuthenticateAsync(used, null));
        _time.Advance(TimeSpan.FromDays(81));

        Assert.Equal(1, await _service.PurgeInactiveAsync());
        Assert.Equal("genutzt", Assert.Single(await _service.ListAsync(id)).Name);
        await using var db = _factory.CreateDbContext();
        var entry = await db.Audit.OrderBy(a => a.Id).LastAsync();
        Assert.Equal(("System", "1 App-Verbindung(en) nach 180 Tagen ohne Nutzung gelöscht"), (entry.Actor, entry.Action));
        Assert.Contains("liegt in der Schublade", entry.Details);
    }

    [Fact]
    public async Task Settings_are_validated_and_survive_a_restart()
    {
        Assert.Contains("https://", await _service.SaveSettingsAsync(Enabled with { PublicUrl = "http://alarm.example.org" }, _actor, WebPorts));
        Assert.Contains("öffentliche URL", await _service.SaveSettingsAsync(Enabled with { PublicUrl = null }, _actor, WebPorts));
        Assert.Contains("Weboberfläche", await _service.SaveSettingsAsync(Enabled with { Port = 5443 }, _actor, WebPorts));
        Assert.Contains("1024", await _service.SaveSettingsAsync(Enabled with { Port = 443 }, _actor, WebPorts));
        Assert.Contains("10.0.0.300", await _service.SaveSettingsAsync(Enabled with { TrustedProxies = "10.0.0.2, 10.0.0.300" }, _actor, WebPorts));
        await using (var db = _factory.CreateDbContext())
        {
            db.Endpoints.Add(new ReceiverEndpoint { ModuleId = "vds2465", Name = "Test", Port = 4200 });
            await db.SaveChangesAsync();
        }
        Assert.Contains("Empfangsport", await _service.SaveSettingsAsync(Enabled with { Port = 4200 }, _actor, WebPorts));

        Assert.Null(await _service.SaveSettingsAsync(
            Enabled with { PublicUrl = " https://alarm.example.org/ar/ ", TrustedProxies = "10.0.0.2 ;::1", Port = 8444 }, _actor, WebPorts));
        var instance = _service.InstanceId;
        var restarted = new AppAccessService(_factory, _time);
        var s = await restarted.LoadAsync();
        Assert.Equal(("https://alarm.example.org/ar", "10.0.0.2, ::1", 8444, "Leitstelle"), (s.PublicUrl, s.TrustedProxies, s.Port, s.ServerName));
        Assert.Equal(instance, restarted.InstanceId);
        Assert.Equal(32, instance.Length);

        await using (var db = _factory.CreateDbContext())
        {
            var details = (await db.Audit.OrderBy(a => a.Id).LastAsync()).Details;
            Assert.Contains("Einstellung „App-Port“: Wert: „5444“ → „8444“", details);
            Assert.Contains("Einstellung „öffentliche URL der App“", details);
        }

        restarted.MarkStarted(5444, null);
        Assert.True(restarted.RestartRequired);
        restarted.MarkStarted(8444, "10.0.0.2, ::1");
        Assert.False(restarted.RestartRequired);
    }

    [Fact]
    public async Task Users_are_allowed_by_default_but_nothing_works_until_the_function_is_switched_on()
    {
        Assert.True(new AppUser().AppAccessAllowed);
        var fresh = new AppAccessService(new DbFactory(_dbFile + ".leer"), _time);
        await using (var db = new DbFactory(_dbFile + ".leer").CreateDbContext()) await db.Database.MigrateAsync();
        try
        {
            var s = await fresh.LoadAsync();
            Assert.False(s.Enabled);
            Assert.Equal(AppAccessSettings.DefaultPort, s.Port);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(_dbFile + ".leer");
        }
    }

    [Fact]
    public async Task Reading_the_settings_at_startup_leaves_the_database_writable()
    {
        // wie im Betrieb: gemeinsamer Cache
        var connectionString = $"Data Source={_dbFile};Cache=Shared;Default Timeout=30";
        var s = AppAccessService.ReadAtStartup(connectionString);
        Assert.Equal((true, 5444), (s.Enabled, s.Port));

        await using (var db = new AlarmDbContext(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite(connectionString).Options))
        {
            db.Settings.Add(new AppSetting { Key = "test.schreiben", Value = "1" });
            await db.SaveChangesAsync();
        }

        // ohne Datenbank (Erstinstallation): aus, und es wird keine Datei angelegt
        var missing = _dbFile + ".fehlt";
        Assert.False(AppAccessService.ReadAtStartup($"Data Source={missing};Cache=Shared").Enabled);
        Assert.False(File.Exists(missing));
    }

    [Theory]
    [InlineData("https://alarm.example.org:8443", "abc_-123", null)]
    [InlineData("https://alarm.example.org/ar", "c0de", "q83vEjRWeJ+rze8SNFZ4kA==")]
    public void The_qr_code_link_round_trips(string url, string code, string? pin)
    {
        var link = new AppPairingLink(url, code, pin);
        var uri = link.ToUri();
        Assert.StartsWith("alarmreceiver://pair?url=https%3A%2F%2F", uri);
        Assert.Equal(link, AppPairingLink.TryParse(uri));
    }

    [Theory]
    [InlineData("https://alarm.example.org")]
    [InlineData("alarmreceiver://pair?code=abc")]
    [InlineData("alarmreceiver://pair?url=http%3A%2F%2Falarm.example.org&code=abc")]
    [InlineData("alarmreceiver://other?url=https%3A%2F%2Falarm.example.org&code=abc")]
    [InlineData("")]
    public void Foreign_qr_codes_are_rejected(string text) => Assert.Null(AppPairingLink.TryParse(text));
}
