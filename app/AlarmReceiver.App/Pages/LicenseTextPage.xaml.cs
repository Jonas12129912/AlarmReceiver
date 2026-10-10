using AlarmReceiver.App.Models;

namespace AlarmReceiver.App.Pages;

/// <summary>Vollständiger Text einer Lizenz (SPDX-Kennung als Parameter „id“).</summary>
public partial class LicenseTextPage : ContentPage, IQueryAttributable
{
    public LicenseTextPage()
    {
        InitializeComponent();
    }

    public async void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("id", out var value) is false || value is not string id
            || !ThirdPartyNotices.AllLicenses.Contains(id))
            return;
        Title = id;
        try
        {
            TextLabel.Text = await ThirdPartyNotices.LoadTextAsync(id);
        }
        catch (Exception ex)
        {
            TextLabel.Text = $"Lizenztext nicht gefunden ({ex.Message}).";
        }
    }
}
