using System.Runtime.InteropServices;
using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Opzioni del decoder FT4 (stessi parametri di ft4_decode in WSJT-X).</summary>
public sealed record Ft4DecodeOptions
{
    public int NfQso { get; init; } = 1500;
    public int Nfa { get; init; } = 200;
    public int Nfb { get; init; } = 4000;
    /// <summary>1 = un passaggio senza sottrazione; 2 = tre passaggi solo BP; 3 = tre passaggi BP+OSD.</summary>
    public int Depth { get; init; } = 3;
    /// <summary>Stato del QSO (0..5) per la decodifica a priori.</summary>
    public int QsoProgress { get; init; }
    public bool ApCqOnly { get; init; }
    /// <summary>0 nessuno, 1 NA VHF, 2 EU VHF, 3 Field Day, 4 RTTY, 5 WW Digi, 6 Fox, 7 Hound.</summary>
    public int Contest { get; init; }
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
}

/// <summary>
/// Port di lib/ft4_decode.f90 e delle routine di lib/ft4 (getcandidates4, ft4_baseline,
/// ft4_downsample, sync4d, get_ft4_bitmetrics, subtractft4): decodifica un periodo FT4 di
/// 21*3456 campioni a 12000 Hz con lo stesso risultato, al bit, del decoder di WSJT-X 3.0.2.
/// Non thread-safe: un'istanza per thread. Le tabelle hash dei nominativi restano
/// nell'istanza tra una chiamata e l'altra, come nel Fortran.
/// </summary>
public sealed class Ft4Decoder : IDisposable
{
    public const int NMAX = 21 * 3456, NSPS = 576, NFFT1 = 2304, NH1 = NFFT1 / 2, NSTEP = NSPS,
        NHSYM = (NMAX - NFFT1) / NSTEP, NDOWN = 18, NSS = NSPS / NDOWN, NDMAX = NMAX / NDOWN,
        NN = 103, ND = 87, MAXCAND = 200;
    private const int NFRAME = (NN + 2) * NSPS, NFILT = 1400;

    public MessagePacker77 Packer { get; }
    private readonly Ldpc174_91Decoder _ldpc = new();
    private readonly FftwR2C _fft1 = new(NFFT1);
    private readonly FftwR2C _big = new(NMAX);
    private readonly FftwC2C _c1 = new(NDMAX, +1);
    private readonly FftwC2C _sym = new(NSS, -1);
    private readonly FftwC2C _cfilt = new(NMAX, -1, withOpposite: true);
    private readonly float[] _cref = new float[2 * NFRAME];

    // stato SAVE di ft4_decode
    private string _mycall0 = new(' ', 12), _hiscall0 = new(' ', 12);
    private readonly int[] _apbits = new int[2 * ND];
    private readonly int[] _apmyRu = new int[28], _aphisFd = new int[28];

    public Ft4Decoder(MessagePacker77? packer = null) => Packer = packer ?? new MessagePacker77();

    // ================================================================ tabelle

    private static readonly float[] Nuttal = BuildNuttal();
    private static readonly float[] DsWindow = BuildDsWindow();
    private static readonly float[][] CSync = BuildCSync();
    private static readonly float[][] CTwk2 = BuildCTwk2();
    private static readonly Lazy<float[]> SubFilter = new(BuildSubFilter);
    private static readonly int[] NapPasses = [2, 2, 2, 2, 2, 3];
    private static readonly int[,] NapTypes = { { 1, 2, 0, 0 }, { 2, 3, 0, 0 }, { 2, 3, 0, 0 }, { 3, 6, 0, 0 }, { 3, 6, 0, 0 }, { 3, 1, 2, 0 } };
    private static readonly int[] Mcq = Ap29([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0]);
    private static readonly int[] McqRu = Ap29([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0]);
    private static readonly int[] McqFd = Ap29([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 1, 0]);
    private static readonly int[] McqTest = Ap29([0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 0, 1, 0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 0]);
    private static readonly int[] McqWw = Ap29([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 1, 1, 0]);
    private static readonly int[][] SyncBits =
    [
        [0, 0, 0, 1, 1, 0, 1, 1], [0, 1, 0, 0, 1, 1, 1, 0], [1, 1, 1, 0, 0, 1, 0, 0], [1, 0, 1, 1, 0, 0, 0, 1],
    ];

    private static int[] Ap29(int[] m)
    {
        var r = new int[29];
        for (int i = 0; i < 29; i++) r[i] = 2 * ((m[i] + Ft4Tones.Rvec[i]) % 2) - 1;
        return r;
    }

    private static float[] BuildNuttal()
    {
        var w = new float[NFFT1];
        float pi = 4.0f * MathF.Atan(1.0f);
        const float a0 = 0.3635819f, a1 = -0.4891775f, a2 = 0.1365995f, a3 = -0.0106411f;
        for (int i = 1; i <= NFFT1; i++)
        {
            float im1 = i - 1;
            w[i - 1] = a0 + a1 * MathF.Cos(2 * pi * im1 / NFFT1)
                          + a2 * MathF.Cos(4 * pi * im1 / NFFT1)
                          + a3 * MathF.Cos(6 * pi * im1 / NFFT1);
        }
        return w;
    }

