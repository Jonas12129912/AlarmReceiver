using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;

namespace AlarmReceiver.Ui;

public static class Format
{
    public static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.Local);

    public static string LocalTime(DateTime? utc) => utc is { } u ? Local(u).ToString("dd.MM.yyyy HH:mm:ss") : "–";

    public static string TxTime(DateTimeOffset? t) => t is { } v ? v.ToString("dd.MM.yyyy HH:mm:ss") : "";

    public static string Kind(AlarmEvent e) => NotificationPlanner.KindText(e.Kind, e.LineType);

    public static string LineType(LineType t) => NotificationPlanner.LineTypeName(t);

    public static string Role(PathRole r) => r == PathRole.Primary ? "Primär" : "Sekundär";

    public static string Mode(ConnectionMode m) => m == ConnectionMode.Standing ? "stehend" : "bedarfsgesteuert";

    public static string WindowMode(ArmWindowMode m) => m switch
    {
        ArmWindowMode.Window => "Zeitfenster",
        ArmWindowMode.Closed => "ganztägig scharf",
        _ => "keine Überwachung",
    };

    /// <summary>Zeiten eines Zeitfensters als Kurztext („unscharf 06:00–20:00, muss unscharf 08:00–17:00“).</summary>
    public static string WindowTimes(ArmWindowMode mode, TimeOnly? from, TimeOnly? to, TimeOnly? mustFrom, TimeOnly? mustUntil)
    {
        if (mode != ArmWindowMode.Window) return "";
        var parts = new List<string>();
        if (from is not null && to is not null) parts.Add($"unscharf {from:HH\\:mm}–{to:HH\\:mm}");
        if (mustFrom is not null && mustUntil is not null) parts.Add($"muss unscharf {mustFrom:HH\\:mm}–{mustUntil:HH\\:mm}");
        return string.Join(", ", parts);
    }

    public static string EventCss(AlarmEvent e) => e.Severity switch
    {
        EventSeverity.Alarm or EventSeverity.ArmViolation => "ev-critical",
        EventSeverity.Fault => "ev-fault",
        _ => e.Kind is EventKind.LineRestored or EventKind.PathRestored or EventKind.TotalPathRestored or EventKind.ArmWindowViolationCleared ? "ev-restore"
            : e.Kind is EventKind.TestMessage or EventKind.ConnectionEstablished or EventKind.ConnectionClosed or EventKind.System ? "ev-info"
            : e.Kind is EventKind.ProtocolError or EventKind.UnknownTransmitter or EventKind.UnknownLine ? "ev-warn"
            : "",
    };

    public static string Interval(int seconds) => PathSupervisor.FormatInterval(seconds);

    // ---------------------------------------------------------------- Zustandsfarben

    /// <summary>Aktuelle Einstufung einer Linie: ausgelöste Linie nach Typ, Scharf/Unscharf-Linie bei Zeitfensterverletzung.</summary>
    public static EventSeverity LineSeverity(Line l) =>
        !l.Enabled ? EventSeverity.Normal
        : l.Type == Core.Domain.LineType.ArmState ? (l.ArmViolation ? EventSeverity.ArmViolation : EventSeverity.Normal)
        : l.IsActive ? LineTypes.SeverityOf(l.Type) : EventSeverity.Normal;

    /// <summary>Einstufung eines Wegs: Ausfall bei mehreren Wegen gelb, Ausfall aller bzw. des einzigen Wegs rot.</summary>
    public static EventSeverity PathSeverity(TransmissionPath p, IReadOnlyCollection<TransmissionPath> all)
    {
        if (!p.Enabled || !p.IsFailed) return EventSeverity.Normal;
        var enabled = all.Where(x => x.Enabled).ToList();
        return enabled.Count > 1 && enabled.Any(x => !x.IsFailed) ? EventSeverity.Fault : EventSeverity.Alarm;
    }

    public static EventSeverity SiteSeverity(Site s)
    {
        var paths = s.Paths.Select(p => PathSeverity(p, s.Paths));
        var lines = s.Lines.Select(LineSeverity);
        var all = paths.Concat(lines).ToList();
        return all.Count == 0 ? EventSeverity.Normal : all.Max();
    }

    /// <summary>CSS-Farbklasse: rot (Alarm, Zeitfenster), gelb (Störung), grün.</summary>
    public static string Color(EventSeverity s) => s switch
    {
        EventSeverity.Alarm or EventSeverity.ArmViolation => "red",
        EventSeverity.Fault => "yellow",
        _ => "green",
    };

    /// <summary>Linienlampe: ausgelöste allgemeine Meldung blau, sonst nach Einstufung.</summary>
    public static string LineCss(Line l) => l.Type switch
    {
        Core.Domain.LineType.ArmState => Color(LineSeverity(l)) + (l.IsActive ? " armed" : " disarmed"),
        Core.Domain.LineType.General when l.IsActive => "blue",
        _ => Color(LineSeverity(l)),
    } + (l.LastChangeUtc is null ? " unknown" : "");

    public static string AreaLabel(Line l, IReadOnlyCollection<ArmArea> areas) =>
        l.AreaId is { } id ? areas.FirstOrDefault(a => a.Id == id)?.Label ?? "–" : "alle Bereiche";
}
