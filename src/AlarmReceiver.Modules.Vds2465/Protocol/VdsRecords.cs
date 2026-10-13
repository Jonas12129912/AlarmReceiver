using System.Text;

namespace AlarmReceiver.Modules.Vds2465.Protocol;

/// <summary>Satztypen (SK) nach VdS 2465.</summary>
public static class RecordType
{
    public const byte Priority = 0x01;
    public const byte Message = 0x02;
    public const byte Acknowledge = 0x03;
    public const byte MessageNoAck = 0x04;
    public const byte Request = 0x10;
    public const byte Error = 0x11;
    public const byte Status = 0x20;
    public const byte TestMessage = 0x40;
    public const byte TestAcknowledge = 0x41;
    public const byte DateTime = 0x50;
    public const byte Manufacturer = 0x51;
    public const byte SupportedTypes = 0x55;
    public const byte Text = 0x54;
    public const byte IdentNumber = 0x56;
    public const byte TransportService = 0x61;
    public const byte FrameCounter = 0x73;
    public const byte EndOfConnection = 0xFF;

    /// <summary>Von der Empfangsseite unterstützte Satztypen (Antwort auf Abfrage 10H/55H).</summary>
    public static readonly byte[] SupportedByReceiver =
        [Message, Acknowledge, MessageNoAck, Request, Error, Status, TestMessage, TestAcknowledge, DateTime, Text, SupportedTypes, IdentNumber, EndOfConnection];

    /// <summary>In VdS 2465 / S1 / S2 definierte bzw. herstellerspezifisch reservierte Satztypen.</summary>
    public static bool IsKnown(byte type) => type switch
    {
        0x01 or 0x02 or 0x03 or 0x04 or 0x10 or 0x11 or 0x20 or 0x24 or 0x25 or 0x26 or 0x30 or 0x35 => true,
        0x40 or 0x41 or 0x42 or 0x44 or 0x48 => true,
        >= 0x50 and <= 0x56 => true,
        0x60 or 0x61 or 0x62 or 0x63 => true,
        >= 0x70 and <= 0x74 => true,
        >= 0x0C and <= 0x0F => true, // herstellerspezifisch
        >= 0xA0 and <= 0xEF => true, // herstellerspezifisch
        0xFF => true,
        _ => false,
    };
}

/// <summary>Fehlercodes des Satztyps 11H.</summary>
public static class ErrorCode
{
    public const byte General = 0x00;
    public const byte NotPossible = 0x02;
    public const byte NegativeAck = 0x03;
    public const byte UnknownRecordType = 0xFF;
}

/// <summary>Satz: RL(1) | Typ(1) | Daten(RL).</summary>
public sealed record VdsRecord(byte Type, byte[] Data)
{
    public byte[] ToBytes()
    {
        var b = new byte[Data.Length + 2];
        b[0] = (byte)Data.Length;
        b[1] = Type;
        Data.CopyTo(b, 2);
        return b;
    }

    public override string ToString() => $"{Type:X2}[{Convert.ToHexString(Data)}]";
}

/// <summary>Meldungssatz (Typ 02/03/04/20): G|B, Adresse, Adresszusatz, Adresserweiterung, Meldungsart.</summary>
public sealed record VdsMessage(byte Type, int Device, int Area, int Address, int AddressSuffix, int AddressExtension, byte MessageCode)
{
    /// <summary>Bit 7 = 0: ausgelöst / Ein / scharf; Bit 7 = 1: Ruhe / Aus / unscharf.</summary>
    public bool Active => (MessageCode & 0x80) == 0;

    public int BaseCode => MessageCode & 0x7F;

    /// <summary>Zustandsmeldung Sicherungsbereich scharf/intern scharf (61/62 bzw. E1/E2).</summary>
    public bool IsArmStateCode => BaseCode is 0x61 or 0x62;

    /// <summary>
    /// Einmaliges Ereignis ohne Zustand, für das keine Rücksetzung folgt: Abschaltung (51H, z. B. Melder bei einer
    /// Notschärfung abgeschaltet), Rücksetzen (52H), Neustart/Wiederanlauf (53H).
    /// </summary>
    public bool IsInformation => BaseCode is 0x51 or 0x52 or 0x53;

    /// <summary>Adresserweiterung 10H: Störung des Geräts (S1 8.2.2).</summary>
    public bool IsFault => AddressExtension == 0x10;

    /// <summary>Niederwertiges Halbbyte der Adresserweiterung = 1: Meldeeingang.</summary>
    public bool IsInput => !IsFault && (AddressExtension & 0x0F) == 0x01;

    /// <summary>
    /// Liniennummer: Adresse (Meldergruppe) zuzüglich Adress-Offset aus dem höherwertigen Halbbyte der
    /// Adresserweiterung (VdS 2465 8.2.2).
    /// </summary>
    public int LineNumber => IsFault ? Address : ((AddressExtension >> 4) * 256) + Address;