    private static float[] BuildDsWindow()
    {
        const int n = NDMAX;
        float df = 12000.0f / NMAX;
        float baud = 12000.0f / NSPS;
        float bwTransition = 0.5f * baud;
        float bwFlat = 4 * baud;
        int iwt = (int)(bwTransition / df);
        int iwf = (int)(bwFlat / df);
        float pi = 4.0f * MathF.Atan(1.0f);
        var w = new float[n];
        for (int k = 0; k < iwt; k++) w[k] = 0.5f * (1 + MathF.Cos(pi * (iwt - 1 - k) / iwt));
        for (int k = iwt; k < iwt + iwf; k++) w[k] = 1.0f;
        for (int k = 0; k < iwt; k++) w[iwt + iwf + k] = 0.5f * (1 + MathF.Cos(pi * k / iwt));
        int iws = (int)(baud / df);
        var r = new float[n];
        for (int k = 0; k < n; k++) r[k] = w[(k + iws) % n];
        return r;
    }

    private static float[][] BuildCSync()
    {
        float twopi = 8.0f * MathF.Atan(1.0f);
        int[][] icos = [Ft4Tones.Icos4a, Ft4Tones.Icos4b, Ft4Tones.Icos4c, Ft4Tones.Icos4d];
        var r = new float[4][];
        for (int q = 0; q < 4; q++)
        {
            var c = new float[4 * NSS];
            int k = 0;
            float phi = 0.0f;
            for (int i = 0; i < 4; i++)
            {
                float dphi = 2 * twopi * icos[q][i] / (float)NSS;
                for (int j = 1; j <= NSS / 2; j++)
                {
                    c[2 * k] = MathF.Cos(phi);
                    c[2 * k + 1] = MathF.Sin(phi);
                    phi = (phi + dphi) % twopi;
                    k++;
                }
            }
            r[q] = c;
        }
        return r;
    }

    private static float[][] BuildCTwk2()
    {
        float fs = 12000.0f / NDOWN;
        var r = new float[33][];
        Span<float> a = stackalloc float[5];
        for (int idf = -16; idf <= 16; idf++)
        {
            a.Clear();
            a[0] = idf;
            var c = new float[4 * NSS];
            for (int i = 0; i < 2 * NSS; i++) c[2 * i] = 1.0f;
            Ft8ListDecoder.TwkFreq1(c, 2 * NSS, fs / 2.0f, a);
            r[idf + 16] = c;
        }
        return r;
    }

    /// <summary>Tabella ctwk2(:, idf) di ft4_decode (2*64 float interleaved).</summary>
    internal static float[] Twk(int idf) => CTwk2[idf + 16];

    // ================================================================ getcandidates4

    /// <summary>
    /// getcandidates4(dd, fa, fb, syncmin, nfqso, maxcand, savg, candidate, ncand, sbase).
    /// savg e sbase: 1152 valori (indice i-1 = elemento i); candidate: (f, s) per candidato.
    /// </summary>
    public int GetCandidates4(ReadOnlySpan<float> dd, float fa, float fb, float syncmin, int nfqso, int maxcand,
        Span<float> savg, Span<float> candidate, Span<float> sbase)
    {
        var s = new float[NH1 + 1];   // savg 1-based
        var x = _fft1.Data;
        float fac = 1.0f / 300.0f;
        for (int j = 1; j <= NHSYM; j++)
        {
            int ia = (j - 1) * NSTEP + 1;
            int ib = ia + NFFT1 - 1;
            if (ib > NMAX) break;
            var src = dd.Slice(ia - 1, NFFT1);
            for (int k = 0; k < NFFT1; k++) x[k] = fac * src[k] * Nuttal[k];
            _fft1.Execute();
            for (int i = 1; i <= NH1; i++)
            {
                float a = Crt.CAbs(x[2 * i], x[2 * i + 1]);
                s[i] = s[i] + a * a;
            }
        }
        for (int i = 1; i <= NH1; i++) s[i] = s[i] / NHSYM;
        var savsm = new float[NH1 + 1];
        for (int i = 8; i <= NH1 - 7; i++)
        {
            float t = 0f;
            for (int q = i - 7; q <= i + 7; q++) t += s[q];
            savsm[i] = t / 15.0f;
        }

        float df = 12000.0f / NFFT1;
        int nfa = (int)(fa / df);
        if (nfa < F.NInt(200.0f / df)) nfa = F.NInt(200.0f / df);
        int nfb = (int)(fb / df);
        if (nfb > F.NInt(4910.0f / df)) nfb = F.NInt(4910.0f / df);
        Ft4Baseline(s, nfa, nfb, sbase);
        for (int i = 1; i <= NH1; i++) savg[i - 1] = s[i];
        for (int i = nfa; i <= nfb; i++) if (sbase[i - 1] <= 0) return 0;
        for (int i = nfa; i <= nfb; i++) savsm[i] = savsm[i] / sbase[i - 1];

        float fOffset = -1.5f * 12000.0f / NSPS;
        int ncand = 0;
        var ct = new float[2 * maxcand];
        for (int i = nfa + 1; i <= nfb - 1; i++)
        {
            if (savsm[i] >= savsm[i - 1] && savsm[i] >= savsm[i + 1] && savsm[i] >= syncmin)
            {
                float den = savsm[i - 1] - 2 * savsm[i] + savsm[i + 1];
                float del = 0.0f;
                if (den != 0.0f) del = 0.5f * (savsm[i - 1] - savsm[i + 1]) / den;
                float fpeak = (i + del) * df + fOffset;
                if (fpeak < 200.0f || fpeak > 4910.0f) continue;
                float speak = savsm[i] - 0.25f * (savsm[i - 1] - savsm[i + 1]) * del;
                ct[2 * ncand] = fpeak;
                ct[2 * ncand + 1] = speak;
                ncand++;
                if (ncand == maxcand) break;
            }
        }
        candidate[..(2 * maxcand)].Clear();
        int nq = 0;
        for (int i = 0; i < ncand; i++) if (MathF.Abs(ct[2 * i] - nfqso) <= 20.0f) nq++;
        int n1 = 0, n2 = nq;
        for (int i = 0; i < ncand; i++)
        {
            int d = MathF.Abs(ct[2 * i] - nfqso) <= 20.0f ? n1++ : n2++;
            candidate[2 * d] = ct[2 * i];
            candidate[2 * d + 1] = ct[2 * i + 1];
        }
        return ncand;
    }

