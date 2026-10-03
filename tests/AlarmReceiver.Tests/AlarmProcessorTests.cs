using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

public sealed class AlarmProcessorTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 5, 8, 0, 0, TimeSpan.Zero)); // Montag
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
            var site = new Site
            {
                Name = "Lager Nord", IdentNumber = "123456", ArmMonitoringEnabled = true, ArmMonitoringToleranceMinutes = 0,
                Contacts = [new Contact { Name = "Wache", Email = "wache@example.org" }],
                Lines =
                [
                    new Line { Number = 1, Type = LineType.Alarm, Text = "Einbruch Halle" },
                    new Line { Number = 2, Type = LineType.ArmState, Text = "Scharfschaltung" },
                ],
                Paths =
                [
                    new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.Standing, TestIntervalSeconds = 3600, StandingTimeoutSeconds = 30 },
                    new TransmissionPath { Role = PathRole.Secondary, Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 86400, TestIntervalPrimaryFailedSeconds = 600, TestToleranceSeconds = 0 },
                ],
                Schedule = [.. Enum.GetValues<DayOfWeek>().Select(d => new ArmScheduleEntry
                {
                    Kind = ScheduleDayKind.Weekday, DayOfWeek = d, Mode = ArmWindowMode.Window,
                    DisarmFrom = new TimeOnly(7, 0), ArmBy = new TimeOnly(18, 0),
                })],
            };
            db.Sites.Add(site);
            await db.SaveChangesAsync();
            _siteId = site.Id;
            db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, LineId = site.Lines[0].Id, ContactId = site.Contacts[0].Id, OnActivation = true });
            db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, LineId = null, ContactId = site.Contacts[0].Id, OnActivation = true });
            await db.SaveChangesAsync();
        }

        var signal = new ConfigurationSignal();
        var directory = new TransmitterDirectory(_factory, new PlainProtector(), signal, NullLogger<TransmitterDirectory>.Instance);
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

    [Fact]
    public async Task Alarm_updates_line_stores_event_and_queues_email()
    {
        await SubmitAsync(new LineSignal(1, true, null, "Bewegungsmelder 3", "Einbruch"));

        await using var db = _factory.CreateDbContext();
        var line = await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 1);
        Assert.True(line.IsActive);
        Assert.Equal("Bewegungsmelder 3", line.LastTransmittedText);

        var ev = await db.Events.SingleAsync(e => e.Kind == EventKind.LineActivated);
        Assert.Equal("Einbruch Halle", ev.ConfiguredText);
        Assert.Equal("Bewegungsmelder 3", ev.TransmittedText);
        Assert.True(ev.IsCritical);

        var mail = await db.Outbox.SingleAsync();
        Assert.Equal("wache@example.org", mail.Recipient);
        Assert.Contains("Lager Nord", mail.Subject);
        Assert.Equal(ev.Id, mail.EventId);
    }

    [Fact]
    public async Task Device_faults_without_line_0_stay_device_messages()
    {
        await SubmitAsync(new LineSignal(0, true, null, "Störung Netz", "ÜE: Störung Netz", IsDeviceMessage: true, DeviceCondition: "10:0:32"));

        await using var db = _factory.CreateDbContext();
        Assert.Equal(1, await db.Events.CountAsync(e => e.Kind == EventKind.DeviceMessage));
        Assert.Equal(0, await db.Events.CountAsync(e => e.LineNumber == 0));
    }

    [Fact]
    public async Task Line_0_collects_device_faults_until_all_are_restored()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Lines.Add(new Line { SiteId = _siteId, Number = 0, Type = LineType.Fault, Text = "Störung ÜE" });
            await db.SaveChangesAsync();
        }
        await _processor.RunAsync(_ => Task.CompletedTask); // Konfiguration ist je Meldung frisch geladen

        LineSignal Fault(byte code, bool active, string text) =>
            new(0, active, null, text, "ÜE", IsDeviceMessage: true, MessageCode: (byte)(active ? code : code | 0x80), DeviceCondition: $"10:0:{code:X2}");

        await SubmitAsync(Fault(0x32, true, "Störung Netz"));
        await SubmitAsync(Fault(0x33, true, "Störung Akku"));
        await SubmitAsync(Fault(0x32, false, "Netz okay"));

        await using (var db = _factory.CreateDbContext())
        {
            var line0 = await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 0);
            Assert.True(line0.IsActive); // Akku noch gestört
            Assert.Equal("10:0:33", line0.ActiveConditions);
            var restored = await db.Events.SingleAsync(e => e.Kind == EventKind.LineRestored);
            Assert.Equal(0, restored.LineNumber);
            Assert.Equal("Netz okay", restored.TransmittedText);
            Assert.Contains("weiterhin 1 Störung", restored.Details);
            Assert.Equal(2, await db.Events.CountAsync(e => e.Kind == EventKind.LineActivated && e.LineNumber == 0));
        }

        await SubmitAsync(Fault(0x33, false, "Akku okay"));
        await SubmitAsync(Fault(0x33, false, "Akku okay") with { StatusOnly = true }); // Statusabgleich ohne Änderung

        await using (var db = _factory.CreateDbContext())
        {
            var line0 = await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 0);
            Assert.False(line0.IsActive);
            Assert.Null(line0.ActiveConditions);
            Assert.Equal(2, await db.Events.CountAsync(e => e.Kind == EventKind.LineRestored));
            Assert.Equal(0, await db.Events.CountAsync(e => e.Kind == EventKind.DeviceMessage));
        }
    }

    [Fact]
    public async Task Status_sync_only_records_changes()
    {
        await SubmitAsync(new LineSignal(1, true, null, null, "Blockstatus", StatusOnly: true));
        await SubmitAsync(new LineSignal(1, true, null, null, "Blockstatus", StatusOnly: true));
        await SubmitAsync(new LineSignal(77, true, null, null, "Blockstatus", StatusOnly: true));
        await SubmitAsync(new LineSignal(0, false, null, null, "Netzfehler", IsDeviceMessage: true, StatusOnly: true));

        await using var db = _factory.CreateDbContext();
        Assert.Single(await db.Events.Where(e => e.Kind == EventKind.LineActivated).ToListAsync());
        Assert.Empty(await db.Events.Where(e => e.Kind == EventKind.UnknownLine || e.Kind == EventKind.DeviceMessage).ToListAsync());
    }

    [Fact]
    public async Task Device_fault_creates_critical_event_and_notifies_system_contacts()
    {
        await SubmitAsync(new LineSignal(3, true, null, null, "Netzfehler: Störung Netz", IsDeviceMessage: true));

        await using var db = _factory.CreateDbContext();
        var ev = await db.Events.SingleAsync(e => e.Kind == EventKind.DeviceMessage);
        Assert.True(ev.IsCritical);
        Assert.Equal(1, await db.Outbox.CountAsync());
    }

    [Fact]
    public async Task Unconfigured_line_is_recorded_as_unknown()
    {
        await SubmitAsync(new LineSignal(99, true, null, null, "Einbruch"));
        await using var db = _factory.CreateDbContext();
        Assert.Single(await db.Events.Where(e => e.Kind == EventKind.UnknownLine && e.LineNumber == 99).ToListAsync());
    }

    [Fact]
    public async Task Disarm_outside_window_raises_violation_and_arming_clears_it()
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 20, 0, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf"));

        await using (var db = _factory.CreateDbContext())
        {
            Assert.True((await db.Lines.SingleAsync(l => l.Number == 2)).ArmViolation);
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.DisarmOutsideWindow).ToListAsync());
        }

        await SubmitAsync(new LineSignal(2, true, true, null, "scharf"));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.False((await db.Lines.SingleAsync(l => l.Number == 2)).ArmViolation);
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.ArmWindowViolationCleared).ToListAsync());
        }
    }

    [Fact]
    public async Task Monitor_reports_not_armed_after_window()
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 9, 0, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf"));

        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 17, 59, 0, TimeSpan.Zero));
        await _processor.RunAsync(ArmWindowMonitor.CheckAsync);
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 18, 1, 0, TimeSpan.Zero));
        await _processor.RunAsync(ArmWindowMonitor.CheckAsync);
        await _processor.RunAsync(ArmWindowMonitor.CheckAsync);

        await using var db = _factory.CreateDbContext();
        Assert.Single(await db.Events.Where(e => e.Kind == EventKind.ArmWindowNotArmed).ToListAsync());
    }

    [Fact]
    public async Task Standing_primary_failure_switches_secondary_interval()
    {
        var connId = Guid.NewGuid();
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", connId, _siteId, PathRole.Primary,
            ConnectionMode.Standing, ConnectionReportKind.Established, "10.0.0.1", _time.GetUtcNow().UtcDateTime), default);
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", connId, _siteId, PathRole.Primary,
            ConnectionMode.Standing, ConnectionReportKind.Timeout, "10.0.0.1", _time.GetUtcNow().UtcDateTime), default);

        _time.Advance(TimeSpan.FromSeconds(31));
        await _processor.RunAsync(ctx => PathSupervisor.CheckAsync(ctx, _processor.StartedUtc));

        await using (var db = _factory.CreateDbContext())
        {
            var failure = await db.Events.SingleAsync(e => e.Kind == EventKind.PathFailure);
            Assert.Equal(PathRole.Primary, failure.Path);
            Assert.Contains("10 min", failure.Details);
            Assert.Equal(1, await db.Outbox.CountAsync());
        }

        // Sekundärweg muss jetzt binnen 10 Minuten eine Testmeldung liefern.
        _time.Advance(TimeSpan.FromSeconds(601));
        await _processor.RunAsync(ctx => PathSupervisor.CheckAsync(ctx, _processor.StartedUtc));
        await using (var db = _factory.CreateDbContext())
        {
            var failures = await db.Events.Where(e => e.Kind == EventKind.PathFailure).ToListAsync();
            Assert.Contains(failures, f => f.Path == PathRole.Secondary && f.Details!.Contains("Gesamtausfall"));
        }

        // Wiederaufbau der Primärverbindung hebt die Störung auf.
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", Guid.NewGuid(), _siteId, PathRole.Primary,
            ConnectionMode.Standing, ConnectionReportKind.Established, "10.0.0.1", _time.GetUtcNow().UtcDateTime), default);
        await using (var db = _factory.CreateDbContext())
        {
            Assert.False((await db.Paths.SingleAsync(p => p.SiteId == _siteId && p.Role == PathRole.Primary)).IsFailed);
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.PathRestored).ToListAsync());
        }
    }

    [Fact]
    public async Task Close_of_superseded_connection_is_ignored()
    {
        var oldConn = Guid.NewGuid();
        var newConn = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new("vds2465", oldConn, _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, now), default);
        await _processor.ReportConnectionAsync(new("vds2465", newConn, _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, now), default);
        await _processor.ReportConnectionAsync(new("vds2465", oldConn, _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Closed, null, now), default);

        await using var db = _factory.CreateDbContext();
        Assert.True((await db.Paths.SingleAsync(p => p.SiteId == _siteId && p.Role == PathRole.Primary)).IsConnected);
    }
}
