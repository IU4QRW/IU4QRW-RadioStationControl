namespace Ft8Decoder.Codec;

/// <summary>
/// Codice JT65: Reed-Solomon (63,12) su GF(64) di Phil Karn (ftrsd/init_rs.c, encode_rs.c,
/// decode_rs.c con -DBIGSYM, come in WSJT-X), interleave63, codice Gray (igray.c) e gen65.f90.
/// </summary>
public static class Jt65Codec
{
    /// <summary>Sequenza pseudo-casuale di sincronismo JT65 (1 = simbolo di sync).</summary>
    public static ReadOnlySpan<byte> Nprc =>
    [
        1,0,0,1,1,0,0,0,1,1,1,1,1,1,0,1,0,1,0,0,
        0,1,0,1,1,0,0,1,0,0,0,1,1,1,0,0,1,1,1,1,
        0,1,1,0,1,1,1,1,0,0,0,1,1,0,1,0,1,0,1,1,
        0,0,1,1,0,1,0,1,0,1,0,0,1,0,0,0,0,0,0,1,
        1,0,0,0,0,0,0,0,1,1,0,1,0,0,1,0,1,1,0,1,
        0,1,0,1,0,0,1,1,0,0,1,0,0,1,0,0,0,0,1,1,
        1,1,1,1,1,1,
    ];

    // init_rs_int(6, 0x43, 3, 1, 51)
    private const int MM = 6, NN = 63, NRoots = 51, Fcr = 3, Prim = 1, A0 = NN;
    private static readonly int[] AlphaTo = new int[NN + 1];
    private static readonly int[] IndexOf = new int[NN + 1];
    private static readonly int[] GenPoly = new int[NRoots + 1];
    private static readonly int IPrim;

    static Jt65Codec()
    {
        IndexOf[0] = A0;
        AlphaTo[A0] = 0;
        int sr = 1;
        for (int i = 0; i < NN; i++)
        {
            IndexOf[sr] = i;
            AlphaTo[i] = sr;
            sr <<= 1;
            if ((sr & (1 << MM)) != 0) sr ^= 0x43;
            sr &= NN;
        }
        int iprim;
        for (iprim = 1; iprim % Prim != 0; iprim += NN) { }
        IPrim = iprim / Prim;
        GenPoly[0] = 1;
        for (int i = 0, root = Fcr * Prim; i < NRoots; i++, root += Prim)
        {
            GenPoly[i + 1] = 1;
            for (int j = i; j > 0; j--)
                GenPoly[j] = GenPoly[j] != 0 ? GenPoly[j - 1] ^ AlphaTo[ModNN(IndexOf[GenPoly[j]] + root)] : GenPoly[j - 1];
            GenPoly[0] = AlphaTo[ModNN(IndexOf[GenPoly[0]] + root)];
        }
        for (int i = 0; i <= NRoots; i++) GenPoly[i] = IndexOf[GenPoly[i]];
        AlphaExt = BuildExt(true);
        ModExt = BuildExt(false);
    }

    private static int ModNN(int x)
    {
        while ((uint)x >= NN)
        {
            x -= NN;
            x = (x >> MM) + (int)((uint)x & NN);
        }
        return x;
    }

    /// <summary>encode_rs_int: data[12] -> parity[51].</summary>
    private static void EncodeRsInt(ReadOnlySpan<int> data, Span<int> bb)
    {
        bb[..NRoots].Clear();
        for (int i = 0; i < NN - NRoots; i++)
        {
            int feedback = IndexOf[data[i] ^ bb[0]];
            if (feedback != A0)
                for (int j = 1; j < NRoots; j++) bb[j] ^= AlphaTo[ModNN(feedback + GenPoly[NRoots - j])];
            bb.Slice(1, NRoots - 1).CopyTo(bb);
            bb[NRoots - 1] = feedback != A0 ? AlphaTo[ModNN(feedback + GenPoly[0])] : 0;
        }
    }

    /// <summary>rs_encode_ (wrapkarn.c): dgen[12] -> sent[63].</summary>
    public static void RsEncode(ReadOnlySpan<int> dgen, Span<int> sent)
    {
        Span<int> dat1 = stackalloc int[12];
        Span<int> b = stackalloc int[51];
        for (int i = 0; i < 12; i++) dat1[i] = dgen[11 - i];
        EncodeRsInt(dat1, b);
        for (int i = 0; i < 51; i++) sent[50 - i] = b[i];
        for (int i = 0; i < 12; i++) sent[i + 51] = dat1[11 - i];
    }

    /// <summary>
    /// Stato di decode_rs_int: la sindrome s[51] e' "static" in decode_rs.c e con calc_syn=0 si
    /// riusa quella dell'ultima chiamata con calc_syn=1.
    /// </summary>
    public sealed class RsDecoder
    {
        private readonly int[] _s = new int[51];