    /// <summary>ft4_baseline(s, nfa, nfb, sbase): s 1-based (convertito in dB tra ia e ib).</summary>
    private static void Ft4Baseline(float[] s, int nfa, int nfb, Span<float> sbase)
    {
        const int nseg = 10, npct = 10, nterms = 5;
        double df = 12000.0f / NFFT1;
        int ia = Math.Max(F.NInt(200.0 / df), nfa);
        int ib = Math.Min(NH1, nfb);
        for (int i = ia; i <= ib; i++) s[i] = 10.0f * Crt.Log10f(s[i]);

        int nlen = (ib - ia + 1) / nseg;
        int i0 = (ib - ia + 1) / 2;
        int k = 0;
        var x = new double[1001];
        var y = new double[1001];
        for (int n = 1; n <= nseg; n++)
        {
            int ja = ia + (n - 1) * nlen;
            int jb = ja + nlen - 1;
            float bas = SpectrumBaseline.Pctile(s, ja, nlen, npct);
            for (int i = ja; i <= jb; i++)
            {
                if (s[i] <= bas)
                {
                    if (k < 1000) k++;
                    x[k] = i - i0;
                    y[k] = s[i];
                }
            }
        }
        Span<double> a = stackalloc double[nterms + 1];
        a.Clear();
        SpectrumBaseline.Polyfit(x, y, k, nterms, a);
        for (int i = ia; i <= ib; i++)
        {
            double t = i - i0;
            float v = (float)(a[1] + t * (a[2] + t * (a[3] + t * (a[4] + t * a[5]))) + (double)0.65f);
            sbase[i - 1] = Crt.Powf(10.0f, v / 10.0f);
        }
    }

    // ================================================================ ft4_downsample

    /// <summary>ft4_downsample(dd, newdata, f0, c): c = 4032 complessi interleaved a 666,67 Hz.</summary>
    public void Downsample(ReadOnlySpan<float> dd, bool newdata, float f0, Span<float> c)
    {
        var cx = _big.Data;
        if (newdata)
        {
            dd[..NMAX].CopyTo(cx);
            cx[NMAX..].Clear();
            _big.Execute();
        }
        float df = 12000.0f / NMAX;
        int i0 = F.NInt(f0 / df);
        var c1 = _c1.Data;
        c1.Clear();
        if (i0 >= 0 && i0 <= NMAX / 2) { c1[0] = cx[2 * i0]; c1[1] = cx[2 * i0 + 1]; }
        for (int i = 1; i <= NDMAX / 2; i++)
        {
            if (i0 + i >= 0 && i0 + i <= NMAX / 2) { c1[2 * i] = cx[2 * (i0 + i)]; c1[2 * i + 1] = cx[2 * (i0 + i) + 1]; }
            if (i0 - i >= 0 && i0 - i <= NMAX / 2) { c1[2 * (NDMAX - i)] = cx[2 * (i0 - i)]; c1[2 * (NDMAX - i) + 1] = cx[2 * (i0 - i) + 1]; }
        }
        for (int i = 0; i < NDMAX; i++)
        {
            float w = DsWindow[i];
            c1[2 * i] = c1[2 * i] * w / NDMAX;
            c1[2 * i + 1] = c1[2 * i + 1] * w / NDMAX;
        }
        _c1.Execute();
        c1.CopyTo(c);
    }

    // ================================================================ sync4d

