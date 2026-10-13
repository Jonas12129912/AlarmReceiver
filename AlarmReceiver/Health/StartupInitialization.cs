using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AlarmReceiver.Health;

/// <summary>
/// Initialisierung beim Start (Sicherung vor Migration, Migration, Grunddaten), bevor irgendein Hintergrunddienst
/// (Empfangsmodule, Verarbeitung, Versand) oder der Webserver erzeugt bzw. gestartet wird.
/// <para>
/// Läuft im Anschluss an <see cref="IHostLifetime.WaitForStartAsync"/>: Als Windows-Dienst ist der Dienst dann bereits
/// beim Dienststeuerungs-Manager als gestartet gemeldet, sodass eine lange Migration nicht nach 30 s abgebrochen wird.
/// Unter systemd (Type=notify) folgt READY=1 weiterhin erst nach dem vollständigen Start, also nach der Migration.
/// </para>
/// </summary>
public sealed class StartupInitialization
{
    /// <summary>Wird nach <c>Build()</c> gesetzt (braucht die fertige Anwendung).</summary>
    public Func<Task>? Work { get; set; }

    /// <summary>Die Initialisierung ist fehlgeschlagen; der Host wurde nicht gestartet.</summary>
    public bool Failed { get; private set; }

    internal async Task RunAsync(ILogger logger)
    {
        if (Work is null) throw new InvalidOperationException("Startinitialisierung nicht festgelegt.");
        try
        {
            await Work();
        }
        catch (Exception ex)
        {
            Failed = true;
            logger.LogCritical(ex, "Start abgebrochen: Die Datenbank konnte nicht initialisiert werden. Der Dienst wird beendet. " +
                                   "Vor einer Migration angelegte Sicherungen liegen im Datenverzeichnis unter „backups“ (vor-migration-…).");
            throw;
        }
    }
}

public static class StartupInitializationExtensions
{
    /// <summary>
    /// Schaltet <paramref name="startup"/> hinter die eingetragene Host-Lebensdauer (Konsole, Windows-Dienst oder systemd).
    /// Als letzte Registrierung vor <c>Build()</c> aufrufen.
    /// </summary>
    public static void AddStartupInitialization(this IServiceCollection services, StartupInitialization startup)
    {
        var inner = services.LastOrDefault(d => d.ServiceType == typeof(IHostLifetime) && !d.IsKeyedService)
            ?? throw new InvalidOperationException("Keine Host-Lebensdauer (IHostLifetime) registriert.");
        services.RemoveAll<IHostLifetime>();
        services.AddSingleton(startup);
        services.AddSingleton<IHostLifetime>(sp => new InitializingHostLifetime(Create(sp, inner), startup,
            sp.GetRequiredService<ILogger<StartupInitialization>>()));
    }

    private static IHostLifetime Create(IServiceProvider sp, ServiceDescriptor d) =>
        (IHostLifetime)(d.ImplementationInstance
            ?? d.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, d.ImplementationType!));

    private sealed class InitializingHostLifetime(IHostLifetime inner, StartupInitialization startup, ILogger logger)
        : IHostLifetime, IDisposable
    {
        public async Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            // zuerst beim Dienststeuerungs-Manager bzw. bei der Konsole anmelden, dann initialisieren
            await inner.WaitForStartAsync(cancellationToken);
            // bewusst ohne Abbruch: eine unterbrochene Migration kann die Datenbank halb migriert zurücklassen
            await startup.RunAsync(logger);
        }

        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);

        public void Dispose() => (inner as IDisposable)?.Dispose();
    }
}
