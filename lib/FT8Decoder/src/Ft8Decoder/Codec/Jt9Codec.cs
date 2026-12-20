using System.Numerics;

namespace Ft8Decoder.Codec;

/// <summary>
/// Codifica JT9 di WSJT-X 3.0.2: messaggi da 72 bit di packjt (come JT65), codice convoluzionale
/// K = 32 r = 1/2 (encode232, polinomi di Layland-Lushbaugh), interleaving a inversione di bit
/// (interleave9), simboli da 3 bit con codice Gray, 16 simboli di sincronismo: 85 toni (0 = sync,
/// 1..8 dati). Decodifica con il Fano sequenziale di fano232/jt9fano.
/// </summary>
public static class Jt9Codec
{
    /// <summary>isync di jt9sync.f90: 1 = simbolo di sincronismo (85 simboli).</summary>
    public static ReadOnlySpan<byte> ISync =>
    [
        1,1,0,0,1,0,0,0,0,1,0,0,0,0,0,1,0,0,0,0,
        0,0,1,0,0,0,0,0,0,0,0,0,1,0,1,0,0,0,0,0,
        0,0,0,0,0,0,0,0,0,0,1,1,0,0,1,0,0,0,0,1,
        0,0,0,0,0,1,0,0,0,0,0,0,1,0,0,0,0,0,0,0,
        0,0,1,0,1,
    ];

    /// <summary>ii2 di jt9sync.f90: mezzi simboli di sincronismo (1-based).</summary>
    public static ReadOnlySpan<byte> II2 => [1, 3, 9, 19, 31, 45, 65, 69, 101, 103, 109, 119, 131, 145, 165, 169];

    /// <summary>ii di jt9sync.f90: simboli di sincronismo (1-based).</summary>
    public static ReadOnlySpan<byte> II => [1, 2, 5, 10, 16, 23, 33, 35, 51, 52, 55, 60, 66, 73, 83, 85];

    private const uint Poly1 = 0xf2d05351, Poly2 = 0xe4613c47;

    private static int Parity(uint x) => BitOperations.PopCount(x) & 1;

    // j0 di interleave9: i = 0..255 con i bit invertiti, tenuti se <= 205
    private static readonly int[] J0 = BuildJ0();

    private static int[] BuildJ0()
    {
        var j0 = new int[206];
        int k = 0;
        for (int i = 0; i < 256; i++)
        {
            int n = 0;
            for (int b = 0; b < 8; b++) n = 2 * n + ((i >> b) & 1);
            if (n <= 205) j0[k++] = n;
        }
        return j0;
    }

    /// <summary>interleave9(ia, ndir, ib) su 206 valori.</summary>
    public static void Interleave9(ReadOnlySpan<sbyte> ia, int ndir, Span<sbyte> ib)
    {
        if (ndir > 0) for (int i = 0; i < 206; i++) ib[J0[i]] = ia[i];
        else for (int i = 0; i < 206; i++) ib[i] = ia[J0[i]];
    }

    /// <summary>entail: 12 parole da 6 bit -> 9 byte (+ 4 byte di coda a zero).</summary>
    public static void Entail(ReadOnlySpan<int> dgen, Span<byte> data0)
    {
        int i4 = 0, k = 0, m = 0;
        for (int i = 0; i < 12; i++)
        {
            int n = dgen[i];
            for (int j = 1; j <= 6; j++)
            {
                k++;
                i4 = (i4 + i4 + ((n >> (6 - j)) & 1)) & 255;
                if (k == 8) { data0[m++] = (byte)i4; k = 0; }
            }
        }
        for (m = 9; m < 13; m++) data0[m] = 0;
    }

    /// <summary>encode232(dat, nsym, symbol): nsym bit codificati (r = 1/2) da dat (8 bit per byte).</summary>
    public static void Encode232(ReadOnlySpan<byte> dat, int nsym, Span<sbyte> symbol)
    {
        uint nstate = 0;
        int k = 0;
        for (int j = 0; ; j++)
            for (int i = 7; i >= 0; i--)
            {
                nstate = (nstate << 1) | (uint)((dat[j] >> i) & 1);
                symbol[k++] = (sbyte)Parity(nstate & Poly1);
                symbol[k++] = (sbyte)Parity(nstate & Poly2);
                if (k >= nsym) return;
            }
    }

