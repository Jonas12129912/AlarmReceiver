using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AlarmReceiver.Modules.Vds2465.Protocol;

/// <summary>Informationskennung (IK) eines VdS 2465-S2 Telegramms.</summary>
public enum Ik : byte
{
    SyncRequest = 0x01,
    SyncResponse = 0x02,
    Poll = 0x03,
    Data = 0x04,
    IkUnknown = 0x05,
    PkUnknown = 0x06,
}

/// <summary>
/// VdS 2465-S2 Telegramm (TCP/IP). Aufbau (Big Endian):
/// <code>
/// Schlüsselnr(2) | SL(2) | TC(4) | Prüfsumme(2) | RC(4) | IK(1) | PK(1) | L(1) | Nutzdaten(L) | Füllbytes
/// </code>
/// Ab TC wird bei Schlüsselnr ≠ 0 mit AES-128-CBC (IV = 0, je Telegramm neu) verschlüsselt.
/// Die Prüfsumme ist die Internet-Prüfsumme nach RFC 1071 über den Klartext ab TC.
/// </summary>
public sealed record S2Frame(ushort KeyNumber, uint Tc, uint Rc, Ik Ik, byte[] Payload, byte Pk = S2Frame.PkVds2465)
{
    public const byte PkVds2465 = 0x01;
    public const int HeaderSize = 4;
    public const int FixedSize = 13; // TC + Prüfsumme + RC + IK + PK + L
    public const int MaxBlockSize = 1024;
    public const int MaxPayload = 255;
}

public sealed class S2FrameException(string message) : Exception(message);

public static class S2Codec
{
    private static readonly byte[] ZeroIv = new byte[16];

    /// <summary>
    /// Kodiert ein Telegramm. Unverschlüsselt gilt SL = 13 + L ohne Füllbytes (S2 6.2.2).
    /// Verschlüsselt wird auf ein Vielfaches von 16 aufgefüllt; mit <paramref name="blockLength"/> lässt sich
    /// die für eine Richtung konstante Satzlänge vorgeben (S2 4.5.1), die nur bei Bedarf überschritten wird.
    /// </summary>
    public static byte[] Encode(S2Frame frame, byte[]? key, int blockLength = 0, bool randomPadding = true)
    {
        if (frame.Payload.Length > S2Frame.MaxPayload)
            throw new ArgumentException("Nutzdaten zu lang (max. 255 Byte).", nameof(frame));
        if (frame.KeyNumber != 0 && key is null)
            throw new ArgumentException("Schlüssel fehlt für verschlüsseltes Telegramm.", nameof(key));
        if (blockLength % 16 != 0)
            throw new ArgumentException("Die Satzlänge muss ein Vielfaches von 16 sein.", nameof(blockLength));

        int plainLen = S2Frame.FixedSize + frame.Payload.Length;
        int blockLen = frame.KeyNumber == 0
            ? plainLen
            : Math.Max(blockLength, (plainLen + 15) / 16 * 16);
        var block = new byte[blockLen];
        if (randomPadding && blockLen > plainLen)
            RandomNumberGenerator.Fill(block.AsSpan(plainLen));

        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(0), frame.Tc);
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(6), frame.Rc);
        block[10] = (byte)frame.Ik;
        block[11] = frame.Pk;
        block[12] = (byte)frame.Payload.Length;
        frame.Payload.CopyTo(block, 13);
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(4), Checksum(block));

        if (frame.KeyNumber != 0)
            block = Crypt(key!, block, encrypt: true);

        var result = new byte[S2Frame.HeaderSize + block.Length];
        BinaryPrimitives.WriteUInt16BigEndian(result, frame.KeyNumber);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)block.Length);
        block.CopyTo(result, S2Frame.HeaderSize);
        return result;
    }

    /// <summary>
    /// Unverschlüsseltes Telegramm mit beliebiger Schlüsselnummer im Kopf – nur für die Meldung einer
    /// unbekannten Schlüsselnummer mit K = FFFF (S2 6.3.1).
    /// </summary>
    public static byte[] EncodeUnencryptedWithKeyNumber(S2Frame frame)
    {
        var bytes = Encode(frame with { KeyNumber = 0 }, null);
        BinaryPrimitives.WriteUInt16BigEndian(bytes, frame.KeyNumber);
        return bytes;
    }

    /// <summary>Dekodiert den Block (alles nach dem 4-Byte-Kopf).</summary>
    public static S2Frame Decode(ushort keyNumber, ReadOnlySpan<byte> block, byte[]? key)
    {
        if (block.Length < S2Frame.FixedSize)
            throw new S2FrameException($"Telegramm zu kurz ({block.Length} Byte).");

        byte[] plain;
        if (keyNumber != 0)
        {
            if (key is null) throw new S2FrameException($"Kein Schlüssel für Schlüsselnummer {keyNumber}.");
            if (block.Length % 16 != 0) throw new S2FrameException("Verschlüsselte Blocklänge ist kein Vielfaches von 16.");
            plain = Crypt(key, block.ToArray(), encrypt: false);
        }
        else
        {
            plain = block.ToArray();
        }

        int len = plain[12];
        if (S2Frame.FixedSize + len > plain.Length)
            throw new S2FrameException($"Längenangabe L={len} überschreitet Telegrammlänge.");

        ushort expected = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(4));
        if (Checksum(plain) != expected && Checksum(plain.AsSpan(0, S2Frame.FixedSize + len)) != expected)
            throw new S2FrameException("Prüfsummenfehler (falscher Schlüssel oder gestörte Übertragung).");

        return new S2Frame(
            keyNumber,
            BinaryPrimitives.ReadUInt32BigEndian(plain),
            BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(6)),
            (Ik)plain[10],
            plain.AsSpan(13, len).ToArray(),
            plain[11]);
    }

    /// <summary>Liest genau ein Telegramm vom Stream. Liefert null bei sauberem Verbindungsende.</summary>
    public static async Task<(ushort KeyNumber, byte[] Block)?> ReadRawAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[S2Frame.HeaderSize];
        int read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        if (read == 0) return null;
        if (read < header.Length) throw new EndOfStreamException("Verbindung während des Telegrammkopfs beendet.");

        ushort keyNumber = BinaryPrimitives.ReadUInt16BigEndian(header);
        ushort sl = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (sl < S2Frame.FixedSize || sl > S2Frame.MaxBlockSize)
            throw new S2FrameException($"Ungültige Telegrammlänge SL={sl}.");

        var block = new byte[sl];
        await stream.ReadExactlyAsync(block, ct);
        return (keyNumber, block);
    }

    /// <summary>Internet-Prüfsumme (RFC 1071); das Prüfsummenfeld (Offset 4–5) zählt als 0.</summary>
    public static ushort Checksum(ReadOnlySpan<byte> plain)
    {
        uint sum = 0;
        for (int i = 0; i < plain.Length; i += 2)
        {
            if (i == 4) continue;
            uint word = (uint)plain[i] << 8;
            if (i + 1 < plain.Length) word |= plain[i + 1];
            sum += word;
        }
        while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    private static byte[] Crypt(byte[] key, byte[] data, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return encrypt
            ? aes.EncryptCbc(data, ZeroIv, PaddingMode.None)
            : aes.DecryptCbc(data, ZeroIv, PaddingMode.None);
    }
}
