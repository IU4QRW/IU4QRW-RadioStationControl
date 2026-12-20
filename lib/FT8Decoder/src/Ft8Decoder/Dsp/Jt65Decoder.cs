using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>
/// Decodifica JT65 come la passa jt65_decode al callback di decoder.f90: Dt e' gia' "dtx-1.0",
/// Freq e' nint(freq+a(1)), Message il messaggio character*22 (con gli spazi finali).
/// </summary>
public readonly record struct Jt65Decode(float Sync, int Snr, float Dt, int Freq, int Drift, int Flip, float Width,
    string Message, int Ft, int Qual, int Smo, int Sum, int MinSync)
{
    /// <summary>Riga come la stampa jt9 (formato 1010 di jt65_decoded in HF): "hhmm snr  dt freq # messaggio".</summary>
    public string ConsoleLine(int nutc) =>
        FormattableString.Invariant($"{nutc:0000}{Snr,4}{Dt,5:F1}{Freq,5} #  {Message}").TrimEnd();
}

/// <summary>
/// Port in C# del decoder JT65 di WSJT-X 3.0.2 (jt65_decode.f90, symspec65, flat65, sync65, xcor,
/// slope, decode65a, filbig, fil6521, afc65b, fchisq65, ccf2, twkfreq65, decode65b, extract,
/// demod64a, ftrsdap.c, decode_rs.c, subtract65), identico al bit alla DLL compilata dai sorgenti
/// originali. Riproduce anche lo stato che il Fortran conserva tra le chiamate (SAVE e COMMON).
/// Non e' thread-safe: un'istanza per thread. Funzioni VHF (+64), media (+16) e "deep search" (+32)
/// non sono supportate.
/// </summary>
public sealed class Jt65Decoder : IDisposable
{
    public const int NZMax = 60 * 12000;
    public const int NptsDecode = 52 * 12000;
    private const int NSZ = 3413, NFFT = 8192, MaxQSym = 552;
    private const int NFFT1 = 672000, NFFT2 = 77175, NH2 = 38587;
    private const int NMax8 = NZMax / 8;

    // ---- jt65_mod / setup65
    private static readonly float[] Pr = new float[126];
    private static readonly int[] Mdat = new int[126], Mdat2 = new int[126];
    private readonly int[] _param = new int[10];
    private readonly int[] _mrs = new int[63], _mrs2 = new int[63];
    private readonly float[] _s1 = new float[512 * 126];       // s1(-255:256,126)
    private readonly float[] _s3a = new float[64 * 63];
    private readonly float _width = 0f;   // width: assegnato solo dalla media VHF (non portata), sempre 0 in HF

    // ---- jt65_decode (SAVE)
    private readonly float[] _dd = new float[NZMax];
#pragma warning disable CS0414   // nsum serve solo alla media dei periodi VHF (non portata)
    private int _nsum;
#pragma warning restore CS0414

    // ---- symspec65 / refspec / sync
    private readonly float[] _ss = new float[MaxQSym * NSZ];   // ss(552,3413)
    private readonly float[] _savg = new float[NSZ];
    private readonly float[] _ref = new float[NSZ];
    private float _dfref;
    private float _thresh0;
    private readonly FftwR2C _fftSym = new(NFFT);

    // ---- filbig (SAVE)
    private readonly FftwR2C _fftBig = new(NFFT1);
    private readonly FftwC2C _fftSmall = new(NFFT2, -1);
    private readonly float[] _rfilt = new float[NFFT2];
    private double _dfBig;
    private bool _filbigFirst = true;

    // ---- decode65a (SAVE)
    private readonly float[] _cx = new float[2 * NMax8];
    private readonly float[] _cx1 = new float[2 * NMax8];
    private readonly float[] _c5x = new float[2 * (NMax8 / 4)];
    private readonly FftwC2C _fft512 = new(512, +1);

    // ---- fchisq65 / ccf2 (SAVE)
    private float _a1 = 99f, _a2 = 99f, _a3 = 99f;
    private readonly float[] _csx = new float[2 * (NMax8 + 1)];
    private readonly float[] _ssChi = new float[3000];
    private readonly float[] _ccf2 = new float[2 * 258 + 1];
    private int _ccf2Lagpk;
    private float _xlagpk;
    private float _afcDtmax;

    // ---- sync65 / xcor
    private int _lagmin;
    private int _lagpk0, _lagpk;

    // ---- extract / ftrsdap / decode_rs
    private readonly int[] _correct = new int[63];               // common/chansyms65
    private int _nhard;
    private readonly Jt65Codec.RsDecoder _rs = new();

    // ---- subtract65 (common/heap1)
    private const int NFFTSub = 564480;
    private readonly float[] _cref = new float[2 * NZMax];
    private readonly float[] _camp = new float[2 * NZMax];
    private readonly FftwC2C _fftCw = new(NFFTSub, -1);
    private readonly FftwC2C _fftCfilt = new(NFFTSub, -1, withOpposite: true);
    private bool _subFirst = true;

    static Jt65Decoder()
    {
        // setup65
        var nprc = Jt65Codec.Nprc;
        for (int i = 0; i < 126; i++) Pr[i] = 2 * nprc[i] - 1;
        int k = 0;
        for (int i = 1; i <= 126; i++) if (Pr[i - 1] < 0.0f) Mdat[k++] = i;
        k = 0;
        for (int i = 1; i <= 126; i++) if (Pr[i - 1] > 0.0f) Mdat2[k++] = i;
    }

    public void Dispose()
    {
        _fftSym.Dispose(); _fftBig.Dispose(); _fftSmall.Dispose(); _fft512.Dispose();
        _fftCw.Dispose(); _fftCfilt.Dispose();
    }

    /// <summary>
    /// Decodifica un periodo: iwave a 12000 Hz (si usano i primi 52*12000 campioni, il resto vale 0).
    /// newdat=false riusa i dati della chiamata precedente (come "Decode" ripetuto in WSJT-X).
    /// </summary>
    public List<Jt65Decode> Decode(ReadOnlySpan<short> iwave, Jt65Options o, int nutc, bool newdat = true)
    {
        if ((o.NExpDecode & 64) != 0 || (o.Depth & 48) != 0)
            throw new NotSupportedException("JT65: funzioni VHF, media e deep search non supportate");
        if (newdat)
        {
            int n = Math.Min(iwave.Length, NptsDecode);
            for (int i = 0; i < n; i++) _dd[i] = iwave[i];
            _dd.AsSpan(n, NptsDecode - n).Clear();
        }
        var list = new List<Jt65Decode>();
        DecodeCore(o, nutc, newdat, list);
        return list;
    }

