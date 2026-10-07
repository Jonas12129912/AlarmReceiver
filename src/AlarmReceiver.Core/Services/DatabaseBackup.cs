using System.IO.Compression;
using AlarmReceiver.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>Einstellungen der täglichen Sicherung (<c>AlarmReceiver:Backup</c>).</summary>
public sealed class BackupOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Uhrzeit (Ortszeit) der täglichen Sicherung.</summary>
    public TimeOnly Time { get; set; } = new(2, 30);

    /// <summary>Anzahl aufbewahrter Sicherungen; ältere werden gelöscht.</summary>
    public int Keep { get; set; } = 14;

    /// <summary>Zielordner; leer = <c>backups</c> im Datenverzeichnis.</summary>
    public string? Directory { get; set; }

    /// <summary>Datenverzeichnis (wird vom Host gesetzt).</summary>
    public string DataDirectory { get; set; } = "";

    public string TargetDirectory => string.IsNullOrWhiteSpace(Directory) ? Path.Combine(DataDirectory, "backups") : Directory;
}

/// <summary>Stand der Sicherung für <c>/health</c>.</summary>
public sealed record BackupStatus(bool Enabled, DateTime? LastBackupUtc, string? LastError, DateTime StartedUtc);

/// <summary>
/// Tägliche Sicherung als ZIP: konsistente Kopie der Datenbank (VACUUM INTO, im laufenden Betrieb), Schlüsselring,
/// HTTPS-Zertifikat und Eventcodetabelle – alles, was für eine Wiederherstellung nötig ist; Diagnose-Mitschnitte nicht.
/// Die letzten <see cref="BackupOptions.Keep"/> Sicherungen bleiben erhalten. War der Dienst zur Sicherungszeit nicht
/// aktiv, wird kurz nach dem Start nachgesichert.
/// </summary>
public sealed class DatabaseBackupService(
    IDbContextFactory<AlarmDbContext> dbFactory,
    BackupOptions options,
    TimeProvider time,
    ILogger<DatabaseBackupService> logger) : BackgroundService
{
    public const string Prefix = "sicherung-";
    public static readonly TimeSpan CatchUpDelay = TimeSpan.FromMinutes(2);

    private readonly DateTime _startedUtc = time.GetUtcNow().UtcDateTime;
    private readonly SemaphoreSlim _running = new(1, 1);
    private volatile string? _lastError;

    public BackupOptions Options => options;

    public BackupStatus GetStatus() => new(options.Enabled, Latest()?.LastWriteTimeUtc, _lastError, _startedUtc);

    /// <summary>Vorhandene tägliche Sicherungen, neueste zuerst.</summary>
    public IReadOnlyList<FileInfo> List() => Backups().ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;

        var last = Latest()?.LastWriteTimeUtc;
        var wait = last is null || time.GetUtcNow().UtcDateTime - last > TimeSpan.FromHours(25)
            ? CatchUpDelay
            : NextRun(time.GetLocalNow(), options.Time) - time.GetLocalNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(wait, time, stoppingToken);
            try
            {
                var file = await CreateAsync(stoppingToken);
                logger.LogInformation("Sicherung erstellt: {File}", file);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Sicherung nach {Directory} fehlgeschlagen", options.TargetDirectory);
            }
            wait = NextRun(time.GetLocalNow(), options.Time) - time.GetLocalNow();
        }
    }

    /// <summary>Nächster Sicherungszeitpunkt nach <paramref name="now"/>.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, TimeOnly at)
    {
        var today = new DateTimeOffset(now.Date + at.ToTimeSpan(), now.Offset);
        return today > now ? today : today.AddDays(1);
    }

    /// <summary>Erstellt eine Sicherung und löscht überzählige ältere (geplant oder „Jetzt sichern“, nie gleichzeitig).</summary>
    /// <returns>Pfad der Sicherung.</returns>
    public async Task<string> CreateAsync(CancellationToken ct = default)
    {
        await _running.WaitAsync(ct);
        try
        {
            return await CreateCoreAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastError = ex.Message;
            throw;
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task<string> CreateCoreAsync(CancellationToken ct)
    {
        var dir = options.TargetDirectory;
        Directory.CreateDirectory(dir);
        foreach (var stale in new DirectoryInfo(dir).EnumerateFiles(Prefix + "*.tmp")) stale.Delete();

        var stamp = time.GetLocalNow().ToString("yyyyMMdd-HHmmss");
        var zipPath = Path.Combine(dir, $"{Prefix}{stamp}.zip");
        var zipTemp = zipPath + ".tmp";
        var dbTemp = Path.Combine(dir, $"{Prefix}{stamp}.db.tmp");
        try
        {
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var sql = "VACUUM INTO '" + dbTemp.Replace("'", "''") + "'";
                await db.Database.ExecuteSqlRawAsync(sql, ct);
            }
            using (var zip = ZipFile.Open(zipTemp, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(dbTemp, "alarmreceiver.db", CompressionLevel.Optimal);
                foreach (var (file, entry) in DataFiles()) zip.CreateEntryFromFile(file, entry, CompressionLevel.Optimal);
            }
            File.Move(zipTemp, zipPath);
        }
        finally
        {
            File.Delete(dbTemp);
            File.Delete(zipTemp);
        }
        _lastError = null;
        Prune();
        return zipPath;
    }

    /// <summary>Schlüsselring, HTTPS-Zertifikat und Dateien wie die Eventcodetabelle (ohne Datenbank, Mitschnitte, Sicherungen).</summary>
    private IEnumerable<(string File, string Entry)> DataFiles()
    {
        var data = new DirectoryInfo(options.DataDirectory);
        foreach (var f in data.EnumerateFiles("*.json")) yield return (f.FullName, f.Name);
        foreach (var sub in new[] { "keys", "https" })
        {
            var d = new DirectoryInfo(Path.Combine(data.FullName, sub));
            if (!d.Exists) continue;
            foreach (var f in d.EnumerateFiles().Where(f => !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
                yield return (f.FullName, $"{sub}/{f.Name}");
        }
    }

    private IEnumerable<FileInfo> Backups()
    {
        var dir = new DirectoryInfo(options.TargetDirectory);
        return dir.Exists ? dir.EnumerateFiles(Prefix + "*.zip").OrderByDescending(f => f.Name) : [];
    }

    private FileInfo? Latest() => Backups().FirstOrDefault();

    private void Prune()
    {
        foreach (var old in Backups().Skip(Math.Max(1, options.Keep)))
        {
            try
            {
                old.Delete();
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Alte Sicherung {File} nicht löschbar", old.FullName);
            }
        }
    }
}
