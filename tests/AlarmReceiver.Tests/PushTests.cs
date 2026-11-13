using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlarmReceiver.AppContracts;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

/// <summary>Verschlüsselung des Push-Inhalts (gemeinsam von Dienst und App genutzt).</summary>
public sealed class PushCryptoTests
{
    [Fact]
    public void Content_round_trips_and_is_bound_to_key_and_handle()
    {
        var key = RandomNumberGenerator.GetBytes(AppPush.KeyLength);
        var plain = Encoding.UTF8.GetBytes("{\"title\":\"Einbruch – Lager Nord\"}");
        var data = AppPushCrypto.Seal(key, "abcdef0123456789", plain);

        Assert.Equal("abcdef0123456789", data[AppPushCrypto.FieldHandle]);
        Assert.DoesNotContain("Einbruch", string.Concat(data.Values));
        Assert.Equal(plain, AppPushCrypto.Open(key, data));

        Assert.Null(AppPushCrypto.Open(RandomNumberGenerator.GetBytes(AppPush.KeyLength), data));
        var otherHandle = new Dictionary<string, string>(data) { [AppPushCrypto.FieldHandle] = "zzzzzz0123456789" };
        Assert.Null(AppPushCrypto.Open(key, otherHandle));
        var tampered = new Dictionary<string, string>(data);
        var bytes = Convert.FromBase64String(tampered[AppPushCrypto.FieldData]);
        bytes[0] ^= 1;
        tampered[AppPushCrypto.FieldData] = Convert.ToBase64String(bytes);
        Assert.Null(AppPushCrypto.Open(key, tampered));
        Assert.Null(AppPushCrypto.Open(key, new Dictionary<string, string> { ["v"] = "1" }));
    }

    [Theory]
    [InlineData("abcdef0123456789", true)]
    [InlineData("abcdef012345678", false)]   // zu kurz
    [InlineData("ABCDEF0123456789", false)]  // Großbuchstaben
    [InlineData("abcdef01234567-9", false)]
    public void Handles_are_validated(string handle, bool valid) => Assert.Equal(valid, AppPush.IsValidHandle(handle));

