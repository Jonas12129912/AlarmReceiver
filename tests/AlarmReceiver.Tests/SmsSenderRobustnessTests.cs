using System.Net;
using System.Security.Cryptography;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

/// <summary>
/// SMS-Versand bei Fehlern außerhalb der HTTP-Anfrage (Geheimnis nicht lesbar, ungültiger Zeichensatz, sonstige
/// Ausnahmen), übersprungene Versandwege und Aufgabe ohne Einrichtung.
/// </summary>
public sealed class SmsSenderRobustnessTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 13, 20, 0, 0, TimeSpan.Zero));
    private readonly Handler _http = new();
    private DbFactory _factory = default!;
    private SmsSender _sender = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    /// <summary>„kaputt“ lässt sich nicht entschlüsseln (z. B. Schlüsselring verloren).</summary>
    private sealed class Protector : ISecretProtector
    {
        public string Protect(string plain) => plain;
        public string Unprotect(string p) => p == "kaputt" ? throw new CryptographicException("Schlüssel nicht gefunden") : p;
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];
        public Dictionary<string, Func<HttpResponseMessage>> Responses { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var host = request.RequestUri!.Host;
            Hosts.Add(host);
            if (!Responses.TryGetValue(host, out var r)) throw new HttpRequestException($"Host {host} nicht erreichbar");
            return Task.FromResult(r());
        }
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("ok") };

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        await using var db = _factory.CreateDbContext();
        await db.Database.MigrateAsync();
        _sender = new SmsSender(_factory, new Protector(), _time, new LiveUpdates(), NullLogger<SmsSender>.Instance, _http);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private async Task AddGatewayAsync(string name, string host, int order, string? secret = null, string? successContains = null)
    {
        await using var db = _factory.CreateDbContext();
        db.SmsGateways.Add(new SmsGateway
        {
            Name = name, SortOrder = order, Method = SmsHttpMethod.Get, BodyFormat = SmsBodyFormat.None,
            Url = $"https://{host}/send?to={{{{Nummer}}}}&text={{{{Text}}}}&key={{{{Token}}}}", ProtectedSecret = secret,
            SuccessContains = successContains,
        });
        await db.SaveChangesAsync();
    }

    private async Task<long> QueueAsync(string body = "Einbruch Halle")
    {
        await using var db = _factory.CreateDbContext();
        var o = new NotificationOutbox { Channel = NotificationChannel.Sms, Recipient = "0151 1234567", Body = body, CreatedUtc = Now };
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
    public async Task Unreadable_secret_fails_only_that_gateway()
    {
        await AddGatewayAsync("Router", "router.example.org", 0, secret: "kaputt");
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Responses["provider.example.org"] = Ok;
        var id = await QueueAsync();

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.Equal("Anbieter", o.SentVia);
        Assert.Equal(["provider.example.org"], _http.Hosts);
    }

    [Fact]
    public async Task Unreadable_secret_of_only_gateway_is_a_recorded_failure_and_given_up_eventually()
    {
        await AddGatewayAsync("Router", "router.example.org", 0, secret: "kaputt");
        var id = await QueueAsync();

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.Null(o.SentUtc);
        Assert.Equal(1, o.Attempts);
        Assert.Contains("Router: Passwort bzw. Token nicht lesbar", o.LastError);
        Assert.Equal(Now + OutboxQueue.RetryDelay(1), o.NextAttemptUtc);
        Assert.True((await _sender.GetStatusAsync()).HasProblem);

        _time.Advance(TimeSpan.FromHours(25));
        await _sender.ProcessOutboxAsync(default);
        Assert.True((await GetAsync(id)).Abandoned);
    }

    [Fact]
    public async Task Any_exception_of_a_gateway_falls_back_to_the_next()
    {
        await AddGatewayAsync("Router", "router.example.org", 0);
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Responses["router.example.org"] = () => throw new InvalidOperationException("unerwartet");
        _http.Responses["provider.example.org"] = Ok;
        var id = await QueueAsync();

        await _sender.ProcessOutboxAsync(default);

        Assert.Equal("Anbieter", (await GetAsync(id)).SentVia);
    }

    [Fact]
    public async Task Response_with_unknown_charset_is_read_as_utf8()
    {
        await AddGatewayAsync("Router", "router.example.org", 0, successContains: "ok");
        _http.Responses["router.example.org"] = () =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("ok"u8.ToArray()) };
            r.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=utf-99");
            return r;
        };
        var id = await QueueAsync();

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.Equal("Router", o.SentVia);
        Assert.Equal(1, o.Attempts);
    }

    [Fact]
    public async Task Unreachable_gateway_is_skipped_for_the_rest_of_the_run()
    {
        await AddGatewayAsync("Router", "router.example.org", 0);
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Responses["provider.example.org"] = Ok;
        var ids = new[] { await QueueAsync("A"), await QueueAsync("B"), await QueueAsync("C") };

        await _sender.ProcessOutboxAsync(default);

        Assert.Equal(1, _http.Hosts.Count(h => h == "router.example.org"));
        Assert.Equal(3, _http.Hosts.Count(h => h == "provider.example.org"));
        foreach (var id in ids) Assert.Equal("Anbieter", (await GetAsync(id)).SentVia);

        // nächster Durchlauf: der Router wird wieder zuerst versucht
        _http.Responses["router.example.org"] = Ok;
        var next = await QueueAsync("D");
        await _sender.ProcessOutboxAsync(default);
        Assert.Equal("Router", (await GetAsync(next)).SentVia);
    }

    [Fact]
    public async Task Gateway_answering_with_error_is_not_skipped()
    {
        await AddGatewayAsync("Router", "router.example.org", 0);
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Responses["router.example.org"] = () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("Nummer gesperrt") };
        _http.Responses["provider.example.org"] = Ok;
        await QueueAsync("A");
        await QueueAsync("B");

        await _sender.ProcessOutboxAsync(default);

        Assert.Equal(2, _http.Hosts.Count(h => h == "router.example.org"));
    }

    [Fact]
    public async Task Without_gateway_messages_are_given_up_after_24_hours()
    {
        var id = await QueueAsync();
        await _sender.ProcessOutboxAsync(default);
        _time.Advance(TimeSpan.FromHours(23));
        await _sender.ProcessOutboxAsync(default);
        Assert.False((await GetAsync(id)).Abandoned);

        _time.Advance(TimeSpan.FromHours(1));
        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.True(o.Abandoned);
        Assert.Null(o.SentUtc);
        Assert.Contains("nicht eingerichtet", o.LastError);
        var status = await _sender.GetStatusAsync();
        Assert.Equal((0, 0, 1), (status.Waiting, status.Retrying, status.AbandonedLast24h));
        Assert.True(status.HasProblem);
        Assert.Contains("nicht eingerichtet", status.LastError);

        // später eingerichtet: die alte Nachricht geht nicht mehr hinaus
        await AddGatewayAsync("Anbieter", "provider.example.org", 0);
        _http.Responses["provider.example.org"] = Ok;
        await _sender.ProcessOutboxAsync(default);
        Assert.Empty(_http.Hosts);
    }

    [Theory]
    [InlineData("x y+z/w=")]
    [InlineData("a&b=c ä")]
    public async Task Description_masks_secret_in_every_encoding(string secret)
    {
        var g = new SmsGateway
        {
            Name = "x", Url = "https://sms.example.org/send?to={{Nummer}}&text={{Text}}&key={{Token}}",
            BodyFormat = SmsBodyFormat.Json, Body = "{ \"token\": \"{{Token}}\", \"to\": \"{{Nummer}}\" }",
            Headers = "X-Token: {{Token}}",
        };
        using var request = SmsGatewayRequest.Build(g, "+491511234567", "Test", secret);
        var description = await SmsGatewayRequest.DescribeAsync(request, secret, default);

        Assert.DoesNotContain(secret, description);
        Assert.DoesNotContain(Uri.EscapeDataString(secret), description);
        Assert.DoesNotContain(request.RequestUri!.ToString().Split("key=")[1], description);
        Assert.Contains("key=" + SmsGatewayRequest.Masked, description);
        Assert.Contains("X-Token: " + SmsGatewayRequest.Masked, description);
        Assert.Contains("\"token\": \"" + SmsGatewayRequest.Masked + "\"", description);
    }
}
