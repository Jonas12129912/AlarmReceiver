using System.Net.Sockets;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlarmReceiver.Modules.Vds2465.SecurIp;

/// <summary>
/// Empfangsmodul VdS-SecurIP (VdS 2465-2 mit Satztypen nach VdS 2465-3). Immer verschlüsselt; die Schlüssel
/// (INIT_KEY für die Erstinbetriebnahme, danach MASTER_KEY) werden je Objekt verwaltet.
/// </summary>
public sealed class SecurIpModule(
    IAlarmCore core,
    IOptions<SecurIpOptions> options,
    ILoggerFactory loggerFactory,
    TimeProvider time,
    AlarmReceiver.Core.Services.TelegramTrace? trace = null)
    : TcpReceiverModule(core, loggerFactory.CreateLogger<SecurIpModule>(), options.Value.MaxConnections, options.Value.ConnectionLimits)
{
    public const string ModuleId = "vds-securip";

    private readonly ILogger _sessionLogger = loggerFactory.CreateLogger<SecurIpSession>();
    private readonly ILogger _logger = loggerFactory.CreateLogger<SecurIpModule>();

    public override string Id => ModuleId;
    public override string DisplayName => "VdS-SecurIP (VdS 2465-2)";

    protected override void ValidateOptions()
    {
        var o = options.Value;
        if (o.BlockLength is < 32 or > SecurIpFrame.MaxTelegramLength || o.BlockLength % 16 != 0)
        {
            _logger.LogError("SecurIP: BlockLength {Value} ungültig (Vielfaches von 16, 32–1024) – verwende 96", o.BlockLength);
            o.BlockLength = 96;
        }
        if (o.ExtraPollsMax < o.ExtraPollsMin) o.ExtraPollsMax = o.ExtraPollsMin;
        if (o.TimeSyncIntervalHours is < 1 or > 25) o.TimeSyncIntervalHours = 24;
        if (o.SessionKeyLifetimeHours is < 1 or > 168) o.SessionKeyLifetimeHours = 168;
        if (o.SessionKeyMaxTelegramPairs is < 1 or > 65536) o.SessionKeyMaxTelegramPairs = 65536;
    }

    protected override ITcpReceiverSession CreateSession(TcpClient client, ReceiverEndpoint endpoint, Action<ITcpReceiverSession> onIdentified) =>
        new SecurIpSession(client, endpoint, Core, options.Value, _sessionLogger, time, onIdentified, trace, HasPrimaryConnection);
}
