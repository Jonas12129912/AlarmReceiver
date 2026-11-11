using System.Security.Cryptography;
using System.Text.Json;
using AlarmReceiver.AppContracts;

namespace AlarmReceiver.App.Services;

/// <summary>Push-Dienst der Plattform (Android: Firebase Cloud Messaging).</summary>
public interface IPushPlatform
{
    /// <summary>Die App wurde mit einer Firebase-Konfiguration gebaut.</summary>
    bool Available { get; }

    /// <summary>Firebase-Projekt, mit dem die App gebaut wurde.</summary>
    string? ProjectId { get; }

    /// <summary>Holt (bzw. erzeugt) das Registrierungstoken; schaltet die automatische Initialisierung ein.</summary>
    Task<string> GetTokenAsync();

    /// <summary>Keine Verbindung nutzt mehr Push: Token löschen, Firebase nicht mehr von selbst starten.</summary>
    Task DisableAsync();

    /// <summary>Erlaubnis, Benachrichtigungen anzuzeigen (ab Android 13 erforderlich).</summary>
    Task<bool> RequestPermissionAsync();
}

/// <summary>Plattform ohne Push (Build ohne Firebase-Konfiguration, iOS vorerst).</summary>
public sealed class NoPushPlatform : IPushPlatform
{
    public bool Available => false;
    public string? ProjectId => null;
    public Task<string> GetTokenAsync() => throw new InvalidOperationException("Push ist in dieser App nicht verfügbar.");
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
    public bool Available => platform.Available;

    public string? ProjectId => platform.ProjectId;

    public static IReadOnlyList<AppPushType> TypesOf(ServerConnection c) => c.PushTypes is { Count: > 0 } t ? t : AppPush.DefaultTypes;

    /// <summary>Schaltet Push für die Verbindung ein bzw. ändert die Meldungsarten. Wirft <see cref="AppApiException"/> mit Klartext.</summary>
    public async Task<AppPushStatus> EnableAsync(ServerConnection c, IReadOnlyList<AppPushType> types, CancellationToken ct = default)
    {
        if (!platform.Available) throw new AppApiException("Diese App wurde ohne Firebase-Konfiguration gebaut und kann keine Push-Benachrichtigungen empfangen.");
        if (types.Count == 0) throw new AppApiException("Bitte mindestens eine Meldungsart wählen.");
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
        if (!platform.Available) return;
        foreach (var c in store.All.Where(c => c.PushEnabled && !c.Disconnected && c.PushHandle is not null).ToList())
        {
            try
            {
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
