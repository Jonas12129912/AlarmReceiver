using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Services;

public enum EventCategory
{
    All,
    Lines,
    Critical,
    ArmState,
    Paths,
    System,
}

/// <summary>Filter für die Meldungshistorie (Oberfläche und CSV-Export).</summary>
public sealed class EventQuery
{
    public int? SiteId { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public EventCategory Category { get; set; } = EventCategory.All;
    public bool IncludeTests { get; set; }
    public string? Text { get; set; }

    public IQueryable<AlarmEvent> Apply(IQueryable<AlarmEvent> q, TimeZoneInfo tz)
    {
        if (SiteId is { } siteId) q = q.Where(e => e.SiteId == siteId);
        if (From is { } from)
        {
            var utc = TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), tz);
            q = q.Where(e => e.ReceivedUtc >= utc);
        }
        if (To is { } to)
        {
            var utc = TimeZoneInfo.ConvertTimeToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), tz);
            q = q.Where(e => e.ReceivedUtc < utc);
        }
        if (!IncludeTests) q = q.Where(e => e.Kind != EventKind.TestMessage);

        q = Category switch
        {
            EventCategory.Lines => q.Where(e => e.Kind == EventKind.LineActivated || e.Kind == EventKind.LineRestored || e.Kind == EventKind.UnknownLine),
            EventCategory.Critical => q.Where(e => e.Severity != EventSeverity.Normal),
            EventCategory.ArmState => q.Where(e => e.Kind == EventKind.Armed || e.Kind == EventKind.Disarmed || e.Kind == EventKind.ArmWindowNotArmed
                                                   || e.Kind == EventKind.DisarmOutsideWindow || e.Kind == EventKind.ArmWindowViolationCleared
                                                   || e.Kind == EventKind.ArmWindowNotDisarmed || e.Kind == EventKind.ArmedInsideDisarmWindow),
            EventCategory.Paths => q.Where(e => e.Kind == EventKind.PathFailure || e.Kind == EventKind.PathRestored || e.Kind == EventKind.TestMessage
                                                || e.Kind == EventKind.TotalPathFailure || e.Kind == EventKind.TotalPathRestored
                                                || e.Kind == EventKind.ConnectionEstablished || e.Kind == EventKind.ConnectionClosed),
            EventCategory.System => q.Where(e => e.Kind == EventKind.System || e.Kind == EventKind.DeviceMessage || e.Kind == EventKind.ProtocolError || e.Kind == EventKind.UnknownTransmitter),
            _ => q,
        };

        if (!string.IsNullOrWhiteSpace(Text))
        {
            var t = Text.Trim();
            q = q.Where(e => (e.SiteName != null && e.SiteName.Contains(t))
                             || (e.ConfiguredText != null && e.ConfiguredText.Contains(t))
                             || (e.TransmittedText != null && e.TransmittedText.Contains(t))
                             || (e.Details != null && e.Details.Contains(t)));
        }
        return q.OrderByDescending(e => e.ReceivedUtc).ThenByDescending(e => e.Id);
    }
}
