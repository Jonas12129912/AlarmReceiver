namespace AlarmReceiver.Modules.Vds2465.SecurIp;

/// <summary>Protokollparameter des VdS-SecurIP Empfangsmoduls (Abschnitt "Modules:SecurIp").</summary>
public sealed class SecurIpOptions
{
    public const string Section = "Modules:SecurIp";

    /// <summary>Max. Wartezeit auf die Sync Response (IK 02H) nach Verbindungsaufbau.</summary>
    public int SyncTimeoutSeconds { get; set; } = 10;

    /// <summary>Zufällige Verzögerung nach Erhalt der Sync Response in ms (VdS 2465-2 8.2: 2–4 s).</summary>
    public int SyncDelayMinMilliseconds { get; set; } = 2000;

    public int SyncDelayMaxMilliseconds { get; set; } = 4000;

    /// <summary>Antwortüberwachung: max. Wartezeit auf die Antwort zu einem gesendeten Telegramm.</summary>
    public int ResponseTimeoutSeconds { get; set; } = 5;

    /// <summary>Unveränderte Wiederholungen eines unbeantworteten Telegramms vor dem Verbindungsabbau.</summary>
    public int Retries { get; set; } = 3;

    /// <summary>Abfragezyklus bei bedarfsgesteuerten bzw. noch nicht identifizierten Verbindungen.</summary>
    public int OnDemandPollMilliseconds { get; set; } = 1000;

    /// <summary>Bedarfsgesteuert: Freigabe mit Satztyp FF frühestens nach dieser Anzahl Pollingzyklen (VdS 2465-3 4.2.27).</summary>
    public int OnDemandReleaseAfterPolls { get; set; } = 10;

    /// <summary>Konstante Telegrammlänge (TL) der AE, Vielfaches von 16 (VdS 2465-2 5.3.13).</summary>
    public int BlockLength { get; set; } = 96;

    /// <summary>Spätester Wechsel des SESSION_KEY (VdS 2465-2 9.6: 7 Tage bzw. 65536 Telegrammpaare).</summary>
    public int SessionKeyLifetimeHours { get; set; } = 7 * 24;

    public int SessionKeyMaxTelegramPairs { get; set; } = 65536;

    /// <summary>Wiederholung der Uhrzeitsynchronisation (VdS 2465-2 6.9: mindestens alle 25 h).</summary>
    public int TimeSyncIntervalHours { get; set; } = 24;

    /// <summary>Zusätzliche Pollingzyklen nach Meldung/Service Request (VdS 2465-2 8.7: zufällig 3–10).</summary>
    public int ExtraPollsMin { get; set; } = 3;

    public int ExtraPollsMax { get; set; } = 10;

    /// <summary>Max. gleichzeitige Verbindungen.</summary>
    public int MaxConnections { get; set; } = 1000;

    /// <summary>Max. gleichzeitige, noch nicht angemeldete Verbindungen (eigenes Kontingent).</summary>
    public int MaxUnidentifiedConnections { get; set; } = 250;

    /// <summary>Max. gleichzeitige, noch nicht angemeldete Verbindungen je Absender-IP-Adresse.</summary>
    public int MaxUnidentifiedConnectionsPerAddress { get; set; } = 20;

    /// <summary>
    /// Höchstdauer bis zur vollständigen Anmeldung (Sync, Verzögerung, SESSION_KEY, Uhrzeit); danach Abbau. Länger
    /// als bei S2, weil Sync-Wartezeit, Verzögerung und Schlüsselwechsel mit Wiederholungen zusammenkommen.
    /// </summary>
    public int UnidentifiedTimeoutSeconds { get; set; } = 60;

    internal TcpConnectionLimits ConnectionLimits => new()
    {
        MaxUnidentified = Math.Max(1, MaxUnidentifiedConnections),
        MaxUnidentifiedPerAddress = Math.Max(1, MaxUnidentifiedConnectionsPerAddress),
        UnidentifiedTimeout = TimeSpan.FromSeconds(Math.Max(1, UnidentifiedTimeoutSeconds)),
    };
}
