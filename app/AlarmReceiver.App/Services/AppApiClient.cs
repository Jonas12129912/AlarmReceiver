using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AlarmReceiver.AppContracts;

namespace AlarmReceiver.App.Services;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AppPairRequest))]
[JsonSerializable(typeof(AppPairResponse))]
[JsonSerializable(typeof(AppSession))]
[JsonSerializable(typeof(List<AppDashboardSummary>))]
[JsonSerializable(typeof(AppDashboard))]
[JsonSerializable(typeof(List<AppSiteStatus>))]
[JsonSerializable(typeof(AppSiteDetail))]
[JsonSerializable(typeof(AppEventPage))]
[JsonSerializable(typeof(AppPushStatus))]
[JsonSerializable(typeof(AppPushRegistration))]
[JsonSerializable(typeof(Problem))]
internal sealed partial class ApiJsonContext : JsonSerializerContext;

/// <summary>Fehlerantwort des Dienstes (Problem Details).</summary>
internal sealed record Problem(string? Title, string? Detail);

public sealed class AppApiException(string message, HttpStatusCode? status = null, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>Gerät vom Dienst abgewiesen: entfernt, gesperrt oder nach 180 Tagen gelöscht.</summary>
    public bool Unauthorized => Status == HttpStatusCode.Unauthorized;
}

/// <summary>Zugriff auf die App-API eines AlarmReceiver-Dienstes.</summary>
public sealed class AppApiClient(ConnectionStore store)
{
    private static readonly ConcurrentDictionary<string, HttpClient> Clients = new();

    public static string PinOf(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) =>
        Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    /// <summary>
    /// Mit Pin wird ausschließlich das angeheftete Dienstzertifikat akzeptiert (auch selbstsigniert); ohne Pin gilt die
    /// normale Zertifikatsprüfung (z. B. Reverse Proxy mit öffentlichem Zertifikat).
    /// </summary>
    private static HttpClient Client(string url, string? pin) => Clients.GetOrAdd($"{url}|{pin}", _ =>
    {
        var handler = new HttpClientHandler();
        if (pin is not null)
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null && PinOf(cert) == pin;
        return new HttpClient(handler)
        {
            BaseAddress = new Uri(url.TrimEnd('/') + AppApi.BasePath + "/"),
            Timeout = TimeSpan.FromSeconds(20),
        };
    });

    // ---------------------------------------------------------------- Kopplung

