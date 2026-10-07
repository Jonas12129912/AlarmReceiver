using PdfSharp.Fonts;

namespace AlarmReceiver.Ui;

/// <summary>
/// Schriften für den PDF-Export aus eingebetteten Ressourcen (Liberation Sans, SIL OFL 1.1, maßgleich zu Arial).
/// Unabhängig von installierten Systemschriften; jede angeforderte Familie – auch MigraDocs Fehlerschrift
/// Courier New – wird auf Liberation Sans abgebildet, Kursiv wird simuliert.
/// </summary>
public sealed class PdfFonts : IFontResolver
{
    public const string FamilyName = "Liberation Sans";

    private const string Regular = "LiberationSans-Regular";
    private const string Bold = "LiberationSans-Bold";

    private static readonly Lock Gate = new();

    /// <summary>Registriert den Resolver einmalig für PDFsharp/MigraDoc.</summary>
    public static void Register()
    {
        lock (Gate)
        {
            if (GlobalFontSettings.FontResolver is not PdfFonts) GlobalFontSettings.FontResolver = new PdfFonts();
        }
    }

    public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) =>
        new(bold ? Bold : Regular, mustSimulateBold: false, mustSimulateItalic: italic);

    public byte[]? GetFont(string faceName)
    {
        using var stream = typeof(PdfFonts).Assembly.GetManifestResourceStream($"AlarmReceiver.Ui.Fonts.{faceName}.ttf");
        if (stream is null) return null;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
