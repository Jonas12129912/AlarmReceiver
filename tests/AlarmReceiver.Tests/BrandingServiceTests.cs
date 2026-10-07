using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Tests;

public sealed class BrandingServiceTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private BrandingService _branding = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    public async Task InitializeAsync()
    {
        var factory = new DbFactory(_dbFile);
        await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
        _branding = new BrandingService(factory, TimeProvider.System);
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Logo_and_colors_are_stored_and_change_is_signalled()
    {
        int changes = 0;
        _branding.Changed += () => changes++;
        var initial = await _branding.GetAsync();
        Assert.False(initial.CustomLogo);
        Assert.Equal("#164194", initial.Accent);

        // eigenes Logo: hier das Platzhalter-PNG als Beispiel
        Assert.Null(await _branding.SetLogoAsync(BrandingService.PlaceholderLogo, AuditActor.System));
        var custom = await _branding.GetAsync();
        Assert.True(custom.CustomLogo);
        Assert.NotEqual(initial.Version, custom.Version);

        Assert.Contains("PNG, JPEG oder GIF", await _branding.SetLogoAsync("<svg onload=alert(1)/>"u8.ToArray(), AuditActor.System));
        Assert.Contains("1 MB", await _branding.SetLogoAsync(new byte[BrandingService.MaxLogoBytes + 1], AuditActor.System));

        Assert.Null(await _branding.SaveColorsAsync("#AA0000", "222222", "#ffffff", AuditActor.System));
        var colored = await _branding.GetAsync();
        Assert.Equal(("#aa0000", "#222222"), (colored.Accent, colored.Header));
        Assert.True(colored.CustomLogo); // Farben ändern das Logo nicht
        Assert.NotNull(await _branding.SaveColorsAsync("rot", "#222222", "#ffffff", AuditActor.System));

        await _branding.RemoveLogoAsync(AuditActor.System);
        Assert.False((await _branding.GetAsync()).CustomLogo);
        Assert.Equal(3, changes);
    }
}
