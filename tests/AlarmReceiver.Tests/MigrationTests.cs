using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AlarmReceiver.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-migration-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
    }

    private AlarmDbContext Open() =>
        new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={_dbFile};Pooling=False").Options);

    [Fact]
    public async Task Lines_stuck_by_a_shutdown_message_are_released()
    {
        await using var db = Open();
        await db.GetService<IMigrator>().MigrateAsync("20261007111508_AuditLog");

        // Stand vor der Korrektur: 51H hat Linie 0, die Einbruchlinie 5 und die Abschaltungslinie 9 „ausgelöst“
        var site = new Site { Name = "Lager", IdentNumber = "1" };
        site.Lines =
        [
            new Line { Number = 0, Type = LineType.Fault, IsActive = true, ActiveConditions = "02:0:51" },
            new Line { Number = 5, Type = LineType.Burglary, IsActive = true },
            new Line { Number = 6, Type = LineType.Burglary, IsActive = true },
            new Line { Number = 9, Type = LineType.Shutdown, IsActive = true },
        ];
        db.Sites.Add(site);
        await db.SaveChangesAsync();
        db.Events.AddRange(
            new AlarmEvent { SiteId = site.Id, Kind = EventKind.LineActivated, LineNumber = 5, LineType = LineType.Burglary, MessageCode = 0x51, Severity = EventSeverity.Alarm },
            new AlarmEvent { SiteId = site.Id, Kind = EventKind.LineActivated, LineNumber = 6, LineType = LineType.Burglary, MessageCode = 0x22, Severity = EventSeverity.Alarm },
            new AlarmEvent { SiteId = site.Id, Kind = EventKind.LineActivated, LineNumber = 9, LineType = LineType.Shutdown, MessageCode = 0x51, Severity = EventSeverity.Fault });
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();
        db.ChangeTracker.Clear();

        var lines = await db.Lines.Where(l => l.SiteId == site.Id).ToDictionaryAsync(l => l.Number);
        Assert.False(lines[0].IsActive);
        Assert.Null(lines[0].ActiveConditions);
        Assert.False(lines[5].IsActive);      // durch Abschaltung „ausgelöst“: freigegeben
        Assert.True(lines[6].IsActive);       // echter Einbruch bleibt ausgelöst
        Assert.False(lines[9].IsActive);      // auch eine Abschaltungslinie bleibt nicht dauerhaft ausgelöst
        var severities = await db.Events.ToDictionaryAsync(e => e.LineNumber!.Value, e => e.Severity);
        // auf Meldelinien bleibt die Einstufung nach Linienart
        Assert.Equal(EventSeverity.Alarm, severities[5]);
        Assert.Equal(EventSeverity.Alarm, severities[6]);
        Assert.Equal(EventSeverity.Fault, severities[9]);
    }
}