    // =====================================================================================
    // jt65_decode%decode (ramo HF)
    // =====================================================================================
    private void DecodeCore(Jt65Options o, int nutc, bool newdat, List<Jt65Decode> list)
    {
        int npts = NptsDecode;
        var dd = (float[])_dd.Clone();                    // dd=dd0
        int ndecoded = 0, ndecoded0 = 0;
        bool singleDecode = (o.NExpDecode & 32) != 0 || o.Again;
        int nvec, npass;
        if (o.Depth == 1) { npass = 2; nvec = 100; }
        else if (o.Depth == 2) { npass = 2; nvec = 1000; }
        else { npass = 4; nvec = 1000; }
        var dec = new List<string>();
        var ca = new (float freq, float dt, float sync, float flip)[300];
        Span<float> a = stackalloc float[5];

        for (int ipass = 1; ipass <= npass; ipass++)
        {
            bool firstTime = true;
            int nsubtract, nrob;
            if (ipass == 1) { _thresh0 = 2.5f; nsubtract = 1; nrob = 0; }
            else if (ipass <= 3) { _thresh0 = 2.0f; nsubtract = 1; nrob = 0; }
            else { _thresh0 = 2.0f; nsubtract = 0; nrob = 1; }

            Array.Clear(_ss);
            int nqsym = Symspec65(dd, npts);
            int nfa = o.Nfa, nfb = o.Nfb;
            if (singleDecode)
            {
                nfa = Math.Max(200, o.NfQso - o.Ntol);
                nfb = Math.Min(4000, o.NfQso + o.Ntol);
                _thresh0 = 1.0f;
            }
            int ncand = Sync65(nfa, nfb, nqsym, ca, nrob);
            ncand = Math.Min(ncand, 50 / ipass);

            int mode65 = 1 << o.SubMode;
            int nflip = 1;
            string decoded0 = "";
            float freq0 = 0f;
            if (!o.Again) _nsum = 0;
            if (o.ClearAverage) _nsum = 0;

            for (int icand = 0; icand < ncand; icand++)
            {
                float sync1 = ca[icand].sync, dtx = ca[icand].dt, freq = ca[icand].freq;
                if (sync1 < o.MinSync) nflip = 0;
                string decoded = Decode65a(dd, npts, ref firstTime, freq, nflip, mode65, nvec, o.Aggressive, o.Depth,
                    out float sync2, a, ref dtx, out int nft, out int nspecial, out float qual, out int nsmo);

                if (MathF.Abs(a[0]) > 10.0f / ipass) continue;
                int ibad = 0;
                if (MathF.Abs(a[0]) > 5.0f) ibad = 1;
                if (MathF.Abs(a[1]) > 2.0f) ibad++;
                if (MathF.Abs(dtx - 1.0f) > 2.5f) ibad++;
                if (ibad >= 2) continue;

                if (nspecial == 0 && sync1 == 5.0f && dtx == 2.5f) continue;
                if (nspecial == 2) decoded = F.Fix("RO", 22);
                if (nspecial == 3) decoded = F.Fix("RRR", 22);
                if (nspecial == 4) decoded = F.Fix("73", 22);
                if (sync1 < o.MinSync && decoded == Blank22) nflip = 0;
                if (nft != 0) _nsum = 1;
                nsmo = _param[9];

                int nfreq = F.NInt(freq + a[0]);
                int ndrift = F.NInt(2.0f * a[1]);
                float s2db = 10.0f * Crt.Log10f(sync2) - 35;
                int nsnr = F.NInt(s2db);
                if (nsnr < -30) nsnr = -30;
                if (nsnr > -1) nsnr = -1;

                // nftt == 0 (niente media): si va a 5
                if (decoded == decoded0 && MathF.Abs(freq - freq0) < 3.0f && o.MinSync >= 0) continue;
                if (decoded != Blank22)
                {
                    if (nsubtract == 1) Subtract65(dd, npts, freq, dtx);
                    bool dupe = dec.Contains(decoded);
                    if (!dupe && sync1 >= o.MinSync)
                    {
                        if (ndecoded < 50) ndecoded++;
                        if (dec.Count < 50) dec.Add(decoded); else dec[49] = decoded;
                        int nqual = Math.Min((int)qual, 9999);
                        list.Add(new Jt65Decode(sync1, nsnr, dtx - 1.0f, nfreq, ndrift, nflip, _width, decoded, nft, nqual, nsmo, 1,
                            o.MinSync));
                    }
                    decoded0 = decoded;
                    freq0 = freq;
                    if (decoded0 == Blank22) decoded0 = "*";
                    if (singleDecode && ndecoded > 0) return;
                }
            }
            if (ipass > 1 && ndecoded == ndecoded0) break;
            ndecoded0 = ndecoded;
        }
    }

    private static readonly string Blank22 = new(' ', 22);

    // =====================================================================================
    // symspec65 + flat65
    // =====================================================================================
    private int Symspec65(float[] dd, int npts)
    {
        double hstep = 2048.0 * 12000.0 / 11025.0;
        float qstep = (float)(hstep / 2.0);
        float df = 12000.0f / NFFT;
        int nhsym = (int)((npts - NFFT) / hstep);
        int nqsym = (int)((float)(npts - NFFT) / qstep);
        const float fac1 = 1.0e-3f;
        var savg = _savg;
        Array.Clear(savg);
        var x = _fftSym.Data;
        for (int j = 1; j <= nqsym; j++)
        {
            int i0 = (int)((j - 1) * qstep);
            for (int i = 0; i < NFFT; i++)
            {
                float w = i + 1 > 4458 ? 0f : 1f;
                x[i] = fac1 * w * dd[i0 + i];
            }
            _fftSym.Execute();
            int col = j - 1;
            for (int i = 1; i <= NSZ; i++)
            {
                float re = x[2 * i], im = x[2 * i + 1];
                float s = re * re + im * im;
                _ss[col + MaxQSym * (i - 1)] = s;
                savg[i - 1] += s;
            }
        }
        for (int i = 0; i < NSZ; i++) savg[i] /= nhsym;

        Flat65(nqsym);
        _dfref = df;
        for (int i = 0; i < NSZ; i++) savg[i] /= _ref[i];
        for (int i = 0; i < NSZ; i++)
        {
            float r = _ref[i];
            int b = MaxQSym * i;
            for (int j = 0; j < nqsym; j++) _ss[b + j] /= r;
        }
        return nqsym;
    }

    private void Flat65(int nhsym)
    {
        const int npct = 28, nsmo = 33;
        var stmp = new float[NSZ];
        var tmp = new float[MaxQSym];
        for (int i = 0; i < NSZ; i++)
        {
            Array.Copy(_ss, MaxQSym * i, tmp, 0, nhsym);
            stmp[i] = PctileSelect(tmp, nhsym, npct);
        }
        int ia = nsmo / 2 + 1, ib = NSZ - nsmo / 2 - 1;
        for (int i = ia; i <= ib; i++) _ref[i - 1] = SpectrumBaseline.Pctile(stmp, i - nsmo / 2 - 1, nsmo, npct);
        for (int i = 1; i < ia; i++) _ref[i - 1] = _ref[ia - 1];
        for (int i = ib + 1; i <= NSZ; i++) _ref[i - 1] = _ref[ib - 1];
        for (int i = 0; i < NSZ; i++) _ref[i] = 4.0f * _ref[i];
    }

