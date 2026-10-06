using System.Text;
using System.Text.Json;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Sammelbenachrichtigung für Alarmmeldungen: Nach der ersten Auslösung wird <see cref="InitialWait"/> gewartet; jede
/// weitere Alarmmeldung verlängert die Wartezeit um <see cref="Extension"/>, höchstens bis <see cref="MaxWait"/> nach der
/// ersten Auslösung. Danach geht eine Benachrichtigung mit Zusammenfassung je Linientext und Liste aller Meldungen hinaus.
/// Gesammelt wird je Objekt, Empfänger und Kanal; Meldungen nach dem Versand beginnen eine neue Sammlung.
/// </summary>
public static class AlarmCollector
{
    public static readonly TimeSpan InitialWait = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan Extension = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(240);

    /// <summary>
    /// Kurz vor dem Versand wird keine Meldung mehr angehängt, damit der Versand nicht mit einer Änderung zusammenfällt;
    /// sie beginnt dann eine neue Sammlung.
    /// </summary>
    public static readonly TimeSpan SendMargin = TimeSpan.FromSeconds(2);

    public sealed record Item(DateTime ReceivedUtc, int? LineNumber, string? LineText, string? TransmittedText);

    public static string Key(int siteId) => $"collect:{siteId}";

    /// <summary>Gilt die Sammlung für dieses Ereignis? Nur Auslösungen von Alarmlinien ohne eigene Verzögerung, nur für Ansprechpartner mit Sammelbenachrichtigung.</summary>
    public static bool Applies(Contact contact, AlarmEvent ev, NotificationTarget target, bool activation, int delayMinutes) =>
        contact.CollectAlarms && activation && delayMinutes == 0
        && target.Category == NotificationCategory.Line && ev.Kind == EventKind.LineActivated && ev.Severity == EventSeverity.Alarm;

    /// <summary>
    /// Offene Sammelbenachrichtigung desselben Empfängers, die eine Auslösung dieser Linie enthält: Die Rücksetzung wird bis
    /// zu deren Versand zurückgehalten, damit sie nicht vor der Auslösung ankommt. Andere Empfänger sind nicht betroffen.
    /// </summary>
    public static async Task<NotificationOutbox?> HoldingBatchAsync(AlarmDbContext db, Site site, AlarmEvent ev,
        NotificationChannel channel, string recipient, CancellationToken ct)
    {
        if (ev.Kind != EventKind.LineRestored || ev.LineNumber is not { } line) return null;
        var key = Key(site.Id);
        // laden, damit gespeicherte und noch nicht gespeicherte Einträge gemeinsam in Local stehen
        await db.Outbox.Where(o => o.ConditionKey == key && o.Recipient == recipient && o.SentUtc == null && o.CollectStartUtc != null).LoadAsync(ct);
        return db.Outbox.Local
            .Where(o => o.ConditionKey == key && o.Recipient == recipient && o.Channel == channel
                        && o.SentUtc == null && !o.Abandoned && o.CollectStartUtc != null)
            .OrderByDescending(o => o.CollectStartUtc)
            .FirstOrDefault(o => Deserialize(o.CollectedItems).Any(i => i.LineNumber == line));
    }

    public static async Task AddAsync(AlarmDbContext db, Site site, AlarmEvent ev, Contact contact, NotificationChannel channel,
        string recipient, TimeZoneInfo tz, DateTime nowUtc, CancellationToken ct)
    {
        var key = Key(site.Id);
        var limit = nowUtc + SendMargin;
        var open = db.Outbox.Local.FirstOrDefault(o => Open(o, key, recipient, channel, limit))
                   ?? await db.Outbox.FirstOrDefaultAsync(o => o.ConditionKey == key && o.Recipient == recipient && o.Channel == channel
                                                              && o.SentUtc == null && !o.Abandoned && o.CollectStartUtc != null
                                                              && o.NextAttemptUtc > limit, ct);

        var item = new Item(ev.ReceivedUtc, ev.LineNumber, ev.ConfiguredText, ev.TransmittedText);
        List<Item> items;
        if (open is null)
        {
            items = [item];
            open = new NotificationOutbox
            {
                Event = ev,
                Channel = channel,
                Recipient = recipient,
                CreatedUtc = nowUtc,
                CollectStartUtc = nowUtc,
                NextAttemptUtc = nowUtc + InitialWait,
                ConditionKey = key,
            };
            db.Outbox.Add(open);
        }
        else
        {
            items = [.. Deserialize(open.CollectedItems), item];
            var max = open.CollectStartUtc!.Value + MaxWait;
            var next = open.NextAttemptUtc!.Value + Extension;
            open.NextAttemptUtc = next < max ? next : max;
        }

        bool truncated = open.NextAttemptUtc >= open.CollectStartUtc!.Value + MaxWait;
        open.CollectedItems = JsonSerializer.Serialize(items);
        open.Subject = Subject(site, items);
        open.Body = Body(site, contact, items, truncated, tz);
    }

