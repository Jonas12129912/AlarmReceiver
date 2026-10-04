using System.Globalization;
using System.Text;
using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.EventCodes;

/// <summary>Ein Eintrag der Eventcodetabelle nach VdS 2465-5 (Abschnitt 5).</summary>
/// <param name="Category">eventcategory 1–10.</param>
/// <param name="Code">eventcode, eindeutig innerhalb der Kategorie (beide Zustände einer Meldungsart teilen ihn).</param>
/// <param name="State">eventstate: true = ausgelöst/ein/scharf, false = zurückgesetzt/aus/unscharf, null = nicht definiert.</param>
/// <param name="Schema">Herkunftsprotokoll, z. B. „VdS 2465“, „Contact ID“, „SIA event codes“, „VSS“.</param>
public sealed record EventCodeEntry(
    int Category,
    int Code,
    bool? State,
    string Text,
    string? StateText,
    string? Description,
    string? TextEn,
    string? StateTextEn,
    string? SourceCode,
    string? Schema)
{
    /// <summary>„Einbruch – Ausgelöst“.</summary>
    public string DisplayText => string.IsNullOrEmpty(StateText) ? Text : $"{Text} – {StateText}";

    /// <summary>„3/3/1“ (Kategorie/Code/Zustand).</summary>
    public string Key => $"{Category}/{Code}/{(State is { } s ? s ? "1" : "0" : "–")}";
}

/// <summary>
/// Eventcodetabelle nach VdS 2465-5 mit Suchindizes. Wird aus der vom VdS-Verlag veröffentlichten CSV-Datei
/// eingelesen; die Meldungsarten nach VdS 2465 Teil 1 (Satz 02H) werden über das Schema „VdS 2465“ zugeordnet.
/// </summary>
public sealed class EventCodeTable
{
    public const string Vds2465Schema = "VdS 2465";

    private readonly Dictionary<int, EventCodeEntry> _byVdsCode = [];

    public EventCodeTable(IReadOnlyList<EventCodeEntry> entries, IReadOnlyDictionary<int, string> categories,
        string? source = null, DateTime? importedUtc = null)
    {
        Entries = entries;
        Categories = categories;
        Source = source;
        ImportedUtc = importedUtc;
        foreach (var e in entries)
        {
            if (e.Schema == Vds2465Schema && int.TryParse(e.SourceCode, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
                && code is >= 0 and <= 0xFF)
                _byVdsCode.TryAdd(code, e);
        }
    }

    public static EventCodeTable Empty { get; } = new([], new Dictionary<int, string>());

    public IReadOnlyList<EventCodeEntry> Entries { get; }
    public IReadOnlyDictionary<int, string> Categories { get; }
    public string? Source { get; }
    public DateTime? ImportedUtc { get; }
    public bool IsEmpty => Entries.Count == 0;
    public int Vds2465Count => _byVdsCode.Count;

    /// <summary>Eintrag zu einer Meldungsart nach VdS 2465 Teil 1 (Bit 7 = Rücksetzung).</summary>
    public EventCodeEntry? ForVds2465(byte messageCode) => _byVdsCode.GetValueOrDefault(messageCode);

    public string CategoryName(int category) => Categories.GetValueOrDefault(category) ?? $"Kategorie {category}";

    /// <summary>
    /// Vorschlag für den Linientyp anhand der Kategorie, verfeinert über den Meldungstext: Brand; Überfall bzw. Einbruch;
    /// Sabotage bzw. Störung; Wasser, Gas bzw. technisch; Gerät → Störung; Zustand (Sicherungs-/Internbereich) →
    /// Scharf/Unscharf, Abschaltung; Medizin → Alarm; sonst allgemeine Meldung.
    /// </summary>
    public static LineType SuggestLineType(EventCodeEntry e)
    {
        bool Has(string word) => e.Text.Contains(word, StringComparison.OrdinalIgnoreCase);
        return e.Category switch
        {
            2 => LineType.Fire,
            3 => Has("Überfall") ? LineType.HoldUp : LineType.Burglary,
            4 => Has("Sabotage") ? LineType.Tamper : LineType.Fault,
            5 => Has("Wasser") ? LineType.Water : Has("Gas") ? LineType.Gas : LineType.Technical,
            6 => LineType.Fault,
            7 when e.Schema == Vds2465Schema && e.SourceCode?.ToUpperInvariant() is "61" or "62" or "E1" or "E2" => LineType.ArmState,
            7 when Has("Abschalt") => LineType.Shutdown,
            8 => LineType.Alarm,
            _ => LineType.General,
        };
    }
}

/// <summary>
/// Liest die CSV-Fassung der Eventcodetabelle (UTF-8, Trennzeichen „;“, Felder ggf. in Anführungszeichen mit
/// Zeilenumbrüchen). Spalten werden über die Kopfzeile zugeordnet; Kategoriezeilen liefern die Kategorienamen.
/// </summary>
public static class VdsEventCodeCsv
{
    private static readonly string[] Required = ["eventcategory", "eventcode", "eventstate 0xB", "Meldungstext DE"];

