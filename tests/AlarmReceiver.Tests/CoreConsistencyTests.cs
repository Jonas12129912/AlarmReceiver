using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Scheduling;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

/// <summary>
/// Zeitfensterverletzungen über mehrere Tage, speichernde Linien mit verzögerter Benachrichtigung und Zustandsabgleich,
/// Sammelbenachrichtigung nach Fehlversuch, Wegestörungen beim Verbindungsaufbau bzw. Deaktivieren, Linienänderungen
/// über die Verarbeitungswarteschlange.
/// </summary>
public sealed class CoreConsistencyTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 13, 12, 0, 0, TimeSpan.Zero)); // Dienstag
    private readonly AuditActor _operator = new("wache", "10.0.0.7");
    private readonly LiveUpdates _live = new();
    private IDbContextFactory<AlarmDbContext> _factory = default!;
    private AlarmProcessor _processor = default!;
    private int _siteId, _contactId, _area1Id;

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

    private static List<ArmScheduleEntry> Week(Site site, Func<DayOfWeek, ArmScheduleEntry> entry) =>
        [.. Enum.GetValues<DayOfWeek>().Select(d => { var e = entry(d); e.Site = site; e.Kind = ScheduleDayKind.Weekday; e.DayOfWeek = d; return e; })];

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
                    new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.Standing, TestIntervalSeconds = 600, TestToleranceSeconds = 0, PollIntervalSeconds = 5, StandingTimeoutSeconds = 30 },
                    new TransmissionPath { Role = PathRole.Secondary, Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 86400, TestToleranceSeconds = 0, PollIntervalSeconds = 5, StandingTimeoutSeconds = 30 },
                ],
            };
            // Lager: unscharf zulässig 07–18 Uhr
            var lager = new ArmArea
            {
                Site = site, Number = 1, Name = "Lager", ArmMonitoringEnabled = true, ArmMonitoringToleranceMinutes = 0,
                Schedule = Week(site, _ => new ArmScheduleEntry { Mode = ArmWindowMode.Window, DisarmFrom = new TimeOnly(7, 0), ArmBy = new TimeOnly(18, 0) }),
            };
            // Gaststätte: unscharf bis 23:55 mit 15 min Toleranz, mittwochs Ruhetag (ganztägig scharf)
            var gast = new ArmArea
            {
                Site = site, Number = 2, Name = "Gaststätte", ArmMonitoringEnabled = true, ArmMonitoringToleranceMinutes = 15,
                Schedule = Week(site, d => d == DayOfWeek.Wednesday
                    ? new ArmScheduleEntry { Mode = ArmWindowMode.Closed }
                    : new ArmScheduleEntry { Mode = ArmWindowMode.Window, DisarmFrom = new TimeOnly(7, 0), ArmBy = new TimeOnly(23, 55) }),
            };
            // Labor: muss unscharf 09–17 Uhr (Reinigung), sonst frei
            var labor = new ArmArea
            {
                Site = site, Number = 3, Name = "Labor", ArmMonitoringEnabled = true, ArmMonitoringToleranceMinutes = 0,
                Schedule = Week(site, _ => new ArmScheduleEntry { Mode = ArmWindowMode.Window, MustDisarmFrom = new TimeOnly(9, 0), MustDisarmUntil = new TimeOnly(17, 0) }),
            };
            site.Areas = [lager, gast, labor];
            site.Lines =
            [
                new Line { Number = 1, Type = LineType.Burglary, Text = "Einbruch Halle", Area = lager },
                new Line { Number = 2, Type = LineType.ArmState, Text = "Scharf Lager", Area = lager },
                new Line { Number = 3, Type = LineType.HoldUp, Text = "Überfall Kasse", Latching = true },
                new Line { Number = 5, Type = LineType.ArmState, Text = "Scharf Gaststätte", Area = gast },
                new Line { Number = 6, Type = LineType.ArmState, Text = "Scharf Labor", Area = labor },
            ];
            db.Sites.Add(site);
            await db.SaveChangesAsync();
            _siteId = site.Id;
            _contactId = site.Contacts[0].Id;
            _area1Id = lager.Id;
            foreach (var number in new[] { 1, 3 })
                db.NotificationRules.Add(new NotificationRule
                {
                    SiteId = site.Id, Category = NotificationCategory.Line, LineId = site.Lines.Single(l => l.Number == number).Id,
                    ContactId = _contactId, OnActivation = true, OnRestore = true,
                });
            db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, Category = NotificationCategory.ArmWindow, AreaId = lager.Id, ContactId = _contactId, OnActivation = true, OnRestore = true });
            await db.SaveChangesAsync();
        }

        var directory = new TransmitterDirectory(_factory, new PlainProtector(), new ConfigurationSignal(), NullLogger<TransmitterDirectory>.Instance);
        _processor = new AlarmProcessor(_factory, directory, _live, _time, new PlainProtector(), NullLogger<AlarmProcessor>.Instance);
        await _processor.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _processor.StopAsync(default);
        _processor.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
    }

    private Task SubmitAsync(params LineSignal[] signals) => SubmitAsync(PathRole.Primary, signals);

    private Task SubmitAsync(PathRole role, params LineSignal[] signals) =>
        _processor.SubmitAsync(new IncomingMessage("vds2465", _siteId, role, "10.0.0.1:5000", null, false, signals, "00"), default);

    private async Task<Line> LineAsync(int number)
    {
        await using var db = _factory.CreateDbContext();
        return await db.Lines.AsNoTracking().SingleAsync(l => l.SiteId == _siteId && l.Number == number);
    }

    private async Task<int> CountAsync(EventKind kind, int? line = null)
    {
        await using var db = _factory.CreateDbContext();
        return await db.Events.CountAsync(e => e.Kind == kind && (line == null || e.LineNumber == line));
    }

    private ArmWindowMonitor.CheckState? _armState;

    /// <summary>Prüflauf wie im Dienst: mit dem Ergebnis des vorigen Laufs.</summary>
    private async Task CheckAtAsync(int day, int hour, int minute)
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 10, day, hour, minute, 0, TimeSpan.Zero));
        await _processor.RunAsync(async ctx => _armState = await ArmWindowMonitor.CheckAsync(ctx, _armState));
    }

    private Task CheckPathsAsync() => _processor.RunAsync(ctx => PathSupervisor.CheckAsync(ctx, _processor.StartedUtc));

    // ------------------------------------------------------------ Zeitfenster über mehrere Tage

    [Fact]
    public async Task Not_armed_on_the_next_evening_is_reported_again_after_acknowledgement()
    {
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf")); // Di 12:00, zulässig
        await CheckAtAsync(13, 18, 6);
        Assert.Equal(1, await CountAsync(EventKind.ArmWindowNotArmed));
        Assert.Null(await _processor.AcknowledgeAsync(_siteId, null, _operator));

        await CheckAtAsync(13, 23, 0);
        await CheckAtAsync(14, 6, 59);
        Assert.True((await LineAsync(2)).ArmViolation); // dieselbe Verletzung dauert über Nacht an
        Assert.Equal(0, await CountAsync(EventKind.ArmWindowViolationCleared));

        await CheckAtAsync(14, 7, 0); // Mi: unscharf wieder zulässig
        var line = await LineAsync(2);
        Assert.False(line.ArmViolation);
        Assert.Equal(1, await CountAsync(EventKind.ArmWindowViolationCleared));

        await CheckAtAsync(14, 18, 6);
        line = await LineAsync(2);
        Assert.True(line.ArmViolation);
        Assert.True(AlarmProcessor.NeedsAcknowledgement(line));
        Assert.Equal(2, await CountAsync(EventKind.ArmWindowNotArmed));

        await using var db = _factory.CreateDbContext();
        var mails = await db.Outbox.Where(o => o.ConditionKey!.StartsWith("arm:")).OrderBy(o => o.Id).ToListAsync();
        Assert.Equal(3, mails.Count); // Verletzung, Ende, erneute Verletzung
    }

    [Fact]
    public async Task Permitted_period_without_check_still_ends_the_violation()
    {
        // Dienst lief am Morgen nicht: die Verletzung vom Vorabend endet trotzdem, die heutige ist eine neue
        await SubmitAsync(new LineSignal(2, false, false, null, "unscharf"));
        await CheckAtAsync(13, 18, 6);
        await _processor.AcknowledgeAsync(_siteId, null, _operator);

        await CheckAtAsync(14, 18, 6);

        Assert.Equal(2, await CountAsync(EventKind.ArmWindowNotArmed));
        Assert.Equal(1, await CountAsync(EventKind.ArmWindowViolationCleared));
        Assert.True(AlarmProcessor.NeedsAcknowledgement(await LineAsync(2)));
    }

    [Fact]
    public async Task Armed_inside_must_disarm_time_is_reported_each_day()
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 10, 14, 8, 0, 0, TimeSpan.Zero));
        await SubmitAsync(new LineSignal(6, true, true, null, "scharf"));
        await CheckAtAsync(14, 9, 0);
        Assert.Equal(1, await CountAsync(EventKind.ArmWindowNotDisarmed));
        await _processor.AcknowledgeAsync(_siteId, null, _operator);

        await CheckAtAsync(14, 16, 59);
        Assert.True((await LineAsync(6)).ArmViolation);
        await CheckAtAsync(14, 17, 0);
        Assert.False((await LineAsync(6)).ArmViolation);

        await CheckAtAsync(15, 9, 0);
        Assert.Equal(2, await CountAsync(EventKind.ArmWindowNotDisarmed));
        Assert.True(AlarmProcessor.NeedsAcknowledgement(await LineAsync(6)));
    }

    [Fact]
    public async Task Tolerance_reaches_past_midnight_into_a_closed_day_and_ends_with_the_next_window()
    {
        await SubmitAsync(new LineSignal(5, false, false, null, "unscharf"));
        await CheckAtAsync(13, 23, 59);
        await CheckAtAsync(14, 0, 5); // Mi geschlossen, Toleranz von Dienstag 23:55 + 15 min gilt noch
        Assert.Equal(0, await CountAsync(EventKind.ArmWindowNotArmed));

        await CheckAtAsync(14, 0, 10);
        Assert.Equal(1, await CountAsync(EventKind.ArmWindowNotArmed));

        // Do: Fenster ab 07:00, mit Toleranz ab 06:45 wieder zulässig
        await CheckAtAsync(15, 6, 44);
        Assert.True((await LineAsync(5)).ArmViolation);
        await CheckAtAsync(15, 6, 45);
        Assert.False((await LineAsync(5)).ArmViolation);
        Assert.Equal(1, await CountAsync(EventKind.ArmWindowViolationCleared, 5));
    }

    [Fact]
    public void Disarm_tolerance_spills_over_midnight_in_both_directions()
    {
        var tolerance = TimeSpan.FromMinutes(15);
        var late = new DaySchedule(new DateOnly(2026, 10, 13), ArmWindowMode.Window, new TimeOnly(7, 0), new TimeOnly(23, 55), "Wochenplan");
        var closed = new DaySchedule(new DateOnly(2026, 10, 14), ArmWindowMode.Closed, null, null, "Wochenplan");
        Assert.True(ArmScheduleResolver.DisarmAllowed(closed, new TimeOnly(0, 9), tolerance, previous: late));
        Assert.False(ArmScheduleResolver.DisarmAllowed(closed, new TimeOnly(0, 10), tolerance, previous: late));
        Assert.False(ArmScheduleResolver.DisarmAllowed(closed, new TimeOnly(0, 9), tolerance)); // ohne Vortag wie bisher

        var early = new DaySchedule(new DateOnly(2026, 10, 15), ArmWindowMode.Window, new TimeOnly(0, 5), new TimeOnly(8, 0), "Wochenplan");
        Assert.True(ArmScheduleResolver.DisarmAllowed(closed, new TimeOnly(23, 50), tolerance, next: early));
        Assert.False(ArmScheduleResolver.DisarmAllowed(closed, new TimeOnly(23, 49), tolerance, next: early));
    }

    // ------------------------------------------------------------ speichernde Linien

    private async Task SetDelayAsync(int line, int minutes)
    {
        await using var db = _factory.CreateDbContext();
        var id = (await LineAsync(line)).Id;
        await db.NotificationRules.Where(r => r.LineId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.DelayMinutes, minutes));
    }

    [Fact]
    public async Task Delayed_notification_of_latched_line_survives_the_reset_and_precedes_it()
    {
        await SetDelayAsync(3, 5);
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        _time.Advance(TimeSpan.FromMinutes(1));
        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));
        Assert.True((await LineAsync(3)).IsActive); // speichernd: bis zur Quittierung ausgelöst

        await using var db = _factory.CreateDbContext();
        var mails = await db.Outbox.OrderBy(o => o.Id).ToListAsync();
        Assert.Equal(2, mails.Count);
        var (activation, restore) = (mails[0], mails[1]);
        Assert.False(activation.Abandoned);
        Assert.NotNull(activation.DelayedUntilUtc);
        Assert.Equal(activation.Id, restore.HeldByOutboxId); // Rücksetzung erst nach der Auslösung

        var later = _time.GetUtcNow().UtcDateTime.AddMinutes(5);
        Assert.Equal([activation.Id], await EmailSender.Due(db, later).Select(o => o.Id).ToListAsync());
        activation.SentUtc = later;
        await db.SaveChangesAsync();
        Assert.Contains(restore.Id, await EmailSender.Due(db, later).Select(o => o.Id).ToListAsync());
    }

    [Fact]
    public async Task Acknowledging_latched_line_before_the_delay_drops_its_notifications()
    {
        await SetDelayAsync(3, 5);
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        _time.Advance(TimeSpan.FromMinutes(1));
        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));
        Assert.Null(await _processor.AcknowledgeAsync(_siteId, 3, _operator));

        Assert.False((await LineAsync(3)).IsActive);
        await using var db = _factory.CreateDbContext();
        Assert.All(await db.Outbox.ToListAsync(), o => Assert.True(o.Abandoned));
    }

    [Fact]
    public async Task Status_sync_reporting_latched_line_active_again_cancels_the_pending_reset()
    {
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));
        Assert.True((await LineAsync(3)).ResetPending);

        await SubmitAsync(new LineSignal(3, true, null, null, "Blockstatus", StatusOnly: true));
        var line = await LineAsync(3);
        Assert.True(line.IsActive);
        Assert.False(line.ResetPending);
        Assert.Equal(1, await CountAsync(EventKind.LineActivated, 3)); // kein Eintrag durch den Abgleich

        await _processor.AcknowledgeAsync(_siteId, 3, _operator);
        Assert.True((await LineAsync(3)).IsActive); // Zentrale meldet weiterhin ausgelöst
    }

    // ------------------------------------------------------------ Sammelbenachrichtigung

    [Fact]
    public async Task Collection_that_failed_once_is_not_extended()
    {
        await using (var db = _factory.CreateDbContext())
            await db.Contacts.ExecuteUpdateAsync(s => s.SetProperty(c => c.CollectAlarms, true));
        await SubmitAsync(new LineSignal(1, true, null, "BWM 1", "Einbruch"));

        // erster Versuch nach Ablauf der Sammelzeit gescheitert; die Wiederholung kann der Versand jederzeit aufgreifen
        _time.Advance(AlarmCollector.InitialWait);
        await using (var db = _factory.CreateDbContext())
        {
            var batch = await db.Outbox.SingleAsync();
            OutboxQueue.RecordFailure(batch, "SMTP-Server nicht erreichbar", false, _time.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync();
        }
        await SubmitAsync(new LineSignal(1, true, null, "BWM 2", "Einbruch"));

        await using (var db = _factory.CreateDbContext())
        {
            var batches = await db.Outbox.Where(o => o.CollectStartUtc != null).OrderBy(o => o.Id).ToListAsync();
            Assert.Equal(2, batches.Count);
            Assert.DoesNotContain("BWM 2", batches[0].Body);
            Assert.Contains("BWM 2", batches[1].Body);
        }
    }

    // ------------------------------------------------------------ Übertragungswege

    [Fact]
    public async Task Connection_does_not_restore_a_path_failed_for_missing_test_message()
    {
        var conn = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", conn, _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, now), default);
        _time.Advance(TimeSpan.FromSeconds(601));
        await CheckPathsAsync();
        Assert.Equal(1, await CountAsync(EventKind.PathFailure));

        now = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", conn, _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Closed, null, now), default);
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", Guid.NewGuid(), _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, now), default);
        _time.Advance(PathSupervisor.CheckInterval);
        await CheckPathsAsync();
        Assert.Equal(0, await CountAsync(EventKind.PathRestored)); // kein Flattern Störung/Wiederherstellung
        Assert.Equal(1, await CountAsync(EventKind.PathFailure));

        await SubmitAsync(new LineSignal(1, false, null, null, "Ruhe")); // Meldung über den Weg
        Assert.Equal(1, await CountAsync(EventKind.PathRestored));
    }

    [Fact]
    public async Task Reconnect_restores_a_path_whose_test_message_was_due_during_the_outage()
    {
        var conn = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", conn, _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, now), default);
        await SubmitAsync(new LineSignal(1, false, null, null, "Ruhe"));
        _time.Advance(TimeSpan.FromSeconds(60));
        now = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", conn, _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Closed, null, now), default);
        _time.Advance(TimeSpan.FromSeconds(31));
        await CheckPathsAsync();
        Assert.Equal(1, await CountAsync(EventKind.PathFailure)); // stehende Verbindung ausgefallen

        _time.Advance(TimeSpan.FromHours(2)); // Testintervall 600 s im Ausfall verstrichen
        await CheckPathsAsync();
        now = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", Guid.NewGuid(), _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, now), default);
        Assert.Equal(1, await CountAsync(EventKind.PathRestored));

        _time.Advance(PathSupervisor.CheckInterval);
        await CheckPathsAsync();
        Assert.Equal(1, await CountAsync(EventKind.PathFailure)); // nicht sofort wieder gestört
        _time.Advance(TimeSpan.FromSeconds(600));
        await CheckPathsAsync();
        Assert.Equal(2, await CountAsync(EventKind.PathFailure)); // Testmeldung ab Wiederaufbau ausgeblieben
    }

    [Fact]
    public async Task Disabling_a_failed_path_ends_its_downtime()
    {
        var start = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", Guid.NewGuid(), _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, start), default);
        _time.Advance(TimeSpan.FromSeconds(601));
        await CheckPathsAsync();
        _time.Advance(TimeSpan.FromHours(1) - TimeSpan.FromSeconds(601));

        var admin = new SiteAdminService(_factory, new PlainProtector(), new ConfigurationSignal(), _time, _processor);
        await using (var db = _factory.CreateDbContext())
        {
            var paths = await db.Paths.AsNoTracking().Where(p => p.SiteId == _siteId).ToListAsync();
            paths.Single(p => p.Role == PathRole.Primary).Enabled = false;
            Assert.Null(await admin.SavePathsAsync(_siteId, paths, new Dictionary<PathRole, string?>(), _operator));
        }
        _time.Advance(TimeSpan.FromHours(1));

        await using (var db = _factory.CreateDbContext())
        {
            var restored = await db.Events.SingleAsync(e => e.Kind == EventKind.PathRestored);
            Assert.Equal(("Weg deaktiviert", PathRole.Primary), (restored.Details, restored.Path));
            var availability = await PathAvailability.CalculateAsync(db, _siteId, PathRole.Primary, start, _time.GetUtcNow().UtcDateTime);
            Assert.Equal(TimeSpan.FromHours(1) - TimeSpan.FromSeconds(601), availability.Downtime);
        }
    }

    // ------------------------------------------------------------ Linienänderungen

    [Fact]
    public async Task Line_changes_run_through_the_processing_queue()
    {
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));

        var stateChanged = 0;
        _live.StateChanged += () => Interlocked.Increment(ref stateChanged);
        var admin = new SiteAdminService(_factory, new PlainProtector(), new ConfigurationSignal(), _time, _processor);
        await using (var db = _factory.CreateDbContext())
        {
            var lines = await db.Lines.AsNoTracking().Where(l => l.SiteId == _siteId).ToListAsync();
            lines.Single(l => l.Number == 3).Latching = false;
            Assert.Null(await admin.SaveLinesAsync(_siteId, lines, _operator));

            lines.Single(l => l.Number == 1).AreaId = 99_999;
            Assert.Contains("existiert nicht mehr", await admin.SaveLinesAsync(_siteId, lines, _operator));
        }

        var line = await LineAsync(3);
        Assert.False(line.IsActive);
        Assert.False(line.Latching);
        Assert.True(stateChanged > 0); // in der Warteschlange gespeichert, Übersicht aktualisiert
        Assert.Equal(_area1Id, (await LineAsync(1)).AreaId);
        await using (var db = _factory.CreateDbContext()) // übernommene Rücksetzung in der Meldungsliste
            Assert.Single(await db.Events.Where(e => e.Kind == EventKind.LineRestored && e.Details!.Contains("nicht mehr speichernd")).ToListAsync());
    }

    [Fact]
    public async Task Switching_off_latching_discards_delayed_activation_notification()
    {
        await using (var db = _factory.CreateDbContext())
        {
            var rule = await db.NotificationRules.SingleAsync(r => r.Line!.Number == 3);
            rule.DelayMinutes = 5;
            await db.SaveChangesAsync();
        }
        await SubmitAsync(new LineSignal(3, true, null, null, "Überfall"));
        await SubmitAsync(new LineSignal(3, false, null, null, "Überfall Ende"));
        Assert.True((await LineAsync(3)).ResetPending);

        var admin = new SiteAdminService(_factory, new PlainProtector(), new ConfigurationSignal(), _time, _processor);
        await using (var db = _factory.CreateDbContext())
        {
            var lines = await db.Lines.AsNoTracking().Where(l => l.SiteId == _siteId).ToListAsync();
            lines.Single(l => l.Number == 3).Latching = false;
            Assert.Null(await admin.SaveLinesAsync(_siteId, lines, _operator));
        }

        await using (var db = _factory.CreateDbContext())
        {
            var pending = await db.Outbox.Where(o => o.ConditionKey!.StartsWith("line:") && o.SentUtc == null && !o.Abandoned).ToListAsync();
            Assert.Empty(pending); // weder die verzögerte Auslösung noch die zurückgehaltene Rücksetzung geht hinaus
        }
    }

    [Fact]
    public async Task Removing_the_only_failed_path_ends_the_total_failure()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await _processor.ReportConnectionAsync(new ConnectionReport("vds2465", Guid.NewGuid(), _siteId, PathRole.Primary, ConnectionMode.Standing, ConnectionReportKind.Established, null, now), default);
        await using (var db = _factory.CreateDbContext())
        {
            await db.Paths.Where(p => p.SiteId == _siteId && p.Role == PathRole.Secondary).ExecuteDeleteAsync();
        }
        _time.Advance(TimeSpan.FromSeconds(601));
        await CheckPathsAsync();
        Assert.Equal(1, await CountAsync(EventKind.TotalPathFailure));

        var admin = new SiteAdminService(_factory, new PlainProtector(), new ConfigurationSignal(), _time, _processor);
        Assert.Null(await admin.SavePathsAsync(_siteId, [], new Dictionary<PathRole, string?>(), _operator));

        Assert.Equal(1, await CountAsync(EventKind.PathRestored));
        Assert.Equal(1, await CountAsync(EventKind.TotalPathRestored));
    }
}
