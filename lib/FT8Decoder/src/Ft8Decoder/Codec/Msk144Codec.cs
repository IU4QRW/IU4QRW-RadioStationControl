using System.Text;

namespace Ft8Decoder.Codec;

/// <summary>CRC a 13 bit di MSK144 (boost::augmented_crc&lt;13,0x15D7&gt;, lib/crc13.cpp).</summary>
public static class Crc13
{
    private const uint Poly = 0x15D7;

    /// <summary>CRC "augmented" sui byte: i 13 bit finali del messaggio devono essere a zero.</summary>
    public static int Compute(ReadOnlySpan<byte> data)
    {
        uint reg = 0;
        foreach (var d in data)
            for (int b = 7; b >= 0; b--)
            {
                uint msb = reg & 0x1000;
                reg = ((reg << 1) | ((uint)(d >> b) & 1u)) & 0x1FFF;
                if (msb != 0) reg ^= Poly;
            }
        return (int)reg;
    }
}

/// <summary>Codice LDPC (128,90) di MSK144: encode_128_90, chkcrc13a e bpdecode128_90 di WSJT-X 3.0.2.</summary>
internal static partial class Ldpc128_90
{
    public const int N = 128, K = 90, M = N - K, Ncw = 3;
    private static readonly byte[,] Gen = BuildGen();

    private static byte[,] BuildGen()
    {
        var gen = new byte[M, K];
        for (int i = 0; i < M; i++)
            for (int j = 1; j <= 23; j++)
            {
                int istr = Convert.ToInt32(G[i][j - 1].ToString(), 16);
                int ibmax = j == 23 ? 2 : 4;
                for (int jj = 1; jj <= ibmax; jj++)
                {
                    int icol = (j - 1) * 4 + jj;
                    if (((istr >> (4 - jj)) & 1) != 0) gen[i, icol - 1] = 1;
                }
            }
        return gen;
    }

    /// <summary>CRC13 dei 77 bit di messaggio (encode_128_90: 77 bit + 3 zeri + 2 byte a zero).</summary>
    public static int Crc13Of77(ReadOnlySpan<byte> msg77)
    {
        Span<byte> bytes = stackalloc byte[12];
        bytes.Clear();
        for (int i = 0; i < 77; i++)
            if (msg77[i] != 0) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        return Crc13.Compute(bytes);
    }

    /// <summary>encode_128_90: 77 bit di messaggio -> parola di codice di 128 bit (77 + CRC13 + 38 parita').</summary>
    public static void Encode(ReadOnlySpan<byte> msg77, Span<byte> codeword)
    {
        Span<byte> message = stackalloc byte[K];
        for (int i = 0; i < 77; i++) message[i] = msg77[i];
        int ncrc13 = Crc13Of77(msg77);
        for (int i = 0; i < 13; i++) message[77 + i] = (byte)((ncrc13 >> (12 - i)) & 1);
        for (int i = 0; i < M; i++)
        {
            int nsum = 0;
            for (int j = 0; j < K; j++) nsum += message[j] * Gen[i, j];
            codeword[K + i] = (byte)(nsum % 2);
        }
        message.CopyTo(codeword);
    }

    /// <summary>chkcrc13a: 0 se i 13 bit di CRC (78..90) corrispondono ai 77 bit di messaggio.</summary>
    public static int ChkCrc13a(ReadOnlySpan<byte> decoded90)
    {
        Span<byte> bytes = stackalloc byte[12];
        bytes.Clear();
        for (int i = 0; i < 90; i++)
            if (decoded90[i] != 0) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        int ncrc13 = 0;
        for (int i = 77; i < 90; i++) ncrc13 = (ncrc13 << 1) | decoded90[i];
        bytes[9] &= 0xF8;
        bytes[10] = 0; bytes[11] = 0;
        return ncrc13 == Crc13.Compute(bytes) ? 0 : 1;
    }

    private static int Nm(int i, int j) => NmData[(j - 1) * 11 + (i - 1)];
    private static int Mn(int k, int j) => MnData[(j - 1) * 3 + (k - 1)];

