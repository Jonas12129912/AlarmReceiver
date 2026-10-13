using AlarmReceiver.App.ViewModels;

namespace AlarmReceiver.App.Pages;

public partial class OverviewPage : ContentPage
{
    private readonly OverviewViewModel _vm;
    private IDispatcherTimer? _timer;

    public OverviewPage(OverviewViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    /// <summary>Stand regelmäßig abfragen, solange die Übersicht sichtbar ist (keine Push-Benachrichtigungen).</summary>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _vm.Attach();
        _timer ??= CreateTimer();
        _timer.Start();
        await _vm.RefreshAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _vm.Detach();
        _timer?.Stop();
    }

    private IDispatcherTimer CreateTimer()
    {
        var timer = Dispatcher.CreateTimer();
        timer.Interval = OverviewViewModel.RefreshInterval;
        timer.Tick += async (_, _) => await _vm.RefreshAsync();
        return timer;
    }
}
