using System.Security.Cryptography;
using System.Text.Json;
using AlarmReceiver.AppContracts;

namespace AlarmReceiver.App.Services;

/// <summary>
/// Push-Dienst der Plattform (Android: Firebase Cloud Messaging). Die App enthält keine Firebase-Konfiguration; sie
/// kommt vom Dienst, wenn Push eingeschaltet wird, und gilt dann für die ganze Installation (ein Firebase-Projekt).
/// </summary>
public interface IPushPlatform
{
    /// <summary>Die Plattform kann Push empfangen.</summary>
    bool Supported { get; }

    /// <summary>Firebase-Projekt, mit dem Firebase gerade eingerichtet ist; null = noch keins.</summary>
    string? ProjectId { get; }

    /// <summary>Richtet Firebase mit der Konfiguration des Dienstes ein (bzw. stellt auf sie um) und merkt sie sich für Neustarts.</summary>
    void Configure(AppPushFirebase firebase);

    /// <summary>Holt (bzw. erzeugt) das Registrierungstoken; schaltet die automatische Initialisierung ein.</summary>
    Task<string> GetTokenAsync();

    /// <summary>Keine Verbindung nutzt mehr Push: Token löschen, Firebase nicht mehr von selbst starten, Konfiguration vergessen.</summary>
    Task DisableAsync();

    /// <summary>Erlaubnis, Benachrichtigungen anzuzeigen (ab Android 13 erforderlich).</summary>
    Task<bool> RequestPermissionAsync();
}

/// <summary>Plattform ohne Push (iOS vorerst).</summary>
public sealed class NoPushPlatform : IPushPlatform
{
    public bool Supported => false;
    public string? ProjectId => null;
    public void Configure(AppPushFirebase firebase) => throw new InvalidOperationException("Push ist auf diesem Gerät nicht verfügbar.");
    public Task<string> GetTokenAsync() => throw new InvalidOperationException("Push ist auf diesem Gerät nicht verfügbar.");
    public Task DisableAsync() => Task.CompletedTask;
    public Task<bool> RequestPermissionAsync() => Task.FromResult(false);
}

/// <summary>Ton der Push-Benachrichtigungen (gilt für alle Dienste).</summary>
public enum PushSoundMode
{
    /// <summary>Alarmton über die Benachrichtigungslautstärke (bei lautlos stumm).</summary>
    Sound,

    /// <summary>Alarmton über die Weckerlautstärke: klingelt auch, wenn das Telefon lautlos ist.</summary>
    AlarmVolume,

    /// <summary>Kein Ton, nur Anzeige und Vibration.</summary>
    Silent,
}

public static class PushSettings
{
    private const string Key = "push.soundMode";

    public static PushSoundMode SoundMode
    {
        get => Enum.TryParse<PushSoundMode>(Preferences.Get(Key, nameof(PushSoundMode.Sound)), out var m) ? m : PushSoundMode.Sound;
        set => Preferences.Set(Key, value.ToString());
    }
}

/// <summary>Eine empfangene, entschlüsselte Push-Benachrichtigung.</summary>
public sealed record ReceivedPush(ServerConnection Connection, AppPushMessage Message);

/// <summary>
/// Push-Benachrichtigungen je Verbindung: beim Dienst registrieren (Token, Geräteschlüssel, Meldungsarten), abmelden,
/// nach einem neuen Token alle Registrierungen erneuern und empfangene Benachrichtigungen entschlüsseln.
/// </summary>
public sealed class PushManager(ConnectionStore store, AppApiClient api, IPushPlatform platform)
{
    public const string NoAppConfiguration =
        "Der Dienst liefert keine Firebase-Konfiguration für die App. Ein Administrator muss unter Administration → App die google-services.json hochladen (falls das Feld dort fehlt, zuerst den Dienst aktualisieren).";

    public bool Supported => platform.Supported;

    public static IReadOnlyList<AppPushType> TypesOf(ServerConnection c) => c.PushTypes is { Count: > 0 } t ? t : AppPush.DefaultTypes;

    /// <summary>
    /// Hinweis, warum Push mit diesem Dienst nicht geht (Stand vom Dienst); null = möglich. Eine Installation kann nur ein
    /// Firebase-Projekt nutzen – das der Dienste, für die Push bereits eingeschaltet ist.
    /// </summary>
    public string? Obstacle(ServerConnection c, AppPushStatus s)
    {
        if (!s.ServerReady) return "Der Dienst ist nicht für Push eingerichtet. Ein Administrator kann das unter Administration → App nachholen.";
        if (s.Firebase is not { } f) return NoAppConfiguration;
        if (platform.ProjectId is { } current && current != f.ProjectId
            && store.All.FirstOrDefault(x => x.Id != c.Id && x.PushEnabled) is { } other)
            return $"Diese App nutzt für Push bereits das Firebase-Projekt „{current}“ (Dienst „{other.ServerName}“), dieser Dienst „{f.ProjectId}“. "
                + "Eine Installation kann nur ein Projekt nutzen – dafür Push bei den anderen Diensten ausschalten.";
        return null;
    }

