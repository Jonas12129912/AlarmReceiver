using System.Net;
using System.Net.Sockets;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using AlarmReceiver.Modules.Vds2465.SecurIp;
using AlarmReceiver.Modules.Vds2465.Simulation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Tests;

public sealed class TelegramTraceTests : IAsyncLifetime
{
    private const long Identifier = 0x0000C0FFEE01;
    private readonly string _dir = Directory.CreateTempSubdirectory("trace-").FullName;
    private readonly FakeCore _core = new();
    private TelegramTrace _trace = default!;
    private SecurIpModule _module = default!;
    private int _port;

    public async Task InitializeAsync()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        _core.Endpoints.Add(new ReceiverEndpoint { ModuleId = SecurIpModule.ModuleId, BindAddress = "127.0.0.1", Port = _port, Role = PathRole.Primary });

        _trace = new TelegramTrace(new TelegramTraceOptions { Directory = _dir }, TimeProvider.System, NullLogger<TelegramTrace>.Instance);
        _module = new SecurIpModule(_core, Options.Create(new SecurIpOptions
        {
            SyncDelayMinMilliseconds = 10, SyncDelayMaxMilliseconds = 20, ResponseTimeoutSeconds = 2, Retries = 1,
        }), NullLoggerFactory.Instance, TimeProvider.System, _trace);
        await _module.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _module.StopAsync(default);
        _trace.Disable();
        Directory.Delete(_dir, recursive: true);
    }

    private void AddSite(byte[]? initKey, byte[]? masterKey) =>
        _core.Transmitters.Add(new TransmitterConfig(7, "Trace-Objekt", "", true,
            [new PathConfig(PathRole.Primary, ConnectionMode.Standing, true, true, null, null, 1, 3)],
            ReceiverProtocol.VdsSecurIp, new SecurIpCredentials(Identifier, initKey, masterKey)));

    private string ReadTrace() => string.Join("\n", _trace.Files().Select(f =>
    {
        using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(fs).ReadToEnd();
    }));

    [Fact]
    public async Task Trace_contains_decoded_telegrams_but_no_keys()
    {
        var initKey = SecurIpCrypto.GenerateKey(32);
        AddSite(initKey, null);
        _trace.Enable(TimeSpan.FromMinutes(5));

        await using var ue = new SecurIpTransmitterSimulator(Identifier, initKey, commissioning: true);
        await ue.ConnectAsync("127.0.0.1", _port);
        await ue.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await using var ue2 = new SecurIpTransmitterSimulator(Identifier, ue.MasterKey!);
        await ue2.ConnectAsync("127.0.0.1", _port);
        await ue2.SendAlarmAsync(3, 0x22, "Tür").WaitAsync(TimeSpan.FromSeconds(10));
        await ue2.DisposeAsync();
        await Task.Delay(200);

        var text = ReadTrace();
        Assert.Contains("Sync Response", text);
        Assert.Contains("Kennung 13H, 256 Bit, Schlüssel ***", text);
        Assert.Contains("Quittung positiv", text);
        Assert.Contains("\"Tür\"", text);
        Assert.Contains("Trace-Objekt", text);
        Assert.DoesNotContain(Convert.ToHexString(ue.MasterKey!), text);
        Assert.DoesNotContain(Convert.ToHexString(initKey), text);
    }

    [Fact]
    public async Task Reversed_key_order_is_diagnosed()
    {
        var key = SecurIpCrypto.GenerateKey(32);
        AddSite(null, key.Reverse().ToArray()); // AE kennt den Schlüssel in umgekehrter Bytereihenfolge
        _trace.Enable(TimeSpan.FromMinutes(5));

        await using var ue = new SecurIpTransmitterSimulator(Identifier, key);
        await ue.ConnectAsync("127.0.0.1", _port);
        await ue.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var problem = Assert.Single(_core.Problems, p => p.Kind == EventKind.ProtocolError);
        Assert.Contains("umgekehrter Bytereihenfolge", problem.Message);
        Assert.Equal(7, problem.SiteId);
        Assert.Contains("umgekehrter Bytereihenfolge", ReadTrace());
    }

    [Fact]
    public void Disabled_trace_writes_nothing()
    {
        _trace.Write("x", Guid.NewGuid(), "r", null, "->", "test");
        Assert.Empty(_trace.Files());
    }
}
