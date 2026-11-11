using AlarmReceiver.App.Services;
using AlarmReceiver.AppContracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AlarmReceiver.App.ViewModels;

public sealed partial class PushTypeOption(AppPushType type, string name, bool isChecked) : ObservableObject
{
    public AppPushType Type => type;
    public string Name => name;

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = isChecked;
}

/// <summary>Push-Benachrichtigungen einer Verbindung: ein-/ausschalten, Meldungsarten wählen, Testbenachrichtigung.</summary>
public sealed partial class PushViewModel(ConnectionStore store, AppApiClient api, PushManager push) : ObservableObject, IQueryAttributable
{
    private ServerConnection? _connection;

    public string Title => _connection is { } c ? $"{c.ServerName} · {c.DisplayName}" : "";

    public bool Available => push.Available;
    public bool NotAvailable => !push.Available;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText), nameof(StateColor))]
    public partial bool Enabled { get; set; }

    public string StateText => Enabled ? "eingeschaltet" : "ausgeschaltet";
    public Color StateColor => Enabled ? Color.FromArgb("#16A34A") : Color.FromArgb("#6B7280");

    [ObservableProperty]
    public partial List<PushTypeOption> Types { get; set; } = [];

    // Tonwahl (gilt für alle Dienste, wirkt sofort auf die nächste Benachrichtigung)
    public bool SoundNormal
    {
        get => PushSettings.SoundMode == PushSoundMode.Sound;
        set { if (value) SetSound(PushSoundMode.Sound); }
    }

    public bool SoundAlarmVolume
    {
        get => PushSettings.SoundMode == PushSoundMode.AlarmVolume;
        set { if (value) SetSound(PushSoundMode.AlarmVolume); }
    }

    public bool SoundSilent
    {
        get => PushSettings.SoundMode == PushSoundMode.Silent;
        set { if (value) SetSound(PushSoundMode.Silent); }
    }

    private void SetSound(PushSoundMode mode)
    {
        if (PushSettings.SoundMode == mode) return;
        PushSettings.SoundMode = mode;
        OnPropertyChanged(nameof(SoundNormal));
        OnPropertyChanged(nameof(SoundAlarmVolume));
        OnPropertyChanged(nameof(SoundSilent));
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasServerInfo))]
    public partial string? ServerInfo { get; set; }

    public bool HasServerInfo => ServerInfo is not null;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string? Problem { get; set; }

    public bool HasProblem => Problem is not null;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasInfo))]
    public partial string? Info { get; set; }

    public bool HasInfo => Info is not null;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DisableCommand), nameof(TestCommand))]
    public partial bool IsBusy { get; set; }

    private bool NotBusy => !IsBusy;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        var id = query.TryGetValue("id", out var v) ? Uri.UnescapeDataString(v?.ToString() ?? "") : null;
        _connection = store.All.FirstOrDefault(c => c.Id == id);
        OnPropertyChanged(nameof(Title));
        if (_connection is not { } c) return;
        Enabled = c.PushEnabled;
        Problem = c.PushProblem;
        var chosen = PushManager.TypesOf(c);
        Types = AppPush.Types.Select(t => new PushTypeOption(t.Type, t.Name, chosen.Contains(t.Type))).ToList();
        _ = LoadServerStateAsync(c);
    }

    private async Task LoadServerStateAsync(ServerConnection c)
    {
        if (!push.Available) return;
        try
        {
            var s = await api.PushStatusAsync(c);
            ServerInfo = !s.ServerReady
                ? "Der Dienst ist nicht für Push eingerichtet. Ein Administrator kann das unter Administration → App nachholen."
                : s.ProjectId != push.ProjectId
                    ? $"Der Dienst ist für das Firebase-Projekt „{s.ProjectId}“ eingerichtet, diese App für „{push.ProjectId}“. Push ist so nicht möglich."
                    : null;
            if (c.PushEnabled && !s.Registered)
                Problem = s.Problem ?? "Der Dienst kennt dieses Gerät nicht mehr für Push. Bitte „Übernehmen“ tippen, um es neu zu registrieren.";
            else if (s.Problem is not null) Problem = s.Problem;
        }
        catch (Exception ex)
        {
            ServerInfo = ex is AppApiException ? ex.Message : $"Stand des Dienstes nicht abrufbar: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task SaveAsync()
    {
        if (_connection is not { } c) return;
        IsBusy = true;
        Info = null;
        try
        {
            var status = await push.EnableAsync(c, Types.Where(t => t.IsChecked).Select(t => t.Type).ToList());
            Enabled = true;
            Problem = status.Problem;
            Info = "Push-Benachrichtigungen eingeschaltet.";
        }
        catch (AppApiException ex)
        {
            Problem = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task DisableAsync()
    {
        if (_connection is not { } c) return;
        IsBusy = true;
        Info = null;
        try
        {
            await push.DisableAsync(c);
            Problem = null;
            Info = "Push-Benachrichtigungen ausgeschaltet.";
        }
        catch (AppApiException ex)
        {
            Problem = "Beim Dienst nicht abgemeldet (" + ex.Message + "). In der App ist Push trotzdem aus; Benachrichtigungen dieses Dienstes werden verworfen.";
        }
        finally
        {
            Enabled = c.PushEnabled;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task TestAsync()
    {
        if (_connection is not { } c) return;
        IsBusy = true;
        try
        {
            await push.TestAsync(c);
            Info = "Testbenachrichtigung angefordert – sie sollte in wenigen Sekunden erscheinen.";
        }
        catch (AppApiException ex)
        {
            Problem = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
