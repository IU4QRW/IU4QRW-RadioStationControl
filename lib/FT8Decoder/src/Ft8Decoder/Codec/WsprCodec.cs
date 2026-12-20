using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Ft8Decoder.Codec;

/// <summary>
/// WSPR: codice convoluzionale K=32 r=1/2 (Layland-Lushbaugh), interleaver a inversione di bit,
/// hash dei nominativi (lookup3), decodificatore di Fano e tabella delle metriche, come in
/// lib/wsprd (fano.c, nhash.c, wsprd_utils.c, wsprsim_utils.c) e lib/genwspr.f90 di WSJT-X 3.0.2.
/// </summary>
public static class WsprCodec
{
    /// <summary>Vettore di sincronismo pseudo-casuale (bit basso di ogni tono).</summary>
    public static ReadOnlySpan<byte> Pr3 =>
    [
        1,1,0,0,0,0,0,0,1,0,0,0,1,1,1,0,0,0,1,0,
        0,1,0,1,1,1,1,0,0,0,0,0,0,0,1,0,0,1,0,1,
        0,0,0,0,0,0,1,0,1,1,0,0,1,1,0,1,0,0,0,1,
        1,0,1,0,0,0,0,1,1,0,1,0,1,0,1,0,1,0,0,1,
        0,0,1,0,1,1,0,0,0,1,1,0,1,0,1,0,0,0,1,0,
        0,0,0,0,1,0,0,1,0,0,1,1,1,0,1,1,0,0,1,1,
        0,1,0,0,0,1,1,1,0,0,0,0,0,1,0,1,0,0,1,1,
        0,0,0,0,0,0,0,1,1,0,1,0,1,1,0,0,0,1,1,0,
        0,0,
    ];

    public const uint Poly1 = 0xf2d05351, Poly2 = 0xe4613c47;

    // ================================================================ nhash

    /// <summary>
    /// nhash di nhash.c (hashlittle di Bob Jenkins, maschera a 15 bit). Con chiave vuota restituisce
    /// lo stato iniziale senza maschera, come in WSJT-X.
    /// </summary>
    public static uint NhashRaw(ReadOnlySpan<byte> k, uint initval = 146)
    {
        uint a, b, c;
        a = b = c = 0xdeadbeef + (uint)k.Length + initval;
        int len = k.Length, p = 0;
        while (len > 12)
        {
            a += U32(k, p); b += U32(k, p + 4); c += U32(k, p + 8);
            Mix(ref a, ref b, ref c);
            len -= 12; p += 12;
        }
        if (len == 0) return c;
        for (int i = 0; i < len; i++)
        {
            uint v = (uint)k[p + i] << (8 * (i & 3));
            if (i < 4) a += v; else if (i < 8) b += v; else c += v;
        }
        Final(ref a, ref b, ref c);
        return c & 32767;
    }

    /// <summary>Hash a 15 bit di un nominativo (hash.f90 / nhash con lunghezza strlen).</summary>
    public static int Hash(string call)
    {
        var b = Encoding.ASCII.GetBytes(call);
        return (int)(NhashRaw(b) & 32767);
    }

