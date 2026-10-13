using System.Globalization;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using AlarmReceiver.Core.Services;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;

namespace AlarmReceiver.Ui;

/// <summary>Export der Meldungshistorie (CSV, XLSX, PDF, JSON) mit denselben Filtern wie die Oberfläche.</summary>
public static class EventExport
{
    public const int MaxRows = 100_000;

    /// <summary>PDF wird seitenweise gesetzt; mehr Zeilen sind weder lesbar noch in vertretbarer Zeit erzeugbar.</summary>
    public const int MaxPdfRows = 5_000;

    static EventExport() => PdfFonts.Register();

    private sealed record Row(AlarmEvent Event, string Kind, string? MessageText);

    private sealed record Export(EventQuery Query, string? SiteName, List<Row> Rows, int Total);

    private static readonly string[] Headers =
        ["Empfangen", "Zeit AÜE", "Objekt", "Weg", "Linie", "Ereignis", "Meldungsart", "Linientext", "Übertragener Text", "Details", "Gegenstelle"];

    public static async Task<IResult> ExportCsvAsync(
        IDbContextFactory<AlarmDbContext> dbFactory, EventCodeCatalog eventCodes,
        int? site, DateOnly? from, DateOnly? to, EventCategory? category, bool? tests, string? text,
        CancellationToken ct)
    {
        var export = await LoadAsync(dbFactory, eventCodes, site, from, to, category, tests, text, MaxRows, ct);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(';', Headers));
        foreach (var r in export.Rows)
        {
            var e = r.Event;
            sb.AppendJoin(';', new[]
            {
                Format.LocalTime(e.ReceivedUtc),
                Format.TxTime(e.TransmitterTimestamp),
                e.SiteName,
                e.Path is { } p ? Format.Role(p) : "",
                e.LineNumber?.ToString(CultureInfo.InvariantCulture),
                r.Kind,
                r.MessageText,
                e.ConfiguredText,
                e.TransmittedText,
                e.Details,
                e.RemoteEndPoint,
            }.Select(Csv));
            sb.AppendLine();
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return Results.File(bytes, "text/csv; charset=utf-8", FileName("csv"));
    }