    /// <summary>sync4d(cd0, i0, ctwk, itwk=1, sync): cd0 4032 complessi, ctwk 64 complessi.</summary>
    public static float Sync4d(ReadOnlySpan<float> cd0, int i0, ReadOnlySpan<float> ctwk)
    {
        const int np = NDMAX;
        float fac = 1.0f / (2.0f * NSS);
        Span<float> cs = stackalloc float[4 * NSS];

        int i1 = i0, i2 = i0 + 33 * NSS, i3 = i0 + 66 * NSS, i4 = i0 + 99 * NSS;
        float z1r = 0, z1i = 0, z2r = 0, z2i = 0, z3r = 0, z3i = 0, z4r = 0, z4i = 0;

        Tweak(ctwk, CSync[0], cs);
        if (i1 >= 0 && i1 + 4 * NSS - 1 <= np - 1) Corr(cd0, i1, cs, 0, 2 * NSS, out z1r, out z1i);
        else if (i1 < 0)
        {
            int npts = (i1 + 4 * NSS - 1) / 2;
            if (npts > 16) Corr(cd0, 0, cs, 2 * NSS - npts - 1, npts + 1, out z1r, out z1i);
        }
        Tweak(ctwk, CSync[1], cs);
        if (i2 >= 0 && i2 + 4 * NSS - 1 <= np - 1) Corr(cd0, i2, cs, 0, 2 * NSS, out z2r, out z2i);
        Tweak(ctwk, CSync[2], cs);
        if (i3 >= 0 && i3 + 4 * NSS - 1 <= np - 1) Corr(cd0, i3, cs, 0, 2 * NSS, out z3r, out z3i);
        Tweak(ctwk, CSync[3], cs);
        if (i4 >= 0 && i4 + 4 * NSS - 1 <= np - 1) Corr(cd0, i4, cs, 0, 2 * NSS, out z4r, out z4i);
        else if (i4 + 4 * NSS - 1 > np - 1)
        {
            int npts = (np - 1 - i4 + 1) / 2;
            if (npts > 16) Corr(cd0, i4, cs, 0, npts, out z4r, out z4i);
        }
        return P(z1r, z1i, fac) + P(z2r, z2i, fac) + P(z3r, z3i, fac) + P(z4r, z4i, fac);

        static float P(float zr, float zi, float fac)
        {
            float a = zr * fac, b = zi * fac;
            return Crt.Powf(a * a + b * b, 0.5f);
        }
    }

    /// <summary>csync2 = ctwk*csync (prodotto complesso completo).</summary>
    private static void Tweak(ReadOnlySpan<float> t, float[] s, Span<float> o)
    {
        for (int k = 0; k < 2 * NSS; k++)
        {
            float ar = t[2 * k], ai = t[2 * k + 1], br = s[2 * k], bi = s[2 * k + 1];
            o[2 * k] = ar * br - ai * bi;
            o[2 * k + 1] = ar * bi + ai * br;
        }
    }

    /// <summary>sum(cd0(start::2)*conjg(cs(off+1 : off+n))) su n termini.</summary>
    private static void Corr(ReadOnlySpan<float> cd0, int start, ReadOnlySpan<float> cs, int off, int n, out float zr, out float zi)
    {
        zr = 0; zi = 0;
        for (int k = 0; k < n; k++)
        {
            int p = start + 2 * k;
            float xr = cd0[2 * p], xi = cd0[2 * p + 1];
            float cr = cs[2 * (off + k)], ci = -cs[2 * (off + k) + 1];
            zr = zr + (xr * cr - xi * ci);
            zi = zi + (xr * ci + xi * cr);
        }
    }

    // ================================================================ get_ft4_bitmetrics

