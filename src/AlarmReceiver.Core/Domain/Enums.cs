namespace AlarmReceiver.Core.Domain;

/// <summary>Art einer Meldelinie. Die Einstufung (rot/gelb/neutral) liefert <see cref="LineTypes.SeverityOf"/>.</summary>
public enum LineType
{
    Alarm = 0,
    Fault = 1,
    Technical = 2,
    ArmState = 3,
    Burglary = 4,
    HoldUp = 5,
    Tamper = 6,
    Fire = 7,
    Water = 8,
    Gas = 9,
    Shutdown = 10,
    General = 11,
}

/// <summary>Einstufung eines Ereignisses für Anzeige (Farbe) und Signalton.</summary>
public enum EventSeverity
{
    /// <summary>Neutral: Rücksetzung, Information, allgemeine Meldung.</summary>
    Normal = 0,

    /// <summary>Gelb: Störung, technische Meldung, Abschaltung, Ausfall eines von mehreren Wegen.</summary>
    Fault = 1,

    /// <summary>Rot: Gefahrenmeldung, Ausfall aller Wege.</summary>
    Alarm = 2,

    /// <summary>Rot: Verletzung des Scharf/Unscharf-Zeitfensters (eigener Signalton).</summary>
    ArmViolation = 3,
}

public static class LineTypes
{
    /// <summary>Reihenfolge für Auswahllisten.</summary>
    public static readonly LineType[] Ordered =
    [
        LineType.Burglary, LineType.HoldUp, LineType.Tamper, LineType.Fire, LineType.Water, LineType.Gas, LineType.Alarm,
        LineType.Fault, LineType.Technical, LineType.Shutdown, LineType.General, LineType.ArmState,
    ];

    /// <summary>Einstufung einer ausgelösten Linie: Gefahr rot, Störung/Technik/Abschaltung gelb, sonst neutral.</summary>
    public static EventSeverity SeverityOf(LineType t) => t switch
    {
        LineType.Fault or LineType.Technical or LineType.Shutdown => EventSeverity.Fault,
        LineType.General or LineType.ArmState => EventSeverity.Normal,
        _ => EventSeverity.Alarm,
    };
}

/// <summary>Übertragungsprotokoll einer AÜE.</summary>
public enum ReceiverProtocol
{
    /// <summary>VdS 2465 mit Ergänzung S2 (TCP/IP), Satztypen nach VdS 2465 / 2465-1.</summary>
    Vds2465S2 = 0,

    /// <summary>VdS-SecurIP: VdS 2465-2 (Übertragungsprozedur) mit Satztypen nach VdS 2465-3.</summary>
    VdsSecurIp = 1,
}

/// <summary>Rolle eines Übertragungswegs.</summary>
public enum PathRole
{
    Primary = 0,
    Secondary = 1,
}

/// <summary>Verbindungsart eines Übertragungswegs.</summary>
public enum ConnectionMode
{
    /// <summary>Bedarfsgesteuerte Verbindung: Aufbau nur bei Meldung bzw. Testmeldung.</summary>
    OnDemand = 0,

    /// <summary>Stehende Verbindung: dauerhaft aufgebaut und per Protokoll überwacht.</summary>
    Standing = 1,
}

/// <summary>Operatorebenen. Höherer Wert schließt die Rechte der niedrigeren ein.</summary>
public enum UserRole
{
    ReadOnly = 0,
    Operator = 1,
    Administrator = 2,
}

public enum NotificationChannel
{
    Email = 0,

    /// <summary>SMS an die Mobilnummer des Ansprechpartners, versendet über die eingerichteten SMS-Versandwege.</summary>
    Sms = 1,

    /// <summary>
    /// Push-Benachrichtigung an ein gekoppeltes App-Gerät (Empfänger „app:&lt;Geräte-Id&gt;“). Nicht über Benachrichtigungsregeln,
    /// sondern je Gerät nach den in der App gewählten Meldungsarten (<see cref="Services.PushPlanner"/>).
    /// </summary>
    Push = 2,
}

public static class NotificationChannels
{
    /// <summary>Kanäle der Benachrichtigungsregeln und Vorlagen (ohne Push).</summary>
    public static readonly NotificationChannel[] Rules = [NotificationChannel.Email, NotificationChannel.Sms];
}

/// <summary>Meldungstyp einer Benachrichtigungsvorlage (je Versandweg eine Vorlage).</summary>
public enum NotificationTemplateKind
{
    /// <summary>Auslösung einer Alarmlinie (Einbruch, Überfall, Sabotage, Brand, Wasser, Gas, Alarm).</summary>
    LineAlarm = 0,

    /// <summary>Auslösung einer sonstigen Linie (Störung, technische, allgemeine Meldung, Abschaltung).</summary>
    LineOther = 1,