    /// <summary>
    /// pctile per valori non negativi senza NaN (potenze spettrali): stesso k-esimo valore dell'ordinamento
    /// shell di pctile.f90, trovato per selezione (quickselect) invece che ordinando tutto. tmp viene permutato.
    /// </summary>
    private static float PctileSelect(float[] tmp, int npts, int npct)
    {
        int j = F.NInt(npts * 0.01f * npct);
        if (j < 1) j = 1;
        if (j > npts) j = npts;
        for (int i = 0; i < npts; i++)
            if (!(tmp[i] >= 0f)) return SpectrumBaseline.Pctile(tmp, 0, npts, npct);   // NaN o negativi: via originale
        int k = j - 1, lo = 0, hi = npts - 1;
        while (lo < hi)
        {
            float pivot = tmp[(lo + hi) >>> 1];
            int a = lo, b = hi;
            while (a <= b)
            {
                while (tmp[a] < pivot) a++;
                while (tmp[b] > pivot) b--;
                if (a <= b) { (tmp[a], tmp[b]) = (tmp[b], tmp[a]); a++; b--; }
            }
            if (k <= b) hi = b;
            else if (k >= a) lo = a;
            else break;
        }
        return tmp[k];
    }

    // =====================================================================================
    // sync65 + xcor + slope
    // =====================================================================================
    private int Sync65(int nfa, int nfb, int nqsym, (float freq, float dt, float sync, float flip)[] ca, int nrobust)
    {
        const int lag1 = -32, lag2 = 82, nsym = 126, MaxCand = 300;
        float df = 12000.0f / NFFT;
        int ia = Math.Max(2, F.NInt(nfa / df));
        int ib = Math.Min(NSZ - 1, F.NInt(nfb / df));
        int ncand = 0;
        var ccfred = new float[NSZ + 1];                   // 1-based
        var ccfblue = new float[lag2 - lag1 + 1];          // ccfblue(lag1:lag2)
        float ccfmax = 0f;
        for (int i = ia; i <= ib; i++)
        {
            Xcor(i, nqsym, nsym, lag1, lag2, ccfblue, out _, ref _lagpk0, out _, nrobust);
            Slope(ccfblue, lag2 - lag1 + 1, _lagpk0 - lag1 + 1.0f);
            ccfred[i] = ccfblue[_lagpk0 - lag1];
            if (ccfred[i] > ccfmax) ccfmax = ccfred[i];
        }
        float xmed = SpectrumBaseline.Pctile(ccfred, ia, ib - ia + 1, 35);
        for (int i = ia; i <= ib; i++) ccfred[i] -= xmed;
        ccfred[ia - 1] = ccfred[ia];
        ccfred[ib + 1] = ccfred[ib];

        for (int i = ia; i <= ib; i++)
        {
            float freq = i * df;
            bool itry = false;
            if (ccfred[i] >= _thresh0 && ccfred[i] > ccfred[i - 1] && ccfred[i] > ccfred[i + 1]) { itry = true; ncand++; }
            if (itry)
            {
                Xcor(i, nqsym, nsym, lag1, lag2, ccfblue, out _, ref _lagpk, out float flip, nrobust);
                Slope(ccfblue, lag2 - lag1 + 1, _lagpk - lag1 + 1.0f);
                float xlag = _lagpk;
                if (_lagpk > lag1 && _lagpk < lag2)
                {
                    float dx2 = Peakup(ccfblue[_lagpk - 1 - lag1], ccfmax, ccfblue[_lagpk + 1 - lag1]);
                    xlag = _lagpk + dx2;
                }
                float dtx = xlag * 1024.0f / 11025.0f;
                ccfblue[0] = 0f;
                ccfblue[lag2 - lag1] = 0f;
                ca[ncand - 1] = (freq, dtx, ccfred[i], flip);
            }
            if (ncand == MaxCand) break;
        }
        return ncand;
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
    private static int CeilDiv(int a, int b) => -FloorDiv(-a, b);

    private static float Peakup(float ym, float y0, float yp)
    {
        float b = yp - ym;
        float c = yp + ym - 2.0f * y0;
        return -b / (2.0f * c);
    }

    private readonly float[] _xa = new float[MaxQSym];
    private readonly float[] _xtmp = new float[MaxQSym];

    private void Xcor(int ipk, int nsteps, int nsym, int lag1, int lag2, float[] ccf, out float ccf0, ref int lagpk,
        out float flip, int nrobust)
    {
        var a = _xa;
        int col = MaxQSym * (ipk - 1);
        for (int j = 1; j <= nsteps; j++) a[j - 1] = _ss[col + j - 1];     // fdot=0: ii=ipk
        if (nrobust == 1)
        {
            Array.Copy(a, _xtmp, nsteps);
            float xmed = SpectrumBaseline.Pctile(_xtmp, 0, nsteps, 50);
            for (int j = 0; j < nsteps; j++) a[j] = a[j] >= xmed ? 1f : -1f;
        }
        float ccfmax = 0f, ccfmin = 0f;
        for (int lag = lag1; lag <= lag2; lag++)
        {
            float x = 0f;
            // j = 4*i-3+lag in [1, nsteps]  <=>  i in [imin, imax] (stesso ordine di somma)
            int imin = Math.Max(1, CeilDiv(4 - lag, 4));
            int imax = Math.Min(nsym, FloorDiv(nsteps + 3 - lag, 4));
            for (int i = imin; i <= imax; i++) x += a[4 * i - 4 + lag] * Pr[i - 1];
            float c = 2 * x;
            ccf[lag - lag1] = c;
            if (c > ccfmax) { ccfmax = c; lagpk = lag; }
            if (c < ccfmin) { ccfmin = c; _lagmin = lag; }
        }
        ccf0 = ccfmax;
        flip = 1.0f;
        if (-ccfmin > ccfmax)
        {
            for (int lag = lag1; lag <= lag2; lag++) ccf[lag - lag1] = -ccf[lag - lag1];
            lagpk = _lagmin;
            ccf0 = -ccfmin;
            flip = -1.0f;
        }
    }

    private static void Slope(float[] y, int npts, float xpk)
    {
        float sumw = 0f, sumx = 0f, sumy = 0f, sumx2 = 0f, sumxy = 0f;
        for (int i = 1; i <= npts; i++)
        {
            if (MathF.Abs(i - xpk) > 4.0f)
            {
                sumw += 1.0f;
                float x = i;
                sumx += x;
                sumy += y[i - 1];
                sumx2 += x * x;
                sumxy += x * y[i - 1];
            }
        }
        float delta = sumw * sumx2 - sumx * sumx;
        float a = (sumx2 * sumy - sumx * sumxy) / delta;
        float b = (sumw * sumxy - sumx * sumy) / delta;
        float sq = 0f;
        for (int i = 1; i <= npts; i++)
        {
            y[i - 1] = y[i - 1] - (a + b * i);
            if (MathF.Abs(i - xpk) > 4.0f) sq += y[i - 1] * y[i - 1];
        }
        float rms = MathF.Sqrt(sq / (sumw - 4.0f));
        for (int i = 0; i < npts; i++) y[i] /= rms;
    }

    // =====================================================================================
    // decode65a
    // =====================================================================================
    private string Decode65a(float[] dd, int npts, ref bool newdat, float f0, int nflip, int mode65, int ntrials, int naggressive,
        int ndepth, out float sync2, Span<float> a, ref float dt, out int nft, out int nspecial, out float qual, out int nsmo)
    {
        nft = 0; nspecial = 0; qual = 0f; nsmo = 0; sync2 = 0f;
        string decoded = Blank22;
        Filbig(dd, npts, f0, ref newdat, _cx, out int n5, out float sq0);
        if (mode65 == 4) Filbig(dd, npts, f0 + 355.297852f, ref newdat, _cx1, out n5, out sq0);
        if (nflip == 0) return decoded;

        int n6 = Fil6521(_cx, n5, _c5x);
        const float fsample = 1378.125f / 4.0f;
        float dtbest = dt;
        Afc65b(_c5x, n6, fsample, nflip, mode65, a, out float ccfbest, ref dtbest);
        dtbest += 0.003628f;
        dt = dtbest;
        sync2 = 3.7e-4f * ccfbest / sq0;
        if (mode65 == 4) Array.Copy(_cx1, _cx, _cx.Length);

        a[2] = 0f;
        Twkfreq65(_cx, n5, a);

        const int nsym = 126, nfft = 512;
        float df = 1378.125f / nfft;
        int j = (int)(dtbest * 1378.125f);
        var c5a = _fft512.Data;
        for (int k = 1; k <= nsym; k++)
        {
            for (int i = 0; i < nfft; i++)
            {
                j++;
                if (j >= 1 && j <= NMax8) { c5a[2 * i] = _cx[2 * (j - 1)]; c5a[2 * i + 1] = _cx[2 * (j - 1) + 1]; }
                else { c5a[2 * i] = 0f; c5a[2 * i + 1] = 0f; }
            }
            _fft512.Execute();
            int b = 512 * (k - 1);
            for (int i = 1; i <= 512; i++)
            {
                int jj = i > 256 ? i - 512 : i;
                float re = c5a[2 * (i - 1)], im = c5a[2 * (i - 1) + 1];
                _s1[b + jj + 255] = re * re + im * im;
            }
        }

        float qualbest = 0f, qual0 = -1.0e30f;
        int nftbest = 0, nsmobest = 0;
        string decodedBest = Blank22;
        int minsmo = 0, maxsmo = 0;
        if (mode65 >= 2 && mode65 != 101)
        {
            minsmo = F.NInt(_width / df) - 1;
            maxsmo = 2 * F.NInt(_width / df);
        }
        int nn = 0;
        var s2 = new float[66 * 126];
        for (int ismo = minsmo; ismo <= maxsmo; ismo++)
        {
            if (ismo > 0)
            {
                for (int jq = 1; jq <= 126; jq++)
                {
                    Smo121(_s1, 512 * (jq - 1), 512);
                    if (jq == 1) nn++;
                    if (nn >= 4)
                    {
                        Smo121(_s1, 512 * (jq - 1), 512);
                        if (jq == 1) nn++;
                    }
                }
            }
            for (int i = 1; i <= 66; i++)
            {
                int jj = i;
                if (mode65 == 2) jj = 2 * i - 1;
                if (mode65 == 4)
                {
                    float ff = 4 * (i - 1) * df - 355.297852f;
                    jj = F.NInt(ff / df) + 1;
                }
                for (int k = 1; k <= 126; k++) s2[(i - 1) + 66 * (k - 1)] = _s1[512 * (k - 1) + jj + 255];
            }
            int nadd = ismo;
            decoded = Decode65b(s2, nflip, nadd, mode65, ntrials, naggressive, ndepth, out nft, out qual);
            if (nft == 1)
            {
                nsmo = ismo;
                _param[9] = nsmo;
                _nsum = 1;
                break;
            }
            else if (nft == 2)
            {
                if (qual > qualbest)
                {
                    decodedBest = decoded; qualbest = qual; nsmobest = ismo; nftbest = nft;
                }
            }
            if (qual < qual0) break;
            qual0 = qual;
        }
        if (nftbest == 2)
        {
            decoded = decodedBest; qual = qualbest; nsmo = nsmobest; _param[9] = nsmo; nft = nftbest;
        }
        return decoded;
    }

    /// <summary>smo121(x(ia), nz): media mobile 1-2-1 (lib/smo121.f90).</summary>
    private static void Smo121(float[] x, int ia, int nz)
    {
        float x0 = x[ia];
        for (int i = 2; i <= nz - 1; i++)
        {
            float x1 = x[ia + i - 1];
            x[ia + i - 1] = 0.5f * x[ia + i - 1] + 0.25f * (x0 + x[ia + i]);
            x0 = x1;
        }
    }

    // =====================================================================================
    // filbig
    // =====================================================================================
    private static readonly float[] HalfPulse =
        [114.97547150f, 36.57879257f, -20.93789101f, 5.89886379f, 1.59355187f, -2.49138308f, 0.60910773f, -0.04248129f];

    private void Filbig(float[] dd, int npts, float f0, ref bool newdat, float[] c4aOut, out int n4, out float sq0)
    {
        var c4a = _fftSmall.Data;
        if (_filbigFirst)
        {
            using var plan3 = new FftwC2C(NFFT2, +1);
            var cf = plan3.Data;
            cf.Clear();
            float fac = 0.00625f / NFFT1;
            cf[0] = fac * HalfPulse[0];
            for (int i = 2; i <= 8; i++)
            {
                cf[2 * (i - 1)] = fac * HalfPulse[i - 1];
                cf[2 * (NFFT2 + 2 - i - 1)] = fac * HalfPulse[i - 1];
            }
            plan3.Execute();
            float bse = cf[2 * NH2];
            for (int i = 0; i < NFFT2; i++) _rfilt[i] = cf[2 * i] - bse;
            _dfBig = 12000.0 / NFFT1;
            _filbigFirst = false;
        }

        var ca = _fftBig.Data;
        if (newdat)
        {
            int nz = Math.Min(npts, NFFT1);
            for (int i = 0; i < nz; i++) ca[i] = dd[i];
            ca[nz..].Clear();
            _fftBig.Execute();
            int ib = 0;
            for (int j = 1; j <= NSZ; j++)
            {
                int ia = ib + 1;
                ib = F.NInt((double)(j * _dfref) / _dfBig);
                float fac = MathF.Sqrt(MathF.Min(30.0f, 1.0f / _ref[j - 1]));
                for (int i = ia; i <= ib; i++)
                {
                    ca[2 * (i - 1)] = fac * ca[2 * (i - 1)];
                    ca[2 * (i - 1) + 1] = fac * -ca[2 * (i - 1) + 1];
                }
            }
            newdat = false;
        }

        int i0 = F.NInt(f0 / _dfBig) + 1;
        const int nca = NFFT1 / 2 + 1;
        for (int i = 1; i <= NH2; i++)
        {
            int j = i0 + i - 1;
            float r = _rfilt[i - 1];
            if (j >= 1 && j <= nca) { c4a[2 * (i - 1)] = r * ca[2 * (j - 1)]; c4a[2 * (i - 1) + 1] = r * ca[2 * (j - 1) + 1]; }
            else { c4a[2 * (i - 1)] = 0f; c4a[2 * (i - 1) + 1] = 0f; }
        }
        for (int i = NH2 + 1; i <= NFFT2; i++)
        {
            int j = i0 + i - 1 - NFFT2;
            float r = _rfilt[i - 1];
            if (j >= 1) { c4a[2 * (i - 1)] = r * ca[2 * (j - 1)]; c4a[2 * (i - 1) + 1] = r * ca[2 * (j - 1) + 1]; }
            else
            {
                int jj = 2 - j;
                c4a[2 * (i - 1)] = r * ca[2 * (jj - 1)];
                c4a[2 * (i - 1) + 1] = r * -ca[2 * (jj - 1) + 1];
            }
        }

        const int nz2 = 1000, nadd = 77;
        var s = new float[nz2];
        int ii = 0;
        for (int j = 0; j < nz2; j++)
        {
            float acc = 0f;
            for (int n = 0; n < nadd; n++)
            {
                float re = c4a[2 * ii], im = c4a[2 * ii + 1];
                acc = acc + re * re + im * im;
                ii++;
            }
            s[j] = acc;
        }
        sq0 = SpectrumBaseline.Pctile(s, 0, nz2, 30);

        _fftSmall.Execute();
        n4 = Math.Min(npts / 8, NFFT2);
        c4a[..(2 * NFFT2)].CopyTo(c4aOut);
    }

    // =====================================================================================
    // fil6521
    // =====================================================================================
    private static readonly float[] Fil6521A =
    [
        -0.011958606980f, -0.013888627387f, -0.015601306443f, -0.010602249570f,
        0.003804023436f, 0.028320058273f, 0.060903935217f, 0.096841904411f,
        0.129639871228f, 0.152644580853f, 0.160917511283f, 0.152644580853f,
        0.129639871228f, 0.096841904411f, 0.060903935217f, 0.028320058273f,
        0.003804023436f, -0.010602249570f, -0.015601306443f, -0.013888627387f,
        -0.011958606980f,
    ];

    private static int Fil6521(float[] c1, int n1, float[] c2)
    {
        const int ntaps = 21, nh = 10, ndown = 4;
        int n2 = (n1 - ntaps + ndown) / ndown;
        int k0 = nh - ndown + 1;
        for (int i = 1; i <= n2; i++)
        {
            float re = 0f, im = 0f;
            int k = k0 + ndown * i;
            for (int j = -nh; j <= nh; j++)
            {
                float aj = Fil6521A[j + nh];
                int idx = 2 * (j + k - 1);
                re = re + c1[idx] * aj;
                im = im + c1[idx + 1] * aj;
            }
            c2[2 * (i - 1)] = re; c2[2 * (i - 1) + 1] = im;
        }
        return n2;
    }

    // =====================================================================================
    // afc65b / fchisq65 / ccf2 / twkfreq65
    // =====================================================================================
    private void Afc65b(float[] cx, int npts, float fsample, int nflip, int mode65, Span<float> a, out float ccfbest, ref float dtbest)
    {
        Span<float> deltaa = stackalloc float[5];
        a.Clear();
        float a1 = 0f, a2 = 0f;
        int i2 = 8 * mode65, i1 = -i2, j2 = 8 * mode65, j1 = -j2;
        float ccfmax = 0f;
        int istep = 2 * mode65;
        float ccf;
        for (int iter = 1; iter <= 2; iter++)
        {
            for (int i = i1; i <= i2; i += istep)
            {
                a[0] = i;
                for (int j = j1; j <= j2; j += istep)
                {
                    a[1] = j;
                    Fchisq65(cx, npts, fsample, nflip, a, out ccf, ref _afcDtmax);
                    if (ccf > ccfmax) { a1 = a[0]; a2 = a[1]; ccfmax = ccf; }
                }
            }
            i1 = (int)a1 - istep; i2 = (int)a1 + istep;
            j1 = (int)a2 - istep; j2 = (int)a2 + istep;
            istep = 1;
        }
        a[0] = a1; a[1] = a2; a[2] = 0f; a[3] = 0f;
        deltaa[0] = 2.0f * mode65; deltaa[1] = 2.0f * mode65; deltaa[2] = 1.0f;
        const int nterms = 2;
        float chisqr, chisqr0 = 1.0e6f;
        for (int iter = 1; iter <= 100; iter++)
        {
            for (int j = 0; j < nterms; j++)
            {
                float chisq1 = Fchisq65(cx, npts, fsample, nflip, a, out ccfmax, ref _afcDtmax);
                float fn = 0f;
                float delta = deltaa[j];
                float chisq2;
                do
                {
                    a[j] = a[j] + delta;
                    chisq2 = Fchisq65(cx, npts, fsample, nflip, a, out ccfmax, ref _afcDtmax);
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
                    chisq3 = Fchisq65(cx, npts, fsample, nflip, a, out ccfmax, ref _afcDtmax);
                    if (chisq3 < chisq2) { chisq1 = chisq2; chisq2 = chisq3; continue; }
                    break;
                }
                delta = delta * (1.0f / (1.0f + (chisq1 - chisq2) / (chisq3 - chisq2)) + 0.5f);
                a[j] = a[j] - delta;
                deltaa[j] = deltaa[j] * fn / 3.0f;
            }
            chisqr = Fchisq65(cx, npts, fsample, nflip, a, out ccfmax, ref _afcDtmax);
            float fdiff = chisqr / chisqr0 - 1.0f;
            if (MathF.Abs(fdiff) < 0.0001f) break;
            chisqr0 = chisqr;
        }
        float rr = 1378.125f / fsample;
        ccfbest = ccfmax * (rr * rr);
        dtbest = _afcDtmax;
    }

    private unsafe float Fchisq65(float[] cx, int npts, float fsample, int nflip, ReadOnlySpan<float> a, out float ccfmax, ref float dtmax)
    {
        const float twopi = 6.283185307f;
        float baud = 11025.0f / 4096.0f;
        int nsps = F.NInt(fsample / baud);
        const int ndiv = 16;
        int nout = ndiv * npts / nsps;
        float dtstep = 1.0f / (ndiv * baud);

        if (npts > NMax8 || nout > _ssChi.Length) throw new ArgumentOutOfRangeException(nameof(npts));
        if (a[0] != _a1 || a[1] != _a2 || a[2] != _a3)
        {
            _a1 = a[0]; _a2 = a[1]; _a3 = a[2];
            float a0 = a[0], a1 = a[1], a2 = a[2];
            float w = twopi / fsample;
            fixed (float* csx = _csx, c = cx)
            {
                csx[0] = 0f; csx[1] = 0f;
                float wr = 1.0f, wi = 0f, sr = 0f, si = 0f;
                float x0 = 0.5f * (npts + 1);
                float s = 2.0f / npts;
                float accr = 0f, acci = 0f;
                for (int i = 1; i <= npts; i++)
                {
                    if (i % 100 == 1)
                    {
                        float x = s * (i - x0);
                        float p2 = 1.5f * x * x - 0.5f;
                        float dphi = (a0 + x * a1 + p2 * a2) * w;
                        sr = Crt.Cosf(dphi); si = Crt.Sinf(dphi);
                    }
                    float nwr = wr * sr - wi * si, nwi = wr * si + wi * sr;
                    wr = nwr; wi = nwi;
                    float cr = c[2 * i - 2], ci = c[2 * i - 1];
                    accr = accr + (wr * cr - wi * ci);
                    acci = acci + (wr * ci + wi * cr);
                    csx[2 * i] = accr;
                    csx[2 * i + 1] = acci;
                }
            }
        }

        const float fac = 1.0e-4f;
        fixed (float* ss = _ssChi, csx = _csx)
        {
            for (int i = 1; i <= nout; i++)
            {
                int j = nsps + (i - 1) * nsps / 16;
                int k = j - nsps;
                ss[i - 1] = 0f;
                if (k >= 0 && j <= npts)
                {
                    float zr = csx[2 * j] - csx[2 * k], zi = csx[2 * j + 1] - csx[2 * k + 1];
                    ss[i - 1] = fac * (zr * zr + zi * zi);
                }
            }
        }

        ccfmax = 0f;
        float ccf = Ccf2(_ssChi, nout, nflip);
        if (ccf > ccfmax)
        {
            ccfmax = ccf;
            dtmax = _xlagpk * dtstep;
        }
        return -ccfmax;
    }

    private unsafe float Ccf2(float[] ss, int nz, int nflip)
    {
        const int lagmin = -112, lagmax = 258;
        var npr = Jt65Codec.Nprc;
        float ccfbest = 0f;
        var ccf = _ccf2;                                    // ccf(-LAGMAX:LAGMAX)
        for (int lag = lagmin; lag <= lagmax; lag++)
        {
            float s0 = 0f, s1 = 0f;
            // j = 16*(i-1)+1+lag in [1, nz-8]  <=>  i in [imin, imax] (stesso ordine di somma)
            int imin = Math.Max(1, 1 + CeilDiv(-lag, 16));
            int imax = Math.Min(126, 1 + FloorDiv(nz - 9 - lag, 16));
            fixed (float* p = ss)
            fixed (byte* q = npr)
            {
                if (imax >= imin && (16 * (imax - 1) + lag >= ss.Length || 16 * (imin - 1) + lag < 0))
                    throw new IndexOutOfRangeException();
                for (int i = imin; i <= imax; i++)
                {
                    float x = p[16 * (i - 1) + lag];
                    if (q[i - 1] == 0) s0 += x; else s1 += x;
                }
            }
            float c = nflip * (s1 - s0);
            ccf[lag + lagmax] = c;
            if (c > ccfbest) { ccfbest = c; _ccf2Lagpk = lag; _xlagpk = _ccf2Lagpk; }
        }
        if (_ccf2Lagpk > -lagmax && _ccf2Lagpk < lagmax)
        {
            float dx = Peakup(ccf[_ccf2Lagpk - 1 + lagmax], ccf[_ccf2Lagpk + lagmax], ccf[_ccf2Lagpk + 1 + lagmax]);
            _xlagpk = _ccf2Lagpk + dx;
        }
        return ccfbest;
    }

    private static void Twkfreq65(float[] c, int n5, ReadOnlySpan<float> a)
    {
        const float twopi = 6.283185307f;
        float wr = 1.0f, wi = 0f, sr = 1.0f, si = 0f;
        float x0 = 0.5f * (n5 + 1);
        float s = 2.0f / n5;
        for (int i = 1; i <= n5; i++)
        {
            float x = s * (i - x0);
            if (i % 100 == 1)
            {
                float p2 = 1.5f * x * x - 0.5f;
                float dphi = (a[0] + x * a[1] + p2 * a[2]) * (twopi / 1378.125f);
                sr = Crt.Cosf(dphi); si = Crt.Sinf(dphi);
            }
            float nwr = wr * sr - wi * si, nwi = wr * si + wi * sr;
            wr = nwr; wi = nwi;
            float cr = c[2 * (i - 1)], ci = c[2 * (i - 1) + 1];
            c[2 * (i - 1)] = wr * cr - wi * ci;
            c[2 * (i - 1) + 1] = wr * ci + wi * cr;
        }
    }

    // =====================================================================================
    // decode65b / extract / demod64a / chkhist / ftrsdap
    // =====================================================================================
    private string Decode65b(float[] s2, int nflip, int nadd, int mode65, int ntrials, int naggressive, int ndepth,
        out int nft, out float qual)
    {
        var s3 = new float[64 * 63];
        for (int j = 1; j <= 63; j++)
        {
            int k = nflip < 0 ? Mdat2[j - 1] : Mdat[j - 1];
            for (int i = 1; i <= 64; i++) s3[(i - 1) + 64 * (j - 1)] = s2[(i + 2 - 1) + 66 * (k - 1)];
        }
        string decoded = Extract(s3, nadd, ntrials, naggressive, out int ncount, out bool ltext, out nft, out qual);
        if (decoded[..7] == "000AAA ") ncount = -1;
        if (decoded[..7] == "0L6MWK ") ncount = -1;
        if (nflip < 0 && ltext) ncount = -1;
        if (ncount < 0) { nft = 0; decoded = Blank22; }
        return decoded;
    }

    /// <summary>Estrazione e decodifica Reed-Solomon soft; s3(64,63) colonna per colonna (modificato).</summary>
    internal string Extract(float[] s3, int nadd, int ntrials, int naggressive, out int ncount, out bool ltext, out int nft,
        out float qual)
    {
        const int nbirdie = 20, npct = 50;
        const float afac1 = 1.1f;
        qual = 0f;
        nft = 0;
        ltext = false;
        int nfail = 0;
        string decoded = Blank22;
        float bse = SpectrumBaseline.Pctile(s3, 0, 4032, npct);
        for (int i = 0; i < 4032; i++) s3[i] /= bse;
        Array.Copy(s3, _s3a, 4032);

        Span<int> mrsym = stackalloc int[63], mrprob = stackalloc int[63], mr2sym = stackalloc int[63], mr2prob = stackalloc int[63];
        while (true)
        {
            Demod64a(s3, nadd, afac1, mrsym, mrprob, mr2sym, mr2prob, out _, out _);
            ChkHist(mrsym, out int nhist, out int ipk);
            if (nhist >= nbirdie)
            {
                nfail++;
                bse = SpectrumBaseline.Pctile(s3, 0, 4032, npct);
                for (int j = 0; j < 63; j++) s3[(ipk - 1) + 64 * j] = bse;
                if (nfail > 30)
                {
                    ncount = -1;
                    return Finish(Blank22, nft);
                }
                continue;
            }
            break;
        }
        mrsym.CopyTo(_mrs);
        mr2sym.CopyTo(_mrs2);
        Jt65Codec.GrayCode65(mrsym, -1);
        Jt65Codec.Interleave63(mrsym, -1);
        Jt65Codec.Interleave63(mrprob, -1);
        Jt65Codec.GrayCode65(mr2sym, -1);
        Jt65Codec.Interleave63(mr2sym, -1);
        Jt65Codec.Interleave63(mr2prob, -1);

        // npass=1 (AP disattivato)
        Span<int> ap = stackalloc int[12];
        ap.Fill(-1);
        Array.Clear(_param);
        Ftrsdap(mrsym, mrprob, mr2sym, mr2prob, ap, ntrials, _correct, _param);
        _nhard = _param[1];
        float rtt = 0.001f * _param[4];
        int ntotal = _param[5];
        qual = 0.001f * _param[7];
        int nd0 = 81;
        float r0 = 0.87f;
        if (naggressive == 10) { nd0 = 83; r0 = 0.90f; }
        if (ntotal <= nd0 && rtt <= r0) nft = 1;

        ncount = -1;
        decoded = Blank22;
        if (nft > 0)
        {
            Span<int> dat4 = stackalloc int[12];
            Span<int> tmp = stackalloc int[63];
            for (int i = 1; i <= 12; i++) dat4[i - 1] = _correct[13 - i - 1];
            for (int i = 1; i <= 63; i++) tmp[i - 1] = _correct[64 - i - 1];
            tmp.CopyTo(_correct);
            Jt65Codec.Interleave63(_correct, 1);
            Jt65Codec.GrayCode65(_correct, 1);
            decoded = Jt65Message.UnpackMsg(dat4);
            ncount = 0;
            if ((dat4[9] & 8) != 0) ltext = true;
        }
        return Finish(decoded, nft);

        string Finish(string d, int nftv) => nftv == 1 && _nhard < 0 ? Blank22 : d;
    }

    private static void Demod64a(float[] s3, int nadd, float afac1, Span<int> mrsym, Span<int> mrprob, Span<int> mr2sym,
        Span<int> mr2prob, out int ntest, out int nlow)
    {
        const double scale = 255.999f;
        int i1 = 1, i2 = 1;
        for (int j = 1; j <= 63; j++)
        {
            int b = 64 * (j - 1);
            double s1 = -1.0e30f, psum = 0.0;
            for (int i = 1; i <= 64; i++)
            {
                float v = s3[b + i - 1];
                psum = psum + v;
                if (v > s1) { s1 = v; i1 = i; }
            }
            if (psum == 0.0) psum = 1.0e-6f;
            double s2 = -1.0e30f;
            for (int i = 1; i <= 64; i++)
            {
                float v = s3[b + i - 1];
                if (i != i1 && v > s2) { s2 = v; i2 = i; }
            }
            double p1 = s1 / psum, p2 = s2 / psum;
            mrsym[j - 1] = i1 - 1;
            mr2sym[j - 1] = i2 - 1;
            mrprob[j - 1] = CvtI(scale * p1);
            mr2prob[j - 1] = CvtI(scale * p2);
        }
        nlow = 0;
        ntest = 0;
        for (int j = 0; j < 63; j++) { if (mrprob[j] <= 5) nlow++; ntest += mrprob[j]; }
    }

    private static void ChkHist(ReadOnlySpan<int> mrsym, out int nmax, out int ipk)
    {
        Span<int> hist = stackalloc int[64];
        for (int j = 0; j < 63; j++) hist[mrsym[j]]++;
        nmax = 0; ipk = 1;
        for (int i = 0; i <= 63; i++) if (hist[i] > nmax) { nmax = hist[i]; ipk = i + 1; }
    }

    /// <summary>Conversione a intero come cvttsd2si (x86): NaN e fuori intervallo danno int.MinValue.</summary>
    private static int CvtI(double v) => double.IsNaN(v) || v >= 2147483648.0 || v <= -2147483649.0 ? int.MinValue : (int)v;

    private static readonly int[,] Perr =
    {
        { 4, 9, 11, 13, 14, 14, 15, 15 },
        { 2, 20, 20, 30, 40, 50, 50, 50 },
        { 7, 24, 27, 40, 50, 50, 50, 50 },
        { 13, 25, 35, 46, 52, 70, 50, 50 },
        { 17, 30, 42, 54, 55, 64, 71, 70 },
        { 25, 39, 48, 57, 64, 66, 77, 77 },
        { 32, 45, 54, 63, 66, 75, 78, 83 },
        { 51, 58, 57, 66, 72, 77, 82, 86 },
    };

    /// <summary>ftrsdap.c (decoder Franke-Taylor soft per RS(63,12)); param come param(0:9) di jt65_mod.</summary>
    internal int Ftrsdap(ReadOnlySpan<int> mrsym, ReadOnlySpan<int> mrprob, ReadOnlySpan<int> mr2sym, ReadOnlySpan<int> mr2prob,
        ReadOnlySpan<int> ap, int ntrials, int[] correct, int[] param)
    {
        Span<int> rxdat = stackalloc int[63], rxprob = stackalloc int[63], rxdat2 = stackalloc int[63], rxprob2 = stackalloc int[63];
        Span<int> workdat = stackalloc int[63], indexes = stackalloc int[63], eraPos = stackalloc int[51];
        Span<int> probs = stackalloc int[63], thresh0 = stackalloc int[63];
        int nhard, nhardMin = 32768, nsoft, nsoftMin = 32768, ntotal, ntotalMin = 32768, ncandidates, neraBest = 0;
        int ntry = 0;
        float pp1, pp2;

        for (int i = 0; i < 63; i++)
        {
            rxdat[i] = mrsym[62 - i]; rxprob[i] = mrprob[62 - i];
            rxdat2[i] = mr2sym[62 - i]; rxprob2[i] = mr2prob[62 - i];
        }
        for (int i = 0; i < 12; i++)
            if (ap[i] >= 0) { rxdat[11 - i] = ap[i]; rxprob2[11 - i] = -1; }

        for (int i = 0; i < 63; i++) { indexes[i] = i; probs[i] = rxprob[i]; }
        for (int pass = 1; pass <= 62; pass++)
            for (int k = 0; k < 63 - pass; k++)
                if (probs[k] < probs[k + 1])
                {
                    (probs[k], probs[k + 1]) = (probs[k + 1], probs[k]);
                    (indexes[k], indexes[k + 1]) = (indexes[k + 1], indexes[k]);
                }

        eraPos.Clear();
        rxdat.CopyTo(workdat);
        int nerr = _rs.Decode(workdat, eraPos, 0, true);
        if (nerr >= 0)
        {
            nhard = 0;
            for (int i = 0; i < 63; i++) if (workdat[i] != rxdat[i]) nhard++;
            workdat.CopyTo(correct);
            param[0] = 0; param[1] = nhard; param[2] = 0; param[3] = 0; param[4] = 0; param[5] = 0;
            param[7] = 1000 * 1000;
            return 0;
        }

        uint nseed = 1;
        ncandidates = 0;
        int nsum = 0;
        for (int i = 0; i < 63; i++)
        {
            nsum += rxprob[i];
            int j = indexes[62 - i];
            if (rxprob2[j] >= 0)
            {
                float ratio = (float)(rxprob2[j] / ((double)rxprob[j] + 0.01));
                int ii = (int)(7.999 * ratio);
                int jj = (62 - i) / 8;
                thresh0[i] = (int)(1.3 * Perr[ii, jj]);
            }
            else thresh0[i] = 0;
        }
        if (nsum <= 0) return ntry;

        pp1 = 0f; pp2 = 0f;
        for (int k = 1; k <= ntrials; k++)
        {
            eraPos.Clear();
            rxdat.CopyTo(workdat);
            int numera = 0;
            for (int i = 0; i < 63; i++)
            {
                int j = indexes[62 - i];
                int thresh = thresh0[i];
                nseed = nseed * 1103515245 + 12345;
                int ir = (int)((nseed / 65536) % 32768);
                ir = 100 * ir / 32768;
                if (ir < thresh && numera < 51) { eraPos[numera] = j; numera++; }
            }
            nerr = _rs.Decode(workdat, eraPos, numera, false);
            if (nerr >= 0)
            {
                ncandidates++;
                nhard = 0; nsoft = 0;
                for (int i = 0; i < 63; i++)
                {
                    if (workdat[i] != rxdat[i])
                    {
                        nhard++;
                        if (workdat[i] != rxdat2[i]) nsoft += rxprob[i];
                    }
                }
                nsoft = 63 * nsoft / nsum;
                ntotal = nsoft + nhard;
                float pp = GetPP(workdat);
                if (pp > pp1)
                {
                    pp2 = pp1; pp1 = pp;
                    nsoftMin = nsoft; nhardMin = nhard; ntotalMin = ntotal;
                    workdat.CopyTo(correct);
                    neraBest = numera;
                    ntry = k;
                }
                else if (pp > pp2 && pp != pp1) pp2 = pp;
                if (nhardMin <= 41 && ntotalMin <= 71) break;
            }
            if (k == ntrials) ntry = k;
        }
        param[0] = ncandidates;
        param[1] = nhardMin;
        param[2] = nsoftMin;
        param[3] = neraBest;
        param[4] = CvtI(1000.0 * pp2 / pp1);
        param[5] = ntotalMin;
        param[6] = ntry;
        param[7] = CvtI(1000.0 * pp2);
        param[8] = CvtI(1000.0 * pp1);
        if (param[0] == 0) param[2] = -1;
        return ntry;
    }

    /// <summary>getpp (extract.f90): potenza media dei simboli della parola candidata in s3a.</summary>
    private float GetPP(ReadOnlySpan<int> workdat)
    {
        Span<int> a = stackalloc int[63];
        for (int i = 0; i < 63; i++) a[i] = workdat[62 - i];
        Jt65Codec.Interleave63(a, 1);
        for (int i = 0; i < 63; i++) a[i] = Jt65Codec.IGray(a[i], 1);
        float psum = 0f;
        for (int j = 1; j <= 63; j++)
        {
            int i = a[j - 1] + 1;
            psum = psum + _s3a[(i - 1) + 64 * (j - 1)];
        }
        return psum / 63.0f;
    }

    // =====================================================================================
    // subtract65
    // =====================================================================================
    private void Subtract65(float[] dd, int npts, float f0, float dt)
    {
        const int nfilt = 1600;
        float pi = 4.0f * MathF.Atan(1.0f);
        int nstart = (int)(dt * 12000 + 1);
        const int nsym = 126, ns = 4458;
        int nref = nsym * ns;
        double phi = 0.0;
        int ind = 1, isym = 1;
        var nprc = Jt65Codec.Nprc;
        double twoPi = 2 * pi;
        for (int k = 1; k <= nsym; k++)
        {
            float omega;
            if (nprc[k - 1] == 1) omega = 2 * pi * f0;
            else
            {
                omega = 2 * pi * (f0 + 2.6917f * (_correct[isym - 1] + 2));
                isym++;
            }
            double dphi = omega / 12000.0f;
            for (int i = 1; i <= ns; i++)
            {
                float ph = (float)phi;
                float cr = Crt.Cosf(ph), ci = Crt.Sinf(ph);
                _cref[2 * (ind - 1)] = cr; _cref[2 * (ind - 1) + 1] = ci;
                phi = (phi + dphi) % twoPi;
                int id = nstart - 1 + ind;
                if (id >= 1)
                {
                    float d = dd[id - 1];
                    _camp[2 * (ind - 1)] = d * cr;
                    _camp[2 * (ind - 1) + 1] = d * -ci;
                }
                ind++;
            }
        }

        const int nfft = NFFTSub;
        if (_subFirst)
        {
            var window = new float[nfilt + 1];
            float sum = 0f;
            for (int j = -nfilt / 2; j <= nfilt / 2; j++)
            {
                float c = Crt.Cosf(pi * j / nfilt);
                window[j + nfilt / 2] = c * c;
                sum += window[j + nfilt / 2];
            }
            var cw = _fftCw.Data;
            cw.Clear();
            for (int i = -nfilt / 2; i <= nfilt / 2; i++)
            {
                int j = i + 1;
                if (j < 1) j += nfft;
                cw[2 * (j - 1)] = window[i + nfilt / 2] / sum;
            }
            _fftCw.Execute();
            _subFirst = false;
        }

        const int nz = 561708;
        var cf = _fftCfilt.Data;
        _camp.AsSpan(0, 2 * nz).CopyTo(cf);
        cf[(2 * nz)..].Clear();
        _fftCfilt.Execute();
        float fac = 1.0f / nfft;
        var cwd = _fftCw.Data;
        for (int i = 0; i < nfft; i++)
        {
            float ar = fac * cf[2 * i], ai = fac * cf[2 * i + 1];
            float br = cwd[2 * i], bi = cwd[2 * i + 1];
            cf[2 * i] = ar * br - ai * bi;
            cf[2 * i + 1] = ar * bi + ai * br;
        }
        _fftCfilt.ExecuteOpposite();

        for (int i = 1; i <= nref; i++)
        {
            int j = nstart + i - 1;
            if (j >= 1 && j <= npts)
            {
                float ar = cf[2 * (i - 1)], ai = cf[2 * (i - 1) + 1];
                float br = _cref[2 * (i - 1)], bi = _cref[2 * (i - 1) + 1];
                dd[j - 1] = dd[j - 1] - 2 * (ar * br - ai * bi);
            }
        }
    }

    // ---- accesso per le prove stadio per stadio
    internal int TestSymspec(float[] dd, int npts, float[] savg, float[] ss)
    {
        Array.Clear(_ss);
        int nq = Symspec65(dd, npts);
        Array.Copy(_savg, savg, NSZ);
        Array.Copy(_ss, ss, _ss.Length);
        return nq;
    }

    internal int TestSync65(int nfa, int nfb, int nqsym, bool robust, float thresh, float[] caOut)
    {
        _thresh0 = thresh;
        var ca = new (float freq, float dt, float sync, float flip)[300];
        int n = Sync65(nfa, nfb, nqsym, ca, robust ? 1 : 0);
        for (int i = 0; i < 300; i++) { caOut[4 * i] = ca[i].freq; caOut[4 * i + 1] = ca[i].dt; caOut[4 * i + 2] = ca[i].sync; caOut[4 * i + 3] = ca[i].flip; }
        return n;
    }

    internal string TestDecode65a(float[] dd, int npts, bool newdat, float f0, int mode65, int ntrials, int ndepth, out float sync2,
        float[] a, ref float dt, out int nft, out float qual, out int nsmo)
    {
        bool nd = newdat;
        return Decode65a(dd, npts, ref nd, f0, 1, mode65, ntrials, 0, ndepth, out sync2, a, ref dt, out nft, out _, out qual, out nsmo);
    }

    internal void TestSubtract65(float[] dd, int npts, float f0, float dt, ReadOnlySpan<int> correct)
    {
        correct.CopyTo(_correct);
        Subtract65(dd, npts, f0, dt);
    }

    internal int[] Param => _param;
    internal int[] Correct => _correct;
    internal float[] S1 => _s1;
}
