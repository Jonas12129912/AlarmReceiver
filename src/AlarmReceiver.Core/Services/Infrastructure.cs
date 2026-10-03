using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Services;

/// <summary>Schutz von Geheimnissen (AES-Schlüssel, SMTP-Passwort) in der Datenbank.</summary>
public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string protectedValue);
}

/// <summary>Benachrichtigt die Oberfläche über neue Ereignisse und Zustandsänderungen.</summary>
public sealed class LiveUpdates
{
    public event Action<AlarmEvent>? EventStored;
    public event Action? StateChanged;

    public void PublishEvent(AlarmEvent e) => EventStored?.Invoke(e);

    public void PublishStateChanged() => StateChanged?.Invoke();
}

/// <summary>Signal für Konfigurationsänderungen (Cache neu laden, Module neu starten).</summary>
public sealed class ConfigurationSignal
{
    public event Action? TransmittersChanged;
    public event Action? EndpointsChanged;

    public void NotifyTransmittersChanged() => TransmittersChanged?.Invoke();

    public void NotifyEndpointsChanged() => EndpointsChanged?.Invoke();
}

public static class AesKey
{
    /// <summary>Prüft und normalisiert einen AES-128-Schlüssel (32 Hex-Zeichen, Leerzeichen/Trenner erlaubt).</summary>
    public static bool TryParse(string? input, out byte[] key)
    {
        key = [];
        if (string.IsNullOrWhiteSpace(input)) return false;
        var hex = new string(input.Where(Uri.IsHexDigit).ToArray());
        var cleaned = new string(input.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '-').ToArray());
        if (hex.Length != 32 || cleaned.Length != 32) return false;
        key = Convert.FromHexString(hex);
        return true;
    }
}
