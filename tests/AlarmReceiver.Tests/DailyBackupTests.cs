using System.IO.Compression;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

public sealed class DailyBackupTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"alarmreceiver-daily-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 5, 2, 30, 0, TimeSpan.Zero));
    private DbFactory _factory = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    public async Task InitializeAsync()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        Directory.CreateDirectory(Path.Combine(_dir, "keys"));
        Directory.CreateDirectory(Path.Combine(_dir, "https"));
        Directory.CreateDirectory(Path.Combine(_dir, "traces"));
        File.WriteAllText(Path.Combine(_dir, "keys", "key-1.xml"), "<key/>");
        File.WriteAllText(Path.Combine(_dir, "https", "selbstsigniert.pfx"), "pfx");
        File.WriteAllText(Path.Combine(_dir, "eventcodes.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "traces", "trace-20261005.log"), "gross");

        _factory = new DbFactory(Path.Combine(_dir, "alarmreceiver.db"));
        await using var db = _factory.CreateDbContext();
        await db.Database.MigrateAsync();
        db.Sites.Add(new Site { Name = "Lager Nord", IdentNumber = "123456" });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
        return Task.CompletedTask;
    }

    private DatabaseBackupService Service(int keep = 14) =>
        new(_factory, new BackupOptions { DataDirectory = _dir, Keep = keep }, _time, NullLogger<DatabaseBackupService>.Instance);

    [Fact]
    public async Task Backup_contains_database_key_ring_and_settings_but_no_traces()
    {
        var file = await Service().CreateAsync();

        Assert.Equal("sicherung-20261005-023000.zip", Path.GetFileName(file));
        using (var zip = ZipFile.OpenRead(file))
        {
            Assert.Equal(
                ["alarmreceiver.db", "eventcodes.json", "https/selbstsigniert.pfx", "keys/key-1.xml"],
                zip.Entries.Select(e => e.FullName).Order());
            zip.GetEntry("alarmreceiver.db")!.ExtractToFile(Path.Combine(_dir, "wiederhergestellt.db"));
        }

        await using var restored = new DbFactory(Path.Combine(_dir, "wiederhergestellt.db")).CreateDbContext();
        Assert.Equal("Lager Nord", (await restored.Sites.SingleAsync()).Name);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "backups"), "*.tmp"));
    }

    [Fact]
    public async Task Only_the_newest_backups_are_kept_migration_backups_stay()
    {
        var backups = Path.Combine(_dir, "backups");
        Directory.CreateDirectory(backups);
        File.WriteAllText(Path.Combine(backups, "vor-migration-20261001-120000-X.db"), "x");
        var service = Service(keep: 3);

        for (int i = 0; i < 5; i++)
        {
            await service.CreateAsync();
            _time.Advance(TimeSpan.FromDays(1));
        }

        Assert.Equal(
            ["sicherung-20261007-023000.zip", "sicherung-20261008-023000.zip", "sicherung-20261009-023000.zip", "vor-migration-20261001-120000-X.db"],
            Directory.GetFiles(backups).Select(Path.GetFileName).Order());
        var status = service.GetStatus();
        Assert.True(status.Enabled);
        Assert.NotNull(status.LastBackupUtc);
        Assert.Null(status.LastError);
    }

    [Theory]
    [InlineData("2026-10-05T01:00:00", "2026-10-05T02:30:00")]
    [InlineData("2026-10-05T02:30:00", "2026-10-06T02:30:00")]
    [InlineData("2026-10-05T23:59:00", "2026-10-06T02:30:00")]
    public void Next_run_is_the_next_occurrence_of_the_backup_time(string now, string expected)
    {
        var offset = TimeSpan.FromHours(2);
        var next = DatabaseBackupService.NextRun(new DateTimeOffset(DateTime.Parse(now), offset), new TimeOnly(2, 30));
        Assert.Equal(new DateTimeOffset(DateTime.Parse(expected), offset), next);
    }
}
