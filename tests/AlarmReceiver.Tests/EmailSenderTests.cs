using System.Net;
using System.Net.Sockets;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

/// <summary>Versand, Wiederholung und Aufgabe von E-Mails gegen einen minimalen SMTP-Server.</summary>
public sealed class EmailSenderTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 5, 8, 0, 0, TimeSpan.Zero));
    private readonly FakeSmtpServer _smtp = new();
    private DbFactory _factory = default!;
    private EmailSender _sender = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plain) => plain;
        public string Unprotect(string protectedValue) => protectedValue;
    }

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            db.SmtpSettings.Add(new SmtpSettings
            {
                Enabled = true, Host = "127.0.0.1", Port = _smtp.Port, Security = SmtpSecurity.None, FromAddress = "ar@example.org",
            });
            await db.SaveChangesAsync();
        }
        _sender = new EmailSender(_factory, new PlainProtector(), _time, new LiveUpdates(),
            new BrandingService(_factory, _time), NullLogger<EmailSender>.Instance);
    }

    public Task DisposeAsync()
    {
        _smtp.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private async Task<long> QueueAsync(string recipient, DateTime? nextAttempt = null, int attempts = 0, string? lastError = null)
    {
        await using var db = _factory.CreateDbContext();
        var o = new NotificationOutbox
        {
            Channel = NotificationChannel.Email, Recipient = recipient, Subject = "Alarm", Body = "<p>Alarm</p>", IsHtml = true,
            CreatedUtc = Now, NextAttemptUtc = nextAttempt, Attempts = attempts, LastError = lastError,
        };
        db.Outbox.Add(o);
        await db.SaveChangesAsync();
        return o.Id;
    }

    private async Task<NotificationOutbox> GetAsync(long id)
    {
        await using var db = _factory.CreateDbContext();
        return await db.Outbox.AsNoTracking().SingleAsync(o => o.Id == id);
    }

    [Fact]
    public void Retry_interval_doubles_up_to_five_minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), EmailSender.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(60), EmailSender.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(240), EmailSender.RetryDelay(4));
        Assert.Equal(TimeSpan.FromMinutes(5), EmailSender.RetryDelay(5));
        Assert.Equal(TimeSpan.FromMinutes(5), EmailSender.RetryDelay(100));
    }

    [Fact]
    public async Task Server_outage_is_retried_until_24_hours_then_given_up()
    {
        _smtp.Stop();
        var id = await QueueAsync("wache@example.org");

        // Wiederholung mit wachsendem Abstand, dann höchstens alle 5 Minuten; nach 23 h noch nicht aufgegeben
        for (int i = 0; i < 6; i++)
        {
            await _sender.ProcessOutboxAsync(default);
            _time.Advance(EmailSender.RetryDelay(i + 1));
        }
        _time.Advance(TimeSpan.FromHours(23));
        await _sender.ProcessOutboxAsync(default);
        var o = await GetAsync(id);
        Assert.Equal(7, o.Attempts);
        Assert.False(o.Abandoned);
        Assert.True(o.NextAttemptUtc - Now <= EmailSender.MaxRetryInterval);
        var status = await _sender.GetStatusAsync();
        Assert.Equal(1, status.Retrying);
        Assert.True(status.HasProblem);
        Assert.NotNull(status.LastError);

        _time.Advance(TimeSpan.FromHours(1));
        await _sender.ProcessOutboxAsync(default);
        o = await GetAsync(id);
        Assert.True(o.Abandoned);
        status = await _sender.GetStatusAsync();
        Assert.Equal(0, status.Retrying);
        Assert.Equal(1, status.AbandonedLast24h);

        // einen Tag später kein Problem mehr
        _time.Advance(TimeSpan.FromHours(25));
        Assert.False((await _sender.GetStatusAsync()).HasProblem);
    }

    [Fact]
    public async Task Dropped_delayed_notification_is_not_a_delivery_problem()
    {
        await using (var db = _factory.CreateDbContext())
        {
            // vor Ablauf der Verzögerung zurückgesetzt: entfällt planmäßig (NotificationPlanner)
            db.Outbox.Add(new NotificationOutbox
            {
                Channel = NotificationChannel.Email, Recipient = "wache@example.org", Subject = "Alarm", Body = "x",
                CreatedUtc = Now, NextAttemptUtc = Now.AddMinutes(5), DelayedUntilUtc = Now.AddMinutes(5), Abandoned = true,
            });
            await db.SaveChangesAsync();
        }
        Assert.False((await _sender.GetStatusAsync()).HasProblem);
    }

    [Fact]
    public async Task Permanently_rejected_recipient_is_given_up_at_once_others_are_sent()
    {
        _smtp.RejectRecipient("falsch@example.org");
        var bad = await QueueAsync("falsch@example.org");
        var good = await QueueAsync("wache@example.org");

        await _sender.ProcessOutboxAsync(default);

        var b = await GetAsync(bad);
        Assert.True(b.Abandoned);
        Assert.Equal(1, b.Attempts);
        Assert.NotNull((await GetAsync(good)).SentUtc);
        Assert.Equal(["wache@example.org"], _smtp.Delivered);
    }

    [Fact]
    public async Task After_successful_connection_waiting_retries_go_out_at_once()
    {
        // wartet nach Fehlversuchen noch 5 Minuten bzw. nach „nicht eingerichtet“
        var retry = await QueueAsync("a@example.org", Now.AddMinutes(5), attempts: 3, lastError: "Connection refused");
        var unconfigured = await QueueAsync("b@example.org", Now.AddMinutes(5), lastError: "nicht konfiguriert");
        // in Verzögerung bzw. Sammelzeit: bleibt unberührt
        var delayed = await QueueAsync("c@example.org", Now.AddMinutes(5));
        // neue Meldung löst den Versanddurchlauf aus
        var fresh = await QueueAsync("d@example.org");

        await _sender.ProcessOutboxAsync(default);

        Assert.NotNull((await GetAsync(retry)).SentUtc);
        Assert.NotNull((await GetAsync(unconfigured)).SentUtc);
        Assert.NotNull((await GetAsync(fresh)).SentUtc);
        Assert.Null((await GetAsync(delayed)).SentUtc);
        Assert.False((await _sender.GetStatusAsync()).HasProblem);
    }

    [Fact]
    public async Task Retry_now_makes_only_retries_due()
    {
        var retry = await QueueAsync("a@example.org", Now.AddMinutes(5), attempts: 2, lastError: "Connection refused");
        var delayed = await QueueAsync("c@example.org", Now.AddMinutes(5));

        await _sender.RetryNowAsync();

        await using var db = _factory.CreateDbContext();
        var due = await EmailSender.Due(db, Now).Select(o => o.Id).ToListAsync();
        Assert.Equal([retry], due);
        Assert.DoesNotContain(delayed, due);
    }

    /// <summary>Minimaler SMTP-Server: nimmt Nachrichten an, lehnt einzelne Empfänger dauerhaft ab (550).</summary>
    private sealed class FakeSmtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly HashSet<string> _rejected = new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cts = new();

        public FakeSmtpServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }
        public List<string> Delivered { get; } = [];

        public void RejectRecipient(string address) => _rejected.Add(address);

        /// <summary>Port schließen (Server nicht erreichbar).</summary>
        public void Stop()
        {
            _cts.Cancel();
            _listener.Stop();
        }

        public void Dispose() => Stop();

        private async Task AcceptAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    await HandleAsync(client);
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { }
        }

        private async Task HandleAsync(TcpClient client)
        {
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake ESMTP");
            var recipients = new List<string>();
            while (await reader.ReadLineAsync() is { } line)
            {
                var cmd = line.Length >= 4 ? line[..4].ToUpperInvariant() : line.ToUpperInvariant();
                switch (cmd)
                {
                    case "EHLO" or "HELO": await writer.WriteLineAsync("250 fake"); break;
                    case "MAIL": recipients.Clear(); await writer.WriteLineAsync("250 OK"); break;
                    case "RCPT":
                        var address = line[(line.IndexOf('<') + 1)..line.IndexOf('>')];
                        if (_rejected.Contains(address)) await writer.WriteLineAsync("550 5.1.1 Mailbox unavailable");
                        else { recipients.Add(address); await writer.WriteLineAsync("250 OK"); }
                        break;
                    case "DATA":
                        await writer.WriteLineAsync("354 Go ahead");
                        while (await reader.ReadLineAsync() is { } data && data != ".") { }
                        Delivered.AddRange(recipients);
                        await writer.WriteLineAsync("250 Queued");
                        break;
                    case "RSET": recipients.Clear(); await writer.WriteLineAsync("250 OK"); break;
                    case "QUIT": await writer.WriteLineAsync("221 Bye"); return;
                    default: await writer.WriteLineAsync("250 OK"); break;
                }
            }
        }
    }
}
