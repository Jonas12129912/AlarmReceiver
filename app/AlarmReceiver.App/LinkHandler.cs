using AlarmReceiver.App.Services;
using AlarmReceiver.AppContracts;

namespace AlarmReceiver.App;

/// <summary>
/// Kopplung aus dem QR-Code: vom Scanner in der App oder als Link „alarmreceiver://pair…“, wenn der Code mit der
/// Kamera-App gescannt wurde.
/// </summary>
public static class LinkHandler
{
    private static AppPairingLink? _pending;

    /// <summary>Link aus dem Betriebssystem; wird ausgeführt, sobald die Oberfläche bereit ist.</summary>
    public static void Receive(string? uri)
    {
        if (AppPairingLink.TryParse(uri) is not { } link) return;
        if (Shell.Current is null) _pending = link;
        else MainThread.BeginInvokeOnMainThread(async () => await PairAsync(link));
    }

    private static string? _pendingPush;

    /// <summary>Push-Benachrichtigung angetippt: zur Verbindung wechseln und die Meldungen zeigen.</summary>
    public static void ReceivePushTap(string? connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return;
        if (Shell.Current is null) _pendingPush = connectionId;
        else MainThread.BeginInvokeOnMainThread(async () => await OpenPushAsync(connectionId));
    }

    public static async Task ProcessPendingAsync()
    {
        if (Interlocked.Exchange(ref _pendingPush, null) is { } connectionId) await OpenPushAsync(connectionId);
        var link = Interlocked.Exchange(ref _pending, null);
        if (link is not null) await PairAsync(link);
    }

    private static async Task OpenPushAsync(string connectionId)
    {
        var store = MauiProgram.Services.GetRequiredService<ConnectionStore>();
        if (store.All.FirstOrDefault(c => c.Id == connectionId) is not { } connection) return;
        if (store.Active?.Id != connection.Id) store.SetActive(connection);
        await Shell.Current.GoToAsync("//events");
    }

    public static async Task PairAsync(AppPairingLink link)
    {
        var shell = Shell.Current;
        var host = Uri.TryCreate(link.Url, UriKind.Absolute, out var u) ? u.Authority : link.Url;
        if (!await shell.DisplayAlertAsync("Dienst verbinden",
                $"Mit dem AlarmReceiver unter {host} verbinden?" + (link.Pin is null ? "" : "\n\nDas Zertifikat des Dienstes wird angeheftet."),
                "Verbinden", "Abbrechen"))
            return;
        try
        {
            var connection = await MauiProgram.Services.GetRequiredService<PairingService>().PairAsync(link);
            await shell.DisplayAlertAsync("Verbunden", $"Verbunden mit „{connection.ServerName}“ als {connection.DisplayName}.", "OK");
            await shell.GoToAsync("//overview");
        }
        catch (AppApiException ex)
        {
            await shell.DisplayAlertAsync("Verbindung fehlgeschlagen", ex.Message, "OK");
        }
    }
}