    private static uint U32(ReadOnlySpan<byte> k, int p) => (uint)(k[p] | k[p + 1] << 8 | k[p + 2] << 16 | k[p + 3] << 24);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mix(ref uint a, ref uint b, ref uint c)
    {
        a -= c; a ^= BitOperations.RotateLeft(c, 4); c += b;
        b -= a; b ^= BitOperations.RotateLeft(a, 6); a += c;
        c -= b; c ^= BitOperations.RotateLeft(b, 8); b += a;
        a -= c; a ^= BitOperations.RotateLeft(c, 16); c += b;
        b -= a; b ^= BitOperations.RotateLeft(a, 19); a += c;
        c -= b; c ^= BitOperations.RotateLeft(b, 4); b += a;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Final(ref uint a, ref uint b, ref uint c)
    {
        c ^= b; c -= BitOperations.RotateLeft(b, 14);
        a ^= c; a -= BitOperations.RotateLeft(c, 11);
        b ^= a; b -= BitOperations.RotateLeft(a, 25);
        c ^= b; c -= BitOperations.RotateLeft(b, 16);
        a ^= c; a -= BitOperations.RotateLeft(c, 4);
        b ^= a; b -= BitOperations.RotateLeft(a, 14);
        c ^= b; c -= BitOperations.RotateLeft(b, 24);
    }

    // ================================================================ codice convoluzionale

    /// <summary>Coppia di simboli (bit 1 da POLY1, bit 0 da POLY2) per lo stato dell'encoder (macro ENCODE).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int EncodeSym(uint encstate) =>
        ((BitOperations.PopCount(encstate & Poly1) & 1) << 1) | (BitOperations.PopCount(encstate & Poly2) & 1);

    /// <summary>encode() di fano.c: nbytes di dati, 16*nbytes simboli (un bit per byte).</summary>
    public static void ConvEncode(Span<byte> symbols, ReadOnlySpan<byte> data, int nbytes)
    {
        uint encstate = 0;
        int s = 0;
        for (int b = 0; b < nbytes; b++)
            for (int i = 7; i >= 0; i--)
            {
                encstate = (encstate << 1) | (uint)((data[b] >> i) & 1);
                int sym = EncodeSym(encstate);
                symbols[s++] = (byte)(sym >> 1);
                symbols[s++] = (byte)(sym & 1);
            }
    }

    // ================================================================ interleaver

    private static readonly byte[] J0 = BuildJ0();

    private static byte[] BuildJ0()
    {
        var j0 = new byte[162];
        int k = 0;
        for (int i = 0; i < 256 && k < 162; i++)
        {
            int n = (int)(ReverseByte((byte)i));
            if (n < 162) j0[k++] = (byte)n;
        }
        return j0;
    }

    private static byte ReverseByte(byte b)
    {
        int r = 0;
        for (int j = 0; j < 8; j++) if ((b & (1 << j)) != 0) r |= 1 << (7 - j);
        return (byte)r;
    }

    /// <summary>interleave() / inter_wspr(id,1).</summary>
    public static void Interleave(Span<byte> sym)
    {
        Span<byte> tmp = stackalloc byte[162];
        for (int p = 0; p < 162; p++) tmp[J0[p]] = sym[p];
        tmp.CopyTo(sym);
    }

    /// <summary>deinterleave() / inter_wspr(id,-1).</summary>
    public static void Deinterleave(Span<byte> sym)
    {
        Span<byte> tmp = stackalloc byte[162];
        for (int p = 0; p < 162; p++) tmp[p] = sym[J0[p]];
        tmp.CopyTo(sym[..162]);
    }

    // ================================================================ metriche di Fano

    /// <summary>metric_tables[2] di metric_tables.c (2-FSK con Es/No = 6 dB).</summary>
    private static ReadOnlySpan<float> MetricTable2 =>
    [
        0.9999f, 0.9998f, 0.9998f, 0.9998f, 0.9998f, 0.9998f, 0.9997f, 0.9997f, 0.9997f, 0.9997f,
        0.9997f, 0.9996f, 0.9996f, 0.9996f, 0.9995f, 0.9995f, 0.9994f, 0.9994f, 0.9994f, 0.9993f,
        0.9993f, 0.9992f, 0.9991f, 0.9991f, 0.9990f, 0.9989f, 0.9988f, 0.9988f, 0.9988f, 0.9986f,
        0.9985f, 0.9984f, 0.9983f, 0.9982f, 0.9980f, 0.9979f, 0.9977f, 0.9976f, 0.9974f, 0.9971f,
        0.9969f, 0.9968f, 0.9965f, 0.9962f, 0.9960f, 0.9957f, 0.9953f, 0.9950f, 0.9947f, 0.9941f,
        0.9937f, 0.9933f, 0.9928f, 0.9922f, 0.9917f, 0.9911f, 0.9904f, 0.9897f, 0.9890f, 0.9882f,
        0.9874f, 0.9863f, 0.9855f, 0.9843f, 0.9832f, 0.9819f, 0.9806f, 0.9792f, 0.9777f, 0.9760f,
        0.9743f, 0.9724f, 0.9704f, 0.9683f, 0.9659f, 0.9634f, 0.9609f, 0.9581f, 0.9550f, 0.9516f,
        0.9481f, 0.9446f, 0.9406f, 0.9363f, 0.9317f, 0.9270f, 0.9218f, 0.9160f, 0.9103f, 0.9038f,
        0.8972f, 0.8898f, 0.8822f, 0.8739f, 0.8647f, 0.8554f, 0.8457f, 0.8357f, 0.8231f, 0.8115f,
        0.7984f, 0.7854f, 0.7704f, 0.7556f, 0.7391f, 0.7210f, 0.7038f, 0.6840f, 0.6633f, 0.6408f,
        0.6174f, 0.5939f, 0.5678f, 0.5410f, 0.5137f, 0.4836f, 0.4524f, 0.4193f, 0.3850f, 0.3482f,
        0.3132f, 0.2733f, 0.2315f, 0.1891f, 0.1435f, 0.0980f, 0.0493f, 0.0000f, -0.0510f, -0.1052f,
        -0.1593f, -0.2177f, -0.2759f, -0.3374f, -0.4005f, -0.4599f, -0.5266f, -0.5935f, -0.6626f, -0.7328f,
        -0.8051f, -0.8757f, -0.9498f, -1.0271f, -1.1019f, -1.1816f, -1.2642f, -1.3459f, -1.4295f, -1.5077f,
        -1.5958f, -1.6818f, -1.7647f, -1.8548f, -1.9387f, -2.0295f, -2.1152f, -2.2154f, -2.3011f, -2.3904f,
        -2.4820f, -2.5786f, -2.6730f, -2.7652f, -2.8616f, -2.9546f, -3.0526f, -3.1445f, -3.2445f, -3.3416f,
        -3.4357f, -3.5325f, -3.6324f, -3.7313f, -3.8225f, -3.9209f, -4.0248f, -4.1278f, -4.2261f, -4.3193f,
        -4.4220f, -4.5262f, -4.6214f, -4.7242f, -4.8234f, -4.9245f, -5.0298f, -5.1250f, -5.2232f, -5.3267f,
        -5.4332f, -5.5342f, -5.6431f, -5.7270f, -5.8401f, -5.9350f, -6.0407f, -6.1418f, -6.2363f, -6.3384f,
        -6.4536f, -6.5429f, -6.6582f, -6.7433f, -6.8438f, -6.9478f, -7.0789f, -7.1894f, -7.2714f, -7.3815f,
        -7.4810f, -7.5575f, -7.6852f, -7.8071f, -7.8580f, -7.9724f, -8.1000f, -8.2207f, -8.2867f, -8.4017f,
        -8.5287f, -8.6347f, -8.7082f, -8.8319f, -8.9448f, -9.0355f, -9.1885f, -9.2095f, -9.2863f, -9.4186f,
        -9.5064f, -9.6386f, -9.7207f, -9.8286f, -9.9453f, -10.0701f, -10.1735f, -10.3001f, -10.2858f, -10.5427f,
        -10.5982f, -10.7361f, -10.7042f, -10.9212f, -11.0097f, -11.0469f, -11.1155f, -11.2812f, -11.3472f, -11.4988f,
        -11.5327f, -11.6692f, -11.9376f, -11.8606f, -12.1372f, -13.2539f,
    ];

    /// <summary>mettab[2][256] di wsprd (piatta: [0..255] simbolo 0, [256..511] simbolo 1).</summary>
    public static int[] MetricTable(float bias = 0.45f)
    {
        var t = MetricTable2;
        var m = new int[512];
        for (int i = 0; i < 256; i++)
        {
            m[i] = (int)Math.Round((double)(10 * (t[i] - bias)), MidpointRounding.AwayFromZero);
            m[256 + i] = (int)Math.Round((double)(10 * (t[255 - i] - bias)), MidpointRounding.AwayFromZero);
        }
        return m;
    }
}

/// <summary>Decodificatore sequenziale di Fano (fano.c, Phil Karn KA9Q) per il codice K=32 r=1/2.</summary>
public sealed class WsprFano
{
    private uint[] _enc = [];
    private int[] _gamma = [], _met = [], _tm = [], _ii = [];