        /// <summary>
        /// decode_rs_int(rs, data, eras_pos, no_eras, calc_syn). AlphaTo[ModNN(x)] e' letto da una
        /// tabella estesa (x &lt; 4096 in tutti i casi), con gli stessi risultati.
        /// </summary>
        public unsafe int Decode(Span<int> data, Span<int> erasPos, int noEras, bool calcSyn)
        {
            int* lambda = stackalloc int[NRoots + 1];
            int* b = stackalloc int[NRoots + 1];
            int* t = stackalloc int[NRoots + 1];
            int* omega = stackalloc int[NRoots + 1];
            int* root = stackalloc int[NRoots];
            int* reg = stackalloc int[NRoots + 1];
            int* loc = stackalloc int[NRoots];
            int count, i, j, k, r, el, degLambda, degOmega;
            if (data.Length < NN || erasPos.Length < NRoots) throw new ArgumentException("decode_rs: 63 simboli e 51 erasure");

            fixed (int* s = _s, ax = AlphaExt, io = IndexOf, mx = ModExt, d = data, ep = erasPos)
            {
                if (calcSyn)
                {
                    for (i = 0; i < NRoots; i++) s[i] = d[0];
                    for (j = 1; j < NN; j++)
                    {
                        int dj = d[j];
                        for (i = 0; i < NRoots; i++)
                            s[i] = s[i] == 0 ? dj : dj ^ ax[io[s[i]] + (Fcr + i) * Prim];
                    }
                    int synError = 0;
                    for (i = 0; i < NRoots; i++) { synError |= s[i]; s[i] = io[s[i]]; }
                    if (synError == 0) { count = 0; goto Finish; }
                }

                for (i = 1; i <= NRoots; i++) lambda[i] = 0;
                lambda[0] = 1;
                if (noEras > 0)
                {
                    lambda[1] = ax[Prim * (NN - 1 - ep[0])];
                    for (i = 1; i < noEras; i++)
                    {
                        int u = mx[Prim * (NN - 1 - ep[i])];
                        for (j = i + 1; j > 0; j--)
                        {
                            int tmp = io[lambda[j - 1]];
                            if (tmp != A0) lambda[j] ^= ax[u + tmp];
                        }
                    }
                }
                for (i = 0; i < NRoots + 1; i++) b[i] = io[lambda[i]];

                r = noEras;
                el = noEras;
                while (++r <= NRoots)
                {
                    int discr = 0;
                    for (i = 0; i < r; i++)
                        if (lambda[i] != 0 && s[r - i - 1] != A0) discr ^= ax[io[lambda[i]] + s[r - i - 1]];
                    discr = io[discr];
                    if (discr == A0)
                    {
                        for (i = NRoots; i > 0; i--) b[i] = b[i - 1];
                        b[0] = A0;
                    }
                    else
                    {
                        t[0] = lambda[0];
                        for (i = 0; i < NRoots; i++)
                            t[i + 1] = b[i] != A0 ? lambda[i + 1] ^ ax[discr + b[i]] : lambda[i + 1];
                        if (2 * el <= r + noEras - 1)
                        {
                            el = r + noEras - el;
                            for (i = 0; i <= NRoots; i++) b[i] = lambda[i] == 0 ? A0 : mx[io[lambda[i]] - discr + NN];
                        }
                        else
                        {
                            for (i = NRoots; i > 0; i--) b[i] = b[i - 1];
                            b[0] = A0;
                        }
                        for (i = 0; i <= NRoots; i++) lambda[i] = t[i];
                    }
                }

                degLambda = 0;
                for (i = 0; i < NRoots + 1; i++)
                {
                    lambda[i] = io[lambda[i]];
                    if (lambda[i] != A0) degLambda = i;
                }
                for (i = 1; i <= NRoots; i++) reg[i] = lambda[i];
                count = 0;
                for (i = 1, k = IPrim - 1; i <= NN; i++, k = mx[k + IPrim])
                {
                    int q = 1;
                    for (j = degLambda; j > 0; j--)
                    {
                        if (reg[j] != A0)
                        {
                            reg[j] = mx[reg[j] + j];
                            q ^= ax[reg[j]];
                        }
                    }
                    if (q != 0) continue;
                    root[count] = i;
                    loc[count] = k;
                    if (++count == degLambda) break;
                }
                if (degLambda != count) { count = -1; goto Finish; }

                degOmega = 0;
                for (i = 0; i < NRoots; i++)
                {
                    int tmp = 0;
                    j = degLambda < i ? degLambda : i;
                    for (; j >= 0; j--)
                        if (s[i - j] != A0 && lambda[j] != A0) tmp ^= ax[s[i - j] + lambda[j]];
                    if (tmp != 0) degOmega = i;
                    omega[i] = io[tmp];
                }
                omega[NRoots] = A0;

                for (j = count - 1; j >= 0; j--)
                {
                    int num1 = 0;
                    for (i = degOmega; i >= 0; i--)
                        if (omega[i] != A0) num1 ^= ax[omega[i] + i * root[j]];
                    int num2 = ax[root[j] * (Fcr - 1) + NN];
                    int den = 0;
                    for (i = Math.Min(degLambda, NRoots - 1) & ~1; i >= 0; i -= 2)
                        if (lambda[i + 1] != A0) den ^= ax[lambda[i + 1] + i * root[j]];
                    if (den == 0) { count = -1; goto Finish; }
                    if (num1 != 0) d[loc[j]] ^= ax[io[num1] + io[num2] + NN - io[den]];
                }

            Finish:
                for (i = 0; i < count; i++) ep[i] = loc[i];
            }
            return count;
        }
    }

