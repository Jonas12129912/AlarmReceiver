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
                Name = "Lager Nord", IdentNumber = "123456",
                Contacts = [new Contact { Name = "Wache", Email = "wache@example.org" }],
                Paths =
                [
                    new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.Standing, TestIntervalSeconds = 3600, StandingTimeoutSeconds = 30 },
                    new TransmissionPath { Role = PathRole.Secondary, Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 86400, TestIntervalPrimaryFailedSeconds = 600, TestToleranceSeconds = 0 },
                ],
            };
            // Bereich 1: unscharf zulässig 07–18 Uhr; Bereich 2 (Büro): zusätzlich muss unscharf 09–17 Uhr
            _area1 = new ArmArea
            {
                Site = site, Number = 1, Name = "Lager", ArmMonitoringEnabled = true, ArmMonitoringToleranceMinutes = 0,
                Schedule = [.. Week(site, mustDisarm: false)],
            };
            _area2 = new ArmArea
            {
                Site = site, Number = 2, Name = "Büro", ArmMonitoringEnabled = true, ArmMonitoringToleranceMinutes = 0,
                Schedule = [.. Week(site, mustDisarm: true)],
            };
            site.Areas = [_area1, _area2];
            site.Lines =
            [
                new Line { Number = 1, Type = LineType.Alarm, Text = "Einbruch Halle", Area = _area1 },
                new Line { Number = 2, Type = LineType.ArmState, Text = "Scharfschaltung", Area = _area1 },
                new Line { Number = 3, Type = LineType.ArmState, Text = "Scharfschaltung Büro", Area = _area2 },
                new Line { Number = 4, Type = LineType.Fault, Text = "Netzstörung" },
            ];
            db.Sites.Add(site);
            await db.SaveChangesAsync();
            _siteId = site.Id;
            _contactId = site.Contacts[0].Id;
            db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, Category = NotificationCategory.Line, LineId = site.Lines[0].Id, ContactId = _contactId, OnActivation = true, OnRestore = true });
            foreach (var cat in new[] { NotificationCategory.PathPrimary, NotificationCategory.PathSecondary, NotificationCategory.TotalFailure, NotificationCategory.Device })
                db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, Category = cat, ContactId = _contactId, OnActivation = true });
            db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, Category = NotificationCategory.ArmWindow, AreaId = _area2.Id, ContactId = _contactId, OnActivation = true, OnRestore = true });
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

    private ArmArea _area1 = default!, _area2 = default!;
    private int _contactId;

    private static IEnumerable<ArmScheduleEntry> Week(Site site, bool mustDisarm) =>
        Enum.GetValues<DayOfWeek>().Select(d => new ArmScheduleEntry
        {
            Site = site, Kind = ScheduleDayKind.Weekday, DayOfWeek = d, Mode = ArmWindowMode.Window,
            DisarmFrom = new TimeOnly(7, 0), ArmBy = new TimeOnly(18, 0),
            MustDisarmFrom = mustDisarm ? new TimeOnly(9, 0) : null, MustDisarmUntil = mustDisarm ? new TimeOnly(17, 0) : null,
        });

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
        Assert.Equal(EventSeverity.Alarm, ev.Severity);
        Assert.Equal("SB 1 Lager", ev.AreaName);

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
    public async Task Emergency_arming_on_its_own_line_notifies_like_the_line_but_keeps_it_at_rest()
    {
        // Notschärfung: Zentrale meldet Abschaltung 51H auf der frei gewählten Linie 7, ohne spätere Rücksetzung
        int lineId;
        await using (var db = _factory.CreateDbContext())
        {
            var notschaerfung = new Line { SiteId = _siteId, Number = 7, Type = LineType.Shutdown, Text = "Notschärfung" };
            db.Lines.Add(notschaerfung);
            await db.SaveChangesAsync();
            lineId = notschaerfung.Id;
            db.NotificationRules.Add(new NotificationRule { SiteId = _siteId, Category = NotificationCategory.Line, LineId = lineId, ContactId = _contactId, OnActivation = true });
            await db.SaveChangesAsync();
        }

        await SubmitAsync(new LineSignal(7, true, null, "Melder 3 abgeschaltet", "Linie 7: Abschaltung", MessageCode: 0x51, IsInformation: true));
        _time.Advance(TimeSpan.FromHours(1));
        await SubmitAsync(new LineSignal(7, true, null, "Melder 4 abgeschaltet", "Linie 7: Abschaltung", MessageCode: 0x51, IsInformation: true));

        await using (var db = _factory.CreateDbContext())
        {
            var line = await db.Lines.SingleAsync(l => l.Id == lineId);
            Assert.False(line.IsActive); // bleibt in Ruhe, obwohl keine Rücksetzung kommt
            Assert.Equal("Melder 4 abgeschaltet", line.LastTransmittedText);

            var events = await db.Events.Where(e => e.LineNumber == 7).OrderBy(e => e.Id).ToListAsync();
            Assert.Equal(2, events.Count);
            Assert.All(events, e => Assert.Equal((EventKind.LineActivated, EventSeverity.Fault, "Notschärfung"), (e.Kind, e.Severity, e.ConfiguredText!)));

            // je Notschärfung eine Benachrichtigung über die Regel der Linie, keine über „Gerätemeldungen“
            var mails = await db.Outbox.Where(o => o.Event!.LineNumber == 7).ToListAsync();
            Assert.Equal(events.Select(e => (long?)e.Id), mails.Select(m => m.EventId));
            Assert.Equal(0, await db.Events.CountAsync(e => e.Kind == EventKind.DeviceMessage));
        }
    }

    [Fact]
    public async Task Shutdown_on_an_alarm_line_does_not_leave_it_active()
    {
        // Abschaltung auf einer Einbruchlinie: Ereignis wie die Linie (Alarm), aber kein dauerhaft ausgelöster Zustand
        await SubmitAsync(new LineSignal(1, true, null, null, "Linie 1: Abschaltung", MessageCode: 0x51, IsInformation: true));

        await using var db = _factory.CreateDbContext();
        Assert.False((await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 1)).IsActive);
        Assert.Equal(1, await db.Events.CountAsync(e => e.Kind == EventKind.LineActivated && e.LineNumber == 1));
    }

    [Fact]
    public async Task Shutdown_on_an_unknown_line_is_neutral()
    {
        await SubmitAsync(new LineSignal(42, true, null, null, "Linie 42: Abschaltung", MessageCode: 0x51, IsInformation: true));

        await using var db = _factory.CreateDbContext();
        var ev = await db.Events.SingleAsync(e => e.Kind == EventKind.UnknownLine);
        Assert.Equal(EventSeverity.Normal, ev.Severity);
    }

    [Fact]
    public async Task Administrator_can_reset_an_active_line_without_notification()
    {
        var admin = new AuditActor("tkoch", "10.0.0.5");
        await SubmitAsync(new LineSignal(1, true, null, "Bewegungsmelder 3", "Einbruch"));
        Assert.Null(await _processor.ResetLineAsync(_siteId, 1, admin));

        await using var db = _factory.CreateDbContext();
        Assert.False((await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 1)).IsActive);
        var restored = await db.Events.SingleAsync(e => e.Kind == EventKind.LineRestored);
        Assert.Equal(("Manuell zurückgesetzt von tkoch", EventSeverity.Normal, "Einbruch Halle"), (restored.Details!, restored.Severity, restored.ConfiguredText!));
        Assert.Equal(1, await db.Outbox.CountAsync()); // nur die Alarmmail, keine Rücksetzungsmail

        var audit = await db.Audit.SingleAsync();
        Assert.Equal(("tkoch", "10.0.0.5", "Linien", _siteId), (audit.Actor, audit.Remote, audit.Area, audit.SiteId!.Value));
        Assert.Contains("Linie 1 „Einbruch Halle“ manuell zurückgesetzt", audit.Action);
        Assert.Contains("war ausgelöst seit", audit.Details);
    }

    [Fact]
    public async Task Reset_clears_all_conditions_of_line_0_and_refuses_arm_state_and_idle_lines()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Lines.Add(new Line { SiteId = _siteId, Number = 0, Type = LineType.Fault, Text = "Störung ÜE" });
            await db.SaveChangesAsync();
        }
        await SubmitAsync(
            new LineSignal(0, true, null, null, "Netz", IsDeviceMessage: true, DeviceCondition: "10:0:32"),
            new LineSignal(0, true, null, null, "Akku", IsDeviceMessage: true, DeviceCondition: "10:0:33"),
            new LineSignal(2, true, true, null, "scharf"));

        Assert.Null(await _processor.ResetLineAsync(_siteId, 0, AuditActor.System));
        await using (var db = _factory.CreateDbContext())
        {
            var line0 = await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 0);
            Assert.False(line0.IsActive);
            Assert.Null(line0.ActiveConditions);
            Assert.Contains("10:0:32, 10:0:33", (await db.Audit.SingleAsync()).Details);
        }

        Assert.NotNull(await _processor.ResetLineAsync(_siteId, 2, AuditActor.System)); // Scharf/Unscharf
        Assert.NotNull(await _processor.ResetLineAsync(_siteId, 4, AuditActor.System)); // bereits in Ruhe
        Assert.NotNull(await _processor.ResetLineAsync(_siteId, 99, AuditActor.System)); // gibt es nicht
    }

    [Fact]
    public async Task Shutdown_of_the_panel_does_not_hang_on_line_0()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Lines.Add(new Line { SiteId = _siteId, Number = 0, Type = LineType.Fault, Text = "Störung ÜE" });
            await db.SaveChangesAsync();
        }

        await SubmitAsync(new LineSignal(0, true, null, "Notschärfung", "Zentrale: Abschaltung", IsDeviceMessage: true,
            MessageCode: 0x51, IsInformation: true));

        await using (var db = _factory.CreateDbContext())
        {
            var line0 = await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 0);
            Assert.False(line0.IsActive);
            Assert.Null(line0.ActiveConditions);
            Assert.Equal(EventSeverity.Normal, (await db.Events.SingleAsync(e => e.Kind == EventKind.DeviceMessage)).Severity);
        }
    }

    [Fact]
    public async Task Shutdown_reset_if_sent_is_a_neutral_event_of_the_line()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Lines.Add(new Line { SiteId = _siteId, Number = 9, Type = LineType.Shutdown, Text = "Abschaltung Melder" });
            await db.SaveChangesAsync();
        }

        await SubmitAsync(new LineSignal(9, true, null, null, "Linie 9: Abschaltung", MessageCode: 0x51, IsInformation: true));
        await SubmitAsync(new LineSignal(9, false, null, null, "Linie 9: Abschaltung – Rücksetzung", MessageCode: 0xD1, IsInformation: true));

        await using var check = _factory.CreateDbContext();
        Assert.False((await check.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 9)).IsActive);
        var restored = await check.Events.SingleAsync(e => e.Kind == EventKind.LineRestored && e.LineNumber == 9);
        Assert.Equal(EventSeverity.Normal, restored.Severity);
    }

    [Theory]
    [InlineData(0x51, true)]
    [InlineData(0xD1, true)]
    [InlineData(0x52, true)]
    [InlineData(0x53, true)]
    [InlineData(0x22, false)]
    [InlineData(0x61, false)]
    public void Shutdown_reset_and_restart_are_information_in_both_protocols(byte code, bool information)
    {
        Assert.Equal(information, new AlarmReceiver.Modules.Vds2465.Protocol.VdsMessage(0x02, 0, 1, 5, 0, 0x01, code).IsInformation);
        Assert.Equal(information, new AlarmReceiver.Modules.Vds2465.SecurIp.SecurIpMessage(0, 1, 5, 0x01, code, 0, []).IsInformation);
    }

    [Fact]
    public async Task Restart_is_neutral_information_not_a_line_0_fault()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Lines.Add(new Line { SiteId = _siteId, Number = 0, Type = LineType.Fault, Text = "Störung ÜE" });
            await db.SaveChangesAsync();
        }

        // Wiederanlauf der complex: Zentrale 02H, Adr 0, Art 53 – ohne Rücksetzung
        await SubmitAsync(new LineSignal(0, true, null, "IP-Verb. 1 aufgebaut", "Zentrale: Neustart", IsDeviceMessage: true,
            MessageCode: 0x53, IsInformation: true));

        await using (var db = _factory.CreateDbContext())
        {
            var line0 = await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 0);
            Assert.False(line0.IsActive);
            Assert.Null(line0.ActiveConditions);
            var ev = await db.Events.SingleAsync(e => e.Kind == EventKind.DeviceMessage);
            Assert.Equal(EventSeverity.Normal, ev.Severity);
        }
    }

    [Fact]
    public async Task Repeated_transmission_with_same_event_counter_is_processed_once()
    {
        var sabotage = new LineSignal(1, true, null, "Sabotage", "Einbruch", MessageCode: 0x22, EventCounter: 42);
        await SubmitAsync(sabotage);
        // Quittung nicht angekommen: die ÜE wiederholt über den anderen Weg
        await _processor.SubmitAsync(new IncomingMessage("vds-securip", _siteId, PathRole.Secondary, "10.0.0.2:5000", null, false, [sabotage], "00"), default);
        // Alarmwiederholung der EMZ: neue Auslösung mit neuem Zähler
        await SubmitAsync(sabotage with { EventCounter = 43 });
        // Zähler 0 (ÜE ohne dauerhaften Zähler nach Neustart) wird nie als Wiederholung gewertet
        await SubmitAsync(sabotage with { EventCounter = 0 });
        await SubmitAsync(sabotage with { EventCounter = 0 });

        await using (var db = _factory.CreateDbContext())
            Assert.Equal(4, await db.Events.CountAsync(e => e.Kind == EventKind.LineActivated));

        _time.Advance(AlarmProcessor.DuplicateWindow + TimeSpan.FromMinutes(1));
        await SubmitAsync(sabotage);
        await using (var db = _factory.CreateDbContext())
            Assert.Equal(5, await db.Events.CountAsync(e => e.Kind == EventKind.LineActivated));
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
    public async Task Device_fault_is_yellow_and_notifies_device_row()
    {
        await SubmitAsync(new LineSignal(3, true, null, null, "Netzfehler: Störung Netz", IsDeviceMessage: true));

        await using var db = _factory.CreateDbContext();
        var ev = await db.Events.SingleAsync(e => e.Kind == EventKind.DeviceMessage);
        Assert.Equal(EventSeverity.Fault, ev.Severity);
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
            Assert.Equal(EventSeverity.Fault, failure.Severity); // redundante Aufschaltung: Störung
            Assert.Equal(0, await db.Events.CountAsync(e => e.Kind == EventKind.TotalPathFailure));
            Assert.Equal("path:" + _siteId + ":Primary", (await db.Outbox.SingleAsync()).ConditionKey);
        }

        // Sekundärweg muss jetzt binnen 10 Minuten eine Testmeldung liefern – sonst Gesamtausfall (Alarm).
        _time.Advance(TimeSpan.FromSeconds(601));
        await _processor.RunAsync(ctx => PathSupervisor.CheckAsync(ctx, _processor.StartedUtc));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.PathFailure && e.Path == PathRole.Secondary).ToListAsync());
            var total = await db.Events.SingleAsync(e => e.Kind == EventKind.TotalPathFailure);
            Assert.Equal(EventSeverity.Alarm, total.Severity);
            Assert.Equal(3, await db.Outbox.CountAsync()); // Primär-, Sekundärweg, Gesamtausfall
        }

        // Wiederaufbau der Primärverbindung hebt die Störung und den Gesamtausfall auf.
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", Guid.NewGuid(), _siteId, PathRole.Primary,
            ConnectionMode.Standing, ConnectionReportKind.Established, "10.0.0.1", _time.GetUtcNow().UtcDateTime), default);
        await using (var db = _factory.CreateDbContext())
        {
            Assert.False((await db.Paths.SingleAsync(p => p.SiteId == _siteId && p.Role == PathRole.Primary)).IsFailed);
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.PathRestored).ToListAsync());
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.TotalPathRestored).ToListAsync());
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

    [Fact]
    public async Task Non_redundant_path_failure_is_alarm_and_total_failure()
    {
        await using (var db = _factory.CreateDbContext())
        {
            await db.Paths.Where(p => p.SiteId == _siteId && p.Role == PathRole.Secondary).ExecuteDeleteAsync();
        }
        var connId = Guid.NewGuid();
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", connId, _siteId, PathRole.Primary,
            ConnectionMode.Standing, ConnectionReportKind.Established, "10.0.0.1", _time.GetUtcNow().UtcDateTime), default);
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", connId, _siteId, PathRole.Primary,
            ConnectionMode.Standing, ConnectionReportKind.Timeout, "10.0.0.1", _time.GetUtcNow().UtcDateTime), default);
        _time.Advance(TimeSpan.FromSeconds(31));
        await _processor.RunAsync(ctx => PathSupervisor.CheckAsync(ctx, _processor.StartedUtc));

        await using (var db = _factory.CreateDbContext())
        {
            Assert.Equal(EventSeverity.Alarm, (await db.Events.SingleAsync(e => e.Kind == EventKind.PathFailure)).Severity);
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.TotalPathFailure).ToListAsync());
        }
    }

    [Fact]
    public async Task Delayed_notification_is_dropped_when_restored_before_the_delay()
    {
        await using (var db = _factory.CreateDbContext())
            await db.NotificationRules.Where(r => r.Category == NotificationCategory.Line).ExecuteUpdateAsync(s => s.SetProperty(r => r.DelayMinutes, 5));

        await SubmitAsync(new LineSignal(1, true, null, null, "Einbruch"));
        await using (var db = _factory.CreateDbContext())
        {
            var pending = await db.Outbox.SingleAsync();
            Assert.Equal(_time.GetUtcNow().UtcDateTime.AddMinutes(5), pending.DelayedUntilUtc);
            Assert.Equal(pending.DelayedUntilUtc, pending.NextAttemptUtc);
        }

        _time.Advance(TimeSpan.FromMinutes(2));
        await SubmitAsync(new LineSignal(1, false, null, null, "Einbruch"));
        await using (var db = _factory.CreateDbContext())
        {
            var mails = await db.Outbox.ToListAsync();
            var dropped = Assert.Single(mails); // keine Rücksetzmeldung
            Assert.True(dropped.Abandoned);
        }

        // Nach Ablauf der Verzögerung bleibt die Meldung bestehen, die Rücksetzung wird gemeldet.
        await SubmitAsync(new LineSignal(1, true, null, null, "Einbruch"));
        _time.Advance(TimeSpan.FromMinutes(6));
        await SubmitAsync(new LineSignal(1, false, null, null, "Einbruch"));
        await using (var db = _factory.CreateDbContext())
        {
            var open = await db.Outbox.Where(o => !o.Abandoned).ToListAsync();
            Assert.Equal(2, open.Count);
            Assert.Contains(open, o => o.DelayedUntilUtc is null); // Rücksetzung ohne Verzögerung
        }
    }

    private async Task EnableCollectAsync()
    {
        await using var db = _factory.CreateDbContext();
        await db.Contacts.ExecuteUpdateAsync(s => s.SetProperty(x => x.CollectAlarms, true));
    }

    [Fact]
    public async Task Collected_alarms_extend_wait_and_list_all_messages()
    {
        await EnableCollectAsync();
        var start = _time.GetUtcNow().UtcDateTime;
        await SubmitAsync(new LineSignal(1, true, null, "BWM 1", "Einbruch"));
        await using (var db = _factory.CreateDbContext())
        {
            var mail = await db.Outbox.SingleAsync();
            Assert.Equal(start.AddSeconds(90), mail.NextAttemptUtc);
            Assert.Equal(start, mail.CollectStartUtc);
        }

        _time.Advance(TimeSpan.FromSeconds(30));
        await SubmitAsync(new LineSignal(1, false, null, "BWM 1", "Einbruch")); // Rücksetzung: eigene Benachrichtigung
        await SubmitAsync(new LineSignal(1, true, null, "BWM 2", "Einbruch"));
        _time.Advance(TimeSpan.FromSeconds(30));
        await SubmitAsync(new LineSignal(1, false, null, "BWM 2", "Einbruch"), new LineSignal(1, true, null, "BWM 3", "Einbruch"));

        await using (var db = _factory.CreateDbContext())
        {
            var mails = await db.Outbox.OrderBy(o => o.Id).ToListAsync();
            var collected = Assert.Single(mails, o => o.CollectStartUtc is not null);
            var restores = mails.Where(o => o.CollectStartUtc is null).ToList();
            Assert.Equal(2, restores.Count); // Rücksetzungen einzeln, bis zum Versand der Sammelbenachrichtigung zurückgehalten
            Assert.All(restores, r => Assert.Equal(collected.Id, r.HeldByOutboxId));
            Assert.Equal(start.AddSeconds(90 + 15 + 15), collected.NextAttemptUtc);
            Assert.Contains("3 Meldungen", collected.Subject);
            Assert.True(collected.IsHtml);
            Assert.Contains("3 ×  Einbruch Halle", HtmlText.ToText(collected.Body));
            Assert.Contains("BWM 1", collected.Body);
            Assert.Contains("BWM 3", collected.Body);
            Assert.DoesNotContain("weitere", collected.Body);
            Assert.True(collected.Body.IndexOf("Zusammenfassung") < collected.Body.IndexOf("BWM 1"));
        }
    }

    [Fact]
    public async Task Collection_stops_at_240_seconds_with_hint_and_then_starts_anew()
    {
        await EnableCollectAsync();
        var start = _time.GetUtcNow().UtcDateTime;
        for (int i = 0; i < 12; i++)
        {
            await SubmitAsync(new LineSignal(1, true, null, $"BWM {i}", "Einbruch"));
            await SubmitAsync(new LineSignal(1, false, null, $"BWM {i}", "Einbruch"));
            _time.Advance(TimeSpan.FromSeconds(5));
        }
        await using (var db = _factory.CreateDbContext())
        {
            var collected = await db.Outbox.SingleAsync(o => o.CollectStartUtc != null);
            Assert.Equal(start.AddSeconds(240), collected.NextAttemptUtc);
            Assert.Contains("12 ×  Einbruch Halle", HtmlText.ToText(collected.Body));
            Assert.Contains("weitere", collected.Body);
            Assert.Contains("Meldungen vorhanden sein", collected.Body);
        }

        // kurz vor dem Versand: neue Sammlung
        _time.Advance(start.AddSeconds(239) - _time.GetUtcNow().UtcDateTime);
        await SubmitAsync(new LineSignal(1, true, null, "BWM 99", "Einbruch"));
        await using (var db = _factory.CreateDbContext())
        {
            var batches = await db.Outbox.Where(o => o.CollectStartUtc != null).OrderBy(o => o.Id).ToListAsync();
            Assert.Equal(2, batches.Count);
            Assert.DoesNotContain("BWM 99", batches[0].Body);
            Assert.Equal(_time.GetUtcNow().UtcDateTime.AddSeconds(90), batches[1].NextAttemptUtc);
            Assert.Contains("folgende Alarmmeldung", batches[1].Body);
        }
    }

    [Fact]
    public async Task Restore_is_held_only_for_collecting_contact_until_batch_is_sent()
    {
        await using (var db = _factory.CreateDbContext())
        {
            var direct = new Contact { SiteId = _siteId, Name = "Leitung", Email = "leitung@example.org", SortOrder = 1 };
            db.Contacts.Add(direct);
            await db.SaveChangesAsync();
            var line1 = await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 1);
            db.NotificationRules.Add(new NotificationRule { SiteId = _siteId, Category = NotificationCategory.Line, LineId = line1.Id, ContactId = direct.Id, OnActivation = true, OnRestore = true });
            await db.SaveChangesAsync();
            await db.Contacts.Where(c => c.Id == _contactId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CollectAlarms, true));
        }

        await SubmitAsync(new LineSignal(1, true, null, "BWM 1", "Einbruch"));
        _time.Advance(TimeSpan.FromSeconds(10));
        await SubmitAsync(new LineSignal(1, false, null, "BWM 1", "Einbruch"));

        await using (var db = _factory.CreateDbContext())
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var leitung = await db.Outbox.Where(o => o.Recipient == "leitung@example.org").ToListAsync();
            Assert.Equal(2, leitung.Count);
            Assert.All(leitung, o => Assert.Null(o.HeldByOutboxId)); // Direktbenachrichtigung wartet nicht
            var batch = await db.Outbox.SingleAsync(o => o.Recipient == "wache@example.org" && o.CollectStartUtc != null);
            var held = await db.Outbox.SingleAsync(o => o.Recipient == "wache@example.org" && o.CollectStartUtc == null);
            Assert.Equal(batch.Id, held.HeldByOutboxId);

            // fällig: Direktbenachrichtigungen ja, Sammelbenachrichtigung noch nicht, Rücksetzung zurückgehalten
            var due = await EmailSender.Due(db, now).Select(o => o.Id).ToListAsync();
            Assert.Equal(leitung.Select(o => o.Id).Order(), due.Order());

            batch.SentUtc = now.AddSeconds(80);
            await db.SaveChangesAsync();
            Assert.Contains(held.Id, await EmailSender.Due(db, now).Select(o => o.Id).ToListAsync());
        }

        // nach Versand der Sammelbenachrichtigung: Rücksetzung sofort
        await SubmitAsync(new LineSignal(1, true, null, "BWM 1", "Einbruch"));
        await using (var db = _factory.CreateDbContext())
        {
            var batches = await db.Outbox.Where(o => o.CollectStartUtc != null).ToListAsync();
            Assert.Equal(2, batches.Count);
            await db.Outbox.Where(o => o.CollectStartUtc != null).ExecuteUpdateAsync(s => s.SetProperty(x => x.SentUtc, DateTime.UtcNow));
        }
        await SubmitAsync(new LineSignal(1, false, null, "BWM 1", "Einbruch"));
        await using (var db = _factory.CreateDbContext())
        {
            var last = await db.Outbox.Where(o => o.Recipient == "wache@example.org").OrderByDescending(o => o.Id).FirstAsync();
            Assert.Null(last.HeldByOutboxId);
        }
    }

    [Fact]
    public async Task Without_collect_option_each_alarm_is_notified()
    {
        await SubmitAsync(new LineSignal(1, true, null, "BWM 1", "Einbruch"), new LineSignal(1, false, null, "BWM 1", "Einbruch"),
            new LineSignal(1, true, null, "BWM 2", "Einbruch"));
        await using var db = _factory.CreateDbContext();
        Assert.Equal(3, await db.Outbox.CountAsync(o => o.CollectStartUtc == null));
    }

    [Fact]
    public async Task Custom_template_from_database_is_used()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.NotificationTemplates.Add(new NotificationTemplate
            {
                Channel = NotificationChannel.Email, Kind = NotificationTemplateKind.LineAlarm,
                Subject = "ALARM {{Objekt}} {{Linientext}}", Body = "{{Ereignis}} – {{Text}}[[ ({{Bereich}})]]",
            });
            await db.SaveChangesAsync();
        }
        await SubmitAsync(new LineSignal(1, true, null, "BWM 1", "Einbruch"));
        await SubmitAsync(new LineSignal(1, false, null, "BWM 1", "Einbruch"));

        await using (var db = _factory.CreateDbContext())
        {
            var mails = await db.Outbox.OrderBy(o => o.Id).ToListAsync();
            Assert.Equal("ALARM Lager Nord Einbruch Halle", mails[0].Subject);
            Assert.Equal("Alarm – BWM 1 (SB 1 Lager)", HtmlText.ToText(mails[0].Body));
            Assert.StartsWith("Zurückgesetzt: Lager Nord", mails[1].Subject); // Rücksetzung: Standardvorlage
        }
    }

    [Fact]
    public async Task Paused_contact_is_not_notified()
    {
        await using (var db = _factory.CreateDbContext())
            await db.Contacts.ExecuteUpdateAsync(s => s.SetProperty(c => c.Paused, true).SetProperty(c => c.PausedUntil, new DateOnly(2026, 10, 5)));

        await SubmitAsync(new LineSignal(1, true, null, null, "Einbruch"));
        await using (var db = _factory.CreateDbContext())
            Assert.Equal(0, await db.Outbox.CountAsync());

        _time.Advance(TimeSpan.FromDays(1)); // Pause endete am Vortag
        await SubmitAsync(new LineSignal(1, false, null, null, "Einbruch"));
        await using (var db = _factory.CreateDbContext())
            Assert.Equal(1, await db.Outbox.CountAsync());
    }

    [Fact]
    public async Task Fault_line_is_yellow()
    {
        await SubmitAsync(new LineSignal(4, true, null, null, "Netz"));
        await using var db = _factory.CreateDbContext();
        var ev = await db.Events.SingleAsync(e => e.Kind == EventKind.LineActivated);
        Assert.Equal(EventSeverity.Fault, ev.Severity);
        Assert.Equal("alle Bereiche", ev.AreaName);
    }

    [Fact]
    public async Task Arming_inside_must_disarm_window_is_a_violation_of_that_area_only()
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 8, 0, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf"), new LineSignal(3, false, false, null, "unscharf"));

        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 10, 0, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(2, true, true, null, "scharf"), new LineSignal(3, true, true, null, "scharf"));

        await using (var db = _factory.CreateDbContext())
        {
            var v = await db.Events.SingleAsync(e => e.Kind == EventKind.ArmedInsideDisarmWindow);
            Assert.Equal(3, v.LineNumber); // nur Bereich 2 hat „muss unscharf“
            Assert.Equal(EventSeverity.ArmViolation, v.Severity);
            Assert.Equal("SB 2 Büro", v.AreaName);
            Assert.Equal(1, await db.Outbox.CountAsync(o => o.ConditionKey!.StartsWith("arm:")));
        }

        await SubmitAsync(new LineSignal(3, false, false, null, "unscharf"));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.ArmWindowViolationCleared).ToListAsync());
            Assert.False((await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 3)).ArmViolation);
        }
    }

    [Fact]
    public async Task Monitor_reports_not_disarmed_in_must_disarm_window()
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 8, 30, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(3, true, true, null, "scharf"));

        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 8, 59, 0, TimeSpan.Zero));
        await _processor.RunAsync(ArmWindowMonitor.CheckAsync);
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 9, 1, 0, TimeSpan.Zero));
        await _processor.RunAsync(ArmWindowMonitor.CheckAsync);
        await _processor.RunAsync(ArmWindowMonitor.CheckAsync);

        await using var db = _factory.CreateDbContext();
        Assert.Single(await db.Events.Where(e => e.Kind == EventKind.ArmWindowNotDisarmed).ToListAsync());
    }

    [Fact]
    public async Task Emz_arm_message_is_routed_by_area_not_by_address()
    {
        // complex über com2BUS: Scharf am Bedienteil kommt mit Adresse 1 (= Meldergruppe 1, hier Einbruch-Linie), Bereich 1
        await SubmitAsync(new LineSignal(1, true, true, "Berechtigung 002", "scharf", Area: 1));
        await SubmitAsync(new LineSignal(7, true, true, "Transp. ECF4A", "scharf", Area: 2));

        await using var db = _factory.CreateDbContext();
        var lines = await db.Lines.Where(l => l.SiteId == _siteId).ToDictionaryAsync(l => l.Number);
        Assert.False(lines[1].IsActive);
        Assert.True(lines[2].IsActive);
        Assert.True(lines[3].IsActive);
        Assert.Equal(0, await db.Events.CountAsync(e => e.Kind == EventKind.LineActivated));
        Assert.Equal(new int?[] { 2, 3 }, await db.Events.Where(e => e.Kind == EventKind.Armed).OrderBy(e => e.Id).Select(e => e.LineNumber).ToArrayAsync());
    }

    [Fact]
    public async Task Arm_message_never_switches_a_line_of_another_type()
    {
        await SubmitAsync(new LineSignal(1, true, true, null, "scharf")); // ohne Bereich, Adresse 1 ist eine Alarmlinie
        await using var db = _factory.CreateDbContext();
        Assert.False((await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 1)).IsActive);
        Assert.Single(await db.Events.Where(e => e.Kind == EventKind.UnknownLine && e.LineNumber == 1).ToListAsync());
    }

    [Fact]
    public async Task Status_sync_can_be_switched_off_per_site()
    {
        await using (var db = _factory.CreateDbContext())
            await db.Sites.Where(s => s.Id == _siteId).ExecuteUpdateAsync(s => s.SetProperty(x => x.StatusSyncEnabled, false));

        await SubmitAsync(new LineSignal(1, true, null, null, "Blockstatus", StatusOnly: true));
        await SubmitAsync(new LineSignal(4, true, null, null, "Netz"));

        await using (var db = _factory.CreateDbContext())
        {
            Assert.False((await db.Lines.SingleAsync(l => l.SiteId == _siteId && l.Number == 1)).IsActive);
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.LineActivated).ToListAsync()); // nur die Einzelmeldung
        }
    }

    [Fact]
    public async Task Area_wide_arm_line_is_checked_against_all_areas()
    {
        await using (var db = _factory.CreateDbContext())
            await db.Lines.Where(l => l.SiteId == _siteId && l.Number == 2).ExecuteUpdateAsync(s => s.SetProperty(l => l.AreaId, (int?)null));

        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 8, 0, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf"));
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 5, 10, 0, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(2, true, true, null, "scharf"));

        await using (var db = _factory.CreateDbContext())
        {
            var v = await db.Events.SingleAsync(e => e.Kind == EventKind.ArmedInsideDisarmWindow);
            Assert.Equal("SB 2 Büro", v.AreaName);
        }
    }
}
