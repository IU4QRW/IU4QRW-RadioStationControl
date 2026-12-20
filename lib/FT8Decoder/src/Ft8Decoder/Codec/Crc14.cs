namespace Ft8Decoder.Codec;

/// <summary>CRC a 14 bit di FT8/FT4 (polinomio 0x2757), come WSJT-X.</summary>
public static class Crc14
{
    private const uint Poly = 0x2757;

    /// <summary>
    /// CRC "augmented" sui byte (equivalente a boost::augmented_crc&lt;14,0x2757&gt;,
    /// lib/crc14.cpp): i 14 bit finali del messaggio devono essere a zero.
    /// </summary>
    public static int Compute(ReadOnlySpan<byte> data)
    {
        uint reg = 0;
        foreach (var d in data)
            for (int b = 7; b >= 0; b--)
            {
                uint msb = reg & 0x2000;
                reg = ((reg << 1) | ((uint)(d >> b) & 1u)) & 0x3FFF;
                if (msb != 0) reg ^= Poly;
            }
        return (int)reg;
    }

    /// <summary>Calcola il CRC14 dei 77 bit di messaggio (un bit per elemento).</summary>
    public static int FromMessageBits(ReadOnlySpan<byte> bits77)
    {
        // 77 bit + 3 zeri = 10 byte, piu' 2 byte a zero (lib/ft8/encode174_91.f90)
        Span<byte> bytes = stackalloc byte[12];
        bytes.Clear();
        for (int i = 0; i < 77; i++)
            if (bits77[i] != 0) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        return Compute(bytes);
    }

    /// <summary>
    /// Port di lib/ft8/get_crc14.f90: divisione bit a bit su <paramref name="mc"/>
    /// (len bit). Con il CRC ricevuto in coda restituisce 0 se il messaggio e' integro.
    /// </summary>
    public static int GetCrc14(ReadOnlySpan<byte> mc)
    {
        ReadOnlySpan<byte> p = [1, 1, 0, 0, 1, 1, 1, 0, 1, 0, 1, 0, 1, 1, 1];
        Span<byte> r = stackalloc byte[15];
        mc[..15].CopyTo(r);
        int len = mc.Length;
        for (int i = 0; i <= len - 15; i++)
        {
            r[14] = mc[i + 14];
            byte r0 = r[0];
            for (int j = 0; j < 15; j++) r[j] = (byte)((r[j] + r0 * p[j]) % 2);
            // cshift(r,1): rotazione a sinistra
            byte first = r[0];
            for (int j = 0; j < 14; j++) r[j] = r[j + 1];
            r[14] = first;
        }
        int ncrc = 0;
        for (int j = 0; j < 14; j++) ncrc = (ncrc << 1) | r[j];
        return ncrc;
    }

    /// <summary>Verifica il CRC di una parola di 91 bit (77 messaggio + 14 CRC).</summary>
    internal static bool Check91(ReadOnlySpan<byte> cw91)
    {
        Span<byte> m96 = stackalloc byte[96];
        m96.Clear();
        cw91[..77].CopyTo(m96);
        cw91.Slice(77, 14).CopyTo(m96[82..]);
        return GetCrc14(m96) == 0;
    }
}
