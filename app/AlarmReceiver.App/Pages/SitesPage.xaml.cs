using AlarmReceiver.App.ViewModels;

namespace AlarmReceiver.App.Pages;

public partial class SitesPage : ContentPage
{
    private readonly SitesViewModel _vm;

    public SitesPage(SitesViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _vm.Attach();
        await _vm.RefreshAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _vm.Detach();
    }
}
