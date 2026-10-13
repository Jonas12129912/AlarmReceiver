using System.Buffers.Binary;
using System.Security.Cryptography;
using AlarmReceiver.Modules.Vds2465.Protocol;

namespace AlarmReceiver.Modules.Vds2465.SecurIp;

/// <summary>Informationskennungen nach VdS 2465-2 Abschnitt 6.</summary>
public static class SecurIpIk
{
    public const byte SyncRequest = 0x01;
    public const byte SyncResponse = 0x02;
    public const byte Poll = 0x03;
    public const byte Data = 0x04;
    public const byte IkUnknown = 0x05;
    public const byte PkUnknown = 0x06;
    public const byte ServiceRequest = 0x07;
    public const byte KeyChange = 0x08;
}

/// <summary>Kennungen des Schlüsselwechsels (IK 08H, VdS 2465-2 6.8).</summary>
public static class KeyChangeCode
{
    public const byte MasterKeySend = 0x13;
    public const byte MasterKeyConfirm = 0x14;
    public const byte MasterKeyRequest = 0x15;
    public const byte SessionKeySend = 0x23;
    public const byte SessionKeyConfirm = 0x24;
    public const byte SessionKeyRequest = 0x25;
}

/// <summary>Verschlüsselungsart im Telegrammkopf (VdS 2465-2 5.3.2).</summary>
public static class EncryptionType
{
    public const byte None = 0x00;
    public const byte Aes128 = 0x01;
    public const byte Aes256 = 0x02;

    public static byte For(byte[]? key) => key is null ? None : key.Length == 32 ? Aes256 : Aes128;

    /// <summary>Schlüssellänge in Byte zur Verschlüsselungsart; 0 bei unverschlüsselt bzw. unbekannter Art.</summary>
    public static int KeyLength(byte type) => type switch { Aes128 => 16, Aes256 => 32, _ => 0 };
}

/// <summary>
/// Telegramm nach VdS 2465-2 5.2. Kopf (unverschlüsselt, 12 Byte): Header-Version(1) | Verschlüsselungsart(1) |
/// Protokollversion 0000H(2) | Identifikator(6) | TL(2). Danach (ggf. verschlüsselt): TC(4) | CRC(2) | RC(4) |
/// PK(1) | IK(1) | Paketnummer(2) | L(2) | Nutzdaten(L) | Füllbytes.
/// </summary>
public sealed record SecurIpFrame(byte EncryptionType, long Identifier, uint Tc, uint Rc, byte Ik, byte[] Payload,
    byte Pk = SecurIpFrame.PkVds24652, ushort PacketNumber = 0)
{
    public const byte HeaderVersion = 0x01;
    public const byte PkVds24652 = 0x03;
    public const int HeaderSize = 12;
    public const int FixedSize = 16;
    public const int MinPadding = 8;
    public const int MaxTelegramLength = 0x400;
    public const long UnknownIdentifier = 0xFFFFFFFFFFFF;

    /// <summary>Größte Nutzdatenlänge L, die verschlüsselt (mit mindestens 8 Füllbytes) in 0400H passt.</summary>
    public const int MaxPayloadLength = MaxTelegramLength - FixedSize - MinPadding;
}

/// <summary>Ein empfangenes, noch verschlüsseltes Telegramm.</summary>
public sealed record SecurIpRaw(byte EncryptionType, long Identifier, byte[] Block)
{
    /// <summary>Letzter Chiffreblock – IV für die Verkettung (VdS 2465-2 7).</summary>
    public byte[] LastCipherBlock => Block.Length >= 16 ? Block[^16..] : [];
}