    /// <summary>
    /// bpdecode128_90 (propagazione delle credenze nel dominio logaritmico, apmask nullo).
    /// Restituisce nharderror (-1 se fallisce); message77/cw/iter come in WSJT-X.
    /// </summary>
    public static int BpDecode(ReadOnlySpan<float> llr, int maxIterations, Span<byte> message77, Span<byte> cw, out int iter)
    {
        Span<float> tov = stackalloc float[Ncw * N];       // tov(k,j) -> [(j-1)*3 + k-1]
        Span<float> toc = stackalloc float[11 * M];        // toc(i,j) -> [(j-1)*11 + i-1]
        Span<float> tanhtoc = stackalloc float[11 * M];
        Span<float> zn = stackalloc float[N];
        Span<byte> decoded = stackalloc byte[K];
        tov.Clear(); toc.Clear(); tanhtoc.Clear();
        for (int j = 1; j <= M; j++)
            for (int i = 1; i <= Nrw[j - 1]; i++) toc[(j - 1) * 11 + i - 1] = llr[Nm(i, j) - 1];
        int ncnt = 0, nclast = 0;
        for (iter = 0; iter <= maxIterations; iter++)
        {
            for (int i = 1; i <= N; i++)
            {
                float s = 0f;
                for (int k = 0; k < Ncw; k++) s += tov[(i - 1) * 3 + k];
                zn[i - 1] = llr[i - 1] + s;
            }
            for (int i = 0; i < N; i++) cw[i] = zn[i] > 0f ? (byte)1 : (byte)0;
            int ncheck = 0;
            for (int i = 1; i <= M; i++)
            {
                int synd = 0;
                for (int t = 1; t <= Nrw[i - 1]; t++) synd += cw[Nm(t, i) - 1];
                if (synd % 2 != 0) ncheck++;
            }
            if (ncheck == 0)
            {
                cw[..K].CopyTo(decoded);
                if (ChkCrc13a(decoded) == 0)
                {
                    decoded[..77].CopyTo(message77);
                    int nh = 0;
                    for (int i = 0; i < N; i++) if ((2 * cw[i] - 1) * llr[i] < 0f) nh++;
                    return nh;
                }
            }
            if (iter > 0)
            {
                int nd = ncheck - nclast;
                if (nd < 0) ncnt = 0; else ncnt++;
                if (ncnt >= 3 && iter >= 5 && ncheck > 10) return -1;
            }
            nclast = ncheck;

            for (int j = 1; j <= M; j++)
                for (int i = 1; i <= Nrw[j - 1]; i++)
                {
                    int ibj = Nm(i, j);
                    float t = zn[ibj - 1];
                    for (int kk = 1; kk <= Ncw; kk++)
                        if (Mn(kk, ibj) == j) t -= tov[(ibj - 1) * 3 + kk - 1];
                    toc[(j - 1) * 11 + i - 1] = t;
                }
            for (int i = 0; i < 11 * M; i++) tanhtoc[i] = MathF.Tanh(-toc[i] / 2f);
            for (int j = 1; j <= N; j++)
                for (int i = 1; i <= Ncw; i++)
                {
                    int ichk = Mn(i, j);
                    float tmn = 1f;
                    for (int t = 1; t <= Nrw[ichk - 1]; t++)
                        if (Nm(t, ichk) != j) tmn *= tanhtoc[(ichk - 1) * 11 + t - 1];
                    tov[(j - 1) * 3 + i - 1] = 2f * Ldpc174_91Decoder.Platanh(-tmn);
                }
        }
        return -1;
    }
}

