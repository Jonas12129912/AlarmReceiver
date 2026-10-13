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
/// Gesammelt wird je Objekt, Empfänger und Kanal; Meldungen nach dem Versand bzw. nach einem fehlgeschlagenen
/// Versandversuch beginnen eine neue Sammlung.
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
        string recipient, NotificationTemplates.TemplateSet templates, TimeZoneInfo tz, DateTime nowUtc, CancellationToken ct)
    {
        var key = Key(site.Id);
        var limit = nowUtc + SendMargin;
        var open = db.Outbox.Local.FirstOrDefault(o => Open(o, key, recipient, channel, limit))
                   ?? await db.Outbox.FirstOrDefaultAsync(o => o.ConditionKey == key && o.Recipient == recipient && o.Channel == channel
                                                              && o.SentUtc == null && !o.Abandoned && o.CollectStartUtc != null
                                                              && o.Attempts == 0 && o.LastError == null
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
        (open.Subject, open.Body) = templates.Render(channel, NotificationTemplateKind.CollectedAlarms, Values(site, contact, items, truncated, tz));
        open.IsHtml = NotificationTemplates.IsHtml(channel);
    }

    /// <summary>
    /// Sammlung, die noch verlängert werden darf. Nach dem ersten Versuch (auch „nicht eingerichtet“) nicht mehr: Sie
    /// gehört dann zu den Nachrichten in Wiederholung, die der Versand jederzeit vorzeitig aufgreifen kann (z. B. sobald
    /// der SMTP-Server wieder erreichbar ist) – eine während des Versands angehängte Meldung ginge sonst verloren.
    /// </summary>
    private static bool Open(NotificationOutbox o, string key, string recipient, NotificationChannel channel, DateTime limit) =>
        o.ConditionKey == key && o.Recipient == recipient && o.Channel == channel && o.SentUtc == null && !o.Abandoned
        && o.CollectStartUtc != null && o.Attempts == 0 && o.LastError == null && o.NextAttemptUtc > limit;

    private static List<Item> Deserialize(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<Item>>(json) ?? [];

    private static string LineLabel(Item i) =>
        !string.IsNullOrWhiteSpace(i.LineText) ? i.LineText : i.LineNumber is { } n ? $"Linie {n}" : "ohne Linientext";

    public static readonly string TruncatedHint =
        $"Hinweis: Die maximale Sammelzeit von {MaxWait.TotalSeconds:0} Sekunden wurde erreicht. Es können weitere Meldungen vorhanden sein, die in dieser Benachrichtigung nicht enthalten sind.";

    private static List<IGrouping<string, Item>> Summary(IReadOnlyList<Item> items) =>
        [.. items.GroupBy(LineLabel).OrderByDescending(g => g.Count()).ThenBy(g => g.Min(i => i.ReceivedUtc))];

    /// <summary>Anzahl je Linientext als HTML-Tabelle.</summary>
    public static string SummaryHtml(IReadOnlyList<Item> items)
    {
        var sb = new StringBuilder("<table cellpadding=\"3\" cellspacing=\"0\">\n");
        foreach (var g in Summary(items))
            sb.Append($"<tr><td align=\"right\">{g.Count()} ×</td><td>{HtmlText.Encode(g.Key)}</td></tr>\n");
        return sb.Append("</table>").ToString();
    }

    /// <summary>Alle Meldungen als HTML-Tabelle (Eingang, ML-Text, übertragener Text).</summary>
    public static string ListHtml(IReadOnlyList<Item> items, TimeZoneInfo tz)
    {
        var sb = new StringBuilder("<table cellpadding=\"3\" cellspacing=\"0\">\n<tr><th align=\"left\">Empfangen</th><th align=\"left\">ML-Text</th><th align=\"left\">Übertragener Text</th></tr>\n");
        foreach (var i in items)
            sb.Append($"<tr><td>{Local(i.ReceivedUtc, tz)}</td><td>{HtmlText.Encode(LineLabel(i))}</td><td>{HtmlText.Encode(i.TransmittedText)}</td></tr>\n");
        return sb.Append("</table>").ToString();
    }

    private static string Local(DateTime utc, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz).ToString("dd.MM.yyyy HH:mm:ss");

    /// <summary>Werte für die Vorlage „Sammelbenachrichtigung Alarme“.</summary>
    public static TemplateValues Values(Site site, Contact contact, IReadOnlyList<Item> items, bool truncated, TimeZoneInfo tz)
    {
        var summary = Summary(items);
        var v = NotificationTemplates.SiteValues(site, contact);
        v["Anzahl"] = items.Count.ToString();
        v["AnzahlText"] = items.Count == 1 ? "wurde folgende Alarmmeldung" : $"wurden {items.Count} Alarmmeldungen";
        v["Inhalt"] = items.Count == 1
            ? $"{(items[0].LineNumber is { } n ? $"Linie {n} " : "")}{items[0].LineText}".TrimEnd()
            : $"{items.Count} Meldungen";
        v["Zeitraum"] = items.Count == 1 ? null : $"{Local(items[0].ReceivedUtc, tz)} bis {Local(items[^1].ReceivedUtc, tz)}";
        v.SetHtml("Zusammenfassung", SummaryHtml(items));
        v["ZusammenfassungKurz"] = string.Join(", ", summary.Select(g => $"{g.Count()}× {g.Key}"));
        v.SetHtml("Meldungen", ListHtml(items, tz));
        v["Hinweis"] = truncated ? TruncatedHint : null;
        return v;
    }
}
