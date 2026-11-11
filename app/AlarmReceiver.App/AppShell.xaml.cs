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
        Routing.RegisterRoute("push", typeof(PushPage));
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        // per Link (Kamera-App) bzw. Push-Benachrichtigung gestartet: jetzt ausführen
        _ = LinkHandler.ProcessPendingAsync();
        // Push-Registrierungen auffrischen (Token kann sich geändert haben; der Dienst löscht lange ungenutzte Geräte)
        _ = Task.Run(() => MauiProgram.Services.GetRequiredService<Services.PushManager>().RefreshAllAsync());
    }
}