    /// <summary>Holt die Firebase-Konfiguration vom Dienst und richtet Firebase damit ein. Wirft <see cref="AppApiException"/> mit Klartext.</summary>
    private async Task ConfigureFromAsync(ServerConnection c, CancellationToken ct)
    {
        var s = await api.PushStatusAsync(c, ct);
        if (Obstacle(c, s) is { } obstacle) throw new AppApiException(obstacle);
        try
        {
            platform.Configure(s.Firebase!);
        }
        catch (Exception ex) when (ex is not AppApiException)
        {
            throw new AppApiException("Firebase ließ sich mit der Konfiguration des Dienstes nicht starten: " + ex.Message, inner: ex);
        }
    }

    /// <summary>Schaltet Push für die Verbindung ein bzw. ändert die Meldungsarten. Wirft <see cref="AppApiException"/> mit Klartext.</summary>
    public async Task<AppPushStatus> EnableAsync(ServerConnection c, IReadOnlyList<AppPushType> types, CancellationToken ct = default)
    {
        if (!platform.Supported) throw new AppApiException("Push-Benachrichtigungen sind auf diesem Gerät nicht verfügbar.");
        if (types.Count == 0) throw new AppApiException("Bitte mindestens eine Meldungsart wählen.");
        await ConfigureFromAsync(c, ct);
        if (!await platform.RequestPermissionAsync())
            throw new AppApiException("Benachrichtigungen sind für die App nicht erlaubt. Bitte in den Android-Einstellungen unter Apps → AlarmReceiver → Benachrichtigungen erlauben.");
        c.PushHandle ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var status = await RegisterAsync(c, types, ct);
        c.PushEnabled = true;
        c.PushTypes = [.. types];
        c.PushProblem = status.Problem;
        store.Save();
        return status;
    }

    /// <summary>Schaltet Push für die Verbindung aus (beim Dienst abmelden, soweit erreichbar).</summary>
    public async Task DisableAsync(ServerConnection c, CancellationToken ct = default)
    {
        try
        {
            await api.UnregisterPushAsync(c, ct);
        }
        finally
        {
            c.PushEnabled = false;
            c.PushProblem = null;
            store.Save();
            if (!store.All.Any(x => x.PushEnabled)) await platform.DisableAsync();
        }
    }

    private async Task<AppPushStatus> RegisterAsync(ServerConnection c, IReadOnlyList<AppPushType> types, CancellationToken ct)
    {
        string token;
        try
        {
            token = await platform.GetTokenAsync();
        }
        catch (Exception ex) when (ex is not AppApiException)
        {
            throw new AppApiException("Registrierung bei Firebase fehlgeschlagen (Google-Play-Dienste vorhanden und Internet erreichbar?): " + ex.Message, inner: ex);
        }
        var key = await ConnectionStore.PushKeyAsync(c, create: true);
        return await api.RegisterPushAsync(c, new AppPushRegistration(AppPush.ProviderFcm, platform.ProjectId ?? "", token,
            Convert.ToBase64String(key), c.PushHandle!, [.. types]), ct);
    }

    /// <summary>
    /// Erneuert die Registrierung aller Verbindungen mit Push (nach neuem Token und beim Start der App, damit der Dienst
    /// das Gerät nicht als ungenutzt löscht). Fehler werden je Verbindung vermerkt, nicht geworfen.
    /// </summary>
    public async Task RefreshAllAsync(CancellationToken ct = default)
    {
        if (!platform.Supported) return;
        foreach (var c in store.All.Where(c => c.PushEnabled && !c.Disconnected && c.PushHandle is not null).ToList())
        {
            try
            {
                // Konfiguration jedes Mal vom Dienst: nach dem Update von einer App mit eingebauter Konfiguration
                // (bis 1.0.2) und wenn der Betreiber sie ersetzt hat.
                await ConfigureFromAsync(c, ct);
                var status = await RegisterAsync(c, TypesOf(c), ct);
                c.PushProblem = status.Problem;
            }
            catch (AppApiException ex)
            {
                c.PushProblem = ex.Message;
            }
        }
        store.Save();
    }

    public Task TestAsync(ServerConnection c, CancellationToken ct = default) => api.TestPushAsync(c, ct);

    /// <summary>Entschlüsselt eine empfangene Benachrichtigung; null bei unbekannter Verbindung oder unlesbarem Inhalt.</summary>
    public async Task<ReceivedPush?> OpenAsync(IReadOnlyDictionary<string, string> data)
    {
        var c = store.ByPushHandle(data.GetValueOrDefault(AppPushCrypto.FieldHandle));
        if (c is null || !c.PushEnabled) return null;
        var key = await ConnectionStore.PushKeyAsync(c, create: false);
        if (key.Length == 0 || AppPushCrypto.Open(key, data) is not { } plain) return null;
        try
        {
            return JsonSerializer.Deserialize(plain, AppPushJsonContext.Default.AppPushMessage) is { } m ? new ReceivedPush(c, m) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
