using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>Zwischengespeichertes Verzeichnis der AÜE-Konfiguration für schnelle Zugriffe der Empfangsmodule.</summary>
public sealed class TransmitterDirectory
{
    private readonly IDbContextFactory<AlarmDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly ILogger<TransmitterDirectory> _logger;
    private volatile Snapshot _snapshot = new([], [], [], []);

    private sealed record Snapshot(
        Dictionary<string, TransmitterConfig> ByIdent,
        Dictionary<int, List<(TransmitterConfig, PathConfig)>> ByKey,
        Dictionary<long, TransmitterConfig> BySecurIp,
        List<ReceiverEndpoint> Endpoints);

    public TransmitterDirectory(IDbContextFactory<AlarmDbContext> dbFactory, ISecretProtector protector,
        ConfigurationSignal signal, ILogger<TransmitterDirectory> logger)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _logger = logger;
        signal.TransmittersChanged += () => _ = ReloadSafeAsync();
        signal.EndpointsChanged += () => _ = ReloadSafeAsync();
    }

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var sites = await db.Sites.AsNoTracking().Include(s => s.Paths).ToListAsync(ct);
        var endpoints = await db.Endpoints.AsNoTracking().ToListAsync(ct);

        var byIdent = new Dictionary<string, TransmitterConfig>(StringComparer.Ordinal);
        var byKey = new Dictionary<int, List<(TransmitterConfig, PathConfig)>>();
        var bySecurIp = new Dictionary<long, TransmitterConfig>();
        foreach (var site in sites)
        {
            if (site.Protocol == ReceiverProtocol.VdsSecurIp)
            {
                if (site.SecurIpIdentifier is not { } identifier) continue;
                var ipPaths = site.Paths.Select(p => new PathConfig(
                    p.Role, p.Mode, p.Enabled, true, null, null, p.PollIntervalSeconds, p.StandingTimeoutSeconds)).ToList();
                var credentials = new SecurIpCredentials(identifier,
                    UnprotectSecret(site, site.ProtectedInitKey, 32), UnprotectSecret(site, site.ProtectedMasterKey, 32));
                bySecurIp[identifier] = new TransmitterConfig(site.Id, site.Name, "", site.Enabled, ipPaths,
                    ReceiverProtocol.VdsSecurIp, credentials);
                continue;
            }

            if (string.IsNullOrEmpty(site.IdentNumber)) continue;
            var paths = site.Paths.Select(p => new PathConfig(
                p.Role, p.Mode, p.Enabled, p.Encrypted, p.KeyNumber, UnprotectSecret(site, p.ProtectedKey, 16),
                p.PollIntervalSeconds, p.StandingTimeoutSeconds)).ToList();
            var t = new TransmitterConfig(site.Id, site.Name, site.IdentNumber, site.Enabled, paths);
            byIdent[site.IdentNumber] = t;
            foreach (var p in paths.Where(p => p.KeyNumber is > 0))
            {
                if (!byKey.TryGetValue(p.KeyNumber!.Value, out var list)) byKey[p.KeyNumber.Value] = list = [];
                list.Add((t, p));
            }
        }
        _snapshot = new Snapshot(byIdent, byKey, bySecurIp, endpoints);
        _logger.LogInformation("Konfiguration geladen: {Sites} Objekte, {Endpoints} Empfangsports", sites.Count, endpoints.Count);
    }

    private async Task ReloadSafeAsync()
    {
        try { await ReloadAsync(); }
        catch (Exception ex) { _logger.LogError(ex, "Konfiguration konnte nicht neu geladen werden"); }
    }

    /// <summary>Entschlüsselt einen geschützt gespeicherten Schlüssel (Hex) der erwarteten Länge.</summary>
    private byte[]? UnprotectSecret(Site site, string? protectedValue, int length)
    {
        if (string.IsNullOrEmpty(protectedValue)) return null;
        try
        {
            var key = Convert.FromHexString(_protector.Unprotect(protectedValue));
            return key.Length == length ? key : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Schlüssel für Objekt {Site} kann nicht entschlüsselt werden", site.Name);
            return null;
        }
    }

    public IReadOnlyList<ReceiverEndpoint> GetEndpoints(string moduleId) =>
        _snapshot.Endpoints.Where(e => string.Equals(e.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase)).ToList();

    public TransmitterConfig? FindBySecurIpIdentifier(long identifier) =>
        _snapshot.BySecurIp.GetValueOrDefault(identifier);

    public TransmitterConfig? FindByIdent(string identNumber) =>
        _snapshot.ByIdent.GetValueOrDefault(identNumber.Trim());

    public (TransmitterConfig Transmitter, PathConfig Path)? FindByKeyNumber(int keyNumber, PathRole preferredRole)
    {
        if (!_snapshot.ByKey.TryGetValue(keyNumber, out var list) || list.Count == 0) return null;
        var match = list.FirstOrDefault(x => x.Item2.Role == preferredRole);
        return match.Item1 is not null ? match : list[0];
    }
}
