using System.Buffers.Binary;
using System.Text;
using AlarmReceiver.Modules.Vds2465.Protocol;

namespace AlarmReceiver.Modules.Vds2465.SecurIp;

/// <summary>Satztypen nach VdS 2465-3 (zusätzlich zu den in <see cref="RecordType"/> definierten).</summary>
public static class SecurIpRecordType
{
    public const byte Message = 0x02;
    public const byte Acknowledge = 0x03;
    public const byte Request = 0x10;
    public const byte Error = 0x11;
    public const byte Status = 0x20;
    public const byte BlockStatus = 0x26;
    public const byte MeasuredValue = 0x30;
    public const byte Transponder = 0x31;
    public const byte Person = 0x32;
    public const byte DateTime = 0x50;
    public const byte Text = 0x54;
    public const byte SupportedTypes = 0x55;
    public const byte DeviceIdentification = 0x57;
    public const byte DeviceUuid = 0x58;
    public const byte DeviceFeatures = 0x59;
    public const byte PathStatus = 0x60;
    public const byte TransportService = 0x61;
    public const byte EndOfConnection = 0xFF;

    /// <summary>Von der AE unterstützte Satztypen (Antwort auf Abfrage 10H/55H).</summary>
    public static readonly byte[] SupportedByReceiver =
        [Message, Acknowledge, Request, Error, Status, BlockStatus, MeasuredValue, Transponder, Person, DateTime, Text,
         SupportedTypes, DeviceIdentification, DeviceUuid, DeviceFeatures, PathStatus, TransportService, EndOfConnection];

    /// <summary>In VdS 2465-3 definierte bzw. herstellerspezifisch reservierte Satztypen.</summary>
    public static bool IsKnown(byte type) => type switch
    {
        0x02 or 0x03 or 0x10 or 0x11 or 0x20 or 0x26 or 0x30 or 0x31 or 0x32 or 0x35 or 0x44 or 0x48 => true,
        0x50 or 0x54 or 0x55 or 0x57 or 0x58 or 0x59 or 0x60 or 0x61 or 0x62 or 0x70 or 0x71 or 0x72 => true,
        >= 0x0C and <= 0x0F => true,
        >= 0xA0 and <= 0xEF => true,
        0xFF => true,
        _ => false,
    };
}

/// <summary>Rückmeldecodes des Satztyps 03H (VdS 2465-3 4.2.4).</summary>
public static class AckCode
{
    public const byte Positive = 0x00;
    public const byte Negative = 0x03;
}

