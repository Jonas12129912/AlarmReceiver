using System.Globalization;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;

namespace AlarmReceiver.Ui;

/// <summary>Export des Protokolls (CSV, XLSX, PDF, JSON) mit denselben Filtern wie die Seite Administration → Protokoll.</summary>
public static class AuditExport
{
    public const int MaxRows = 100_000;
    public const int MaxPdfRows = 5_000;

    static AuditExport() => PdfFonts.Register();

    private static readonly string[] Headers = ["Zeit", "Benutzer", "IP-Adresse", "Bereich", "Objekt", "Aktion", "Details"];

    private sealed record Export(AuditQuery Query, string? SiteName, List<AuditEntry> Rows, int Total);

    public static async Task<IResult> ExportCsvAsync(IDbContextFactory<AlarmDbContext> dbFactory, AuditLog log,
        DateOnly? from, DateOnly? to, string? actor, int? site, string? area, string? text, CancellationToken ct)
    {
        var x = await LoadAsync(dbFactory, log, new AuditQuery(from, to, actor, site, area, text), MaxRows, ct);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(';', Headers));
        foreach (var a in x.Rows)
            sb.AppendJoin(';', new[] { Format.LocalTime(a.TimeUtc), a.Actor, a.Remote, a.Area, a.SiteName, a.Action, a.Details }.Select(Csv)).AppendLine();
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return Results.File(bytes, "text/csv; charset=utf-8", FileName("csv"));
    }

    public static async Task<IResult> ExportXlsxAsync(IDbContextFactory<AlarmDbContext> dbFactory, AuditLog log,
        DateOnly? from, DateOnly? to, string? actor, int? site, string? area, string? text, CancellationToken ct)
    {
        var x = await LoadAsync(dbFactory, log, new AuditQuery(from, to, actor, site, area, text), MaxRows, ct);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Protokoll");
        for (int c = 0; c < Headers.Length; c++) ws.Cell(1, c + 1).Value = Headers[c];
        var header = ws.Range(1, 1, 1, Headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#E5E7EB");

        int row = 2;
        foreach (var a in x.Rows)
        {
            ws.Cell(row, 1).Value = Format.Local(a.TimeUtc);
            ws.Cell(row, 2).Value = a.Actor;
            ws.Cell(row, 3).Value = a.Remote;
            ws.Cell(row, 4).Value = a.Area;
            ws.Cell(row, 5).Value = a.SiteName;
            ws.Cell(row, 6).Value = a.Action;
            ws.Cell(row, 7).Value = a.Details;
            row++;
        }
        ws.Range(2, 1, Math.Max(2, row - 1), 1).Style.DateFormat.Format = "dd.mm.yyyy hh:mm:ss";
        ws.Range(1, 1, Math.Max(1, row - 1), Headers.Length).SetAutoFilter();
        ws.SheetView.FreezeRows(1);
        ws.Columns(1, 6).AdjustToContents(1, Math.Min(row - 1, 1000));
        foreach (var col in ws.ColumnsUsed()) col.Width = Math.Min(col.Width, 50);
        ws.Column(7).Width = 100;
        ws.Column(7).Style.Alignment.WrapText = true;
        ws.Rows(2, Math.Max(2, row - 1)).Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;

        var info = wb.Worksheets.Add("Filter");
        int i = 1;
        foreach (var (k, v) in FilterLines(x))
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

    /// <summary>JSON für die Weiterverarbeitung: Filter, Anzahl und alle Felder je Eintrag, Zeitpunkte ISO 8601 mit Zeitzone.</summary>
    public static async Task<IResult> ExportJsonAsync(IDbContextFactory<AlarmDbContext> dbFactory, AuditLog log,
        DateOnly? from, DateOnly? to, string? actor, int? site, string? area, string? text, CancellationToken ct)
    {
        var x = await LoadAsync(dbFactory, log, new AuditQuery(from, to, actor, site, area, text), MaxRows, ct);
        var q = x.Query;
        var document = new
        {
            created = DateTimeOffset.Now,
            filter = new
            {
                from = q.From, to = q.To, actor = Blank(q.Actor), siteId = q.SiteId, siteName = x.SiteName, area = Blank(q.Area),
                text = Blank(q.Text),
            },
            count = x.Rows.Count,
            total = x.Total,
            truncated = x.Total > x.Rows.Count,
            entries = x.Rows.Select(a => new
            {
                id = a.Id,
                time = JsonExport.Local(a.TimeUtc),
                actor = a.Actor,
                remote = a.Remote,
                area = a.Area,
                siteId = a.SiteId,
                siteName = a.SiteName,
                action = a.Action,
                details = a.Details,
            }),
        };
        return Results.File(JsonExport.Serialize(document), "application/json; charset=utf-8", FileName("json"));
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    public static async Task<IResult> ExportPdfAsync(IDbContextFactory<AlarmDbContext> dbFactory, AuditLog log,
        DateOnly? from, DateOnly? to, string? actor, int? site, string? area, string? text, CancellationToken ct)
    {
        var x = await LoadAsync(dbFactory, log, new AuditQuery(from, to, actor, site, area, text), MaxPdfRows, ct);

        var doc = new Document();
        doc.Info.Title = "Protokoll";
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = PdfFonts.FamilyName;
        normal.Font.Size = 7;

        var sec = doc.AddSection();
        sec.PageSetup = doc.DefaultPageSetup.Clone();
        sec.PageSetup.PageWidth = Unit.FromMillimeter(297);
        sec.PageSetup.PageHeight = Unit.FromMillimeter(210);
        sec.PageSetup.LeftMargin = sec.PageSetup.RightMargin = Unit.FromCentimeter(1.2);
        sec.PageSetup.TopMargin = Unit.FromCentimeter(1.2);
        sec.PageSetup.BottomMargin = Unit.FromCentimeter(1.5);

        var footer = sec.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.AddText($"AlarmReceiver – Protokoll – erstellt {DateTime.Now:dd.MM.yyyy HH:mm} – Seite ");
        footer.AddPageField();
        footer.AddText(" von ");
        footer.AddNumPagesField();

        var title = sec.AddParagraph("Protokoll");
        title.Format.Font.Size = 14;
        title.Format.Font.Bold = true;
        title.Format.SpaceAfter = Unit.FromPoint(4);
        var filter = sec.AddParagraph(string.Join("   ·   ", FilterLines(x).Select(f => $"{f.Key}: {f.Value}")));
        filter.Format.Font.Size = 8;
        filter.Format.SpaceAfter = Unit.FromPoint(8);

        // Spaltenbreiten in cm, Summe = nutzbare Breite (27,3 cm)
        double[] widths = [2.6, 2.4, 2.2, 2.2, 3.0, 5.4, 9.5];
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

        foreach (var a in x.Rows)
        {
            var tr = table.AddRow();
            string?[] values = [Format.LocalTime(a.TimeUtc), a.Actor, a.Remote, a.Area, a.SiteName, a.Action, Shorten(a.Details, 1500)];
            for (int c = 0; c < values.Length; c++)
                if (!string.IsNullOrEmpty(values[c])) tr.Cells[c].AddParagraph(values[c]!);
        }

        if (x.Total > x.Rows.Count)
        {
            var more = sec.AddParagraph($"Gekürzt: {x.Rows.Count} von {x.Total} Einträgen. Für die vollständige Liste den Filter einschränken oder XLSX/CSV verwenden.");
            more.Format.SpaceBefore = Unit.FromPoint(6);
            more.Format.Font.Bold = true;
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return Results.File(ms.ToArray(), "application/pdf", FileName("pdf"));
    }

    private static async Task<Export> LoadAsync(IDbContextFactory<AlarmDbContext> dbFactory, AuditLog log, AuditQuery query, int maxRows, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = log.Filter(db, query);
        var rows = await q.Take(maxRows).ToListAsync(ct);
        var total = rows.Count < maxRows ? rows.Count : await q.CountAsync(ct);
        var siteName = query.SiteId is { } id
            ? await db.Audit.Where(a => a.SiteId == id && a.SiteName != null).OrderByDescending(a => a.Id).Select(a => a.SiteName).FirstOrDefaultAsync(ct)
            : null;
        return new Export(query, siteName, rows, total);
    }

    private static IEnumerable<KeyValuePair<string, string>> FilterLines(Export x)
    {
        var q = x.Query;
        yield return new("Zeitraum", $"{q.From?.ToString("dd.MM.yyyy") ?? "…"} – {q.To?.ToString("dd.MM.yyyy") ?? "…"}");
        yield return new("Benutzer", string.IsNullOrWhiteSpace(q.Actor) ? "alle" : q.Actor);
        yield return new("Objekt", x.SiteName ?? (q.SiteId is null ? "alle" : $"#{q.SiteId}"));
        yield return new("Bereich", string.IsNullOrWhiteSpace(q.Area) ? "alle" : q.Area);
        if (!string.IsNullOrWhiteSpace(q.Text)) yield return new("Text", q.Text.Trim());
        yield return new("Einträge", x.Total > x.Rows.Count ? $"{x.Rows.Count} von {x.Total}" : x.Total.ToString(CultureInfo.InvariantCulture));
        yield return new("Erstellt", DateTime.Now.ToString("dd.MM.yyyy HH:mm"));
    }

    private static string FileName(string ext) => $"protokoll_{DateTime.Now:yyyyMMdd_HHmm}.{ext}";

    private static string? Shorten(string? v, int max) => v is null || v.Length <= max ? v : v[..max] + " …";

    private static string Csv(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        // Formel-Injektion in Tabellenkalkulationen verhindern.
        if (v[0] is '=' or '+' or '-' or '@') v = "'" + v;
        return v.Contains(';') || v.Contains('"') || v.Contains('\n') ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }
}
