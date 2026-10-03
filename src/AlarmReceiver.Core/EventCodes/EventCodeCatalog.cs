using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.EventCodes;

/// <summary>Einstellungen der Eventcodetabelle.</summary>
public sealed class EventCodeOptions
{
    /// <summary>Verzeichnis für die aufbereitete Tabelle (eventcodes.json), in der Regel das Datenverzeichnis.</summary>
    public string DataDirectory { get; set; } = "";
}

/// <summary>
/// Hält die aktuell geladene Eventcodetabelle (VdS 2465-5). Die Originaldatei (CSV) wird über die Oberfläche
/// eingelesen und kompakt als JSON im Datenverzeichnis abgelegt; ohne Tabelle arbeitet das Programm wie bisher.
/// </summary>
public sealed class EventCodeCatalog
{
    public const string FileName = "eventcodes.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly ILogger<EventCodeCatalog> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public EventCodeCatalog(EventCodeOptions options, ILogger<EventCodeCatalog> logger)
    {
        _logger = logger;
        _path = Path.Combine(options.DataDirectory, FileName);
        Current = Load();
    }

    public EventCodeTable Current { get; private set; }

    public event Action? Changed;

    /// <summary>Liest die CSV-Datei des VdS-Verlags ein, speichert sie aufbereitet und aktiviert sie.</summary>
    public async Task<EventCodeTable> ImportCsvAsync(Stream csv, string sourceName, DateTime nowUtc, CancellationToken ct = default)
    {
        // Datei vollständig puffern: der Upload-Stream der Oberfläche ist nur asynchron lesbar.
        using var buffer = new MemoryStream();
        await csv.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        EventCodeTable table;
        if (buffer.Length >= 4 && buffer.GetBuffer() is [(byte)'P', (byte)'K', 3, 4, ..])
        {
            // ZIP-Archiv, wie vom VdS-Verlag veröffentlicht: enthaltene CSV-Datei verwenden.
            using var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                ?? throw new FormatException("Das ZIP-Archiv enthält keine CSV-Datei.");
            await using var entryStream = entry.Open();
            table = VdsEventCodeCsv.Parse(entryStream, $"{sourceName} / {entry.Name}", nowUtc);
        }
        else
        {
            table = VdsEventCodeCsv.Parse(buffer, sourceName, nowUtc);
        }

        await _lock.WaitAsync(ct);
        try
        {
            var dto = new FileDto(table.Source, table.ImportedUtc, table.Categories.ToDictionary(k => k.Key, v => v.Value), [.. table.Entries]);
            var temp = _path + ".tmp";
            await using (var fs = File.Create(temp))
                await JsonSerializer.SerializeAsync(fs, dto, Json, ct);
            File.Move(temp, _path, overwrite: true);
            Current = table;
        }
        finally
        {
            _lock.Release();
        }

        _logger.LogInformation("Eventcodetabelle {Source} eingelesen: {Count} Einträge, {Vds} Meldungsarten VdS 2465",
            sourceName, table.Entries.Count, table.Vds2465Count);
        Changed?.Invoke();
        return table;
    }

    public async Task RemoveAsync()
    {
        await _lock.WaitAsync();
        try
        {
            File.Delete(_path);
            Current = EventCodeTable.Empty;
        }
        finally
        {
            _lock.Release();
        }
        Changed?.Invoke();
    }

    private EventCodeTable Load()
    {
        if (!File.Exists(_path)) return EventCodeTable.Empty;
        try
        {
            using var fs = File.OpenRead(_path);
            var dto = JsonSerializer.Deserialize<FileDto>(fs, Json) ?? throw new JsonException("leer");
            return new EventCodeTable(dto.Entries, dto.Categories, dto.Source, dto.ImportedUtc);
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            _logger.LogError(ex, "Eventcodetabelle {Path} kann nicht gelesen werden – Texte der Norm stehen nicht zur Verfügung", _path);
            return EventCodeTable.Empty;
        }
    }

    private sealed record FileDto(string? Source, DateTime? ImportedUtc, Dictionary<int, string> Categories, List<EventCodeEntry> Entries);
}