/// <summary>Codice (32,16) dei messaggi brevi MSK40: encode_msk40 e bpdecode40 di WSJT-X 3.0.2.</summary>
internal static class Ldpc32_16
{
    private const int N = 32, K = 16, M = N - K, Ncw = 3;
    private static readonly int[] Gw = [0x4428, 0x5a6b, 0x1b04, 0x2c12, 0x60c4, 0x1071, 0xbe6a, 0x36dd,
                                        0xc580, 0xad9a, 0xeca2, 0x7843, 0x332e, 0xa685, 0x5906, 0x1efe];
    private static readonly byte[] ColOrder = [4, 1, 2, 3, 0, 8, 6, 10, 13, 28, 20, 23, 17, 15, 27, 25,
                                               16, 12, 18, 19, 7, 21, 22, 11, 24, 5, 26, 14, 9, 29, 30, 31];
    // Mn(3,32) e Nm(7,16) in ordine Fortran
    private static readonly byte[] MnData = [1, 6, 13, 2, 3, 14, 4, 8, 15, 5, 11, 12, 7, 10, 16, 6, 9, 15, 1, 11, 16, 2, 4, 5,
        3, 7, 9, 8, 10, 12, 8, 13, 14, 1, 4, 12, 2, 6, 10, 3, 11, 15, 5, 9, 14, 7, 13, 15, 12, 14, 16, 1, 2, 8,
        3, 5, 6, 4, 9, 11, 1, 7, 14, 5, 10, 13, 3, 4, 16, 2, 15, 16, 6, 7, 12, 7, 8, 11, 1, 9, 10, 2, 11, 13,
        3, 12, 13, 4, 6, 14, 1, 5, 15, 8, 9, 16];
    private static readonly byte[] NmData = [1, 7, 12, 18, 21, 27, 31, 2, 8, 13, 18, 24, 28, 0, 2, 9, 14, 19, 23, 29, 0,
        3, 8, 12, 20, 23, 30, 0, 4, 8, 15, 19, 22, 31, 0, 1, 6, 13, 19, 25, 30, 0, 5, 9, 16, 21, 25, 26, 0,
        3, 10, 11, 18, 26, 32, 0, 6, 9, 15, 20, 27, 32, 0, 5, 10, 13, 22, 27, 0, 0, 4, 7, 14, 20, 26, 28, 0,
        4, 10, 12, 17, 25, 29, 0, 1, 11, 16, 22, 28, 29, 0, 2, 11, 15, 17, 21, 30, 0, 3, 6, 14, 16, 24, 31, 0,
        5, 7, 17, 23, 24, 32, 0];
    private static readonly byte[] Nrw = [7, 6, 6, 6, 6, 6, 6, 6, 6, 5, 6, 6, 6, 6, 6, 6];

    private static int Nm(int i, int j) => NmData[(j - 1) * 7 + (i - 1)];
    private static int Mn(int k, int j) => MnData[(j - 1) * 3 + (k - 1)];

    /// <summary>encode_msk40: 16 bit -> 32 bit (parita' + messaggio, colonne riordinate).</summary>
    public static void Encode(ReadOnlySpan<byte> message, Span<byte> codeword)
    {
        Span<byte> itmp = stackalloc byte[N];
        for (int i = 0; i < 16; i++)
        {
            int nsum = 0;
            for (int j = 1; j <= 16; j++) if (((Gw[i] >> (16 - j)) & 1) != 0) nsum += message[j - 1];
            itmp[i] = (byte)(nsum % 2);
        }
        for (int i = 0; i < 16; i++) itmp[16 + i] = message[i];
        for (int i = 0; i < N; i++) codeword[ColOrder[i]] = itmp[i];
    }

