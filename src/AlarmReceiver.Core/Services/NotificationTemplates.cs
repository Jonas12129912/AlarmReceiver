using System.Text;
using System.Text.RegularExpressions;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>Platzhalter einer Vorlage mit Beschreibung und Beispielwert für die Vorschau.</summary>
/// <param name="SampleHtml">Beispiel für HTML-Werte (Tabellen); null = Text.</param>
public sealed record TemplatePlaceholder(string Name, string Description, string Sample, string? SampleHtml = null);

/// <summary>
/// Werte für eine Vorlage. Werte sind Text und werden in HTML-Vorlagen maskiert; mit <see cref="SetHtml"/> gesetzte
/// Werte sind bereits HTML (z. B. Tabellen) und werden in Textvorlagen in Text umgewandelt.
/// </summary>
public sealed class TemplateValues() : Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
{
    private readonly HashSet<string> _html = new(StringComparer.OrdinalIgnoreCase);

    public void SetHtml(string name, string? html)
    {
        this[name] = html;
        _html.Add(name);
    }

    public bool IsHtml(string name) => _html.Contains(name);
}

/// <summary>
/// Benachrichtigungsvorlagen je Versandweg und Meldungstyp. E-Mail-Texte sind HTML (die Textfassung entsteht
/// automatisch, <see cref="HtmlText"/>), SMS-Texte sind reiner Text. Syntax:
/// <list type="bullet">
/// <item><c>{{Name}}</c> – Platzhalter.</item>
/// <item><c>[[ … ]]</c> – optionaler Abschnitt, entfällt, wenn ein darin enthaltener Platzhalter leer ist.</item>
/// <item>Eine Zeile mit Platzhaltern, die alle leer sind, entfällt ganz; mehrere Leerzeilen werden zu einer.</item>
/// </list>
/// Die Standardvorlagen entsprechen inhaltlich den bisher fest eingebauten Texten.
/// </summary>
public static partial class NotificationTemplates
{
    public const int MaxBodyLength = 8000;

    /// <summary>Übliche Länge einer einzelnen SMS; längere Texte werden in mehreren Teilen versendet.</summary>
    public const int SmsSegmentLength = 160;

    public static string KindName(NotificationTemplateKind k) => k switch
    {
        NotificationTemplateKind.LineAlarm => "Alarm (Auslösung Alarmlinie)",
        NotificationTemplateKind.LineOther => "Auslösung sonstige Linie (Störung, Meldung)",
        NotificationTemplateKind.LineRestored => "Rücksetzung Meldelinie",
        NotificationTemplateKind.Armed => "Scharfschaltung",
        NotificationTemplateKind.Disarmed => "Unscharfschaltung",
        NotificationTemplateKind.PathFailure => "Störung Übertragungsweg",
        NotificationTemplateKind.PathRestored => "Übertragungsweg wiederhergestellt",
        NotificationTemplateKind.TotalFailure => "Gesamtausfall",
        NotificationTemplateKind.TotalRestored => "Gesamtausfall beendet",
        NotificationTemplateKind.ArmWindowViolation => "Zeitfensterverletzung",
        NotificationTemplateKind.ArmWindowCleared => "Zeitfensterverletzung beendet",
        NotificationTemplateKind.DeviceActivated => "Gerätemeldung",
        NotificationTemplateKind.DeviceRestored => "Gerätemeldung zurückgesetzt",
        _ => "Sammelbenachrichtigung Alarme",
    };

    public static string ChannelName(NotificationChannel c) => c switch
    {
        NotificationChannel.Email => "E-Mail",
        NotificationChannel.Push => "Push (App)",
        _ => "SMS",
    };

    /// <summary>E-Mail-Vorlagen sind HTML.</summary>
    public static bool IsHtml(NotificationChannel c) => c == NotificationChannel.Email;

