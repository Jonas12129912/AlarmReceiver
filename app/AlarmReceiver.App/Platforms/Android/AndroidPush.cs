using Android.App;
using Android.Content;
using Android.Gms.Extensions;
using Android.OS;
using AlarmReceiver.App.Services;
using AlarmReceiver.AppContracts;
using AndroidX.Core.App;
using Firebase;
using Firebase.Messaging;

// Die Bindungen kennzeichnen GetToken/DeleteToken/OnNewToken als veraltet; laut Firebase sind sie der vorgesehene Weg.
#pragma warning disable CS0618, CS0672

namespace AlarmReceiver.App;

/// <summary>
/// Firebase Cloud Messaging. Verfügbar nur, wenn die App mit einer google-services.json gebaut wurde (siehe
/// docs/push.md). Firebase startet erst, wenn für eine Verbindung Push eingeschaltet wird (automatische Initialisierung
/// im Manifest abgeschaltet), und wird wieder abgeschaltet, sobald keine Verbindung Push mehr nutzt.
/// </summary>
public sealed class AndroidPushPlatform : IPushPlatform
{
    private static FirebaseApp? App
    {
        get
        {
            try
            {
                return FirebaseApp.GetApps(Platform.AppContext).FirstOrDefault() ?? FirebaseApp.InitializeApp(Platform.AppContext);
            }
            catch (Java.Lang.IllegalStateException)
            {
                return null;
            }
        }
    }

    public bool Available => App is not null;

    public string? ProjectId => App?.Options.ProjectId;

    public async Task<string> GetTokenAsync()
    {
        FirebaseMessaging.Instance.AutoInitEnabled = true;
        var token = await FirebaseMessaging.Instance.GetToken().AsAsync<Java.Lang.Object>();
        return token?.ToString() is { Length: > 0 } t ? t : throw new InvalidOperationException("Firebase hat kein Token geliefert.");
    }

    public async Task DisableAsync()
    {
        if (!Available) return;
        FirebaseMessaging.Instance.AutoInitEnabled = false;
        try
        {
            await FirebaseMessaging.Instance.DeleteToken().AsAsync<Java.Lang.Object>();
        }
        catch (Exception)
        {
            // ohne Netz: Token bleibt bei Firebase bestehen, der Dienst sendet ohnehin nicht mehr
        }
    }

    public async Task<bool> RequestPermissionAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return true;
        var status = await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.PostNotifications>);
        return status == PermissionStatus.Granted;
    }
}

/// <summary>Empfängt Push-Benachrichtigungen und neue Registrierungstoken von Firebase.</summary>
[Service(Exported = false)]
[IntentFilter(["com.google.firebase.MESSAGING_EVENT"])]
public sealed class PushMessagingService : FirebaseMessagingService
{
    public const string ChannelId = "alarme";
    public const string ExtraConnection = "alarmreceiver.connection";

    public override void OnNewToken(string token)
    {
        base.OnNewToken(token);
        // Registrierungen bei allen Diensten mit Push erneuern
        _ = Task.Run(async () =>
        {
            try
            {
                await MauiProgram.Services.GetRequiredService<PushManager>().RefreshAllAsync();
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("AlarmReceiver", $"Push-Registrierung nach neuem Token fehlgeschlagen: {ex.Message}");
            }
        });
    }

    public override void OnMessageReceived(RemoteMessage message)
    {
        base.OnMessageReceived(message);
        var data = message.Data.ToDictionary(kv => kv.Key, kv => kv.Value);
        // Firebase lässt etwa 10 s Zeit; Entschlüsseln und Anzeigen dauert nur Millisekunden.
        var push = MauiProgram.Services.GetRequiredService<PushManager>().OpenAsync(data).GetAwaiter().GetResult();
        if (push is null)
        {
            Android.Util.Log.Warn("AlarmReceiver", "Push-Benachrichtigung nicht lesbar (Verbindung entfernt oder Schlüssel unbekannt)");
            return;
        }
        Show(this, push);
    }

    /// <summary>Kanal für Alarme: hohe Wichtigkeit (Ton, Einblendung). Nicht stören umgehen kann der Nutzer in den Android-Einstellungen erlauben.</summary>
    public static void CreateChannel(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var channel = new NotificationChannel(ChannelId, "Alarme", NotificationImportance.High)
        {
            Description = "Alarmmeldungen der verbundenen AlarmReceiver (Überfall, Einbruch, Sabotage …)",
        };
        channel.EnableVibration(true);
        channel.EnableLights(true);
        channel.LightColor = Android.Graphics.Color.Red;
        channel.LockscreenVisibility = NotificationVisibility.Private;
        ((NotificationManager)context.GetSystemService(NotificationService)!).CreateNotificationChannel(channel);
    }

    private static void Show(Context context, ReceivedPush push)
    {
        CreateChannel(context);
        var m = push.Message;
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        intent.PutExtra(ExtraConnection, push.Connection.Id);
        var id = m.EventId != 0 ? (int)(m.EventId % int.MaxValue) : System.Environment.TickCount;
        var pending = PendingIntent.GetActivity(context, id, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        var server = m.ServerName ?? push.Connection.ServerName;
        var builder = new NotificationCompat.Builder(context, ChannelId);
        builder.SetSmallIcon(Resource.Drawable.btn_alert_white);
        builder.SetColor(m.Test ? unchecked((int)0xFF164194) : unchecked((int)0xFFDC2626));
        builder.SetContentTitle(m.Title);
        builder.SetContentText(m.Text);
        builder.SetSubText(server);
        builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(m.Text));
        builder.SetCategory(m.Test ? NotificationCompat.CategoryStatus : NotificationCompat.CategoryAlarm);
        builder.SetPriority(NotificationCompat.PriorityMax);
        builder.SetWhen(new DateTimeOffset(DateTime.SpecifyKind(m.TimeUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds());
        builder.SetShowWhen(true);
        builder.SetAutoCancel(true);
        builder.SetContentIntent(pending);
        var manager = NotificationManagerCompat.From(context);
        if (manager is null || !manager.AreNotificationsEnabled()) return; // Benachrichtigungen in Android abgeschaltet
        manager.Notify($"{push.Connection.Id}:{id}", id, builder.Build());
    }
}
