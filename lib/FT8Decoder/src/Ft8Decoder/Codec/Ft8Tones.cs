namespace Ft8Decoder.Codec;

/// <summary>Toni FT8 e piccole utilita' (genft8.f90, stdcall da q65_set_list.f90).</summary>
public static class Ft8Tones
{
    public const int NN = 79, ND = 58;
    internal static readonly int[] Icos7 = [3, 1, 4, 0, 6, 5, 2];
    internal static readonly int[] GrayMap = [0, 1, 3, 2, 5, 6, 4, 7];

    /// <summary>get_ft8_tones_from_77bits: 79 toni (0..7) da 77 bit di messaggio.</summary>
    public static void FromMessageBits(ReadOnlySpan<byte> message77, Span<int> itone)
    {
        Span<byte> cw = stackalloc byte[Ldpc174_91.N];
        Ldpc174_91.Encode(message77[..77], cw);
        for (int i = 0; i < 7; i++)
        {
            itone[i] = Icos7[i];
            itone[36 + i] = Icos7[i];
            itone[NN - 7 + i] = Icos7[i];
        }
        int k = 7;   // 1-based
        for (int j = 1; j <= ND; j++)
        {
            int i = 3 * j - 2;
            k++;
            if (j == 30) k += 7;
            int indx = cw[i - 1] * 4 + cw[i] * 2 + cw[i + 1];
            itone[k - 1] = GrayMap[indx];
        }
    }

    /// <summary>stdcall(callsign, std): nominativo "standard" (prefisso, cifra dell'area, suffisso fino a 3 lettere).</summary>
    public static bool IsStandardCall(string callsign12)
    {
        string c = F.Fix(callsign12, 12);
        static bool Dig(char ch) => ch >= '0' && ch <= '9';
        static bool Let(char ch) => ch >= 'A' && ch <= 'Z';
        int n = F.LenTrim(c);
        int i;
        for (i = n; i >= 2; i--) if (Dig(c[i - 1])) break;
        int iarea = i;
        int npdig = 0, nplet = 0;
        for (i = 1; i <= iarea - 1; i++)
        {
            if (Dig(c[i - 1])) npdig++;
            if (Let(c[i - 1])) nplet++;
        }
        int nslet = 0;
        for (i = iarea + 1; i <= n; i++) if (Let(c[i - 1])) nslet++;
        return !(iarea < 2 || iarea > 3 || nplet == 0 || npdig >= iarea - 1 || nslet > 3);
    }
}
