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

    /// <summary>
    /// Benachrichtigungskanäle. Ton und Audio-Nutzung eines Kanals lassen sich nach dem Anlegen nicht mehr ändern; deshalb
    /// je Tonwahl (<see cref="PushSoundMode"/>) ein eigener Kanal. Töne wie in der Weboberfläche: Sirene für Alarme,
    /// drei kurze hohe Töne für Zeitfensterverletzungen (tools/render-alarm-sounds.py).
    /// </summary>
    private static readonly (string Id, string Name, string Description, string? Sound, bool AlarmVolume)[] Channels =
    [
        ("alarm_ton", "Alarme", "Alarmmeldungen mit Alarmton (Sirene wie in der Weboberfläche)", "alarm_siren", false),
        ("alarm_wecker", "Alarme (auch bei lautlos)", "Alarmmeldungen mit Alarmton über die Weckerlautstärke – klingelt auch, wenn das Telefon lautlos ist", "alarm_siren", true),
        ("zeitfenster_ton", "Zeitfensterverletzungen", "Zeitfensterverletzungen mit eigenem Ton (wie in der Weboberfläche)", "alarm_arm", false),
        ("zeitfenster_wecker", "Zeitfensterverletzungen (auch bei lautlos)", "Zeitfensterverletzungen über die Weckerlautstärke – klingelt auch, wenn das Telefon lautlos ist", "alarm_arm", true),
        ("alarm_stumm", "Alarme (stumm)", "Alarmmeldungen ohne Ton, nur Anzeige und Vibration", null, false),
    ];

    /// <summary>Kanal der Version 1.0.2 vor Einführung der Töne; wird entfernt.</summary>
    private const string LegacyChannel = "alarme";

    public static void CreateChannels(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var manager = (NotificationManager)context.GetSystemService(NotificationService)!;
        if (manager.GetNotificationChannel(LegacyChannel) is not null) manager.DeleteNotificationChannel(LegacyChannel);
        foreach (var c in Channels)
        {
            var channel = new NotificationChannel(c.Id, c.Name, NotificationImportance.High) { Description = c.Description };
            if (c.Sound is { } sound)
            {
                var uri = Android.Net.Uri.Parse($"android.resource://{context.PackageName}/raw/{sound}");
                var attributes = new Android.Media.AudioAttributes.Builder()
                    .SetContentType(Android.Media.AudioContentType.Sonification)!
                    .SetUsage(c.AlarmVolume ? Android.Media.AudioUsageKind.Alarm : Android.Media.AudioUsageKind.NotificationEvent)!
                    .Build();
                channel.SetSound(uri, attributes);
            }
            else
            {
                channel.SetSound(null, null);
            }
            channel.EnableVibration(true);
            channel.SetVibrationPattern([0, 500, 250, 500, 250, 500]);
            channel.EnableLights(true);
            channel.LightColor = Android.Graphics.Color.Red;
            channel.LockscreenVisibility = NotificationVisibility.Private;
            manager.CreateNotificationChannel(channel);
        }
    }

    private static string ChannelFor(AppPushMessage m) => PushSettings.SoundMode switch
    {
        PushSoundMode.Silent => "alarm_stumm",
        var mode => (m.Type == AppPushType.ArmWindow ? "zeitfenster_" : "alarm_") + (mode == PushSoundMode.AlarmVolume ? "wecker" : "ton"),
    };

    private static void Show(Context context, ReceivedPush push)
    {
        CreateChannels(context);
        var m = push.Message;
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        intent.PutExtra(ExtraConnection, push.Connection.Id);
        var id = m.EventId != 0 ? (int)(m.EventId % int.MaxValue) : System.Environment.TickCount;
        var pending = PendingIntent.GetActivity(context, id, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        var server = m.ServerName ?? push.Connection.ServerName;
        var builder = new NotificationCompat.Builder(context, ChannelFor(m));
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
