using AlarmReceiver.App.Models;
using AlarmReceiver.App.Services;
using AlarmReceiver.AppContracts;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlarmReceiver.App.ViewModels;

/// <summary>Ein Objekt: Zustand, Wege, Linien und die letzten Meldungen.</summary>
public sealed partial class SiteDetailViewModel(ConnectionStore store, AppApiClient api) : PageViewModel(store, api), IQueryAttributable
{
    public const int RecentEvents = 30;

    private int _siteId;

    [ObservableProperty]
    public partial SiteItem? Site { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = "Objekt";

    [ObservableProperty]
    public partial string? Info { get; set; }

    [ObservableProperty]
    public partial List<PathItem> Paths { get; set; } = [];

    [ObservableProperty]
    public partial List<LineItem> Lines { get; set; } = [];

    [ObservableProperty]
    public partial List<EventItem> Events { get; set; } = [];

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("id", out var id) && int.TryParse(id?.ToString(), out var siteId)) _siteId = siteId;
    }

    protected override async Task LoadAsync(ServerConnection c)
    {
        var detail = await Api.SiteAsync(c, _siteId);
        var events = await Api.EventsAsync(c, new EventFilter(SiteId: _siteId), null, RecentEvents);
        Site = new SiteItem(detail.Status);
        Title = detail.Status.Name;
        var info = new List<string> { detail.Protocol };
        if (detail.Areas.Count > 1) info.Add("Sicherungsbereiche: " + string.Join(", ", detail.Areas.Select(a => $"SB {a.Number}{(a.Name.Length > 0 ? " " + a.Name : "")}")));
        if (!string.IsNullOrWhiteSpace(detail.DeviceInfo)) info.Add(detail.DeviceInfo!);
        if (!detail.Status.Enabled) info.Add("Objekt deaktiviert");
        Info = string.Join("\n", info);
        Paths = detail.Status.Paths.Select(p => new PathItem(p)).ToList();
        Lines = detail.Status.Lines.Select(l => new LineItem(l)).ToList();
        Events = events.Items.Select(e => new EventItem(e)).ToList();
    }

    /// <summary>Meldungsliste mit diesem Objekt als Filter.</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private Task AllEventsAsync() => Shell.Current.GoToAsync($"//events?site={_siteId}");

    protected override void Clear()
    {
        Site = null;
        Paths = [];
        Lines = [];
        Events = [];
    }
}
