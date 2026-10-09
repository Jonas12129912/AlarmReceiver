using AlarmReceiver.AppContracts;

namespace AlarmReceiver.App.Services;

/// <summary>Verbindet die App per QR-Code (Scanner in der App oder Link aus der Kamera-App) mit einem Dienst.</summary>
public sealed class PairingService(ConnectionStore store, AppApiClient api)
{
    /// <summary>Gerätename, wie er im AlarmReceiver unter „Mein Konto“ erscheint.</summary>
    public static string DeviceName =>
        DeviceInfo.Current.Name is { Length: > 0 } name && name != DeviceInfo.Current.Model
            ? $"{name} ({DeviceInfo.Current.Model})"
            : $"{DeviceInfo.Current.Manufacturer} {DeviceInfo.Current.Model}".Trim();

    /// <summary>Koppelt und gibt die neue Verbindung zurück; wirft <see cref="AppApiException"/> mit Klartext.</summary>
    public async Task<ServerConnection> PairAsync(AppPairingLink link, CancellationToken ct = default)
    {
        var request = new AppPairRequest(link.Code, DeviceName,
            $"{DeviceInfo.Current.Platform} {DeviceInfo.Current.VersionString}", AppInfo.Current.VersionString);
        var response = await AppApiClient.PairAsync(link, request, ct);
        var s = response.Session;

        // dieselbe Installation mit demselben Benutzer: alte Verbindung ersetzen (und dort abmelden)
        foreach (var old in store.All.Where(c => c.InstanceId == s.InstanceId && c.UserName == s.UserName).ToList())
        {
            try
            {
                await api.UnpairAsync(old, ct);
            }
            catch (AppApiException)
            {
                // nicht erreichbar oder schon entfernt: lokal trotzdem ersetzen
            }
            store.Remove(old);
        }

        var connection = new ServerConnection
        {
            Url = link.Url,
            Pin = link.Pin,
            InstanceId = s.InstanceId,
            ServerName = s.ServerName,
            UserName = s.UserName,
            DisplayName = s.DisplayName,
            DeviceId = s.DeviceId,
            AddedUtc = DateTime.UtcNow,
        };
        await store.AddAsync(connection, response.Token);
        return connection;
    }

    /// <summary>Meldet beim Dienst ab (soweit erreichbar) und entfernt die Verbindung aus der App.</summary>
    public async Task RemoveAsync(ServerConnection connection)
    {
        try
        {
            await api.UnpairAsync(connection);
        }
        catch (AppApiException)
        {
            // nicht erreichbar: der Dienst löscht das Gerät spätestens nach 180 Tagen ohne Nutzung
        }
        store.Remove(connection);
    }
}