    LineRestored = 2,
    Armed = 3,
    Disarmed = 4,
    PathFailure = 5,
    PathRestored = 6,
    TotalFailure = 7,
    TotalRestored = 8,
    ArmWindowViolation = 9,
    ArmWindowCleared = 10,
    DeviceActivated = 11,
    DeviceRestored = 12,

    /// <summary>Sammelbenachrichtigung für Alarmmeldungen (<see cref="Services.AlarmCollector"/>).</summary>
    CollectedAlarms = 13,
}

/// <summary>Zeile der Benachrichtigungsmatrix.</summary>
public enum NotificationCategory
{
    /// <summary>Meldelinie (LineId).</summary>
    Line = 0,

    /// <summary>Ausfall/Wiederherstellung des Primärwegs.</summary>
    PathPrimary = 1,

    /// <summary>Ausfall/Wiederherstellung des Sekundärwegs.</summary>
    PathSecondary = 2,

    /// <summary>Ausfall aller Wege bzw. Ende des Gesamtausfalls.</summary>
    TotalFailure = 3,

    /// <summary>Verletzung des Zeitfensters eines Sicherungsbereichs (AreaId).</summary>
    ArmWindow = 4,

    /// <summary>Gerätemeldungen der ÜE/Zentrale, sofern keine Linie 0 angelegt ist.</summary>
    Device = 5,
}

/// <summary>Art eines gespeicherten Ereignisses.</summary>
public enum EventKind
{
    LineActivated = 0,
    LineRestored = 1,
    Armed = 2,
    Disarmed = 3,
    TestMessage = 4,
    PathFailure = 5,
    PathRestored = 6,
    ArmWindowNotArmed = 7,
    DisarmOutsideWindow = 8,
    ConnectionEstablished = 9,
    ConnectionClosed = 10,
    UnknownTransmitter = 11,
    ProtocolError = 12,
    UnknownLine = 13,
    System = 14,
    ArmWindowViolationCleared = 15,
    DeviceMessage = 16,
    TotalPathFailure = 17,
    TotalPathRestored = 18,
    ArmWindowNotDisarmed = 19,
    ArmedInsideDisarmWindow = 20,

    /// <summary>Auslösung bzw. Zeitfensterverletzung von einem Benutzer quittiert.</summary>
    Acknowledged = 21,
}

/// <summary>Verhalten eines Tages im Scharf/Unscharf-Zeitplan.</summary>
public enum ArmWindowMode
{
    /// <summary>
    /// Zeitfenster: „unscharf zulässig von–bis“ (außerhalb muss scharf sein) und/oder „muss unscharf von–bis“.
    /// Beide sind optional; überwacht wird nur, was angegeben ist.
    /// </summary>
    Window = 0,

    /// <summary>Ganztägig geschlossen: Objekt muss den ganzen Tag scharf sein.</summary>
    Closed = 1,

    /// <summary>An diesem Tag keine Überwachung.</summary>
    Unmonitored = 2,
}

public enum ScheduleDayKind
{
    Weekday = 0,
    Holiday = 1,
}

public enum SmtpSecurity
{
    None = 0,
    StartTls = 1,
    SslOnConnect = 2,
    Auto = 3,
}

/// <summary>HTTP-Methode eines SMS-Versandwegs.</summary>
public enum SmsHttpMethod
{
    Get = 0,
    Post = 1,
}

/// <summary>Format des Anfrageinhalts; bestimmt die Kodierung der Platzhalter im Inhalt.</summary>
public enum SmsBodyFormat
{
    /// <summary>Kein Inhalt (z. B. GET mit allen Angaben in der Adresse).</summary>
    None = 0,

    /// <summary>JSON (application/json); Platzhalter werden als JSON-Zeichenkette ohne Anführungszeichen eingesetzt.</summary>
    Json = 1,

    /// <summary>Formular (application/x-www-form-urlencoded); Platzhalter werden URL-kodiert.</summary>
    Form = 2,

    /// <summary>Text (text/plain); Platzhalter werden unverändert eingesetzt.</summary>
    Text = 3,
}

/// <summary>Schreibweise der Empfängernummer, wie sie die Gegenstelle erwartet.</summary>
public enum SmsNumberFormat
{
    /// <summary>+491511234567</summary>
    Plus = 0,

    /// <summary>00491511234567</summary>
    DoubleZero = 1,

    /// <summary>491511234567</summary>
    Digits = 2,

    /// <summary>01511234567 (Inlandsnummern national, Auslandsnummern mit 00)</summary>
    National = 3,
}

/// <summary>Umgang mit Texten über der Höchstlänge eines Versandwegs.</summary>
public enum SmsLongText
{
    /// <summary>In mehrere Nachrichten aufteilen (je Teil eine Anfrage).</summary>
    Split = 0,

    /// <summary>Auf die Höchstlänge kürzen.</summary>
    Truncate = 1,
}
