using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>
/// Decodifica JT9 come la passa jt9_decode al callback di decoder.f90 (Dt in secondi rispetto
/// all'inizio nominale, Freq in Hz, Drift in passi di 1500/2048 Hz, Message di 22 caratteri).
/// </summary>
public readonly record struct Jt9Decode(float Sync, int Snr, float Dt, float Freq, int Drift, string Message)
{
    /// <summary>Riga come la stampa jt9 (formato 1000 di jt9_decoded): "hhmm snr  dt freq @  messaggio".</summary>
    public string ConsoleLine(int nutc) =>
        FormattableString.Invariant($"{nutc:0000}{Snr,4}{Dt,5:F1}{(int)MathF.Round(Freq, MidpointRounding.AwayFromZero),5} @  {Message}").TrimEnd();
}

/// <summary>
/// Port in C# del decoder JT9 (sottomodo A) di WSJT-X 3.0.2: symspec chiamato come la GUI ogni
/// mezzo simbolo, jt9_decode (due giri: frequenza RX e banda), sync9, softsym (downsam9, peakdt9,
/// afc9 con fchisq e shft, twkfreq, symspec2, chkss2, interleave9) e jt9fano/fano232, identico al
/// bit alla DLL compilata dai sorgenti originali, compreso lo stato SAVE di fchisq. Non e'
/// thread-safe: un'istanza per thread.
/// </summary>
public sealed class Jt9Decoder : IDisposable
{
    public const int NsMax = 6827;
    private const int Nfft3 = 16384, HalfSym = 3456, NRows = 184;
    private const int Nfft1 = 653184, Nfft2 = 1512, Nz3 = 1360;
    private const int Nsps8 = 864, Nspsd = 16;

    private static readonly float[] W3 = NuttallWindow(Nfft3);

    private readonly float[] _ss = new float[NRows * NsMax];   // ss(184, NSMAX)
    private readonly float[] _savg = new float[NsMax];
    private readonly FftwR2C _fft3 = new(Nfft3);
    private readonly FftwOutOfPlace _fft1 = new(Nfft1, true, -1, Fftw.EstimatePatient);
    private readonly FftwC2C _fft2 = new(Nfft2, +1);
    private readonly float[] _s5000 = new float[5000];

    // fchisq (SAVE)
    private float _fa1 = 99f, _fa2 = 99f, _fa3 = 99f;
    private readonly float[] _c4 = new float[2 * Nz3];

    private readonly float[] _ccfred = new float[NsMax];
    private readonly float[] _red2 = new float[NsMax];
    private readonly float[] _tmp = new float[NsMax];

    public void Dispose()
    {
        _fft3.Dispose(); _fft1.Dispose(); _fft2.Dispose();
    }

    private static float[] NuttallWindow(int n)
    {
        float pi = 4.0f * 0.785398185f;   // 4*atan(1.0)
        const float a0 = 0.3635819f, a1 = -0.4891775f, a2 = 0.1365995f, a3 = -0.0106411f;
        var w = new float[n];
        for (int i = 1; i <= n; i++)
        {
            float k = i - 1;
            w[i - 1] = a0 + a1 * Crt.Cosf(2 * pi * k / n) + a2 * Crt.Cosf(4 * pi * k / n) + a3 * Crt.Cosf(6 * pi * k / n);
        }
        return w;
    }

    /// <summary>
    /// Decodifica un periodo di 60 s a 12000 Hz (si usano i primi nhsym*3456 campioni, il resto vale 0).
    /// </summary>
    public List<Jt9Decode> Decode(ReadOnlySpan<short> iwave, Jt9Options o)
    {
        if (o.SubMode != 0) throw new NotSupportedException("JT9: sono supportati solo JT9A (sottomodi B..H con decode9w no)");
        int nhsym = Math.Clamp(o.NHSym, 1, NRows);
        int npts8 = nhsym * 6912 / 16;
        int need = Math.Max(8 * npts8, nhsym * HalfSym);
        var id2 = new short[need];
        iwave[..Math.Min(iwave.Length, need)].CopyTo(id2);
        Symspec(id2, nhsym, o.LowSidelobes);
        var list = new List<Jt9Decode>();
        DecodeCore(id2, npts8, o, nhsym, list);
        return list;
    }

