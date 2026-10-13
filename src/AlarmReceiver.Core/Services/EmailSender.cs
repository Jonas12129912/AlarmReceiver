using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Versendet E-Mails aus der Benachrichtigungs-Warteschlange. Bei Störungen des Servers (Verbindung, Anmeldung,
/// vorübergehende Fehler) wird höchstens alle <see cref="MaxRetryInterval"/> erneut versucht, bis die Nachricht
/// <see cref="GiveUpAfter"/> alt ist; lehnt der Server Empfänger oder Nachricht dauerhaft ab (5xx), wird sie sofort
/// aufgegeben. Gelingt eine Verbindung, gehen alle Nachrichten in Wiederholung sofort mit hinaus.
/// </summary>
public sealed class EmailSender(
    IDbContextFactory<AlarmDbContext> dbFactory,
    ISecretProtector protector,
    TimeProvider time,
    LiveUpdates live,
    BrandingService branding,
    ILogger<EmailSender> logger) : BackgroundService
{
    public static readonly TimeSpan MaxRetryInterval = OutboxQueue.MaxRetryInterval;
    public static readonly TimeSpan GiveUpAfter = OutboxQueue.GiveUpAfter;
    private const string NotConfiguredError = "E-Mail-Versand ist nicht konfiguriert oder deaktiviert.";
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
                logger.LogError(ex, "Fehler beim E-Mail-Versand");
            }
            await _wake.WaitAsync(await NextWaitAsync(stoppingToken), stoppingToken);
        }
    }

    /// <summary>Bis zum nächsten fälligen Eintrag warten (Sammel- und Verzögerungszeiten sekundengenau), höchstens 10 s.</summary>
    private async Task<TimeSpan> NextWaitAsync(CancellationToken ct)
    {
        var max = TimeSpan.FromSeconds(10);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            return await OutboxQueue.NextWaitAsync(db, NotificationChannel.Email, time.GetUtcNow().UtcDateTime, max, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Nächster Versandzeitpunkt nicht ermittelbar");
        }
        return max;
    }

    /// <summary>Ein Versanddurchlauf über die fälligen Nachrichten (öffentlich für Tests).</summary>
    public async Task ProcessOutboxAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var due = await Due(db, now).Take(50).ToListAsync(ct);
        if (due.Count == 0) return;

        var settings = await LoadSettingsAsync(db, ct);
        if (!IsConfigured(settings))
        {
            OutboxQueue.RecordNotConfigured(due, NotConfiguredError, now);
            await db.SaveChangesAsync(ct);
            return;
        }

        using var client = new SmtpClient();
        try
        {
            await ConnectAsync(client, settings!, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "SMTP-Verbindung fehlgeschlagen");
            foreach (var o in due) RecordFailure(o, ex, now);
            await db.SaveChangesAsync(ct);
            return;
        }

        // Server erreichbar: Nachrichten in Wiederholung nicht erst nach Ablauf ihrer Wartezeit senden.
        var dueIds = due.Select(o => o.Id).ToList();
        due.AddRange(await Retrying(db).Where(o => !dueIds.Contains(o.Id)).OrderBy(o => o.Id).Take(50).ToListAsync(ct));
        due.Sort((a, b) => a.Id.CompareTo(b.Id));

        var brand = await branding.GetAsync(ct);
        foreach (var o in due)
        {
            try
            {
                await client.SendAsync(BuildMessage(settings!, brand, o.Recipient, o.Subject, o.Body, o.IsHtml), ct);
                o.SentUtc = time.GetUtcNow().UtcDateTime;
                o.Attempts++;
                o.LastError = null;
                logger.LogInformation("E-Mail an {Recipient} versendet: {Subject}", o.Recipient, o.Subject);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "E-Mail an {Recipient} fehlgeschlagen", o.Recipient);
                RecordFailure(o, ex, now);
            }
            await db.SaveChangesAsync(ct);
        }
        if (client.IsConnected) await client.DisconnectAsync(true, ct);
        // zurückgehaltene Rücksetzungen der eben versendeten Sammel- bzw. verzögerten Benachrichtigungen sofort nachsenden
        if (due.Any(o => o.SentUtc != null && (o.CollectStartUtc != null || o.DelayedUntilUtc != null))) Wake();
    }

    /// <summary>
    /// Nachrichten in Wiederholung sofort erneut versuchen, z. B. nach Änderung der SMTP-Einstellungen. Nachrichten in
    /// Verzögerung oder Sammelzeit bleiben unberührt.
    /// </summary>
    public async Task RetryNowAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        await OutboxQueue.RetryNowAsync(db, NotificationChannel.Email, now, ct);
        Wake();
    }

    public async Task<DeliveryStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var configured = IsConfigured(await LoadSettingsAsync(db, ct));
        return await OutboxQueue.GetStatusAsync(db, NotificationChannel.Email, configured, time.GetUtcNow().UtcDateTime, ct);
    }

    private static Task<SmtpSettings?> LoadSettingsAsync(AlarmDbContext db, CancellationToken ct) =>
        db.SmtpSettings.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);

    private static bool IsConfigured(SmtpSettings? s) =>
        s is { Enabled: true } && !string.IsNullOrWhiteSpace(s.Host) && !string.IsNullOrWhiteSpace(s.FromAddress);

    /// <summary>Fällige E-Mails.</summary>
    public static IQueryable<NotificationOutbox> Due(AlarmDbContext db, DateTime now) => OutboxQueue.Due(db, NotificationChannel.Email, now);

    /// <summary>E-Mails, die schon einmal fällig waren und nicht versendet werden konnten (Verzögerung bzw. Sammelzeit abgelaufen).</summary>
    public static IQueryable<NotificationOutbox> Retrying(AlarmDbContext db) => OutboxQueue.Retrying(db, NotificationChannel.Email);

    public static TimeSpan RetryDelay(int attempts) => OutboxQueue.RetryDelay(attempts);

    /// <summary>Lehnt der Server Empfänger oder Nachricht dauerhaft ab (5xx), hilft keine Wiederholung.</summary>
    public static bool IsPermanentRejection(Exception ex) =>
        ex is SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.MessageNotAccepted } c
        && (int)c.StatusCode >= 500;

    public static void RecordFailure(NotificationOutbox o, Exception ex, DateTime now) =>
        OutboxQueue.RecordFailure(o, ex.Message, IsPermanentRejection(ex), now);

    /// <summary>Sendet eine Test-E-Mail mit den übergebenen Einstellungen.</summary>
    public async Task SendTestAsync(SmtpSettings settings, string recipient, CancellationToken ct)
    {
        using var client = new SmtpClient();
        await ConnectAsync(client, settings, ct);
        await client.SendAsync(BuildMessage(settings, await branding.GetAsync(ct), recipient, "Test-E-Mail",
            $"<p>Dies ist eine Test-E-Mail des AlarmReceivers ({time.GetLocalNow():dd.MM.yyyy HH:mm:ss}).</p><p>Format: {(settings.HtmlMail ? "HTML mit Textfassung" : "nur Text")}.</p>", true), ct);
        await client.DisconnectAsync(true, ct);
    }

    private async Task ConnectAsync(SmtpClient client, SmtpSettings s, CancellationToken ct)
    {
        client.Timeout = 30_000;
        var options = s.Security switch
        {
            SmtpSecurity.None => SecureSocketOptions.None,
            SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            _ => SecureSocketOptions.Auto,
        };
        await client.ConnectAsync(s.Host ?? throw new InvalidOperationException("SMTP-Server fehlt."), s.Port, options, ct);
        if (!string.IsNullOrWhiteSpace(s.UserName))
        {
            var password = string.IsNullOrEmpty(s.ProtectedPassword) ? "" : protector.Unprotect(s.ProtectedPassword);
            await client.AuthenticateAsync(s.UserName, password, ct);
        }
    }


    /// <summary>
    /// Erzeugt die Nachricht: HTML-Mail (Rahmen mit eingebettetem Logo, Akzentfarbe, Signatur) mit automatisch erzeugter
    /// Textfassung, bzw. reine Textmail, je nach <see cref="SmtpSettings.HtmlMail"/>.
    /// </summary>
    /// <param name="isHtml"><paramref name="body"/> ist HTML (Vorlage); sonst Text (ältere Einträge).</param>
    public static MimeMessage BuildMessage(SmtpSettings s, BrandingInfo brand, string recipient, string subject, string body, bool isHtml)
    {
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(s.FromName ?? "AlarmReceiver", s.FromAddress ?? throw new InvalidOperationException("Absenderadresse fehlt.")));
        msg.To.Add(MailboxAddress.Parse(recipient));
        msg.Subject = string.IsNullOrWhiteSpace(s.SubjectPrefix) ? subject : $"{s.SubjectPrefix} {subject}";

        var html = isHtml ? body : HtmlText.FromText(body.TrimEnd());
        var text = isHtml ? HtmlText.ToText(body) : body.TrimEnd();
        var signature = SignatureAsHtml(s.SignatureHtml);
        if (signature is not null) text += "\n\n-- \n" + HtmlText.ToText(signature);

        if (!s.HtmlMail)
        {
            msg.Body = new TextPart("plain") { Text = text + "\n" };
            return msg;
        }

        var builder = new BodyBuilder { TextBody = text + "\n" };
        var logo = builder.LinkedResources.Add("logo" + (brand.LogoContentType switch { "image/jpeg" => ".jpg", "image/gif" => ".gif", _ => ".png" }),
            brand.Logo, ContentType.Parse(brand.LogoContentType));
        logo.ContentId = MimeKit.Utils.MimeUtils.GenerateMessageId();
        builder.HtmlBody = MailLayout(html, signature, brand, "cid:" + logo.ContentId);
        msg.Body = builder.ToMessageBody();
        return msg;
    }

    /// <summary>Signatur als HTML: ohne HTML-Auszeichnung gilt sie als Text, Zeilenumbrüche bleiben erhalten; leer = keine.</summary>
    public static string? SignatureAsHtml(string? signature) =>
        string.IsNullOrWhiteSpace(signature) ? null
        : HtmlText.LooksLikeHtml(signature) ? signature.Trim()
        : HtmlText.FromText(signature.Trim());

    /// <summary>Rahmen der HTML-Mail (Tabellenlayout mit Inline-Styles für Mailprogramme).</summary>
    public static string MailLayout(string bodyHtml, string? signatureHtml, BrandingInfo brand, string logoSrc)
    {
        const int logoHeight = 48;
        var size = brand.LogoHeight > 0
            ? $"width=\"{Math.Max(1, (int)Math.Round(brand.LogoWidth * (double)logoHeight / brand.LogoHeight))}\" height=\"{logoHeight}\""
            : $"height=\"{logoHeight}\"";
        var linkStyle = $"<style>a {{ color: {brand.Accent}; }}</style>";
        var signatureRow = signatureHtml is null
            ? ""
            : $"<tr><td style=\"padding:12px 24px 16px;border-top:1px solid #e5e7eb;color:#4b5563;font-size:13px;\">\n{signatureHtml}\n</td></tr>";
        return $"""
            <!DOCTYPE html>
            <html lang="de"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">{linkStyle}</head>
            <body style="margin:0;padding:0;background:#f3f4f6;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f3f4f6;"><tr><td align="center" style="padding:16px 8px;">
            <table role="presentation" width="640" cellpadding="0" cellspacing="0" style="max-width:640px;width:100%;background:#ffffff;border-top:4px solid {brand.Accent};font-family:'Segoe UI',Arial,sans-serif;font-size:14px;line-height:1.45;color:#1f2933;">
            <tr><td style="padding:16px 24px 8px;"><img src="{logoSrc}" alt="Logo" {size} style="display:block;border:0;"></td></tr>
            <tr><td style="padding:8px 24px 16px;">
            {bodyHtml}
            </td></tr>
            {signatureRow}
            </table>
            </td></tr></table>
            </body></html>
            """;
    }
}