    /// <summary>Meldungstyp eines Ereignisses für die Auswahl der Vorlage.</summary>
    public static NotificationTemplateKind KindOf(NotificationCategory category, AlarmEvent ev, bool activation) => category switch
    {
        NotificationCategory.Line => ev.Kind switch
        {
            EventKind.Armed => NotificationTemplateKind.Armed,
            EventKind.Disarmed => NotificationTemplateKind.Disarmed,
            _ when !activation => NotificationTemplateKind.LineRestored,
            _ => ev.Severity == EventSeverity.Alarm ? NotificationTemplateKind.LineAlarm : NotificationTemplateKind.LineOther,
        },
        NotificationCategory.PathPrimary or NotificationCategory.PathSecondary =>
            activation ? NotificationTemplateKind.PathFailure : NotificationTemplateKind.PathRestored,
        NotificationCategory.TotalFailure => activation ? NotificationTemplateKind.TotalFailure : NotificationTemplateKind.TotalRestored,
        NotificationCategory.ArmWindow => activation ? NotificationTemplateKind.ArmWindowViolation : NotificationTemplateKind.ArmWindowCleared,
        _ => activation ? NotificationTemplateKind.DeviceActivated : NotificationTemplateKind.DeviceRestored,
    };

    // ---------------------------------------------------------------- Platzhalter

    private static readonly TemplatePlaceholder[] Common =
    [
        new("Ansprechpartner", "Name des Ansprechpartners", "Wache Nord"),
        new("Objekt", "Name des Objekts", "Lager Nord"),
        new("Objektnummer", "interne Objektnummer", "4711"),
        new("Adresse", "Anschrift des Objekts", "Hafenstraße 12, 47051 Duisburg"),
    ];

    private static readonly TemplatePlaceholder[] EventPlaceholders =
    [
        .. Common,
        new("Ereignis", "Art des Ereignisses, z. B. „Einbruch“, „Zurückgesetzt“, „Scharf“", "Einbruch"),
        new("Bereich", "Sicherungsbereich", "SB 1 Lager"),
        new("Linie", "Nummer der Meldelinie", "3"),
        new("Linientext", "Text der Meldelinie (ML-Text)", "Einbruch Halle"),
        new("Text", "übertragener Text", "BWM 1"),
        new("Meldungsart", "Meldungsart laut Eventcodetabelle VdS 2465-5", "Einbruch – Ausgelöst (Einbruch, VdS 2465-5 1.1.1)"),
        new("Details", "weitere Angaben zum Ereignis", "GMA 0, Bereich 1, Adr 3"),
        new("Weg", "Übertragungsweg (Primär/Sekundär)", "Primär"),
        new("Empfangen", "Empfangszeit (Ortszeit)", "06.10.2026 06:12:03"),
        new("ZeitAUE", "Zeitstempel der AÜE", "06.10.2026 06:11:58"),
        new("Verzoegerung", "eingestellte Verzögerung, leer ohne Verzögerung", "5 min"),
    ];

    private static readonly AlarmCollector.Item[] SampleItems =
    [
        new(new DateTime(2026, 10, 6, 6, 12, 3, DateTimeKind.Utc), 3, "Einbruch Halle", "BWM 1"),
        new(new DateTime(2026, 10, 6, 6, 12, 17, DateTimeKind.Utc), 3, "Einbruch Halle", "BWM 2"),
        new(new DateTime(2026, 10, 6, 6, 12, 34, DateTimeKind.Utc), 6, "Sabotage Zentrale", "Deckelkontakt"),
        new(new DateTime(2026, 10, 6, 6, 13, 1, DateTimeKind.Utc), 3, "Einbruch Halle", "BWM 4"),
    ];

