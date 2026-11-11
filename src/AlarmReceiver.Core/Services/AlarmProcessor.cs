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

    /// <summary>Zuletzt verarbeitete Ereignisse (Objekt, Ereigniszähler, Meldungsart, Adresse, Bereich) zur Erkennung von Wiederholungen.</summary>
    private readonly Dictionary<(int SiteId, uint Counter, byte? Code, int Line, int Area), DateTime> _recentEvents = [];

    /// <summary>Wiederholt die ÜE eine nicht quittierte Meldung (z. B. nach Verbindungsabbruch über den anderen Weg), gilt sie innerhalb dieser Zeit als bereits verarbeitet.</summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(15);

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

        /// <summary>Wird nach erfolgreicher Speicherung ausgeführt (Verarbeitungs-Thread).</summary>
        public List<Action> AfterSave { get; } = [];

        public AlarmEvent AddEvent(AlarmEvent e)
        {
            e.ReceivedUtc = NowUtc;
            Db.Events.Add(e);
            Events.Add(e);
            return e;
        }

        public async Task NotifyAsync(Site site, AlarmEvent e, NotificationTarget target, bool activation)
        {
            await NotificationPlanner.PlanAsync(Db, site, e, target, activation, TimeZone, NowUtc, Ct, eventCodes);
            if (activation) await PushPlanner.PlanAsync(Db, site, e, target, TimeZone, NowUtc, Ct);
        }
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
                foreach (var action in ctx.AfterSave) action();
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

    public IReadOnlyList<(TransmitterConfig Transmitter, PathConfig Path)> FindByKeyNumber(int keyNumber, PathRole preferredRole) =>
        _directory.FindByKeyNumber(keyNumber, preferredRole);

    public TransmitterConfig? FindBySecurIpIdentifier(long identifier) => _directory.FindBySecurIpIdentifier(identifier);

    /// <summary>
    /// Setzt eine ausgelöste Meldelinie manuell in Ruhe, z. B. wenn die Zentrale keine Rücksetzung sendet. Bei Linie 0
    /// werden alle gemerkten Störungen gelöscht. Keine Benachrichtigung (keine Rücksetzung aus dem Objekt); meldet die
    /// Zentrale den Zustand erneut, gilt wieder dieser.
    /// </summary>
    /// <returns>Fehlermeldung oder null.</returns>
    public async Task<string?> ResetLineAsync(int siteId, int lineNumber, AuditActor actor, CancellationToken ct = default)
    {
        string? error = null;
        await RunAsync(async ctx =>
        {
            var site = await ctx.Db.Sites.Include(s => s.Areas).FirstOrDefaultAsync(s => s.Id == siteId, ctx.Ct);
            var line = site is null ? null : await ctx.Db.Lines.FirstOrDefaultAsync(l => l.SiteId == siteId && l.Number == lineNumber, ctx.Ct);
            if (site is null || line is null) { error = "Die Linie existiert nicht mehr."; return; }
            if (line.Type == LineType.ArmState) { error = "Scharf/Unscharf-Linien können nicht zurückgesetzt werden."; return; }
            if (!line.IsActive) { error = "Die Linie ist bereits in Ruhe."; return; }

            var since = line.LastChangeUtc is { } t ? TimeZoneInfo.ConvertTimeFromUtc(t, ctx.TimeZone).ToString("dd.MM.yyyy HH:mm:ss") : "unbekannt";
            var conditions = line.ActiveConditions;
            line.IsActive = false;
            line.Unacknowledged = false;
            line.ResetPending = false;
            line.ActiveConditions = null;
            line.LastChangeUtc = ctx.NowUtc;

            ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.LineRestored, SiteId = site.Id, SiteName = site.Name, LineNumber = line.Number, LineType = line.Type,
                AreaName = AreaName(site, line), ConfiguredText = line.Text, Severity = EventSeverity.Normal,
                Details = $"Manuell zurückgesetzt von {actor.Name}",
            });
            ctx.StateChanged = true;
            Audit.Add(ctx.Db, actor, "Linien", $"Linie {line.Number} „{line.Text}“ manuell zurückgesetzt", ctx.NowUtc, site,
                $"war ausgelöst seit {since}" + (conditions is null ? "" : $"; gemerkte Störungen: {conditions.Replace(";", ", ")}"));
        }, ct);
        return error;
    }

    /// <summary>
    /// Quittiert die nicht quittierten Auslösungen und Zeitfensterverletzungen eines Objekts (bzw. einer Linie): Das
    /// Blinken endet, das Objekt verlässt den Bereich „Alarm / Störung“; die Linie behält ihren Zustand. Speichernde
    /// Linien, für die die Rücksetzung schon eingegangen ist, gehen jetzt in Ruhe.
    /// </summary>
    /// <param name="lineNumber">Nur diese Linie; null = alle Linien des Objekts.</param>
    /// <returns>Fehlermeldung oder null.</returns>
    public async Task<string?> AcknowledgeAsync(int siteId, int? lineNumber, AuditActor actor, CancellationToken ct = default)
    {
        string? error = null;
        await RunAsync(async ctx =>
        {
            var site = await ctx.Db.Sites.Include(s => s.Areas).FirstOrDefaultAsync(s => s.Id == siteId, ctx.Ct);
            if (site is null) { error = "Das Objekt existiert nicht mehr."; return; }
            var lines = await ctx.Db.Lines
                .Where(l => l.SiteId == siteId && l.Unacknowledged && (lineNumber == null || l.Number == lineNumber))
                .OrderBy(l => l.Number).ToListAsync(ctx.Ct);
            var pending = lines.Where(NeedsAcknowledgement).ToList();
            foreach (var l in lines) l.Unacknowledged = false; // auch überholte Merker (Linie inzwischen in Ruhe)
            if (pending.Count == 0)
            {
                error = lineNumber is null ? "Es liegt nichts zum Quittieren vor." : "Die Linie ist bereits quittiert.";
                return;
            }

            var parts = new List<string>();
            foreach (var l in pending)
            {
                var text = $"Linie {l.Number}" + (string.IsNullOrWhiteSpace(l.Text) ? "" : $" „{l.Text}“");
                if (l.ResetPending)
                {
                    l.IsActive = false;
                    l.ResetPending = false;
                    l.ActiveConditions = null;
                    l.LastChangeUtc = ctx.NowUtc;
                    text += " (jetzt in Ruhe)";
                    // erst jetzt in Ruhe: wie eine Rücksetzung vor Ablauf der Verzögerung
                    await NotificationPlanner.DiscardDelayedAsync(ctx.Db, l, ctx.NowUtc, ctx.Ct);
                }
                else if (l.Type == LineType.ArmState) text += " (Zeitfensterverletzung)";
                parts.Add(text);
            }
            var single = pending.Count == 1 ? pending[0] : null;
            ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.Acknowledged, SiteId = site.Id, SiteName = site.Name, Severity = EventSeverity.Normal,
                LineNumber = single?.Number, LineType = single?.Type, ConfiguredText = single?.Text,
                AreaName = single is null ? null : AreaName(site, single),
                Details = Truncate($"Quittiert von {actor.Name}: {string.Join(", ", parts)}", 1000),
            });
            ctx.StateChanged = true;
            Audit.Add(ctx.Db, actor, "Linien", single is null ? $"{pending.Count} Linien quittiert" : $"Linie {single.Number} quittiert",
                ctx.NowUtc, site, string.Join(", ", parts));
        }, ct);
        return error;
    }

    /// <summary>Linie mit Auslösung (Alarm, Störung) bzw. Zeitfensterverletzung, die noch quittiert werden muss.</summary>
    public static bool NeedsAcknowledgement(Line l) =>
        l.Enabled && l.Unacknowledged && (l.Type == LineType.ArmState ? l.ArmViolation : l.IsActive && Acknowledgeable(l));

    /// <summary>Auslösungen dieser Linienart werden signalisiert und quittiert (nicht: allgemeine Meldung, Scharf/Unscharf).</summary>
    public static bool Acknowledgeable(Line l) =>
        l.Type != LineType.ArmState && LineTypes.SeverityOf(l.Type) != EventSeverity.Normal;

    private const string LatchedNote = "Linie speichernd – bleibt bis zur Quittierung ausgelöst";

    /// <summary>Auslösung: jede neue Auslösung wird erneut signalisiert, auch wenn die vorige noch nicht quittiert ist.</summary>
    private static void Activate(Line line)
    {
        line.IsActive = true;
        line.ResetPending = false;
        if (Acknowledgeable(line)) line.Unacknowledged = true;
    }

    /// <summary>Rücksetzung durch die ÜE; true, wenn die speichernde Linie bis zur Quittierung ausgelöst bleibt.</summary>
    private static bool Restore(Line line)
    {
        if (line.Latching && line.IsActive && line.Unacknowledged && Acknowledgeable(line))
        {
            line.ResetPending = true;
            return true;
        }
        line.IsActive = false;
        line.ResetPending = false;
        line.Unacknowledged = false;
        return false;
    }

    private static string Join(string? a, string b) => string.IsNullOrWhiteSpace(a) ? b : $"{a} – {b}";

    public async Task StoreSecurIpMasterKeyAsync(int siteId, byte[] masterKey, CancellationToken ct)
    {
        await RunAsync(async ctx =>
        {
            var site = await ctx.Db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ctx.Ct)
                ?? throw new InvalidOperationException($"Objekt {siteId} existiert nicht.");
            // INIT_KEY bleibt bis zur ersten Anmeldung mit dem MASTER_KEY erhalten (CompleteSecurIpCommissioningAsync).
            site.ProtectedMasterKey = _protector.Protect(Convert.ToHexString(masterKey));
            ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.System, SiteId = site.Id, SiteName = site.Name,
                Details = "VdS-SecurIP: Erstinbetriebnahme – MASTER_KEY vergeben und an die ÜE übertragen. Der INIT_KEY bleibt bis zur ersten Anmeldung mit dem MASTER_KEY gültig.",
            });
            Audit.Add(ctx.Db, AuditActor.System, "Schlüssel", "SecurIP-Erstinbetriebnahme durch die ÜE: MASTER_KEY vergeben, INIT_KEY bis zur ersten Anmeldung mit dem MASTER_KEY beibehalten", ctx.NowUtc, site);
        }, ct);
        await _directory.ReloadAsync(ct);
    }

    public async Task CompleteSecurIpCommissioningAsync(int siteId, byte[] masterKey, CancellationToken ct)
    {
        bool changed = false;
        await RunAsync(async ctx =>
        {
            var site = await ctx.Db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ctx.Ct);
            // Nur wenn noch genau dieser MASTER_KEY hinterlegt ist – ein inzwischen neu erzeugter INIT_KEY bleibt.
            if (site?.ProtectedInitKey is null || site.ProtectedMasterKey is null ||
                !string.Equals(_protector.Unprotect(site.ProtectedMasterKey), Convert.ToHexString(masterKey), StringComparison.OrdinalIgnoreCase))
                return;
            site.ProtectedInitKey = null;
            site.SecurIpCommissionedUtc = ctx.NowUtc;
            changed = true;
            ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.System, SiteId = site.Id, SiteName = site.Name,
                Details = "VdS-SecurIP: Erstinbetriebnahme abgeschlossen – erste Anmeldung mit dem MASTER_KEY, INIT_KEY gelöscht.",
            });
            Audit.Add(ctx.Db, AuditActor.System, "Schlüssel", "SecurIP-Erstinbetriebnahme abgeschlossen: erste Anmeldung mit dem MASTER_KEY, INIT_KEY gelöscht", ctx.NowUtc, site);
        }, ct);
        if (changed) await _directory.ReloadAsync(ct);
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
        var site = await ctx.Db.Sites.Include(s => s.Lines).Include(s => s.Paths).Include(s => s.Areas).AsSplitQuery()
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
            if (s.StatusOnly && !site.StatusSyncEnabled) continue; // Zustandsabgleich für dieses Objekt abgeschaltet
            if (IsRepetition(ctx, site, s)) continue;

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
                // Information ohne Zustand (Neustart/Wiederanlauf, Rücksetzen) ist keine Störung.
                device.Severity = s.Active && !s.IsInformation ? EventSeverity.Fault : EventSeverity.Normal;
                ctx.AddEvent(device);
                await ctx.NotifyAsync(site, device, NotificationTarget.Device(site.Id, s.DeviceCondition), s.Active);
                continue;
            }

            var line = FindLine(site, s);

            // Ereignis ohne Zustand auf einer Meldelinie (z. B. Notschärfung: Abschaltung 51H auf einer frei gewählten
            // Linie), für das keine Rücksetzung folgt: Eintrag und Benachrichtigung wie eine Auslösung dieser Linie, der
            // Linienzustand bleibt aber unverändert – sonst bliebe die Linie dauerhaft „ausgelöst“.
            if (s.IsInformation && line is not null)
            {
                if (s.StatusOnly) continue;
                line.LastTransmittedText = Truncate(s.Text, 500);
                var momentary = Base(s.Active ? EventKind.LineActivated : EventKind.LineRestored);
                momentary.LineNumber = line.Number;
                momentary.LineType = line.Type;
                momentary.AreaName = AreaName(site, line);
                momentary.ConfiguredText = line.Text;
                momentary.TransmittedText = Truncate(s.Text, 500);
                momentary.Details = Truncate(s.Description, 1000);
                momentary.MessageCode = s.MessageCode;
                momentary.Severity = s.Active ? LineTypes.SeverityOf(line.Type) : EventSeverity.Normal;
                // Speichernde Linie: die Auslösung bleibt bis zur Quittierung stehen, eine Rücksetzung folgt ohnehin nicht.
                if (s.Active && line.Latching && Acknowledgeable(line))
                {
                    Activate(line);
                    line.ResetPending = true;
                    line.LastChangeUtc = ctx.NowUtc;
                    momentary.Details = Truncate(Join(momentary.Details, LatchedNote), 1000);
                }
                ctx.AddEvent(momentary);
                // eigener Zustandsschlüssel: eine spätere Meldung derselben Linie verwirft keine verzögerte Benachrichtigung
                await ctx.NotifyAsync(site, momentary, NotificationTarget.ForLine(line) with { ConditionKey = null }, s.Active);
                continue;
            }

            if (s.StatusOnly)
            {
                // Zustandsabgleich: unbekannte Linien und unveränderte Zustände nicht protokollieren.
                if (line is null) continue;
                bool newState = line.Type == LineType.ArmState ? s.Armed ?? s.Active : s.Active;
                if (line.ResetPending && newState)
                {
                    // speichernde Linie, Rücksetzung eingegangen, Zentrale meldet sie wieder ausgelöst: Die Rücksetzung
                    // gilt nicht mehr, sonst ginge die Linie mit der Quittierung in Ruhe (kein Eintrag, Zustand unverändert).
                    line.ResetPending = false;
                    ctx.StateChanged = true;
                    continue;
                }
                if (line.LastChangeUtc is not null && line.IsActive == newState) continue;
                if (line.ResetPending && !newState) continue; // speichernde Linie wartet auf die Quittierung
            }
            if (line is null)
            {
                var unknown = Base(EventKind.UnknownLine);
                unknown.LineNumber = s.LineNumber;
                unknown.TransmittedText = Truncate(s.Text, 500);
                unknown.Details = Truncate(s.Description, 1000);
                unknown.MessageCode = s.MessageCode;
                unknown.Severity = s.Active && s.Armed is null && !s.IsInformation ? EventSeverity.Alarm : EventSeverity.Normal;
                ctx.AddEvent(unknown);
                continue;
            }

            line.LastChangeUtc = ctx.NowUtc;
            line.LastTransmittedText = Truncate(s.Text, 500);

            var ev = Base(EventKind.LineActivated);
            ev.LineNumber = line.Number;
            ev.LineType = line.Type;
            ev.AreaName = AreaName(site, line);
            ev.ConfiguredText = line.Text;
            ev.TransmittedText = Truncate(s.Text, 500);
            ev.Details = Truncate(s.Description, 1000);
            ev.MessageCode = s.MessageCode;

            if (line.Type == LineType.ArmState)
            {
                bool armed = s.Armed ?? s.Active;
                bool changed = line.IsActive != armed;
                line.IsActive = armed;
                ev.Kind = armed ? EventKind.Armed : EventKind.Disarmed;
                ctx.AddEvent(ev);
                await ctx.NotifyAsync(site, ev, NotificationTarget.ForLine(line), armed);
                await CheckArmEventAsync(ctx, site, line, armed, changed, Base);
            }
            else
            {
                ev.Kind = s.Active ? EventKind.LineActivated : EventKind.LineRestored;
                ev.Severity = s.Active ? LineTypes.SeverityOf(line.Type) : EventSeverity.Normal;
                bool held = false;
                if (s.Active) Activate(line);
                else if (held = Restore(line)) ev.Details = Truncate(Join(ev.Details, LatchedNote), 1000);
                ctx.AddEvent(ev);
                // bleibt die speichernde Linie ausgelöst, gilt eine verzögerte Auslösebenachrichtigung weiter
                await ctx.NotifyAsync(site, ev, NotificationTarget.ForLine(line) with { StillActive = held }, s.Active);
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
        bool held = false;
        if (s.Active) Activate(line);
        else if (active.Count == 0) held = Restore(line);
        line.LastChangeUtc = ctx.NowUtc;
        line.LastTransmittedText = Truncate(s.Text ?? s.Description, 500);

        var ev = create(s.Active ? EventKind.LineActivated : EventKind.LineRestored);
        ev.LineNumber = 0;
        ev.LineType = line.Type;
        ev.ConfiguredText = line.Text;
        ev.TransmittedText = Truncate(s.Text, 500);
        ev.Details = Truncate(!s.Active && active.Count > 0
            ? $"{s.Description} – weiterhin {active.Count} Störung(en) aktiv"
            : held ? Join(s.Description, LatchedNote) : s.Description, 1000);
        ev.MessageCode = s.MessageCode;
        ev.Severity = s.Active ? LineTypes.SeverityOf(line.Type) : EventSeverity.Normal;
        ctx.AddEvent(ev);
        // Je Störung eigener Zustand: die Rücksetzung einer Störung verwirft nicht die verzögerte Meldung einer anderen.
        await ctx.NotifyAsync(site, ev, NotificationTarget.ForLine(line) with { ConditionKey = $"line:{line.Id}:{condition}", StillActive = held }, s.Active);
    }

    /// <summary>
    /// Wiederholung einer bereits verarbeiteten Meldung: gleicher Ereigniszähler (VdS 2465-3) mit gleichem Inhalt.
    /// Die ÜE sendet eine Meldung erneut, wenn sie die Quittung nicht erhalten hat – auch über den anderen Weg
    /// (TAS-Link III, 04.10.2026). Zähler 0 wird nicht ausgewertet: Damit beginnt eine ÜE ohne dauerhaften Zähler
    /// nach dem Neustart. Neue Auslösungen (Alarmwiederholung der EMZ) tragen einen neuen Zähler.
    /// </summary>
    private bool IsRepetition(WorkContext ctx, Site site, LineSignal s)
    {
        if (s.EventCounter == 0) return false;
        if (_recentEvents.Count > 10_000)
        {
            foreach (var old in _recentEvents.Where(e => ctx.NowUtc - e.Value > DuplicateWindow).Select(e => e.Key).ToList())
                _recentEvents.Remove(old);
        }

        var key = (site.Id, s.EventCounter, s.MessageCode, s.LineNumber, s.Area);
        if (_recentEvents.TryGetValue(key, out var seen) && ctx.NowUtc - seen <= DuplicateWindow)
        {
            _logger.LogInformation("{Site}: Meldung mit Ereigniszähler {Counter} wiederholt empfangen ({Description}) – bereits verarbeitet",
                site.Name, s.EventCounter, s.Description);
            return true;
        }
        // Erst nach erfolgreicher Speicherung merken: scheitert sie, quittiert das Modul negativ und die Wiederholung zählt.
        var now = ctx.NowUtc;
        ctx.AfterSave.Add(() => _recentEvents[key] = now);
        return false;
    }

    /// <summary>
    /// Linie zu einem Signal. Scharf/Unscharf-Meldungen einer EMZ tragen den Sicherungsbereich im Bereichsfeld; die
    /// Adresse bezeichnet dort die Schaltstelle (Bedienteil, Transponderleser) und überschneidet sich mit Meldergruppen
    /// (Telenot complex über comXline, 04.10.2026). Sie werden daher über den Bereich der Scharf/Unscharf-Linie
    /// zugeordnet und nie einer Linie anderer Art. Ohne Bereichsangabe (ÜE allein) gilt die Adresse.
    /// </summary>
    internal static Line? FindLine(Site site, LineSignal s)
    {
        var byAddress = site.Lines.FirstOrDefault(l => l.Number == s.LineNumber && l.Enabled);
        if (s.Armed is null) return byAddress;

        if (s.Area > 0)
        {
            var armLines = site.Lines.Where(l => l.Enabled && l.Type == LineType.ArmState).ToList();
            var area = site.Areas.FirstOrDefault(a => a.Number == s.Area);
            var candidates = armLines.Where(l => area is not null && l.AreaId == area.Id).ToList();
            if (candidates.Count == 0) candidates = armLines.Where(l => l.AreaId is null).ToList();
            if (candidates.FirstOrDefault(l => l.Number == s.LineNumber) is { } exact) return exact;
            if (candidates.Count == 1) return candidates[0];
        }
        return byAddress?.Type == LineType.ArmState ? byAddress : null;
    }

    /// <summary>Anzeigename des Sicherungsbereichs einer Linie; bereichsübergreifend nur bei mehreren Bereichen benannt.</summary>
    internal static string? AreaName(Site site, Line line) =>
        line.AreaId is { } id ? site.Areas.FirstOrDefault(a => a.Id == id)?.Label
        : site.Areas.Count > 1 ? "alle Bereiche" : null;

    /// <summary>
    /// Prüft eine Scharf-/Unscharfschaltung gegen die Zeitfenster: Eine bestehende Verletzung endet mit dem
    /// Zustandswechsel; ist der neue Zustand selbst unzulässig, wird er als Verletzung gemeldet.
    /// </summary>
    private static async Task CheckArmEventAsync(WorkContext ctx, Site site, Line line, bool armed, bool changed, Func<EventKind, AlarmEvent> create)
    {
        if (line.ArmViolation)
        {
            if (!changed) return;
            await ClearArmViolationAsync(ctx, site, line, create(EventKind.ArmWindowViolationCleared));
        }

        if (await ArmWindowMonitor.FindViolationAsync(ctx, site, line, armed) is not { } v) return;

        line.ArmViolation = true;
        line.ArmViolationAreaId = v.Area.Id;
        line.Unacknowledged = true;
        var e = create(armed ? EventKind.ArmedInsideDisarmWindow : EventKind.DisarmOutsideWindow);
        e.LineNumber = line.Number;
        e.LineType = line.Type;
        e.AreaName = v.Area.Label;
        e.ConfiguredText = line.Text;
        e.Details = $"Zeitfenster heute: {v.Day}";
        e.Severity = EventSeverity.ArmViolation;
        ctx.AddEvent(e);
        await ctx.NotifyAsync(site, e, NotificationTarget.ArmWindow(v.Area.Id, line.Id), activation: true);
    }

    /// <summary>
    /// Beendet eine Zeitfensterverletzung (Zustandswechsel bzw. Zustand wieder zulässig); danach wird eine erneute
    /// Verletzung wieder gemeldet und signalisiert. <paramref name="site"/> muss mit Bereichen geladen sein.
    /// </summary>
    internal static async Task ClearArmViolationAsync(WorkContext ctx, Site site, Line line, AlarmEvent cleared)
    {
        var area = site.Areas.FirstOrDefault(a => a.Id == line.ArmViolationAreaId);
        line.ArmViolation = false;
        line.ArmViolationAreaId = null;
        line.Unacknowledged = false;
        cleared.Kind = EventKind.ArmWindowViolationCleared;
        cleared.SiteId = site.Id;
        cleared.SiteName = site.Name;
        cleared.LineNumber = line.Number;
        cleared.LineType = line.Type;
        cleared.AreaName = area?.Label;
        cleared.ConfiguredText = line.Text;
        ctx.AddEvent(cleared);
        ctx.StateChanged = true;
        if (area is not null)
            await ctx.NotifyAsync(site, cleared, NotificationTarget.ArmWindow(area.Id, line.Id), activation: false);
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
            DateTime? downSince = path.IsConnected ? null : path.StateChangedUtc ?? StartedUtc;
            _activeConnections[key] = r.ConnectionId;
            path.IsConnected = true;
            path.RemoteEndPoint = r.Remote;
            path.StateChangedUtc = ctx.NowUtc;
            ctx.StateChanged = true;
            if (path.Mode == ConnectionMode.Standing)
                ctx.AddEvent(Base(EventKind.ConnectionEstablished, r.Details));
            // Nur eine Störung beheben, die die Verbindung tatsächlich behebt: Ausfall der stehenden Verbindung bzw. eine
            // Testmeldung, die während des Verbindungsausfalls ausblieb (die ÜE konnte sie nicht absetzen; der Wiederaufbau
            // gilt als neuer Bezugspunkt, PathSupervisor.FailureReason). Blieb die Testmeldung bei bestehender Verbindung
            // aus, bleibt der Weg gestört, bis eine Meldung eingeht – sonst flatterte er mit jedem Neuaufbau.
            bool failedWhileDown = path.Mode == ConnectionMode.Standing && downSince is { } d && path.FailedSinceUtc > d;
            if (path.IsFailed && (failedWhileDown || PathSupervisor.FailureReason(path, PrimaryFailedSince(site, path), ctx.NowUtc, StartedUtc) is null))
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

    /// <summary>Ausfallbeginn des Primärwegs für die Überwachung des Sekundärwegs (wie <see cref="PathSupervisor"/>).</summary>
    private static DateTime? PrimaryFailedSince(Site site, TransmissionPath path) =>
        path.Role == PathRole.Secondary && site.Paths.FirstOrDefault(p => p.Role == PathRole.Primary && p.Enabled) is { IsFailed: true } primary
            ? primary.FailedSinceUtc
            : null;

    /// <remarks><paramref name="site"/> muss mit allen Wegen geladen sein (Erkennung des Gesamtausfalls).</remarks>
    internal static async Task RestorePathAsync(WorkContext ctx, Site site, TransmissionPath path, string reason)
    {
        bool wasTotal = site.Paths.Where(p => p.Enabled).All(p => p.IsFailed);
        path.IsFailed = false;
        path.FailedSinceUtc = null;
        var e = ctx.AddEvent(new AlarmEvent
        {
            Kind = EventKind.PathRestored, SiteId = site.Id, SiteName = site.Name, Path = path.Role, Details = reason,
        });
        await ctx.NotifyAsync(site, e, NotificationTarget.ForPath(site.Id, path.Role), activation: false);

        if (wasTotal)
        {
            var total = ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.TotalPathRestored, SiteId = site.Id, SiteName = site.Name, Path = path.Role,
                Details = $"{(path.Role == PathRole.Primary ? "Primärweg" : "Sekundärweg")} wieder in Ordnung.",
            });
            await ctx.NotifyAsync(site, total, NotificationTarget.TotalFailure(site.Id), activation: false);
        }
    }

    internal static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
