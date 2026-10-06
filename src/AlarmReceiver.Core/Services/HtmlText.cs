using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Umwandlung zwischen HTML und Text für E-Mails: Die Vorlagen und die Signatur werden als HTML gepflegt, die
/// Textfassung (reine Textmail bzw. Alternative zur HTML-Mail) entsteht automatisch.
/// </summary>
public static partial class HtmlText
{
    /// <summary>Maskiert nur &amp; &lt; &gt; &quot; &#39; – Umlaute bleiben lesbar (Suche in der Warteschlange).</summary>
    public static string Encode(string? text) =>
        (text ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");

    /// <summary>Text als HTML: maskiert, Zeilenumbrüche als &lt;br&gt;.</summary>
    public static string FromText(string text) =>
        string.Join("<br>\n", text.Replace("\r\n", "\n").Split('\n').Select(Encode));

    [GeneratedRegex(@"<\s*/?\s*(p|br|div|table|tr|td|th|strong|b|i|em|u|a|span|h[1-6]|ul|ol|li|img|hr|pre|small|font|tbody|thead)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();

    /// <summary>Enthält der Text HTML-Auszeichnung? (ältere, als Text gespeicherte Vorlagen)</summary>
    public static bool LooksLikeHtml(string? s) => s is not null && HtmlTag().IsMatch(s);

    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "head", "title", "img" };
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
        { "p", "div", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "blockquote", "section", "header", "footer", "center" };
    private static readonly HashSet<string> Paragraphs = new(StringComparer.OrdinalIgnoreCase)
        { "p", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "blockquote" };

    /// <summary>HTML als lesbarer Text.</summary>
    public static string ToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var w = new Writer();
        Walk(doc.DocumentNode, w);
        return w.ToString();
    }

    private static void Walk(HtmlNode node, Writer w)
    {
        foreach (var n in node.ChildNodes)
        {
            switch (n.NodeType)
            {
                case HtmlNodeType.Text:
                    w.Text(HtmlEntity.DeEntitize(n.InnerText));
                    continue;
                case HtmlNodeType.Element:
                    break;
                default:
                    continue;
            }

            var name = n.Name;
            if (Skip.Contains(name)) continue;
            switch (name.ToLowerInvariant())
            {
                case "br":
                    w.Break();
                    break;
                case "hr":
                    w.Line();
                    w.Raw("----------------------------------------");
                    w.Line();
                    break;
                case "li":
                    w.Line();
                    w.Raw("- ");
                    Walk(n, w);
                    w.Line();
                    break;
                case "pre":
                    w.Line();
                    foreach (var line in HtmlEntity.DeEntitize(n.InnerText).Replace("\r\n", "\n").Split('\n'))
                    {
                        w.Raw(line);
                        w.Break();
                    }
                    w.Blank();
                    break;
                case "table":
                    Table(n, w);
                    break;
                case "a":
                    Walk(n, w);
                    var href = n.GetAttributeValue("href", "").Trim();
                    var text = HtmlEntity.DeEntitize(n.InnerText).Trim();
                    if (href.Length > 0 && !href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) && !href.StartsWith('#')
                        && !href.StartsWith("cid:", StringComparison.OrdinalIgnoreCase) && !string.Equals(href, text, StringComparison.OrdinalIgnoreCase))
                        w.Text($" ({href})");
                    break;
                default:
                    if (Blocks.Contains(name))
                    {
                        w.Line();
                        Walk(n, w);
                        if (Paragraphs.Contains(name)) w.Blank(); else w.Line();
                    }
                    else
                    {
                        Walk(n, w);
                    }
                    break;
            }
        }
    }

    /// <summary>Tabelle: Zellen je Zeile, Spalten auf gemeinsame Breite aufgefüllt.</summary>
    private static void Table(HtmlNode table, Writer w)
    {
        var rows = new List<List<string>>();
        foreach (var tr in table.Descendants("tr").Where(tr => tr.Ancestors("table").FirstOrDefault() == table))
        {
            var cells = tr.ChildNodes.Where(c => c.Name is "td" or "th")
                .Select(c =>
                {
                    var cw = new Writer();
                    Walk(c, cw);
                    return string.Join(" ", cw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                })
                .ToList();
            if (cells.Count > 0) rows.Add(cells);
        }
        if (rows.Count == 0) return;

        int cols = rows.Max(r => r.Count);
        var widths = Enumerable.Range(0, cols).Select(i => rows.Where(r => r.Count > i + 1).Select(r => r[i].Length).DefaultIfEmpty(0).Max()).ToArray();
        w.Line();
        foreach (var r in rows)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < r.Count; i++)
            {
                if (i > 0) sb.Append("  ");
                sb.Append(i < r.Count - 1 ? r[i].PadRight(widths[i]) : r[i]);
            }
            w.Raw(sb.ToString().TrimEnd());
            w.Break();
        }
        w.Blank();
    }

    /// <summary>Sammelt Text mit HTML-Leerzeichenregeln (Folgen von Leerraum = ein Leerzeichen).</summary>
    private sealed class Writer
    {
        private readonly List<string> _lines = [];
        private readonly StringBuilder _current = new();
        private bool _space;

        public void Text(string s)
        {
            foreach (var ch in s)
            {
                if (char.IsWhiteSpace(ch)) { _space = true; continue; }
                if (_space && _current.Length > 0) _current.Append(' ');
                _space = false;
                _current.Append(ch);
            }
        }

        public void Raw(string s)
        {
            if (_space && _current.Length > 0) _current.Append(' ');
            _space = false;
            _current.Append(s);
        }

        /// <summary>Zeilenumbruch (&lt;br&gt;).</summary>
        public void Break()
        {
            _lines.Add(_current.ToString().TrimEnd());
            _current.Clear();
            _space = false;
        }

        /// <summary>Neue Zeile, falls die aktuelle nicht leer ist.</summary>
        public void Line()
        {
            if (_current.Length > 0) Break();
            _space = false;
        }

        /// <summary>Leerzeile nach einem Absatz.</summary>
        public void Blank()
        {
            Line();
            if (_lines.Count > 0 && _lines[^1].Length > 0) _lines.Add("");
        }

        public override string ToString()
        {
            var all = new List<string>(_lines);
            if (_current.Length > 0) all.Add(_current.ToString().TrimEnd());
            var sb = new StringBuilder();
            bool blank = true;
            foreach (var l in all)
            {
                if (l.Length == 0 && blank) continue;
                blank = l.Length == 0;
                sb.Append(l).Append('\n');
            }
            return sb.ToString().TrimEnd('\n');
        }
    }
}