    /// <summary>bpdecode40: restituisce il numero di iterazioni (-1 se fallisce) e i 16 bit decodificati.</summary>
    public static int BpDecode(ReadOnlySpan<float> llr, int maxIterations, Span<byte> decoded)
    {
        Span<float> tov = stackalloc float[3 * N];
        Span<float> toc = stackalloc float[7 * M];
        Span<float> tanhtoc = stackalloc float[7 * M];
        Span<float> zn = stackalloc float[N];
        Span<byte> cw = stackalloc byte[N];
        tov.Clear(); toc.Clear(); tanhtoc.Clear();
        for (int j = 1; j <= M; j++)
            for (int i = 1; i <= Nrw[j - 1]; i++) toc[(j - 1) * 7 + i - 1] = llr[Nm(i, j) - 1];
        for (int iter = 0; iter <= maxIterations; iter++)
        {
            for (int i = 1; i <= N; i++)
            {
                float s = 0f;
                for (int k = 0; k < Ncw; k++) s += tov[(i - 1) * 3 + k];
                zn[i - 1] = llr[i - 1] + s;
            }
            for (int i = 0; i < N; i++) cw[i] = zn[i] > 0f ? (byte)1 : (byte)0;
            int ncheck = 0;
            for (int i = 1; i <= M; i++)
            {
                int synd = 0;
                for (int t = 1; t <= Nrw[i - 1]; t++) synd += cw[Nm(t, i) - 1];
                if (synd % 2 != 0) ncheck++;
            }
            if (ncheck == 0)
            {
                for (int k = 0; k < K; k++) decoded[k] = cw[ColOrder[M + k]];
                return iter;
            }
            for (int j = 1; j <= M; j++)
                for (int i = 1; i <= Nrw[j - 1]; i++)
                {
                    int ibj = Nm(i, j);
                    float t = zn[ibj - 1];
                    for (int kk = 1; kk <= Ncw; kk++)
                        if (Mn(kk, ibj) == j) t -= tov[(ibj - 1) * 3 + kk - 1];
                    toc[(j - 1) * 7 + i - 1] = t;
                }
            for (int i = 0; i < 7 * M; i++) tanhtoc[i] = MathF.Tanh(-toc[i] / 2f);
            for (int j = 1; j <= N; j++)
                for (int i = 1; i <= Ncw; i++)
                {
                    int ichk = Mn(i, j);
                    float tmn = 1f;
                    for (int t = 1; t <= Nrw[ichk - 1]; t++)
                        if (Nm(t, ichk) != j) tmn *= tanhtoc[(ichk - 1) * 7 + t - 1];
                    tov[(j - 1) * 3 + i - 1] = 2f * Ldpc174_91Decoder.Platanh(-tmn);
                }
        }
        return -1;
    }
}

/// <summary>
/// Generatori MSK144 di WSJT-X 3.0.2: genmsk_128_90 (messaggi a 77 bit, 144 bit di canale) e
/// genmsk40 (messaggi brevi "&lt;CALL1 CALL2&gt; RPT", 40 bit). I toni sono 0/1 (1000/2000 Hz in TX).
/// </summary>
public static class Msk144Codec
{
    private static readonly byte[] S8 = [0, 1, 1, 1, 0, 0, 1, 0];
    private static readonly byte[] S8r = [1, 0, 1, 1, 0, 0, 0, 1];
    internal static readonly string[] Rpt = ["-03 ", "+00 ", "+03 ", "+06 ", "+10 ", "+13 ", "+16 ",
        "R-03", "R+00", "R+03", "R+06", "R+10", "R+13", "R+16", "RRR ", "73  "];

    /// <summary>hash.f90: nhash dei 37 caratteri di <paramref name="msg37"/> (spazi compresi), 15 bit.</summary>
    internal static int Hash37(string msg37)
    {
        var b = Encoding.Latin1.GetBytes(F.Fix(msg37, 37));
        return (int)(WsprCodec.NhashRaw(b) & 32767);
    }