    /// <summary>AlphaExt[x] = AlphaTo[ModNN(x)], ModExt[x] = ModNN(x) per 0 &lt;= x &lt; 4096.</summary>
    private static readonly int[] AlphaExt, ModExt;   // assegnate nel costruttore statico, dopo AlphaTo

    private static int[] BuildExt(bool alpha)
    {
        var t = new int[4096];
        for (int x = 0; x < t.Length; x++) t[x] = alpha ? AlphaTo[ModNN(x)] : ModNN(x);
        return t;
    }

    /// <summary>igray (igray.c): idir &gt; 0 codifica, altrimenti decodifica.</summary>
    public static int IGray(int n, int idir)
    {
        if (idir > 0) return n ^ (n >> 1);
        int sh = 1;
        uint nn = (uint)(n >> sh);
        while (nn > 0)
        {
            n ^= (int)nn;
            sh <<= 1;
            nn = (uint)(n >> sh);
        }
        return n;
    }

    public static void GrayCode65(Span<int> dat, int idir)
    {
        for (int i = 0; i < dat.Length; i++) dat[i] = IGray(dat[i], idir);
    }

    /// <summary>interleave63: idir &gt;= 0 interleave, altrimenti de-interleave (d1(0:6,0:8)).</summary>
    public static void Interleave63(Span<int> d1, int idir)
    {
        Span<int> d2 = stackalloc int[63];
        if (idir >= 0)
        {
            for (int i = 0; i <= 6; i++)
                for (int j = 0; j <= 8; j++) d2[j + 9 * i] = d1[i + 7 * j];
            d2.CopyTo(d1);
        }
        else
        {
            d1[..63].CopyTo(d2);
            for (int i = 0; i <= 6; i++)
                for (int j = 0; j <= 8; j++) d1[i + 7 * j] = d2[j + 9 * i];
        }
    }

    /// <summary>
    /// gen65 (senza messaggi "@freq"): itone[126] (0 = sync, 2..65 dati; messaggi brevi 0/10*nspecial),
    /// messaggio come verra' ricevuto e itype (1..6, 7 = messaggio breve RO/RRR/73).
    /// </summary>
    public static void Gen65(string msg0, Span<int> itone, out string msgsent, out int itype) => Gen65(msg0, itone, out msgsent, out itype, default);

    /// <summary>gen65 che restituisce anche i 12 simboli da 6 bit del messaggio (dgen; non toccati nei messaggi brevi).</summary>
    public static void Gen65(string msg0, Span<int> itone, out string msgsent, out int itype, Span<int> dgenOut)
    {
        string message = F.Fix(msg0, 22);
        int z = message.IndexOf('\0');
        if (z >= 0) message = F.Fix(message[..z], 22);
        for (int i = 1; i <= 22; i++)                   // "Strip leading blanks" (come in WSJT-X)
        {
            if (message[0] != ' ') break;
            message = F.Fix(F.Sub(message, i + 1, 22), 22);
        }
        Jt65Message.ChkMsg(ref message, out string cok, out int nspecial, out float flip);
        int ntest = flip < 0.0f ? 1 : 0;
        if (nspecial == 0)
        {
            Span<int> dgen = stackalloc int[12];
            Span<int> sent = stackalloc int[63];
            Jt65Message.PackMsg(message, dgen, out itype);
            msgsent = Jt65Message.UnpackMsg(dgen);
            msgsent = F.Set(msgsent, 20, 22, cok);
            msgsent = Jt65Message.FmtMsg(msgsent);
            if (dgenOut.Length >= 12) dgen.CopyTo(dgenOut);
            RsEncode(dgen, sent);
            Interleave63(sent, 1);
            GrayCode65(sent, 1);
            int k = 0;
            for (int j = 0; j < 126; j++) itone[j] = Nprc[j] == ntest ? sent[k++] + 2 : 0;
        }
        else
        {
            int k = 0;
            for (int j = 1; j <= 32 && k < 126; j++)
                for (int n = 1; n <= 4 && k < 126; n++)
                    itone[k++] = (j & 1) == 1 ? 0 : 10 * nspecial;
            msgsent = message;
            itype = 7;
        }
    }
}
