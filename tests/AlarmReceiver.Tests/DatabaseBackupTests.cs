using AlarmReceiver.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlarmReceiver.Tests;

public sealed class DatabaseBackupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"alarmreceiver-backup-{Guid.NewGuid():N}");

    public DatabaseBackupTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private AlarmDbContext Open(string file) =>
        new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);

    [Fact]
    public async Task Existing_database_is_backed_up_before_pending_migrations()
    {
        var file = Path.Combine(_dir, "alarm.db");
        var backups = Path.Combine(_dir, "backups");
        await using var db = Open(file);
        var all = db.Database.GetMigrations().ToList();
        await db.GetService<IMigrator>().MigrateAsync(all[^2]);

        var backup = await DatabaseInitializer.BackupBeforeMigrationAsync(db, backups, NullLogger.Instance);

        Assert.NotNull(backup);
        Assert.True(File.Exists(backup));
        Assert.Contains(all[^1], Path.GetFileName(backup));
        await using (var copy = Open(backup))
        {
            Assert.Equal(all.Count - 1, (await copy.Database.GetAppliedMigrationsAsync()).Count());
        }

        // nach der Migration ist keine weitere Sicherung nötig
        await db.Database.MigrateAsync();
        Assert.Null(await DatabaseInitializer.BackupBeforeMigrationAsync(db, backups, NullLogger.Instance));
        Assert.Single(Directory.GetFiles(backups));
    }

    [Fact]
    public async Task New_database_is_not_backed_up()
    {
        await using var db = Open(Path.Combine(_dir, "neu.db"));
        Assert.Null(await DatabaseInitializer.BackupBeforeMigrationAsync(db, Path.Combine(_dir, "backups"), NullLogger.Instance));
        Assert.False(Directory.Exists(Path.Combine(_dir, "backups")));
    }
}
