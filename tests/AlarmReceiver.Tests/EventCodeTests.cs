using System.IO.Compression;
using System.Text;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.EventCodes;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlarmReceiver.Tests;

public sealed class EventCodeTests
{
    // Eigene Testdaten im Aufbau der VdS-Datei: Kopfzeile, Kategoriezeilen, Leerzeilen, Felder in Anführungszeichen
    // mit Zeilenumbruch und viele leere Zusatzspalten.
    private static readonly string Sample =
        "﻿eventcategory;eventcode;eventstate 0xB;Meldungstext DE;Meldungstext EN;Zustandstext DE;Zustandstext EN;" +
        "Ereignisbeschreibung DE;Ereignisbeschreibung EN;sourceeventcode;sourceeventcode schema" + new string(';', 40) + "\r\n" +
        new string(';', 50) + "\r\n" +
        "Testkategorie A" + new string(';', 50) + "\r\n" +
        "3;3;1;Einbruch;Intrusion;Ausgelöst;Triggered;Beschreibung;Description;22;VdS 2465" + new string(';', 40) + "\r\n" +
        "3;3;0;Einbruch;Intrusion;Zurückgesetzt;Reset;\"Zeile 1\r\nZeile \"\"2\"\"\";x;A2;VdS 2465;;;\r\n" +
        "Testkategorie B;;;\r\n" +
        "7;2;1;Sicherungsbereich;Area;Scharf;Armed;;;61;VdS 2465\r\n" +
        "7;2;0;Sicherungsbereich;Area;Unscharf;Disarmed;;;E1;VdS 2465\r\n" +
        "9;51;---;Frei;Free;frei;free;;;750;Contact ID\r\n";

    private static EventCodeTable ParseSample() =>
        VdsEventCodeCsv.Parse(new MemoryStream(Encoding.UTF8.GetBytes(Sample)), "test.csv");

    [Fact]
    public void Csv_is_parsed_with_quotes_categories_and_states()
    {
        var t = ParseSample();
        Assert.Equal(5, t.Entries.Count);
        Assert.Equal("Testkategorie A", t.CategoryName(3));
        Assert.Equal("Testkategorie B", t.CategoryName(7));

        var reset = t.ForVds2465(0xA2)!;
        Assert.Equal("3/3/0", reset.Key);
        Assert.False(reset.State);
        Assert.Equal("Zeile 1\nZeile \"2\"", reset.Description);
        Assert.Equal("Einbruch – Zurückgesetzt", reset.DisplayText);

        Assert.Null(t.Entries.Single(e => e.Category == 9).State);
        Assert.Null(t.ForVds2465(0x23));
        Assert.Equal(4, t.Vds2465Count);
    }

    [Fact]
    public void Line_type_is_suggested_from_category()
    {
        var t = ParseSample();
        Assert.Equal(LineType.Burglary, EventCodeTable.SuggestLineType(t.ForVds2465(0x22)!));
        Assert.Equal(LineType.ArmState, EventCodeTable.SuggestLineType(t.ForVds2465(0x61)!));
        Assert.Equal(LineType.ArmState, EventCodeTable.SuggestLineType(t.ForVds2465(0xE1)!));
    }

    [Fact]
    public void Wrong_file_is_rejected()
    {
        var csv = "Name;Wert\r\na;b\r\n"u8.ToArray();
        Assert.Throws<FormatException>(() => VdsEventCodeCsv.Parse(new MemoryStream(csv)));
    }

    [Fact]
    public async Task Catalog_persists_import_and_reloads()
    {
        var dir = Directory.CreateTempSubdirectory("eventcodes-").FullName;
        try
        {
            var options = new EventCodeOptions { DataDirectory = dir };
            var catalog = new EventCodeCatalog(options, NullLogger<EventCodeCatalog>.Instance);
            Assert.True(catalog.Current.IsEmpty);

            bool changed = false;
            catalog.Changed += () => changed = true;
            await catalog.ImportCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(Sample)), "test.csv", new DateTime(2026, 10, 3, 0, 0, 0, DateTimeKind.Utc));
            Assert.True(changed);
            Assert.True(new FileInfo(Path.Combine(dir, EventCodeCatalog.FileName)).Length > 0);

            var reloaded = new EventCodeCatalog(options, NullLogger<EventCodeCatalog>.Instance).Current;
            Assert.Equal(5, reloaded.Entries.Count);
            Assert.Equal("test.csv", reloaded.Source);
            Assert.Equal("Testkategorie A", reloaded.CategoryName(3));
            Assert.Equal("Sicherungsbereich – Scharf", reloaded.ForVds2465(0x61)!.DisplayText);

            // ZIP-Archiv wie vom VdS-Verlag veröffentlicht
            using var zipStream = new MemoryStream();
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
            await using (var entry = archive.CreateEntry("Eventcodetabelle.csv").Open())
                await entry.WriteAsync(Encoding.UTF8.GetBytes(Sample));
            zipStream.Position = 0;
            var fromZip = await catalog.ImportCsvAsync(zipStream, "vds.zip", DateTime.UtcNow);
            Assert.Equal(5, fromZip.Entries.Count);
            Assert.Equal("vds.zip / Eventcodetabelle.csv", fromZip.Source);

            await catalog.RemoveAsync();
            Assert.True(new EventCodeCatalog(options, NullLogger<EventCodeCatalog>.Instance).Current.IsEmpty);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Prüft die echte Tabelle, sofern sie lokal unter docs/normen liegt (nicht im Repository, daher sonst übersprungen).
    /// </summary>
    [Fact]
    public void Original_table_covers_all_vds2465_message_codes()
    {
        var zip = FindUp(Path.Combine("docs", "normen", "vds-2465-5.zip"));
        if (zip is null) return;

        using var archive = ZipFile.OpenRead(zip);
        var csv = archive.Entries.Single(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
        using var stream = csv.Open();
        var t = VdsEventCodeCsv.Parse(stream, csv.Name);

        Assert.Equal(10, t.Categories.Count);
        Assert.True(t.Entries.Count > 1000);
        Assert.Equal(149, t.Vds2465Count);
        Assert.Equal("3/3/1", t.ForVds2465(0x22)!.Key);
        Assert.Equal("3/3/0", t.ForVds2465(0xA2)!.Key);
        Assert.Equal(LineType.ArmState, EventCodeTable.SuggestLineType(t.ForVds2465(0x61)!));
        Assert.Equal(LineType.Fault, EventCodeTable.SuggestLineType(t.ForVds2465(0x30)!));
        Assert.Contains('\n', t.Entries.Single(e => e is { Category: 6, Code: 63, State: true }).Description!);
    }

    private static string? FindUp(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return path;
        }
        return null;
    }
}
