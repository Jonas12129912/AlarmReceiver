namespace AlarmReceiver.Modules.Vds2465.Protocol;

/// <summary>Internet-Prüfsumme nach RFC 1071 (VdS 2465-S2 6.3.4, VdS 2465-2 5.3.7 und 9.3).</summary>
public static class InternetChecksum
{
    /// <param name="data">Daten, über die die Prüfsumme gebildet wird.</param>
    /// <param name="skipOffset">Offset eines 2-Byte-Prüfsummenfeldes, das als 0000H gilt (−1 = keines).</param>
    public static ushort Compute(ReadOnlySpan<byte> data, int skipOffset = -1)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i += 2)
        {
            if (i == skipOffset) continue;
            uint word = (uint)data[i] << 8;
            if (i + 1 < data.Length) word |= data[i + 1];
            sum += word;
        }
        while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }
}
