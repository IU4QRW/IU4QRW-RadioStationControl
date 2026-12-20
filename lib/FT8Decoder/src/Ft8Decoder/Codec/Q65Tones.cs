namespace Ft8Decoder.Codec;

/// <summary>
/// Toni Q65 (lib/qra/q65/genq65.f90): 77 bit -> 13 simboli a 6 bit (78 bit con lo zero finale),
/// codice QRA -> 63 simboli, piu' 22 simboli di sincronismo (tono 0) = 85 simboli; il simbolo
/// dati s e' trasmesso sul tono s+1.
/// </summary>
public static class Q65Tones
{
    public const int NN = 85, NSync = 22;

    /// <summary>Posizioni (1-based) dei simboli di sincronismo.</summary>
    public static readonly int[] Isync = [1, 9, 12, 13, 15, 22, 23, 26, 27, 33, 35, 38, 46, 50, 55, 60, 62, 66, 69, 74, 76, 85];

    /// <summary>63 simboli della parola di codice -> 85 toni (0 = sync).</summary>
    public static void FromCodeword(ReadOnlySpan<int> codeword, Span<int> itone)
    {
        int j = 0, k = 0;
        for (int i = 1; i <= NN; i++)
        {
            if (j < NSync && i == Isync[j]) { j++; itone[i - 1] = 0; }
            else itone[i - 1] = codeword[k++] + 1;
        }
    }

    /// <summary>85 toni -> 63 simboli della parola di codice (come q65_set_list).</summary>
    public static void ToCodeword(ReadOnlySpan<int> itone, Span<int> codeword)
    {
        int i0 = 0, j = 0;
        for (int k = 1; k <= NN; k++)
        {
            if (i0 < NSync && k == Isync[i0]) { i0++; continue; }
            codeword[j++] = itone[k - 1] - 1;
        }
    }

    /// <summary>13 simboli (dat4/dgen, l'ultimo con 5 bit utili * 2) -> stringa c77.</summary>
    public static string Dat4ToC77(ReadOnlySpan<int> dat4)
    {
        var sb = new System.Text.StringBuilder(77);
        for (int i = 0; i < 12; i++) sb.Append(Convert.ToString(dat4[i] & 63, 2).PadLeft(6, '0'));
        sb.Append(Convert.ToString((dat4[12] / 2) & 31, 2).PadLeft(5, '0'));
        return sb.ToString();
    }

    /// <summary>
    /// genq65(msg0, ichk=0, msgsent, itone, i3, n3). Restituisce msgsent (37 caratteri).
    /// <paramref name="dgen"/> (13), se dato, riceve i simboli d'informazione.
    /// </summary>
    internal static string GenQ65(MessagePacker77 packer, Q65Codec codec, string msg0, Span<int> itone,
        out int i3, out int n3, Span<int> dgen = default)
    {
        string msg = F.Fix(msg0, 37);
        int nul = msg.IndexOf('\0');
        if (nul >= 0) msg = F.Fix(msg[..nul], 37);
        i3 = -1; n3 = -1;
        if (msg[0] == '@')
        {
            // tono singolo: read(msg0(2:5),*) nfreq (1000 se illeggibile)
            int nfreq = int.TryParse(msg.Substring(1, 4).Trim(), out int nf) ? nf : 1000;
            itone[0] = nfreq;
            return F.Fix(nfreq.ToString().PadLeft(5) + " Hz", 37);
        }
        string c77 = packer.Pack77(msg, ref i3, ref n3);
        LastC77NotBinary = c77.Length < 77 || c77.AsSpan(0, 77).ContainsAnyExcept('0', '1');
        if (c77.Length >= 74 && TryBin(c77.AsSpan(59, 15), out int ng15) && ng15 == 32373)
            c77 = c77[..59] + "111111010010011" + c77[74..];
        string msgsent = F.Fix(packer.Unpack77(c77, 0, out _), 37);
        Span<int> d = stackalloc int[13];
        for (int i = 0; i < 12; i++) d[i] = TryBin(c77.AsSpan(6 * i, 6), out int v) ? v : 0;
        d[12] = TryBin(c77.AsSpan(72, 5), out int v5) ? v5 : 0;
        d[12] = 2 * d[12];
        if (!dgen.IsEmpty) d.CopyTo(dgen);
        Span<int> sent = stackalloc int[63];
        codec.Encode(d, sent);
        FromCodeword(sent, itone);
        return msgsent;
    }

    /// <summary>
    /// Vero se l'ultimo pack77 di <see cref="GenQ65"/> non ha prodotto 77 cifre binarie (messaggio
    /// non codificabile): genq65 di WSJT-X si fermerebbe con un errore di lettura; qui i bit non
    /// binari valgono zero.
    /// </summary>
    [ThreadStatic] internal static bool LastC77NotBinary;

    private static bool TryBin(ReadOnlySpan<char> s, out int v)
    {
        v = 0;
        foreach (char ch in s)
        {
            if (ch == '1') v = 2 * v + 1;
            else if (ch == '0' || ch == ' ') v = 2 * v;
            else return false;
        }
        return true;
    }
}
