using AlarmReceiver.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AlarmReceiver.App.ViewModels;

/// <summary>
/// Gemeinsam für die Seiten mit Daten der aktiven Verbindung: Laden, Fehlermeldung, Wechsel der Verbindung.
/// Auf Änderungen der Verbindungen reagiert das Modell nur, solange die Seite sichtbar ist (<see cref="Attach"/> beim
/// Erscheinen, <see cref="Detach"/> beim Verschwinden): Sonst hielte der <see cref="ConnectionStore"/> (Singleton) jede je
/// geöffnete Seite fest, etwa jede Objektseite, und alle würden bei jeder Änderung neu laden.
/// </summary>
public abstract partial class PageViewModel : ObservableObject
{
    private bool _attached;

    protected PageViewModel(ConnectionStore store, AppApiClient api)
    {
        Store = store;
        Api = api;
    }

    protected ConnectionStore Store { get; }
    protected AppApiClient Api { get; }
    protected ServerConnection? Connection => Store.Active;
    private string? _loadedFor;

    public bool HasConnection => Connection is not null;
    public bool NoConnection => Connection is null;
    public string ServerTitle => Connection is { } c ? $"{c.ServerName} · {c.DisplayName}" : "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string? Message { get; set; }

    public bool HasMessage => Message is not null;

    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }

    [ObservableProperty]
    public partial string? Updated { get; set; }

    /// <summary>Beim Erscheinen der Seite: laden, wenn noch nicht oder für eine andere Verbindung geladen.</summary>
    public Task AppearAsync() => _loadedFor == Connection?.Id && _loadedFor is not null ? Task.CompletedTask : RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        OnPropertyChanged(nameof(HasConnection));
        OnPropertyChanged(nameof(NoConnection));
        OnPropertyChanged(nameof(ServerTitle));
        if (Connection is not { } c)
        {
            Message = null;
            Clear();
            IsRefreshing = false;
            _loadedFor = null;
            return;
        }
        try
        {
            await LoadAsync(c);
            _loadedFor = c.Id;
            Message = null;
            Updated = $"Stand {DateTime.Now:HH:mm:ss}";
        }
        catch (AppApiException ex)
        {
            Message = ex.Message;
            // getrennt: keinen veralteten Zustand stehen lassen; bei Netzproblemen bleibt der letzte Stand (mit Uhrzeit) sichtbar
            if (ex.Unauthorized)
            {
                Clear();
                Updated = null;
                _loadedFor = null;
            }
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    protected abstract Task LoadAsync(ServerConnection connection);

    /// <summary>Anzeige leeren (keine Verbindung).</summary>
    protected abstract void Clear();

    [RelayCommand]
    private static Task AddConnectionAsync() => Shell.Current.GoToAsync("//connections");

    private void OnConnectionsChanged()
    {
        if (_loadedFor != Connection?.Id) MainThread.BeginInvokeOnMainThread(() => _ = RefreshAsync());
    }

    /// <summary>Seite sichtbar: Wechsel der aktiven Verbindung (z. B. neue Kopplung per Link) sofort anzeigen.</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        Store.Changed += OnConnectionsChanged;
    }

    /// <summary>Seite nicht mehr sichtbar: beim nächsten Erscheinen wird ohnehin neu geladen.</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        Store.Changed -= OnConnectionsChanged;
    }
}