    public static EventCodeTable Parse(Stream stream, string? source = null, DateTime? importedUtc = null)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var rows = ReadRecords(reader, maxFields: 32).GetEnumerator();
        if (!rows.MoveNext()) throw new FormatException("Die Datei ist leer.");

        var header = rows.Current.Select(h => h.Trim()).ToList();
        int Col(string name) => header.FindIndex(h => h.Equals(name, StringComparison.OrdinalIgnoreCase));
        foreach (var r in Required)
            if (Col(r) < 0) throw new FormatException($"Spalte „{r}“ fehlt – keine Eventcodetabelle nach VdS 2465-5?");

        int cCat = Col("eventcategory"), cCode = Col("eventcode"), cState = Col("eventstate 0xB"),
            cText = Col("Meldungstext DE"), cTextEn = Col("Meldungstext EN"), cStateText = Col("Zustandstext DE"),
            cStateTextEn = Col("Zustandstext EN"), cDesc = Col("Ereignisbeschreibung DE"),
            cSource = Col("sourceeventcode"), cSchema = Col("sourceeventcode schema");

        var entries = new List<EventCodeEntry>();
        var categories = new Dictionary<int, string>();
        string? pendingCategoryName = null;

        while (rows.MoveNext())
        {
            var f = rows.Current;
            string? Get(int i) => i >= 0 && i < f.Count && !string.IsNullOrWhiteSpace(f[i]) ? f[i].Replace("\r", "").Trim() : null;

            var catText = Get(cCat);
            if (!int.TryParse(catText, out var category) || !int.TryParse(Get(cCode), out var code))
            {
                // Kategorie-Überschrift („Brandmeldungen;;;…“) oder Leerzeile
                if (catText is not null && Get(cCode) is null) pendingCategoryName = catText;
                continue;
            }
            if (pendingCategoryName is not null)
            {
                categories.TryAdd(category, pendingCategoryName);
                pendingCategoryName = null;
            }

            bool? state = Get(cState) switch { "1" => true, "0" => false, _ => null };
            entries.Add(new EventCodeEntry(category, code, state, Get(cText) ?? "", Get(cStateText), Get(cDesc),
                Get(cTextEn), Get(cStateTextEn), Get(cSource), Get(cSchema)));
        }

        if (entries.Count == 0) throw new FormatException("Die Datei enthält keine Eventcodes.");
        return new EventCodeTable(entries, categories, source, importedUtc);
    }

    /// <summary>RFC 4180-Leser; Felder hinter <paramref name="maxFields"/> werden überlesen (die Originaldatei hat 16 383 Spalten).</summary>
    internal static IEnumerable<List<string>> ReadRecords(TextReader reader, int maxFields)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, any = false;
        int c;
        while ((c = reader.Read()) >= 0)
        {
            any = true;
            char ch = (char)c;
            if (quoted)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"') { reader.Read(); Append('"'); }
                    else quoted = false;
                }
                else Append(ch);
                continue;
            }

            switch (ch)
            {
                case '"':
                    quoted = true;
                    break;
                case ';':
                    EndField();
                    break;
                case '\r':
                    break;
                case '\n':
                    EndField();
                    yield return fields;
                    fields = [];
                    any = false;
                    break;
                default:
                    Append(ch);
                    break;
            }
        }
        if (any)
        {
            EndField();
            yield return fields;
        }

        void Append(char ch)
        {
            if (fields.Count < maxFields) field.Append(ch);
        }

        void EndField()
        {
            if (fields.Count < maxFields) fields.Add(field.ToString());
            field.Clear();
        }
    }
}
