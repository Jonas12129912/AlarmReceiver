using System.Threading.Channels;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using AlarmReceiver.Core.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Kerndienst: nimmt Meldungen der Empfangsmodule entgegen und verarbeitet sie – ebenso wie die
/// Überwachungsaufgaben – strikt nacheinander in einer Warteschlange (ein Schreiber, keine Wettläufe
/// um Linien- und Wegezustände).
/// </summary>
public sealed class AlarmProcessor : BackgroundService, IAlarmCore
{
    public const string HolidayRegionSetting = "HolidayRegion";

    private readonly Channel<WorkItem> _queue = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDbContextFactory<AlarmDbContext> _dbFactory;
    private readonly TransmitterDirectory _directory;
    private readonly LiveUpdates _live;
    private readonly TimeProvider _time;
    private readonly ISecretProtector _protector;
    private readonly EventCodeCatalog? _eventCodes;
    private readonly ILogger<AlarmProcessor> _logger;
    private readonly Dictionary<(int SiteId, PathRole Role), Guid> _activeConnections = [];
    private readonly Dictionary<string, DateTime> _problemThrottle = [];

    private sealed record WorkItem(Func<WorkContext, Task> Work, TaskCompletionSource Done);

    public AlarmProcessor(IDbContextFactory<AlarmDbContext> dbFactory, TransmitterDirectory directory, LiveUpdates live,
        TimeProvider time, ISecretProtector protector, ILogger<AlarmProcessor> logger, EventCodeCatalog? eventCodes = null)
    {
        _protector = protector;
        _eventCodes = eventCodes;
        _dbFactory = dbFactory;
        _directory = directory;
        _live = live;
        _time = time;
        _logger = logger;
        StartedUtc = time.GetUtcNow().UtcDateTime;
    }

    /// <summary>Startzeit des Dienstes; Bezugspunkt für Überwachungsfristen nach einem Neustart.</summary>
    public DateTime StartedUtc { get; }

    public TimeZoneInfo TimeZone => _time.LocalTimeZone;

    /// <summary>Kontext eines Arbeitsschritts: DB-Kontext und gesammelte Ereignisse.</summary>
    public sealed class WorkContext(AlarmDbContext db, DateTime nowUtc, TimeZoneInfo tz, CancellationToken ct, EventCodeTable? eventCodes = null)
    {
        public AlarmDbContext Db { get; } = db;
        public DateTime NowUtc { get; } = nowUtc;
        public TimeZoneInfo TimeZone { get; } = tz;
        public CancellationToken Ct { get; } = ct;
        public List<AlarmEvent> Events { get; } = [];
        public bool StateChanged { get; set; }

        public AlarmEvent AddEvent(AlarmEvent e)
        {
            e.ReceivedUtc = NowUtc;
            Db.Events.Add(e);
            Events.Add(e);
            return e;
        }

        public Task NotifyAsync(Site site, AlarmEvent e, int? lineId, bool activation) =>
            NotificationPlanner.PlanAsync(Db, site, e, lineId, activation, TimeZone, NowUtc, Ct, eventCodes);
    }

    /// <summary>Führt einen Arbeitsschritt in der Verarbeitungswarteschlange aus und wartet auf die Speicherung.</summary>
    public async Task RunAsync(Func<WorkContext, Task> work, CancellationToken ct = default)
    {
        var item = new WorkItem(work, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await _queue.Writer.WriteAsync(item, ct);
        await item.Done.Task.WaitAsync(ct);
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _directory.ReloadAsync(cancellationToken);

        // Nach einem Neustart bestehen keine Verbindungen mehr.
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Paths.Where(p => p.IsConnected)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsConnected, false).SetProperty(p => p.StateChangedUtc, StartedUtc), cancellationToken);
        db.Events.Add(new AlarmEvent { Kind = EventKind.System, ReceivedUtc = StartedUtc, Details = "Empfangsdienst gestartet" });
        await db.SaveChangesAsync(cancellationToken);

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(stoppingToken);
                var ctx = new WorkContext(db, _time.GetUtcNow().UtcDateTime, _time.LocalTimeZone, stoppingToken, _eventCodes?.Current);
                await item.Work(ctx);
                await db.SaveChangesAsync(stoppingToken);
                item.Done.TrySetResult();