    [Fact]
    public void Service_account_is_validated_and_signs_assertion()
    {
        using var rsa = RSA.Create(2048);
        var json = PushTests.ServiceAccountJson(rsa, "alarm-test");
        var account = FcmServiceAccount.Parse(json);
        Assert.Equal("alarm-test", account.ProjectId);

        var jwt = account.CreateAssertion(new DateTimeOffset(2026, 11, 11, 20, 0, 0, TimeSpan.Zero)).Split('.');
        Assert.Equal(3, jwt.Length);
        var claims = JsonNode.Parse(Base64UrlDecode(jwt[1]))!;
        Assert.Equal("push@alarm-test.iam.gserviceaccount.com", claims["iss"]!.GetValue<string>());
        Assert.Equal(FcmServiceAccount.TokenUri, claims["aud"]!.GetValue<string>());
        Assert.Equal(FcmServiceAccount.Scope, claims["scope"]!.GetValue<string>());
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), Base64UrlDecode(jwt[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        Assert.Throws<FormatException>(() => FcmServiceAccount.Parse("{}"));
        Assert.Throws<FormatException>(() => FcmServiceAccount.Parse("kein json"));
        Assert.Throws<FormatException>(() => FcmServiceAccount.Parse(json.Replace("BEGIN PRIVATE KEY", "BEGIN KAPUTT")));
    }

    [Fact]
    public void Google_services_json_yields_app_configuration_for_our_package()
    {
        var config = FcmAppConfig.Parse(PushTests.GoogleServicesJson("alarm-test"));
        Assert.Equal(new AppPushFirebase("alarm-test", "1:123456789012:android:abc123", "AIzaTestKey_1-x", "123456789012"), config);

        var otherPackage = PushTests.GoogleServicesJson("alarm-test").Replace(AppPush.AndroidPackage, "com.example.other");
        Assert.Contains(AppPush.AndroidPackage, Assert.Throws<FormatException>(() => FcmAppConfig.Parse(otherPackage)).Message);
        Assert.Throws<FormatException>(() => FcmAppConfig.Parse("{}"));
        Assert.Throws<FormatException>(() => FcmAppConfig.Parse("kein json"));
        Assert.Throws<FormatException>(() => FcmAppConfig.Parse(PushTests.GoogleServicesJson("alarm-test").Replace("123456789012\"", "12x\"")));
    }

    private static byte[] Base64UrlDecode(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}

/// <summary>Registrierung, Auswahl der Meldungen und Versand der Push-Benachrichtigungen.</summary>
public sealed class PushTests : IAsyncLifetime
{
    private const string Project = "alarm-test";
    private const string Handle = "abcdef0123456789";
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 11, 20, 0, 0, TimeSpan.Zero));
    private readonly AuditActor _admin = new("admin", "10.0.0.5");
    private readonly byte[] _deviceKey = RandomNumberGenerator.GetBytes(AppPush.KeyLength);
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly StubFirebase _firebase = new();
    private DbFactory _factory = default!;
    private AppAccessService _access = default!;
    private PushService _push = default!;
    private PushSender _sender = default!;
    private AlarmProcessor _processor = default!;
    private int _siteId;
    private AppDeviceAccess _device = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plain) => "p:" + plain;
        public string Unprotect(string protectedValue) => protectedValue[2..];
    }

    /// <summary>Google-Anmeldung und FCM-Versand: zeichnet die Nachrichten auf, Antwort je Aufruf einstellbar.</summary>
    private sealed class StubFirebase : HttpMessageHandler
    {
        public List<JsonNode> Sent { get; } = [];
        public int TokenRequests { get; private set; }
        public Func<(HttpStatusCode, string)> SendResponse { get; set; } = () => (HttpStatusCode.OK, "{\"name\":\"projects/x/messages/1\"}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.ToString() == FcmServiceAccount.TokenUri)
            {
                TokenRequests++;
                return Json(HttpStatusCode.OK, "{\"access_token\":\"ya29.test\",\"expires_in\":3600}");
            }
            Assert.Equal($"https://fcm.googleapis.com/v1/projects/{Project}/messages:send", request.RequestUri.ToString());
            Assert.Equal("ya29.test", request.Headers.Authorization!.Parameter);
            Sent.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!);
            var (status, body) = SendResponse();
            return Json(status, body);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    public static string ServiceAccountJson(RSA rsa, string project) => new JsonObject
    {
        ["type"] = "service_account",
        ["project_id"] = project,
        ["private_key_id"] = "k1",
        ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
        ["client_email"] = $"push@{project}.iam.gserviceaccount.com",
        ["token_uri"] = "https://evil.example.org/token", // wird ignoriert
    }.ToJsonString();

    /// <summary>google-services.json wie aus der Firebase-Konsole: eine fremde und unsere Android-App.</summary>
    public static string GoogleServicesJson(string project) => $$"""
        {
          "project_info": { "project_number": "123456789012", "project_id": "{{project}}", "storage_bucket": "{{project}}.appspot.com" },
          "client": [
            {
              "client_info": { "mobilesdk_app_id": "1:123456789012:android:fff000", "android_client_info": { "package_name": "com.example.other" } },
              "api_key": [ { "current_key": "AIzaOther" } ]
            },
            {
              "client_info": { "mobilesdk_app_id": "1:123456789012:android:abc123", "android_client_info": { "package_name": "{{AppPush.AndroidPackage}}" } },
              "oauth_client": [],
              "api_key": [ { "current_key": "AIzaTestKey_1-x" } ],
              "services": { "appinvite_service": { "other_platform_oauth_client": [] } }
            }
          ],
          "configuration_version": "1"
        }
        """;

    public async Task InitializeAsync()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        _factory = new DbFactory(_dbFile);
        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            var site = new Site
            {
                Name = "Lager Nord", IdentNumber = "123456",
                Paths = [new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 86400 }],
                Lines =
                [
                    new Line { Number = 1, Type = LineType.Burglary, Text = "Halle hinten" },
                    new Line { Number = 2, Type = LineType.Fire, Text = "Brandmelder Büro" },
                    new Line { Number = 3, Type = LineType.Fault, Text = "Netzstörung" },
                    new Line { Number = 4, Type = LineType.HoldUp, Text = "Überfalltaster" },
                ],
            };
            db.Sites.Add(site);
            db.Users.Add(new AppUser { UserName = "mmuster", DisplayName = "Max Muster", PasswordHash = "x", AppAccessAllowed = true, CreatedUtc = _time.GetUtcNow().UtcDateTime });
            await db.SaveChangesAsync();
            _siteId = site.Id;
        }

        _access = new AppAccessService(_factory, _time);
        await _access.LoadAsync();
        Assert.Null(await _access.SaveSettingsAsync(new AppAccessSettings(true, 5444, "https://alarm.example.org", false, null, "Leitstelle"), _admin, [5080]));
        await using (var db = _factory.CreateDbContext())
        {
            var userId = (await db.Users.SingleAsync()).Id;
            var (code, _) = await _access.CreatePairingCodeAsync(userId);
            _device = (await _access.PairAsync(code, "T Phone 3", "Android 16", "1.0.2", "192.0.2.10")).Access!;
        }

        var protector = new PlainProtector();
        _push = new PushService(_factory, protector, _time);
        var live = new LiveUpdates();
        _sender = new PushSender(_factory, _push, protector, _time, live, NullLogger<PushSender>.Instance, _firebase);
        var directory = new TransmitterDirectory(_factory, protector, new ConfigurationSignal(), NullLogger<TransmitterDirectory>.Instance);
        _processor = new AlarmProcessor(_factory, directory, live, _time, protector, NullLogger<AlarmProcessor>.Instance);
        await _processor.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _processor.StopAsync(default);
        _processor.Dispose();
        _sender.Dispose();
        _rsa.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
    }

    private AppPushRegistration Registration(string project = Project, params AppPushType[] types) =>
        new(AppPush.ProviderFcm, project, "fcm-token-1", Convert.ToBase64String(_deviceKey), Handle,
            types.Length == 0 ? AppPush.DefaultTypes : types);

    private async Task ConfigureAndRegisterAsync(params AppPushType[] types)
    {
        Assert.Null(await _push.SaveServiceAccountAsync(ServiceAccountJson(_rsa, Project), _admin));
        var (status, error) = await _push.RegisterAsync(_device, Registration(Project, types));
        Assert.Null(error);
        Assert.True(status!.Registered);
    }

    private Task SubmitAsync(int line, bool active = true) =>
        _processor.SubmitAsync(new IncomingMessage("vds2465", _siteId, PathRole.Primary, "10.0.0.1:5000", null, false,
            [new LineSignal(line, active, null, null, null)], "00"), default);

    private async Task<List<NotificationOutbox>> PushOutboxAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.Outbox.Where(o => o.Channel == NotificationChannel.Push).OrderBy(o => o.Id).ToListAsync();
    }

    private AppPushMessage Decrypt(JsonNode sent)
    {
        var data = sent["message"]!["data"]!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());
        var plain = AppPushCrypto.Open(_deviceKey, data);
        Assert.NotNull(plain);
        return JsonSerializer.Deserialize(plain, AppPushJsonContext.Default.AppPushMessage)!;
    }

    [Fact]
    public async Task Registration_requires_server_setup_and_matching_project()
    {
        var (_, error) = await _push.RegisterAsync(_device, Registration());
        Assert.Contains("nicht eingerichtet", error);

        Assert.Null(await _push.SaveServiceAccountAsync(ServiceAccountJson(_rsa, Project), _admin));
        (_, error) = await _push.RegisterAsync(_device, Registration("anderes-projekt"));
        Assert.Contains("anderes-projekt", error);
        (_, error) = await _push.RegisterAsync(_device, Registration() with { Key = Convert.ToBase64String(new byte[16]) });
        Assert.Equal("Ungültiger Geräteschlüssel.", error);
        (_, error) = await _push.RegisterAsync(_device, Registration() with { Types = [] });
        Assert.NotNull(error);

        var (status, ok) = await _push.RegisterAsync(_device, Registration());
        Assert.Null(ok);
        Assert.True(status!.ServerReady);
        Assert.Equal(Project, status.ProjectId);
        Assert.Equal(AppPush.DefaultTypes, status.Types);

        await using var db = _factory.CreateDbContext();
        var device = await db.AppDevices.SingleAsync();
        Assert.Equal("p:" + Convert.ToBase64String(_deviceKey), device.PushKey); // geschützt gespeichert
        Assert.Contains(await db.Audit.Select(a => a.Action).ToListAsync(), a => a.Contains("Push-Benachrichtigungen") && a.Contains("eingeschaltet"));
        var account = await db.Settings.SingleAsync(s => s.Key == "push.fcm.serviceAccount");
        Assert.StartsWith("p:", account.Value);

        await _push.UnregisterAsync(_device);
        Assert.False((await _push.GetStatusAsync(_device.DeviceId)).Registered);
    }

    [Fact]
    public async Task App_configuration_is_delivered_with_status_and_must_match_the_account()
    {
        // Datei-Typ wird erkannt; Reihenfolge egal
        var (error, saved) = await _push.SaveFileAsync(GoogleServicesJson(Project), _admin);
        Assert.Null(error);
        Assert.Contains("google-services.json", saved);
        Assert.False((await _push.GetStatusAsync(_device.DeviceId)).ServerReady); // ohne Dienstkonto kein Versand

        (error, saved) = await _push.SaveFileAsync(ServiceAccountJson(_rsa, Project), _admin);
        Assert.Null(error);
        Assert.Contains("Dienstkonto", saved);
        var status = await _push.GetStatusAsync(_device.DeviceId);
        Assert.True(status.ServerReady);
        Assert.Equal(new AppPushFirebase(Project, "1:123456789012:android:abc123", "AIzaTestKey_1-x", "123456789012"), status.Firebase);

        // anderes Projekt wird abgewiesen, bis die Einrichtung entfernt ist
        (error, _) = await _push.SaveFileAsync(GoogleServicesJson("anderes-projekt"), _admin);
        Assert.Contains("Push-Einrichtung entfernen", error);
        using (var other = RSA.Create(2048))
            Assert.Contains("anderes-projekt", await _push.SaveServiceAccountAsync(ServiceAccountJson(other, "anderes-projekt"), _admin));
        (error, _) = await _push.SaveFileAsync("{\"foo\":1}", _admin);
        Assert.Contains("weder", error);

        await _push.RemoveServiceAccountAsync(_admin);
        Assert.Null(await _push.GetAppConfigAsync());
        Assert.Null((await _push.GetStatusAsync(_device.DeviceId)).Firebase);
        (error, _) = await _push.SaveFileAsync(GoogleServicesJson("anderes-projekt"), _admin);
        Assert.Null(error);

        await using var db = _factory.CreateDbContext();
        var actions = await db.Audit.Select(a => a.Action).ToListAsync();
        Assert.Contains(actions, a => a.Contains("Firebase-Konfiguration der App hinterlegt"));
        Assert.Contains(actions, a => a.Contains("Push-Einrichtung entfernt"));
    }

    [Fact]
    public async Task Only_red_activations_of_chosen_types_are_pushed()
    {
        await ConfigureAndRegisterAsync(AppPushType.Burglary, AppPushType.HoldUp);

        await SubmitAsync(1);          // Einbruch: ja
        await SubmitAsync(1, false);   // Rücksetzung: nein
        await SubmitAsync(2);          // Brand: nicht gewählt
        await SubmitAsync(3);          // Störung (gelb): nie
        await SubmitAsync(4);          // Überfall: ja

        var outbox = await PushOutboxAsync();
        Assert.Equal(2, outbox.Count);
        Assert.All(outbox, o => Assert.StartsWith($"app:{_device.DeviceId} T Phone 3 (mmuster)", o.Recipient));
        Assert.Equal("Einbruch – Lager Nord", outbox[0].Subject);
        Assert.Equal("Überfall – Lager Nord", outbox[1].Subject);
        Assert.DoesNotContain(await _factory.CreateDbContext().Outbox.Select(o => o.Channel).ToListAsync(), c => c != NotificationChannel.Push);
    }

    [Fact]
    public async Task Nothing_is_planned_without_setup_or_with_app_function_off()
    {
        await SubmitAsync(1);
        Assert.Empty(await PushOutboxAsync());

        await ConfigureAndRegisterAsync();
        Assert.Null(await _access.SaveSettingsAsync(new AppAccessSettings(false, 5444, "https://alarm.example.org", false, null, "Leitstelle"), _admin, [5080]));
        await SubmitAsync(4);
        Assert.Empty(await PushOutboxAsync());
    }

    [Fact]
    public async Task Sender_encrypts_content_for_the_device()
    {
        await ConfigureAndRegisterAsync();
        await SubmitAsync(1);
        await _sender.ProcessOutboxAsync(default);

        var sent = Assert.Single(_firebase.Sent);
        Assert.Equal("fcm-token-1", sent["message"]!["token"]!.GetValue<string>());
        Assert.Equal("HIGH", sent["message"]!["android"]!["priority"]!.GetValue<string>());
        Assert.DoesNotContain("Lager", sent.ToJsonString());
        Assert.Equal(Handle, sent["message"]!["data"]!["h"]!.GetValue<string>());

        var message = Decrypt(sent);
        Assert.Equal("Einbruch – Lager Nord", message.Title);
        Assert.Contains("Linie 1 Halle hinten", message.Text);
        Assert.Equal(AppPushType.Burglary, message.Type);
        Assert.Equal("Leitstelle", message.ServerName);
        Assert.Equal(_siteId, message.SiteId);
        var outbox = Assert.Single(await PushOutboxAsync());
        Assert.Equal(outbox.EventId, message.EventId);
        Assert.NotNull(outbox.SentUtc);

        // Zugriffstoken wird wiederverwendet
        await SubmitAsync(4);
        await _sender.ProcessOutboxAsync(default);
        Assert.Equal(2, _firebase.Sent.Count);
        Assert.Equal(1, _firebase.TokenRequests);
    }

    [Fact]
    public async Task Unregistered_device_is_signed_off()
    {
        await ConfigureAndRegisterAsync();
        _firebase.SendResponse = () => (HttpStatusCode.NotFound,
            "{\"error\":{\"code\":404,\"message\":\"Requested entity was not found.\",\"status\":\"NOT_FOUND\",\"details\":[{\"@type\":\"type.googleapis.com/google.firebase.fcm.v1.FcmError\",\"errorCode\":\"UNREGISTERED\"}]}}");
        await SubmitAsync(1);
        await _sender.ProcessOutboxAsync(default);

        var outbox = Assert.Single(await PushOutboxAsync());
        Assert.True(outbox.Abandoned);
        var status = await _push.GetStatusAsync(_device.DeviceId);
        Assert.False(status.Registered);
        Assert.Contains("nicht mehr registriert", status.Problem);
    }

    [Fact]
    public async Task Failures_are_retried_but_given_up_after_an_hour()
    {
        await ConfigureAndRegisterAsync();
        _firebase.SendResponse = () => (HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":503,\"status\":\"UNAVAILABLE\",\"message\":\"down\"}}");
        await SubmitAsync(1);
        await _sender.ProcessOutboxAsync(default);
        var outbox = Assert.Single(await PushOutboxAsync());
        Assert.False(outbox.Abandoned);
        Assert.Equal(1, outbox.Attempts);
        Assert.Contains("503", outbox.LastError);

        _time.Advance(TimeSpan.FromMinutes(61));
        await _sender.ProcessOutboxAsync(default);
        outbox = Assert.Single(await PushOutboxAsync());
        Assert.True(outbox.Abandoned);
        Assert.Null(outbox.SentUtc);
        Assert.Single(_firebase.Sent); // nicht noch einmal versucht
        Assert.True((await _sender.GetStatusAsync()).HasProblem);
    }

    [Fact]
    public async Task Test_notification_reaches_registered_device()
    {
        Assert.NotNull(await _push.QueueTestAsync(_device.DeviceId));
        await ConfigureAndRegisterAsync();
        Assert.Null(await _push.QueueTestAsync(_device.DeviceId));
        await _sender.ProcessOutboxAsync(default);
        var message = Decrypt(Assert.Single(_firebase.Sent));
        Assert.True(message.Test);
        Assert.Equal(0, message.EventId);
    }

    [Fact]
    public async Task Removing_service_account_abandons_waiting_pushes()
    {
        await ConfigureAndRegisterAsync();
        await SubmitAsync(1);
        await _push.RemoveServiceAccountAsync(_admin);
        await _sender.ProcessOutboxAsync(default);
        var outbox = Assert.Single(await PushOutboxAsync());
        Assert.True(outbox.Abandoned);
        Assert.Contains("nicht eingerichtet", outbox.LastError);
        Assert.Empty(_firebase.Sent);
    }
}