    /// <summary>
    /// get_ft4_bitmetrics(cd, bitmetrics, badsync): cd 3296 complessi; bitmetrics 206x3 per colonna
    /// (bitmetrics[(r-1) + 206*(c-1)]). Restituisce badsync.
    /// </summary>
    public bool Bitmetrics(ReadOnlySpan<float> cd, Span<float> bitmetrics)
    {
        Span<float> cs = stackalloc float[2 * 4 * NN];   // cs(0:3, k) -> [2*(4*(k-1)+t)]
        Span<float> s4 = stackalloc float[4 * NN];
        var sym = _sym.Data;
        for (int k = 1; k <= NN; k++)
        {
            int i1 = (k - 1) * NSS;
            cd.Slice(2 * i1, 2 * NSS).CopyTo(sym);
            _sym.Execute();
            for (int t = 0; t < 4; t++)
            {
                cs[2 * (4 * (k - 1) + t)] = sym[2 * t];
                cs[2 * (4 * (k - 1) + t) + 1] = sym[2 * t + 1];
                s4[4 * (k - 1) + t] = Crt.CAbs(sym[2 * t], sym[2 * t + 1]);
            }
        }

        int nsync = 0;
        int[][] icos = [Ft4Tones.Icos4a, Ft4Tones.Icos4b, Ft4Tones.Icos4c, Ft4Tones.Icos4d];
        int[] off = [0, 33, 66, 99];
        for (int k = 1; k <= 4; k++)
            for (int q = 0; q < 4; q++)
            {
                var col = s4.Slice(4 * (k + off[q] - 1), 4);
                int ip = 0;
                for (int t = 1; t < 4; t++) if (col[t] > col[ip]) ip = t;
                if (icos[q][k - 1] == ip) nsync++;
            }
        if (nsync < 8) return true;

        var g = Ft4Tones.GrayMap;
        Span<float> s2 = stackalloc float[256];
        for (int nseq = 1; nseq <= 3; nseq++)
        {
            int nsym = nseq == 1 ? 1 : nseq == 2 ? 2 : 4;
            int nt = 1 << (2 * nsym);
            int ibmax = nsym == 1 ? 1 : nsym == 2 ? 3 : 7;
            for (int ks = 1; ks <= NN - nsym + 1; ks += nsym)
            {
                for (int i = 0; i < nt; i++)
                {
                    int b1 = i / 64, b2 = (i & 63) / 16, b3 = (i & 15) / 4, b4 = i & 3;
                    float re, im;
                    if (nsym == 1)
                    {
                        re = cs[2 * (4 * (ks - 1) + g[b4])]; im = cs[2 * (4 * (ks - 1) + g[b4]) + 1];
                    }
                    else if (nsym == 2)
                    {
                        re = cs[2 * (4 * (ks - 1) + g[b3])] + cs[2 * (4 * ks + g[b4])];
                        im = cs[2 * (4 * (ks - 1) + g[b3]) + 1] + cs[2 * (4 * ks + g[b4]) + 1];
                    }
                    else
                    {
                        re = cs[2 * (4 * (ks - 1) + g[b1])] + cs[2 * (4 * ks + g[b2])];
                        im = cs[2 * (4 * (ks - 1) + g[b1]) + 1] + cs[2 * (4 * ks + g[b2]) + 1];
                        re = re + cs[2 * (4 * (ks + 1) + g[b3])];
                        im = im + cs[2 * (4 * (ks + 1) + g[b3]) + 1];
                        re = re + cs[2 * (4 * (ks + 2) + g[b4])];
                        im = im + cs[2 * (4 * (ks + 2) + g[b4]) + 1];
                    }
                    s2[i] = Crt.CAbs(re, im);
                }
                int ipt = 1 + (ks - 1) * 2;
                for (int ib = 0; ib <= ibmax; ib++)
                {
                    int bit = ibmax - ib;
                    float m1 = -float.MaxValue, m0 = -float.MaxValue;
                    for (int i = 0; i < nt; i++)
                    {
                        if (((i >> bit) & 1) != 0) { if (s2[i] > m1) m1 = s2[i]; }
                        else if (s2[i] > m0) m0 = s2[i];
                    }
                    if (ipt + ib > 2 * NN) continue;
                    bitmetrics[(ipt + ib - 1) + 2 * NN * (nseq - 1)] = m1 - m0;
                }
            }
        }
        const int c1 = 0, c2 = 2 * NN, c3 = 4 * NN;
        for (int r = 205; r <= 206; r++) bitmetrics[c2 + r - 1] = bitmetrics[c1 + r - 1];
        for (int r = 201; r <= 204; r++) bitmetrics[c3 + r - 1] = bitmetrics[c2 + r - 1];
        for (int r = 205; r <= 206; r++) bitmetrics[c3 + r - 1] = bitmetrics[c1 + r - 1];
        NormalizeBmet(bitmetrics.Slice(c1, 2 * NN));
        NormalizeBmet(bitmetrics.Slice(c2, 2 * NN));
        NormalizeBmet(bitmetrics.Slice(c3, 2 * NN));
        return false;
    }

    private static void NormalizeBmet(Span<float> bmet)
    {
        int n = bmet.Length;
        float s = 0f, s2 = 0f;
        for (int i = 0; i < n; i++) s += bmet[i];
        for (int i = 0; i < n; i++) s2 += bmet[i] * bmet[i];
        float bmetav = s / n;
        float bmet2av = s2 / n;
        float var = bmet2av - bmetav * bmetav;
        float bmetsig = var > 0.0f ? MathF.Sqrt(var) : MathF.Sqrt(bmet2av);
        for (int i = 0; i < n; i++) bmet[i] = bmet[i] / bmetsig;
    }

    // ================================================================ subtractft4

    private static float[] BuildSubFilter()
    {
        float pi = 4.0f * MathF.Atan(1.0f);
        float fac = 1.0f / NMAX;
        var window = new float[NFILT + 1];
        float sum = 0.0f;
        for (int j = -NFILT / 2; j <= NFILT / 2; j++)
        {
            float c = MathF.Cos(pi * j / NFILT);
            window[j + NFILT / 2] = c * c;
            sum = sum + window[j + NFILT / 2];
        }
        var cw = new float[2 * NMAX];
        using var fft = new FftwC2C(NMAX, -1);
        var d = fft.Data;
        d.Clear();
        const int sh = NFILT / 2 + 1;
        for (int m = 0; m <= NFILT; m++)
        {
            int dst = ((m - sh) % NMAX + NMAX) % NMAX;
            d[2 * dst] = window[m] / sum;
        }
        fft.Execute();
        for (int i = 0; i < 2 * NMAX; i++) cw[i] = d[i] * fac;
        return cw;
    }

    /// <summary>subtractft4(dd, itone, f0, dt): sottrae il segnale ricostruito da dd (72576 campioni).</summary>
    public void Subtract(Span<float> dd, ReadOnlySpan<int> itone, float f0, float dt)
    {
        var cw = SubFilter.Value;
        int nstart = (int)(dt * 12000.0f + 1.0f - NSPS);
        Ft4Wave.Generate(itone, NN, NSPS, 12000.0f, f0, _cref, NFRAME);
        var cref = _cref;
        var cf = _cfilt.Data;
        cf.Clear();
        for (int i = 1; i <= NFRAME; i++)
        {
            int id = nstart - 1 + i;
            if (id >= 1 && id <= NMAX)
            {
                float d = dd[id - 1];
                cf[2 * (i - 1)] = d * cref[2 * (i - 1)];
                cf[2 * (i - 1) + 1] = d * -cref[2 * (i - 1) + 1];
            }
        }
        _cfilt.Execute();
        SignalSubtractor.ComplexMultiply(cf, cw);
        _cfilt.ExecuteOpposite();
        for (int i = 1; i <= NFRAME; i++)
        {
            int j = nstart + i - 1;
            if (j >= 1 && j <= NMAX)
            {
                float zr = cf[2 * (i - 1)] * cref[2 * (i - 1)] - cf[2 * (i - 1) + 1] * cref[2 * (i - 1) + 1];
                dd[j - 1] = dd[j - 1] - 2 * zr;
            }
        }
    }