/// <summary>
/// Meldungssatz 02H (VdS 2465-3 4.2.3): GMA-Nr, Bereich, Adresse (2 Byte), Adresserweiterung, Meldungsart,
/// Ereigniszähler (4 Byte), Meldepunktnummer (5 Byte).
/// </summary>
public sealed record SecurIpMessage(int Gma, int Area, int Address, byte AddressExtension, byte MessageCode,
    uint EventCounter, byte[] DetectionPoint)
{
    public const int Length = 15;

    public bool Active => (MessageCode & 0x80) == 0;
    public int BaseCode => MessageCode & 0x7F;
    public bool IsArmStateCode => BaseCode is 0x61 or 0x62;

    /// <summary>
    /// Einmaliges Ereignis ohne Zustand, für das keine Rücksetzung folgt: Abschaltung (51H, z. B. Melder bei einer
    /// Notschärfung abgeschaltet), Rücksetzen (52H), Neustart/Wiederanlauf (53H).
    /// </summary>
    public bool IsInformation => BaseCode is 0x51 or 0x52 or 0x53;

    /// <summary>Testmeldung der ÜE: GMA 0, Adresse 0, Adresserweiterung 10H, Meldungsart 02H.</summary>
    public bool IsTestMessage => Gma == 0 && Address == 0 && AddressExtension == 0x10 && MessageCode == 0x02;

    public bool IsInput => AddressExtension == 0x01;

    /// <summary>Nicht linienbezogen: Störung/Status (10H), Schaltausgang oder gesamte Zentrale (Adresse 0).</summary>
    public bool IsDeviceMessage => !IsInput || Address == 0;

    public static SecurIpMessage? Parse(ReadOnlySpan<byte> d)
    {
        if (d.Length < 6) return null;
        uint counter = d.Length >= 10 ? BinaryPrimitives.ReadUInt32BigEndian(d[6..]) : 0;
        var point = d.Length >= 15 ? d.Slice(10, 5).ToArray() : new byte[5];
        return new SecurIpMessage(d[0], d[1], BinaryPrimitives.ReadUInt16BigEndian(d[2..]), d[4], d[5], counter, point);
    }

    /// <summary>Quittung 03H: Rückmeldecode + gespiegelter Inhalt des Satzes 02H.</summary>
    public static VdsRecord Acknowledge(byte[] messageData, byte code) =>
        new(SecurIpRecordType.Acknowledge, [code, .. messageData]);

    public byte[] ToBytes()
    {
        var b = new byte[Length];
        b[0] = (byte)Gma;
        b[1] = (byte)Area;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)Address);
        b[4] = AddressExtension;
        b[5] = MessageCode;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(6), EventCounter);
        DetectionPoint.AsSpan(0, Math.Min(5, DetectionPoint.Length)).CopyTo(b.AsSpan(10));
        return b;
    }

    public string Describe()
    {
        string? what = AddressExtension == 0x10 ? (Address == 0 ? "ÜE" : FaultAddressName(Address))
            : AddressExtension == 0x02 ? $"Ausgang {Address}"
            : Address == 0 ? "Zentrale"
            : null;
        var prefix = what is null ? "" : $"{what}: ";
        var mp = DetectionPoint.Any(b => b != 0) ? $", Meldepunkt {Convert.ToHexString(DetectionPoint)}" : "";
        return $"{prefix}{MessageCodes.Describe(MessageCode)} (GMA {Gma}, Bereich {Area}, Adr {Address}, Erw {AddressExtension:X2}, " +
               $"Art {MessageCode:X2}, Ereignis {EventCounter}{mp})";
    }

    public static string FaultAddressName(int address) => address switch
    {
        0x01 => "Unterspannung",
        0x02 => "Akku-/Batteriefehler",
        0x03 => "Netzfehler",
        0x17 => "Fehler Übertragung Erstweg",
        0x18 => "Fehler Übertragung Zweitweg",
        _ => $"Störung/Status Adresse {address}",
    };
}