    /// <summary>
    /// Meldung bezieht sich nicht auf eine Meldelinie: gesamte Zentrale (Adresse 0), Gerätestörung
    /// (Adresserweiterung 10H) oder Schaltausgang.
    /// </summary>
    public bool IsDeviceMessage => !IsInput || Address == 0;

    public static VdsMessage? Parse(VdsRecord r)
    {
        if (r.Data.Length < 5) return null;
        var d = r.Data;
        return new VdsMessage(r.Type, d[0] >> 4, d[0] & 0x0F, d[1], d[2], d[3], d[4]);
    }

    public VdsRecord ToRecord(byte type) =>
        new(type, [(byte)((Device << 4) | (Area & 0x0F)), (byte)Address, (byte)AddressSuffix, (byte)AddressExtension, MessageCode]);

    public string Describe()
    {
        var what = IsFault ? FaultAddressName(Address)
            : (AddressExtension & 0x0F) == 0x02 ? $"Ausgang {LineNumber}"
            : Address == 0 ? "Zentrale"
            : null;
        var prefix = what is null ? "" : $"{what}: ";
        return $"{prefix}{MessageCodes.Describe(MessageCode)} (Gerät {Device}, Bereich {Area}, Adr {Address}, Zus {AddressSuffix}, Erw {AddressExtension:X2}, Art {MessageCode:X2})";
    }

    /// <summary>Adressbelegung bei Adresserweiterung 10H (S1 8.2.7).</summary>
    private static string FaultAddressName(int address) => address switch
    {
        0x01 => "Unterspannung",
        0x02 => "Akkufehler",
        0x03 => "Netzfehler",
        0x17 => "Fehler Übertragungs-Primärweg",
        0x18 => "Fehler Übertragungs-Ersatzweg",
        _ => $"Störung Adresse {address}",
    };
}