    private static bool Open(NotificationOutbox o, string key, string recipient, NotificationChannel channel, DateTime limit) =>
        o.ConditionKey == key && o.Recipient == recipient && o.Channel == channel && o.SentUtc == null && !o.Abandoned
        && o.CollectStartUtc != null && o.NextAttemptUtc > limit;

    private static List<Item> Deserialize(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<Item>>(json) ?? [];

    private static string LineLabel(Item i) =>
        !string.IsNullOrWhiteSpace(i.LineText) ? i.LineText : i.LineNumber is { } n ? $"Linie {n}" : "ohne Linientext";

    public static string Subject(Site site, IReadOnlyList<Item> items) =>
        items.Count == 1
            ? $"Alarm: {site.Name} – {(items[0].LineNumber is { } n ? $"Linie {n} " : "")}{items[0].LineText}".TrimEnd()
            : $"Alarm: {site.Name} – {items.Count} Meldungen";

    public static string Body(Site site, Contact contact, IReadOnlyList<Item> items, bool truncated, TimeZoneInfo tz)
    {
        string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz).ToString("dd.MM.yyyy HH:mm:ss");

        var sb = new StringBuilder();
        sb.AppendLine($"Hallo {contact.Name},");
        sb.AppendLine();
        sb.AppendLine(items.Count == 1
            ? $"für das Objekt \"{site.Name}\" wurde folgende Alarmmeldung empfangen:"
            : $"für das Objekt \"{site.Name}\" wurden {items.Count} Alarmmeldungen empfangen ({Local(items[0].ReceivedUtc)} bis {Local(items[^1].ReceivedUtc)}):");
        sb.AppendLine();

        sb.AppendLine("Zusammenfassung:");
        var summary = items.GroupBy(LineLabel).OrderByDescending(g => g.Count()).ThenBy(g => g.Min(i => i.ReceivedUtc));
        foreach (var g in summary)
            sb.AppendLine($"  {g.Count(),4} ×  {g.Key}");
        sb.AppendLine();

        sb.AppendLine("Meldungen:");
        int lineWidth = Math.Max("ML-Text".Length, items.Max(i => LineLabel(i).Length));
        sb.AppendLine($"  {"Empfangen",-19}  {"ML-Text".PadRight(lineWidth)}  Übertragener Text");
        foreach (var i in items)
            sb.AppendLine($"  {Local(i.ReceivedUtc),-19}  {LineLabel(i).PadRight(lineWidth)}  {i.TransmittedText}".TrimEnd());
        sb.AppendLine();

        if (truncated)
        {
            sb.AppendLine($"Hinweis: Die maximale Sammelzeit von {MaxWait.TotalSeconds:0} Sekunden wurde erreicht. Es können weitere");
            sb.AppendLine("Meldungen vorhanden sein, die in dieser Benachrichtigung nicht enthalten sind.");
            sb.AppendLine();
        }

        sb.AppendLine("Objekt:");
        sb.AppendLine($"  {site.Name}{(string.IsNullOrWhiteSpace(site.SiteNumber) ? "" : $" ({site.SiteNumber})")}");
        if (!string.IsNullOrWhiteSpace(site.AddressLine)) sb.AppendLine($"  {site.AddressLine}");
        sb.AppendLine();
        sb.AppendLine("Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.");
        return sb.ToString();
    }
}