    // =====================================================================================
    // symspec (solo la parte che serve al decoder: ss e savg)
    // =====================================================================================
    private void Symspec(short[] id2, int nhsym, bool lowSidelobes)
    {
        Array.Clear(_ss);
        var ssum = new float[NsMax];
        var xc = _fft3.Data;
        const float fac0 = 0.1f;
        const float fac = 1.0f / Nfft3 * (1.0f / Nfft3);
        int iz = NsMax;   // min(NSMAX, nint(5000/df3))
        for (int ihsym = 1; ihsym <= nhsym; ihsym++)
        {
            int ja = HalfSym * ihsym;
            for (int i = 0; i < Nfft3; i++)
            {
                int j = ja + i - (Nfft3 - 1);
                xc[i] = j >= 1 && j <= id2.Length ? fac0 * id2[j - 1] : 0f;
            }
            if (lowSidelobes) for (int i = 0; i < Nfft3; i++) xc[i] = W3[i] * xc[i];
            _fft3.Execute();
            for (int i = 1; i <= iz; i++)
            {
                float re = xc[2 * (i - 1)], im = xc[2 * (i - 1) + 1];
                float sx = fac * (re * re + im * im);
                _ss[ihsym - 1 + NRows * (i - 1)] = sx;
                ssum[i - 1] += sx;
            }
        }
        for (int i = 0; i < NsMax; i++) _savg[i] = ssum[i] / nhsym;
    }

    // =====================================================================================
    // jt9_decode%decode (nmode 9, sottomodo A)
    // =====================================================================================
    private void DecodeCore(short[] id2, int npts8, Jt9Options o, int nzhsym, List<Jt9Decode> list)
    {
        const int nsps = 6912;
        const float df3 = 1500.0f / 2048.0f;
        float tstep = 0.5f * nsps / 12000.0f;
        var done = new bool[NsMax + 1];
        var ccfok = new bool[NsMax + 1];
        int nf0 = 0, nf1 = o.Nfa;
        int ia = Math.Max(1, F.NInt((nf1 - nf0) / df3));
        int ib = Math.Min(NsMax, F.NInt((o.Nfb - nf0) / df3));
        int lag1 = -(int)(2.5f / tstep + 0.9999f);
        int lag2 = (int)(5.0f / tstep + 0.9999f);
        Sync9(nzhsym, lag1, lag2, ia, ib, _ccfred, _red2);
        bool newdat = true;

        const float df8 = 1500.0f / (Nsps8);
        float dblim = Db(864.0f / Nsps8) - 26.2f;
        int ia1 = 1, ib1 = 1;
        Span<sbyte> soft = stackalloc sbyte[207];
        for (int nqd = 1; nqd >= 0; nqd--)
        {
            int limit = 5000;
            float ccflim = 3.0f, red2lim = 1.6f;   // schklim di jt9_decode non e' usato
            if ((o.Depth & 7) == 2) { limit = 10000; ccflim = 2.7f; }
            if ((o.Depth & 7) == 3 || nqd == 1) { limit = 30000; ccflim = 2.5f; }
            if (o.Again) { limit = 100000; ccflim = 2.4f; }
            Array.Clear(ccfok);
            if (nqd == 1)
            {
                int nfa1 = o.NfQso - o.Ntol, nfb1 = o.NfQso + o.Ntol;
                ia = Math.Max(1, F.NInt((nfa1 - nf0) / df3));
                ib = Math.Min(NsMax, F.NInt((nfb1 - nf0) / df3));
                for (int i = ia; i <= ib; i++) ccfok[i] = _ccfred[i - 1] > ccflim - 2.0f && _red2[i - 1] > red2lim - 1.0f;
                ia1 = ia; ib1 = ib;
            }
            else
            {
                ia = Math.Max(1, F.NInt((nf1 - nf0) / df3));
                ib = Math.Min(NsMax, F.NInt((o.Nfb - nf0) / df3));
                for (int i = ia; i <= ib; i++) ccfok[i] = _ccfred[i - 1] > ccflim && _red2[i - 1] > red2lim;
                for (int i = ia1; i <= ib1; i++) ccfok[i] = false;
            }
            float fgood = 0f;
            for (int i = ia; i <= ib; i++)
            {
                if (done[i] || !ccfok[i]) continue;
                float f = (i - 1) * df3;
                if (nqd == 1 || (_ccfred[i - 1] >= ccflim && MathF.Abs(f - fgood) > 10.0f * df8))
                {
                    float fpk = nf0 + df3 * (i - 1);
                    Softsym(id2, npts8, ref newdat, fpk, out float syncpk, out float snrdb, out float xdt, out float freq, out float drift,
                        out _, out float schk, soft);
                    float sync = (syncpk + 1) / 4.0f;
                    if (nqd == 1 && (sync < 0.5f || schk < 1.0f)) continue;
                    if (nqd != 1 && (sync < 1.0f || schk < 1.5f)) continue;
                    string msg = Jt9Codec.Jt9Fano(soft, limit, out _);
                    if (sync < 0.0f || snrdb < dblim - 2.0f) sync = 0.0f;
                    int nsnr = F.NInt(snrdb);
                    int ndrift = F.NInt(drift / df3);
                    if (msg != Blank22)
                    {
                        list.Add(new Jt9Decode(sync, nsnr, xdt, freq, ndrift, msg));
                        int iaa = Math.Max(1, i - 1), ibb = Math.Min(NsMax, i + 22);
                        fgood = f;
                        for (int q = iaa; q <= ibb; q++) { ccfok[q] = false; done[q] = true; }
                    }
                }
            }
            if (o.Again) break;
        }
    }