    public static async Task<AppPairResponse> PairAsync(AppPairingLink link, AppPairRequest request, CancellationToken ct = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "pair")
        {
            Content = JsonContent.Create(request, ApiJsonContext.Default.AppPairRequest),
        };
        return await SendAsync(Client(link.Url, link.Pin), message, ApiJsonContext.Default.AppPairResponse, ct);
    }

    /// <summary>Meldet dieses Gerät beim Dienst ab (beim Löschen der Verbindung).</summary>
    public async Task UnpairAsync(ServerConnection c, CancellationToken ct = default)
    {
        using var message = await AuthorizedAsync(c, HttpMethod.Delete, "me");
        using var response = await SendRawAsync(Client(c.Url, c.Pin), message, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Unauthorized)
            throw await ErrorAsync(response, ct);
    }

    // ---------------------------------------------------------------- Abfragen

    public Task<AppSession> SessionAsync(ServerConnection c, CancellationToken ct = default) =>
        GetAsync(c, "me", ApiJsonContext.Default.AppSession, ct);

    public Task<List<AppDashboardSummary>> DashboardsAsync(ServerConnection c, CancellationToken ct = default) =>
        GetAsync(c, "dashboards", ApiJsonContext.Default.ListAppDashboardSummary, ct);

    public Task<AppDashboard> DashboardAsync(ServerConnection c, int id, CancellationToken ct = default) =>
        GetAsync(c, $"dashboards/{id}", ApiJsonContext.Default.AppDashboard, ct);

    public Task<List<AppSiteStatus>> SitesAsync(ServerConnection c, CancellationToken ct = default) =>
        GetAsync(c, "sites", ApiJsonContext.Default.ListAppSiteStatus, ct);

    public Task<AppSiteDetail> SiteAsync(ServerConnection c, int id, CancellationToken ct = default) =>
        GetAsync(c, $"sites/{id}", ApiJsonContext.Default.AppSiteDetail, ct);

    public Task<AppEventPage> EventsAsync(ServerConnection c, EventFilter filter, long? before, int take = 50,
        CancellationToken ct = default) =>
        GetAsync(c, $"events?{filter.Query()}&take={take}" + (before is { } b ? $"&before={b}" : ""), ApiJsonContext.Default.AppEventPage, ct);

    // ---------------------------------------------------------------- Push

    /// <summary>Hinweis für Dienste vor Version 1.0.8 (ohne Push-Schnittstelle).</summary>
    public const string PushNotSupported = "Dieser AlarmReceiver kennt noch keine Push-Benachrichtigungen – dafür muss der Dienst auf Version 1.0.8 oder neuer aktualisiert werden.";

    public async Task<AppPushStatus> PushStatusAsync(ServerConnection c, CancellationToken ct = default)
    {
        try
        {
            return await GetAsync(c, "push", ApiJsonContext.Default.AppPushStatus, ct);
        }
        catch (AppApiException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                                         || (ex.Status is { } st && (int)st < 300 && ex.InnerException is JsonException or NotSupportedException))
        {
            throw new AppApiException(PushNotSupported, ex.Status, ex);
        }
    }

    public async Task<AppPushStatus> RegisterPushAsync(ServerConnection c, AppPushRegistration registration, CancellationToken ct = default)
    {
        using var message = await AuthorizedAsync(c, HttpMethod.Put, "push");
        message.Content = JsonContent.Create(registration, ApiJsonContext.Default.AppPushRegistration);
        try
        {
            return await SendAsync(Client(c.Url, c.Pin), message, ApiJsonContext.Default.AppPushStatus, ct);
        }
        catch (AppApiException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new AppApiException(PushNotSupported, ex.Status, ex);
        }
    }

    public async Task UnregisterPushAsync(ServerConnection c, CancellationToken ct = default)
    {
        using var message = await AuthorizedAsync(c, HttpMethod.Delete, "push");
        using var response = await SendRawAsync(Client(c.Url, c.Pin), message, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Unauthorized) throw await ErrorAsync(response, ct);
    }

    public async Task TestPushAsync(ServerConnection c, CancellationToken ct = default)
    {
        using var message = await AuthorizedAsync(c, HttpMethod.Post, "push/test");
        using var response = await SendRawAsync(Client(c.Url, c.Pin), message, ct);
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, ct);
    }

    private async Task<T> GetAsync<T>(ServerConnection c, string path, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using var message = await AuthorizedAsync(c, HttpMethod.Get, path);
        try
        {
            var result = await SendAsync(Client(c.Url, c.Pin), message, type, ct);
            if (c.Disconnected)
            {
                c.Disconnected = false;
                store.Save();
            }
            return result;
        }
        catch (AppApiException ex) when (ex.Unauthorized)
        {
            if (!c.Disconnected)
            {
                c.Disconnected = true;
                store.Save();
            }
            throw new AppApiException("Der Dienst hat die Verbindung getrennt (Gerät entfernt, Zugang gesperrt oder lange nicht genutzt). Bitte neu verbinden.",
                HttpStatusCode.Unauthorized, ex);
        }
    }

    private static async Task<HttpRequestMessage> AuthorizedAsync(ServerConnection c, HttpMethod method, string path)
    {
        var token = await ConnectionStore.TokenAsync(c)
                    ?? throw new AppApiException("Für diese Verbindung ist kein Schlüssel gespeichert. Bitte neu verbinden.", HttpStatusCode.Unauthorized);
        var message = new HttpRequestMessage(method, path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return message;
    }

    private static async Task<T> SendAsync<T>(HttpClient client, HttpRequestMessage message, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using var response = await SendRawAsync(client, message, ct);
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, ct);
        try
        {
            return await response.Content.ReadFromJsonAsync(type, ct)
                   ?? throw new AppApiException("Leere Antwort des Dienstes.", response.StatusCode);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // z. B. 204 ohne Inhalt oder eine HTML-Seite eines vorgeschalteten Proxys statt der App-API
            throw new AppApiException(
                $"Unerwartete Antwort von {client.BaseAddress?.Authority} – ist die Adresse die des AlarmReceivers (App-Port bzw. Reverse Proxy)?",
                response.StatusCode, ex);
        }
    }

    private static async Task<HttpResponseMessage> SendRawAsync(HttpClient client, HttpRequestMessage message, CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(message, ct);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException || ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new AppApiException("Das Zertifikat des Dienstes wird nicht akzeptiert.", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new AppApiException($"Dienst nicht erreichbar ({client.BaseAddress?.Authority}).", inner: ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new AppApiException($"Zeitüberschreitung bei {client.BaseAddress?.Authority}.", inner: ex);
        }
    }

    private static async Task<AppApiException> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Problem? problem = null;
        try
        {
            problem = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.Problem, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
        }
        var text = problem?.Detail ?? problem?.Title ?? response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Nicht angemeldet.",
            HttpStatusCode.NotFound => "Nicht gefunden.",
            HttpStatusCode.TooManyRequests => "Zu viele Anfragen, bitte kurz warten.",
            _ => $"Fehler des Dienstes ({(int)response.StatusCode}).",
        };
        return new AppApiException(text, response.StatusCode);
    }
}
