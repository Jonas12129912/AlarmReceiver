using AlarmReceiver.App.Models;
using AlarmReceiver.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlarmReceiver.App.ViewModels;

/// <summary>Alle Objekte nach Name, mit Suche.</summary>
public sealed partial class SitesViewModel(ConnectionStore store, AppApiClient api) : PageViewModel(store, api)
{
    private List<SiteItem> _all = [];

    [ObservableProperty]
    public partial List<SiteItem> Sites { get; set; } = [];

    [ObservableProperty]
    public partial string? Search { get; set; }

    partial void OnSearchChanged(string? value) => Filter();

    protected override async Task LoadAsync(ServerConnection c)
    {
        _all = (await Api.SitesAsync(c)).Select(s => new SiteItem(s)).ToList();
        Filter();
    }

    protected override void Clear()
    {
        _all = [];
        Filter();
    }

    private void Filter()
    {
        var text = Search?.Trim();
        Sites = string.IsNullOrEmpty(text)
            ? _all
            : _all.Where(s => s.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                              || s.Subtitle.Contains(text, StringComparison.CurrentCultureIgnoreCase)).ToList();
    }
}
