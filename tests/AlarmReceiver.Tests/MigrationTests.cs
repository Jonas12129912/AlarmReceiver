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

        // Stand vor der Korrektur: 51H hat Linie 0, die Einbruchlinie 5 und die Abschaltungslinie 9 „ausgelöst“.
        // Linien per SQL: das aktuelle Modell hat Spalten, die es auf diesem Stand noch nicht gibt.
        var site = new Site { Name = "Lager", IdentNumber = "1" };
        db.Sites.Add(site);
        await db.SaveChangesAsync();
        await InsertLineAsync(db, site.Id, 0, LineType.Fault, active: true, conditions: "02:0:51");
        await InsertLineAsync(db, site.Id, 5, LineType.Burglary, active: true);
        await InsertLineAsync(db, site.Id, 6, LineType.Burglary, active: true);
        await InsertLineAsync(db, site.Id, 9, LineType.Shutdown, active: true);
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

    /// <summary>Linie mit den Spalten, die es seit der ersten Migration gibt.</summary>
    private static Task InsertLineAsync(AlarmDbContext db, int siteId, int number, LineType type, bool active = false,
        string? conditions = null, bool armViolation = false) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO Lines (SiteId, Number, Type, Text, Enabled, IsActive, ActiveConditions, ArmViolation)
            VALUES ({siteId}, {number}, {(int)type}, {"Linie " + number}, 1, {active}, {conditions}, {armViolation})
            """);

    [Fact]
    public async Task Existing_alarms_stay_unacknowledged_after_the_update()
    {
        await using var db = Open();
        await db.GetService<IMigrator>().MigrateAsync("20261013193205_SmsGateways");
        var site = new Site { Name = "Lager", IdentNumber = "1" };
        db.Sites.Add(site);
        await db.SaveChangesAsync();
        await InsertLineAsync(db, site.Id, 1, LineType.Burglary, active: true);
        await InsertLineAsync(db, site.Id, 2, LineType.ArmState, armViolation: true);
        await InsertLineAsync(db, site.Id, 3, LineType.Burglary);

        await db.Database.MigrateAsync();
        db.ChangeTracker.Clear();

        var lines = await db.Lines.Where(l => l.SiteId == site.Id).ToDictionaryAsync(l => l.Number);
        Assert.True(lines[1].Unacknowledged);  // blinkt weiter, bis jemand quittiert
        Assert.True(lines[2].Unacknowledged);
        Assert.False(lines[3].Unacknowledged);
        Assert.All(lines.Values, l => Assert.False(l.Latching));
    }
}
