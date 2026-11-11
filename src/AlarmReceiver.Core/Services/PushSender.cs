using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlarmReceiver.AppContracts;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Versendet Push-Benachrichtigungen aus der Warteschlange über Firebase Cloud Messaging (HTTP v1). Der Inhalt wird je
/// Gerät mit dessen Schlüssel verschlüsselt (<see cref="AppPushCrypto"/>); Firebase sieht nur das Chiffrat. Wiederholung
/// wie bei E-Mail und SMS, aber höchstens <see cref="GiveUpAfter"/> lang – ein späterer Alarm-Push nützt niemandem mehr.
/// Meldet Firebase das Gerät als nicht mehr registriert bzw. zu einem anderen Projekt gehörig, wird es abgemeldet.
/// </summary>
public sealed class PushSender(
    IDbContextFactory<AlarmDbContext> dbFactory,
    PushService push,
    ISecretProtector protector,
    TimeProvider time,
    LiveUpdates live,
    ILogger<PushSender> logger,
    HttpMessageHandler? handler = null) : BackgroundService
{
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(1);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    public const string SendUrl = "https://fcm.googleapis.com/v1/projects/{0}/messages:send";
    private const string NotConfiguredError = "Push ist nicht eingerichtet (kein Firebase-Dienstkonto unter Administration → App).";

    private readonly SemaphoreSlim _wake = new(0);
    private readonly HttpClient _http = handler is null
        ? new HttpClient { Timeout = RequestTimeout }
        : new HttpClient(handler, disposeHandler: false) { Timeout = RequestTimeout };
    private (string ClientEmail, string Token, DateTimeOffset Expires)? _accessToken;

    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        live.EventStored += _ => Wake();
        push.ConfigurationChanged += () =>
        {
            _accessToken = null;
            Wake();
        };
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOutboxAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Fehler beim Push-Versand");
            }
            await _wake.WaitAsync(await NextWaitAsync(stoppingToken), stoppingToken);
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }

    private async Task<TimeSpan> NextWaitAsync(CancellationToken ct)
    {
        var max = TimeSpan.FromSeconds(10);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            return await OutboxQueue.NextWaitAsync(db, NotificationChannel.Push, time.GetUtcNow().UtcDateTime, max, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Nächster Versandzeitpunkt nicht ermittelbar");
            return max;
        }
    }

    /// <summary>Ein Versanddurchlauf über die fälligen Benachrichtigungen (öffentlich für Tests).</summary>
    public async Task ProcessOutboxAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var due = await OutboxQueue.Due(db, NotificationChannel.Push, now).Take(50).ToListAsync(ct);
        if (due.Count == 0) return;

        var expired = due.Where(o => now - o.CreatedUtc >= GiveUpAfter).ToList();
        foreach (var o in expired)
            Abandon(o, $"Nicht innerhalb von {GiveUpAfter.TotalMinutes:0} Minuten zustellbar – verworfen. {o.LastError}".Trim());
        if (expired.Count > 0) await db.SaveChangesAsync(ct);
        due = due.Where(o => !o.Abandoned).ToList();
        if (due.Count == 0) return;

        FcmServiceAccount? account;
        try
        {
            account = await push.GetAccountAsync(ct);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            foreach (var o in due) OutboxQueue.RecordFailure(o, "Firebase-Dienstkonto nicht lesbar (Schlüssel geändert?) – bitte neu hochladen.", false, now);
            await db.SaveChangesAsync(ct);
            return;
        }
        if (account is null)
        {
            foreach (var o in due) Abandon(o, NotConfiguredError);
            await db.SaveChangesAsync(ct);
            return;
        }

        var ids = due.Select(o => PushPlanner.DeviceIdOf(o.Recipient)).OfType<int>().Distinct().ToList();
        var devices = await db.AppDevices.Include(d => d.User).Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        var appEnabled = await db.Settings.AnyAsync(s => s.Key == "app.enabled" && s.Value == "1", ct);
        string? configProblem = null;

        foreach (var o in due)
        {
            var device = PushPlanner.DeviceIdOf(o.Recipient) is { } id ? devices.GetValueOrDefault(id) : null;
            if (!appEnabled) Abandon(o, "Die App-Funktion ist ausgeschaltet.");
            else if (device?.PushToken is null || device.PushKey is null || device.PushHandle is null)
                Abandon(o, "Gerät nicht mehr verbunden bzw. Push dort ausgeschaltet.");
            else if (device.User is not { Enabled: true, AppAccessAllowed: true }) Abandon(o, "Benutzer gesperrt bzw. App nicht freigegeben.");
            else if (device.PushProjectId != account.ProjectId)
                Abandon(o, $"Die App gehört zum Firebase-Projekt „{device.PushProjectId}“, der Dienst ist für „{account.ProjectId}“ eingerichtet.");
            else if (configProblem is not null) OutboxQueue.RecordFailure(o, configProblem, false, now);
            else
            {
                var result = await SendAsync(account, device, o, ct);
                switch (result.Outcome)
                {
                    case Outcome.Sent:
                        o.SentUtc = time.GetUtcNow().UtcDateTime;
                        o.Attempts++;
                        o.LastError = null;
                        o.SentVia = "Firebase";
                        logger.LogInformation("Push an {Recipient} versendet", o.Recipient);
                        break;
                    case Outcome.DeviceGone:
                        logger.LogWarning("Push an {Recipient}: {Error} – Gerät abgemeldet", o.Recipient, result.Error);
                        PushService.Clear(device);
                        device.PushProblem = Cut(result.Error, 500);
                        o.Attempts++;
                        Abandon(o, result.Error!);
                        break;
                    case Outcome.Permanent:
                        logger.LogWarning("Push an {Recipient} abgewiesen: {Error}", o.Recipient, result.Error);
                        device.PushProblem = Cut(result.Error, 500);
                        o.Attempts++;
                        Abandon(o, result.Error!);
                        break;
                    case Outcome.ConfigProblem:
                        // gilt für alle weiteren in diesem Durchlauf (Dienstkonto bzw. Berechtigung)
                        logger.LogWarning("Push-Versand: {Error}", result.Error);
                        configProblem = result.Error;
                        OutboxQueue.RecordFailure(o, result.Error!, false, now);
                        break;
                    default:
                        logger.LogWarning("Push an {Recipient} fehlgeschlagen: {Error}", o.Recipient, result.Error);
                        OutboxQueue.RecordFailure(o, result.Error!, false, now);
                        break;
                }
            }
            if (o.SentUtc is null && !o.Abandoned && time.GetUtcNow().UtcDateTime - o.CreatedUtc >= GiveUpAfter) o.Abandoned = true;
            await db.SaveChangesAsync(ct);
        }
    }

    private static void Abandon(NotificationOutbox o, string error)
    {
        o.Abandoned = true;
        o.Attempts = Math.Max(o.Attempts, 1);
        o.LastError = Cut(error, 1000);
    }

    private enum Outcome { Sent, Retry, DeviceGone, Permanent, ConfigProblem }

    private sealed record SendResult(Outcome Outcome, string? Error = null);

    private async Task<SendResult> SendAsync(FcmServiceAccount account, AppDevice device, NotificationOutbox o, CancellationToken ct)
    {
        Dictionary<string, string> data;
        try
        {
            var message = JsonSerializer.Deserialize(o.Body, AppPushJsonContext.Default.AppPushMessage)
                          ?? throw new JsonException("leer");
            message = message with { EventId = o.EventId ?? 0 };
            var key = Convert.FromBase64String(protector.Unprotect(device.PushKey!));
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(message, AppPushJsonContext.Default.AppPushMessage);
            data = new Dictionary<string, string>(AppPushCrypto.Seal(key, device.PushHandle!, plaintext));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            return new SendResult(Outcome.Permanent, "Inhalt bzw. Geräteschlüssel nicht lesbar – bitte Push in der App aus- und wieder einschalten: " + ex.Message);
        }

        string accessToken;
        try
        {
            accessToken = await AccessTokenAsync(account, ct);
        }
        catch (PushConfigException ex)
        {
            return new SendResult(Outcome.ConfigProblem, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new SendResult(Outcome.Retry, "Anmeldung bei Google nicht erreichbar: " + ex.Message);
        }

        var body = new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["token"] = device.PushToken,
                ["data"] = new JsonObject(data.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))),
                // Datennachricht mit hoher Priorität: weckt die App auch im Hintergrund; nach einer Stunde verworfen.
                ["android"] = new JsonObject { ["priority"] = "HIGH", ["ttl"] = $"{(int)GiveUpAfter.TotalSeconds}s" },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, string.Format(SendUrl, account.ProjectId))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new SendResult(Outcome.Retry, "Firebase nicht erreichbar: " + ex.Message);
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return new SendResult(Outcome.Sent);
            var text = await response.Content.ReadAsStringAsync(ct);
            var (status, errorCode, message) = ParseError(text);
            var detail = $"Firebase {(int)response.StatusCode} {errorCode ?? status}: {message}".TrimEnd(' ', ':');
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _accessToken = null;
                return new SendResult(Outcome.ConfigProblem, detail);
            }
            return errorCode switch
            {
                "UNREGISTERED" => new SendResult(Outcome.DeviceGone, "Das Gerät ist bei Firebase nicht mehr registriert (App deinstalliert oder Daten gelöscht)."),
                "SENDER_ID_MISMATCH" => new SendResult(Outcome.DeviceGone, "Die App gehört zu einem anderen Firebase-Projekt als das hinterlegte Dienstkonto."),
                "INVALID_ARGUMENT" when response.StatusCode == HttpStatusCode.BadRequest => new SendResult(Outcome.Permanent, detail),
                "THIRD_PARTY_AUTH_ERROR" => new SendResult(Outcome.ConfigProblem, detail),
                _ when response.StatusCode == HttpStatusCode.NotFound && errorCode is null => new SendResult(Outcome.DeviceGone, detail),
                _ when response.StatusCode == HttpStatusCode.Forbidden => new SendResult(Outcome.ConfigProblem,
                    detail + " – hat das Dienstkonto die Berechtigung für Firebase Cloud Messaging, und ist die API im Projekt aktiviert?"),
                _ => new SendResult(Outcome.Retry, detail),
            };
        }
    }

    private static (string? Status, string? ErrorCode, string? Message) ParseError(string body)
    {
        try
        {
            var error = JsonNode.Parse(body)?["error"];
            var code = (error?["details"] as JsonArray)?.Select(d => d?["errorCode"]?.GetValue<string>()).FirstOrDefault(c => c is not null);
            return (error?["status"]?.GetValue<string>(), code, Cut(error?["message"]?.GetValue<string>(), 300));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return (null, null, Cut(body, 300));
        }
    }

    private sealed class PushConfigException(string message) : Exception(message);

    private async Task<string> AccessTokenAsync(FcmServiceAccount account, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_accessToken is { } cached && cached.ClientEmail == account.ClientEmail && cached.Expires > now.AddMinutes(5)) return cached.Token;

        using var request = new HttpRequestMessage(HttpMethod.Post, FcmServiceAccount.TokenUri)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = account.CreateAssertion(now),
            }),
        };
        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            string? description = null;
            try
            {
                var node = JsonNode.Parse(text);
                description = node?["error_description"]?.GetValue<string>() ?? node?["error"]?.GetValue<string>();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
            }
            var message = $"Anmeldung des Firebase-Dienstkontos abgelehnt ({(int)response.StatusCode}{(description is null ? "" : $": {Cut(description, 200)}")}) – Schlüssel widerrufen? Bitte eine neue Dienstkonto-Datei hochladen.";
            if ((int)response.StatusCode >= 500) throw new HttpRequestException(message);
            throw new PushConfigException(message);
        }
        try
        {
            var node = JsonNode.Parse(text);
            var token = node?["access_token"]?.GetValue<string>() ?? throw new FormatException();
            var seconds = node?["expires_in"]?.GetValue<int>() ?? 3600;
            _accessToken = (account.ClientEmail, token, now.AddSeconds(seconds));
            return token;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new HttpRequestException("Unerwartete Antwort der Google-Anmeldung.");
        }
    }

    public async Task<DeliveryStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var configured = await push.GetConfigurationAsync(ct) is not null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await OutboxQueue.GetStatusAsync(db, NotificationChannel.Push, configured, time.GetUtcNow().UtcDateTime, ct);
    }

    private static string? Cut(string? s, int max) => s is { } v && v.Length > max ? v[..max] : s;
}
