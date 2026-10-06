using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>Zeile der Benachrichtigungsmatrix, auf die sich ein Ereignis bezieht.</summary>
/// <param name="ConditionKey">
/// Zustand, den Auslösung und Rücksetzung gemeinsam haben (z. B. „line:12“). Damit verwirft eine Rücksetzung
/// noch verzögerte Auslösebenachrichtigungen; null = keine Verknüpfung.
/// </param>
public sealed record NotificationTarget(NotificationCategory Category, int? LineId = null, int? AreaId = null, string? ConditionKey = null)
{
    public static NotificationTarget ForLine(Line line) => new(NotificationCategory.Line, line.Id, ConditionKey: $"line:{line.Id}");

    public static NotificationTarget ForPath(int siteId, PathRole role) =>
        new(role == PathRole.Primary ? NotificationCategory.PathPrimary : NotificationCategory.PathSecondary,
            ConditionKey: $"path:{siteId}:{role}");

    public static NotificationTarget TotalFailure(int siteId) => new(NotificationCategory.TotalFailure, ConditionKey: $"total:{siteId}");

    public static NotificationTarget ArmWindow(int areaId, int lineId) =>
        new(NotificationCategory.ArmWindow, AreaId: areaId, ConditionKey: $"arm:{lineId}");

    public static NotificationTarget Device(int siteId, string? condition) =>
        new(NotificationCategory.Device, ConditionKey: condition is null ? null : $"device:{siteId}:{condition}");
}

/// <summary>Erzeugt Einträge in der Benachrichtigungs-Warteschlange anhand der Regeln eines Objekts.</summary>
public static class NotificationPlanner
{
    /// <summary>Kanäle mit Versandimplementierung. SMS ist vorbereitet (Regeln, Mobilnummer), wird aber noch nicht versendet.</summary>
    public static bool IsAvailable(NotificationChannel channel) => channel == NotificationChannel.Email;

    /// <param name="activation">true: Auslösung/Ausfall/Verletzung, false: Rücksetzung/Wiederherstellung/Ende.</param>
    public static async Task PlanAsync(AlarmDbContext db, Site site, AlarmEvent ev, NotificationTarget target, bool activation,
        TimeZoneInfo tz, DateTime nowUtc, CancellationToken ct, EventCodeTable? eventCodes = null)
    {
        if (!site.Enabled) return;

        // Rücksetzung vor Ablauf der Verzögerung: Auslösebenachrichtigung verwerfen, dann auch keine Rücksetzung melden.
        var suppressed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!activation && target.ConditionKey is { } key)
        {
            var stored = await db.Outbox
                .Where(o => o.ConditionKey == key && o.SentUtc == null && !o.Abandoned && o.DelayedUntilUtc > nowUtc)
                .ToListAsync(ct);
            var pending = stored.Concat(db.Outbox.Local.Where(o => o.ConditionKey == key && o.SentUtc == null && !o.Abandoned
                                                                   && o.DelayedUntilUtc > nowUtc && !stored.Contains(o)));
            foreach (var o in pending)
            {
                o.Abandoned = true;
                o.LastError = "Vor Ablauf der Verzögerung zurückgesetzt – nicht versendet.";
                suppressed.Add(o.Recipient);
            }
        }

