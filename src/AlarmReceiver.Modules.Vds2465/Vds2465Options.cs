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

    /// <summary>Max. gleichzeitige, noch nicht identifizierte Verbindungen je Modul (eigenes Kontingent).</summary>
    public int MaxUnidentifiedConnections { get; set; } = 250;

    /// <summary>Max. gleichzeitige, noch nicht identifizierte Verbindungen je Absender-IP-Adresse.</summary>
    public int MaxUnidentifiedConnectionsPerAddress { get; set; } = 20;

    /// <summary>Höchstdauer bis zur Identifikation der ÜE (Identnummer bzw. Schlüsselnummer); danach Abbau.</summary>
    public int UnidentifiedTimeoutSeconds { get; set; } = 30;

    /// <summary>Max. Anzahl empfangener Telegramme nach der Synchronisation, solange die ÜE nicht identifiziert ist.</summary>
    public int UnidentifiedMaxTelegrams { get; set; } = 30;

    internal TcpConnectionLimits ConnectionLimits => new()
    {
        MaxUnidentified = Math.Max(1, MaxUnidentifiedConnections),
        MaxUnidentifiedPerAddress = Math.Max(1, MaxUnidentifiedConnectionsPerAddress),
        UnidentifiedTimeout = TimeSpan.FromSeconds(Math.Max(1, UnidentifiedTimeoutSeconds)),
    };
}