public static class SecurIpCodec
{
    /// <summary>
    /// Kodiert ein Telegramm. Ohne Schlüssel ungesichert (TL = 16 + L). Mit Schlüssel AES-CBC mit dem übergebenen IV,
    /// Auffüllung mit mindestens 8 zufälligen Füllbytes auf ein Vielfaches von 16 bzw. auf <paramref name="blockLength"/>.
    /// </summary>
    /// <returns>Gesendete Bytes und letzter Chiffreblock (für die Verkettung).</returns>
    public static (byte[] Bytes, byte[] LastCipherBlock) Encode(SecurIpFrame f, byte[]? key, byte[]? iv, int blockLength = 0)
    {
        int plainLen = SecurIpFrame.FixedSize + f.Payload.Length;
        int blockLen = key is null
            ? plainLen
            : Math.Max(blockLength, (plainLen + SecurIpFrame.MinPadding + 15) / 16 * 16);
        if (blockLen > SecurIpFrame.MaxTelegramLength)
            throw new ArgumentException("Telegramm zu lang (max. 0400H).", nameof(f));

        var block = new byte[blockLen];
        BinaryPrimitives.WriteUInt32BigEndian(block, f.Tc);
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(6), f.Rc);
        block[10] = f.Pk;
        block[11] = f.Ik;
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(12), f.PacketNumber);
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(14), (ushort)f.Payload.Length);
        f.Payload.CopyTo(block, SecurIpFrame.FixedSize);
        if (blockLen > plainLen) RandomNumberGenerator.Fill(block.AsSpan(plainLen));
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(4), InternetChecksum.Compute(block, skipOffset: 4));

        byte[] last = [];
        if (key is not null)
        {
            block = SecurIpCrypto.EncryptCbc(key, iv ?? throw new ArgumentNullException(nameof(iv)), block);
            last = block[^16..];
        }

        var bytes = new byte[SecurIpFrame.HeaderSize + block.Length];
        bytes[0] = SecurIpFrame.HeaderVersion;
        bytes[1] = key is null ? EncryptionType.None : f.EncryptionType;
        WriteIdentifier(bytes.AsSpan(4), f.Identifier);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(10), (ushort)block.Length);
        block.CopyTo(bytes, SecurIpFrame.HeaderSize);
        return (bytes, last);
    }

    /// <summary>Liest den Kopf und den Block eines Telegramms. Null bei sauberem Verbindungsende.</summary>
    public static async Task<SecurIpRaw?> ReadRawAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[SecurIpFrame.HeaderSize];
        int read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        if (read == 0) return null;
        if (read < header.Length) throw new EndOfStreamException("Verbindung während des Telegrammkopfs beendet.");

        if (header[0] != SecurIpFrame.HeaderVersion)
            throw new S2FrameException($"Unbekannte Header-Versionskennung {header[0]:X2}H.");
        if (header[2] != 0 || header[3] != 0)
            throw new S2FrameException("Telegramm nach VdS 2465-S2 statt VdS 2465-2 empfangen (Protokollversion ≠ 0000H).");
        ushort tl = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(10));
        if (tl < SecurIpFrame.FixedSize || tl > SecurIpFrame.MaxTelegramLength)
            throw new S2FrameException($"Ungültige Telegrammlänge TL={tl}.");

        var block = new byte[tl];
        await stream.ReadExactlyAsync(block, ct);
        return new SecurIpRaw(header[1], ReadIdentifier(header.AsSpan(4)), block);
    }

    /// <summary>
    /// Entschlüsselt und prüft ein Telegramm. Ohne Schlüssel wird nur ein unverschlüsseltes Telegramm (00H) angenommen
    /// (Sync Request), mit Schlüssel nur die dazu passende Verschlüsselungsart 01H bzw. 02H – sonst könnte sich eine
    /// Gegenstelle ohne Schlüssel mit unverschlüsselten Telegrammen anmelden.
    /// </summary>
    public static SecurIpFrame Decode(SecurIpRaw raw, byte[]? key, byte[]? iv)
    {
        byte[] plain;
        if (key is null)
        {
            if (raw.EncryptionType != EncryptionType.None) throw new S2FrameException("Kein Schlüssel für verschlüsseltes Telegramm.");
            plain = raw.Block;
        }
        else if (raw.EncryptionType == EncryptionType.None)
        {
            throw new S2FrameException("Unverschlüsseltes Telegramm (Verschlüsselungsart 00H) nach dem Sync Request nicht zulässig.");
        }
        else
        {
            if (EncryptionType.KeyLength(raw.EncryptionType) == 0)
                throw new S2FrameException($"Unbekannte Verschlüsselungsart {raw.EncryptionType:X2}H.");
            if (iv is null) throw new S2FrameException("Kein IV für verschlüsseltes Telegramm.");
            if (raw.Block.Length % 16 != 0) throw new S2FrameException("Verschlüsselte Telegrammlänge ist kein Vielfaches von 16.");
            if (EncryptionType.KeyLength(raw.EncryptionType) != key.Length)
                throw new S2FrameException($"Verschlüsselungsart {raw.EncryptionType:X2}H passt nicht zum Schlüssel.");
            plain = SecurIpCrypto.DecryptCbc(key, iv, raw.Block);
        }

        ushort expected = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(4));
        if (InternetChecksum.Compute(plain, skipOffset: 4) != expected)
            throw new S2FrameException("Prüfsummenfehler (falscher Schlüssel, falsche Verkettung oder gestörte Übertragung).");

        int len = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(14));
        if (SecurIpFrame.FixedSize + len > plain.Length)
            throw new S2FrameException($"Längenangabe L={len} überschreitet die Telegrammlänge.");

        return new SecurIpFrame(
            raw.EncryptionType,
            raw.Identifier,
            BinaryPrimitives.ReadUInt32BigEndian(plain),
            BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(6)),
            plain[11],
            plain.AsSpan(SecurIpFrame.FixedSize, len).ToArray(),
            plain[10],
            BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(12)));
    }

    public static void WriteIdentifier(Span<byte> target, long identifier)
    {
        for (int i = 5; i >= 0; i--)
        {
            target[i] = (byte)identifier;
            identifier >>= 8;
        }
    }

    public static long ReadIdentifier(ReadOnlySpan<byte> source)
    {
        long id = 0;
        for (int i = 0; i < 6; i++) id = (id << 8) | source[i];
        return id;
    }
}

