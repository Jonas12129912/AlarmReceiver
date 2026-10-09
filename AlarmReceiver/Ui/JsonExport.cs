using System.Text.Encodings.Web;
using System.Text.Json;

namespace AlarmReceiver.Ui;

/// <summary>Gemeinsame Einstellungen der JSON-Exporte (Meldungen, Protokoll).</summary>
public static class JsonExport
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // Umlaute und Anführungszeichen lesbar lassen; die Datei wird heruntergeladen, nicht in HTML eingebettet
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static byte[] Serialize(object document) => JsonSerializer.SerializeToUtf8Bytes(document, Options);

    /// <summary>UTC-Zeitpunkt als Ortszeit des Dienstes mit Zeitzonenangabe.</summary>
    public static DateTimeOffset Local(DateTime utc) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), TimeZoneInfo.Local);
}
