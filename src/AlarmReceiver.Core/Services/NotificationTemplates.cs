using System.Text;
using System.Text.RegularExpressions;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>Platzhalter einer Vorlage mit Beschreibung und Beispielwert für die Vorschau.</summary>
public sealed record TemplatePlaceholder(string Name, string Description, string Sample);

/// <summary>
/// Benachrichtigungsvorlagen je Versandweg und Meldungstyp. Syntax:
/// <list type="bullet">
/// <item><c>{{Name}}</c> – Platzhalter.</item>
/// <item><c>[[ … ]]</c> – optionaler Abschnitt, entfällt, wenn ein darin enthaltener Platzhalter leer ist.</item>
/// <item>Eine Zeile mit Platzhaltern, die alle leer sind, entfällt ganz; mehrere Leerzeilen werden zu einer.</item>
/// </list>
/// Die Standardvorlagen entsprechen den bisher fest eingebauten Texten.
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

    public static string ChannelName(NotificationChannel c) => c == NotificationChannel.Email ? "E-Mail" : "SMS";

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

    private static readonly TemplatePlaceholder[] CollectedPlaceholders =
    [
        .. Common,
        new("Anzahl", "Anzahl der Meldungen", "4"),
        new("AnzahlText", "„wurde folgende Alarmmeldung“ bzw. „wurden 4 Alarmmeldungen“", "wurden 4 Alarmmeldungen"),
        new("Inhalt", "Kurzinhalt für den Betreff: „Linie 3 Einbruch Halle“ bzw. „4 Meldungen“", "4 Meldungen"),
        new("Zeitraum", "erste bis letzte Meldung, leer bei nur einer Meldung", "06.10.2026 06:12:03 bis 06.10.2026 06:13:01"),
        new("Zusammenfassung", "Anzahl je Linientext (mehrzeilig)", "     3 ×  Einbruch Halle\n     1 ×  Sabotage Zentrale"),
        new("ZusammenfassungKurz", "Anzahl je Linientext in einer Zeile", "3× Einbruch Halle, 1× Sabotage Zentrale"),
        new("Meldungen", "Liste aller Meldungen mit Eingang, ML-Text und übertragenem Text (mehrzeilig)",
            "  Empfangen            ML-Text            Übertragener Text\n  06.10.2026 06:12:03  Einbruch Halle     BWM 1\n  06.10.2026 06:12:17  Einbruch Halle     BWM 2\n  06.10.2026 06:12:34  Sabotage Zentrale  Deckelkontakt\n  06.10.2026 06:13:01  Einbruch Halle     BWM 4"),
        new("Hinweis", "Hinweis auf möglicherweise weitere Meldungen, leer wenn die Sammelzeit nicht ausgeschöpft wurde",
            "Hinweis: Die maximale Sammelzeit von 240 Sekunden wurde erreicht. Es können weitere\nMeldungen vorhanden sein, die in dieser Benachrichtigung nicht enthalten sind."),
    ];

    public static IReadOnlyList<TemplatePlaceholder> Placeholders(NotificationTemplateKind kind) =>
        kind == NotificationTemplateKind.CollectedAlarms ? CollectedPlaceholders : EventPlaceholders;

    public static IReadOnlyDictionary<string, string?> SampleValues(NotificationTemplateKind kind) =>
        Placeholders(kind).ToDictionary(p => p.Name, p => (string?)p.Sample, StringComparer.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- Standardvorlagen

    private const string EventBody = """
        Hallo {{Ansprechpartner}},

        für das Objekt "{{Objekt}}" wurde folgendes Ereignis empfangen:

        Ereignis:          {{Ereignis}}
        Sicherungsbereich: {{Bereich}}
        Linie:             {{Linie}}
        Linientext:        {{Linientext}}
        Übertragener Text: {{Text}}
        Meldungsart:       {{Meldungsart}}
        Details:           {{Details}}
        Übertragungsweg:   {{Weg}}
        Empfangen:         {{Empfangen}}
        Zeit laut AÜE:     {{ZeitAUE}}
        Verzögerung:       {{Verzoegerung}} – der Zustand besteht seitdem unverändert.

        Objekt:
          {{Objekt}}[[ ({{Objektnummer}})]]
          {{Adresse}}

        Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.
        """;

    private const string EventSubject = "{{Ereignis}}: {{Objekt}}[[ – {{Bereich}}]][[ – Linie {{Linie}}]][[ {{Linientext}}]]";

    private const string CollectedBody = """
        Hallo {{Ansprechpartner}},

        für das Objekt "{{Objekt}}" {{AnzahlText}} empfangen[[ ({{Zeitraum}})]]:

        Zusammenfassung:
        {{Zusammenfassung}}

        Meldungen:
        {{Meldungen}}

        {{Hinweis}}

        Objekt:
          {{Objekt}}[[ ({{Objektnummer}})]]
          {{Adresse}}

        Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.
        """;

    public static (string? Subject, string Body) Default(NotificationChannel channel, NotificationTemplateKind kind) =>
        (channel, kind) switch
        {
            (NotificationChannel.Email, NotificationTemplateKind.CollectedAlarms) => ("Alarm: {{Objekt}} – {{Inhalt}}", CollectedBody),
            (NotificationChannel.Email, _) => (EventSubject, EventBody),
            (_, NotificationTemplateKind.CollectedAlarms) => (null, "Alarm {{Objekt}}: {{Anzahl}} Meldungen – {{ZusammenfassungKurz}}"),
            _ => (null, "{{Ereignis}}: {{Objekt}}[[ – Linie {{Linie}}]][[ {{Linientext}}]][[ ({{Text}})]] {{Empfangen}}"),
        };

    // ---------------------------------------------------------------- Ausgabe

    [GeneratedRegex(@"\{\{\s*([A-Za-z]+)\s*\}\}")]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"\[\[(.*?)\]\]", RegexOptions.Singleline)]
    private static partial Regex OptionalPattern();

    /// <summary>Setzt die Werte ein. Unbekannte Platzhalter bleiben leer.</summary>
    public static string Render(string template, IReadOnlyDictionary<string, string?> values)
    {
        string? Value(string name) => values.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        var lines = new List<string>();
        foreach (var raw in template.Replace("\r\n", "\n").Split('\n'))
        {
            // optionale Abschnitte: entfallen, wenn ein Platzhalter darin leer ist
            var line = OptionalPattern().Replace(raw, m =>
                PlaceholderPattern().Matches(m.Groups[1].Value).Any(p => Value(p.Groups[1].Value) is null) ? "" : m.Groups[1].Value);
            var names = PlaceholderPattern().Matches(line).Select(m => m.Groups[1].Value).ToList();
            if (names.Count > 0 && names.All(n => Value(n) is null)) continue;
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

    /// <summary>Betreff: eine Zeile.</summary>
    public static string RenderLine(string template, IReadOnlyDictionary<string, string?> values) =>
        string.Join(' ', Render(template, values).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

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
        return null;
    }

    // ---------------------------------------------------------------- Werte

    public static Dictionary<string, string?> SiteValues(Site site, Contact contact) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ansprechpartner"] = contact.Name,
        ["Objekt"] = site.Name,
        ["Objektnummer"] = site.SiteNumber,
        ["Adresse"] = string.IsNullOrWhiteSpace(site.AddressLine) ? null : site.AddressLine,
    };

    public static Dictionary<string, string?> EventValues(Site site, AlarmEvent ev, Contact contact, TimeZoneInfo tz, EventCodeTable? eventCodes, int delayMinutes)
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

        /// <summary>Betreff und Text für den Versand.</summary>
        public (string Subject, string Body) Render(NotificationChannel channel, NotificationTemplateKind kind, IReadOnlyDictionary<string, string?> values)
        {
            var (subject, body) = Get(channel, kind);
            return (subject is null ? "" : RenderLine(subject, values), NotificationTemplates.Render(body, values));
        }
    }
}
