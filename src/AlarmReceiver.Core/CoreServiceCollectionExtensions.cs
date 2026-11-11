using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.EventCodes;
using AlarmReceiver.Core.Modules;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace AlarmReceiver.Core;

public static class CoreServiceCollectionExtensions
{
    /// <summary>Registriert Kerndienst, Überwachungen, Benachrichtigung und Datenbank.</summary>
    public static IServiceCollection AddAlarmReceiverCore(this IServiceCollection services, string connectionString, string dataDirectory)
    {
        services.AddDbContextFactory<AlarmDbContext>(o => o
            .UseSqlite(connectionString)
            // Ältere Migrationen bauen Tabellen um (PRAGMA foreign_keys außerhalb der Transaktion). Gegen eine halb
            // migrierte Datenbank sichert DatabaseInitializer.BackupBeforeMigrationAsync; der Hinweis entfällt deshalb.
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.NonTransactionalMigrationOperationWarning)));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<LiveUpdates>();
        services.AddSingleton<ConfigurationSignal>();
        services.AddSingleton<TransmitterDirectory>();
        services.AddSingleton<UserService>();
        services.AddSingleton<TwoFactorService>();
        services.AddSingleton<AppAccessService>();
        services.AddHostedService<AppDeviceCleanup>();
        services.AddSingleton<SiteAdminService>();
        services.AddSingleton<ApiClientService>();
        services.AddSingleton<BrandingService>();
        services.AddSingleton<Portal.PortalService>();
        services.AddSingleton(new EventCodeOptions { DataDirectory = dataDirectory });
        services.AddSingleton<EventCodeCatalog>();
        services.AddSingleton(new TelegramTraceOptions { Directory = Path.Combine(dataDirectory, "traces") });
        services.AddSingleton<TelegramTrace>();

        services.AddSingleton<AlarmProcessor>();
        services.AddSingleton<IAlarmCore>(sp => sp.GetRequiredService<AlarmProcessor>());
        services.AddHostedService(sp => sp.GetRequiredService<AlarmProcessor>());

        services.AddSingleton<ModuleManager>();
        services.AddHostedService(sp => sp.GetRequiredService<ModuleManager>());

        services.AddHostedService<PathSupervisor>();
        services.AddHostedService<ArmWindowMonitor>();

        services.AddSingleton<EmailSender>();
        services.AddHostedService(sp => sp.GetRequiredService<EmailSender>());
        services.AddSingleton<SmsSender>();
        services.AddHostedService(sp => sp.GetRequiredService<SmsSender>());
        services.AddSingleton<PushService>();
        services.AddSingleton<PushSender>();
        services.AddHostedService(sp => sp.GetRequiredService<PushSender>());
        return services;
    }
}
