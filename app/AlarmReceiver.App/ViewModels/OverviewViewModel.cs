using AlarmReceiver.App.Models;
using AlarmReceiver.App.Services;
using AlarmReceiver.AppContracts;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlarmReceiver.App.ViewModels;

/// <summary>Übersicht: Ansicht wählen, Objekte mit Alarm/Störung ggf. oben abgesetzt (wie in der Weboberfläche).</summary>
public sealed partial class OverviewViewModel(ConnectionStore store, AppApiClient api) : PageViewModel(store, api)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);

    private bool _switching;

    [ObservableProperty]
    public partial List<AppDashboardSummary> Dashboards { get; set; } = [];

    [ObservableProperty]
    public partial AppDashboardSummary? SelectedDashboard { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPinned), nameof(PinnedHeader))]
    public partial List<SiteItem> Pinned { get; set; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial List<SiteItem> Others { get; set; } = [];

    public bool HasPinned => Pinned.Count > 0;
    public string PinnedHeader => $"ALARM / STÖRUNG ({Pinned.Count})";
    public bool HasSeveralDashboards => Dashboards.Count > 1;
    public bool IsEmpty => HasConnection && Pinned.Count == 0 && Others.Count == 0 && Message is null;

    protected override async Task LoadAsync(ServerConnection c)
    {
        var dashboards = await Api.DashboardsAsync(c);
        var key = $"dashboard.{c.Id}";
        var wanted = SelectedDashboard?.Id ?? Preferences.Get(key, 0);
        var selected = dashboards.FirstOrDefault(d => d.Id == wanted) ?? dashboards.FirstOrDefault();

        _switching = true;
        Dashboards = dashboards;
        SelectedDashboard = selected;
        _switching = false;
        OnPropertyChanged(nameof(HasSeveralDashboards));

        if (selected is null)
        {
            Pinned = Others = [];
            return;
        }
        Preferences.Set(key, selected.Id);
        var dashboard = await Api.DashboardAsync(c, selected.Id);
        var sites = dashboard.Sites.Select(s => new SiteItem(s)).ToList();
        Pinned = dashboard.PinAbnormalSites ? sites.Where(s => s.Abnormal).ToList() : [];
        Others = sites.Except(Pinned).ToList();
    }

    protected override void Clear()
    {
        Dashboards = [];
        Pinned = Others = [];
        OnPropertyChanged(nameof(HasSeveralDashboards));
    }

    partial void OnSelectedDashboardChanged(AppDashboardSummary? value)
    {
        if (!_switching && value is not null) _ = RefreshAsync();
    }
}