public static class SecurIpRecords
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    /// <summary>Status 20H (11 Byte): GMA, Bereich, Adresse(2), Adresserweiterung, Meldungsart, Meldepunkt(5).</summary>
    public static SecurIpMessage? ParseStatus(ReadOnlySpan<byte> d)
    {
        if (d.Length < 6) return null;
        var point = d.Length >= 11 ? d.Slice(6, 5).ToArray() : new byte[5];
        return new SecurIpMessage(d[0], d[1], BinaryPrimitives.ReadUInt16BigEndian(d[2..]), d[4], d[5], 0, point);
    }

    /// <summary>Blockstatus 26H: „letzter Block“ + Arrayelemente zu je 6 Byte (GMA, Bereich, Adresse(2), Erw, Meldungsart).</summary>
    public static (bool LastBlock, List<SecurIpMessage> Elements) ParseBlockStatus(ReadOnlySpan<byte> d)
    {
        var list = new List<SecurIpMessage>();
        if (d.Length < 1) return (true, list);
        for (int i = 1; i + 6 <= d.Length; i += 6)
            list.Add(new SecurIpMessage(d[i], d[i + 1], BinaryPrimitives.ReadUInt16BigEndian(d[(i + 2)..]), d[i + 4], d[i + 5], 0, new byte[5]));
        return (d[0] == 0x01, list);
    }

    /// <summary>Datum/Uhrzeit 50H in UTC mit Zeitversatz in Minuten (Zweierkomplement), VdS 2465-3 4.2.15.</summary>
    public static DateTimeOffset? ParseDateTime(ReadOnlySpan<byte> d)
    {
        if (d.Length < 7) return null;
        try
        {
            var utc = new DateTime(d[1] * 100 + d[0], d[2], d[3], d[4], d[5], d[6], DateTimeKind.Utc);
            int offsetMinutes = d.Length >= 9 ? BinaryPrimitives.ReadInt16BigEndian(d[7..]) : 0;
            var offset = TimeSpan.FromMinutes(offsetMinutes);
            return offset.Duration() <= TimeSpan.FromHours(14)
                ? new DateTimeOffset(utc).ToOffset(offset)
                : new DateTimeOffset(utc);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static VdsRecord EncodeDateTime(DateTimeOffset time)
    {
        var utc = time.UtcDateTime;
        var d = new byte[9];
        d[0] = (byte)(utc.Year % 100);
        d[1] = (byte)(utc.Year / 100);
        d[2] = (byte)utc.Month;
        d[3] = (byte)utc.Day;
        d[4] = (byte)utc.Hour;
        d[5] = (byte)utc.Minute;
        d[6] = (byte)utc.Second;
        BinaryPrimitives.WriteInt16BigEndian(d.AsSpan(7), (short)time.Offset.TotalMinutes);
        return new VdsRecord(SecurIpRecordType.DateTime, d);
    }

    /// <summary>Geräteidentifikation 57H: GMA, dann je Länge+Text: Seriennummer, Hersteller, Gerätetyp, Firmware.</summary>
    public static string? ParseDeviceIdentification(ReadOnlySpan<byte> d)
    {
        if (d.Length < 1) return null;
        var parts = new List<string>();
        int i = 1;
        while (i < d.Length && parts.Count < 4)
        {
            int len = d[i];
            if (i + 1 + len > d.Length) break;
            parts.Add(Latin1.GetString(d.Slice(i + 1, len)).Trim());
            i += 1 + len;
        }
        if (parts.Count == 0) return null;
        string Part(int n) => n < parts.Count ? parts[n] : "";
        return $"{Part(1)} {Part(2)} (SN {Part(0)}, FW {Part(3)})".Trim();
    }

    public static VdsRecord EncodeDeviceIdentification(string serial, string manufacturer, string type, string firmware)
    {
        var data = new List<byte> { 0x00 };
        foreach (var s in new[] { serial, manufacturer, type, firmware })
        {
            var bytes = Latin1.GetBytes(s.Length > 32 ? s[..32] : s);
            data.Add((byte)bytes.Length);
            data.AddRange(bytes);
        }
        return new VdsRecord(SecurIpRecordType.DeviceIdentification, [.. data]);
    }

    /// <summary>
    /// Gerätemerkmale 59H: GMA, dann Elemente aus Länge (inkl. 2 Byte Typ), Typ und ASCII-Wert. Beobachtet bei Telenot
    /// comXline: 0001H MAC-Adresse, 0102H IMEI, 0202H SIM-Kartennummer (ICCID).
    /// </summary>
    public static string? ParseDeviceFeatures(ReadOnlySpan<byte> d)
    {
        var parts = new List<string>();
        int i = 1;
        while (i + 3 <= d.Length)
        {
            int len = d[i];
            if (len < 2 || i + 1 + len > d.Length) break;
            int type = (d[i + 1] << 8) | d[i + 2];
            var value = Latin1.GetString(d.Slice(i + 3, len - 2)).Trim('\0', ' ');
            var name = type switch { 0x0001 => "MAC", 0x0102 => "IMEI", 0x0202 => "SIM", _ => $"Merkmal {type:X4}" };
            parts.Add($"{name} {value}");
            i += 1 + len;
        }
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    public static string? ParseUuid(ReadOnlySpan<byte> d) =>
        d.Length >= 1 && d.Length >= 1 + d[0] ? Convert.ToHexString(d.Slice(1, d[0])) : null;

    /// <summary>Transportdienstkennung 61H: Kennung, Verbindungsweg (1 = Erstweg, 2 = Zweitweg), Verbindungsart (0/1).</summary>
    public static string DescribeTransport(ReadOnlySpan<byte> d)
    {
        if (d.Length < 3) return "Transportdienst unbekannt";
        var net = d[0] switch { 0x90 => "TCP/IP leitungsgebunden", 0x91 => "TCP/IP Funk", _ => $"Kennung {d[0]:X2}" };
        var way = d[1] switch { 0x01 => "Erstweg", 0x02 => "Zweitweg", _ => $"Weg {d[1]}" };
        var mode = d[2] == 0x01 ? "stehend" : "bedarfsgesteuert";
        return $"{net}, {way}, {mode}";
    }

    public static VdsRecord EncodeTransport(byte kind, byte way, bool standing) =>
        new(SecurIpRecordType.TransportService, [kind, way, (byte)(standing ? 1 : 0)]);

    public static string Text(ReadOnlySpan<byte> d) => Latin1.GetString(d).TrimEnd('\0', ' ');

    public static VdsRecord Error(byte code, byte? unknownType = null) =>
        new(SecurIpRecordType.Error, unknownType is { } t ? [0x00, code, t] : [0x00, code]);
}