    private static readonly string Blank22 = new(' ', 22);

    private static float Db(float x) => x > 1.259e-10f ? 10.0f * Crt.Log10f(x) : -99.0f;

    // =====================================================================================
    // sync9
    // =====================================================================================
    private static readonly float[] Smo = BuildSmo();   // smo(-5:25)

    private static float[] BuildSmo()
    {
        var s = new float[31];
        for (int j = 0; j <= 20; j++) s[j + 5] = 1.0f / 21.0f;
        float v = -(1.0f / 21.0f) * (21.0f / 10.0f);
        for (int j = -5; j <= -1; j++) s[j + 5] = v;
        for (int j = 21; j <= 25; j++) s[j + 5] = v;
        return s;
    }

    private int Sync9(int nzhsym, int lag1, int lag2, int ia, int ib, float[] ccfred, float[] red2)
    {
        var ii2 = Jt9Codec.II2;
        var ss1 = new float[NRows];
        var tmp = new float[NRows];
        int ipk = 0, ipkbest = 0;
        float sbest = 0f;
        Array.Clear(ccfred);
        for (int i = ia; i <= ib; i++)
        {
            int col = NRows * (i - 1);
            Array.Copy(_ss, col, ss1, 0, NRows);
            float xmed = PctileSel(ss1, 0, nzhsym, 40, tmp);
            for (int j = 0; j < NRows; j++) ss1[j] = ss1[j] / xmed - 1.0f;
            for (int j = 0; j < nzhsym; j++) if (ss1[j] > 3.0f) ss1[j] = 3.0f;
            float sbase = PctileSel(ss1, 0, nzhsym, 45, tmp);
            for (int j = 0; j < NRows; j++) ss1[j] = ss1[j] - sbase;
            float smax = 0f;
            for (int lag = lag1; lag <= lag2; lag++)
            {
                float sum1 = 0f;
                for (int j = 0; j < 16; j++)
                {
                    int k = ii2[j] + lag;
                    if (k >= 1 && k <= nzhsym) sum1 = sum1 + ss1[k - 1];
                }
                if (sum1 > smax) { smax = sum1; ipk = i; }
            }
            ccfred[i - 1] = smax;
            if (smax > sbest) { sbest = smax; ipkbest = ipk; }
        }
        float xm = PctileSel(ccfred, ia - 1, ib - ia + 1, 50, _tmp);
        if (xm <= 0.0f) xm = 1.0f;
        for (int i = 0; i < NsMax; i++) ccfred[i] = 2.0f * ccfred[i] / xm;

        var savg = new float[NsMax];
        for (int j = 1; j <= nzhsym; j++)
            for (int i = ia; i <= ib; i++) savg[i - 1] = savg[i - 1] + _ss[j - 1 + NRows * (i - 1)];
        for (int i = ia; i <= ib; i++) savg[i - 1] = savg[i - 1] / nzhsym;
        var savg2 = new float[NsMax];
        var sq = new float[NsMax];
        for (int i = ia; i <= ib; i++)
        {
            float sm = 0f;
            for (int j = -5; j <= 25; j++)
                if (i + j >= 1 && i + j < NsMax) sm = sm + Smo[j + 5] * savg[i + j - 1];
            savg2[i - 1] = sm;
            sq[i - 1] = sm * sm;
        }
        float sq0 = PctileSel(sq, ia - 1, ib - ia + 1, 20, _tmp);
        float rms = MathF.Sqrt(sq0);
        for (int i = ia; i <= ib; i++) savg2[i - 1] = savg2[i - 1] / (5.0f * rms);
        Array.Clear(red2);
        for (int i = ia + 11; i <= ib - 10; i++)
        {
            float rf = MathF.Max(savg2[i - 11], savg2[i + 9]);
            float r = savg2[i - 1] - rf;
            if (r < -99.0f) r = -99.0f;
            if (r > 99.0f) r = 99.0f;
            red2[i - 1] = r;
        }
        return ipkbest;
    }

