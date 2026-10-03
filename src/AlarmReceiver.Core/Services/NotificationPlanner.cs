using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>Erzeugt Einträge in der Benachrichtigungs-Warteschlange anhand der Regeln eines Objekts.</summary>
public static class NotificationPlanner
{
    /// <param name="lineId">Linie des Ereignisses; null = Systemereignis des Objekts.</param>
    /// <param name="activation">true: Auslösung/Scharf/Ausfall, false: Rücksetzung/Unscharf/Wiederherstellung.</param>
    public static async Task PlanAsync(AlarmDbContext db, Site site, AlarmEvent ev, int? lineId, bool activation,
        TimeZoneInfo tz, DateTime nowUtc, CancellationToken ct, EventCodeTable? eventCodes = null)
    {
        if (!site.Enabled) return;

        var rules = await db.NotificationRules
            .Include(r => r.Contact)
            .Where(r => r.SiteId == site.Id && r.LineId == lineId)
            .ToListAsync(ct);

        foreach (var rule in rules)
        {
            if (activation ? !rule.OnActivation : !rule.OnRestore) continue;
            if (rule.Channel != NotificationChannel.Email || string.IsNullOrWhiteSpace(rule.Contact?.Email)) continue;

            db.Outbox.Add(new NotificationOutbox
            {
                Event = ev,
                Channel = rule.Channel,
                Recipient = rule.Contact.Email!,
                Subject = Subject(site, ev),
                Body = Body(site, ev, rule.Contact, tz, eventCodes),
                CreatedUtc = nowUtc,
                NextAttemptUtc = nowUtc,
            });
        }
    }

    public static string KindText(EventKind kind, LineType? lineType = null) => kind switch
    {
        EventKind.LineActivated => lineType switch
        {
            LineType.Alarm => "Alarm",
            LineType.Fault => "Störung",
            LineType.Technical => "Technische Meldung",
            _ => "Ausgelöst",
        },
        EventKind.LineRestored => "Zurückgesetzt",
        EventKind.Armed => "Scharf",
        EventKind.Disarmed => "Unscharf",
        EventKind.TestMessage => "Testmeldung",
        EventKind.PathFailure => "Ausfall Übertragungsweg",
        EventKind.PathRestored => "Übertragungsweg wiederhergestellt",
        EventKind.ArmWindowNotArmed => "Nicht fristgerecht scharf geschaltet",
        EventKind.DisarmOutsideWindow => "Unscharf außerhalb Zeitfenster",
        EventKind.ArmWindowViolationCleared => "Zeitfensterverletzung beendet",
        EventKind.ConnectionEstablished => "Verbindung aufgebaut",
        EventKind.ConnectionClosed => "Verbindung getrennt",
        EventKind.UnknownTransmitter => "Unbekannte AÜE",
        EventKind.ProtocolError => "Protokollfehler",
        EventKind.UnknownLine => "Nicht konfigurierte Linie",
        EventKind.DeviceMessage => "Gerätemeldung",
        _ => "Systemmeldung",
    };

    private static string Subject(Site site, AlarmEvent ev)
    {
        var sb = new StringBuilder();
        sb.Append(KindText(ev.Kind, ev.LineType)).Append(": ").Append(site.Name);
        if (ev.LineNumber is { } n) sb.Append(" – Linie ").Append(n);
        if (!string.IsNullOrWhiteSpace(ev.ConfiguredText)) sb.Append(' ').Append(ev.ConfiguredText);
        return sb.ToString();
    }

    private static string Body(Site site, AlarmEvent ev, Contact contact, TimeZoneInfo tz, EventCodeTable? eventCodes)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(ev.ReceivedUtc, tz);
        var sb = new StringBuilder();
        sb.AppendLine($"Hallo {contact.Name},");
        sb.AppendLine();
        sb.AppendLine($"für das Objekt \"{site.Name}\" wurde folgendes Ereignis empfangen:");
        sb.AppendLine();
        sb.AppendLine($"Ereignis:          {KindText(ev.Kind, ev.LineType)}");
        if (ev.LineNumber is { } n) sb.AppendLine($"Linie:             {n}");
        if (!string.IsNullOrWhiteSpace(ev.ConfiguredText)) sb.AppendLine($"Linientext:        {ev.ConfiguredText}");
        if (!string.IsNullOrWhiteSpace(ev.TransmittedText)) sb.AppendLine($"Übertragener Text: {ev.TransmittedText}");
        if (ev.MessageCode is { } mc && eventCodes?.ForVds2465(mc) is { } code)
            sb.AppendLine($"Meldungsart:       {code.DisplayText} ({eventCodes.CategoryName(code.Category)}, VdS 2465-5 {code.Key})");
        if (!string.IsNullOrWhiteSpace(ev.Details)) sb.AppendLine($"Details:           {ev.Details}");
        if (ev.Path is { } p) sb.AppendLine($"Übertragungsweg:   {(p == PathRole.Primary ? "Primär" : "Sekundär")}");
        sb.AppendLine($"Empfangen:         {local:dd.MM.yyyy HH:mm:ss}");
        if (ev.TransmitterTimestamp is { } t) sb.AppendLine($"Zeit laut AÜE:     {t:dd.MM.yyyy HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("Objekt:");
        sb.AppendLine($"  {site.Name}{(string.IsNullOrWhiteSpace(site.SiteNumber) ? "" : $" ({site.SiteNumber})")}");
        if (!string.IsNullOrWhiteSpace(site.AddressLine)) sb.AppendLine($"  {site.AddressLine}");
        sb.AppendLine();
        sb.AppendLine("Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.");
        return sb.ToString();
    }
}