                foreach (var e in ctx.Events) _live.PublishEvent(e);
                if (ctx.StateChanged || ctx.Events.Count > 0) _live.PublishStateChanged();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fehler bei der Verarbeitung");
                item.Done.TrySetException(ex);
            }
        }
    }

    // ---------------------------------------------------------------- IAlarmCore

    public IReadOnlyList<ReceiverEndpoint> GetEndpoints(string moduleId) => _directory.GetEndpoints(moduleId);

    public TransmitterConfig? FindByIdent(string identNumber) => _directory.FindByIdent(identNumber);

    public (TransmitterConfig Transmitter, PathConfig Path)? FindByKeyNumber(int keyNumber, PathRole preferredRole) =>
        _directory.FindByKeyNumber(keyNumber, preferredRole);

    public TransmitterConfig? FindBySecurIpIdentifier(long identifier) => _directory.FindBySecurIpIdentifier(identifier);

    public async Task StoreSecurIpMasterKeyAsync(int siteId, byte[] masterKey, CancellationToken ct)
    {
        await RunAsync(async ctx =>
        {
            var site = await ctx.Db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ctx.Ct)
                ?? throw new InvalidOperationException($"Objekt {siteId} existiert nicht.");
            site.ProtectedMasterKey = _protector.Protect(Convert.ToHexString(masterKey));
            site.ProtectedInitKey = null;
            site.SecurIpCommissionedUtc = ctx.NowUtc;
            ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.System, SiteId = site.Id, SiteName = site.Name,
                Details = "VdS-SecurIP: Erstinbetriebnahme abgeschlossen, MASTER_KEY gespeichert, INIT_KEY gelöscht.",
            });
        }, ct);
        await _directory.ReloadAsync(ct);
    }

    public Task ReportDeviceInfoAsync(int siteId, string? deviceInfo, int? clockOffsetSeconds, CancellationToken ct) =>
        RunAsync(async ctx =>
        {
            var site = await ctx.Db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ctx.Ct);
            if (site is null) return;
            if (deviceInfo is not null) site.DeviceInfo = Truncate(deviceInfo, 500);
            if (clockOffsetSeconds is not null) site.ClockOffsetSeconds = clockOffsetSeconds;
        }, ct);

    public Task SubmitAsync(IncomingMessage message, CancellationToken ct) => RunAsync(ctx => HandleMessageAsync(ctx, message), ct);

    public Task ReportConnectionAsync(ConnectionReport report, CancellationToken ct) => RunAsync(ctx => HandleConnectionAsync(ctx, report), ct);

    public Task ReportProblemAsync(ModuleProblem problem, CancellationToken ct)
    {
        // Schutz vor Überflutung der Datenbank durch fehlerhafte oder fremde Gegenstellen.
        var key = $"{problem.Kind}|{problem.Remote?.Split(':')[0]}|{problem.SiteId}";
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_problemThrottle)
        {
            if (_problemThrottle.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(1))
                return Task.CompletedTask;
            _problemThrottle[key] = now;
            if (_problemThrottle.Count > 10_000) _problemThrottle.Clear();
        }

        return RunAsync(ctx =>
        {
            ctx.AddEvent(new AlarmEvent
            {
                Kind = problem.Kind,
                SiteId = problem.SiteId,
                Details = Truncate(problem.Message, 1000),
                ModuleId = problem.ModuleId,
                RemoteEndPoint = problem.Remote,
                Raw = Truncate(problem.Raw, 4000),
            });
            return Task.CompletedTask;
        }, ct);
    }

    // ---------------------------------------------------------------- Verarbeitung

    private async Task HandleMessageAsync(WorkContext ctx, IncomingMessage msg)
    {
        var site = await ctx.Db.Sites.Include(s => s.Lines).Include(s => s.Paths)
            .FirstOrDefaultAsync(s => s.Id == msg.SiteId, ctx.Ct);
        if (site is null)
        {
            ctx.AddEvent(new AlarmEvent { Kind = EventKind.UnknownTransmitter, Details = $"Objekt {msg.SiteId} existiert nicht mehr.", Raw = msg.Raw, RemoteEndPoint = msg.Remote });
            return;
        }

        var path = site.Paths.FirstOrDefault(p => p.Role == msg.Role);
        if (path is not null)
        {
            path.LastActivityUtc = ctx.NowUtc;
            path.RemoteEndPoint = msg.Remote;
            if (msg.IsTestMessage) path.LastTestMessageUtc = ctx.NowUtc;
            if (path.IsFailed && (path.Mode == ConnectionMode.OnDemand || path.IsConnected))
                await RestorePathAsync(ctx, site, path, "Meldung empfangen");
            ctx.StateChanged = true;
        }

        AlarmEvent Base(EventKind kind) => new()
        {
            Kind = kind,
            SiteId = site.Id,
            SiteName = site.Name,
            Path = msg.Role,
            TransmitterTimestamp = msg.TransmitterTimestamp,
            ModuleId = msg.ModuleId,
            RemoteEndPoint = msg.Remote,
            Raw = Truncate(msg.Raw, 4000),
        };

        if (msg.IsTestMessage)
            ctx.AddEvent(Base(EventKind.TestMessage));

        foreach (var s in msg.Signals)
        {
            if (s.IsDeviceMessage && s.DeviceCondition is { } condition
                && site.Lines.FirstOrDefault(l => l.Number == 0 && l.Enabled) is { } line0)
            {
                await DeviceLineAsync(ctx, site, line0, s, condition, Base);
                continue;
            }

            if (s.IsDeviceMessage)
            {
                if (s.StatusOnly && !s.Active) continue; // Ruhezustand im Statusabgleich nicht protokollieren
                var device = Base(EventKind.DeviceMessage);
                device.TransmittedText = Truncate(s.Text, 500);
                device.Details = Truncate(s.Description, 1000);
                device.MessageCode = s.MessageCode;
                device.IsCritical = s.Active;
                ctx.AddEvent(device);
                await ctx.NotifyAsync(site, device, null, s.Active);
                continue;
            }

            var line = site.Lines.FirstOrDefault(l => l.Number == s.LineNumber && l.Enabled);
            if (s.StatusOnly)
            {
                // Zustandsabgleich: unbekannte Linien und unveränderte Zustände nicht protokollieren.
                if (line is null) continue;
                bool newState = line.Type == LineType.ArmState ? s.Armed ?? s.Active : s.Active;
                if (line.LastChangeUtc is not null && line.IsActive == newState) continue;
            }
            if (line is null)
            {
                var unknown = Base(EventKind.UnknownLine);
                unknown.LineNumber = s.LineNumber;
                unknown.TransmittedText = Truncate(s.Text, 500);
                unknown.Details = Truncate(s.Description, 1000);
                unknown.MessageCode = s.MessageCode;
                unknown.IsCritical = s.Active && s.Armed is null;
                ctx.AddEvent(unknown);
                continue;
            }

            line.LastChangeUtc = ctx.NowUtc;
            line.LastTransmittedText = Truncate(s.Text, 500);

            var ev = Base(EventKind.LineActivated);
            ev.LineNumber = line.Number;
            ev.LineType = line.Type;
            ev.ConfiguredText = line.Text;
            ev.TransmittedText = Truncate(s.Text, 500);
            ev.Details = Truncate(s.Description, 1000);
            ev.MessageCode = s.MessageCode;

            if (line.Type == LineType.ArmState)
            {
                bool armed = s.Armed ?? s.Active;
                line.IsActive = armed;
                ev.Kind = armed ? EventKind.Armed : EventKind.Disarmed;
                ctx.AddEvent(ev);
                await ctx.NotifyAsync(site, ev, line.Id, armed);
                await CheckArmEventAsync(ctx, site, line, armed, Base);
            }
            else
            {
                line.IsActive = s.Active;
                ev.Kind = s.Active ? EventKind.LineActivated : EventKind.LineRestored;
                ev.IsCritical = s.Active;
                ctx.AddEvent(ev);
                await ctx.NotifyAsync(site, ev, line.Id, s.Active);
            }
        }
    }

    /// <summary>
    /// Linie 0 als Sammellinie für Störungen der ÜE bzw. Zentrale: Jede Störung (Netz, Akku, Übertragungsweg …)
    /// wird einzeln gemerkt; die Linie ist aktiv, solange mindestens eine Störung besteht. Jede Auslösung und
    /// Rücksetzung erzeugt ein eigenes Ereignis.
    /// </summary>
    private static async Task DeviceLineAsync(WorkContext ctx, Site site, Line line, LineSignal s, string condition,
        Func<EventKind, AlarmEvent> create)
    {
        var active = (line.ActiveConditions ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        bool changed = s.Active ? active.Add(condition) : active.Remove(condition);
        if (s.StatusOnly && !changed) return; // Zustandsabgleich ohne Änderung

        line.ActiveConditions = active.Count == 0 ? null : Truncate(string.Join(';', active.Order(StringComparer.Ordinal)), 500);
        line.IsActive = active.Count > 0;
        line.LastChangeUtc = ctx.NowUtc;
        line.LastTransmittedText = Truncate(s.Text ?? s.Description, 500);

        var ev = create(s.Active ? EventKind.LineActivated : EventKind.LineRestored);
        ev.LineNumber = 0;
        ev.LineType = line.Type;
        ev.ConfiguredText = line.Text;
        ev.TransmittedText = Truncate(s.Text, 500);
        ev.Details = Truncate(!s.Active && active.Count > 0
            ? $"{s.Description} – weiterhin {active.Count} Störung(en) aktiv"
            : s.Description, 1000);
        ev.MessageCode = s.MessageCode;
        ev.IsCritical = s.Active;
        ctx.AddEvent(ev);
        await ctx.NotifyAsync(site, ev, line.Id, s.Active);
    }

    private async Task CheckArmEventAsync(WorkContext ctx, Site site, Line line, bool armed, Func<EventKind, AlarmEvent> create)
    {
        if (armed)
        {
            if (!line.ArmViolation) return;
            line.ArmViolation = false;
            var cleared = create(EventKind.ArmWindowViolationCleared);
            cleared.LineNumber = line.Number;
            cleared.LineType = line.Type;
            cleared.ConfiguredText = line.Text;
            ctx.AddEvent(cleared);
            await ctx.NotifyAsync(site, cleared, null, activation: false);
            return;
        }

        if (!site.ArmMonitoringEnabled) return;
        var day = await ArmWindowMonitor.ResolveTodayAsync(ctx, site);
        var localTime = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(ctx.NowUtc, ctx.TimeZone));
        if (Scheduling.ArmScheduleResolver.DisarmAllowed(day, localTime, TimeSpan.FromMinutes(site.ArmMonitoringToleranceMinutes)))
            return;

        line.ArmViolation = true;
        var v = create(EventKind.DisarmOutsideWindow);
        v.LineNumber = line.Number;
        v.LineType = line.Type;
        v.ConfiguredText = line.Text;
        v.Details = $"Zeitfenster heute: {day}";
        v.IsCritical = true;
        ctx.AddEvent(v);
        await ctx.NotifyAsync(site, v, null, activation: true);
    }

    private async Task HandleConnectionAsync(WorkContext ctx, ConnectionReport r)
    {
        var key = (r.SiteId, r.Role);
        var site = await ctx.Db.Sites.Include(s => s.Paths).FirstOrDefaultAsync(s => s.Id == r.SiteId, ctx.Ct);
        var path = site?.Paths.FirstOrDefault(p => p.Role == r.Role);
        if (site is null || path is null) return;

        AlarmEvent Base(EventKind kind, string? details) => new()
        {
            Kind = kind, SiteId = site.Id, SiteName = site.Name, Path = r.Role,
            ModuleId = r.ModuleId, RemoteEndPoint = r.Remote, Details = Truncate(details, 1000),
        };

        if (r.Kind == ConnectionReportKind.Established)
        {
            _activeConnections[key] = r.ConnectionId;
            path.IsConnected = true;
            path.RemoteEndPoint = r.Remote;
            path.StateChangedUtc = ctx.NowUtc;
            ctx.StateChanged = true;
            if (path.Mode == ConnectionMode.Standing)
                ctx.AddEvent(Base(EventKind.ConnectionEstablished, r.Details));
            if (path.IsFailed)
                await RestorePathAsync(ctx, site, path, "Verbindung wieder aufgebaut");
            return;
        }

        // Abbau einer bereits ersetzten Verbindung ignorieren.
        if (!_activeConnections.TryGetValue(key, out var current) || current != r.ConnectionId) return;
        _activeConnections.Remove(key);

        path.IsConnected = false;
        path.StateChangedUtc = r.LastTrafficUtc;
        ctx.StateChanged = true;
        if (path.Mode == ConnectionMode.Standing)
        {
            var text = r.Kind == ConnectionReportKind.Timeout ? "Überwachungszeit überschritten" : "Verbindung beendet";
            ctx.AddEvent(Base(EventKind.ConnectionClosed, string.IsNullOrEmpty(r.Details) ? text : $"{text}: {r.Details}"));
        }
    }

    internal static async Task RestorePathAsync(WorkContext ctx, Site site, TransmissionPath path, string reason)
    {
        path.IsFailed = false;
        path.FailedSinceUtc = null;
        var e = ctx.AddEvent(new AlarmEvent
        {
            Kind = EventKind.PathRestored, SiteId = site.Id, SiteName = site.Name, Path = path.Role, Details = reason,
        });
        await ctx.NotifyAsync(site, e, null, activation: false);
    }

    internal static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