/// <summary>AES-Funktionen und Schlüsselbehandlung für VdS-SecurIP.</summary>
public static class SecurIpCrypto
{
    /// <summary>
    /// IV = AES(Prä-IV) mit MASTER_KEY bzw. INIT_KEY (VdS 2465-2 7, Fußnote 2).
    /// </summary>
    public static byte[] DeriveIv(byte[] baseKey, byte[] preIv)
    {
        using var aes = Aes.Create();
        aes.Key = baseKey;
        return aes.EncryptEcb(preIv, PaddingMode.None);
    }

    public static byte[] EncryptCbc(byte[] key, byte[] iv, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(data, iv, PaddingMode.None);
    }

    public static byte[] DecryptCbc(byte[] key, byte[] iv, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data, iv, PaddingMode.None);
    }

    /// <summary>Prä-IV: Datum/Uhrzeit (7 Byte, UTC) + 9 zufällige Byte (VdS 2465-2 7, Fußnote 1).</summary>
    public static byte[] CreatePreIv(DateTime utc)
    {
        var preIv = new byte[16];
        preIv[0] = (byte)(utc.Year % 100);
        preIv[1] = (byte)(utc.Year / 100);
        preIv[2] = (byte)utc.Month;
        preIv[3] = (byte)utc.Day;
        preIv[4] = (byte)utc.Hour;
        preIv[5] = (byte)utc.Minute;
        preIv[6] = (byte)utc.Second;
        RandomNumberGenerator.Fill(preIv.AsSpan(7));
        return preIv;
    }

    /// <summary>Kryptografisch zufälliger Schlüssel, verschieden vom Vorgänger (VdS 2465-2 9.2).</summary>
    public static byte[] GenerateKey(int length, byte[]? previous = null)
    {
        while (true)
        {
            var key = RandomNumberGenerator.GetBytes(length);
            if (previous is null || !key.AsSpan().SequenceEqual(previous)) return key;
        }
    }

    /// <summary>
    /// IK 08H-Nutzdaten: Schlüssellänge in Bit (2 Byte), Kennung, Schlüsselwert. Die Schlüsselbytes werden in der
    /// übertragenen Reihenfolge („Bit 7-0“ zuerst) als AES-Schlüssel verwendet.
    /// </summary>
    public static byte[] BuildKeyChange(byte code, byte[] key)
    {
        var payload = new byte[3 + key.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)(key.Length * 8));
        payload[2] = code;
        key.CopyTo(payload, 3);
        return payload;
    }

    /// <summary>IK 08H-Bestätigung (L = 3): Schlüssellänge, Kennung.</summary>
    public static byte[] BuildKeyConfirm(byte code, int keyLength)
    {
        var payload = new byte[3];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)(keyLength * 8));
        payload[2] = code;
        return payload;
    }

    public static (int KeyLengthBits, byte Code, byte[] Key) ParseKeyChange(byte[] payload)
    {
        if (payload.Length < 3) throw new S2FrameException("IK 08H: Nutzdaten zu kurz.");
        int bits = BinaryPrimitives.ReadUInt16BigEndian(payload);
        return (bits, payload[2], payload[3..]);
    }

    /// <summary>
    /// Darstellung des INIT_KEY für die Eingabe an der ÜE: 256 Bit als Hex (LSB … MSB) gefolgt von der
    /// RFC 1071-Prüfsumme als 4 Hex-Zeichen (MSB … LSB), VdS 2465-2 9.3.
    /// </summary>
    public static string FormatInitKey(byte[] key) =>
        Convert.ToHexString(key) + ChecksumText(InternetChecksum.Compute(key));

    /// <summary>Prüfsumme wie in compasX angezeigt: niederwertiges Byte zuerst.</summary>
    public static string ChecksumText(ushort sum) => $"{sum & 0xFF:X2}{sum >> 8:X2}";

    /// <summary>Prüft eine INIT_KEY-Darstellung (Schlüssel + Prüfsumme) und liefert den Schlüssel.</summary>
    public static bool TryParseInitKey(string? text, out byte[] key)
    {
        key = [];
        var hex = new string((text ?? "").Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 68) return false;
        var k = Convert.FromHexString(hex[..64]);
        var sum = InternetChecksum.Compute(k);
        var given = hex[64..].ToUpperInvariant();
        if (given != ChecksumText(sum) && given != sum.ToString("X4")) return false;
        key = k;
        return true;
    }
}
