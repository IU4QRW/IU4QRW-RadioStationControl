namespace Ft8Decoder.Codec;

/// <summary>Codice LDPC(174,91) di FT8: codifica (lib/ft8/encode174_91*.f90).</summary>
public static partial class Ldpc174_91
{
    public const int N = 174, K = 91, M = N - K;

    /// <summary>gen[i, j]: riga di parita' i (0..82), colonna j (0..90).</summary>
    internal static byte[,] Gen => GenLazy.Value;
    private static readonly Lazy<byte[,]> GenLazy = new(BuildGenerator);

    private static byte[,] BuildGenerator()
    {
        var g = new byte[M, K];
        for (int i = 0; i < M; i++)
            for (int j = 0; j < 23; j++)
            {
                int nib = Convert.ToInt32(GeneratorHex[i][j].ToString(), 16);
                int ibmax = j == 22 ? 3 : 4;
                for (int jj = 1; jj <= ibmax; jj++)
                    if ((nib & (1 << (4 - jj))) != 0) g[i, j * 4 + jj - 1] = 1;
            }
        return g;
    }

    /// <summary>Codifica 91 bit (messaggio + CRC gia' presenti) in 174 bit.</summary>
    public static void EncodeNoCrc(ReadOnlySpan<byte> message91, Span<byte> codeword174)
    {
        for (int i = 0; i < K; i++) codeword174[i] = message91[i];
        for (int i = 0; i < M; i++)
        {
            int nsum = 0;
            for (int j = 0; j < K; j++) nsum += message91[j] * Gen[i, j];
            codeword174[K + i] = (byte)(nsum % 2);
        }
    }

    /// <summary>Aggiunge il CRC14 ai 77 bit e codifica in 174 bit.</summary>
    public static void Encode(ReadOnlySpan<byte> message77, Span<byte> codeword174)
    {
        Span<byte> msg = stackalloc byte[K];
        message77[..77].CopyTo(msg);
        int crc = Crc14.FromMessageBits(message77);
        for (int i = 0; i < 14; i++) msg[77 + i] = (byte)((crc >> (13 - i)) & 1);
        EncodeNoCrc(msg, codeword174);
    }

    // Accesso alle tabelle di parita' con indici Fortran (1-based)
    internal static int Mn(int kk, int j) => MnData[(j - 1) * 3 + (kk - 1)];
    internal static int Nm(int i, int j) => NmData[(j - 1) * 7 + (i - 1)];
    internal static int NrwOf(int j) => Nrw[j - 1];
}