    /// <summary>
    /// genmsk_128_90: <paramref name="itone"/> (144) riceve i toni 0/1; per un messaggio breve MSK40
    /// itone[40] = -40 (40 simboli). <paramref name="packer"/> e' lo stato di packjt77 (pack77/unpack77).
    /// ichk = 1: solo msgsent. Messaggi '@' (toni fissi) non gestiti: itype = -1.
    /// </summary>
    public static string Gen(MessagePacker77 packer, string msg0, int ichk, Span<int> itone, out int itype)
    {
        string msgsent = new(' ', 37);
        itype = 1;
        string message = F.Fix(msg0, 37);
        if (F.Ch(message, 1) == '@') { itype = -1; return "*** bad message ***"; }
        int nul = message.IndexOf('\0');
        if (nul >= 0) message = F.Fix(message[..nul], 37);
        for (int i = 1; i <= 37; i++)                     // come in WSJT-X: sposta di i a ogni giro
        {
            if (F.Ch(message, 1) != ' ') break;
            message = F.Fix(i + 1 <= 37 ? message[i..] : "", 37);
        }

        if (F.Ch(message, 1) == '<')
        {
            int i2 = F.Index(message, ">");
            int i1 = 0;
            if (i2 > 0) i1 = F.Index(F.Sub(message, 1, i2), " ");
            if (i1 > 0)
            {
                msgsent = Gen40(ref message, ichk, itone, out itype);
                if (itype >= 0) itone[40] = -40;
                return msgsent;
            }
        }

        int i3 = -1, n3 = -1;
        string c77 = packer.Pack77(message, ref i3, ref n3);
        msgsent = F.Fix(packer.Unpack77(c77, 0, out _), 37);
        if (ichk == 1) return msgsent;
        if (c77.Length < 77 || c77.AsSpan(0, 77).IndexOfAnyExcept('0', '1') >= 0)
        {
            // pack77 non ha prodotto 77 bit: genmsk_128_90 si fermerebbe con un errore di lettura Fortran
            itype = -1;
            return msgsent;
        }

        Span<byte> msgbits = stackalloc byte[77];
        for (int i = 0; i < 77; i++) msgbits[i] = (byte)(c77[i] == '1' ? 1 : 0);
        Span<byte> codeword = stackalloc byte[128];
        Ldpc128_90.Encode(msgbits, codeword);
        Span<int> bs = stackalloc int[144];
        for (int i = 0; i < 8; i++) { bs[i] = S8[i]; bs[56 + i] = S8[i]; }
        for (int i = 0; i < 48; i++) bs[8 + i] = codeword[i];
        for (int i = 0; i < 80; i++) bs[64 + i] = codeword[48 + i];
        for (int i = 0; i < 144; i++) bs[i] = 2 * bs[i] - 1;
        itone[..144].Clear();
        for (int i = 1; i <= 72; i++)
        {
            itone[2 * i - 2] = (bs[2 * i - 1] * bs[2 * i - 2] + 1) / 2;
            itone[2 * i - 1] = -(bs[2 * i - 1] * bs[(2 * i) % 144] - 1) / 2;
        }
        for (int i = 0; i < 144; i++) itone[i] = -itone[i] + 1;
        return msgsent;
    }

    /// <summary>genmsk40 (modifica <paramref name="msg"/> con fmtmsg, come in WSJT-X).</summary>
    private static string Gen40(ref string msg, int ichk, Span<int> itone, out int itype)
    {
        itype = -1;
        string msgsent = F.Fix("*** bad message ***", 37);
        itone[..144].Clear();
        int i1 = F.Index(msg, ">");
        if (i1 < 9) return msgsent;
        msg = Jt65Message.FmtMsg(F.Fix(msg, 37));
        string crpt = F.Sub(msg, i1 + 2, i1 + 5);
        int irpt = Array.IndexOf(Rpt, crpt);
        if (irpt < 0) return msgsent;
        int ig;
        if (ichk < 10000)
        {
            int ihash = Hash37(F.Sub(msg, 2, i1 - 1)) & 4095;
            ig = 16 * ihash + irpt;
        }
        else ig = ichk - 10000;
        Span<byte> message = stackalloc byte[16];
        for (int i = 1; i <= 16; i++) message[i - 1] = (byte)((ig >> (i - 1)) & 1);
        Span<byte> codeword = stackalloc byte[32];
        Ldpc32_16.Encode(message, codeword);
        Span<int> bs = stackalloc int[40];
        for (int i = 0; i < 8; i++) bs[i] = 2 * S8r[i] - 1;
        for (int i = 0; i < 32; i++) bs[8 + i] = 2 * codeword[i] - 1;
        for (int i = 1; i <= 20; i++)
        {
            itone[2 * i - 2] = (bs[2 * i - 1] * bs[2 * i - 2] + 1) / 2;
            itone[2 * i - 1] = -(bs[2 * i - 1] * bs[(2 * i) % 40] - 1) / 2;
        }
        for (int i = 0; i < 144; i++) itone[i] = -itone[i] + 1;
        itype = 7;
        return msg;
    }
}
