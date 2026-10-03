namespace AlarmReceiver.Modules.Vds2465;

/// <summary>Protokollparameter des VdS 2465-S2 Empfangsmoduls (Abschnitt "Modules:Vds2465").</summary>
public sealed class Vds2465Options
{
    public const string Section = "Modules:Vds2465";

    /// <summary>Max. Wartezeit auf die Sync-Antwort (IK2) nach Verbindungsaufbau.</summary>
    public int SyncTimeoutSeconds { get; set; } = 10;

    /// <summary>Max. Wartezeit auf die Antwort zu einem gesendeten Telegramm.</summary>
    public int ResponseTimeoutSeconds { get; set; } = 5;

    /// <summary>Anzahl Wiederholungen eines unbeantworteten Telegramms, bevor die Verbindung als gestört gilt.</summary>
    public int Retries { get; set; } = 3;

    /// <summary>Poll-Abstand bei bedarfsgesteuerten bzw. noch nicht identifizierten Verbindungen.</summary>
    public int OnDemandPollMilliseconds { get; set; } = 1000;

    /// <summary>Bedarfsgesteuerte Verbindung wird nach dieser Zeit ohne Nutzdaten beendet.</summary>
    public int OnDemandIdleTimeoutSeconds { get; set; } = 60;

    /// <summary>Anzahl unmittelbar folgender Polls nach einer Service-Anforderung (IK7).</summary>
    public int ServiceRequestPolls { get; set; } = 5;

    /// <summary>Max. gleichzeitige Verbindungen je Modul.</summary>
    public int MaxConnections { get; set; } = 1000;
}