    // ================================================================ ft4_decode

    /// <summary>Decodifica un periodo FT4 (72576 campioni a 12000 Hz dall'inizio del periodo).</summary>
    public List<Ft8Decode> Decode(ReadOnlySpan<short> iwave, Ft4DecodeOptions? options = null)
    {
        var o = options ?? new Ft4DecodeOptions();
        var result = new List<Ft8Decode>();
        string mycall = F.Fix(o.MyCall, 12), hiscall = F.Fix(o.HisCall, 12);
        Packer.DxCall = hiscall;
        Packer.MyCall = mycall;
        int nul = mycall.IndexOf('\0'); if (nul >= 0) mycall = F.Fix(mycall[..nul], 12);
        nul = hiscall.IndexOf('\0'); if (nul >= 0) hiscall = F.Fix(hiscall[..nul], 12);
        UpdateApBits(mycall, hiscall);

        int nqso = o.QsoProgress, ncontest = o.Contest, ndepth = o.Depth, nfqso = o.NfQso;
        var decodes = new List<string>();
        float fa = o.Nfa, fb = o.Nfb;
        var dd = new float[NMAX];
        int nw = Math.Min(iwave.Length, NMAX);
        for (int i = 0; i < nw; i++) dd[i] = iwave[i];

        const float syncmin = 1.18f;
        bool dosubtract = true, doosd = true;
        int nsp = 3;
        if (ndepth == 2) doosd = false;
        if (ndepth == 1) { nsp = 1; dosubtract = false; doosd = false; }

        var candidate = new float[2 * MAXCAND];
        var savg = new float[NH1];
        var sbase = new float[NH1];
        var cd2 = new float[2 * NDMAX];
        var cb = new float[2 * NDMAX];
        var cd = new float[2 * NN * NSS];
        var bm = new float[3 * 2 * NN];
        var llra = new float[2 * ND];
        var llrb = new float[2 * ND];
        var llrc = new float[2 * ND];
        var llrd = new float[2 * ND];
        var llr = new float[2 * ND];
        var apmask = new byte[2 * ND];
        var m91 = new byte[91];
        var cw = new byte[2 * ND];
        var m77 = new byte[77];
        var itone = new int[NN];

        int ndecodes = 0, nd1 = 0, nharderror = -1;
        float smax = 0, smax1 = 0;
        for (int isp = 1; isp <= nsp; isp++)
        {
            if (isp == 2)
            {
                if (ndecodes == 0) break;
                nd1 = ndecodes;
            }
            else if (isp == 3)
            {
                if (ndecodes - nd1 == 0) break;
            }
            Array.Clear(candidate);
            int ncand = GetCandidates4(dd, fa, fb, syncmin, nfqso, MAXCAND, savg, candidate, sbase);
            bool dobigfft = true;
            for (int icand = 0; icand < ncand; icand++)
            {
                float f0 = candidate[2 * icand];
                float snr = candidate[2 * icand + 1] - 1.0f;
                Downsample(dd, dobigfft, f0, cd2);
                dobigfft = false;
                float sum2 = 0f;
                for (int i = 0; i < NDMAX; i++)
                {
                    float re = cd2[2 * i], im = cd2[2 * i + 1];
                    sum2 = sum2 + (re * re - im * -im);
                }
                sum2 = sum2 / ((float)NMAX / NDOWN);
                if (sum2 > 0.0f)
                {
                    float sq = MathF.Sqrt(sum2);
                    for (int i = 0; i < 2 * NDMAX; i++) cd2[i] = cd2[i] / sq;
                }

                int ibest = -1, idfbest = 0;
                for (int iseg = 1; iseg <= 3; iseg++)
                {
                    for (int isync = 1; isync <= 2; isync++)
                    {
                        int idfmin, idfmax, idfstp, ibmin, ibmax, ibstp;
                        if (isync == 1)
                        {
                            idfmin = -12; idfmax = 12; idfstp = 3;
                            ibmin = -344; ibmax = 1012;
                            if (iseg == 1) { ibmin = 108; ibmax = 560; }
                            else if (iseg == 2) { smax1 = smax; ibmin = 560; ibmax = 1012; }
                            else { ibmin = -344; ibmax = 108; }
                            ibstp = 4;
                        }
                        else
                        {
                            idfmin = idfbest - 4; idfmax = idfbest + 4; idfstp = 1;
                            ibmin = ibest - 5; ibmax = ibest + 5; ibstp = 1;
                        }
                        ibest = -1; idfbest = 0; smax = -99.0f;
                        for (int idf = idfmin; idf <= idfmax; idf += idfstp)
                        {
                            var tw = CTwk2[idf + 16];
                            for (int istart = ibmin; istart <= ibmax; istart += ibstp)
                            {
                                float sync = Sync4d(cd2, istart, tw);
                                if (sync > smax) { smax = sync; ibest = istart; idfbest = idf; }
                            }
                        }
                    }
                    if (iseg == 1) smax1 = smax;
                    if (smax < 1.2f) continue;
                    if (iseg > 1 && smax < smax1) continue;
                    float f1 = f0 + idfbest;
                    if (f1 <= 10.0f || f1 >= 4990.0f) continue;
                    Downsample(dd, dobigfft, f1, cb);
                    float s2 = 0f;
                    for (int i = 0; i < NDMAX; i++)
                    {
                        float a = Crt.CAbs(cb[2 * i], cb[2 * i + 1]);
                        s2 = s2 + a * a;
                    }
                    s2 = s2 / ((float)NSS * NN);
                    if (s2 > 0.0f)
                    {
                        float sq = MathF.Sqrt(s2);
                        for (int i = 0; i < 2 * NDMAX; i++) cb[i] = cb[i] / sq;
                    }
                    Array.Clear(cd);
                    if (ibest >= 0)
                    {
                        int it = Math.Min(NDMAX - 1, ibest + NN * NSS - 1);
                        int np = it - ibest + 1;
                        Array.Copy(cb, 2 * ibest, cd, 0, 2 * np);
                    }
                    else
                    {
                        Array.Copy(cb, 0, cd, 2 * -ibest, 2 * (NN * NSS + 2 * ibest));
                    }
                    if (Bitmetrics(cd, bm)) continue;
                    int nsq = 0;
                    int[] st = [0, 66, 132, 198];
                    for (int q = 0; q < 4; q++)
                        for (int i = 0; i < 8; i++)
                            if ((bm[st[q] + i] >= 0 ? 1 : 0) == SyncBits[q][i]) nsq++;
                    if (nsq < 20) continue;

                    const float scalefac = 2.83f;
                    FillLlr(bm, 0, llra, scalefac);
                    FillLlr(bm, 2 * NN, llrb, scalefac);
                    FillLlr(bm, 4 * NN, llrc, scalefac);
                    float amax = 0f;
                    bool first = true;
                    foreach (float v in llra) { float a = MathF.Abs(v); if (first || a > amax) { amax = a; first = false; } }
                    float apmag = amax * 1.1f;
                    int npasses = 3 + NapPasses[nqso];
                    if (o.ApCqOnly) npasses = 4;
                    if (ndepth == 1) npasses = 3;
                    if (ncontest >= 6) npasses = 3;
                    const int napwid = 50;
                    int iaptype = 0;
                    for (int ipass = 1; ipass <= npasses; ipass++)
                    {
                        if (ipass == 1) llra.CopyTo(llr);
                        if (ipass == 2) llrb.CopyTo(llr);
                        if (ipass == 3) llrc.CopyTo(llr);
                        if (ipass <= 3) { Array.Clear(apmask); iaptype = 0; }
                        if (ipass > 3)
                        {
                            llrc.CopyTo(llrd);
                            iaptype = NapTypes[nqso, ipass - 4];
                            if (o.ApCqOnly) iaptype = 1;
                            if (ncontest <= 5 && iaptype >= 3 && MathF.Abs(f1 - nfqso) > napwid) continue;
                            if (iaptype >= 2 && _apbits[0] > 1) continue;
                            if (iaptype >= 3 && _apbits[29] > 1) continue;
                            if (iaptype == 1)
                            {
                                Array.Clear(apmask);
                                for (int i = 0; i < 29; i++) apmask[i] = 1;
                                int[]? m = ncontest switch { 0 => Mcq, 1 => McqTest, 2 => McqTest, 3 => McqFd, 4 => McqRu, 5 => McqWw, _ => null };
                                if (m != null) for (int i = 0; i < 29; i++) llrd[i] = apmag * m[i];
                            }
                            if (iaptype == 2)
                            {
                                Array.Clear(apmask);
                                if (ncontest == 0 || ncontest == 1 || ncontest == 5)
                                { for (int i = 0; i < 29; i++) { apmask[i] = 1; llrd[i] = apmag * _apbits[i]; } }
                                else if (ncontest == 2 || ncontest == 3)
                                { for (int i = 0; i < 28; i++) { apmask[i] = 1; llrd[i] = apmag * _apbits[i]; } }
                                else if (ncontest == 4)
                                { for (int i = 1; i < 29; i++) { apmask[i] = 1; llrd[i] = apmag * _apmyRu[i - 1]; } }
                            }
                            if (iaptype == 3)
                            {
                                Array.Clear(apmask);
                                if (ncontest == 0 || ncontest == 1 || ncontest == 2 || ncontest == 5)
                                { for (int i = 0; i < 58; i++) { apmask[i] = 1; llrd[i] = apmag * _apbits[i]; } }
                                else if (ncontest == 3)
                                {
                                    for (int i = 0; i < 56; i++) apmask[i] = 1;
                                    for (int i = 0; i < 28; i++) llrd[i] = apmag * _apbits[i];
                                    for (int i = 28; i < 56; i++) llrd[i] = apmag * _aphisFd[i - 28];
                                }
                                else if (ncontest == 4)
                                {
                                    for (int i = 1; i < 57; i++) apmask[i] = 1;
                                    for (int i = 1; i < 29; i++) llrd[i] = apmag * _apmyRu[i - 1];
                                    for (int i = 29; i < 57; i++) llrd[i] = apmag * _apbits[i];
                                }
                            }
                            if (iaptype == 4 || iaptype == 5 || iaptype == 6)
                            {
                                Array.Clear(apmask);
                                if (ncontest <= 5)
                                {
                                    for (int i = 0; i < 77; i++) apmask[i] = 1;
                                    if (iaptype == 6) for (int i = 0; i < 77; i++) llrd[i] = apmag * _apbits[i];
                                }
                            }
                            llrd.CopyTo(llr);
                        }

                        int maxosd = 2;
                        if (MathF.Abs(nfqso - f1) <= napwid) maxosd = 3;
                        if (!doosd) maxosd = -1;
                        var res = _ldpc.Decode(llr, 91, maxosd, 2, apmask, m91, cw);
                        nharderror = res.HardErrors;
                        float dmin = res.Dmin;
                        int sumBits = 0;
                        for (int i = 0; i < 77; i++) { m77[i] = m91[i]; sumBits += m91[i]; }
                        if (sumBits == 0) continue;
                        if (nharderror >= 0)
                        {
                            var chars = new char[77];
                            for (int i = 0; i < 77; i++) { m77[i] = (byte)((m77[i] + Ft4Tones.Rvec[i]) % 2); chars[i] = (char)('0' + m77[i]); }
                            string message = Packer.Unpack77(new string(chars), 1, out bool ok);
                            if (!ok) break;
                            if (dosubtract)
                            {
                                Ft4Tones.FromMessageBits(m77, itone);
                                float dts = ibest / 666.67f;
                                Subtract(dd, itone, f1, dts);
                            }
                            if (decodes.Contains(message)) break;
                            ndecodes++;
                            decodes.Add(message);
                            float xsnr = snr > 0.0f ? 10 * Crt.Log10f(snr) - 14.8f : -21.0f;
                            int nsnr = F.NInt(MathF.Max(-21.0f, xsnr));
                            float xdt = ibest / 666.67f - 0.5f;
                            float qual = 1.0f - (nharderror + dmin) / 60.0f;
                            result.Add(new Ft8Decode(nsnr, xdt, f1, smax, iaptype, qual, message));
                            break;
                        }
                    }
                    if (nharderror >= 0) break;
                }
            }
        }
        return result;
    }

