using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>Stand eines Versandkanals für Übersicht und <c>/health</c>.</summary>
/// <param name="Configured">Versand eingerichtet und aktiv.</param>
/// <param name="Waiting">Noch nicht versendete Nachrichten (inkl. Verzögerung und Sammeln).</param>
/// <param name="Retrying">Nachrichten, deren Versand mindestens einmal fehlschlug und die wiederholt werden.</param>
/// <param name="AbandonedLast24h">In den letzten 24 Stunden aufgegebene Nachrichten.</param>
/// <param name="LastError">Letzter Fehler einer wiederholten bzw. aufgegebenen Nachricht.</param>
public sealed record DeliveryStatus(bool Configured, int Waiting, int Retrying, int AbandonedLast24h, string? LastError)
{
    public bool NotConfiguredButWaiting => !Configured && Waiting > 0;
    public bool HasProblem => NotConfiguredButWaiting || Retrying > 0 || AbandonedLast24h > 0;
}

/// <summary>
/// Gemeinsame Regeln der Benachrichtigungs-Warteschlange für alle Versandkanäle: Fälligkeit, Wiederholung mit
/// wachsendem Abstand (höchstens <see cref="MaxRetryInterval"/>) und Aufgabe nach <see cref="GiveUpAfter"/>.
/// </summary>
public static class OutboxQueue
{
    public static readonly TimeSpan MaxRetryInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);

    /// <summary>Noch nicht versendete Nachrichten; zurückgehaltene Rücksetzungen erst nach Versand bzw. Aufgabe der Sammelbenachrichtigung.</summary>
    public static IQueryable<NotificationOutbox> Pending(AlarmDbContext db, NotificationChannel channel) => db.Outbox
        .Where(o => o.Channel == channel && o.SentUtc == null && !o.Abandoned
                    && (o.HeldBy == null || o.HeldBy.SentUtc != null || o.HeldBy.Abandoned));

    /// <summary>Fällige Nachrichten.</summary>
    public static IQueryable<NotificationOutbox> Due(AlarmDbContext db, NotificationChannel channel, DateTime now) =>
        Pending(db, channel).Where(o => o.NextAttemptUtc == null || o.NextAttemptUtc <= now).OrderBy(o => o.Id);

    /// <summary>Nachrichten, die schon einmal fällig waren und nicht versendet werden konnten (Verzögerung bzw. Sammelzeit abgelaufen).</summary>
    public static IQueryable<NotificationOutbox> Retrying(AlarmDbContext db, NotificationChannel channel) =>
        Pending(db, channel).Where(o => o.Attempts > 0 || o.LastError != null);

    /// <summary>Abstand bis zum nächsten Versuch: 30 s, verdoppelt je Fehlversuch, höchstens <see cref="MaxRetryInterval"/>.</summary>
    public static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(MaxRetryInterval.TotalSeconds, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));

    /// <param name="permanent">Keine Wiederholung sinnvoll (z. B. Empfänger dauerhaft abgelehnt).</param>
    public static void RecordFailure(NotificationOutbox o, string error, bool permanent, DateTime now)
    {
        o.Attempts++;
        o.LastError = error.Length > 1000 ? error[..1000] : error;
        o.Abandoned = permanent || now - o.CreatedUtc >= GiveUpAfter;
        o.NextAttemptUtc = now + RetryDelay(o.Attempts);
    }

    /// <summary>
    /// Nicht eingerichteter Versand: Nachrichten warten, bis er eingerichtet ist, höchstens bis <see cref="GiveUpAfter"/>
    /// nach ihrer Erzeugung – sonst gingen nach langer Zeit ohne Einrichtung alle alten Nachrichten auf einmal hinaus.
    /// Wartezeiten zählen nicht als Versuch; die Aufgabe selbst zählt als Fehlversuch, damit sie im Status erscheint.
    /// </summary>
    public static void RecordNotConfigured(IEnumerable<NotificationOutbox> due, string error, DateTime now)
    {
        foreach (var o in due)
        {
            o.LastError = error;
            o.NextAttemptUtc = now + MaxRetryInterval;
            if (now - o.CreatedUtc >= GiveUpAfter)
            {
                o.Abandoned = true;
                o.Attempts = Math.Max(o.Attempts, 1);
                o.NextAttemptUtc = now;
            }
        }
    }

    /// <summary>Bis zum nächsten fälligen Eintrag warten (Sammel- und Verzögerungszeiten sekundengenau), höchstens <paramref name="max"/>.</summary>
    public static async Task<TimeSpan> NextWaitAsync(AlarmDbContext db, NotificationChannel channel, DateTime now, TimeSpan max, CancellationToken ct)
    {
        var next = await db.Outbox
            .Where(o => o.Channel == channel && o.SentUtc == null && !o.Abandoned && o.NextAttemptUtc > now)
            .MinAsync(o => o.NextAttemptUtc, ct);
        return next is { } n && n - now < max ? n - now + TimeSpan.FromMilliseconds(50) : max;
    }

    /// <summary>Nachrichten in Wiederholung sofort erneut versuchen; Verzögerung und Sammelzeit bleiben unberührt.</summary>
    public static Task RetryNowAsync(AlarmDbContext db, NotificationChannel channel, DateTime now, CancellationToken ct) =>
        Retrying(db, channel).ExecuteUpdateAsync(s => s.SetProperty(o => o.NextAttemptUtc, now), ct);

    public static async Task<DeliveryStatus> GetStatusAsync(AlarmDbContext db, NotificationChannel channel, bool configured, DateTime now, CancellationToken ct)
    {
        var since = now - TimeSpan.FromHours(24);
        var open = db.Outbox.Where(o => o.Channel == channel && o.SentUtc == null);
        // Aufgegeben nach Fehlversuchen (nicht: entfallene verzögerte Meldungen, Attempts = 0); der letzte Versuch
        // liegt höchstens ein Wiederholungsintervall vor NextAttemptUtc.
        var abandoned = open.Where(o => o.Abandoned && o.Attempts > 0 && o.NextAttemptUtc >= since);
        var retrying = open.Where(o => !o.Abandoned && o.Attempts > 0);
        return new DeliveryStatus(
            configured,
            await open.CountAsync(o => !o.Abandoned, ct),
            await retrying.CountAsync(ct),
            await abandoned.CountAsync(ct),
            await retrying.Concat(abandoned).OrderByDescending(o => o.Id).Select(o => o.LastError).FirstOrDefaultAsync(ct));
    }
}
