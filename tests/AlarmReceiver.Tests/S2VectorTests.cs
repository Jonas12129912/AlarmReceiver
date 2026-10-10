using AlarmReceiver.Modules.Vds2465.Protocol;

namespace AlarmReceiver.Tests;

/// <summary>
/// Feste Telegrammfolge VdS 2465-S2 (Schlüsselnummer 4242, AES-128) mit eigenen Werten. Die erwarteten Bytes wurden
/// unabhängig vom <see cref="S2Codec"/> berechnet (Telegrammaufbau von Hand, AES-128-CBC mit IV = 0, Prüfsumme nach
/// RFC 1071), damit Kodierung und Dekodierung nicht nur gegen sich selbst geprüft werden.
/// Ablauf: SYNC-Request der AE → SYNC-Response der ÜE → Polling der AE → Datentelegramm der ÜE → Polling der AE.
/// </summary>
public class S2VectorTests
{
    private static readonly byte[] Key = Convert.FromHexString("C41E77095BA2E83D906F14D72C85FB46");

    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));

    // SYNC-Request der AE, unverschlüsselt (TC = 5A17C3E0H)
    private const string SyncRequest = "00 00 00 0E 5A 17 C3 E0 E0 05 00 00 00 00 01 01 01 01";

    // SYNC-Response der ÜE, verschlüsselt (SL = 48, Füllbytes 3CH)
    private const string SyncResponse =
        "10 92 00 30 9B 8D 53 CB EC F5 DA 00 8A 58 43 99" +
        "00 E3 6F D4 00 BB 6A 83 9E 35 34 DB 4C 81 30 A6" +
        "CC C6 22 E1 54 17 30 1F B6 69 3D 8D DC 32 5A D2" +
        "40 13 E0 5A";

    // erstes Polling der AE (SL = 64, Füllbytes 00H)
    private const string FirstPoll =
        "10 92 00 40 BF 2B F6 95 F3 0F F3 A4 9B 4C 91 C6" +
        "DC 8A 21 CC 5D 59 D7 3D 03 15 6A 61 07 15 7B 70" +
        "F6 25 51 56 AA 00 DE BB F3 6C 9C 37 D9 1B 5B A2" +
        "29 27 4B D3 A8 FF 66 B2 A8 87 F7 0A BB D3 4C B1" +
        "D1 10 EA 77";

    // Datentelegramm der ÜE mit Identnummer 471108 (SL = 48, Füllbytes C3H)
    private const string IdentData =
        "10 92 00 30 9B C7 4D 05 FD 45 C0 E6 9F D4 0D 66" +
        "F2 34 10 58 19 4A 5C FC D4 D9 36 0C AE E6 5C 4C" +
        "7B 65 87 5C F4 C4 F9 AD 42 00 D5 B9 02 5A 90 CB" +
        "0C E0 F8 75";

    // zweites Polling der AE
    private const string SecondPoll =
        "10 92 00 40 33 FC 40 6E 4B 8B C4 5C EC 67 93 95" +
        "4D 0E B9 A6 CE 79 68 BD AE C0 27 F3 87 5F 03 89" +
        "E0 48 B1 AE 3E FE D0 5F AE 5D 4C F2 E9 23 0F 49" +
        "B5 DE B7 B7 E5 1E 79 C1 95 CA 1E 1F 5E E0 B4 BA" +
        "DA BA 0B 19";

    [Fact]
    public void Sync_request_encodes_exactly()
    {
        var bytes = S2Codec.Encode(new S2Frame(0, 0x5A17C3E0, 0, Ik.SyncRequest, [0x01]), null);
        Assert.Equal(Hex(SyncRequest), bytes);
    }

    [Fact]
    public void Sync_response_decrypts()
    {
        var f = Decode(SyncResponse);
        Assert.Equal(4242, f.KeyNumber);
        Assert.Equal(0x0B4D2E91u, f.Tc);
        Assert.Equal(0x5A17C3E1u, f.Rc);
        Assert.Equal(Ik.SyncResponse, f.Ik);
        Assert.Equal(new byte[] { 0x01 }, f.Payload);
    }

    [Fact]
    public void Poll_encrypts_exactly()
    {
        var frame = new S2Frame(4242, 0x5A17C3E1, 0x0B4D2E92, Ik.Poll, []);
        Assert.Equal(Hex(FirstPoll), S2Codec.Encode(frame, Key, blockLength: 64, randomPadding: false));
    }

    [Fact]
    public void Second_poll_encrypts_exactly()
    {
        var frame = new S2Frame(4242, 0x5A17C3E2, 0x0B4D2E93, Ik.Poll, []);
        Assert.Equal(Hex(SecondPoll), S2Codec.Encode(frame, Key, blockLength: 64, randomPadding: false));
    }

    [Fact]
    public void Data_with_ident_decrypts()
    {
        var f = Decode(IdentData);
        Assert.Equal(0x0B4D2E92u, f.Tc);
        Assert.Equal(0x5A17C3E2u, f.Rc);
        Assert.Equal(Ik.Data, f.Ik);
        var r = Assert.Single(VdsRecords.Parse(f.Payload));
        Assert.Equal(RecordType.IdentNumber, r.Type);
        Assert.Equal("471108", VdsRecords.DecodeIdent(r.Data));
    }

    [Fact]
    public void Wrong_key_is_rejected_by_checksum()
    {
        var bytes = Hex(IdentData);
        var wrongKey = (byte[])Key.Clone();
        wrongKey[0] ^= 0x01;
        Assert.Throws<S2FrameException>(() => S2Codec.Decode(4242, bytes.AsSpan(4), wrongKey));
    }

    private static S2Frame Decode(string hex)
    {
        var bytes = Hex(hex);
        ushort key = (ushort)(bytes[0] << 8 | bytes[1]);
        int sl = bytes[2] << 8 | bytes[3];
        Assert.Equal(bytes.Length - 4, sl);
        return S2Codec.Decode(key, bytes.AsSpan(4), Key);
    }
}
