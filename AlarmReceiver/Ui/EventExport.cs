using System.Globalization;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Ui;

public static class EventExport
{
    public const int MaxRows = 100_000;

    /// <summary>CSV-Export der Meldungshistorie mit denselben Filtern wie die Oberfläche.</summary>
    public static async Task<IResult> ExportCsvAsync(
        IDbContextFactory<AlarmDbContext> dbFactory, AlarmReceiver.Core.EventCodes.EventCodeCatalog eventCodes,
        int? site, DateOnly? from, DateOnly? to, EventCategory? category, bool? tests, string? text,
        CancellationToken ct)
    {
        var query = new EventQuery
        {
            SiteId = site, From = from, To = to, Category = category ?? EventCategory.All,
            IncludeTests = tests ?? false, Text = text,
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await query.Apply(db.Events.AsNoTracking(), TimeZoneInfo.Local).Take(MaxRows).ToListAsync(ct);

        var codes = eventCodes.Current;
        var sb = new StringBuilder();
        sb.AppendLine("Empfangen;Zeit AÜE;Objekt;Weg;Linie;Ereignis;Meldungsart;Linientext;Übertragener Text;Details;Gegenstelle");
        foreach (var e in rows)
        {
            sb.AppendJoin(';', new[]
            {
                Format.LocalTime(e.ReceivedUtc),
                Format.TxTime(e.TransmitterTimestamp),
                e.SiteName,
                e.Path is { } p ? Format.Role(p) : "",
                e.LineNumber?.ToString(CultureInfo.InvariantCulture),
                Format.Kind(e),
                e.MessageCode is { } mc ? codes.ForVds2465(mc)?.DisplayText : null,
                e.ConfiguredText,
                e.TransmittedText,
                e.Details,
                e.RemoteEndPoint,
            }.Select(Csv));
            sb.AppendLine();
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return Results.File(bytes, "text/csv; charset=utf-8", $"meldungen_{DateTime.Now:yyyyMMdd_HHmm}.csv");
    }

    private static string Csv(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        // Formel-Injektion in Tabellenkalkulationen verhindern.
        if (v[0] is '=' or '+' or '-' or '@') v = "'" + v;
        return v.Contains(';') || v.Contains('"') || v.Contains('\n') ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }
}
