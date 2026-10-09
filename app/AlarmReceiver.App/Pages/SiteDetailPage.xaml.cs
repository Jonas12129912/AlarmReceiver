using AlarmReceiver.App.ViewModels;

namespace AlarmReceiver.App.Pages;

public partial class SiteDetailPage : ContentPage
{
    private readonly SiteDetailViewModel _vm;

    public SiteDetailPage(SiteDetailViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _vm.RefreshAsync();
    }
}
