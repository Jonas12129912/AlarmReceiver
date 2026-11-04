using System.Net;
using System.Text;
using System.Text.Json;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

/// <summary>Anfrageaufbau der SMS-Versandwege (Vorlagen, Kodierung, Nummernformat, Auswertung).</summary>
public sealed class SmsGatewayRequestTests
{
    private static SmsGateway Preset(string key) => SmsGatewayPresets.All.Single(p => p.Key == key).Create();

    [Theory]
    [InlineData("0151 1234567", SmsNumberFormat.Plus, "+491511234567")]
    [InlineData("+49 (0)151 / 123-45 67", SmsNumberFormat.DoubleZero, "00491511234567")]
    [InlineData("0049 151 1234567", SmsNumberFormat.Digits, "491511234567")]
    [InlineData("+491511234567", SmsNumberFormat.National, "01511234567")]
    [InlineData("+43 664 1234567", SmsNumberFormat.National, "00436641234567")]
    [InlineData("+43 664 1234567", SmsNumberFormat.Plus, "+436641234567")]
    public void Numbers_are_normalized(string raw, SmsNumberFormat format, string expected) =>
        Assert.Equal(expected, SmsGatewayRequest.NormalizeNumber(raw, format, "49"));

    [Theory]
    [InlineData("")]
    [InlineData("1511234567")] // ohne Vorwahl nicht eindeutig
    [InlineData("0151 12a4567")]
    [InlineData("++49151")]
    [InlineData("0123")]
    public void Invalid_numbers_are_rejected(string raw) =>
        Assert.Null(SmsGatewayRequest.NormalizeNumber(raw, SmsNumberFormat.Plus, "49"));

    [Fact]
    public void Long_texts_are_split_at_word_boundaries_or_truncated()
    {
        var text = string.Join(' ', Enumerable.Repeat("Einbruch", 30)); // 269 Zeichen
        var parts = SmsGatewayRequest.SplitText(text, 160, SmsLongText.Split);
        Assert.Equal(2, parts.Count);
        Assert.All(parts, p => Assert.True(p.Length <= 160));
        Assert.Equal(text, string.Join(' ', parts));

        var cut = Assert.Single(SmsGatewayRequest.SplitText(text, 160, SmsLongText.Truncate));
        Assert.Equal(160, cut.Length);
        Assert.EndsWith("…", cut);

        Assert.Single(SmsGatewayRequest.SplitText(text, 0, SmsLongText.Split));
    }

    [Fact]
    public async Task Cm_preset_sends_json_with_token_header()
    {
        var g = Preset("cm");
        Assert.Null(SmsGatewayRequest.Validate(g));
        using var request = SmsGatewayRequest.Build(g, "00491511234567", "Einbruch \"Halle\"\nLinie 3 – Größe", "geheim-123");

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://gw.messaging.cm.com/v1.0/message", request.RequestUri!.ToString());
        Assert.Equal("geheim-123", Assert.Single(request.Headers.GetValues("X-CM-PRODUCTTOKEN")));
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);