    /// <summary>pctile (ordinamento shell) come k-esimo valore per selezione; con NaN via originale.</summary>
    private static float PctileSel(float[] src, int ja, int npts, int npct, float[] scratch)
    {
        if (npts <= 0) return SpectrumBaseline.Pctile(src, ja, npts, npct);
        int j = F.NInt(npts * 0.01f * npct);
        if (j < 1) j = 1;
        if (j > npts) j = npts;
        var t = scratch.Length >= npts ? scratch : new float[npts];
        for (int i = 0; i < npts; i++)
        {
            float v = src[ja + i];
            if (float.IsNaN(v)) return SpectrumBaseline.Pctile(src, ja, npts, npct);
            t[i] = v;
        }
        int k = j - 1, lo = 0, hi = npts - 1;
        while (lo < hi)
        {
            float pivot = t[(lo + hi) >>> 1];
            int a = lo, b = hi;
            while (a <= b)
            {
                while (t[a] < pivot) a++;
                while (t[b] > pivot) b--;
                if (a <= b) { (t[a], t[b]) = (t[b], t[a]); a++; b--; }
            }
            if (k <= b) hi = b;
            else if (k >= a) lo = a;
            else break;
        }
        return t[k];
    }

    // =====================================================================================
    // softsym = downsam9 + peakdt9 + afc9 + twkfreq + symspec2 + interleave9
    // =====================================================================================
    private readonly float[] _c2 = new float[2 * Nfft2];
    private readonly float[] _c3 = new float[2 * Nz3];
    private readonly float[] _c5 = new float[2 * Nz3];
    private readonly float[] _p = new float[3301];

    private void Softsym(short[] id2, int npts8, ref bool newdat, float fpk, out float syncpk, out float snrdb, out float xdt,
        out float freq, out float drift, out float a3, out float schk, Span<sbyte> soft)
    {
        const int ndown = Nsps8 / Nspsd;
        Downsam9(id2, npts8, ref newdat, fpk, _c2);
        Peakdt9(_c2, _c3, out xdt);
        float fsample = 1500.0f / ndown;
        Span<float> a = stackalloc float[3];
        a.Clear();
        Afc9(_c3, fsample, a, out syncpk);
        freq = fpk - a[0];
        drift = -2.0f * a[1];
        a3 = a[2];
        a[2] = 0f;
        Twkfreq(_c3, _c5, Nz3, fsample, a);
        Span<sbyte> scr = stackalloc sbyte[207];
        Symspec2(_c5, fsample, out snrdb, out schk, scr);
        Jt9Codec.Interleave9(scr, -1, soft);
    }

