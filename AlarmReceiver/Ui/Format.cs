using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;

namespace AlarmReceiver.Ui;

public static class Format
{
    public static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.Local);

    public static string LocalTime(DateTime? utc) => utc is { } u ? Local(u).ToString("dd.MM.yyyy HH:mm:ss") : "–";

    public static string TxTime(DateTimeOffset? t) => t is { } v ? v.ToString("dd.MM.yyyy HH:mm:ss") : "";

    public static string Kind(AlarmEvent e) => NotificationPlanner.KindText(e.Kind, e.LineType);

    public static string LineType(LineType t) => t switch
    {
        Core.Domain.LineType.Alarm => "Alarm",
        Core.Domain.LineType.Fault => "Störung",
        Core.Domain.LineType.Technical => "Technisch",
        _ => "Scharf/Unscharf",
    };

    public static string Role(PathRole r) => r == PathRole.Primary ? "Primär" : "Sekundär";

    public static string Mode(ConnectionMode m) => m == ConnectionMode.Standing ? "stehend" : "bedarfsgesteuert";

    public static string WindowMode(ArmWindowMode m) => m switch
    {
        ArmWindowMode.Window => "Zeitfenster",
        ArmWindowMode.Closed => "ganztägig scharf",
        _ => "keine Überwachung",
    };

    public static string EventCss(AlarmEvent e) => e.IsCritical ? "ev-critical"
        : e.Kind is EventKind.LineRestored or EventKind.PathRestored or EventKind.ArmWindowViolationCleared ? "ev-restore"
        : e.Kind is EventKind.TestMessage or EventKind.ConnectionEstablished or EventKind.ConnectionClosed or EventKind.System ? "ev-info"
        : e.Kind is EventKind.ProtocolError or EventKind.UnknownTransmitter or EventKind.UnknownLine ? "ev-warn"
        : "";

    public static string Interval(int seconds) => PathSupervisor.FormatInterval(seconds);
}
