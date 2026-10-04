using System.Collections.Concurrent;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;

namespace AlarmReceiver.Tests;

/// <summary>Kerndienst-Attrappe für Modultests: zeichnet alle Übergaben auf.</summary>
internal sealed class FakeCore : IAlarmCore
{
    public List<ReceiverEndpoint> Endpoints { get; } = [];
    public List<TransmitterConfig> Transmitters { get; } = [];
    public ConcurrentQueue<IncomingMessage> Messages { get; } = new();
    public ConcurrentQueue<ConnectionReport> Reports { get; } = new();
    public ConcurrentQueue<ModuleProblem> Problems { get; } = new();
    public ConcurrentDictionary<int, byte[]> StoredMasterKeys { get; } = new();
    public ConcurrentQueue<(int SiteId, string? Info, int? Offset)> DeviceInfos { get; } = new();

    public IReadOnlyList<ReceiverEndpoint> GetEndpoints(string moduleId) => Endpoints.Where(e => e.ModuleId == moduleId).ToList();

    public TransmitterConfig? FindByIdent(string identNumber) =>
        Transmitters.FirstOrDefault(t => t.Protocol == ReceiverProtocol.Vds2465S2 && t.IdentNumber == identNumber);

    public IReadOnlyList<(TransmitterConfig Transmitter, PathConfig Path)> FindByKeyNumber(int keyNumber, PathRole preferredRole) =>
        Transmitters.Where(t => t.Protocol == ReceiverProtocol.Vds2465S2)
            .SelectMany(t => t.Paths.Where(p => p.KeyNumber == keyNumber).Select(p => (t, p)))
            .OrderBy(x => x.p.Role == preferredRole ? 0 : 1)
            .ToList();

    public TransmitterConfig? FindBySecurIpIdentifier(long identifier)
    {
        lock (Transmitters)
            return Transmitters.FirstOrDefault(t => t.SecurIp?.Identifier == identifier);
    }

    public Task SubmitAsync(IncomingMessage message, CancellationToken ct) { Messages.Enqueue(message); return Task.CompletedTask; }

    public Task ReportConnectionAsync(ConnectionReport report, CancellationToken ct) { Reports.Enqueue(report); return Task.CompletedTask; }

    public Task ReportProblemAsync(ModuleProblem problem, CancellationToken ct) { Problems.Enqueue(problem); return Task.CompletedTask; }

    public Task StoreSecurIpMasterKeyAsync(int siteId, byte[] masterKey, CancellationToken ct)
    {
        StoredMasterKeys[siteId] = masterKey;
        lock (Transmitters)
        {
            // Wie der echte Kerndienst: INIT_KEY löschen, MASTER_KEY übernehmen.
            var i = Transmitters.FindIndex(t => t.SiteId == siteId);
            if (i >= 0)
                Transmitters[i] = Transmitters[i] with { SecurIp = Transmitters[i].SecurIp! with { InitKey = null, MasterKey = masterKey } };
        }
        return Task.CompletedTask;
    }

    public Task ReportDeviceInfoAsync(int siteId, string? deviceInfo, int? clockOffsetSeconds, CancellationToken ct)
    {
        DeviceInfos.Enqueue((siteId, deviceInfo, clockOffsetSeconds));
        return Task.CompletedTask;
    }
}
