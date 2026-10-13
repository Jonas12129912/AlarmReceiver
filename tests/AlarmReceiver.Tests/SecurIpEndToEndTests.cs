using System.Net;
using System.Net.Sockets;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Modules.Vds2465.SecurIp;
using AlarmReceiver.Modules.Vds2465.Simulation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Tests;

/// <summary>
/// Gesamte Kette mit echtem Kerndienst und Datenbank: Objekt mit VdS-SecurIP anlegen, INIT_KEY erzeugen,
/// Erstinbetriebnahme der ÜE, Neuverbindung mit MASTER_KEY, Alarm wird gespeichert.
/// </summary>
public sealed class SecurIpEndToEndTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-securip-{Guid.NewGuid():N}.db");
    private readonly ConfigurationSignal _signal = new();
    private readonly PlainProtector _protector = new();
    private IDbContextFactory<AlarmDbContext> _factory = default!;
    private TransmitterDirectory _directory = default!;
    private AlarmProcessor _processor = default!;
    private SecurIpModule _module = default!;
    private int _port;
    private int _port2;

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

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        var l = new TcpListener(IPAddress.Loopback, 0);
        var l2 = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        l2.Start();
        _port = ((IPEndPoint)l.LocalEndpoint).Port;
        _port2 = ((IPEndPoint)l2.LocalEndpoint).Port;
        l.Stop();
        l2.Stop();

        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            db.Endpoints.Add(new ReceiverEndpoint { ModuleId = SecurIpModule.ModuleId, BindAddress = "127.0.0.1", Port = _port, Role = PathRole.Primary });
            db.Endpoints.Add(new ReceiverEndpoint { ModuleId = SecurIpModule.ModuleId, BindAddress = "127.0.0.1", Port = _port2, Role = PathRole.Secondary });
            await db.SaveChangesAsync();
        }

        _directory = new TransmitterDirectory(_factory, _protector, _signal, NullLogger<TransmitterDirectory>.Instance);
        _processor = new AlarmProcessor(_factory, _directory, new LiveUpdates(), TimeProvider.System, _protector, NullLogger<AlarmProcessor>.Instance);
        await _processor.StartAsync(default);
        await _directory.ReloadAsync();

        _module = new SecurIpModule(_processor, Options.Create(new SecurIpOptions
        {
            SyncDelayMinMilliseconds = 10, SyncDelayMaxMilliseconds = 20, ResponseTimeoutSeconds = 2, Retries = 1,
        }), NullLoggerFactory.Instance, TimeProvider.System);
        await _module.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _module.StopAsync(default);
        await _processor.StopAsync(default);
        _processor.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
    }

    [Fact]
    public async Task Site_with_init_key_is_commissioned_and_receives_alarm()
    {
        var admin = new SiteAdminService(_factory, _protector, _signal, TimeProvider.System);
        var (siteId, error) = await admin.SaveMasterDataAsync(new Site { Name = "Büro Süd", Protocol = ReceiverProtocol.VdsSecurIp }, AuditActor.System);
        Assert.Null(error);
        Assert.Null(await admin.SaveLinesAsync(siteId, [new Line { Number = 4, Type = LineType.Alarm, Text = "Einbruch Büro" }], AuditActor.System));
        var (initKeyText, keyError) = await admin.SetSecurIpInitKeyAsync(siteId, null, AuditActor.System);
        Assert.Null(keyError);
        await _directory.ReloadAsync();

        Site site;
        await using (var db = _factory.CreateDbContext())
            site = await db.Sites.SingleAsync(s => s.Id == siteId);
        Assert.Null(site.IdentNumber);
        long identifier = site.SecurIpIdentifier!.Value;

        // Erstinbetriebnahme mit dem in der Oberfläche angezeigten INIT_KEY
        Assert.True(SecurIpCrypto.TryParseInitKey(initKeyText, out var initKey));
        await using (var commissioning = new SecurIpTransmitterSimulator(identifier, initKey, commissioning: true))
        {
            await commissioning.ConnectAsync("127.0.0.1", _port);
            await commissioning.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(commissioning.MasterKey);

            await using var db = _factory.CreateDbContext();
            site = await db.Sites.SingleAsync(s => s.Id == siteId);
            // INIT_KEY bleibt bis zur ersten Anmeldung mit dem MASTER_KEY erhalten
            Assert.NotNull(site.ProtectedInitKey);
            Assert.Equal("p:" + Convert.ToHexString(commissioning.MasterKey!), site.ProtectedMasterKey);
            Assert.Null(site.SecurIpCommissionedUtc);
            initKey = commissioning.MasterKey!;
        }

        // Normalbetrieb mit MASTER_KEY
        await using var ue = new SecurIpTransmitterSimulator(identifier, initKey);
        await ue.ConnectAsync("127.0.0.1", _port);
        var ack = await ue.SendAlarmAsync(4, 0x22, "Fenster EG").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(ack, r => r.Type == SecurIpRecordType.Acknowledge && r.Data[0] == AckCode.Positive);

        await using (var db = _factory.CreateDbContext())
        {
            site = await db.Sites.SingleAsync(s => s.Id == siteId);
            Assert.Null(site.ProtectedInitKey);
            Assert.NotNull(site.SecurIpCommissionedUtc);
            Assert.True(await db.Events.AnyAsync(e => e.SiteId == siteId && e.Details!.Contains("Erstinbetriebnahme abgeschlossen")));
            var alarm = await db.Events.SingleAsync(e => e.SiteId == siteId && e.Kind == EventKind.LineActivated);
            Assert.Equal(4, alarm.LineNumber);
            Assert.Equal("Einbruch Büro", alarm.ConfiguredText);
            Assert.Equal("Fenster EG", alarm.TransmittedText);
            Assert.Equal(SecurIpModule.ModuleId, alarm.ModuleId);
            site = await db.Sites.SingleAsync(s => s.Id == siteId);
            Assert.Contains("Simulator", site.DeviceInfo);
        }

        // Neuer INIT_KEY verwirft den MASTER_KEY: die ÜE wird abgewiesen
        await admin.SetSecurIpInitKeyAsync(siteId, null, AuditActor.System);
        await _directory.ReloadAsync();
        await using var stale = new SecurIpTransmitterSimulator(identifier, initKey);
        await stale.ConnectAsync("127.0.0.1", _port);
        await stale.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(stale.Closed);
        await using (var db = _factory.CreateDbContext())
            Assert.True(await db.Events.AnyAsync(e => e.Kind == EventKind.ProtocolError));
    }

    [Fact]
    public async Task Secondary_path_uses_primary_timing_while_primary_is_not_connected()
    {
        var admin = new SiteAdminService(_factory, _protector, _signal, TimeProvider.System);
        var (siteId, error) = await admin.SaveMasterDataAsync(new Site { Name = "Zweiwege", Protocol = ReceiverProtocol.VdsSecurIp }, AuditActor.System);
        Assert.Null(error);
        Assert.Null(await admin.SavePathsAsync(siteId,
        [
            new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.Standing, TestIntervalSeconds = 3600, PollIntervalSeconds = 1, StandingTimeoutSeconds = 5 },
            new TransmissionPath { Role = PathRole.Secondary, Mode = ConnectionMode.Standing, TestIntervalSeconds = 3600, PollIntervalSeconds = 2, StandingTimeoutSeconds = 30 },
        ], new Dictionary<PathRole, string?>(), AuditActor.System));
        var (initKeyText, _) = await admin.SetSecurIpInitKeyAsync(siteId, null, AuditActor.System);
        await _directory.ReloadAsync();
        long identifier;
        await using (var db = _factory.CreateDbContext())
            identifier = (await db.Sites.SingleAsync(s => s.Id == siteId)).SecurIpIdentifier!.Value;

        Assert.True(SecurIpCrypto.TryParseInitKey(initKeyText, out var initKey));
        byte[] masterKey;
        await using (var commissioning = new SecurIpTransmitterSimulator(identifier, initKey, commissioning: true))
        {
            await commissioning.ConnectAsync("127.0.0.1", _port);
            await commissioning.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            masterKey = commissioning.MasterKey!;
        }

        // Nur Zweitweg verbunden: Überwachungszeit des Erstwegs (VdS 2465-2 8.6)
        await using var secondary = new SecurIpTransmitterSimulator(identifier, masterKey);
        await secondary.ConnectAsync("127.0.0.1", _port2);
        await WaitForAsync(() => secondary.SupervisionSeconds == 5);

        // Erstweg verbunden: Zweitweg mit eigenen Zeiten
        var primary = new SecurIpTransmitterSimulator(identifier, masterKey);
        await primary.ConnectAsync("127.0.0.1", _port);
        await WaitForAsync(() => primary.SupervisionSeconds == 5);
        await WaitForAsync(() => secondary.SupervisionSeconds == 30);

        // Erstweg wieder weg
        await primary.DisposeAsync();
        await WaitForAsync(() => secondary.SupervisionSeconds == 5);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Bedingung nicht innerhalb von 15 s erfüllt.");
            await Task.Delay(50);
        }
    }
}