    public static async Task<IResult> ExportXlsxAsync(
        IDbContextFactory<AlarmDbContext> dbFactory, EventCodeCatalog eventCodes,
        int? site, DateOnly? from, DateOnly? to, EventCategory? category, bool? tests, string? text,
        CancellationToken ct)
    {
        var export = await LoadAsync(dbFactory, eventCodes, site, from, to, category, tests, text, MaxRows, ct);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Meldungen");
        for (int c = 0; c < Headers.Length; c++) ws.Cell(1, c + 1).Value = Headers[c];
        var header = ws.Range(1, 1, 1, Headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#E5E7EB");

        int row = 2;
        foreach (var r in export.Rows)
        {
            var e = r.Event;
            ws.Cell(row, 1).Value = Format.Local(e.ReceivedUtc);
            if (e.TransmitterTimestamp is { } tx) ws.Cell(row, 2).Value = tx.DateTime;
            ws.Cell(row, 3).Value = e.SiteName;
            ws.Cell(row, 4).Value = e.Path is { } p ? Format.Role(p) : null;
            if (e.LineNumber is { } line) ws.Cell(row, 5).Value = line;
            ws.Cell(row, 6).Value = r.Kind;
            ws.Cell(row, 7).Value = r.MessageText;
            ws.Cell(row, 8).Value = e.ConfiguredText;
            ws.Cell(row, 9).Value = e.TransmittedText;
            ws.Cell(row, 10).Value = e.Details;
            ws.Cell(row, 11).Value = e.RemoteEndPoint;
            if (RowColor(e) is { } color) ws.Range(row, 1, row, Headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml(color);
            row++;
        }

        ws.Range(2, 1, Math.Max(2, row - 1), 2).Style.DateFormat.Format = "dd.mm.yyyy hh:mm:ss";
        ws.Range(1, 1, Math.Max(1, row - 1), Headers.Length).SetAutoFilter();
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(1, Math.Min(row - 1, 1000));
        foreach (var col in ws.ColumnsUsed()) col.Width = Math.Min(col.Width, 60);

        var info = wb.Worksheets.Add("Filter");
        int i = 1;
        foreach (var (k, v) in FilterLines(export))
        {
            info.Cell(i, 1).Value = k;
            info.Cell(i, 2).Value = v;
            i++;
        }
        info.Column(1).Style.Font.Bold = true;
        info.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return Results.File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", FileName("xlsx"));
    }

    public static async Task<IResult> ExportPdfAsync(
        IDbContextFactory<AlarmDbContext> dbFactory, EventCodeCatalog eventCodes,
        int? site, DateOnly? from, DateOnly? to, EventCategory? category, bool? tests, string? text,
        CancellationToken ct)
    {
        var export = await LoadAsync(dbFactory, eventCodes, site, from, to, category, tests, text, MaxPdfRows, ct);

        var doc = new Document();
        doc.Info.Title = "Meldungen";
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = PdfFonts.FamilyName;
        normal.Font.Size = 7;

        var sec = doc.AddSection();
        sec.PageSetup = doc.DefaultPageSetup.Clone();
        // A4 quer über die Maße: Orientation wirkt nicht, weil die geklonte Standardseite feste Maße mitbringt.
        sec.PageSetup.PageWidth = Unit.FromMillimeter(297);
        sec.PageSetup.PageHeight = Unit.FromMillimeter(210);
        sec.PageSetup.LeftMargin = sec.PageSetup.RightMargin = Unit.FromCentimeter(1.2);
        sec.PageSetup.TopMargin = Unit.FromCentimeter(1.2);
        sec.PageSetup.BottomMargin = Unit.FromCentimeter(1.5);

        var footer = sec.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.AddText($"AlarmReceiver – Meldungen – erstellt {DateTime.Now:dd.MM.yyyy HH:mm} – Seite ");
        footer.AddPageField();
        footer.AddText(" von ");
        footer.AddNumPagesField();

        var title = sec.AddParagraph("Meldungen");
        title.Format.Font.Size = 14;
        title.Format.Font.Bold = true;
        title.Format.SpaceAfter = Unit.FromPoint(4);
        var filter = sec.AddParagraph(string.Join("   ·   ", FilterLines(export).Select(f => $"{f.Key}: {f.Value}")));
        filter.Format.Font.Size = 8;
        filter.Format.SpaceAfter = Unit.FromPoint(8);

        // Gegenstelle entfällt im PDF; Spaltenbreiten in cm, Summe = nutzbare Breite (27,3 cm)
        double[] widths = [2.8, 2.8, 3.3, 1.2, 0.9, 3.0, 2.8, 3.5, 3.5, 3.5];
        var table = sec.AddTable();
        table.Borders.Color = Color.FromRgb(0xD1, 0xD5, 0xDB);
        table.Borders.Width = 0.25;
        table.TopPadding = table.BottomPadding = Unit.FromPoint(1.5);
        foreach (var w in widths) table.AddColumn(Unit.FromCentimeter(w));

        var head = table.AddRow();
        head.HeadingFormat = true;
        head.Format.Font.Bold = true;
        head.Shading.Color = Color.FromRgb(0xE5, 0xE7, 0xEB);
        for (int c = 0; c < widths.Length; c++) head.Cells[c].AddParagraph(Headers[c]);

        foreach (var r in export.Rows)
        {
            var e = r.Event;
            var tr = table.AddRow();
            if (RowColor(e) is { } color)
                tr.Shading.Color = Color.FromRgb(Convert.ToByte(color[1..3], 16), Convert.ToByte(color[3..5], 16), Convert.ToByte(color[5..7], 16));
            string?[] values =
            [
                Format.LocalTime(e.ReceivedUtc),
                Format.TxTime(e.TransmitterTimestamp),
                e.SiteName,
                e.Path is { } p ? Format.Role(p) : null,
                e.LineNumber?.ToString(CultureInfo.InvariantCulture),
                r.Kind,
                r.MessageText,
                e.ConfiguredText,
                e.TransmittedText,
                Shorten(e.Details, 300),
            ];
            for (int c = 0; c < values.Length; c++)
                if (!string.IsNullOrEmpty(values[c])) tr.Cells[c].AddParagraph(values[c]!);
        }

        if (export.Total > export.Rows.Count)
        {
            var more = sec.AddParagraph($"Gekürzt: {export.Rows.Count} von {export.Total} Meldungen. Für die vollständige Liste den Filter einschränken oder XLSX/CSV verwenden.");
            more.Format.SpaceBefore = Unit.FromPoint(6);
            more.Format.Font.Bold = true;
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return Results.File(ms.ToArray(), "application/pdf", FileName("pdf"));
    }

    /// <summary>JSON für die Weiterverarbeitung: Filter, Anzahl und alle Felder je Meldung, Zeitpunkte ISO 8601 mit Zeitzone.</summary>
    public static async Task<IResult> ExportJsonAsync(
        IDbContextFactory<AlarmDbContext> dbFactory, EventCodeCatalog eventCodes,
        int? site, DateOnly? from, DateOnly? to, EventCategory? category, bool? tests, string? text,
        CancellationToken ct)
    {
        var x = await LoadAsync(dbFactory, eventCodes, site, from, to, category, tests, text, MaxRows, ct);
        var q = x.Query;
        var document = new
        {
            created = DateTimeOffset.Now,
            filter = new
            {
                siteId = q.SiteId, siteName = x.SiteName, from = q.From, to = q.To, category = q.Category.ToString(),
                text = string.IsNullOrWhiteSpace(q.Text) ? null : q.Text.Trim(), includeTests = q.IncludeTests,
            },
            count = x.Rows.Count,
            total = x.Total,
            truncated = x.Total > x.Rows.Count,
            events = x.Rows.Select(r => new
            {
                id = r.Event.Id,
                received = JsonExport.Local(r.Event.ReceivedUtc),
                transmitterTime = r.Event.TransmitterTimestamp,
                siteId = r.Event.SiteId,
                siteName = r.Event.SiteName,
                path = r.Event.Path?.ToString(),
                lineNumber = r.Event.LineNumber,
                lineType = r.Event.LineType?.ToString(),
                area = r.Event.AreaName,
                kind = r.Event.Kind.ToString(),
                kindText = r.Kind,
                messageCode = r.Event.MessageCode is { } mc ? $"{mc:X2}" : null,
                messageType = r.MessageText,
                lineText = r.Event.ConfiguredText,
                transmittedText = r.Event.TransmittedText,
                details = r.Event.Details,
                severity = r.Event.Severity.ToString(),
                remoteEndPoint = r.Event.RemoteEndPoint,
            }),
        };
        return Results.File(JsonExport.Serialize(document), "application/json; charset=utf-8", FileName("json"));
    }

    private static async Task<Export> LoadAsync(
        IDbContextFactory<AlarmDbContext> dbFactory, EventCodeCatalog eventCodes,
        int? site, DateOnly? from, DateOnly? to, EventCategory? category, bool? tests, string? text,
        int maxRows, CancellationToken ct)
    {
        var query = new EventQuery
        {
            SiteId = site, From = from, To = to, Category = category ?? EventCategory.All,
            IncludeTests = tests ?? false, Text = text,
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = await query.ApplyAsync(db.Events.AsNoTracking(), TimeZoneInfo.Local, ct);
        var events = await q.Take(maxRows).ToListAsync(ct);
        var total = events.Count < maxRows ? events.Count : await q.CountAsync(ct);
        var siteName = site is { } id ? await db.Sites.Where(s => s.Id == id).Select(s => s.Name).FirstOrDefaultAsync(ct) : null;

        var codes = eventCodes.Current;
        var rows = events
            .Select(e => new Row(e, Format.Kind(e), e.MessageCode is { } mc ? codes.ForVds2465(mc)?.DisplayText : null))
            .ToList();
        return new Export(query, siteName, rows, total);
    }

    private static IEnumerable<KeyValuePair<string, string>> FilterLines(Export x)
    {
        var q = x.Query;
        yield return new("Objekt", x.SiteName ?? (q.SiteId is null ? "alle" : $"#{q.SiteId}"));
        yield return new("Zeitraum", $"{q.From?.ToString("dd.MM.yyyy") ?? "…"} – {q.To?.ToString("dd.MM.yyyy") ?? "…"}");
        yield return new("Art", EventQuery.CategoryName(q.Category));
        if (!string.IsNullOrWhiteSpace(q.Text)) yield return new("Text", q.Text.Trim());
        yield return new("Testmeldungen", q.IncludeTests ? "ja" : "nein");
        yield return new("Meldungen", x.Total > x.Rows.Count ? $"{x.Rows.Count} von {x.Total}" : x.Total.ToString(CultureInfo.InvariantCulture));
        yield return new("Erstellt", DateTime.Now.ToString("dd.MM.yyyy HH:mm"));
    }

    /// <summary>Hintergrundfarbe wie in der Oberfläche (kritisch, Störung).</summary>
    private static string? RowColor(AlarmEvent e) => e.Severity switch
    {
        EventSeverity.Alarm or EventSeverity.ArmViolation => "#FDE2E2",
        EventSeverity.Fault => "#FEF3C7",
        _ => null,
    };

    private static string FileName(string ext) => $"meldungen_{DateTime.Now:yyyyMMdd_HHmm}.{ext}";

    private static string? Shorten(string? v, int max) => v is null || v.Length <= max ? v : v[..max] + " …";

    private static string Csv(string? v) => CsvField(v);

    /// <summary>
    /// Ein CSV-Feld (Trennzeichen „;“). Gegen Formel-Injektion in Tabellenkalkulationen erhalten Felder, die mit =, +, -,
    /// @, Tabulator oder Wagenrücklauf beginnen, ein vorangestelltes Hochkomma.
    /// </summary>
    public static string CsvField(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        if (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        return v.AsSpan().IndexOfAny(";\"\n\r") >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }
}
