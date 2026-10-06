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
        NotificationTemplates.TemplateSet? templates = null;
        var kind = NotificationTemplates.KindOf(target.Category, ev, activation);

        foreach (var rule in rules)
        {
            if (activation ? !rule.OnActivation : !rule.OnRestore) continue;
            if (rule.Contact is not { } contact || contact.IsPausedOn(today) || !IsAvailable(rule.Channel)) continue;
            var recipient = rule.Channel == NotificationChannel.Sms ? contact.MobilePhone : contact.Email;
            if (string.IsNullOrWhiteSpace(recipient) || suppressed.Contains(recipient)) continue;

            int delay = activation ? Math.Max(0, rule.DelayMinutes) : 0;
            templates ??= await NotificationTemplates.LoadAsync(db, ct);
            if (AlarmCollector.Applies(contact, ev, target, activation, delay))
            {
                await AlarmCollector.AddAsync(db, site, ev, contact, rule.Channel, recipient, templates, tz, nowUtc, ct);
                continue;
            }
            var due = nowUtc.AddMinutes(delay);
            var (subject, body) = templates.Render(rule.Channel, kind, NotificationTemplates.EventValues(site, ev, contact, tz, eventCodes, delay));
            db.Outbox.Add(new NotificationOutbox
            {
                Event = ev,
                Channel = rule.Channel,
                Recipient = recipient,
                Subject = subject,
                Body = body,
                CreatedUtc = nowUtc,
                NextAttemptUtc = due,
                DelayedUntilUtc = delay > 0 ? due : null,
                ConditionKey = target.ConditionKey,
                HeldBy = activation ? null : await AlarmCollector.HoldingBatchAsync(db, site, ev, rule.Channel, recipient, ct),
                IsHtml = NotificationTemplates.IsHtml(rule.Channel),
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
}
