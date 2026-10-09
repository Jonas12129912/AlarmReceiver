using QRCoder;

namespace AlarmReceiver.Ui;

/// <summary>QR-Code als PNG-Data-URI, lokal erzeugt (der Inhalt verlässt den Server nicht).</summary>
public static class QrCode
{
    public static string PngDataUri(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return "data:image/png;base64," + Convert.ToBase64String(new PngByteQRCode(data).GetGraphic(5));
    }
}
