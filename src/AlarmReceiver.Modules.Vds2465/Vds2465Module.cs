using System.Net.Sockets;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Modules.Vds2465.SecurIp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Modules.Vds2465;

/// <summary>
/// Empfangsmodul VdS 2465-S2 (TCP/IP). Unterstützt bedarfsgesteuerte und stehende Verbindungen,
/// jeweils unverschlüsselt (Schlüsselnummer 0) oder AES-verschlüsselt.
/// </summary>
public sealed class Vds2465Module(
    IAlarmCore core,
    IOptions<Vds2465Options> options,
    ILoggerFactory loggerFactory,
    TimeProvider time,
    AlarmReceiver.Core.Services.TelegramTrace? trace = null)
    : TcpReceiverModule(core, loggerFactory.CreateLogger<Vds2465Module>(), options.Value.MaxConnections, options.Value.ConnectionLimits)
{
    public const string ModuleId = "vds2465";

    private readonly ILogger _sessionLogger = loggerFactory.CreateLogger<ReceiverSession>();
    private readonly ILogger _logger = loggerFactory.CreateLogger<Vds2465Module>();

    public override string Id => ModuleId;
    public override string DisplayName => "VdS 2465-S2 (TCP/IP)";

    protected override void ValidateOptions()
    {
        if (options.Value.EncryptedBlockLength is < 16 or > 272 || options.Value.EncryptedBlockLength % 16 != 0)
        {
            _logger.LogError("VdS 2465: EncryptedBlockLength {Value} ungültig (Vielfaches von 16, 16–272) – verwende 64", options.Value.EncryptedBlockLength);
            options.Value.EncryptedBlockLength = 64;
        }
    }

    protected override ITcpReceiverSession CreateSession(TcpClient client, ReceiverEndpoint endpoint, Action<ITcpReceiverSession> onIdentified) =>
        new ReceiverSession(client, endpoint, Core, options.Value, _sessionLogger, time, onIdentified, trace);
}

public static class Vds2465ServiceCollectionExtensions
{
    /// <summary>Registriert die Empfangsmodule VdS 2465-S2 und VdS-SecurIP.</summary>
    public static IServiceCollection AddVds2465Module(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        services.Configure<Vds2465Options>(configuration.GetSection(Vds2465Options.Section));
        services.Configure<SecurIpOptions>(configuration.GetSection(SecurIpOptions.Section));
        services.AddSingleton<IReceiverModule, Vds2465Module>();
        services.AddSingleton<IReceiverModule, SecurIpModule>();
        return services;
    }
}