    private static void FillLlr(float[] bm, int col, float[] llr, float scale)
    {
        for (int i = 0; i < 58; i++)
        {
            llr[i] = scale * bm[col + 8 + i];
            llr[58 + i] = scale * bm[col + 74 + i];
            llr[116 + i] = scale * bm[col + 140 + i];
        }
    }

    /// <summary>Bit a priori (apbits, apmy_ru, aphis_fd) quando cambiano i nominativi.</summary>
    private void UpdateApBits(string mycall, string hiscall)
    {
        if (mycall == _mycall0 && hiscall == _hiscall0) return;
        Array.Clear(_apbits);
        _apbits[0] = 99;
        _apbits[29] = 99;
        Array.Clear(_apmyRu);
        Array.Clear(_aphisFd);
        if (F.LenTrim(mycall) >= 3)
        {
            bool nohiscall = false;
            string h = hiscall;
            if (F.LenTrim(h) < 3) { h = mycall; nohiscall = true; }
            string message = F.Fix(F.Trim(mycall) + " " + F.Trim(h) + " RR73", 37);
            int i3 = -1, n3 = -1;
            string c77 = Packer.Pack77(message, ref i3, ref n3);
            string sent = Packer.Unpack77(c77, 1, out bool ok);
            if (i3 == 1 && message == F.Fix(sent, 37) && ok)
            {
                var m = new byte[77];
                for (int i = 0; i < 77; i++) m[i] = (byte)(c77[i] == '1' ? 1 : 0);
                for (int i = 0; i < 28; i++)
                {
                    _apmyRu[i] = 2 * ((m[i] + Ft4Tones.Rvec[i + 1]) % 2) - 1;
                    _aphisFd[i] = 2 * ((m[29 + i] + Ft4Tones.Rvec[28 + i]) % 2) - 1;
                }
                for (int i = 0; i < 77; i++) m[i] = (byte)((m[i] + Ft4Tones.Rvec[i]) % 2);
                var cwb = new byte[Ldpc174_91.N];
                Ldpc174_91.Encode(m, cwb);
                for (int i = 0; i < 2 * ND; i++) _apbits[i] = 2 * cwb[i] - 1;
                if (nohiscall) _apbits[29] = 99;
            }
        }
        _mycall0 = mycall;
        _hiscall0 = hiscall;
    }

    public void Dispose()
    {
        _fft1.Dispose();
        _big.Dispose();
        _c1.Dispose();
        _sym.Dispose();
        _cfilt.Dispose();
    }
}

internal static partial class Crt
{
    [LibraryImport("ucrtbase", EntryPoint = "powf")]
    [SuppressGCTransition]
    public static partial float Powf(float x, float y);

    [LibraryImport("ucrtbase", EntryPoint = "log10f")]
    [SuppressGCTransition]
    public static partial float Log10f(float x);
}
