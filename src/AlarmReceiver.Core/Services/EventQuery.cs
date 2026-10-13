using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

public enum EventCategory
{
    All,
    Lines,
    Critical,
    ArmState,
    Paths,
    System,

    /// <summary>Atypische Scharfschaltung, siehe <see cref="AtypicalArmDetector"/>.</summary>
    AtypicalArm,

    /// <summary>Atypische Unscharfschaltung, siehe <see cref="AtypicalArmDetector"/>.</summary>
    AtypicalDisarm,
}

/// <summary>Filter für die Meldungshistorie (Oberfläche und Export).</summary>
public sealed class EventQuery
{
    public int? SiteId { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public EventCategory Category { get; set; } = EventCategory.All;
    public bool IncludeTests { get; set; }
    public string? Text { get; set; }

    public async Task<IQueryable<AlarmEvent>> ApplyAsync(IQueryable<AlarmEvent> q, TimeZoneInfo tz, CancellationToken ct = default)
    {
        if (SiteId is { } siteId) q = q.Where(e => e.SiteId == siteId);
        DateTime? fromUtc = From is { } from ? TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), tz) : null;
        DateTime? toUtc = To is { } to ? TimeZoneInfo.ConvertTimeToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), tz) : null;

        if (Category is EventCategory.AtypicalArm or EventCategory.AtypicalDisarm)
        {
            // Schaltfolgen über die Grenzen des Zeitraums hinaus laden, damit Folgen am Rand vollständig erkannt werden.
            var arm = q.Where(e => e.Kind == EventKind.Armed || e.Kind == EventKind.Disarmed);
            if (fromUtc is { } f)
            {
                var start = f - AtypicalArmDetector.MaxSpan;
                arm = arm.Where(e => e.ReceivedUtc >= start);
            }
            if (toUtc is { } t)
            {
                var end = t + AtypicalArmDetector.MaxSpan;
                arm = arm.Where(e => e.ReceivedUtc < end);
            }
            var events = await arm
                .Select(e => new AtypicalArmDetector.ArmEvent(e.Id, e.SiteId, e.LineNumber, e.Kind == EventKind.Armed, e.ReceivedUtc))
                .ToListAsync(ct);
            var ids = AtypicalArmDetector.Find(events, arm: Category == EventCategory.AtypicalArm).ToList();
            q = q.Where(e => ids.Contains(e.Id));
        }

        if (fromUtc is { } fu) q = q.Where(e => e.ReceivedUtc >= fu);
        if (toUtc is { } tu) q = q.Where(e => e.ReceivedUtc < tu);
        if (!IncludeTests) q = q.Where(e => e.Kind != EventKind.TestMessage);

        q = Category switch
        {
            EventCategory.Lines => q.Where(e => e.Kind == EventKind.LineActivated || e.Kind == EventKind.LineRestored || e.Kind == EventKind.UnknownLine
                                                || e.Kind == EventKind.Acknowledged),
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

    /// <summary>Kurzbeschreibung der Kategorie für Oberfläche und Export.</summary>
    public static string CategoryName(EventCategory c) => c switch
    {
        EventCategory.Critical => "nur kritische",
        EventCategory.Lines => "Linienmeldungen",
        EventCategory.ArmState => "Scharf/Unscharf",
        EventCategory.Paths => "Übertragungswege",
        EventCategory.System => "System",
        EventCategory.AtypicalArm => "atypische Scharfschaltung",
        EventCategory.AtypicalDisarm => "atypische Unscharfschaltung",
        _ => "alle",
    };
}
