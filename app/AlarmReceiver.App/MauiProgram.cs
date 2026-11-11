using AlarmReceiver.App.Pages;
using AlarmReceiver.App.Services;
using AlarmReceiver.App.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;
using ZXing.Net.Maui.Controls;

namespace AlarmReceiver.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseBarcodeReader()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            })
            .ConfigureLifecycleEvents(events =>
            {
#if IOS
                // Link „alarmreceiver://pair…“ (QR-Code mit der Kamera-App gescannt)
                events.AddiOS(ios => ios
                    .SceneOpenUrl((_, contexts) => LinkHandler.Receive(contexts.AnyObject is UIKit.UIOpenUrlContext c ? c.Url.AbsoluteString : null))
                    .SceneWillConnect((_, _, options) => LinkHandler.Receive(options.UrlContexts?.AnyObject is UIKit.UIOpenUrlContext c ? c.Url.AbsoluteString : null)));
#endif
            });

        builder.Services.AddSingleton<ConnectionStore>();
        builder.Services.AddSingleton<AppApiClient>();
        builder.Services.AddSingleton<PairingService>();
#if ANDROID
        builder.Services.AddSingleton<IPushPlatform, AndroidPushPlatform>();
#else
        builder.Services.AddSingleton<IPushPlatform, NoPushPlatform>();
#endif
        builder.Services.AddSingleton<PushManager>();

        builder.Services.AddTransient<OverviewViewModel>().AddTransient<OverviewPage>();
        builder.Services.AddTransient<EventsViewModel>().AddTransient<EventsPage>();
        builder.Services.AddTransient<SitesViewModel>().AddTransient<SitesPage>();
        builder.Services.AddTransient<SiteDetailViewModel>().AddTransient<SiteDetailPage>();
        builder.Services.AddTransient<ConnectionsViewModel>().AddTransient<ConnectionsPage>();
        builder.Services.AddTransient<ScanPage>();
        builder.Services.AddTransient<PushViewModel>().AddTransient<PushPage>();
        builder.Services.AddTransient<LicensesPage>().AddTransient<LicenseTextPage>();

#if DEBUG
        builder.Logging.AddDebug();
#endif

        var app = builder.Build();
        Services = app.Services;
        return app;
    }

    /// <summary>Für Stellen ohne Konstruktorinjektion (Link-Verarbeitung, gemeinsame Befehle).</summary>
    public static IServiceProvider Services { get; private set; } = default!;
}
