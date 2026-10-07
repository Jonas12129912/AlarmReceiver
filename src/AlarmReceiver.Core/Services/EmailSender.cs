using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace AlarmReceiver.Core.Services;

/// <summary>Stand des E-Mail-Versands für Übersicht und <c>/health</c>.</summary>
/// <param name="Configured">Versand aktiv, Server und Absender eingetragen.</param>
/// <param name="Waiting">Noch nicht versendete Nachrichten (inkl. Verzögerung und Sammeln).</param>
/// <param name="Retrying">Nachrichten, deren Versand mindestens einmal fehlschlug und die wiederholt werden.</param>
/// <param name="AbandonedLast24h">In den letzten 24 Stunden aufgegebene Nachrichten.</param>
/// <param name="LastError">Letzter Fehler einer wiederholten bzw. aufgegebenen Nachricht.</param>
public sealed record EmailStatus(bool Configured, int Waiting, int Retrying, int AbandonedLast24h, string? LastError)
{
    public bool NotConfiguredButWaiting => !Configured && Waiting > 0;
    public bool HasProblem => NotConfiguredButWaiting || Retrying > 0 || AbandonedLast24h > 0;
}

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
    public static readonly TimeSpan MaxRetryInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);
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
            var now = time.GetUtcNow().UtcDateTime;
            var next = await db.Outbox
                .Where(o => o.Channel == NotificationChannel.Email && o.SentUtc == null && !o.Abandoned && o.NextAttemptUtc > now)
                .MinAsync(o => o.NextAttemptUtc, ct);
            if (next is { } n && n - now < max) return n - now + TimeSpan.FromMilliseconds(50);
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
            foreach (var o in due)
            {
                o.LastError = NotConfiguredError;
                o.NextAttemptUtc = now + MaxRetryInterval;
            }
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
        // zurückgehaltene Rücksetzungen der eben versendeten Sammelbenachrichtigungen sofort nachsenden
        if (due.Any(o => o.SentUtc != null && o.CollectStartUtc != null)) Wake();
    }

    /// <summary>
    /// Nachrichten in Wiederholung sofort erneut versuchen, z. B. nach Änderung der SMTP-Einstellungen. Nachrichten in
    /// Verzögerung oder Sammelzeit bleiben unberührt.
    /// </summary>
    public async Task RetryNowAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        await Retrying(db).ExecuteUpdateAsync(s => s.SetProperty(o => o.NextAttemptUtc, now), ct);
        Wake();
    }

    public async Task<EmailStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var configured = IsConfigured(await LoadSettingsAsync(db, ct));
        var since = time.GetUtcNow().UtcDateTime - TimeSpan.FromHours(24);
        var mails = db.Outbox.Where(o => o.Channel == NotificationChannel.Email && o.SentUtc == null);
        // Aufgegeben nach Fehlversuchen (nicht: entfallene verzögerte Meldungen, Attempts = 0); der letzte Versuch
        // liegt höchstens ein Wiederholungsintervall vor NextAttemptUtc.
        var abandoned = mails.Where(o => o.Abandoned && o.Attempts > 0 && o.NextAttemptUtc >= since);
        var retrying = mails.Where(o => !o.Abandoned && o.Attempts > 0);
        return new EmailStatus(
            configured,
            await mails.CountAsync(o => !o.Abandoned, ct),
            await retrying.CountAsync(ct),
            await abandoned.CountAsync(ct),
            await retrying.Concat(abandoned).OrderByDescending(o => o.Id).Select(o => o.LastError).FirstOrDefaultAsync(ct));
    }

    private static Task<SmtpSettings?> LoadSettingsAsync(AlarmDbContext db, CancellationToken ct) =>
        db.SmtpSettings.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);

    private static bool IsConfigured(SmtpSettings? s) =>
        s is { Enabled: true } && !string.IsNullOrWhiteSpace(s.Host) && !string.IsNullOrWhiteSpace(s.FromAddress);

    /// <summary>Noch nicht versendete E-Mails; zurückgehaltene Rücksetzungen erst nach Versand bzw. Aufgabe der Sammelbenachrichtigung.</summary>
    private static IQueryable<NotificationOutbox> Pending(AlarmDbContext db) => db.Outbox
        .Where(o => o.Channel == NotificationChannel.Email && o.SentUtc == null && !o.Abandoned
                    && (o.HeldBy == null || o.HeldBy.SentUtc != null || o.HeldBy.Abandoned));

    /// <summary>Fällige E-Mails.</summary>
    public static IQueryable<NotificationOutbox> Due(AlarmDbContext db, DateTime now) =>
        Pending(db).Where(o => o.NextAttemptUtc == null || o.NextAttemptUtc <= now).OrderBy(o => o.Id);

    /// <summary>E-Mails, die schon einmal fällig waren und nicht versendet werden konnten (Verzögerung bzw. Sammelzeit abgelaufen).</summary>
    public static IQueryable<NotificationOutbox> Retrying(AlarmDbContext db) =>
        Pending(db).Where(o => o.Attempts > 0 || o.LastError != null);

    /// <summary>Abstand bis zum nächsten Versuch: 30 s, verdoppelt je Fehlversuch, höchstens <see cref="MaxRetryInterval"/>.</summary>
    public static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(MaxRetryInterval.TotalSeconds, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));

    /// <summary>Lehnt der Server Empfänger oder Nachricht dauerhaft ab (5xx), hilft keine Wiederholung.</summary>
    public static bool IsPermanentRejection(Exception ex) =>
        ex is SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.MessageNotAccepted } c
        && (int)c.StatusCode >= 500;

    public static void RecordFailure(NotificationOutbox o, Exception ex, DateTime now)
    {
        o.Attempts++;
        o.LastError = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
        o.Abandoned = IsPermanentRejection(ex) || now - o.CreatedUtc >= GiveUpAfter;
        o.NextAttemptUtc = now + RetryDelay(o.Attempts);
    }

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
