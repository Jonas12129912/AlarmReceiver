using AlarmReceiver.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AlarmReceiver.App.ViewModels;

public sealed class ConnectionItem(ServerConnection c, bool active)
{
    public ServerConnection Connection => c;
    public string Title => c.ServerName;
    public string Subtitle => $"{c.DisplayName} ({c.UserName}) · {c.Host}";
    public string State => c.Disconnected ? "getrennt – bitte neu verbinden" : active ? "aktiv" : "";
    public Color StateColor => c.Disconnected ? Color.FromArgb("#DC2626") : Color.FromArgb("#16A34A");
    public bool IsActive => active;
    public Color Background => active ? Color.FromArgb("#DFE5F0") : Colors.White;
    public string PushText => c.PushProblem is not null ? "Push: Problem – antippen" : c.PushEnabled ? "Push: ein" : "Push: aus";
    public Color PushColor => c.PushProblem is not null ? Color.FromArgb("#DC2626") : c.PushEnabled ? Color.FromArgb("#16A34A") : Color.FromArgb("#6B7280");
}

/// <summary>Verbundene AlarmReceiver-Dienste: wechseln, hinzufügen (QR-Code), entfernen.</summary>
public sealed partial class ConnectionsViewModel : ObservableObject, IDisposable
{
    private readonly ConnectionStore _store;
    private readonly PairingService _pairing;

    public ConnectionsViewModel(ConnectionStore store, PairingService pairing)
    {
        _store = store;
        _pairing = pairing;
        _store.Changed += Reload;
        Reload();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial List<ConnectionItem> Connections { get; set; } = [];

    public bool IsEmpty => Connections.Count == 0;

    public string Version => $"AlarmReceiver-App {AppInfo.Current.VersionString} · {PairingService.DeviceName}";

    private void Reload() => MainThread.BeginInvokeOnMainThread(() =>
        Connections = _store.All.Select(c => new ConnectionItem(c, c.Id == _store.Active?.Id)).ToList());

    [RelayCommand]
    private void Select(ConnectionItem item) => _store.SetActive(item.Connection);

    [RelayCommand]
    private async Task AddAsync()
    {
        var status = await Permissions.RequestAsync<Permissions.Camera>();
        if (status != PermissionStatus.Granted)
        {
            await Shell.Current.DisplayAlertAsync("Kamera", "Zum Scannen des QR-Codes wird die Kamera benötigt. "
                + "Alternativ den QR-Code mit der Kamera-App scannen – der Link öffnet diese App.", "OK");
            return;
        }
        await Shell.Current.GoToAsync("scan");
    }

    [RelayCommand]
    private Task LicensesAsync() => Shell.Current.GoToAsync("licenses");

    [RelayCommand]
    private Task PushAsync(ConnectionItem item) => Shell.Current.GoToAsync($"push?id={Uri.EscapeDataString(item.Connection.Id)}");

    [RelayCommand]
    private async Task RemoveAsync(ConnectionItem item)
    {
        if (!await Shell.Current.DisplayAlertAsync("Verbindung entfernen",
                $"Verbindung zu „{item.Title}“ entfernen? Das Gerät wird dort abgemeldet; für eine neue Verbindung ist ein neuer QR-Code nötig.",
                "Entfernen", "Abbrechen"))
            return;
        await _pairing.RemoveAsync(item.Connection);
    }

    public void Dispose()
    {
        _store.Changed -= Reload;
        GC.SuppressFinalize(this);
    }
}
