using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace AlarmReceiver.Core.Services;

/// <summary>Versendet E-Mails aus der Benachrichtigungs-Warteschlange mit Wiederholung bei Fehlern.</summary>
public sealed class EmailSender(
    IDbContextFactory<AlarmDbContext> dbFactory,
    ISecretProtector protector,
    TimeProvider time,
    LiveUpdates live,
    ILogger<EmailSender> logger) : BackgroundService
{
    public const int MaxAttempts = 10;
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

    private async Task ProcessOutboxAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var due = await Due(db, now).Take(50).ToListAsync(ct);
        if (due.Count == 0) return;

        var settings = await db.SmtpSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (settings is not { Enabled: true } || string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.FromAddress))
        {
            foreach (var o in due)
            {
                o.LastError = "E-Mail-Versand ist nicht konfiguriert oder deaktiviert.";
                o.NextAttemptUtc = now.AddMinutes(5);
            }
            await db.SaveChangesAsync(ct);
            return;
        }

        using var client = new SmtpClient();
        try
        {
            await ConnectAsync(client, settings, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "SMTP-Verbindung fehlgeschlagen");
            foreach (var o in due) Fail(o, ex.Message, now);
            await db.SaveChangesAsync(ct);
            return;
        }

        foreach (var o in due)
        {
            try
            {
                await client.SendAsync(BuildMessage(settings, o.Recipient, o.Subject, o.Body), ct);
                o.SentUtc = time.GetUtcNow().UtcDateTime;
                o.Attempts++;
                o.LastError = null;
                logger.LogInformation("E-Mail an {Recipient} versendet: {Subject}", o.Recipient, o.Subject);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "E-Mail an {Recipient} fehlgeschlagen", o.Recipient);
                Fail(o, ex.Message, now);
            }
            await db.SaveChangesAsync(ct);
        }
        await client.DisconnectAsync(true, ct);
        // zurückgehaltene Rücksetzungen der eben versendeten Sammelbenachrichtigungen sofort nachsenden
        if (due.Any(o => o.SentUtc != null && o.CollectStartUtc != null)) Wake();
    }

    /// <summary>Fällige E-Mails; zurückgehaltene Rücksetzungen erst nach Versand bzw. Aufgabe der Sammelbenachrichtigung.</summary>
    public static IQueryable<NotificationOutbox> Due(AlarmDbContext db, DateTime now) => db.Outbox
        .Where(o => o.Channel == NotificationChannel.Email && o.SentUtc == null && !o.Abandoned
                    && (o.NextAttemptUtc == null || o.NextAttemptUtc <= now)
                    && (o.HeldBy == null || o.HeldBy.SentUtc != null || o.HeldBy.Abandoned))
        .OrderBy(o => o.Id);

    private static void Fail(NotificationOutbox o, string error, DateTime now)
    {
        o.Attempts++;
        o.LastError = error.Length > 1000 ? error[..1000] : error;
        o.Abandoned = o.Attempts >= MaxAttempts;
        o.NextAttemptUtc = now.AddSeconds(Math.Min(3600, 30 * Math.Pow(2, o.Attempts - 1)));
    }

    /// <summary>Sendet eine Test-E-Mail mit den übergebenen Einstellungen.</summary>
    public async Task SendTestAsync(SmtpSettings settings, string recipient, CancellationToken ct)
    {
        using var client = new SmtpClient();
        await ConnectAsync(client, settings, ct);
        await client.SendAsync(BuildMessage(settings, recipient, "Test-E-Mail",
            $"Dies ist eine Test-E-Mail des AlarmReceivers ({time.GetLocalNow():dd.MM.yyyy HH:mm:ss})."), ct);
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

    private static MimeMessage BuildMessage(SmtpSettings s, string recipient, string subject, string body)
    {
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(s.FromName ?? "AlarmReceiver", s.FromAddress ?? throw new InvalidOperationException("Absenderadresse fehlt.")));
        msg.To.Add(MailboxAddress.Parse(recipient));
        msg.Subject = string.IsNullOrWhiteSpace(s.SubjectPrefix) ? subject : $"{s.SubjectPrefix} {subject}";
        msg.Body = new TextPart("plain") { Text = body };
        return msg;
    }
}