    /// <summary>
    /// fano(): 0 se decodificato, -1 per timeout. data riceve nbits/8 byte; symbols sono i 2*nbits
    /// simboli soft deinterleaved (0..255).
    /// </summary>
    public int Decode(out uint metric, out uint cycles, out uint maxnp, Span<byte> data, ReadOnlySpan<byte> symbols,
        int nbits, int[] mettab, int delta, uint maxcycles)
    {
        int nn = nbits + 1;
        if (_enc.Length < nn)
        {
            _enc = new uint[nn]; _gamma = new int[nn]; _met = new int[4 * nn]; _tm = new int[2 * nn]; _ii = new int[nn];
        }
        var enc = _enc; var gamma = _gamma; var met = _met; var tm = _tm; var ii = _ii;
        int lastnode = nbits - 1, tail = nbits - 31;
        maxnp = 0;
        for (int n = 0, s = 0; n <= lastnode; n++, s += 2)
        {
            int a0 = mettab[symbols[s]], a1 = mettab[256 + symbols[s]];
            int b0 = mettab[symbols[s + 1]], b1 = mettab[256 + symbols[s + 1]];
            met[4 * n] = a0 + b0;
            met[4 * n + 1] = a0 + b1;
            met[4 * n + 2] = a1 + b0;
            met[4 * n + 3] = a1 + b1;
        }
        int np = 0;
        enc[0] = 0;
        int lsym = WsprCodec.EncodeSym(enc[0]);
        int m0 = met[lsym], m1 = met[3 ^ lsym];
        if (m0 > m1) { tm[0] = m0; tm[1] = m1; }
        else { tm[0] = m1; tm[1] = m0; enc[0]++; }
        ii[0] = 0;
        maxcycles *= (uint)nbits;
        int t = 0;
        gamma[0] = 0;

        uint i;
        for (i = 1; i <= maxcycles; i++)
        {
            if (np > (int)maxnp) maxnp = (uint)np;
            int ngamma = gamma[np] + tm[2 * np + ii[np]];
            if (ngamma >= t)
            {
                if (gamma[np] < t + delta)
                    while (ngamma >= t + delta) t += delta;
                gamma[np + 1] = ngamma;
                enc[np + 1] = enc[np] << 1;
                if (++np == lastnode + 1) break;
                lsym = WsprCodec.EncodeSym(enc[np]);
                if (np >= tail)
                    tm[2 * np] = met[4 * np + lsym];
                else
                {
                    m0 = met[4 * np + lsym];
                    m1 = met[4 * np + (3 ^ lsym)];
                    if (m0 > m1) { tm[2 * np] = m0; tm[2 * np + 1] = m1; }
                    else { tm[2 * np] = m1; tm[2 * np + 1] = m0; enc[np]++; }
                }
                ii[np] = 0;
                continue;
            }
            while (true)
            {
                if (np == 0 || gamma[np - 1] < t)
                {
                    t -= delta;
                    if (ii[np] != 0) { ii[np] = 0; enc[np] ^= 1; }
                    break;
                }
                if (--np < tail && ii[np] != 1)
                {
                    ii[np]++;
                    enc[np] ^= 1;
                    break;
                }
            }
        }
        metric = (uint)gamma[np];
        int nb = nbits >> 3;
        for (int b = 0, q = 7; b < nb; b++, q += 8) data[b] = (byte)enc[q];
        cycles = i + 1;
        return i >= maxcycles ? -1 : 0;
    }
}