        using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync());
        var msg = doc.RootElement.GetProperty("messages").GetProperty("msg")[0];
        Assert.Equal("AlarmRcv", msg.GetProperty("from").GetString());
        Assert.Equal("00491511234567", msg.GetProperty("to")[0].GetProperty("number").GetString());
        Assert.Equal("Einbruch \"Halle\"\nLinie 3 – Größe", msg.GetProperty("body").GetProperty("content").GetString());

        Assert.Contains(SmsGatewayRequest.Masked, await SmsGatewayRequest.DescribeAsync(request, "geheim-123", default));
        Assert.DoesNotContain("geheim-123", await SmsGatewayRequest.DescribeAsync(request, "geheim-123", default));
    }

    [Fact]
    public async Task Lancom_preset_sends_get_with_basic_auth()
    {
        var g = Preset("lancom");
        Assert.Null(SmsGatewayRequest.Validate(g));
        using var request = SmsGatewayRequest.Build(g, "01511234567", "Brand & Rauch: Linie 5", "pw");

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Content);
        Assert.Equal("https://192.168.1.254/sms/?DestinationAddress=01511234567&Content=Brand%20%26%20Rauch%3A%20Linie%205&oldauth",
            request.RequestUri!.AbsoluteUri);
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("root:pw", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
        Assert.DoesNotContain("pw", (await SmsGatewayRequest.DescribeAsync(request, "pw", default)).Replace("/sms/", ""));
    }

    [Fact]
    public async Task Form_body_is_url_encoded()
    {
        var g = new SmsGateway
        {
            Name = "Formular", Url = "https://sms.example.org/send", BodyFormat = SmsBodyFormat.Form,
            Body = "to={{Nummer}}&msg={{Text}}&key={{Token}}",
        };
        Assert.Null(SmsGatewayRequest.Validate(g));
        using var request = SmsGatewayRequest.Build(g, "+491511234567", "a&b=c ä", "k+1");
        Assert.Equal("to=%2B491511234567&msg=a%26b%3Dc%20%C3%A4&key=k%2B1", await request.Content!.ReadAsStringAsync());
        Assert.Equal("application/x-www-form-urlencoded", request.Content.Headers.ContentType!.ToString());
    }

    [Fact]
    public void Validation_reports_template_errors()
    {
        var g = new SmsGateway { Name = "x", Url = "https://sms.example.org/?to={{Nummer}}", Method = SmsHttpMethod.Get, BodyFormat = SmsBodyFormat.None };
        Assert.Contains("{{Text}}", SmsGatewayRequest.Validate(g));
        g.Url += "&t={{Text}}&x={{Unbekannt}}";
        Assert.Contains("unbekannter Platzhalter {{Unbekannt}}", SmsGatewayRequest.Validate(g));
        g.Url = "ftp://x/{{Nummer}}{{Text}}";
        Assert.Contains("http", SmsGatewayRequest.Validate(g));

        var json = new SmsGateway { Name = "j", Url = "https://x.example.org", Body = "{ \"to\": {{Nummer}}, \"t\": \"{{Text}}\" " };
        Assert.Contains("JSON", SmsGatewayRequest.Validate(json));
        json.Body = "{ \"to\": \"{{Nummer}}\", \"t\": \"{{Text}}\" }";
        Assert.Null(SmsGatewayRequest.Validate(json));
        json.CertificateSha256 = "AB:CD";
        Assert.Contains("SHA-256", SmsGatewayRequest.Validate(json));
    }

    [Fact]
    public void Responses_are_evaluated()
    {
        var g = Preset("cm");
        Assert.Null(SmsGatewayRequest.Evaluate(g, HttpStatusCode.OK, """{"details":"Created 1 message(s)","errorCode":0,"messages":[{"status":"Accepted"}]}"""));
        Assert.Contains("101", SmsGatewayRequest.Evaluate(g, HttpStatusCode.OK, """{"details":"No account found","errorCode":101,"messages":[]}"""));
        Assert.Contains("HTTP 401", SmsGatewayRequest.Evaluate(g, HttpStatusCode.Unauthorized, "denied"));
        Assert.Contains("kein JSON", SmsGatewayRequest.Evaluate(g, HttpStatusCode.OK, "OK"));

        g.SuccessJsonPath = "messages.0.status";
        g.SuccessJsonValue = "accepted";
        Assert.Null(SmsGatewayRequest.Evaluate(g, HttpStatusCode.OK, """{"messages":[{"status":"Accepted"}]}"""));

        var lancom = Preset("lancom");
        Assert.Null(SmsGatewayRequest.Evaluate(lancom, HttpStatusCode.OK, "<html>…</html>"));
        lancom.SuccessContains = "erfolgreich";
        Assert.NotNull(SmsGatewayRequest.Evaluate(lancom, HttpStatusCode.OK, "<html>Fehler</html>"));
    }
}

