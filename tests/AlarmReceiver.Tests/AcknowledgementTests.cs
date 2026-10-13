using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

/// <summary>Quittierung von Auslösungen und Zeitfensterverletzungen, speichernde Linien.</summary>
public sealed class AcknowledgementTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 13, 20, 0, 0, TimeSpan.Zero)); // Dienstag, nach 18 Uhr
    private readonly AuditActor _operator = new("wache", "10.0.0.7");
    private IDbContextFactory<AlarmDbContext> _factory = default!;
    private AlarmProcessor _processor = default!;
    private int _siteId;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plain) => plain;
        public string Unprotect(string protectedValue) => protectedValue;
    }

    public async Task InitializeAsync()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        _factory = new DbFactory(_dbFile);
        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            var site = new Site { Name = "Lager Nord", IdentNumber = "123456" };
            var area = new ArmArea
            {
                Site = site, Number = 1, Name = "Lager", ArmMonitoringEnabled = true, ArmMonitoringToleranceMinutes = 0,
                Schedule = [.. Enum.GetValues<DayOfWeek>().Select(d => new ArmScheduleEntry
                {
                    Site = site, Kind = ScheduleDayKind.Weekday, DayOfWeek = d, Mode = ArmWindowMode.Window,
                    DisarmFrom = new TimeOnly(7, 0), ArmBy = new TimeOnly(18, 0),
                })],
            };
            site.Areas = [area];
            site.Lines =
            [
                new Line { Number = 0, Type = LineType.Fault, Text = "Störung ÜE" },
                new Line { Number = 1, Type = LineType.Burglary, Text = "Einbruch Halle", Area = area },
                new Line { Number = 2, Type = LineType.ArmState, Text = "Scharfschaltung", Area = area },
                new Line { Number = 3, Type = LineType.HoldUp, Text = "Überfall Kasse", Latching = true },
                new Line { Number = 4, Type = LineType.General, Text = "Info", Latching = true },
                new Line { Number = 7, Type = LineType.Shutdown, Text = "Notschärfung", Latching = true },
            ];
            db.Sites.Add(site);
            await db.SaveChangesAsync();
            _siteId = site.Id;
        }

        var directory = new TransmitterDirectory(_factory, new PlainProtector(), new ConfigurationSignal(), NullLogger<TransmitterDirectory>.Instance);
        _processor = new AlarmProcessor(_factory, directory, new LiveUpdates(), _time, new PlainProtector(), NullLogger<AlarmProcessor>.Instance);
        await _processor.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _processor.StopAsync(default);
        _processor.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
    }

    private Task SubmitAsync(params LineSignal[] signals) =>
        _processor.SubmitAsync(new IncomingMessage("vds2465", _siteId, PathRole.Primary, "10.0.0.1:5000", null, false, signals, "00"), default);

    private async Task<Line> LineAsync(int number)
    {
        await using var db = _factory.CreateDbContext();
        return await db.Lines.AsNoTracking().SingleAsync(l => l.SiteId == _siteId && l.Number == number);
    }

    [Fact]
    public async Task Acknowledged_alarm_keeps_its_state_but_no_longer_needs_attention()
    {
        await SubmitAsync(new LineSignal(1, true, null, null, "Einbruch"));
        var line = await LineAsync(1);
        Assert.True(line.IsActive);
        Assert.True(AlarmProcessor.NeedsAcknowledgement(line));

        Assert.Null(await _processor.AcknowledgeAsync(_siteId, null, _operator));

        line = await LineAsync(1);
        Assert.True(line.IsActive); // bleibt in der Auslösefarbe
        Assert.False(AlarmProcessor.NeedsAcknowledgement(line));
        await using var db = _factory.CreateDbContext();
        var ack = await db.Events.SingleAsync(e => e.Kind == EventKind.Acknowledged);
        Assert.Equal((1, EventSeverity.Normal), (ack.LineNumber!.Value, ack.Severity));
        Assert.Contains("Quittiert von wache: Linie 1 „Einbruch Halle“", ack.Details);
        Assert.Contains("Linie 1 quittiert", (await db.Audit.SingleAsync()).Action);

        Assert.Equal("Es liegt nichts zum Quittieren vor.", await _processor.AcknowledgeAsync(_siteId, null, _operator));
    }

    [Fact]
    public async Task New_activation_is_signalled_again()
    {
        await SubmitAsync(new LineSignal(1, true, null, null, "Einbruch"));
        await _processor.AcknowledgeAsync(_siteId, 1, _operator);

        // erneute Auslösung, während die Linie noch ausgelöst ist
        await SubmitAsync(new LineSignal(1, true, null, null, "Einbruch"));
        Assert.True(AlarmProcessor.NeedsAcknowledgement(await LineAsync(1)));
    }

    [Fact]
    public async Task Restore_of_normal_line_ends_signalling_without_acknowledgement()
    {
        await SubmitAsync(new LineSignal(1, true, null, null, "Einbruch"));
        await SubmitAsync(new LineSignal(1, false, null, null, "Einbruch Ende"));
        var line = await LineAsync(1);
        Assert.False(line.IsActive);
        Assert.False(line.Unacknowledged);
    }

    [Fact]
    public async Task Latching_line_stays_active_until_acknowledged()
    {
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));

        var line = await LineAsync(3);
        Assert.True(line.IsActive);
        Assert.True(line.ResetPending);
        Assert.True(AlarmProcessor.NeedsAcknowledgement(line));
        await using (var db = _factory.CreateDbContext())
            Assert.Contains("bleibt bis zur Quittierung", (await db.Events.SingleAsync(e => e.Kind == EventKind.LineRestored)).Details);

        // Zustandsabgleich mit „Ruhe“ ändert nichts und wird nicht protokolliert
        await SubmitAsync(new LineSignal(3, false, null, null, "Blockstatus", StatusOnly: true));
        Assert.True((await LineAsync(3)).IsActive);

        // erneute Auslösung vor der Quittierung: Rücksetzung verworfen, wieder signalisiert
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        line = await LineAsync(3);
        Assert.False(line.ResetPending);
        Assert.True(line.Unacknowledged);

        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));
        Assert.Null(await _processor.AcknowledgeAsync(_siteId, 3, _operator));
        line = await LineAsync(3);
        Assert.False(line.IsActive);
        Assert.False(line.ResetPending);
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Contains("(jetzt in Ruhe)", (await db.Events.SingleAsync(e => e.Kind == EventKind.Acknowledged)).Details);
            Assert.Equal(2, await db.Events.CountAsync(e => e.Kind == EventKind.LineRestored)); // kein Eintrag durch den Abgleich
        }
    }

    [Fact]
    public async Task Latching_line_acknowledged_while_active_resets_normally_afterwards()
    {
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        await _processor.AcknowledgeAsync(_siteId, null, _operator);
        Assert.True((await LineAsync(3)).IsActive);

        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));
        var line = await LineAsync(3);
        Assert.False(line.IsActive);
        Assert.False(line.ResetPending);
    }

    [Fact]
    public async Task Momentary_message_on_latching_line_is_held_until_acknowledged()
    {
        await SubmitAsync(new LineSignal(7, true, null, "Melder 3 abgeschaltet", "Abschaltung", MessageCode: 0x51, IsInformation: true));
        var line = await LineAsync(7);
        Assert.True(line.IsActive);
        Assert.True(line.ResetPending);
        Assert.True(AlarmProcessor.NeedsAcknowledgement(line));

        await _processor.AcknowledgeAsync(_siteId, 7, _operator);
        Assert.False((await LineAsync(7)).IsActive);
    }

    [Fact]
    public async Task General_messages_are_neither_signalled_nor_latched()
    {
        await SubmitAsync(new LineSignal(4, true, null, null, "Info"));
        Assert.False(AlarmProcessor.NeedsAcknowledgement(await LineAsync(4)));
        await SubmitAsync(new LineSignal(4, false, null, null, "Info Ende"));
        Assert.False((await LineAsync(4)).IsActive);
    }

    [Fact]
    public async Task Arm_window_violation_can_be_acknowledged_and_ends_with_arming()
    {
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf")); // 20 Uhr: unscharf außerhalb des Fensters
        var line = await LineAsync(2);
        Assert.True(line.ArmViolation);
        Assert.True(AlarmProcessor.NeedsAcknowledgement(line));

        Assert.Null(await _processor.AcknowledgeAsync(_siteId, null, _operator));
        line = await LineAsync(2);
        Assert.True(line.ArmViolation); // bleibt rot bis zur Scharfschaltung
        Assert.False(AlarmProcessor.NeedsAcknowledgement(line));

        await SubmitAsync(new LineSignal(2, true, true, null, "scharf"));
        line = await LineAsync(2);
        Assert.False(line.ArmViolation);
        Assert.False(line.Unacknowledged);

        // erneute Verletzung wird erneut signalisiert
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf"));
        Assert.True(AlarmProcessor.NeedsAcknowledgement(await LineAsync(2)));
    }

    [Fact]
    public async Task Line_0_fault_is_acknowledged_and_new_condition_signals_again()
    {
        await SubmitAsync(new LineSignal(0, true, null, "Netz", "Netzstörung", IsDeviceMessage: true, DeviceCondition: "net"));
        await _processor.AcknowledgeAsync(_siteId, null, _operator);
        Assert.False(AlarmProcessor.NeedsAcknowledgement(await LineAsync(0)));

        await SubmitAsync(new LineSignal(0, true, null, "Akku", "Akkustörung", IsDeviceMessage: true, DeviceCondition: "battery"));
        Assert.True(AlarmProcessor.NeedsAcknowledgement(await LineAsync(0)));

        // Rücksetzung nur einer Störung signalisiert nicht erneut
        await _processor.AcknowledgeAsync(_siteId, null, _operator);
        await SubmitAsync(new LineSignal(0, false, null, "Netz", "Netz wieder da", IsDeviceMessage: true, DeviceCondition: "net"));
        var line = await LineAsync(0);
        Assert.True(line.IsActive);
        Assert.False(AlarmProcessor.NeedsAcknowledgement(line));
    }

    [Fact]
    public async Task Turning_off_latching_applies_a_pending_reset()
    {
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));

        var admin = new SiteAdminService(_factory, new PlainProtector(), new ConfigurationSignal(), _time);
        await using (var db = _factory.CreateDbContext())
        {
            var lines = await db.Lines.AsNoTracking().Where(l => l.SiteId == _siteId).ToListAsync();
            lines.Single(l => l.Number == 3).Latching = false;
            lines.Single(l => l.Number == 2).Latching = true; // Scharf/Unscharf-Linien sind nie speichernd
            Assert.Null(await admin.SaveLinesAsync(_siteId, lines, _operator));
        }
        Assert.False((await LineAsync(3)).IsActive);
        Assert.False((await LineAsync(2)).Latching);
    }
}