    private static readonly TemplatePlaceholder[] CollectedPlaceholders =
    [
        .. Common,
        new("Anzahl", "Anzahl der Meldungen", "4"),
        new("AnzahlText", "„wurde folgende Alarmmeldung“ bzw. „wurden 4 Alarmmeldungen“", "wurden 4 Alarmmeldungen"),
        new("Inhalt", "Kurzinhalt für den Betreff: „Linie 3 Einbruch Halle“ bzw. „4 Meldungen“", "4 Meldungen"),
        new("Zeitraum", "erste bis letzte Meldung, leer bei nur einer Meldung", "06.10.2026 06:12:03 bis 06.10.2026 06:13:01"),
        new("Zusammenfassung", "Anzahl je Linientext (Tabelle)", "", AlarmCollector.SummaryHtml(SampleItems)),
        new("ZusammenfassungKurz", "Anzahl je Linientext in einer Zeile", "3× Einbruch Halle, 1× Sabotage Zentrale"),
        new("Meldungen", "Liste aller Meldungen mit Eingang, ML-Text und übertragenem Text (Tabelle)", "",
            AlarmCollector.ListHtml(SampleItems, TimeZoneInfo.Utc)),
        new("Hinweis", "Hinweis auf möglicherweise weitere Meldungen, leer wenn die Sammelzeit nicht ausgeschöpft wurde",
            AlarmCollector.TruncatedHint),
    ];

    public static IReadOnlyList<TemplatePlaceholder> Placeholders(NotificationTemplateKind kind) =>
        kind == NotificationTemplateKind.CollectedAlarms ? CollectedPlaceholders : EventPlaceholders;

    public static TemplateValues SampleValues(NotificationTemplateKind kind)
    {
        var v = new TemplateValues();
        foreach (var p in Placeholders(kind))
        {
            if (p.SampleHtml is not null) v.SetHtml(p.Name, p.SampleHtml);
            else v[p.Name] = p.Sample;
        }
        return v;
    }

    // ---------------------------------------------------------------- Standardvorlagen

    private const string EventBodyHtml = """
        <p>Hallo {{Ansprechpartner}},</p>
        <p>für das Objekt „{{Objekt}}“ wurde folgendes Ereignis empfangen:</p>
        <table cellpadding="3" cellspacing="0">
        <tr><td>Ereignis:</td><td><strong>{{Ereignis}}</strong></td></tr>
        <tr><td>Sicherungsbereich:</td><td>{{Bereich}}</td></tr>
        <tr><td>Linie:</td><td>{{Linie}}</td></tr>
        <tr><td>Linientext:</td><td>{{Linientext}}</td></tr>
        <tr><td>Übertragener Text:</td><td>{{Text}}</td></tr>
        <tr><td>Meldungsart:</td><td>{{Meldungsart}}</td></tr>
        <tr><td>Details:</td><td>{{Details}}</td></tr>
        <tr><td>Übertragungsweg:</td><td>{{Weg}}</td></tr>
        <tr><td>Empfangen:</td><td>{{Empfangen}}</td></tr>
        <tr><td>Zeit laut AÜE:</td><td>{{ZeitAUE}}</td></tr>
        <tr><td>Verzögerung:</td><td>{{Verzoegerung}} – der Zustand besteht seitdem unverändert.</td></tr>
        </table>
        <p>Objekt:<br>
        {{Objekt}}[[ ({{Objektnummer}})]]<br>
        [[{{Adresse}}]]
        </p>
        <p><small>Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.</small></p>
        """;

    private const string EventSubject = "{{Ereignis}}: {{Objekt}}[[ – {{Bereich}}]][[ – Linie {{Linie}}]][[ {{Linientext}}]]";

    private const string CollectedBodyHtml = """
        <p>Hallo {{Ansprechpartner}},</p>
        <p>für das Objekt „{{Objekt}}“ {{AnzahlText}} empfangen[[ ({{Zeitraum}})]]:</p>
        <p><strong>Zusammenfassung:</strong></p>
        {{Zusammenfassung}}
        <p><strong>Meldungen:</strong></p>
        {{Meldungen}}
        [[<p><strong>{{Hinweis}}</strong></p>]]
        <p>Objekt:<br>
        {{Objekt}}[[ ({{Objektnummer}})]]<br>
        [[{{Adresse}}]]
        </p>
        <p><small>Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.</small></p>
        """;

