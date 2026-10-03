namespace AlarmReceiver.Core.Domain;

/// <summary>Art einer Meldelinie.</summary>
public enum LineType
{
    Alarm = 0,
    Fault = 1,
    Technical = 2,
    ArmState = 3,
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
}

/// <summary>Verhalten eines Tages im Scharf/Unscharf-Zeitplan.</summary>
public enum ArmWindowMode
{
    /// <summary>Unscharf zulässig im Zeitfenster Von–Bis, außerhalb muss scharf sein.</summary>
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