public static class VdsRecords
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    public static List<VdsRecord> Parse(ReadOnlySpan<byte> payload)
    {
        var list = new List<VdsRecord>();
        int i = 0;
        while (i + 2 <= payload.Length)
        {
            int rl = payload[i];
            byte type = payload[i + 1];
            if (i + 2 + rl > payload.Length)
                throw new S2FrameException($"Satz {type:X2} mit Länge {rl} überschreitet Nutzdaten.");
            list.Add(new VdsRecord(type, payload.Slice(i + 2, rl).ToArray()));
            i += 2 + rl;
        }
        return list;
    }

    public static byte[] Build(IEnumerable<VdsRecord> records) => records.SelectMany(r => r.ToBytes()).ToArray();

    /// <summary>Identnummer: 2 Ziffern je Byte, erste Ziffer im unteren Halbbyte, ungenutzt = F.</summary>
    public static string DecodeIdent(byte[] data)
    {
        var sb = new StringBuilder();
        foreach (var b in data)
        {
            foreach (var nibble in new[] { b & 0x0F, b >> 4 })
            {
                if (nibble > 9) return sb.ToString();
                sb.Append((char)('0' + nibble));
            }
        }
        return sb.ToString();
    }

    public static byte[] EncodeIdent(string digits)
    {
        if (digits.Length == 0 || digits.Length > 12 || !digits.All(char.IsAsciiDigit))
            throw new ArgumentException("Identnummer muss aus 1–12 Ziffern bestehen.", nameof(digits));
        var bytes = new byte[(digits.Length + 1) / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            int lo = digits[2 * i] - '0';
            int hi = 2 * i + 1 < digits.Length ? digits[2 * i + 1] - '0' : 0x0F;
            bytes[i] = (byte)((hi << 4) | lo);
        }
        return bytes;
    }

    /// <summary>
    /// Datum/Uhrzeit (binär): Jahr%100, Jahrhundert, Monat, Tag, Stunde, Minute[, Sekunde]. Unplausible Werte
    /// (Jahr außerhalb 2000–2199, Jahr%100 &gt; 99, ungültiges Datum) ergeben null.
    /// </summary>
    public static DateTime? DecodeDateTime(byte[] d)
    {
        if (d.Length < 6 || d[0] > 99) return null;
        try
        {
            int year = d[1] * 100 + d[0];
            if (year is < 2000 or > 2199) return null;
            return new DateTime(year, d[2], d[3], d[4], d[5], d.Length >= 7 ? d[6] : 0, DateTimeKind.Unspecified);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static VdsRecord EncodeDateTime(DateTime t) =>
        new(RecordType.DateTime, [(byte)(t.Year % 100), (byte)(t.Year / 100), (byte)t.Month, (byte)t.Day, (byte)t.Hour, (byte)t.Minute, (byte)t.Second]);

    public static string DecodeText(byte[] d) => Latin1.GetString(d).TrimEnd('\0', ' ');

    public static VdsRecord EncodeText(string text) => new(RecordType.Text, Latin1.GetBytes(text.Length > 250 ? text[..250] : text));
}

/// <summary>Auswertung von Blockstatus (24H) und Blockstatus „Alles“ (26H) für Meldeeingänge.</summary>
public static class BlockStatus
{
    public const byte Block = 0x24;
    public const byte BlockAll = 0x26;

    /// <summary>
    /// Liefert die Zustände der Meldeeingänge. Bit = 0: Ein/ausgelöst/scharf, Bit = 1: Ruhe/Aus/unscharf
    /// (VdS 2465 8.2.8). Blöcke für Ausgänge, Störungen oder Adresszusätze werden übergangen.
    /// </summary>
    public static IEnumerable<(int Line, bool Active)> Inputs(VdsRecord r)
    {
        var d = r.Data;
        if (r.Type == Block)
        {
            // G|B, Adresse, Adresszusatz, Adresserweiterung, Statusbytes … – Bit 0 des 1. Oktetts = Adresse.
            // Startadresse 0 (Zentrale) bedeutet „ab Eingang 1“ (mit Telenot comXline verifiziert).
            if (d.Length < 5 || d[2] != 0 || d[3] == 0x10 || (d[3] & 0x0F) != 0x01) yield break;
            int baseLine = (d[3] >> 4) * 256 + (d[1] == 0 ? 1 : d[1]);
            for (int i = 4; i < d.Length; i++)
                for (int bit = 0; bit < 8; bit++)
                    yield return (baseLine + (i - 4) * 8 + bit, (d[i] & (1 << bit)) == 0);
        }
        else if (r.Type == BlockAll)
        {
            // G|B, Adresse, Adresszusatz, dann je Block: Adresserweiterung, Blocklänge, Oktette (S1 8.2.9).
            // Annahme: 1. Bit = Eingang 1 bzw. die angegebene Adresse.
            if (d.Length < 3 || d[2] != 0) yield break;
            int i = 3;
            while (i + 2 <= d.Length)
            {
                byte ext = d[i];
                int len = d[i + 1];
                if (i + 2 + len > d.Length) yield break;
                if (ext != 0x10 && (ext & 0x0F) == 0x01)
                {
                    int baseLine = (ext >> 4) * 256 + (d[1] == 0 ? 1 : d[1]);
                    for (int j = 0; j < len; j++)
                        for (int bit = 0; bit < 8; bit++)
                            yield return (baseLine + j * 8 + bit, (d[i + 2 + j] & (1 << bit)) == 0);
                }
                i += 2 + len;
            }
        }
    }
}

/// <summary>Klartexte der Meldungsarten (Bit 7 = Rücksetzung).</summary>
public static class MessageCodes
{
    private static readonly Dictionary<int, string> Names = new()
    {
        [0x00] = "Meldung", [0x01] = "Revision", [0x02] = "Test",
        [0x10] = "Brand", [0x11] = "Brand Handmelder", [0x12] = "Brand automatisch", [0x13] = "Löschanlage",
        [0x20] = "Überfall/Einbruch", [0x21] = "Überfall", [0x22] = "Einbruch", [0x23] = "Sabotage", [0x24] = "Geiselnahme",
        [0x30] = "Störung", [0x31] = "Störung Primärleitung", [0x32] = "Störung Netz", [0x33] = "Störung Batterie",
        [0x34] = "Störung Übertragungsweg", [0x35] = "Erdschluss", [0x36] = "Testmeldung ausgeblieben",
        [0x37] = "Störung Energieversorgung ÜG", [0x38] = "Pufferüberlauf", [0x39] = "Meldungen nicht abgesetzt",
        [0x3A] = "Störung Übertragungsweg 1", [0x3B] = "Störung Übertragungsweg 2",
        [0x40] = "Technik", [0x41] = "Technikalarm",
        [0x48] = "Notmeldung", [0x49] = "Notmeldung", [0x4A] = "Notmeldung", [0x4B] = "Notmeldung", [0x4C] = "Notmeldung",
        [0x50] = "Gerätemeldung", [0x51] = "Abschaltung", [0x52] = "Rücksetzen", [0x53] = "Neustart",
        [0x54] = "Pufferüberlauf", [0x55] = "Systemstörung", [0x56] = "Deckelkontakt",
        [0x61] = "Sicherungsbereich scharf", [0x62] = "Intern scharf", [0x63] = "Revision", [0x64] = "Tagbetrieb",
    };

    public static string Describe(byte code)
    {
        bool reset = (code & 0x80) != 0;
        int baseCode = code & 0x7F;
        if (baseCode is 0x61 or 0x62)
            return reset ? (baseCode == 0x61 ? "Sicherungsbereich unscharf" : "Intern unscharf") : Names[baseCode];

        var name = Names.TryGetValue(baseCode, out var n) ? n
            : baseCode >= 0x70 ? $"Herstellerspezifisch {baseCode:X2}"
            : $"Meldungsart {baseCode:X2}";
        return reset ? $"{name} – Rücksetzung" : name;
    }
}