    public static (string? Subject, string Body) Default(NotificationChannel channel, NotificationTemplateKind kind) =>
        (channel, kind) switch
        {
            (NotificationChannel.Email, NotificationTemplateKind.CollectedAlarms) => ("Alarm: {{Objekt}} – {{Inhalt}}", CollectedBodyHtml),
            (NotificationChannel.Email, _) => (EventSubject, EventBodyHtml),
            (_, NotificationTemplateKind.CollectedAlarms) => (null, "Alarm {{Objekt}}: {{Anzahl}} Meldungen – {{ZusammenfassungKurz}}"),
            _ => (null, "{{Ereignis}}: {{Objekt}}[[ – Linie {{Linie}}]][[ {{Linientext}}]][[ ({{Text}})]] {{Empfangen}}"),
        };

    // ---------------------------------------------------------------- Ausgabe

    [GeneratedRegex(@"\{\{\s*([A-Za-z]+)\s*\}\}")]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"\[\[(.*?)\]\]", RegexOptions.Singleline)]
    private static partial Regex OptionalPattern();

    /// <summary>
    /// Setzt die Werte ein. <paramref name="html"/>: Vorlage ist HTML – Textwerte werden maskiert, HTML-Werte direkt
    /// eingesetzt; sonst werden HTML-Werte in Text umgewandelt. Unbekannte Platzhalter bleiben leer.
    /// </summary>
    public static string Render(string template, IReadOnlyDictionary<string, string?> values, bool html = false)
    {
        string? Raw(string name) => values.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        bool IsHtmlValue(string name) => values is TemplateValues tv && tv.IsHtml(name);
        string? Value(string name)
        {
            if (Raw(name) is not { } v) return null;
            if (html) return IsHtmlValue(name) ? v : HtmlText.FromText(v);
            return IsHtmlValue(name) ? HtmlText.ToText(v) : v;
        }

        var lines = new List<string>();
        foreach (var raw in template.Replace("\r\n", "\n").Split('\n'))
        {
            // optionale Abschnitte: entfallen, wenn ein Platzhalter darin leer ist
            var line = OptionalPattern().Replace(raw, m =>
                PlaceholderPattern().Matches(m.Groups[1].Value).Any(p => Raw(p.Groups[1].Value) is null) ? "" : m.Groups[1].Value);
            var names = PlaceholderPattern().Matches(line).Select(m => m.Groups[1].Value).ToList();
            if (names.Count > 0 && names.All(n => Raw(n) is null)) continue;
            lines.Add(PlaceholderPattern().Replace(line, m => Value(m.Groups[1].Value) ?? "").TrimEnd());
        }

        // höchstens eine Leerzeile in Folge, keine am Anfang/Ende
        var sb = new StringBuilder();
        bool blank = true;
        foreach (var l in string.Join('\n', lines).Split('\n'))
        {
            if (l.Length == 0 && blank) continue;
            blank = l.Length == 0;
            sb.Append(l).Append('\n');
        }
        return sb.ToString().TrimEnd('\n') + (lines.Count > 1 ? "\n" : "");
    }

    /// <summary>Betreff: eine Zeile Text.</summary>
    public static string RenderLine(string template, IReadOnlyDictionary<string, string?> values) =>
        string.Join(' ', Render(template, values).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>E-Mail-Vorlage als HTML; ältere, als Text gespeicherte Vorlagen werden übernommen.</summary>
    public static string AsHtmlTemplate(string body) => HtmlText.LooksLikeHtml(body) ? body : HtmlText.FromText(body);

    /// <summary>Prüft eine Vorlage; null = in Ordnung.</summary>
    public static string? Validate(NotificationChannel channel, NotificationTemplateKind kind, string? subject, string? body)
    {
        if (channel == NotificationChannel.Email && string.IsNullOrWhiteSpace(subject)) return "Bitte einen Betreff angeben.";
        if (string.IsNullOrWhiteSpace(body)) return "Bitte einen Text angeben.";
        if (body.Length > MaxBodyLength) return $"Der Text darf höchstens {MaxBodyLength} Zeichen lang sein.";
        if (subject is { Length: > 500 }) return "Der Betreff darf höchstens 500 Zeichen lang sein.";
        var allowed = Placeholders(kind).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, text) in new[] { ("Betreff", subject ?? ""), ("Text", body) })
        {
            var unknown = PlaceholderPattern().Matches(text).Select(m => m.Groups[1].Value).Where(n => !allowed.Contains(n)).Distinct().ToList();
            if (unknown.Count > 0) return $"{label}: unbekannter Platzhalter {string.Join(", ", unknown.Select(u => "{{" + u + "}}"))}.";
            if (text.Split("[[").Length != text.Split("]]").Length) return $"{label}: „[[“ und „]]“ müssen paarweise vorkommen.";
            var stripped = PlaceholderPattern().Replace(text, "");
            if (stripped.Contains("{{") || stripped.Contains("}}")) return $"{label}: ungültiger Platzhalter – Schreibweise {{{{Name}}}}.";
        }
        if (channel == NotificationChannel.Email && body.Contains("<script", StringComparison.OrdinalIgnoreCase))
            return "Skripte sind in E-Mail-Vorlagen nicht zulässig.";
        return null;
    }

    // ---------------------------------------------------------------- Werte

    public static TemplateValues SiteValues(Site site, Contact contact) => new()
    {
        ["Ansprechpartner"] = contact.Name,
        ["Objekt"] = site.Name,
        ["Objektnummer"] = site.SiteNumber,
        ["Adresse"] = string.IsNullOrWhiteSpace(site.AddressLine) ? null : site.AddressLine,
    };

    public static TemplateValues EventValues(Site site, AlarmEvent ev, Contact contact, TimeZoneInfo tz, EventCodeTable? eventCodes, int delayMinutes)
    {
        var v = SiteValues(site, contact);
        v["Ereignis"] = NotificationPlanner.KindText(ev.Kind, ev.LineType);
        v["Bereich"] = ev.AreaName;
        v["Linie"] = ev.LineNumber?.ToString();
        v["Linientext"] = ev.ConfiguredText;
        v["Text"] = ev.TransmittedText;
        v["Meldungsart"] = ev.MessageCode is { } mc && eventCodes?.ForVds2465(mc) is { } code
            ? $"{code.DisplayText} ({eventCodes.CategoryName(code.Category)}, VdS 2465-5 {code.Key})" : null;
        v["Details"] = ev.Details;
        v["Weg"] = ev.Path is { } p ? (p == PathRole.Primary ? "Primär" : "Sekundär") : null;
        v["Empfangen"] = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(ev.ReceivedUtc, DateTimeKind.Utc), tz).ToString("dd.MM.yyyy HH:mm:ss");
        v["ZeitAUE"] = ev.TransmitterTimestamp?.ToString("dd.MM.yyyy HH:mm:ss");
        v["Verzoegerung"] = delayMinutes > 0 ? $"{delayMinutes} min" : null;
        return v;
    }

    // ---------------------------------------------------------------- Laden

    /// <summary>Alle Vorlagen (angepasste aus der Datenbank, sonst Standard).</summary>
    public static async Task<TemplateSet> LoadAsync(AlarmDbContext db, CancellationToken ct = default) =>
        new(await db.NotificationTemplates.AsNoTracking().ToListAsync(ct));

    public sealed class TemplateSet(IEnumerable<NotificationTemplate> custom)
    {
        private readonly Dictionary<(NotificationChannel, NotificationTemplateKind), NotificationTemplate> _custom =
            custom.ToDictionary(t => (t.Channel, t.Kind));

        public static TemplateSet Defaults { get; } = new([]);

        public (string? Subject, string Body) Get(NotificationChannel channel, NotificationTemplateKind kind) =>
            _custom.TryGetValue((channel, kind), out var t) ? (t.Subject, t.Body) : Default(channel, kind);

        /// <summary>Betreff (Text) und Inhalt für den Versand: E-Mail als HTML, SMS als Text.</summary>
        public (string Subject, string Body) Render(NotificationChannel channel, NotificationTemplateKind kind, IReadOnlyDictionary<string, string?> values)
        {
            var (subject, body) = Get(channel, kind);
            bool html = IsHtml(channel);
            return (subject is null ? "" : RenderLine(subject, values),
                NotificationTemplates.Render(html ? AsHtmlTemplate(body) : body, values, html));
        }
    }
}
