using AlarmReceiver.App.Models;

namespace AlarmReceiver.App.Pages;

/// <summary>Lizenz der App, verwendete Fremdkomponenten und deren Lizenztexte.</summary>
public partial class LicensesPage : ContentPage
{
    public LicensesPage()
    {
        InitializeComponent();
        BindingContext = ThirdPartyNotices.App;
        BindableLayout.SetItemsSource(ComponentList, ThirdPartyNotices.Components);
        BindableLayout.SetItemsSource(LicenseList, ThirdPartyNotices.AllLicenses);
    }

    private async void OnLicenseClicked(object? sender, EventArgs e)
    {
        if (sender is Button { Text: { } id })
            await Shell.Current.GoToAsync($"license?id={Uri.EscapeDataString(id)}");
    }
}