    /// <summary>
    /// gen9 (senza messaggi "@freq"): itone[85] (0 = sync, 1..8 dati), messaggio come verra' ricevuto
    /// (unpackmsg del messaggio impacchettato, senza chkmsg/fmtmsg) e itype di packmsg.
    /// </summary>
    public static void Gen9(string msg0, Span<int> itone, out string msgsent, out int itype, Span<int> dgenOut = default)
    {
        string message = F.Fix(msg0, 22);
        int z = message.IndexOf('\0');
        if (z >= 0) message = F.Fix(message[..z], 22);
        for (int i = 1; i <= 22; i++)                   // "Strip leading blanks" (come in WSJT-X)
        {
            if (message[0] != ' ') break;
            message = F.Fix(F.Sub(message, i + 1, 22), 22);
        }
        Span<int> dgen = stackalloc int[12];
        Jt65Message.PackMsg(message, dgen, out itype);
        msgsent = Jt65Message.UnpackMsg(dgen);
        if (dgenOut.Length >= 12) dgen.CopyTo(dgenOut);
        Span<byte> bytes = stackalloc byte[13];
        Entail(dgen, bytes);
        Span<sbyte> enc = stackalloc sbyte[207];
        Encode232(bytes, 206, enc);
        enc[206] = 0;
        Span<sbyte> scr = stackalloc sbyte[207];
        Interleave9(enc, 1, scr);
        scr[206] = 0;
        int j = 0, k = 0;
        for (int i = 0; i < 85; i++)
        {
            if (ISync[i] == 1) { itone[i] = 0; continue; }
            int n = ((byte)scr[k] << 2) | ((byte)scr[k + 1] << 1) | (byte)scr[k + 2];
            k += 3;
            itone[i] = Jt65Codec.IGray(n, 1) + 1;
            j++;
        }
    }

    // ------------------------------------------------------------------ Fano (jt9fano + fano232)

    private static readonly float[] Xx0 =
    [
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        0.988f, 1.000f, 0.991f, 0.993f, 1.000f, 0.995f, 1.000f, 0.991f,
        1.000f, 0.991f, 0.992f, 0.991f, 0.990f, 0.990f, 0.992f, 0.996f,
        0.990f, 0.994f, 0.993f, 0.991f, 0.992f, 0.989f, 0.991f, 0.987f,
        0.985f, 0.989f, 0.984f, 0.983f, 0.979f, 0.977f, 0.971f, 0.975f,
        0.974f, 0.970f, 0.970f, 0.970f, 0.967f, 0.962f, 0.960f, 0.957f,
        0.956f, 0.953f, 0.942f, 0.946f, 0.937f, 0.933f, 0.929f, 0.920f,
        0.917f, 0.911f, 0.903f, 0.895f, 0.884f, 0.877f, 0.869f, 0.858f,
        0.846f, 0.834f, 0.821f, 0.806f, 0.790f, 0.775f, 0.755f, 0.737f,
        0.713f, 0.691f, 0.667f, 0.640f, 0.612f, 0.581f, 0.548f, 0.510f,
        0.472f, 0.425f, 0.378f, 0.328f, 0.274f, 0.212f, 0.146f, 0.075f,
        0.000f, -0.079f, -0.163f, -0.249f, -0.338f, -0.425f, -0.514f, -0.606f,
        -0.706f, -0.796f, -0.895f, -0.987f, -1.084f, -1.181f, -1.280f, -1.376f,
        -1.473f, -1.587f, -1.678f, -1.790f, -1.882f, -1.992f, -2.096f, -2.201f,
        -2.301f, -2.411f, -2.531f, -2.608f, -2.690f, -2.829f, -2.939f, -3.058f,
        -3.164f, -3.212f, -3.377f, -3.463f, -3.550f, -3.768f, -3.677f, -3.975f,
        -4.062f, -4.098f, -4.186f, -4.261f, -4.472f, -4.621f, -4.623f, -4.608f,
        -4.822f, -4.870f, -4.652f, -4.954f, -5.108f, -5.377f, -5.544f, -5.995f,
        -5.632f, -5.826f, -6.304f, -6.002f, -6.559f, -6.369f, -6.658f, -7.016f,
        -6.184f, -7.332f, -6.534f, -6.152f, -6.113f, -6.288f, -6.426f, -6.313f,
        -9.966f, -6.371f, -9.966f, -7.055f, -9.966f, -6.629f, -6.313f, -9.966f,
        -5.858f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
    ];

    // mettab(-128:127, 0:1) di jt9fano, indice [s + 128 + 256*bit]
    private static readonly int[] MetTab = BuildMetTab();
    private const int NDelta = 170;   // nint(3.4*50)

    private static int[] BuildMetTab()
    {
        var mt = new int[512];
        const float bias = 0.5f, scale = 50f, slope = 2f;
        const int ib = 160;
        for (int i = 0; i <= 255; i++)
        {
            mt[i] = F.NInt(scale * (Xx0[i] - bias));
            if (i > ib) mt[i] = (int)(mt[ib] - slope * (i - ib));
            if (i >= 1) mt[256 + 256 - i] = mt[i];   // mettab(128-i,1) = mettab(i-128,0)
        }
        mt[256] = mt[257];                            // mettab(-128,1) = mettab(-127,1)
        return mt;
    }

