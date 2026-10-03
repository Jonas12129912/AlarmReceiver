using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

public sealed class TelegramTraceOptions
{
    /// <summary>Verzeichnis der Mitschnittdateien (traces/ im Datenverzeichnis).</summary>
    public string Directory { get; set; } = "";
}

/// <summary>
/// Diagnose-Mitschnitt aller Telegramme im Klartext (nach dem Entschlüsseln bzw. vor dem Verschlüsseln) für die
/// Inbetriebnahme mit realen Geräten. Bei VdS-SecurIP ist ein Netzwerkmitschnitt wegen der verketteten
/// Verschlüsselung nicht auswertbar. Schlüsselmaterial wird nie geschrieben. Der Mitschnitt wird zeitlich begrenzt
/// eingeschaltet und ist nach einem Neustart aus.
/// </summary>
public sealed class TelegramTrace(TelegramTraceOptions options, TimeProvider time, ILogger<TelegramTrace> logger)
{
    public const int MaxFileBytes = 50 * 1024 * 1024;

    private readonly Lock _lock = new();
    private StreamWriter? _writer;
    private string? _currentFile;

    public string Directory => options.Directory;

    /// <summary>Mitschnitt aktiv bis (UTC); null = aus.</summary>
    public DateTime? EnabledUntilUtc { get; private set; }

    public bool IsEnabled => EnabledUntilUtc is { } until && time.GetUtcNow().UtcDateTime < until;

    public void Enable(TimeSpan duration)
    {
        EnabledUntilUtc = time.GetUtcNow().UtcDateTime + duration;
        logger.LogWarning("Telegramm-Mitschnitt eingeschaltet bis {Until:u} ({Dir})", EnabledUntilUtc, Directory);
    }

    public void Disable()
    {
        EnabledUntilUtc = null;
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
            _currentFile = null;
        }
        logger.LogInformation("Telegramm-Mitschnitt ausgeschaltet");
    }

    /// <param name="direction">„&lt;-“ empfangen, „-&gt;“ gesendet, „!!“ Fehler/Hinweis, „··“ Verbindungsereignis.</param>
    public void Write(string module, Guid connection, string remote, string? site, string direction, string text)
    {
        if (!IsEnabled) return;
        var now = time.GetLocalNow();
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{now:yyyy-MM-dd HH:mm:ss.fff} {module,-11} {connection.ToString("N")[..8]} {remote,-21} {site ?? "?",-20} {direction} {text}");
        lock (_lock)
        {
            try
            {
                var file = Path.Combine(Directory, $"trace-{now:yyyyMMdd}.log");
                if (_writer is null || _currentFile != file)
                {
                    _writer?.Dispose();
                    System.IO.Directory.CreateDirectory(Directory);
                    _writer = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8) { AutoFlush = true };
                    _currentFile = file;
                }
                if (_writer.BaseStream.Length > MaxFileBytes)
                {
                    EnabledUntilUtc = null;
                    _writer.WriteLine($"{now:yyyy-MM-dd HH:mm:ss.fff} Mitschnitt beendet: Dateigröße {MaxFileBytes / 1024 / 1024} MB erreicht.");
                    return;
                }
                _writer.WriteLine(line);
            }
            catch (IOException ex)
            {
                logger.LogError(ex, "Telegramm-Mitschnitt kann nicht geschrieben werden – ausgeschaltet");
                EnabledUntilUtc = null;
            }
        }
    }

    public IReadOnlyList<FileInfo> Files() =>
        System.IO.Directory.Exists(Directory)
            ? new DirectoryInfo(Directory).GetFiles("trace-*.log").OrderByDescending(f => f.Name).ToList()
            : [];

    /// <summary>Letzte Zeilen der aktuellen Datei für die Anzeige.</summary>
    public IReadOnlyList<string> Tail(int lines)
    {
        var file = Files().FirstOrDefault();
        if (file is null) return [];
        using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > 2 * 1024 * 1024) fs.Seek(-2 * 1024 * 1024, SeekOrigin.End);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        var queue = new Queue<string>(lines);
        while (reader.ReadLine() is { } l)
        {
            if (queue.Count == lines) queue.Dequeue();
            queue.Enqueue(l);
        }
        return [.. queue];
    }

    public void DeleteFiles()
    {
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
            _currentFile = null;
            foreach (var f in Files()) f.Delete();
        }
    }
}
