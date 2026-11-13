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
/// Firebase Cloud Messaging. Die App enthält keine Firebase-Konfiguration (keine google-services.json): Sie kommt vom
/// Dienst, wenn dort Push eingeschaltet wird (<see cref="Configure"/>), und wird für Neustarts gespeichert. Beim Start
/// des Prozesses – auch wenn Android ihn nur für eine eingehende Benachrichtigung startet – richtet
/// <see cref="InitializeStored"/> Firebase damit ein, bevor der <see cref="PushMessagingService"/> läuft. Sobald keine
/// Verbindung Push mehr nutzt, wird die Konfiguration wieder vergessen.
/// </summary>
public sealed class AndroidPushPlatform : IPushPlatform
{
    private const string Prefix = "push.firebase.";

    public bool Supported => true;

    public string? ProjectId => Current?.Options.ProjectId;

    private static FirebaseApp? Current => FirebaseApp.GetApps(Platform.AppContext).FirstOrDefault(a => a.Name == FirebaseApp.DefaultAppName);

    /// <summary>Beim Start des Prozesses (MainApplication.OnCreate): Firebase mit der gespeicherten Konfiguration einrichten.</summary>
    public static void InitializeStored(Context context)
    {
        if (Load() is not { } firebase) return;
        try
        {
            if (FirebaseApp.GetApps(context).Count == 0) FirebaseApp.InitializeApp(context, Options(firebase));
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("AlarmReceiver", $"Firebase nicht gestartet: {ex.Message}");
        }
    }

    public void Configure(AppPushFirebase firebase)
    {
        var current = Current;
        if (current is null || !Same(current.Options, firebase))
        {
            // anderes Projekt oder geänderte Werte: Firebase neu einrichten
            current?.Delete();
            FirebaseApp.InitializeApp(Platform.AppContext, Options(firebase));
        }
        Save(firebase);
    }

    private static FirebaseOptions Options(AppPushFirebase f) => new FirebaseOptions.Builder()
        .SetProjectId(f.ProjectId)
        .SetApplicationId(f.ApplicationId)
        .SetApiKey(f.ApiKey)
        .SetGcmSenderId(f.SenderId)
        .Build();

    private static bool Same(FirebaseOptions o, AppPushFirebase f) =>
        o.ProjectId == f.ProjectId && o.ApplicationId == f.ApplicationId && o.ApiKey == f.ApiKey && o.GcmSenderId == f.SenderId;

    private static AppPushFirebase? Load()
    {
        var values = new[] { "project", "app", "key", "sender" }.Select(k => Preferences.Get(Prefix + k, null)).ToArray();
        return values.All(v => !string.IsNullOrEmpty(v)) ? new AppPushFirebase(values[0]!, values[1]!, values[2]!, values[3]!) : null;
    }

    private static void Save(AppPushFirebase f)
    {
        Preferences.Set(Prefix + "project", f.ProjectId);
        Preferences.Set(Prefix + "app", f.ApplicationId);
        Preferences.Set(Prefix + "key", f.ApiKey);
        Preferences.Set(Prefix + "sender", f.SenderId);
    }

    private static void Forget()
    {
        foreach (var k in new[] { "project", "app", "key", "sender" }) Preferences.Remove(Prefix + k);
    }

    public async Task<string> GetTokenAsync()
    {
        if (Current is null) throw new InvalidOperationException("Firebase ist nicht eingerichtet.");
        FirebaseMessaging.Instance.AutoInitEnabled = true;
        var token = await FirebaseMessaging.Instance.GetToken().AsAsync<Java.Lang.Object>();
        return token?.ToString() is { Length: > 0 } t ? t : throw new InvalidOperationException("Firebase hat kein Token geliefert.");
    }

    public async Task DisableAsync()
    {
        Forget();
        if (Current is null) return;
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
