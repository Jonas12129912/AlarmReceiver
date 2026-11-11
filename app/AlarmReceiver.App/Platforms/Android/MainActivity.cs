using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace AlarmReceiver.App;

/// <summary>
/// Öffnet auch Links „alarmreceiver://pair…“ (QR-Code mit der Kamera-App gescannt) und übergibt sie zur Kopplung,
/// sowie angetippte Push-Benachrichtigungen (Meldungen der betreffenden Verbindung).
/// </summary>
[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = AlarmReceiver.AppContracts.AppApi.LinkScheme, DataHost = "pair")]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        LinkHandler.Receive(Intent?.DataString);
        LinkHandler.ReceivePushTap(Intent?.GetStringExtra(PushMessagingService.ExtraConnection));
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        LinkHandler.Receive(intent?.DataString);
        LinkHandler.ReceivePushTap(intent?.GetStringExtra(PushMessagingService.ExtraConnection));
    }
}