    /// <summary>
    /// jt9fano: decodifica di Fano dei 207 simboli soft (il bit 207 non si usa), limite di cicli per
    /// bit <paramref name="limit"/>. Restituisce il messaggio (22 caratteri, vuoto se non decodificato).
    /// </summary>
    public static string Jt9Fano(ReadOnlySpan<sbyte> soft, int limit, out int nlim)
    {
        const int nbits = 72 + 31;
        Span<byte> dat = stackalloc byte[13];
        int ncycles = Fano232(soft, nbits, limit, dat, out _);
        nlim = ncycles / nbits;
        string msg = new(' ', 22);
        if (ncycles < nbits * limit)
        {
            Span<int> w = stackalloc int[12];
            int bit = 0;
            for (int i = 0; i < 12; i++)
            {
                int n = 0;
                for (int j = 0; j < 6; j++, bit++) n = (n << 1) | ((dat[bit >> 3] >> (7 - (bit & 7))) & 1);
                w[i] = n;
            }
            msg = Jt65Message.UnpackMsg(w);
            if (msg.Contains("000AAA ", StringComparison.Ordinal)) msg = new string(' ', 22);
        }
        return msg;
    }

    /// <summary>fano232: restituisce ncycles; dat riceve (nbits+7)/8 byte.</summary>
    internal static int Fano232(ReadOnlySpan<sbyte> symbol, int nbits, int maxcycles, Span<byte> dat, out int metric, int[]? mettab = null, int ndelta = NDelta)
    {
        const int MaxBits = 103;
        Span<uint> nstate = stackalloc uint[MaxBits + 1];
        Span<int> gamma = stackalloc int[MaxBits + 1];
        Span<int> metrics = stackalloc int[4 * (MaxBits + 1)];
        Span<int> tm = stackalloc int[2 * (MaxBits + 1)];
        Span<int> ii = stackalloc int[MaxBits + 1];
        var mt = mettab ?? MetTab;
        int ntail = nbits - 31;
        for (int p = 0; p < nbits; p++)
        {
            int a = symbol[2 * p] + 128, b = symbol[2 * p + 1] + 128;
            metrics[4 * p] = mt[a] + mt[b];
            metrics[4 * p + 1] = mt[a] + mt[256 + b];
            metrics[4 * p + 2] = mt[256 + a] + mt[b];
            metrics[4 * p + 3] = mt[256 + a] + mt[256 + b];
        }
        int np = 0;
        nstate[0] = 0;
        int lsym = (Parity(nstate[0] & Poly1) << 1) | Parity(nstate[0] & Poly2);
        int m0 = metrics[lsym], m1 = metrics[3 ^ lsym];
        if (m0 > m1) { tm[0] = m0; tm[1] = m1; }
        else { tm[0] = m1; tm[1] = m0; nstate[0] += 1; }
        ii[0] = 0;
        gamma[0] = 0;
        int nt = 0;
        long total = (long)nbits * maxcycles;
        long i;
        for (i = 1; i <= total; i++)
        {
            int ngamma = gamma[np] + tm[2 * np + ii[np]];
            if (ngamma >= nt)
            {
                if (gamma[np] < nt + ndelta) nt += ndelta * ((ngamma - nt) / ndelta);
                gamma[np + 1] = ngamma;
                nstate[np + 1] = nstate[np] << 1;
                np++;
                if (np == nbits) goto Done;
                lsym = (Parity(nstate[np] & Poly1) << 1) | Parity(nstate[np] & Poly2);
                if (np >= ntail) tm[2 * np] = metrics[4 * np + lsym];
                else
                {
                    m0 = metrics[4 * np + lsym];
                    m1 = metrics[4 * np + (3 ^ lsym)];
                    if (m0 > m1) { tm[2 * np] = m0; tm[2 * np + 1] = m1; }
                    else { tm[2 * np] = m1; tm[2 * np + 1] = m0; nstate[np] += 1; }
                }
                ii[np] = 0;
            }
            else
            {
                while (true)
                {
                    bool noback = np == 0 || gamma[np - 1] < nt;
                    if (noback)
                    {
                        nt -= ndelta;
                        if (ii[np] != 0) { ii[np] = 0; nstate[np] ^= 1; }
                        break;
                    }
                    np--;
                    if (np < ntail && ii[np] != 1)
                    {
                        ii[np]++;
                        nstate[np] ^= 1;
                        break;
                    }
                }
            }
        }
        i = total;
    Done:
        metric = gamma[np];
        int nbytes = (nbits + 7) / 8;
        np = 7;
        for (int j = 0; j < nbytes - 1; j++)
        {
            dat[j] = (byte)nstate[np];
            np += 8;
        }
        dat[nbytes - 1] = 0;
        return (int)(i + 1);
    }
}
