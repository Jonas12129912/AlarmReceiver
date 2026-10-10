using AlarmReceiver.App.Pages;

namespace AlarmReceiver.App;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute("site", typeof(SiteDetailPage));
        Routing.RegisterRoute("scan", typeof(ScanPage));
        Routing.RegisterRoute("licenses", typeof(LicensesPage));
        Routing.RegisterRoute("license", typeof(LicenseTextPage));
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        // per Link (Kamera-App) gestartet: Kopplung jetzt ausführen
        _ = LinkHandler.ProcessPendingAsync();
    }
}