    private void Downsam9(short[] id2, int npts8, ref bool newdat, float fpk, float[] c2)
    {
        const float df1 = 12000.0f / Nfft1;
        int npts = 8 * npts8;
        if (npts > Nfft1) npts = Nfft1;
        var c1 = _fft1.Out;
        if (newdat)
        {
            var x1 = _fft1.In;
            for (int i = 0; i < npts; i++) x1[i] = id2[i];
            x1[npts..].Clear();
            _fft1.Execute();
            int nadd = (int)(1.0f / df1);
            for (int i = 1; i <= 5000; i++)
            {
                int j = (int)((i - 1) / df1);
                float s = 0f;
                for (int n = 1; n <= nadd; n++)
                {
                    j++;
                    float re = c1[2 * j], im = c1[2 * j + 1];
                    s = s + re * re + im * im;
                }
                _s5000[i - 1] = s;
            }
            newdat = false;
        }
        const int nh2 = Nfft2 / 2;
        int nf = F.NInt(fpk);
        int i0 = (int)(fpk / df1);
        const int nw = 100;
        int ia = Math.Max(1, nf - nw), ib = Math.Min(5000, nf + nw);
        float avenoise = PctileSel(_s5000, ia - 1, ib - ia + 1, 40, _tmp);
        float fac = MathF.Sqrt(1.0f / avenoise);
        var c = _fft2.Data;
        for (int i = 0; i < Nfft2; i++)
        {
            int j = i0 + i;
            if (i > nh2) j -= Nfft2;
            c[2 * i] = fac * c1[2 * j];
            c[2 * i + 1] = fac * c1[2 * j + 1];
        }
        _fft2.Execute();
        c.CopyTo(c2);
    }

    private void Peakdt9(float[] c2, float[] c3, out float xdt)
    {
        var p = _p;
        Array.Clear(p);
        const int i0 = 5 * Nspsd;
        for (int i = 0; i < Nfft2; i++)
        {
            float zr = 0f, zi = 0f;
            for (int k = Math.Max(i - (Nspsd - 1), 0); k <= i; k++) { zr += c2[2 * k]; zi += c2[2 * k + 1]; }
            zr = 1.0e-3f * zr; zi = 1.0e-3f * zi;
            p[i0 + i] = zr * zr + zi * zi;
        }
        const int lag0 = 123, lag1 = 39, lag2 = 291;   // getlags(864)
        float tsymbol = Nsps8 / 1500.0f;
        float dtlag = tsymbol / Nspsd;
        float smax = 0f;
        int lagpk = 0;
        var isync = Jt9Codec.ISync;
        for (int lag = lag1; lag <= lag2; lag++)
        {
            float sum0 = 0f, sum1 = 0f;
            int j = -Nspsd;
            for (int i = 1; i <= 85; i++)
            {
                j += Nspsd;
                if (isync[i - 1] == 1) sum1 = sum1 + p[j + lag];
                else sum0 = sum0 + p[j + lag];
            }
            float ss = (sum1 / 16.0f) / (sum0 / 69.0f) - 1.0f;
            if (ss > smax) { smax = ss; lagpk = lag; }
        }
        xdt = (lagpk - lag0) * dtlag;
        for (int i = 0; i < Nz3; i++)
        {
            int j = i + lagpk - i0 - Nspsd + 1;
            if (j >= 0 && j < Nfft2) { c3[2 * i] = c2[2 * j]; c3[2 * i + 1] = c2[2 * j + 1]; }
            else { c3[2 * i] = 0f; c3[2 * i + 1] = 0f; }
        }
    }

    private readonly float[] _c3w = new float[2 * Nz3];

    private void Afc9(float[] c3a, float fsample, Span<float> a, out float syncpk)
    {
        Span<float> deltaa = [1.736f, 1.736f, 1.0f];
        a[0] = 0f; a[1] = 0f; a[2] = 0f;
        const int nterms = 3;
        float chisqr = 0f, chisqr0 = 1.0e6f;
        var c3 = _c3w;
        Array.Copy(c3a, c3, 2 * Nz3);
        float a3 = a[2];
        for (int iter = 1; iter <= 4; iter++)
        {
            for (int j = 0; j < nterms; j++)
            {
                if (a[2] != a3) Shft(c3a, a[2], ref a3, c3);
                float chisq1 = Fchisq(c3, Nz3, fsample, a);
                float fn = 0f;
                float delta = deltaa[j];
                float chisq2;
                do
                {
                    a[j] = a[j] + delta;
                    if (a[2] != a3) Shft(c3a, a[2], ref a3, c3);
                    chisq2 = Fchisq(c3, Nz3, fsample, a);
                } while (chisq2 == chisq1);
                if (chisq2 > chisq1)
                {
                    delta = -delta;
                    a[j] = a[j] + delta;
                    (chisq1, chisq2) = (chisq2, chisq1);
                }
                float chisq3;
                while (true)
                {
                    fn = fn + 1.0f;
                    a[j] = a[j] + delta;
                    if (a[2] != a3) Shft(c3a, a[2], ref a3, c3);
                    chisq3 = Fchisq(c3, Nz3, fsample, a);
                    if (chisq3 < chisq2) { chisq1 = chisq2; chisq2 = chisq3; continue; }
                    break;
                }
                delta = delta * (1.0f / (1.0f + (chisq1 - chisq2) / (chisq3 - chisq2)) + 0.5f);
                a[j] = a[j] - delta;
                if (j < 2) deltaa[j] = deltaa[j] * fn / 3.0f;
            }
            if (a[2] != a3) Shft(c3a, a[2], ref a3, c3);
            chisqr = Fchisq(c3, Nz3, fsample, a);
            if (chisqr / chisqr0 > 0.99f) break;
            chisqr0 = chisqr;
        }
        syncpk = -chisqr;
        Array.Copy(c3, c3a, 2 * Nz3);
    }

