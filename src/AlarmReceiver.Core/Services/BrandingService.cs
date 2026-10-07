using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>Aktuelle Darstellung: Farben (inkl. abgeleiteter Töne) und Logo.</summary>
public sealed record BrandingInfo(
    string Accent, string AccentHover, string AccentSoft, string AccentFocus,
    string Header, string HeaderText, string HeaderHover,
    byte[] Logo, string LogoContentType, int LogoWidth, int LogoHeight, bool CustomLogo, string Version);

/// <summary>Logo und Farben für Oberfläche und HTML-Mails; zwischengespeichert, Änderungen lösen <see cref="Changed"/> aus.</summary>
public sealed partial class BrandingService(IDbContextFactory<AlarmDbContext> dbFactory, TimeProvider time)
{
    public const int MaxLogoBytes = 1024 * 1024;

    private BrandingInfo? _current;

    public event Action? Changed;

    private static readonly Lazy<byte[]> Placeholder = new(() =>
    {
        using var s = typeof(BrandingService).Assembly.GetManifestResourceStream("AlarmReceiver.Core.Branding.logo-placeholder.png")
                      ?? throw new InvalidOperationException("Platzhalterlogo fehlt.");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    });

    public static byte[] PlaceholderLogo => Placeholder.Value;

    public async Task<BrandingInfo> GetAsync(CancellationToken ct = default)
    {
        if (_current is { } c) return c;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Branding.AsNoTracking().OrderBy(b => b.Id).FirstOrDefaultAsync(ct) ?? new BrandingSettings();
        return _current = Build(row);
    }

    public static BrandingInfo Build(BrandingSettings s)
    {
        var accent = NormalizeColor(s.AccentColor) ?? BrandingSettings.DefaultAccent;
        var header = NormalizeColor(s.HeaderColor) ?? BrandingSettings.DefaultAccent;
        var headerText = NormalizeColor(s.HeaderTextColor) ?? "#ffffff";
        bool custom = s.LogoData is { Length: > 0 } && s.LogoContentType is not null;
        var logo = custom ? s.LogoData! : PlaceholderLogo;
        var (type, w, h) = DetectImage(logo) ?? ("image/png", 0, 0);
        var version = custom ? s.LogoUpdatedUtc?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "1" : "p";
        return new BrandingInfo(accent, Mix(accent, "#000000", 0.18), Mix(accent, "#ffffff", 0.86), Mix(accent, "#ffffff", 0.55),
            header, headerText, Mix(header, headerText, 0.12), logo, type, w, h, custom, version);
    }

    public async Task<string?> SaveColorsAsync(string? accent, string? header, string? headerText, AuditActor actor, CancellationToken ct = default)
    {
        var a = NormalizeColor(accent);
        var h = NormalizeColor(header);
        var t = NormalizeColor(headerText);
        if (a is null || h is null || t is null) return "Bitte Farben im Format #RRGGBB angeben.";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Branding.OrderBy(b => b.Id).FirstOrDefaultAsync(ct);
        if (row is null) db.Branding.Add(row = new BrandingSettings());
        row.AccentColor = a;
        row.HeaderColor = h;
        row.HeaderTextColor = t;
        Audit.Add(db, actor, "Darstellung", "Farben gespeichert", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        Invalidate();
        return null;
    }

    /// <summary>Speichert ein Logo (PNG, JPEG oder GIF, höchstens 1 MB); null = in Ordnung.</summary>
    public async Task<string?> SetLogoAsync(byte[] data, AuditActor actor, CancellationToken ct = default)
    {
        if (data.Length == 0) return "Die Datei ist leer.";
        if (data.Length > MaxLogoBytes) return "Das Logo darf höchstens 1 MB groß sein.";
        if (DetectImage(data) is not { } img) return "Bitte ein Bild im Format PNG, JPEG oder GIF hochladen.";
        if (img.Width is < 16 or > 4000 || img.Height is < 16 or > 4000) return "Das Logo muss zwischen 16 und 4000 Pixel breit und hoch sein.";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Branding.OrderBy(b => b.Id).FirstOrDefaultAsync(ct);
        if (row is null) db.Branding.Add(row = new BrandingSettings());
        row.LogoData = data;
        row.LogoContentType = img.ContentType;
        row.LogoUpdatedUtc = time.GetUtcNow().UtcDateTime;
        Audit.Add(db, actor, "Darstellung", $"Logo hochgeladen ({img.ContentType}, {img.Width}×{img.Height} px, {data.Length / 1024} KB)", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        Invalidate();
        return null;
    }

    /// <summary>Eigenes Logo entfernen: es gilt wieder das Platzhalterlogo.</summary>
    public async Task RemoveLogoAsync(AuditActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Branding.OrderBy(b => b.Id).FirstOrDefaultAsync(ct) is { } row)
        {
            row.LogoData = null;
            row.LogoContentType = null;
            row.LogoUpdatedUtc = time.GetUtcNow().UtcDateTime;
            Audit.Add(db, actor, "Darstellung", "Eigenes Logo entfernt (Platzhalter)", time.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync(ct);
        }
        Invalidate();
    }

    private void Invalidate()
    {
        _current = null;
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- Farben

    [GeneratedRegex("^#?([0-9a-fA-F]{6})$")]
    private static partial Regex HexColor();

    public static string? NormalizeColor(string? c) =>
        c is not null && HexColor().Match(c.Trim()) is { Success: true } m ? "#" + m.Groups[1].Value.ToLowerInvariant() : null;

    /// <summary>Mischt <paramref name="a"/> mit <paramref name="b"/> (Anteil b).</summary>
    public static string Mix(string a, string b, double share)
    {
        static (int R, int G, int B) Rgb(string c) => (Convert.ToInt32(c[1..3], 16), Convert.ToInt32(c[3..5], 16), Convert.ToInt32(c[5..7], 16));
        var (r1, g1, b1) = Rgb(a);
        var (r2, g2, b2) = Rgb(b);
        int M(int x, int y) => (int)Math.Round(x + (y - x) * share);
        return $"#{M(r1, r2):x2}{M(g1, g2):x2}{M(b1, b2):x2}";
    }

    // ---------------------------------------------------------------- Bilder

    /// <summary>Typ und Größe aus dem Dateikopf (PNG, JPEG, GIF); null = kein unterstütztes Bild.</summary>
    public static (string ContentType, int Width, int Height)? DetectImage(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 24 && d[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return ("image/png", BinaryPrimitives.ReadInt32BigEndian(d[16..]), BinaryPrimitives.ReadInt32BigEndian(d[20..]));
        if (d.Length >= 10 && d[0] == 'G' && d[1] == 'I' && d[2] == 'F')
            return ("image/gif", BinaryPrimitives.ReadUInt16LittleEndian(d[6..]), BinaryPrimitives.ReadUInt16LittleEndian(d[8..]));
        if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xD8)
        {
            int i = 2;
            while (i + 9 < d.Length)
            {
                if (d[i] != 0xFF) { i++; continue; }
                byte marker = d[i + 1];
                int len = BinaryPrimitives.ReadUInt16BigEndian(d[(i + 2)..]);
                // SOF0–SOF15 außer DHT (C4), JPG (C8), DAC (CC)
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    return ("image/jpeg", BinaryPrimitives.ReadUInt16BigEndian(d[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(d[(i + 5)..]));
                i += 2 + len;
            }
        }
        return null;
    }
}
