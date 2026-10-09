using System.Collections.ObjectModel;
using AlarmReceiver.App.Models;
using AlarmReceiver.App.Services;
using AlarmReceiver.AppContracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AlarmReceiver.App.ViewModels;

public sealed record CategoryOption(AppEventCategory Value, string Name)
{
    public override string ToString() => Name;
}

public sealed record SiteOption(int? Id, string Name)
{
    public static SiteOption All { get; } = new(null, "alle");

    public override string ToString() => Name;
}

/// <summary>
/// Meldungsliste mit denselben Filtern wie die Weboberfläche (Objekt, Zeitraum, Art, Text, Testmeldungen), seitenweise
/// nachgeladen. Filter werden mit „Suchen“ übernommen.
/// </summary>
public sealed partial class EventsViewModel(ConnectionStore store, AppApiClient api) : PageViewModel(store, api), IQueryAttributable
{
    public const int PageSize = 50;

    private long? _nextBefore;
    private bool _loadingMore;
    private EventFilter _filter = EventFilter.None;
    private string? _sitesFor;
    private int? _pendingSite;

    public static IReadOnlyList<CategoryOption> AllCategories { get; } =
    [
        new(AppEventCategory.All, "alle"),
        new(AppEventCategory.Critical, "nur kritische"),
        new(AppEventCategory.Lines, "Linienmeldungen"),
        new(AppEventCategory.ArmState, "Scharf/Unscharf"),
        new(AppEventCategory.Paths, "Übertragungswege"),
        new(AppEventCategory.System, "System"),
        new(AppEventCategory.AtypicalArm, "atypische Scharfschaltung"),
        new(AppEventCategory.AtypicalDisarm, "atypische Unscharfschaltung"),
    ];

    public IReadOnlyList<CategoryOption> Categories => AllCategories;

    public ObservableCollection<EventItem> Items { get; } = [];

    // ---------------------------------------------------------------- Eingaben (übernommen mit „Suchen“)

    [ObservableProperty]
    public partial List<SiteOption> Sites { get; set; } = [SiteOption.All];

    [ObservableProperty]
    public partial SiteOption Site { get; set; } = SiteOption.All;

    [ObservableProperty]
    public partial CategoryOption Category { get; set; } = AllCategories[0];

    [ObservableProperty]
    public partial bool UseFrom { get; set; }

    [ObservableProperty]
    public partial DateTime FromDate { get; set; } = DateTime.Today;

    [ObservableProperty]
    public partial bool UseTo { get; set; }

    [ObservableProperty]
    public partial DateTime ToDate { get; set; } = DateTime.Today;

    [ObservableProperty]
    public partial string? Text { get; set; }

    [ObservableProperty]
    public partial bool IncludeTests { get; set; }

    [ObservableProperty]
    public partial bool ShowFilters { get; set; }

    // ---------------------------------------------------------------- Anzeige des wirksamen Filters

    public bool HasFilter => !_filter.IsEmpty;

    public string FilterSummary
    {
        get
        {
            if (_filter.IsEmpty) return "Alle Meldungen";
            var parts = new List<string>();
            if (_filter.SiteId is { } id) parts.Add(Sites.FirstOrDefault(s => s.Id == id)?.Name ?? $"Objekt {id}");
            if (_filter.Category != AppEventCategory.All) parts.Add(AllCategories.First(c => c.Value == _filter.Category).Name);
            if (_filter.From is { } f && _filter.To is { } t) parts.Add($"{f:dd.MM.yy}–{t:dd.MM.yy}");
            else if (_filter.From is { } f2) parts.Add($"ab {f2:dd.MM.yy}");
            else if (_filter.To is { } t2) parts.Add($"bis {t2:dd.MM.yy}");
            if (!string.IsNullOrWhiteSpace(_filter.Text)) parts.Add($"„{_filter.Text.Trim()}“");
            if (_filter.IncludeTests) parts.Add("mit Testmeldungen");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Aufruf aus der Objektansicht: „//events?site=5“.</summary>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("site", out var site) && int.TryParse(site?.ToString(), out var id)) _pendingSite = id;
        query.Clear();
    }

    protected override async Task LoadAsync(ServerConnection c)
    {
        if (_sitesFor != c.Id)
        {
            var sites = await Api.SitesAsync(c);
            Sites = [SiteOption.All, .. sites.Select(s => new SiteOption(s.Id, s.Name))];
            _sitesFor = c.Id;
            ResetInputs();
            _filter = EventFilter.None;
        }
        var pendingSite = _pendingSite;
        _pendingSite = null;
        if (pendingSite is { } pending)
        {
            ResetInputs();
            Site = Sites.FirstOrDefault(s => s.Id == pending) ?? SiteOption.All;
            _filter = new EventFilter(SiteId: Site.Id);
        }

        var page = await Api.EventsAsync(c, _filter, null, PageSize);
        Items.Clear();
        foreach (var e in page.Items) Items.Add(new EventItem(e));
        _nextBefore = page.NextBefore;
        OnPropertyChanged(nameof(HasFilter));
        OnPropertyChanged(nameof(FilterSummary));
    }

    protected override void Clear()
    {
        Items.Clear();
        _nextBefore = null;
        _sitesFor = null;
    }

    [RelayCommand]
    private void ToggleFilters() => ShowFilters = !ShowFilters;

    [RelayCommand]
    private Task SearchAsync()
    {
        DateOnly? from = UseFrom ? DateOnly.FromDateTime(FromDate) : null;
        DateOnly? to = UseTo ? DateOnly.FromDateTime(ToDate) : null;
        _filter = new EventFilter(Site.Id, Category.Value, from, to, string.IsNullOrWhiteSpace(Text) ? null : Text.Trim(), IncludeTests);
        ShowFilters = false;
        return RefreshAsync();
    }

    [RelayCommand]
    private Task ClearFilterAsync()
    {
        ResetInputs();
        _filter = EventFilter.None;
        ShowFilters = false;
        return RefreshAsync();
    }

    private void ResetInputs()
    {
        Site = SiteOption.All;
        Category = AllCategories[0];
        UseFrom = UseTo = false;
        FromDate = ToDate = DateTime.Today;
        Text = null;
        IncludeTests = false;
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (_loadingMore || _nextBefore is null || Connection is not { } c) return;
        _loadingMore = true;
        try
        {
            var page = await Api.EventsAsync(c, _filter, _nextBefore, PageSize);
            foreach (var e in page.Items) Items.Add(new EventItem(e));
            _nextBefore = page.NextBefore;
        }
        catch (AppApiException ex)
        {
            Message = ex.Message;
        }
        finally
        {
            _loadingMore = false;
        }
    }
}