    /// <summary>shft di afc9.f90: c3 = cshift(c3a, nint(a3)); con n &gt; 0 coda a zero (con n &lt; 0 nulla, come in WSJT-X).</summary>
    private static void Shft(float[] c3a, float a3a, ref float a3, float[] c3)
    {
        a3 = a3a;
        int n = F.NInt(a3);
        for (int i = 0; i < Nz3; i++)
        {
            int k = ((i + n) % Nz3 + Nz3) % Nz3;
            c3[2 * i] = c3a[2 * k]; c3[2 * i + 1] = c3a[2 * k + 1];
        }
        if (n > 0) for (int i = Nz3 - n; i < Nz3; i++) { c3[2 * i] = 0f; c3[2 * i + 1] = 0f; }
    }

    private float Fchisq(float[] c3, int npts, float fsample, ReadOnlySpan<float> a)
    {
        if (a[0] != _fa1 || a[1] != _fa2 || a[2] != _fa3)
        {
            _fa1 = a[0]; _fa2 = a[1]; _fa3 = a[2];
            Twkfreq(c3, _c4, npts, fsample, a);
        }
        var isync = Jt9Codec.ISync;
        float sum1 = 0f, sum0 = 0f;
        int k = -1;
        for (int i = 1; i <= 85; i++)
        {
            float zr = 0f, zi = 0f;
            for (int j = 1; j <= Nspsd; j++)
            {
                k++;
                zr += _c4[2 * k]; zi += _c4[2 * k + 1];
            }
            float pp = zr * zr + zi * zi;
            if (isync[i - 1] == 1) sum1 = sum1 + pp; else sum0 = sum0 + pp;
        }
        float sync4993 = sum1 / 10000.0f;
        return -sync4993;
    }

    /// <summary>twkfreq.f90: c4 = c3 * exp(i*fase(a)), cos/sin a ogni campione.</summary>
    private static void Twkfreq(float[] c3, float[] c4, int npts, float fsample, ReadOnlySpan<float> a)
    {
        const float twopi = 6.283185307f;
        float wr = 1.0f, wi = 0f;
        float x0 = 0.5f * (npts + 1);
        float s = 2.0f / npts;
        float w = twopi / fsample;
        for (int i = 1; i <= npts; i++)
        {
            float x = s * (i - x0);
            float p2 = 1.5f * x * x - 0.5f;
            float dphi = (a[0] + x * a[1] + p2 * a[2]) * w;
            float sr = Crt.Cosf(dphi), si = Crt.Sinf(dphi);
            float nwr = wr * sr - wi * si, nwi = wr * si + wi * sr;
            wr = nwr; wi = nwi;
            float cr = c3[2 * (i - 1)], ci = c3[2 * (i - 1) + 1];
            c4[2 * (i - 1)] = wr * cr - wi * ci;
            c4[2 * (i - 1) + 1] = wr * ci + wi * cr;
        }
    }

