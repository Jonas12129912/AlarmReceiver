namespace AlarmReceiver.Modules.Vds2465;

/// <summary>Protokollparameter des VdS 2465-S2 Empfangsmoduls (Abschnitt "Modules:Vds2465").</summary>
public sealed class Vds2465Options
{
    public const string Section = "Modules:Vds2465";

    /// <summary>Max. Wartezeit auf die Sync-Antwort (IK2) nach Verbindungsaufbau.</summary>
    public int SyncTimeoutSeconds { get; set; } = 10;

    /// <summary>Antwortüberwachungszeit t2: max. Wartezeit auf die Antwort zu einem gesendeten Telegramm.</summary>
    public int ResponseTimeoutSeconds { get; set; } = 5;

    /// <summary>Wiederholungszähler n1: Wiederholungen eines unbeantworteten Telegramms vor dem Verbindungsabbau.</summary>
    public int Retries { get; set; } = 3;

    /// <summary>Poll-Abstand bei bedarfsgesteuerten bzw. noch nicht identifizierten Verbindungen.</summary>
    public int OnDemandPollMilliseconds { get; set; } = 1000;

    /// <summary>Bedarfsgesteuerte Verbindung wird nach dieser Zeit ohne Nutzdaten beendet.</summary>
    public int OnDemandIdleTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Konstante Satzlänge (SL) verschlüsselter Telegramme der Empfangsseite, Vielfaches von 16 (S2 4.5.1).
    /// Wird nur überschritten, wenn die Nutzdaten nicht hineinpassen (max. 272).
    /// </summary>
    public int EncryptedBlockLength { get; set; } = 64;

    /// <summary>Max. gleichzeitige Verbindungen je Modul.</summary>
    public int MaxConnections { get; set; } = 1000;
}
