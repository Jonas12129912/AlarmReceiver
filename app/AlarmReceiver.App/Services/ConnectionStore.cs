using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlarmReceiver.App.Services;

/// <summary>Verbindung zu einem AlarmReceiver-Dienst. Der Geräteschlüssel liegt getrennt im geschützten Speicher.</summary>
public sealed class ServerConnection
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Öffentliche Basis-URL ohne „/app/v1“.</summary>
    public string Url { get; set; } = "";

    /// <summary>Angeheftetes Dienstzertifikat (SPKI-SHA-256, Base64); null = normale Zertifikatsprüfung.</summary>
    public string? Pin { get; set; }

    public string InstanceId { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int DeviceId { get; set; }
    public DateTime AddedUtc { get; set; }

    /// <summary>Der Dienst hat das Gerät abgewiesen (entfernt, gesperrt oder nach 180 Tagen gelöscht).</summary>
    public bool Disconnected { get; set; }

    /// <summary>Push-Benachrichtigungen für diese Verbindung eingeschaltet (beim Dienst registriert).</summary>
    public bool PushEnabled { get; set; }

    /// <summary>Gewählte Meldungsarten; null = Voreinstellung.</summary>
    public List<AlarmReceiver.AppContracts.AppPushType>? PushTypes { get; set; }

    /// <summary>Zufällige Kennung dieser Verbindung in den Push-Benachrichtigungen.</summary>
    public string? PushHandle { get; set; }

    /// <summary>Letzter Fehler beim Registrieren bzw. Meldung des Dienstes zur Zustellung.</summary>
    public string? PushProblem { get; set; }

    [JsonIgnore]
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Authority : Url;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(List<ServerConnection>))]
internal sealed partial class StoreJsonContext : JsonSerializerContext;

/// <summary>Gespeicherte Verbindungen und die aktive Verbindung.</summary>
public sealed class ConnectionStore
{
    private const string ListKey = "connections", ActiveKey = "activeConnection";
    private readonly List<ServerConnection> _connections;

    public ConnectionStore()
    {
        try
        {
            _connections = JsonSerializer.Deserialize(Preferences.Get(ListKey, "[]"), StoreJsonContext.Default.ListServerConnection) ?? [];
        }
        catch (JsonException)
        {
            _connections = [];
        }
    }

    /// <summary>Verbindungen hinzugefügt, entfernt, gewechselt oder geändert.</summary>
    public event Action? Changed;

    public IReadOnlyList<ServerConnection> All => _connections;

    public ServerConnection? Active =>
        _connections.FirstOrDefault(c => c.Id == Preferences.Get(ActiveKey, "")) ?? _connections.FirstOrDefault();

    public static Task<string?> TokenAsync(ServerConnection c) => SecureStorage.Default.GetAsync(TokenKey(c));

    public async Task AddAsync(ServerConnection connection, string token)
    {
        await SecureStorage.Default.SetAsync(TokenKey(connection), token);
        _connections.Add(connection);
        Preferences.Set(ActiveKey, connection.Id);
        Save();
    }

    public void Remove(ServerConnection connection)
    {
        SecureStorage.Default.Remove(TokenKey(connection));
        SecureStorage.Default.Remove(PushKeyName(connection));
        _connections.RemoveAll(c => c.Id == connection.Id);
        if (Preferences.Get(ActiveKey, "") == connection.Id) Preferences.Remove(ActiveKey);
        Save();
    }

    public void SetActive(ServerConnection connection)
    {
        Preferences.Set(ActiveKey, connection.Id);
        Changed?.Invoke();
    }

    /// <summary>Geänderte Angaben einer Verbindung speichern.</summary>
    public void Save()
    {
        Preferences.Set(ListKey, JsonSerializer.Serialize(_connections, StoreJsonContext.Default.ListServerConnection));
        Changed?.Invoke();
    }

    private static string TokenKey(ServerConnection c) => $"token.{c.Id}";

    private static string PushKeyName(ServerConnection c) => $"pushkey.{c.Id}";

    /// <summary>Schlüssel für den Inhalt der Push-Benachrichtigungen dieser Verbindung; wird beim ersten Abruf erzeugt.</summary>
    public static async Task<byte[]> PushKeyAsync(ServerConnection c, bool create)
    {
        if (await SecureStorage.Default.GetAsync(PushKeyName(c)) is { Length: > 0 } stored) return Convert.FromBase64String(stored);
        if (!create) return [];
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(AlarmReceiver.AppContracts.AppPush.KeyLength);
        await SecureStorage.Default.SetAsync(PushKeyName(c), Convert.ToBase64String(key));
        return key;
    }

    /// <summary>Verbindung zu einer Push-Benachrichtigung (über die Kennung in der Benachrichtigung).</summary>
    public ServerConnection? ByPushHandle(string? handle) =>
        handle is null ? null : _connections.FirstOrDefault(c => c.PushHandle == handle);
}