    private static void Symspec2(float[] c5, float fsample, out float snrdb, out float schk, Span<sbyte> scrambled)
    {
        const float scale = 10.0f;
        Span<float> aa = [-1500.0f / Nsps8, 0f, 0f];
        Span<float> ss2 = stackalloc float[9 * 85];   // ss2(0:8,85)
        Span<float> ss3 = stackalloc float[8 * 69];   // ss3(0:7,69)
        var isync = Jt9Codec.ISync;
        for (int i = 0; i <= 8; i++)
        {
            if (i >= 1) Twkfreq(c5, c5, Nz3, fsample, aa);
            int m = 0, k = -1;
            for (int j = 1; j <= 85; j++)
            {
                float zr = 0f, zi = 0f;
                for (int n = 1; n <= Nspsd; n++)
                {
                    k++;
                    zr += c5[2 * k]; zi += c5[2 * k + 1];
                }
                float v = zr * zr + zi * zi;
                ss2[i + 9 * (j - 1)] = v;
                if (i >= 1 && isync[j - 1] == 0)
                {
                    m++;
                    ss3[i - 1 + 8 * (m - 1)] = v;
                }
            }
        }
        // chkss2
        float tot = 0f;
        for (int q = 0; q < 9 * 85; q++) tot += ss2[q];
        float ave2 = tot / (9 * 85);
        float s1 = 0f;
        var ii = Jt9Codec.II;
        for (int q = 0; q < 16; q++)
        {
            int j = ii[q];
            if (j <= 85) s1 = s1 + (ss2[9 * (j - 1)] / ave2 - 1.0f);
        }
        schk = s1 / 16.0f;

        float ss = 0f, sig = 0f;
        for (int j = 0; j < 69; j++)
        {
            float smax = 0f;
            for (int i = 0; i <= 7; i++)
            {
                float v = ss3[i + 8 * j];
                smax = MathF.Max(smax, v);
                ss = ss + v;
            }
            sig = sig + smax;
            ss = ss - smax;
        }
        float ave = ss / (69 * 7);
        for (int q = 0; q < 8 * 69; q++) ss3[q] = ss3[q] / ave;
        sig = sig / 69.0f;
        float t = MathF.Max(1.0f, sig - 1.0f);
        snrdb = Db(t) - 61.3f;
        int kk = 0;
        for (int j = 0; j < 69; j++)
        {
            int b = 8 * j;
            for (int m = 2; m >= 0; m--)
            {
                float r1, r0;
                if (m == 2)
                {
                    r1 = Max4(ss3[b + 4], ss3[b + 5], ss3[b + 6], ss3[b + 7]);
                    r0 = Max4(ss3[b + 0], ss3[b + 1], ss3[b + 2], ss3[b + 3]);
                }
                else if (m == 1)
                {
                    r1 = Max4(ss3[b + 2], ss3[b + 3], ss3[b + 4], ss3[b + 5]);
                    r0 = Max4(ss3[b + 0], ss3[b + 1], ss3[b + 6], ss3[b + 7]);
                }
                else
                {
                    r1 = Max4(ss3[b + 1], ss3[b + 2], ss3[b + 4], ss3[b + 7]);
                    r0 = Max4(ss3[b + 0], ss3[b + 3], ss3[b + 5], ss3[b + 6]);
                }
                int i4 = F.NInt(scale * (r1 - r0));
                if (i4 < -127) i4 = -127;
                if (i4 > 127) i4 = 127;
                scrambled[kk++] = (sbyte)i4;
            }
        }
    }

    private static float Max4(float a, float b, float c, float d) => MathF.Max(MathF.Max(MathF.Max(a, b), c), d);

    // ---- accesso per le prove stadio per stadio
    internal void TestSymspec(short[] id2, int nhsym, bool lowSidelobes, float[] ss, float[] savg)
    {
        Symspec(id2, nhsym, lowSidelobes);
        Array.Copy(_ss, ss, _ss.Length);
        Array.Copy(_savg, savg, NsMax);
    }

    internal int TestSync9(int nzhsym, int lag1, int lag2, int ia, int ib, float[] ccfred, float[] red2) =>
        Sync9(nzhsym, lag1, lag2, ia, ib, ccfred, red2);

    internal void TestSoftsym(short[] id2, int npts8, bool newdat, float fpk, out float syncpk, out float snrdb, out float xdt,
        out float freq, out float drift, out float a3, out float schk, Span<sbyte> soft) =>
        Softsym(id2, npts8, ref newdat, fpk, out syncpk, out snrdb, out xdt, out freq, out drift, out a3, out schk, soft);
}
