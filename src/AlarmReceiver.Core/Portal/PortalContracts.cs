namespace AlarmReceiver.Core.Portal;

// Datenformat der Kundenportal-API (/api/v1). Änderungen hier ändern den öffentlichen Vertrag – siehe docs/api/kundenportal-api.md.

/// <param name="Enabled">Objekt aktiv; bei inaktiven Objekten wird nicht benachrichtigt, die Daten sind aber pflegbar.</param>
public sealed record PortalSiteSummary(int Id, string Name, string? SiteNumber, bool Enabled);

public sealed record PortalSite(int Id, string Name, string? SiteNumber, bool Enabled, string? Address, IReadOnlyList<PortalArea> Areas);

public sealed record PortalArea(int Number, string Name, bool MonitoringEnabled, int ToleranceMinutes);

/// <summary>Ereigniszeile, für die Benachrichtigungen eingerichtet werden können.</summary>
/// <param name="Key">„line:5“, „path-primary“, „path-secondary“, „total-failure“, „arm-window:1“ oder „device“.</param>
/// <param name="Group">„system“ oder „line“.</param>
/// <param name="Collectable">Auslösungen werden bei „collectAlarms“ gesammelt (Alarmlinien).</param>
public sealed record PortalTarget(string Key, string Group, string Label, string? LineType, int? AreaNumber, bool Collectable);

public sealed record PortalNotification(string Target, bool OnActivation, bool OnRestore);

public sealed record PortalContact(
    int Id, string Name, string? Function, string? Email, string? MobilePhone,
    bool CollectAlarms, bool Paused, DateOnly? PausedUntil, IReadOnlyList<PortalNotification> Notifications);

/// <param name="Notifications">null = unverändert lassen (nur bei Änderung), [] = keine Benachrichtigungen.</param>
public sealed record PortalContactInput(
    string? Name, string? Function, string? Email, string? MobilePhone,
    bool CollectAlarms, bool Paused, DateOnly? PausedUntil, IReadOnlyList<PortalNotification>? Notifications);

public sealed record PortalPauseInput(DateOnly? Until);

/// <param name="Mode">„window“ (Zeitfenster), „closed“ (ganztägig scharf) oder „unmonitored“ (keine Überwachung).</param>
/// <param name="DisarmFrom">„unscharf zulässig“ ab (HH:mm).</param>
/// <param name="ArmBy">„unscharf zulässig“ bis, danach muss scharf sein (HH:mm).</param>
/// <param name="MustDisarmFrom">„muss unscharf“ ab (HH:mm).</param>
/// <param name="MustDisarmUntil">„muss unscharf“ bis (HH:mm).</param>
public sealed record PortalDay(string Mode, string? DisarmFrom = null, string? ArmBy = null, string? MustDisarmFrom = null, string? MustDisarmUntil = null);

/// <param name="Weekdays">Schlüssel „monday“ … „sunday“, alle sieben anzugeben.</param>
/// <param name="Holiday">Regel für gesetzliche und eigene Feiertage; null = an Feiertagen gilt der Wochentag.</param>
public sealed record PortalSchedule(IReadOnlyDictionary<string, PortalDay> Weekdays, PortalDay? Holiday);

public sealed record PortalOverride(
    int Id, DateOnly StartDate, DateOnly EndDate, string Mode, string? DisarmFrom, string? ArmBy,
    string? MustDisarmFrom, string? MustDisarmUntil, string? Comment, string? CreatedBy, DateTime CreatedUtc);

/// <param name="EndDate">null = nur der Tag <paramref name="StartDate"/>.</param>
public sealed record PortalOverrideInput(
    DateOnly StartDate, DateOnly? EndDate, string Mode, string? DisarmFrom = null, string? ArmBy = null,
    string? MustDisarmFrom = null, string? MustDisarmUntil = null, string? Comment = null);

/// <summary>Ergebnis einer Portal-Operation: Wert, „nicht gefunden“ oder Validierungsfehler.</summary>
public readonly record struct PortalResult<T>(T? Value, bool NotFound, string? Error)
{
    public static PortalResult<T> Ok(T value) => new(value, false, null);
    public static PortalResult<T> Missing() => new(default, true, null);
    public static PortalResult<T> Invalid(string error) => new(default, false, error);
}
