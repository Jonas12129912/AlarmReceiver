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
}
