using AlarmReceiver.Core.Modules;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Services;

/// <summary>Verwaltet die Empfangsmodule: Start, Stopp und Neustart bei geänderten Empfangsports.</summary>
public sealed class ModuleManager : IHostedService
{
    private readonly IReadOnlyList<IReceiverModule> _modules;
    private readonly TransmitterDirectory _directory;
    private readonly ILogger<ModuleManager> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private CancellationToken _stopping;

    public ModuleManager(IEnumerable<IReceiverModule> modules, TransmitterDirectory directory, ConfigurationSignal signal,
        IHostApplicationLifetime lifetime, ILogger<ModuleManager> logger)
    {
        _modules = modules.ToList();
        _directory = directory;
        _logger = logger;
        _stopping = lifetime.ApplicationStopping;
        signal.EndpointsChanged += () => _ = RestartAllAsync();
    }

    public IReadOnlyList<IReceiverModule> Modules => _modules;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var m in _modules)
        {
            try
            {
                await m.StartAsync(cancellationToken);
                _logger.LogInformation("Modul {Module} gestartet: {Status}", m.DisplayName, m.StatusText);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Modul {Module} konnte nicht gestartet werden", m.DisplayName);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var m in _modules)
        {
            try { await m.StopAsync(cancellationToken); }
            catch (Exception ex) { _logger.LogError(ex, "Modul {Module} konnte nicht gestoppt werden", m.DisplayName); }
        }
    }

    public async Task RestartAllAsync()
    {
        await _lock.WaitAsync(_stopping);
        try
        {
            await _directory.ReloadAsync(_stopping);
            foreach (var m in _modules)
            {
                _logger.LogInformation("Modul {Module} wird neu gestartet", m.DisplayName);
                await m.StopAsync(_stopping);
                await m.StartAsync(_stopping);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Neustart der Module fehlgeschlagen");
        }
        finally
        {
            _lock.Release();
        }
    }
}
