using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using static AlarmReceiver.Core.Services.AtypicalArmDetector;

namespace AlarmReceiver.Tests;

public class AtypicalArmTests
{
    private static readonly DateTime T0 = new(2026, 10, 5, 18, 0, 0, DateTimeKind.Utc);

    /// <summary>Folge aus (Minuten ab T0, scharf?) für Objekt 1, Linie 2; Id = Index + 1.</summary>
    private static List<ArmEvent> Seq(params (double Min, bool Armed)[] steps) =>
        [.. steps.Select((s, i) => new ArmEvent(i + 1, 1, 2, s.Armed, T0.AddMinutes(s.Min)))];

    [Fact]
    public void Arm_disarm_rearm_is_atypical_arm()
    {
        var ev = Seq((0, true), (10, false), (25, true));
        Assert.Equal(new long[] { 1, 2, 3 }, Find(ev, arm: true).Order());
        Assert.Empty(Find(ev, arm: false));
    }

    [Theory]
    [InlineData(1, 10)]     // genau 1 Minute scharf: nicht „mehr als eine Minute“
    [InlineData(0.5, 10)]   // Fehlbedienung, sofort wieder unscharf
    [InlineData(60, 10)]    // genau 60 Minuten scharf
    [InlineData(90, 10)]
    [InlineData(10, 30)]    // erneute Scharfschaltung erst nach 30 Minuten
    public void Arm_pattern_outside_limits_is_ignored(double armedMinutes, double disarmedMinutes)
    {
        var ev = Seq((0, true), (armedMinutes, false), (armedMinutes + disarmedMinutes, true));
        Assert.Empty(Find(ev, arm: true));
    }

    [Fact]
    public void Disarm_arm_redisarm_is_atypical_disarm()
    {
        var ev = Seq((0, false), (59, true), (59 + 59, false));
        Assert.Equal(new long[] { 1, 2, 3 }, Find(ev, arm: false).Order());

        Assert.Empty(Find(Seq((0, false), (20, true), (80, false)), arm: false)); // 60 Minuten scharf
        Assert.Empty(Find(Seq((0, false), (1, true), (5, false)), arm: false));   // nur 1 Minute unscharf
    }

    [Fact]
    public void Repeated_state_messages_are_not_changes()
    {
        // zweite Scharfmeldung (z. B. Blockstatus) verlängert nicht, maßgeblich ist die erste
        var ev = Seq((0, true), (5, true), (10, false), (12, false), (20, true));
        Assert.Equal(new long[] { 1, 3, 5 }, Find(ev, arm: true).Order());
    }

    [Fact]
    public void Lines_and_sites_are_evaluated_separately()
    {
        ArmEvent[] ev =
        [
            new(1, 1, 2, true, T0),
            new(2, 1, 3, false, T0.AddMinutes(10)),  // anderer Bereich
            new(3, 2, 2, true, T0.AddMinutes(20)),   // anderes Objekt
            new(4, 1, 2, false, T0.AddMinutes(30)),
            new(5, 1, 2, true, T0.AddMinutes(40)),
        ];
        Assert.Equal(new long[] { 1, 4, 5 }, Find(ev, arm: true).Order());
    }

    [Fact]
    public async Task Query_filters_atypical_events_including_sequences_across_date_boundary()
    {
        var file = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options;
        try
        {
            await using (var db = new AlarmDbContext(options))
            {
                await db.Database.MigrateAsync();
                var site = new Site { Name = "Lager Nord" };
                db.Sites.Add(site);
                await db.SaveChangesAsync();
                var midnight = new DateTime(2026, 10, 6, 0, 0, 0, DateTimeKind.Utc);
                AlarmEvent E(EventKind kind, double minutes) =>
                    new() { SiteId = site.Id, SiteName = site.Name, LineNumber = 2, Kind = kind, ReceivedUtc = midnight.AddMinutes(minutes) };
                db.Events.AddRange(
                    E(EventKind.Armed, -20),        // Vortag, gehört zur Folge
                    E(EventKind.Disarmed, 10),
                    E(EventKind.LineActivated, 12), // andere Meldung, nicht im Ergebnis
                    E(EventKind.Armed, 30),
                    E(EventKind.Disarmed, 600));    // normale Unscharfschaltung am Morgen
                await db.SaveChangesAsync();
            }

            await using (var db = new AlarmDbContext(options))
            {
                var query = new EventQuery { From = new DateOnly(2026, 10, 6), To = new DateOnly(2026, 10, 6), Category = EventCategory.AtypicalArm };
                var result = await (await query.ApplyAsync(db.Events, TimeZoneInfo.Utc)).ToListAsync();
                Assert.Equal(new[] { EventKind.Armed, EventKind.Disarmed }, result.Select(e => e.Kind));

                query.Category = EventCategory.AtypicalDisarm;
                Assert.Empty(await (await query.ApplyAsync(db.Events, TimeZoneInfo.Utc)).ToListAsync());
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }
}
