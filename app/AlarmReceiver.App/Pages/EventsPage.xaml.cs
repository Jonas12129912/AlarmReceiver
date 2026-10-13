using System.ComponentModel;
using AlarmReceiver.App.ViewModels;

namespace AlarmReceiver.App.Pages;

public partial class EventsPage : ContentPage
{
    private readonly EventsViewModel _vm;

    public EventsPage(EventsViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
        _vm.PropertyChanged += OnViewModelChanged;
    }

    /// <summary>Beim Öffnen des Reiters die neuesten Meldungen holen.</summary>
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

    /// <summary>Filterbereich geschlossen (Suchen, Filter löschen): Tastatur ausblenden.</summary>
    private async void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(EventsViewModel.ShowFilters) || _vm.ShowFilters || !TextEntry.IsFocused) return;
        await TextEntry.HideSoftInputAsync(CancellationToken.None);
        TextEntry.Unfocus();
    }
}
