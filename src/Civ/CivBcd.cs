namespace DualRigControl.Civ;

/// <summary>Codifiche BCD usate dal protocollo CI-V.</summary>
public static class CivBcd
{
    public static byte ToByte(int value) => (byte)(((value / 10 % 10) << 4) | (value % 10));

    public static int FromByte(byte b) => (b >> 4) * 10 + (b & 0x0F);

    /// <summary>Frequenza in Hz: BCD con il byte meno significativo per primo (5 byte).</summary>
    public static byte[] EncodeFrequency(long hz, int length = 5)
    {
        var result = new byte[length];
        for (var i = 0; i < length; i++)
        {
            result[i] = ToByte((int)(hz % 100));
            hz /= 100;
        }
        return result;
    }

    public static long DecodeFrequency(ReadOnlySpan<byte> data)
    {
        long value = 0;
        for (var i = data.Length - 1; i >= 0; i--) value = value * 100 + FromByte(data[i]);
        return value;
    }

    /// <summary>Livelli e misure 0000-0255: BCD con il byte più significativo per primo.</summary>
    public static byte[] EncodeLevel(int value) => new[] { ToByte(value / 100), ToByte(value % 100) };

    public static int DecodeBigEndian(ReadOnlySpan<byte> data)
    {
        var value = 0;
        foreach (var b in data) value = value * 100 + FromByte(b);
        return value;
    }

    /// <summary>Tono CTCSS in Hz, es. 88,5 → 00 08 85.</summary>
    public static byte[] EncodeTone(double hz)
    {
        var tenths = (int)Math.Round(hz * 10);
        return new byte[] { 0x00, ToByte(tenths / 100), ToByte(tenths % 100) };
    }

    public static double DecodeTone(ReadOnlySpan<byte> data) =>
        data.Length < 3 ? 0 : (FromByte(data[1]) * 100 + FromByte(data[2])) / 10.0;

    /// <summary>Codice DTCS: polarità, poi tre cifre.</summary>
    public static byte[] EncodeDtcs(int code, byte polarity = 0) =>
        new[] { polarity, ToByte(code / 100), ToByte(code % 100) };

    public static int DecodeDtcs(ReadOnlySpan<byte> data) =>
        data.Length < 3 ? 0 : FromByte(data[1]) * 100 + FromByte(data[2]);

    /// <summary>Offset duplex: 3 byte BCD little-endian in unità di 100 Hz.</summary>
    public static byte[] EncodeOffset(long hz) => EncodeFrequency(hz / 100, 3);

    public static long DecodeOffset(ReadOnlySpan<byte> data) => DecodeFrequency(data) * 100;

    /// <summary>RIT/∂TX: 10 Hz|1 Hz, 1 kHz|100 Hz, segno (00 +, 01 -).</summary>
    public static byte[] EncodeRit(int hz)
    {
        var abs = Math.Min(Math.Abs(hz), 9999);
        return new[] { ToByte(abs % 100), ToByte(abs / 100), (byte)(hz < 0 ? 1 : 0) };
    }

    public static int DecodeRit(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3) return 0;
        var value = FromByte(data[0]) + FromByte(data[1]) * 100;
        return data[2] == 1 ? -value : value;
    }

    /// <summary>Livello di riferimento dello scope in dB (-20…+20, passi di 0,5).</summary>
    public static byte[] EncodeReference(double db)
    {
        var hundredths = (int)Math.Round(Math.Abs(db) * 100);
        return new[] { ToByte(hundredths / 100), ToByte(hundredths % 100), (byte)(db < 0 ? 1 : 0) };
    }

    public static double DecodeReference(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3) return 0;
        var value = (FromByte(data[0]) * 100 + FromByte(data[1])) / 100.0;
        return data[2] == 1 ? -value : value;
    }

    public static string Hex(ReadOnlySpan<byte> data)
    {
        var parts = new string[data.Length];
        for (var i = 0; i < data.Length; i++) parts[i] = data[i].ToString("X2");
        return string.Join(' ', parts);
    }
}