        var rules = await db.NotificationRules
            .Include(r => r.Contact)
            .Where(r => r.SiteId == site.Id && r.Category == target.Category && r.LineId == target.LineId && r.AreaId == target.AreaId)
            .ToListAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz));

        foreach (var rule in rules)
        {
            if (activation ? !rule.OnActivation : !rule.OnRestore) continue;
            if (rule.Contact is not { } contact || contact.IsPausedOn(today) || !IsAvailable(rule.Channel)) continue;
            var recipient = rule.Channel == NotificationChannel.Sms ? contact.MobilePhone : contact.Email;
            if (string.IsNullOrWhiteSpace(recipient) || suppressed.Contains(recipient)) continue;

            int delay = activation ? Math.Max(0, rule.DelayMinutes) : 0;
            if (AlarmCollector.Applies(contact, ev, target, activation, delay))
            {
                await AlarmCollector.AddAsync(db, site, ev, contact, rule.Channel, recipient, tz, nowUtc, ct);
                continue;
            }
            var due = nowUtc.AddMinutes(delay);
            db.Outbox.Add(new NotificationOutbox
            {
                Event = ev,
                Channel = rule.Channel,
                Recipient = recipient,
                Subject = Subject(site, ev),
                Body = Body(site, ev, contact, tz, eventCodes, delay),
                CreatedUtc = nowUtc,
                NextAttemptUtc = due,
                DelayedUntilUtc = delay > 0 ? due : null,
                ConditionKey = target.ConditionKey,
                HeldBy = activation ? null : await AlarmCollector.HoldingBatchAsync(db, site, ev, rule.Channel, recipient, ct),
            });
        }
    }

    public static string KindText(EventKind kind, LineType? lineType = null) => kind switch
    {
        EventKind.LineActivated => lineType switch
        {
            LineType.General => "Meldung",
            LineType.ArmState or null => "Ausgelöst",
            { } t => LineTypeName(t),
        },
        EventKind.LineRestored => "Zurückgesetzt",
        EventKind.Armed => "Scharf",
        EventKind.Disarmed => "Unscharf",
        EventKind.TestMessage => "Testmeldung",
        EventKind.PathFailure => "Störung Übertragungsweg",
        EventKind.PathRestored => "Übertragungsweg wiederhergestellt",
        EventKind.TotalPathFailure => "Ausfall aller Übertragungswege",
        EventKind.TotalPathRestored => "Gesamtausfall beendet",
        EventKind.ArmWindowNotArmed => "Nicht fristgerecht scharf geschaltet",
        EventKind.DisarmOutsideWindow => "Unscharf außerhalb Zeitfenster",
        EventKind.ArmWindowNotDisarmed => "Nicht fristgerecht unscharf geschaltet",
        EventKind.ArmedInsideDisarmWindow => "Scharf innerhalb Pflicht-Unscharfzeit",
        EventKind.ArmWindowViolationCleared => "Zeitfensterverletzung beendet",
        EventKind.ConnectionEstablished => "Verbindung aufgebaut",
        EventKind.ConnectionClosed => "Verbindung getrennt",
        EventKind.UnknownTransmitter => "Unbekannte AÜE",
        EventKind.ProtocolError => "Protokollfehler",
        EventKind.UnknownLine => "Nicht konfigurierte Linie",
        EventKind.DeviceMessage => "Gerätemeldung",
        _ => "Systemmeldung",
    };

    public static string LineTypeName(LineType t) => t switch
    {
        LineType.Burglary => "Einbruch",
        LineType.HoldUp => "Überfall",
        LineType.Tamper => "Sabotage",
        LineType.Fire => "Brand",
        LineType.Water => "Wasser",
        LineType.Gas => "Gas",
        LineType.Alarm => "Alarm",
        LineType.Fault => "Störung",
        LineType.Technical => "Technische Meldung",
        LineType.Shutdown => "Abschaltung",
        LineType.General => "Allgemeine Meldung",
        _ => "Scharf/Unscharf",
    };

    private static string Subject(Site site, AlarmEvent ev)
    {
        var sb = new StringBuilder();
        sb.Append(KindText(ev.Kind, ev.LineType)).Append(": ").Append(site.Name);
        if (!string.IsNullOrWhiteSpace(ev.AreaName)) sb.Append(" – ").Append(ev.AreaName);
        if (ev.LineNumber is { } n) sb.Append(" – Linie ").Append(n);
        if (!string.IsNullOrWhiteSpace(ev.ConfiguredText)) sb.Append(' ').Append(ev.ConfiguredText);
        return sb.ToString();
    }

    private static string Body(Site site, AlarmEvent ev, Contact contact, TimeZoneInfo tz, EventCodeTable? eventCodes, int delayMinutes)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(ev.ReceivedUtc, tz);
        var sb = new StringBuilder();
        sb.AppendLine($"Hallo {contact.Name},");
        sb.AppendLine();
        sb.AppendLine($"für das Objekt \"{site.Name}\" wurde folgendes Ereignis empfangen:");
        sb.AppendLine();
        sb.AppendLine($"Ereignis:          {KindText(ev.Kind, ev.LineType)}");
        if (!string.IsNullOrWhiteSpace(ev.AreaName)) sb.AppendLine($"Sicherungsbereich: {ev.AreaName}");
        if (ev.LineNumber is { } n) sb.AppendLine($"Linie:             {n}");
        if (!string.IsNullOrWhiteSpace(ev.ConfiguredText)) sb.AppendLine($"Linientext:        {ev.ConfiguredText}");
        if (!string.IsNullOrWhiteSpace(ev.TransmittedText)) sb.AppendLine($"Übertragener Text: {ev.TransmittedText}");
        if (ev.MessageCode is { } mc && eventCodes?.ForVds2465(mc) is { } code)
            sb.AppendLine($"Meldungsart:       {code.DisplayText} ({eventCodes.CategoryName(code.Category)}, VdS 2465-5 {code.Key})");
        if (!string.IsNullOrWhiteSpace(ev.Details)) sb.AppendLine($"Details:           {ev.Details}");
        if (ev.Path is { } p) sb.AppendLine($"Übertragungsweg:   {(p == PathRole.Primary ? "Primär" : "Sekundär")}");
        sb.AppendLine($"Empfangen:         {local:dd.MM.yyyy HH:mm:ss}");
        if (ev.TransmitterTimestamp is { } t) sb.AppendLine($"Zeit laut AÜE:     {t:dd.MM.yyyy HH:mm:ss}");
        if (delayMinutes > 0)
            sb.AppendLine($"Verzögerung:       {delayMinutes} min – der Zustand besteht seitdem unverändert.");
        sb.AppendLine();
        sb.AppendLine("Objekt:");
        sb.AppendLine($"  {site.Name}{(string.IsNullOrWhiteSpace(site.SiteNumber) ? "" : $" ({site.SiteNumber})")}");
        if (!string.IsNullOrWhiteSpace(site.AddressLine)) sb.AppendLine($"  {site.AddressLine}");
        sb.AppendLine();
        sb.AppendLine("Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.");
        return sb.ToString();
    }
}
