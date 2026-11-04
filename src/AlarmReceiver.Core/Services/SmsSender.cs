using System.Net.Security;
using System.Security.Cryptography;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Versendet SMS aus der Benachrichtigungs-Warteschlange über die eingerichteten Versandwege (<see cref="SmsGateway"/>).
/// Je Nachricht werden die aktiven Versandwege in ihrer Reihenfolge versucht, bis einer annimmt; scheitern alle, wird
/// wie bei der E-Mail wiederholt (<see cref="OutboxQueue"/>). Eine ungültige Mobilnummer wird sofort aufgegeben.
/// Ein in Teile zerlegter Text gilt als versendet, sobald alle Teile hinausgingen; nach einem Fehlschlag wird nur der
/// noch nicht versendete Rest erneut gesendet (<see cref="NotificationOutbox.SmsSentChars"/>).
/// </summary>
public sealed class SmsSender(
    IDbContextFactory<AlarmDbContext> dbFactory,
    ISecretProtector protector,
    TimeProvider time,
    LiveUpdates live,
    ILogger<SmsSender> logger,
    HttpMessageHandler? handler = null) : BackgroundService
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private const string NotConfiguredError = "SMS-Versand ist nicht eingerichtet (kein aktiver Versandweg).";
    private readonly SemaphoreSlim _wake = new(0);

    /// <summary>Weckt den Versand sofort (z. B. nach neuen Einträgen).</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        live.EventStored += _ => Wake();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOutboxAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Fehler beim SMS-Versand");
            }
            await _wake.WaitAsync(await NextWaitAsync(stoppingToken), stoppingToken);
        }
    }

    private async Task<TimeSpan> NextWaitAsync(CancellationToken ct)
    {
        var max = TimeSpan.FromSeconds(10);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            return await OutboxQueue.NextWaitAsync(db, NotificationChannel.Sms, time.GetUtcNow().UtcDateTime, max, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Nächster Versandzeitpunkt nicht ermittelbar");
            return max;
        }
    }

    /// <summary>Ein Versanddurchlauf über die fälligen Nachrichten (öffentlich für Tests).</summary>
    public async Task ProcessOutboxAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var due = await OutboxQueue.Due(db, NotificationChannel.Sms, now).Take(50).ToListAsync(ct);
        if (due.Count == 0) return;

        var gateways = await ActiveGatewaysAsync(db, ct);
        if (gateways.Count == 0)
        {
            OutboxQueue.RecordNotConfigured(due, NotConfiguredError, now);
            await db.SaveChangesAsync(ct);
            return;
        }

        var anySent = false;
        var clients = new Dictionary<int, HttpMessageInvoker>();
        // Versandwege ohne Antwort (Verbindung, Zeitüberschreitung) bzw. mit Einrichtungsfehler werden für den Rest des
        // Durchlaufs übersprungen, damit nicht jede weitere SMS erneut auf sie wartet.
        var unusable = new Dictionary<int, string>();
        try
        {
            foreach (var o in due)
            {
                var errors = new List<string>();
                // Die Gültigkeit hängt vom Nummernformat bzw. der Ländervorwahl des Versandwegs ab: endgültig ungültig
                // erst, wenn kein Versandweg die Nummer annimmt.
                var invalidNumber = gateways.All(g => SmsGatewayRequest.NormalizeNumber(o.Recipient, g.NumberFormat, g.CountryCode) is null);
                if (invalidNumber) errors.Add($"Ungültige Mobilnummer „{o.Recipient}“");
                try
                {
                    foreach (var g in invalidNumber ? (IEnumerable<SmsGateway>)[] : gateways)
                    {
                        if (unusable.TryGetValue(g.Id, out var reason))
                        {
                            errors.Add($"{g.Name}: {reason} (in diesem Durchlauf übersprungen)");
                            continue;
                        }
                        var number = SmsGatewayRequest.NormalizeNumber(o.Recipient, g.NumberFormat, g.CountryCode);
                        if (number is null)
                        {
                            errors.Add($"{g.Name}: Ungültige Mobilnummer „{o.Recipient}“");
                            continue;
                        }
                        var text = o.Body.Trim();
                        var remaining = text[Math.Min(o.SmsSentChars, text.Length)..];
                        var (error, gatewayUnusable, delivered) = string.IsNullOrWhiteSpace(remaining)
                            ? (null, false, 0)
                            : await TrySendAllPartsAsync(clients, g, number, remaining, ct);
                        o.SmsSentChars += delivered;
                        if (error is null)
                        {
                            o.SentUtc = time.GetUtcNow().UtcDateTime;
                            o.Attempts++;
                            o.LastError = null;
                            o.SentVia = g.Name;
                            anySent = true;
                            logger.LogInformation("SMS an {Recipient} über {Gateway} versendet", o.Recipient, g.Name);
                            break;
                        }
                        logger.LogWarning("SMS an {Recipient} über {Gateway} fehlgeschlagen: {Error}", o.Recipient, g.Name, error);
                        errors.Add($"{g.Name}: {error}");
                        if (gatewayUnusable) unusable[g.Id] = error;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Darf nicht vorkommen; die Nachricht soll aber nie ohne Fehlversuch hängen bleiben.
                    logger.LogError(ex, "Fehler beim SMS-Versand an {Recipient}", o.Recipient);
                    errors.Add(Describe(ex));
                    invalidNumber = false;
                }
                if (o.SentUtc is null)
                    OutboxQueue.RecordFailure(o, errors.Count == 0 ? "Versand fehlgeschlagen" : string.Join(" | ", errors), invalidNumber, now);
                await db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            foreach (var c in clients.Values) c.Dispose();
        }
        // zurückgehaltene Rücksetzungen der eben versendeten Sammel- bzw. verzögerten Benachrichtigungen sofort nachsenden
        if (anySent && due.Any(o => o.SentUtc != null && (o.CollectStartUtc != null || o.DelayedUntilUtc != null))) Wake();
    }

    /// <summary>
    /// Sendet alle Teile eines Texts über einen Versandweg. Liefert null bei Erfolg, sonst den Fehler und ob der
    /// Versandweg als nicht erreichbar bzw. nicht nutzbar gilt (keine Antwort, Geheimnis nicht lesbar, Vorlage fehlerhaft),
    /// sowie in jedem Fall, wie viele Zeichen von <paramref name="text"/> mit den angenommenen Teilen hinausgingen.
    /// Jeder Fehler außer dem Abbruch des Dienstes gilt als Fehlschlag dieses Versandwegs.
    /// </summary>
    private async Task<(string? Error, bool Unusable, int Delivered)> TrySendAllPartsAsync(Dictionary<int, HttpMessageInvoker> clients,
        SmsGateway g, string number, string text, CancellationToken ct)
    {
        var delivered = 0;
        try
        {
            if (!clients.TryGetValue(g.Id, out var client)) clients[g.Id] = client = CreateClient(g);
            var secret = Secret(g);
            var parts = SmsGatewayRequest.SplitText(text, g.MaxLength, g.LongText);
            for (var i = 0; i < parts.Count; i++)
            {
                var result = await SendAsync(client, g, number, parts[i], secret, ct);
                if (!result.Success)
                    return (parts.Count > 1 ? $"Teil {i + 1}/{parts.Count}: {result.Error}" : result.Error, result.StatusCode is null, delivered);
                // Teile sind fortlaufende Ausschnitte des Texts (nur Leerraum dazwischen entfällt); gekürzt gilt als ganz versendet.
                var at = text.IndexOf(parts[i], delivered, StringComparison.Ordinal);
                delivered = at < 0 ? text.Length : at + parts[i].Length;
            }
            return (null, false, text.Length);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var error = ex switch
            {
                CryptographicException => "Passwort bzw. Token nicht lesbar (Schlüssel geändert?) – bitte neu eingeben: " + Describe(ex),
                UriFormatException => "Adresse ungültig: " + Describe(ex),
                _ => Describe(ex),
            };
            return (error, true, delivered);
        }
    }

    private async Task<SmsSendResult> SendAsync(HttpMessageInvoker client, SmsGateway g, string number, string text, string secret, CancellationToken ct)
    {
        using var request = SmsGatewayRequest.Build(g, number, text, secret);
        var description = await SmsGatewayRequest.DescribeAsync(request, secret, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await client.SendAsync(request, timeout.Token);
            var body = await ReadBodyAsync(response.Content, timeout.Token);
            if (body.Length > SmsGatewayRequest.MaxResponseLength) body = body[..SmsGatewayRequest.MaxResponseLength] + "…";
            var error = SmsGatewayRequest.Evaluate(g, response.StatusCode, body);
            return new SmsSendResult(error is null, description, (int)response.StatusCode, body, error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SmsSendResult(false, description, null, null, $"Keine Antwort innerhalb von {RequestTimeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException ex)
        {
            return new SmsSendResult(false, description, null, null, Describe(ex));
        }
    }

    /// <summary>Antworttext; bei unbekanntem bzw. ungültigem Zeichensatz als UTF-8 gelesen.</summary>
    internal static async Task<string> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        var bytes = await content.ReadAsByteArrayAsync(ct);
        System.Text.Encoding encoding = System.Text.Encoding.UTF8;
        if (content.Headers.ContentType?.CharSet is { Length: > 0 } charset)
        {
            try { encoding = System.Text.Encoding.GetEncoding(charset.Trim('"', '\'', ' ')); }
            catch (ArgumentException) { /* unbekannter Zeichensatz: UTF-8 */ }
        }
        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    private static string Describe(Exception ex)
    {
        var messages = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
            if (!messages.Contains(e.Message)) messages.Add(e.Message);
        return string.Join(" – ", messages);
    }

    /// <summary>
    /// Testversand mit den übergebenen (ggf. noch nicht gespeicherten) Einstellungen. Liefert die Anfrage ohne Geheimnis
    /// und die vollständige Antwort jedes Teils.
    /// </summary>
    public async Task<IReadOnlyList<SmsSendResult>> SendTestAsync(SmsGateway g, string recipient, string text, CancellationToken ct)
    {
        var number = SmsGatewayRequest.NormalizeNumber(recipient, g.NumberFormat, g.CountryCode)
            ?? throw new FormatException($"Ungültige Mobilnummer „{recipient}“ (Beispiel: 0151 1234567 oder +49 151 1234567).");
        using var client = CreateClient(g);
        var secret = Secret(g);
        var results = new List<SmsSendResult>();
        foreach (var part in SmsGatewayRequest.SplitText(text, g.MaxLength, g.LongText))
        {
            var r = await SendAsync(client, g, number, part, secret, ct);
            results.Add(r);
            if (!r.Success) break;
        }
        return results;
    }

    /// <summary>Nachrichten in Wiederholung sofort erneut versuchen, z. B. nach Änderung der Versandwege.</summary>
    public async Task RetryNowAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await OutboxQueue.RetryNowAsync(db, NotificationChannel.Sms, time.GetUtcNow().UtcDateTime, ct);
        Wake();
    }

    public async Task<DeliveryStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var configured = await db.SmsGateways.AnyAsync(g => g.Enabled, ct);
        return await OutboxQueue.GetStatusAsync(db, NotificationChannel.Sms, configured, time.GetUtcNow().UtcDateTime, ct);
    }

    private static Task<List<SmsGateway>> ActiveGatewaysAsync(AlarmDbContext db, CancellationToken ct) =>
        db.SmsGateways.AsNoTracking().Where(g => g.Enabled).OrderBy(g => g.SortOrder).ThenBy(g => g.Id).ToListAsync(ct);

    private string Secret(SmsGateway g) =>
        string.IsNullOrEmpty(g.ProtectedSecret) ? "" : protector.Unprotect(g.ProtectedSecret);

    /// <summary>HTTP-Client je Versandweg; mit hinterlegtem Fingerabdruck wird genau dieses Zertifikat akzeptiert.</summary>
    private HttpMessageInvoker CreateClient(SmsGateway g)
    {
        if (handler is not null) return new HttpMessageInvoker(handler, disposeHandler: false);
        var pin = SmsGatewayRequest.NormalizeFingerprint(g.CertificateSha256);
        var sockets = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        if (pin is not null)
        {
            sockets.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())) == pin,
            };
        }
        return new HttpMessageInvoker(sockets, disposeHandler: true);
    }
}
