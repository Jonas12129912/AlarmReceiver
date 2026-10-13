using AlarmReceiver.Modules.Vds2465.Protocol;

namespace AlarmReceiver.Tests;

public class ProtocolTests
{
    private static readonly byte[] Key = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");

    [Fact]
    public void Unencrypted_frame_roundtrips()
    {
        var frame = new S2Frame(0, 0x11223344, 0x55667788, Ik.Data, [0x05, 0x02, 0x11, 0x05, 0x00, 0x01, 0x22]);
        var bytes = S2Codec.Encode(frame, null);

        Assert.Equal(0, bytes[0] << 8 | bytes[1]);
        int sl = bytes[2] << 8 | bytes[3];
        Assert.Equal(bytes.Length - 4, sl);
        Assert.Equal(13 + frame.Payload.Length, sl); // unverschlüsselt ohne Füllbytes (S2 6.2.2)
        Assert.Equal(0x11, bytes[4]); // TC beginnt unverschlüsselt direkt nach dem Kopf

        var decoded = S2Codec.Decode(0, bytes.AsSpan(4), null);
        Assert.Equal(frame.Tc, decoded.Tc);
        Assert.Equal(frame.Rc, decoded.Rc);
        Assert.Equal(Ik.Data, decoded.Ik);
        Assert.Equal(frame.Payload, decoded.Payload);
    }

    [Fact]
    public void Encrypted_frame_roundtrips_and_hides_plaintext()
    {
        var frame = new S2Frame(42, 1, 2, Ik.Poll, []);
        var bytes = S2Codec.Encode(frame, Key);

        Assert.Equal(42, bytes[0] << 8 | bytes[1]);
        Assert.NotEqual(new byte[] { 0, 0, 0, 1 }, bytes[4..8]);
        var decoded = S2Codec.Decode(42, bytes.AsSpan(4), Key);
        Assert.Equal(1u, decoded.Tc);
        Assert.Equal(Ik.Poll, decoded.Ik);
    }

    [Fact]
    public void Wrong_key_is_detected_by_checksum()
    {
        var bytes = S2Codec.Encode(new S2Frame(7, 1, 2, Ik.Poll, []), Key);
        var wrong = (byte[])Key.Clone();
        wrong[0] ^= 0xFF;
        Assert.Throws<S2FrameException>(() => S2Codec.Decode(7, bytes.AsSpan(4), wrong));
    }

    [Fact]
    public void Corrupted_frame_is_rejected()
    {
        var bytes = S2Codec.Encode(new S2Frame(0, 1, 2, Ik.Data, [0x00, 0x40]), null);
        bytes[9] ^= 0x01; // RC verändert
        Assert.Throws<S2FrameException>(() => S2Codec.Decode(0, bytes.AsSpan(4), null));
    }

    [Fact]
    public void Checksum_follows_rfc1071()
    {
        // Beispiel aus RFC 1071: 00 01 f2 03 f4 f5 f6 f7 → Summe ddf2, Komplement 220d.
        // Das Prüfsummenfeld (Offset 4–5) wird ausgelassen, daher hier 6 Byte Vorspann + Testdaten.
        var data = new byte[] { 0x00, 0x01, 0xF2, 0x03, 0x00, 0x00, 0xF4, 0xF5, 0xF6, 0xF7 };
        Assert.Equal(0x220D, S2Codec.Checksum(data));
    }

    [Theory]
    [InlineData("123456", "214365")]
    [InlineData("12345", "2143F5")]
    [InlineData("000000000001", "000000000010")]
    public void Ident_number_is_packed_low_nibble_first(string ident, string hex)
    {
        Assert.Equal(hex, Convert.ToHexString(VdsRecords.EncodeIdent(ident)));
        Assert.Equal(ident, VdsRecords.DecodeIdent(Convert.FromHexString(hex)));
    }

    [Fact]
    public void Records_are_parsed_and_built()
    {
        var payload = VdsRecords.Build([
            new VdsMessage(RecordType.Message, 1, 2, 17, 0, 1, 0x22).ToRecord(RecordType.Message),
            VdsRecords.EncodeText("Einbruch Lager"),
            new VdsRecord(RecordType.IdentNumber, VdsRecords.EncodeIdent("4711")),
        ]);
        var records = VdsRecords.Parse(payload);

        Assert.Equal(3, records.Count);
        var m = VdsMessage.Parse(records[0])!;
        Assert.Equal(1, m.Device);
        Assert.Equal(2, m.Area);
        Assert.Equal(17, m.Address);
        Assert.True(m.Active);
        Assert.Equal("Einbruch Lager", VdsRecords.DecodeText(records[1].Data));
        Assert.Equal("4711", VdsRecords.DecodeIdent(records[2].Data));
    }

    [Theory]
    [InlineData(0x22, true, false)]
    [InlineData(0xA2, false, false)]
    [InlineData(0x61, true, true)]
    [InlineData(0xE1, false, true)]
    public void Message_code_bit7_means_reset(byte code, bool active, bool armState)
    {
        var m = new VdsMessage(RecordType.Message, 0, 0, 1, 0, 1, code);
        Assert.Equal(active, m.Active);
        Assert.Equal(armState, m.IsArmStateCode);
    }

    [Fact]
    public void Date_time_record_roundtrips()
    {
        var t = new DateTime(2026, 10, 3, 14, 5, 9);
        Assert.Equal(t, VdsRecords.DecodeDateTime(VdsRecords.EncodeDateTime(t).Data));
    }

    /// <summary>Unplausible Zeitstempel (Bereichsrand, Jahr%100 &gt; 99, ungültiges Datum) ergeben null statt einer Ausnahme.</summary>
    [Theory]
    [InlineData("0100010100 1E")]   // Jahr 1 – in UTC ggf. vor Jahr 1
    [InlineData("6363010100 00")]   // Jahr 9999 (99 + 99·100)
    [InlineData("1A00010100 00")]   // Jahrhundert 0
    [InlineData("6414010100 00")]   // Jahr%100 = 100
    [InlineData("1A140D0100 00")]   // Monat 13
    [InlineData("1A14")]            // zu kurz
    public void Implausible_date_time_record_is_ignored(string hex)
    {
        Assert.Null(VdsRecords.DecodeDateTime(Convert.FromHexString(hex.Replace(" ", ""))));
    }

    /// <summary>
    /// Blockstatus 24H, wie ihn eine Telenot comXline sendet: Startadresse 0, Bit 0 = ML1, Bit = 0 bedeutet ausgelöst.
    /// Beobachtet: ML5 ausgelöst → 6FH (Bit 4 = 0). Mit Startadresse 0 wörtlich genommen wurde ML5 als Linie 4 gebucht.
    /// </summary>
    [Fact]
    public void Block_status_with_start_address_0_begins_at_input_1()
    {
        var inputs = BlockStatus.Inputs(new VdsRecord(BlockStatus.Block, [0x00, 0x00, 0x00, 0x01, 0x6F])).ToList();

        Assert.Equal(Enumerable.Range(1, 8), inputs.Select(i => i.Line));
        Assert.Equal([5, 8], inputs.Where(i => i.Active).Select(i => i.Line));
    }

    [Fact]
    public void Block_status_with_explicit_start_address_is_unchanged()
    {
        var inputs = BlockStatus.Inputs(new VdsRecord(BlockStatus.Block, [0x00, 0x09, 0x00, 0x01, 0xFE])).ToList();
        Assert.Equal(9, inputs.Single(i => i.Active).Line);
    }
}