/// <summary>SMS-Versand aus der Warteschlange: Reihenfolge der Versandwege, Teile, Wiederholung, Aufgabe.</summary>
public sealed class SmsSenderTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 13, 8, 0, 0, TimeSpan.Zero));
    private readonly StubHandler _http = new();
    private DbFactory _factory = default!;
    private SmsSender _sender = default!;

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

    /// <summary>Antwortet je Host mit einem festen Status; zeichnet alle Anfragen auf.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        public Dictionary<string, (HttpStatusCode Status, string Body)> Responses { get; } = [];
        /// <summary>Je Host vorrangig abzuarbeitende Status (z. B. erst OK, dann Fehler).</summary>
        public Dictionary<string, Queue<HttpStatusCode>> Sequence { get; } = [];
        public List<(string Host, string Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var host = request.RequestUri!.Host;
            Requests.Add((host, request.RequestUri.AbsoluteUri));
            if (Sequence.TryGetValue(host, out var next) && next.Count > 0)
                return Task.FromResult(new HttpResponseMessage(next.Dequeue()) { Content = new StringContent("") });
            if (!Responses.TryGetValue(host, out var r)) throw new HttpRequestException($"Host {host} nicht erreichbar");
            return Task.FromResult(new HttpResponseMessage(r.Status) { Content = new StringContent(r.Body) });
        }
    }

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        await using var db = _factory.CreateDbContext();
        await db.Database.MigrateAsync();
        _sender = new SmsSender(_factory, new PlainProtector(), _time, new LiveUpdates(), NullLogger<SmsSender>.Instance, _http);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private async Task AddGatewayAsync(string name, string host, int order, bool enabled = true, int maxLength = 0, string countryCode = "49")
    {
        await using var db = _factory.CreateDbContext();
        db.SmsGateways.Add(new SmsGateway
        {
            Name = name, SortOrder = order, Enabled = enabled, Method = SmsHttpMethod.Get, BodyFormat = SmsBodyFormat.None,
            Url = $"https://{host}/send?to={{{{Nummer}}}}&text={{{{Text}}}}", MaxLength = maxLength, CountryCode = countryCode,
        });
        await db.SaveChangesAsync();
    }

    private async Task<long> QueueAsync(string recipient, string body = "Einbruch Halle")
    {
        await using var db = _factory.CreateDbContext();
        var o = new NotificationOutbox { Channel = NotificationChannel.Sms, Recipient = recipient, Body = body, CreatedUtc = Now };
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
    public async Task Falls_back_to_next_gateway_in_order()
    {
        await AddGatewayAsync("Router", "router.example.org", 0);
        await AddGatewayAsync("Abgeschaltet", "off.example.org", 1, enabled: false);
        await AddGatewayAsync("Anbieter", "provider.example.org", 2);
        _http.Responses["router.example.org"] = (HttpStatusCode.ServiceUnavailable, "kein Netz");
        _http.Responses["provider.example.org"] = (HttpStatusCode.OK, "ok");
        var id = await QueueAsync("0151 1234567");

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.NotNull(o.SentUtc);
        Assert.Equal("Anbieter", o.SentVia);
        Assert.Null(o.LastError);
        Assert.Equal(["router.example.org", "provider.example.org"], _http.Requests.Select(r => r.Host));
        Assert.Contains("to=%2B491511234567", _http.Requests[1].Uri);
        Assert.False((await _sender.GetStatusAsync()).HasProblem);
    }

    [Fact]
    public async Task All_gateways_failing_is_retried_and_reported()
    {
        await AddGatewayAsync("Router", "router.example.org", 0);
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Responses["provider.example.org"] = (HttpStatusCode.BadRequest, "invalid");
        var id = await QueueAsync("+491511234567");

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.Null(o.SentUtc);
        Assert.False(o.Abandoned);
        Assert.Equal(1, o.Attempts);
        Assert.Contains("Router: Host router.example.org nicht erreichbar", o.LastError);
        Assert.Contains("Anbieter: HTTP 400", o.LastError);
        Assert.Equal(Now + OutboxQueue.RetryDelay(1), o.NextAttemptUtc);
        var status = await _sender.GetStatusAsync();
        Assert.True(status.HasProblem);
        Assert.Equal(1, status.Retrying);

        // nach Ablauf der Wartezeit über den wieder erreichbaren Router
        _http.Responses["router.example.org"] = (HttpStatusCode.OK, "");
        _time.Advance(OutboxQueue.RetryDelay(1));
        await _sender.ProcessOutboxAsync(default);
        Assert.Equal("Router", (await GetAsync(id)).SentVia);
    }

    [Fact]
    public async Task Invalid_number_is_abandoned_immediately()
    {
        await AddGatewayAsync("Anbieter", "provider.example.org", 0);
        _http.Responses["provider.example.org"] = (HttpStatusCode.OK, "");
        var id = await QueueAsync("1234");

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.True(o.Abandoned);
        Assert.Contains("Ungültige Mobilnummer", o.LastError);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Invalid_number_is_abandoned_even_after_an_unreachable_gateway()
    {
        await AddGatewayAsync("Router", "router.example.org", 0);
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Responses["provider.example.org"] = (HttpStatusCode.OK, "");
        await QueueAsync("0151 1234567"); // Router fällt dabei für den Durchlauf aus
        var id = await QueueAsync("1234");

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.True(o.Abandoned);
        Assert.Contains("Ungültige Mobilnummer", o.LastError);
    }

    [Fact]
    public async Task Number_invalid_for_one_gateway_is_sent_over_the_next()
    {
        await AddGatewayAsync("Router", "router.example.org", 0, countryCode: "0"); // nationale Nummer hier nicht umsetzbar
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Responses["router.example.org"] = (HttpStatusCode.OK, "");
        _http.Responses["provider.example.org"] = (HttpStatusCode.OK, "");
        var id = await QueueAsync("0151 1234567");

        await _sender.ProcessOutboxAsync(default);

        Assert.Equal("Anbieter", (await GetAsync(id)).SentVia);
        Assert.Equal(["provider.example.org"], _http.Requests.Select(r => r.Host));
    }

    [Fact]
    public async Task Parts_already_sent_are_not_repeated_on_failover()
    {
        await AddGatewayAsync("Router", "router.example.org", 0, maxLength: 160);
        await AddGatewayAsync("Anbieter", "provider.example.org", 1);
        _http.Sequence["router.example.org"] = new([HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable]);
        _http.Responses["provider.example.org"] = (HttpStatusCode.OK, "");
        var words = Enumerable.Range(1, 60).Select(i => $"W{i:00}").ToList();
        var id = await QueueAsync("0151 1234567", string.Join(' ', words));

        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.Equal("Anbieter", o.SentVia);
        var rest = Uri.UnescapeDataString(_http.Requests.Last().Uri);
        Assert.Equal("provider.example.org", _http.Requests.Last().Host);
        Assert.DoesNotContain("W01", rest);
        Assert.Contains("W60", rest);
        var first = Uri.UnescapeDataString(_http.Requests[0].Uri);
        var lastOfFirst = words.Last(w => first.Contains(w));
        var next = words[words.IndexOf(lastOfFirst) + 1];
        Assert.Contains($"text={next}", rest); // nahtlos ab dem ersten nicht versendeten Wort
    }

    [Fact]
    public async Task Without_gateway_messages_wait()
    {
        var id = await QueueAsync("0151 1234567");
        await _sender.ProcessOutboxAsync(default);

        var o = await GetAsync(id);
        Assert.Null(o.SentUtc);
        Assert.False(o.Abandoned);
        Assert.Contains("nicht eingerichtet", o.LastError);
        Assert.True((await _sender.GetStatusAsync()).NotConfiguredButWaiting);
    }

    [Fact]
    public async Task Long_text_is_sent_in_parts_over_one_gateway()
    {
        await AddGatewayAsync("Router", "router.example.org", 0, maxLength: 160);
        _http.Responses["router.example.org"] = (HttpStatusCode.OK, "");
        var id = await QueueAsync("0151 1234567", string.Join(' ', Enumerable.Repeat("Sabotage", 25)));

        await _sender.ProcessOutboxAsync(default);

        Assert.NotNull((await GetAsync(id)).SentUtc);
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task Test_send_returns_request_and_response()
    {
        _http.Responses["gw.messaging.cm.com"] = (HttpStatusCode.OK, """{"errorCode":0,"details":"Created 1 message(s)"}""");
        var g = SmsGatewayPresets.All.Single(p => p.Key == "cm").Create();
        g.ProtectedSecret = "token-xyz";

        var result = Assert.Single(await _sender.SendTestAsync(g, "0151 1234567", "Test", default));

        Assert.True(result.Success);
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("Created 1 message", result.Response);
        Assert.Contains("X-CM-PRODUCTTOKEN: " + SmsGatewayRequest.Masked, result.Request);
        Assert.DoesNotContain("token-xyz", result.Request);
        Assert.Contains("00491511234567", result.Request);
        await Assert.ThrowsAsync<FormatException>(() => _sender.SendTestAsync(g, "abc", "Test", default));
    }
}
