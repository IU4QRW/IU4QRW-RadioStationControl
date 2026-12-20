using System.Globalization;
using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Parametri di MSK144 (come la GUI di WSJT-X: F Tol, frequenza RX, profondita', "Sh" e "SWL").</summary>
public sealed record Msk144Options
{
    /// <summary>Centro della ricerca in frequenza (Rx Freq della GUI; il segnale MSK144 sta a 1000..2000 Hz).</summary>
    public int RxFrequencyHz { get; init; } = 1500;
    /// <summary>Tolleranza in frequenza (F Tol, default 50 Hz in WSJT-X per MSK144).</summary>
    public int Ntol { get; init; } = 50;
    /// <summary>1 = solo ping brevi; 2 = medie di 4 frame; 3 = medie di 4, 5 e 7 frame.</summary>
    public int Depth { get; init; } = 3;
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
    /// <summary>"Sh": decodifica anche i messaggi brevi MSK40 diretti a MyCall/HisCall.</summary>
    public bool ShortMessages { get; init; }
    /// <summary>"SWL": messaggi brevi tra nominativi recenti e hash sconosciuti.</summary>
    public bool Swl { get; init; }
}

/// <summary>
/// Una decodifica MSK144 come la riga di mskrtd: UTC (hhmmss di inizio periodo), SNR, tempo dall'inizio
/// del periodo, frequenza (Hz, quella stimata del segnale), messaggio. Success: 1 = normale,
/// 2 = breve tra nominativi recenti, 3 = breve con hash sconosciuto (solo SWL).
/// </summary>
public readonly record struct Msk144Decode(int Utc, int Snr, float T, float Fest, int Freq, bool Short, int Success, string Message)
{
    /// <summary>Riga di WSJT-X: i6.6,i4,f5.1,i5,a4,a37.</summary>
    public string ConsoleLine() =>
        Utc.ToString("D6", CultureInfo.InvariantCulture) + Snr.ToString(CultureInfo.InvariantCulture).PadLeft(4) +
        T.ToString("F1", CultureInfo.InvariantCulture).PadLeft(5) + Freq.ToString(CultureInfo.InvariantCulture).PadLeft(5) +
        " &  " + F.Fix(Message, 37);
}

/// <summary>
/// Decoder MSK144 in tempo reale: port di mskrtd e delle routine che usa (analytic, msk144spd,
/// msk40spd, msk144sync, msk40sync, msk144_freq_search, msk40_freq_search, tweak1,
/// msk144decodeframe, msk40decodeframe, update_msk40_hasharray, parte di msk144signalquality) di
/// WSJT-X 3.0.2. Come nella GUI va chiamato ogni 3584 campioni (k = 3584*n dall'inizio del periodo,
/// n &gt;= 2) sugli ultimi 7168: lo stato (rumore, duplicati, nominativi recenti) passa da una chiamata
/// all'altra. Training dell'equalizzatore non supportato (coefficienti di fase nulli). Non thread-safe.
/// </summary>
public sealed class Msk144Decoder : IDisposable
{
    public const int BlockSamples = 3584, Nz = 7168;
    private const int Nspm = 864, Nfft1 = 8192, NPatterns = 4, NShMem = 50;
    private const int MaxRecent = MessagePacker77.MaxRecent;

    /// <summary>Stato di packjt77 (hash e nominativi recenti) usato in ricezione.</summary>
    public MessagePacker77 Packer { get; private set; } = new();

    // ---- SAVE di mskrtd
    private bool _first = true;
    private float _tsec0, _pnoise;
    private int _nutc00, _nsnrlast, _nsnrlastswl;
    private string _msglast = B37, _msglastswl = B37;
    private readonly int[,] _nhash = new int[MaxRecent + 1, MaxRecent + 1];      // 1-based, 0 all'avvio
    private readonly string[] _recentShmsgs = Enumerable.Repeat(B37, NShMem).ToArray();
    // ---- SAVE di msk40decodeframe
    private string _mycall0 = F.Fix("dummy", 12), _hiscall0 = F.Fix("dummy", 12);
    private int _ihash;

    private const string B37 = "                                     ";
    private static readonly int[,] IavPatterns = { { 1, 1, 1, 1, 0, 0, 0, 0 }, { 0, 0, 1, 1, 1, 1, 0, 0 }, { 1, 1, 1, 1, 1, 0, 0, 0 }, { 1, 1, 1, 1, 1, 1, 1, 0 } };
    private static readonly float[] Xmc = [2.0f, 4.5f, 2.5f, 3.5f];
    private static readonly int[,] NavPatterns = { { 0, 1, 0 }, { 1, 0, 0 }, { 0, 0, 1 }, { 1, 1, 0 }, { 0, 1, 1 }, { 1, 1, 1 } };
    private static readonly int[] S8 = [-1, 1, 1, 1, -1, -1, 1, -1];      // 2*s8-1
    private static readonly int[] S8r = [1, -1, 1, 1, -1, -1, -1, 1];     // 2*s8r-1

    // Impulsi a mezzo seno: con pi reale*4 (msk144sync, msk40sync) e reale*8 (decodeframe, spd)
    private static readonly float[] PpS = new float[12], PpD = new float[12], Rcw = new float[12];
    private static readonly float[] Cb144SRe = new float[42], Cb144SIm = new float[42], Cb144DRe = new float[42], Cb144DIm = new float[42];
    private static readonly float[] Cb40SRe = new float[42], Cb40SIm = new float[42], Cb40DRe = new float[42], Cb40DIm = new float[42];
    private static readonly float[] H = new float[Nfft1 / 2 + 1];

    static Msk144Decoder()
    {
        float pis = 4.0f * 0.785398185253143310546875f;       // 4.0*atan(1.0) in singola precisione
        double pid = 4.0 * Math.Atan(1.0);
        for (int i = 1; i <= 12; i++)
        {
            float a = (i - 1) * pis / 12.0f;
            PpS[i - 1] = Crt.Sinf(a);
            float ad = (float)((i - 1) * pid / 12.0);
            PpD[i - 1] = Crt.Sinf(ad);
            Rcw[i - 1] = (1 - Crt.Cosf(ad)) / 2;
        }
        BuildCb(PpS, S8, Cb144SRe, Cb144SIm);
        BuildCb(PpD, S8, Cb144DRe, Cb144DIm);
        BuildCb(PpS, S8r, Cb40SRe, Cb40SIm);
        BuildCb(PpD, S8r, Cb40DRe, Cb40DIm);

        // analytic: filtro passa banda a coseno rialzato centrato a 1500 Hz
        float df = 12000.0f / Nfft1;
        float pi = 4.0f * 0.785398185253143310546875f, t = 1.0f / 2000.0f, beta = 0.1f;
        for (int i = 1; i <= Nfft1 / 2 + 1; i++)
        {
            float ff = (i - 1) * df;
            float f = ff - 1500.0f;
            float h = 1.0f;
            float af = MathF.Abs(f);
            if (af > (1 - beta) / (2 * t) && af <= (1 + beta) / (2 * t))
                h = h * 0.5f * (1 + Crt.Cosf((pi * t / beta) * (af - (1 - beta) / (2 * t))));
            else if (af > (1 + beta) / (2 * t)) h = 0.0f;
            H[i - 1] = h;
        }
    }

    private static void BuildCb(float[] pp, int[] s, float[] cbi, float[] cbq)
    {
        for (int i = 0; i < 6; i++) cbq[i] = pp[6 + i] * s[0];
        for (int i = 0; i < 12; i++) { cbq[6 + i] = pp[i] * s[2]; cbq[18 + i] = pp[i] * s[4]; cbq[30 + i] = pp[i] * s[6]; }
        for (int i = 0; i < 12; i++) { cbi[i] = pp[i] * s[1]; cbi[12 + i] = pp[i] * s[3]; cbi[24 + i] = pp[i] * s[5]; }
        for (int i = 0; i < 6; i++) cbi[36 + i] = pp[i] * s[7];
    }

    // ---- buffer
    private readonly FftwC2C _fftBig = new(Nfft1, -1, withOpposite: true, flags: Fftw.Estimate);
    private readonly FftwC2C _fft864 = new(Nspm, -1, flags: Fftw.Estimate);
    private readonly FftwC2C _fft240 = new(240, -1, flags: Fftw.Estimate);
    private readonly float[] _cdRe = new float[Nfft1], _cdIm = new float[Nfft1];
    private readonly float[] _d = new float[Nz];
    private readonly float[] _t2Re = new float[8 * Nspm], _t2Im = new float[8 * Nspm];
    private readonly float[] _cRe = new float[Nspm], _cIm = new float[Nspm], _csRe = new float[Nspm], _csIm = new float[Nspm];
    private readonly float[] _ctRe = new float[Nspm], _ctIm = new float[Nspm];
    private readonly float[] _xcc = new float[Nspm], _xccs = new float[Nspm];
    private readonly float[] _soft = new float[144];
    private readonly float[] _sdRe = new float[3 * Nspm], _sdIm = new float[3 * Nspm];
    private readonly float[] _yRe = new float[Nspm], _yIm = new float[Nspm];
    private readonly float[] _aRe = new float[Nspm + 44], _aIm = new float[Nspm + 44];

    /// <summary>Riporta il decoder allo stato iniziale (compreso il packer).</summary>
    public void Reset()
    {
        _first = true;
        Packer = new MessagePacker77();
        Array.Clear(_nhash);
        for (int i = 0; i < NShMem; i++) _recentShmsgs[i] = B37;
        _mycall0 = F.Fix("dummy", 12); _hiscall0 = F.Fix("dummy", 12);
    }

    /// <summary>Sostituisce il packer (le prove lo azzerano come pk77w_reset nella DLL).</summary>
    internal void ResetPacker() => Packer = new MessagePacker77();

    /// <summary>
    /// Decodifica un periodo come la GUI: mskrtd a k = 3584*n (n &gt;= 2, k &lt;= 30 s) sugli ultimi 7168
    /// campioni, se entrambe le meta' contengono qualcosa. <paramref name="nutc0"/> = hhmmss di inizio periodo.
    /// </summary>
    public List<Msk144Decode> DecodePeriod(ReadOnlySpan<short> samples, int nutc0, Msk144Options o)
    {
        var res = new List<Msk144Decode>();
        for (int k = 2 * BlockSamples; k <= samples.Length && k <= 30 * 12000; k += BlockSamples)
            if (DecodeAt(samples[..k], nutc0, o) is { } x) res.Add(x);
        return res;
    }

    private readonly short[] _seg = new short[Nz];

    /// <summary>
    /// La chiamata di hspec al blocco k = <paramref name="received"/>.Length (multiplo di 3584, &gt;= 7168,
    /// campioni dall'inizio del periodo): hspec passa a mskrtd id2(k-7167:k), cioe' gli ultimi 7167
    /// campioni ricevuti seguiti da d2(k), non ancora arrivato e quindi 0 nella GUI in tempo reale.
    /// </summary>
    public Msk144Decode? DecodeAt(ReadOnlySpan<short> received, int nutc0, Msk144Options o)
    {
        int k = received.Length;
        if (k < Nz || k > 30 * 12000) return null;
        if (AllZero(received.Slice(k - Nz, BlockSamples)) || AllZero(received.Slice(k - BlockSamples, BlockSamples))) return null;
        received.Slice(k - Nz + 1, Nz - 1).CopyTo(_seg);
        _seg[Nz - 1] = 0;
        return Rtd(_seg, nutc0, (k - 7168) / 12000.0f, o);
    }

    private static bool AllZero(ReadOnlySpan<short> s) => s.IndexOfAnyExcept((short)0) < 0;

    /// <summary>mskrtd: una chiamata sugli ultimi 7168 campioni; <paramref name="tsec"/> = (k-7168)/12000.</summary>
    public Msk144Decode? Rtd(ReadOnlySpan<short> id2, int nutc0, float tsec, Msk144Options o)
    {
        if (id2.Length < Nz) throw new ArgumentException("servono 7168 campioni", nameof(id2));
        string mycall = F.Fix(o.MyCall ?? "", 12), hiscall = F.Fix(o.HisCall ?? "", 12);
        bool bshmsg = o.ShortMessages, bswl = o.Swl;
        int ntol = o.Ntol, ndepth = o.Depth;
        if (_first)
        {
            _tsec0 = tsec;
            _nutc00 = nutc0;
            _pnoise = -1.0f;
            Packer.ClearRecentCalls();
            for (int i = 0; i < NShMem; i++) _recentShmsgs[i] = B37;
            _msglast = B37; _msglastswl = B37;
            _nsnrlast = -99; _nsnrlastswl = -99;
            Packer.MyCall = mycall;
            Packer.DxCall = hiscall;
            _first = false;
        }
        float fc = o.RxFrequencyHz;
        if (F.Sub(Packer.MyCall13, 1, 12) != mycall || F.Sub(Packer.DxCall13, 1, 12) != hiscall) _first = true;
        if (_nutc00 != nutc0 || tsec < _tsec0)
        {
            _msglast = B37; _msglastswl = B37;
            _nsnrlast = -99; _nsnrlastswl = -99;
            _nutc00 = nutc0;
        }
        try
        {
            return RtdCore(id2, nutc0, tsec, fc, ntol, ndepth, mycall, hiscall, bshmsg, bswl);
        }
        finally { _tsec0 = tsec; }
    }

    private Msk144Decode? RtdCore(ReadOnlySpan<short> id2, int nutc0, float tsec, float fc, int ntol, int ndepth,
        string mycall, string hiscall, bool bshmsg, bool bswl)
    {
        const float tframe = Nspm / 12000.0f;
        string msgreceived = B37;
        float s = 0f;
        for (int i = 0; i < Nz; i++) { _d[i] = id2[i]; s += _d[i] * _d[i]; }
        float rms = MathF.Sqrt(s / Nz);
        if (rms < 1.0f) return null;
        float fac = 1.0f / rms;
        for (int i = 0; i < Nz; i++) _d[i] = fac * _d[i];
        Analytic(_d, Nz);

        float pmax = -99f;
        Span<float> pow = stackalloc float[8];
        for (int i = 0; i < 8; i++)
        {
            float acc = 0f;
            for (int j = i * Nspm; j < (i + 1) * Nspm; j++) acc += _cdRe[j] * _cdRe[j] + _cdIm[j] * _cdIm[j];
            pow[i] = acc * (rms * rms);
            pmax = MathF.Max(pmax, pow[i]);
        }
        float pavg = 0f;
        for (int i = 0; i < 8; i++) pavg += pow[i];
        pavg /= 8.0f;

        const int np = 8 * Nspm;
        int ndecodesuccess = Spd(false, np, ntol, fc, mycall, hiscall, bswl, ref msgreceived, out float fest, out float tdec);
        bool bshdecode = false;
        if (ndecodesuccess == 0 && (bshmsg || bswl))
        {
            ndecodesuccess = Spd(true, np, ntol, fc, mycall, hiscall, bswl, ref msgreceived, out fest, out tdec);
            if (ndecodesuccess >= 1) bshdecode = true;
        }
        bool decoded = false;
        if (ndecodesuccess >= 1)
        {
            tdec = tsec + tdec;
            decoded = true;
        }
        else
        {
            int npat = NPatterns;
            if (ndepth == 1) npat = 0;
            if (ndepth == 2) npat = 2;
            Span<int> npkloc = stackalloc int[2];
            int[] iavmask = new int[8];
            for (int iavg = 1; iavg <= npat && !decoded; iavg++)
            {
                int navg = 0;
                for (int k = 0; k < 8; k++) { iavmask[k] = IavPatterns[iavg - 1, k]; navg += iavmask[k]; }
                float deltaf = 10.0f / navg;
                Sync(false, _cdRe, _cdIm, 8, ntol, deltaf, iavmask, 2, fc, out fest, npkloc, out int nsync, out _);
                if (nsync == 0) continue;
                for (int ipk = 0; ipk < 2 && !decoded; ipk++)
                    for (int iss = 1; iss <= 3; iss++)
                    {
                        int ic0 = npkloc[ipk];
                        if (iss == 2) ic0 = Math.Max(1, ic0 - 1);
                        if (iss == 3) ic0 = Math.Min(Nspm, ic0 + 1);
                        CShift(_cRe, _cIm, ic0 - 1, _ctRe, _ctIm, Nspm);
                        ndecodesuccess = DecodeFrame144(_ctRe, _ctIm, _soft, ref msgreceived);
                        if (ndecodesuccess > 0)
                        {
                            tdec = tsec + Xmc[iavg - 1] * tframe;
                            decoded = true;
                            break;
                        }
                    }
            }
            if (!decoded)
            {
                if (_pnoise < 0) _pnoise = pavg;
                else if (pavg > _pnoise) _pnoise = 0.9f * _pnoise + 0.1f * pavg;
                else if (pavg < _pnoise) _pnoise = pavg;
                return null;
            }
        }

        // 900: decodifica riuscita, stima dell'SNR
        float snr0 = _pnoise > 0.0f ? 10.0f * Crt.Log10f(pmax / _pnoise - 1.0f) : 0.0f;
        int nsnr = NIntX86(snr0);
        if (!bshdecode) SignalQualitySideEffects(msgreceived);
        if (nsnr < -8) nsnr = -8;
        if (nsnr > 24) nsnr = 24;

        bool bflag = ndecodesuccess == 1 && (msgreceived != _msglast || nsnr > _nsnrlast || tsec < _tsec0);
        if (bflag)
        {
            _msglast = msgreceived;
            _nsnrlast = nsnr;
            if (!bshdecode) UpdateHashArray();
            return new Msk144Decode(nutc0, nsnr, tdec, fest, NIntX86(fest), bshdecode, ndecodesuccess, msgreceived.TrimEnd());
        }
        if (bswl && ndecodesuccess >= 2)
        {
            bool seenb4 = false;
            for (int i = 0; i < NShMem; i++) if (msgreceived == _recentShmsgs[i]) seenb4 = true;
            UpdateRecentShmsgs(msgreceived);
            bflag = seenb4 && (msgreceived != _msglastswl || nsnr > _nsnrlastswl || tsec < _tsec0) && nsnr > -6;
            if (bflag)
            {
                _msglastswl = msgreceived;
                _nsnrlastswl = nsnr;
                return new Msk144Decode(nutc0, nsnr, tdec, fest, NIntX86(fest), bshdecode, ndecodesuccess, msgreceived.TrimEnd());
            }
        }
        return null;
    }

    /// <summary>NINT di gfortran su x86: NaN e fuori intervallo danno INT_MIN.</summary>
    private static int NIntX86(float x)
    {
        if (float.IsNaN(x)) return int.MinValue;
        double r = Math.Round(x, MidpointRounding.AwayFromZero);
        return r >= int.MinValue && r <= int.MaxValue ? (int)r : int.MinValue;
    }

    private void UpdateRecentShmsgs(string message)
    {
        bool seen = false;
        for (int i = 0; i < NShMem; i++) if (_recentShmsgs[i] == message) seen = true;
        if (seen) return;
        for (int i = NShMem - 1; i >= 1; i--) _recentShmsgs[i] = _recentShmsgs[i - 1];
        _recentShmsgs[0] = message;
    }

    /// <summary>msk144signalquality senza training: conta solo genmsk_128_90 (pack77/unpack77 sul packer).</summary>
    private void SignalQualitySideEffects(string msg)
    {
        Span<int> it = stackalloc int[144];
        Msk144Codec.Gen(Packer, msg, 0, it, out _);
    }

    private void UpdateHashArray()
    {
        for (int i = 1; i <= MaxRecent; i++) for (int j = 1; j <= MaxRecent; j++) _nhash[i, j] = -1;
        for (int i = 1; i <= MaxRecent; i++)
            for (int j = i + 1; j <= MaxRecent; j++)
            {
                string ri = Packer.RecentCall13(i), rj = Packer.RecentCall13(j);
                if (F.Ch(ri, 1) != ' ' && F.Ch(rj, 1) != ' ')
                {
                    _nhash[i, j] = PairHash(F.Trim(ri) + " " + F.Trim(rj));
                    _nhash[j, i] = PairHash(F.Trim(rj) + " " + F.Trim(ri));
                }
            }
    }

    private static int PairHash(string s) => Msk144Codec.Hash37(Jt65Message.FmtMsg(F.Fix(s, 37))) & 4095;

    // =====================================================================  analytic

    /// <summary>analytic(d, npts, 8192, cdat, pc = 0, beq = .true.): segnale analitico filtrato in _cdRe/_cdIm.</summary>
    private void Analytic(float[] d, int npts)
    {
        const int nh = Nfft1 / 2;
        var c = _fftBig.Data;
        float fac = 2.0f / Nfft1;
        c.Clear();
        for (int i = 0; i < npts; i++) c[2 * i] = fac * d[i];
        _fftBig.Execute();
        for (int i = 0; i <= nh; i++)
        {
            float a = H[i] * 1.0f, b = H[i] * 0.0f;          // h*corr con corr = (1,0)
            float cr = c[2 * i], ci = c[2 * i + 1];
            c[2 * i] = a * cr - b * ci;
            c[2 * i + 1] = a * ci + b * cr;
        }
        c[0] = 0.5f * c[0]; c[1] = 0.5f * c[1];
        c[(2 * (nh + 1))..].Clear();
        _fftBig.ExecuteOpposite();
        for (int i = 0; i < Nfft1; i++) { _cdRe[i] = c[2 * i]; _cdIm[i] = c[2 * i + 1]; }
    }

    // =====================================================================  short ping decoder

    /// <summary>msk144spd (is40 = false) o msk40spd (is40 = true) su cdat(1:n).</summary>
    private int Spd(bool is40, int n, int ntol, float fc, string mycall, string hiscall, bool bswl,
        ref string msgreceived, out float fret, out float tret)
    {
        int nspm = is40 ? 240 : Nspm, step = is40 ? 60 : 216, maxsteps = is40 ? 150 : 100;
        float thr1 = is40 ? 3.5f : 3.0f;
        const double fs = 12000.0;
        double df = fs / nspm;
        var fft = is40 ? _fft240 : _fft864;
        fret = 0; tret = 0;

        int nstep = (n - nspm) / step;
        var detmet = new float[maxsteps + 1];
        var detmet2 = new float[maxsteps + 1];
        var detfer = new float[maxsteps + 1];
        Array.Fill(detfer, -999.99f);
        int nfhi = (int)(2 * (fc + 500)), nflo = (int)(2 * (fc - 500));
        int ihlo = F.NInt((nfhi - 2 * ntol) / df) + 1;
        int ihhi = F.NInt((nfhi + 2 * ntol) / df) + 1;
        int illo = F.NInt((nflo - 2 * ntol) / df) + 1;
        int ilhi = F.NInt((nflo + 2 * ntol) / df) + 1;
        int i2000 = F.NInt(nflo / df) + 1;
        int i4000 = F.NInt(nfhi / df) + 1;
        var c = fft.Data;
        var tonespec = new float[nspm + 1];        // 1-based
        for (int istp = 1; istp <= nstep; istp++)
        {
            int ns = 1 + step * (istp - 1), ne = ns + nspm - 1;
            if (ne > n) break;
            for (int i = 0; i < nspm; i++)
            {
                float a = _cdRe[ns - 1 + i], b = _cdIm[ns - 1 + i];
                c[2 * i] = a * a - b * b;
                c[2 * i + 1] = a * b + b * a;
            }
            for (int i = 0; i < 12; i++)
            {
                c[2 * i] *= Rcw[i]; c[2 * i + 1] *= Rcw[i];
                int j = nspm - 12 + i;
                c[2 * j] *= Rcw[11 - i]; c[2 * j + 1] *= Rcw[11 - i];
            }
            fft.Execute();
            for (int i = 1; i <= nspm; i++) { float v = Crt.CAbs(c[2 * (i - 1)], c[2 * (i - 1) + 1]); tonespec[i] = v * v; }

            int ihpk = MaxLocMasked(tonespec, ihlo, ihhi);
            float deltah = -CDivRe(Sub(c, ihpk - 1, ihpk + 1, out float nhi), nhi, Den(c, ihpk, out float dhi), dhi);
            float ah = tonespec[ihpk];
            float ahavp = (MaskedSum(tonespec, ihlo, ihhi) - ah) / (ihhi - ihlo + 1);
            float trath = ah / (ahavp + 0.01f);
            int ilpk = MaxLocMasked(tonespec, illo, ilhi);
            float deltal = -CDivRe(Sub(c, ilpk - 1, ilpk + 1, out float nli), nli, Den(c, ilpk, out float dli), dli);
            float al = tonespec[ilpk];
            float alavp = (MaskedSum(tonespec, illo, ilhi) - al) / (ilhi - illo + 1);
            float tratl = al / (alavp + 0.01f);
            float ferrh = (float)(((ihpk + deltah) - i4000) * df / 2.0);
            float ferrl = (float)(((ilpk + deltal) - i2000) * df / 2.0);
            float ferr = ah >= al ? ferrh : ferrl;
            detmet[istp] = MathF.Max(ah, al);
            detmet2[istp] = MathF.Max(trath, tratl);
            detfer[istp] = ferr;
        }

        var arr = new float[nstep + 1];
        for (int i = 1; i <= nstep; i++) arr[i] = detmet[i];
        var indices = new int[nstep + 1];
        Ldpc174_91Decoder.Indexx(arr, nstep, indices);
        float xmed = detmet[indices[nstep / 4]];
        for (int i = 1; i <= maxsteps; i++) detmet[i] = detmet[i] / xmed;

        const int maxcand = 5;
        Span<int> nstart = stackalloc int[maxcand];
        Span<float> ferrs = stackalloc float[maxcand], snrs = stackalloc float[maxcand];
        int ndet = 0;
        for (int ip = 1; ip <= maxcand; ip++)
        {
            int il = MaxLoc(detmet, nstep);
            if (detmet[il] < thr1) break;
            if (MathF.Abs(detfer[il]) <= ntol)
            {
                nstart[ndet] = 1 + (il - 1) * step + 1;
                ferrs[ndet] = detfer[il];
                snrs[ndet] = 12.0f * Crt.Log10f(detmet[il]) / 2 - 9.0f;
                ndet++;
            }
            detmet[il] = 0.0f;
        }
        if (ndet < 3)
        {
            int nloop = maxcand - ndet;
            for (int ip = 1; ip <= nloop; ip++)
            {
                int il = MaxLoc(detmet2, nstep);
                if (detmet2[il] < 12.0f) break;
                if (MathF.Abs(detfer[il]) <= ntol)
                {
                    nstart[ndet] = 1 + (il - 1) * step + 1;
                    ferrs[ndet] = detfer[il];
                    snrs[ndet] = 12.0f * Crt.Log10f(detmet2[il]) / 2 - 9.0f;
                    ndet++;
                }
                detmet2[il] = 0.0f;
            }
        }

        msgreceived = B37;
        int ntol0 = is40 ? 29 : 8;
        float deltaf = is40 ? 7.2f : 2.0f;
        Span<int> npkloc = stackalloc int[2];
        int[] navmask = new int[3];
        for (int icand = 0; icand < ndet; icand++)
        {
            int ib = Math.Max(1, nstart[icand] - nspm);
            int ie = ib - 1 + 3 * nspm;
            if (ie > n) { ie = n; ib = ie - 3 * nspm + 1; }
            Array.Copy(_cdRe, ib - 1, _sdRe, 0, 3 * nspm);
            Array.Copy(_cdIm, ib - 1, _sdIm, 0, 3 * nspm);
            float fo = fc + ferrs[icand];
            float xsnr = snrs[icand];
            for (int iav = 0; iav < 6; iav++)
            {
                int navg = 0;
                for (int k = 0; k < 3; k++) { navmask[k] = NavPatterns[iav, k]; navg += navmask[k]; }
                Sync(is40, _sdRe, _sdIm, 3, ntol0, deltaf, navmask, 2, fo, out float fest, npkloc, out int nsync, out _);
                if (nsync == 0) continue;
                for (int ipk = 0; ipk < 2; ipk++)
                    for (int iss = 1; iss <= 3; iss++)
                    {
                        int ic0 = npkloc[ipk];
                        if (iss == 2) ic0 = Math.Max(1, ic0 - 1);
                        if (iss == 3) ic0 = Math.Min(nspm, ic0 + 1);
                        CShift(_cRe, _cIm, ic0 - 1, _ctRe, _ctIm, nspm);
                        int nd = is40 ? DecodeFrame40(_ctRe, _ctIm, mycall, hiscall, xsnr, bswl, ref msgreceived)
                                      : DecodeFrame144(_ctRe, _ctIm, _soft, ref msgreceived);
                        if (nd > 0)
                        {
                            tret = (float)((nstart[icand] + nspm / 2) / fs);
                            fret = fest;
                            return nd;
                        }
                    }
            }
        }
        return 0;
    }

    private static float Sub(Span<float> c, int i1, int i2, out float im)
    {
        im = c[2 * (i1 - 1) + 1] - c[2 * (i2 - 1) + 1];
        return c[2 * (i1 - 1)] - c[2 * (i2 - 1)];
    }

    /// <summary>2*c(i) - c(i-1) - c(i+1).</summary>
    private static float Den(Span<float> c, int i, out float im)
    {
        im = 2 * c[2 * (i - 1) + 1] - c[2 * (i - 2) + 1] - c[2 * i + 1];
        return 2 * c[2 * (i - 1)] - c[2 * (i - 2)] - c[2 * i];
    }

    /// <summary>Parte reale di a/b con l'algoritmo di Smith di gcc (Fortran, -fcx-fortran-rules).</summary>
    private static float CDivRe(float ar, float ai, float br, float bi)
    {
        if (MathF.Abs(br) < MathF.Abs(bi))
        {
            float ratio = br / bi;
            float div = br * ratio + bi;
            float tr = ar * ratio + ai;
            return tr / div;
        }
        else
        {
            float ratio = bi / br;
            float div = bi * ratio + br;
            float tr = ai * ratio + ar;
            return tr / div;
        }
    }

    /// <summary>maxloc(a(1:n)) di gfortran (1-based, NaN ignorati, 1 se tutti NaN).</summary>
    private static int MaxLoc(float[] a, int n)
    {
        int idx = 0;
        for (int i = 1; i <= n; i++)
            if (!float.IsNaN(a[i]) && (idx == 0 || a[i] > a[idx])) idx = i;
        return idx == 0 && n > 0 ? 1 : idx;
    }

    /// <summary>maxloc(a, mask) con la maschera vera in lo..hi (indici 1-based).</summary>
    private static int MaxLocMasked(float[] a, int lo, int hi)
    {
        int idx = 0;
        for (int i = lo; i <= hi; i++)
            if (!float.IsNaN(a[i]) && (idx == 0 || a[i] > a[idx])) idx = i;
        return idx == 0 && hi >= lo ? lo : idx;
    }

    private static float MaskedSum(float[] a, int lo, int hi)
    {
        float s = 0f;
        for (int i = lo; i <= hi; i++) s += a[i];
        return s;
    }

    /// <summary>dst = cshift(src, sh) su n elementi.</summary>
    private static void CShift(float[] sre, float[] sim, int sh, float[] dre, float[] dim, int n)
    {
        for (int i = 0; i < n; i++) { int j = (i + sh) % n; dre[i] = sre[j]; dim[i] = sim[j]; }
    }

    // =====================================================================  sync

    /// <summary>
    /// msk144sync / msk40sync (+ *_freq_search): media coerente dei frame indicati da navmask alla
    /// frequenza che massimizza la correlazione con la parola di sincronismo. Uscita in _cRe/_cIm.
    /// </summary>
    private unsafe void Sync(bool is40, float[] cdRe, float[] cdIm, int nframes, int ntol, float delf, int[] navmask, int npeaks,
        float fc, out float fest, Span<int> npklocs, out int nsuccess, out float xmax)
    {
        int nspm = is40 ? 240 : Nspm;
        var cbr = is40 ? Cb40SRe : Cb144SRe;
        var cbi = is40 ? Cb40SIm : Cb144SIm;
        int n = nframes * nspm;
        int navg = 0;
        for (int i = 0; i < nframes; i++) navg += navmask[i];
        float fac = is40 ? 1.0f / (24.0f * MathF.Sqrt(navg)) : 1.0f / (48.0f * MathF.Sqrt(navg));
        int nf = F.NInt(ntol / delf);
        xmax = 0.0f;
        float bestf = 0.0f;
        Array.Clear(_csRe, 0, nspm); Array.Clear(_csIm, 0, nspm); Array.Clear(_xccs, 0, nspm);
        for (int ifr = -nf; ifr <= nf; ifr++)
        {
            float ferr = ifr * delf;
            Tweak1(cdRe, cdIm, n, -(fc + ferr), _t2Re, _t2Im);
            Array.Clear(_yRe, 0, nspm); Array.Clear(_yIm, 0, nspm);
            for (int i = 0; i < nframes; i++)
            {
                if (navmask[i] != 1) continue;
                int ib = i * nspm;
                for (int k = 0; k < nspm; k++) { _yRe[k] = _yRe[k] + _t2Re[ib + k]; _yIm[k] = _yIm[k] + _t2Im[ib + k]; }
            }
            // A(m) = ct2(1+m) [+ ct2(337+m)] per m = 0 .. nspm+40 (stesse somme di WSJT-X, calcolate una volta)
            for (int m = 0; m < nspm + 41; m++)
            {
                int j1 = m % nspm;
                float ar = _yRe[j1], ai = _yIm[j1];
                if (!is40)
                {
                    int j2 = (336 + m) % nspm;
                    ar = ar + _yRe[j2]; ai = ai + _yIm[j2];
                }
                _aRe[m] = ar; _aIm[m] = ai;
            }
            float xb = float.NaN;
            bool any = false;
            fixed (float* pa = _aRe, pb = _aIm, pr = cbr, pi = cbi, px = _xcc)
            {
                // 4 sfasamenti alla volta (accumulatori indipendenti, ordine delle somme invariato)
                for (int ish = 0; ish < nspm; ish += 4)
                {
                    float r0 = 0f, r1 = 0f, r2 = 0f, r3 = 0f, i0 = 0f, i1 = 0f, i2 = 0f, i3 = 0f;
                    float* qa = pa + ish, qb = pb + ish;
                    for (int k = 0; k < 42; k++)
                    {
                        float br = pr[k], bi = pi[k];
                        float a0 = qa[k], b0 = qb[k], a1 = qa[k + 1], b1 = qb[k + 1];
                        float a2 = qa[k + 2], b2 = qb[k + 2], a3 = qa[k + 3], b3 = qb[k + 3];
                        r0 += a0 * br + b0 * bi; i0 += a0 * bi - b0 * br;
                        r1 += a1 * br + b1 * bi; i1 += a1 * bi - b1 * br;
                        r2 += a2 * br + b2 * bi; i2 += a2 * bi - b2 * br;
                        r3 += a3 * br + b3 * bi; i3 += a3 * bi - b3 * br;
                    }
                    px[ish] = Crt.CAbs(r0, i0); px[ish + 1] = Crt.CAbs(r1, i1);
                    px[ish + 2] = Crt.CAbs(r2, i2); px[ish + 3] = Crt.CAbs(r3, i3);
                }
                for (int ish = 0; ish < nspm; ish++)
                {
                    float v = px[ish];
                    if (!float.IsNaN(v) && (!any || v > xb)) { xb = v; any = true; }
                }
            }
            xb *= fac;
            if (xb > xmax)
            {
                xmax = xb;
                bestf = ferr;
                Array.Copy(_yRe, _csRe, nspm); Array.Copy(_yIm, _csIm, nspm);
                Array.Copy(_xcc, _xccs, nspm);
            }
        }
        fest = fc + bestf;
        Array.Copy(_csRe, _cRe, nspm); Array.Copy(_csIm, _cIm, nspm);
        // msk144sync/msk40sync passano xccs(1,id) a un argomento dichiarato xccs(0:NSPM-1): nel
        // chiamante xcc(k) = xcc_ricerca(k-1) e xcc(0) non e' mai scritto (memoria non inizializzata
        // in WSJT-X, qui 0). I picchi risultano quindi spostati di un campione.
        var xcc = _xcc;
        xcc[0] = 0.0f;
        for (int i = 1; i < nspm; i++) xcc[i] = _xccs[i - 1];
        for (int ipk = 0; ipk < npeaks; ipk++)
        {
            int idx = -1;
            for (int i = 0; i < nspm; i++)
                if (!float.IsNaN(xcc[i]) && (idx < 0 || xcc[i] > xcc[idx])) idx = i;
            int ic2 = idx < 0 ? 1 : idx + 1;
            npklocs[ipk] = ic2;
            for (int i = Math.Max(0, ic2 - 7); i <= Math.Min(nspm - 1, ic2 + 7); i++) xcc[i] = 0.0f;
        }
        nsuccess = xmax >= 1.3f ? 1 : 0;
    }

    /// <summary>tweak1: cb = ca * exp(i*2*pi*f0*t), fasore in doppia precisione con passo in singola.</summary>
    private static unsafe void Tweak1(float[] caRe, float[] caIm, int jz, float f0, float[] cbRe, float[] cbIm)
    {
        const double twopi = 6.283185307179586;
        float dphi = (float)(twopi * f0 / 12000.0);
        double sr = Crt.Cosf(dphi), si = Crt.Sinf(dphi);
        double wr = 1.0, wi = 0.0;
        for (int i = 0; i < jz; i++)
        {
            double nr = wr * sr - wi * si;
            double ni = wr * si + wi * sr;
            wr = nr; wi = ni;
            float w4r = (float)wr, w4i = (float)wi;
            float ar = caRe[i], ai = caIm[i];
            cbRe[i] = w4r * ar - w4i * ai;
            cbIm[i] = w4r * ai + w4i * ar;
        }
    }

    // =====================================================================  frame

    /// <summary>msk144decodeframe: fase, filtro adattato, LDPC (128,90), unpack77. 1 se decodificato.</summary>
    private int DecodeFrame144(float[] cre, float[] cim, float[] softbits, ref string msgreceived)
    {
        msgreceived = B37;
        float ar = 0f, ai = 0f, br = 0f, bi = 0f;
        for (int k = 0; k < 42; k++)
        {
            ar += cre[k] * Cb144DRe[k] + cim[k] * Cb144DIm[k];
            ai += cim[k] * Cb144DRe[k] - cre[k] * Cb144DIm[k];
            int j = 336 + k;
            br += cre[j] * Cb144DRe[k] + cim[j] * Cb144DIm[k];
            bi += cim[j] * Cb144DRe[k] - cre[j] * Cb144DIm[k];
        }
        float phase0 = Crt.Atan2f(ai + bi, ar + br);
        RemovePhase(cre, cim, Nspm, phase0);

        float s1 = 0f, s2 = 0f;
        for (int k = 0; k < 6; k++) s1 += cim[k] * PpD[6 + k];
        for (int k = 0; k < 6; k++) s2 += cim[Nspm - 6 + k] * PpD[k];
        softbits[0] = s1 + s2;
        float s3 = 0f;
        for (int k = 0; k < 12; k++) s3 += cre[k] * PpD[k];
        softbits[1] = s3;
        for (int i = 2; i <= 72; i++)
        {
            float a = 0f, b = 0f;
            int o1 = (i - 1) * 12 - 6, o2 = 6 + (i - 1) * 12 - 6;
            for (int k = 0; k < 12; k++) a += cim[o1 + k] * PpD[k];
            for (int k = 0; k < 12; k++) b += cre[o2 + k] * PpD[k];
            softbits[2 * i - 2] = a;
            softbits[2 * i - 1] = b;
        }
        int sum1 = 0, sum2 = 0;
        for (int i = 0; i < 8; i++)
        {
            sum1 += (2 * (softbits[i] >= 0.0f ? 1 : 0) - 1) * S8[i];
            sum2 += (2 * (softbits[56 + i] >= 0.0f ? 1 : 0) - 1) * S8[i];
        }
        int nbadsync = (8 - sum1) / 2 + (8 - sum2) / 2;
        if (nbadsync > 4) return 0;

        Normalize(softbits, 144);
        const float sigma = 0.60f;
        Span<float> llr = stackalloc float[128];
        for (int i = 0; i < 48; i++) llr[i] = softbits[8 + i];
        for (int i = 0; i < 80; i++) llr[48 + i] = softbits[64 + i];
        for (int i = 0; i < 128; i++) llr[i] = 2.0f * llr[i] / (sigma * sigma);
        Span<byte> decoded77 = stackalloc byte[77];
        Span<byte> cw = stackalloc byte[128];
        decoded77.Clear();
        int nharderror = Ldpc128_90.BpDecode(llr, 10, decoded77, cw, out _);
        if (nharderror < 0 || nharderror >= 18) return 0;
        var sb = new char[77];
        for (int i = 0; i < 77; i++) sb[i] = decoded77[i] != 0 ? '1' : '0';
        string c77 = new(sb);
        int n3 = (int)F.ReadBits(c77, 72, 3), i3 = (int)F.ReadBits(c77, 75, 3);
        if ((i3 == 0 && (n3 == 1 || n3 == 3 || n3 == 4 || n3 > 5)) || i3 == 3 || i3 > 5) return 0;
        msgreceived = F.Fix(Packer.Unpack77(c77, 1, out bool ok), 37);
        return ok ? 1 : 0;
    }

    private static void RemovePhase(float[] cre, float[] cim, int n, float phase0)
    {
        float fr = Crt.Cosf(phase0), fi = Crt.Sinf(phase0);
        float nfi = -fi;
        for (int k = 0; k < n; k++)
        {
            float r = cre[k], i = cim[k];
            cre[k] = r * fr - i * nfi;
            cim[k] = r * nfi + i * fr;
        }
    }

    private static void Normalize(float[] softbits, int n)
    {
        float sav = 0f, s2av = 0f;
        for (int i = 0; i < n; i++) sav += softbits[i];
        sav /= n;
        for (int i = 0; i < n; i++) s2av += softbits[i] * softbits[i];
        s2av /= n;
        float ssig = MathF.Sqrt(s2av - sav * sav);
        for (int i = 0; i < n; i++) softbits[i] = softbits[i] / ssig;
    }

    /// <summary>msk40decodeframe: messaggi brevi "&lt;CALL1 CALL2&gt; RPT" (hash a 12 bit + rapporto a 4 bit).</summary>
    private int DecodeFrame40(float[] cre, float[] cim, string mycall, string hiscall, float xsnr, bool bswl, ref string msgreceived)
    {
        const int nspm = 240;
        if (mycall != _mycall0 || hiscall != _hiscall0)
        {
            string hashmsg = F.Fix(F.Trim(mycall) + " " + F.Trim(hiscall), 37);
            if (hashmsg.Trim().Length > 0 && hiscall.Trim().Length > 0)
                _ihash = Msk144Codec.Hash37(Jt65Message.FmtMsg(hashmsg)) & 4095;
            else _ihash = 9999;
            _mycall0 = mycall;
            _hiscall0 = hiscall;
        }
        msgreceived = B37;
        float ar = 0f, ai = 0f;
        for (int k = 0; k < 42; k++)
        {
            ar += cre[k] * Cb40DRe[k] + cim[k] * Cb40DIm[k];
            ai += cim[k] * Cb40DRe[k] - cre[k] * Cb40DIm[k];
        }
        float phase0 = Crt.Atan2f(ai, ar);
        RemovePhase(cre, cim, nspm, phase0);

        var softbits = new float[40];
        float s1 = 0f, s2 = 0f;
        for (int k = 0; k < 6; k++) s1 += cim[k] * PpD[6 + k];
        for (int k = 0; k < 6; k++) s2 += cim[nspm - 6 + k] * PpD[k];
        softbits[0] = s1 + s2;
        float s3 = 0f;
        for (int k = 0; k < 12; k++) s3 += cre[k] * PpD[k];
        softbits[1] = s3;
        for (int i = 2; i <= 20; i++)
        {
            float a = 0f, b = 0f;
            int o1 = (i - 1) * 12 - 6, o2 = 6 + (i - 1) * 12 - 6;
            for (int k = 0; k < 12; k++) a += cim[o1 + k] * PpD[k];
            for (int k = 0; k < 12; k++) b += cre[o2 + k] * PpD[k];
            softbits[2 * i - 2] = a;
            softbits[2 * i - 1] = b;
        }
        Span<int> hardbits = stackalloc int[40];
        for (int i = 0; i < 40; i++) hardbits[i] = softbits[i] >= 0.0f ? 1 : 0;
        int sum1 = 0;
        for (int i = 0; i < 8; i++) sum1 += (2 * hardbits[i] - 1) * S8r[i];
        if ((8 - sum1) / 2 > 3) return 0;

        Normalize(softbits, 40);
        float sigma = 0.75f;
        if (xsnr < 0.0f) sigma = 0.75f - 0.11f * xsnr;
        Span<float> llr = stackalloc float[32];
        for (int i = 0; i < 32; i++) llr[i] = 2.0f * softbits[8 + i] / (sigma * sigma);
        Span<byte> decoded = stackalloc byte[16];
        decoded.Clear();
        int niterations = Ldpc32_16.BpDecode(llr, 5, decoded);
        if (niterations < 0) return 0;
        Span<byte> cw = stackalloc byte[32];
        Ldpc32_16.Encode(decoded, cw);
        int nhammd = 0;
        float cord = 0.0f;
        for (int i = 0; i < 32; i++)
            if (cw[i] != hardbits[i + 8]) { nhammd++; cord += MathF.Abs(softbits[i + 8]); }
        int imsg = 0;
        for (int i = 1; i <= 16; i++) imsg = (imsg << 1) + (decoded[16 - i] & 1);
        int nrxrpt = imsg & 15;
        int nrxhash = (imsg - nrxrpt) / 16;
        if (nhammd <= 4 && cord < 0.65f && nrxhash == _ihash && nrxrpt >= 7)
        {
            msgreceived = F.Fix("<" + F.Trim(mycall) + " " + F.Trim(hiscall) + "> " + Msk144Codec.Rpt[nrxrpt], 37);
            return 1;
        }
        if (bswl && nhammd <= 4 && cord < 0.65f && nrxrpt >= 7)
        {
            int nsuccess = 0;
            for (int i = 1; i <= MaxRecent; i++)
                for (int j = i + 1; j <= MaxRecent; j++)
                {
                    if (nrxhash == _nhash[i, j])
                    {
                        nsuccess = 2;
                        msgreceived = F.Fix("<" + F.Trim(Packer.RecentCall13(i)) + " " + F.Trim(Packer.RecentCall13(j)) + "> " + Msk144Codec.Rpt[nrxrpt], 37);
                    }
                    else if (nrxhash == _nhash[j, i])
                    {
                        nsuccess = 2;
                        msgreceived = F.Fix("<" + F.Trim(Packer.RecentCall13(j)) + " " + F.Trim(Packer.RecentCall13(i)) + "> " + Msk144Codec.Rpt[nrxrpt], 37);
                    }
                }
            if (nsuccess == 0)
            {
                nsuccess = 3;
                msgreceived = F.Fix("<" + nrxhash.ToString("D4", CultureInfo.InvariantCulture) + "> " + Msk144Codec.Rpt[nrxrpt], 37);
            }
            return nsuccess;
        }
        return 0;
    }

    // =====================================================================  prove

    /// <summary>Per le prove: analytic su d (7168 campioni gia' normalizzati), uscita 8192 complessi.</summary>
    internal void TestAnalytic(ReadOnlySpan<float> d, float[] re, float[] im)
    {
        d.CopyTo(_d);
        Analytic(_d, Nz);
        Array.Copy(_cdRe, re, Nfft1); Array.Copy(_cdIm, im, Nfft1);
    }

    /// <summary>Per le prove: msk144spd/msk40spd sul segnale analitico (6912 complessi).</summary>
    internal int TestSpd(bool is40, float[] re, float[] im, int ntol, float fc, string mycall, string hiscall, bool bswl,
        out string msg, out float fret, out float tret)
    {
        Array.Copy(re, _cdRe, 8 * Nspm); Array.Copy(im, _cdIm, 8 * Nspm);
        msg = B37;
        int r = Spd(is40, 8 * Nspm, ntol, fc, F.Fix(mycall, 12), F.Fix(hiscall, 12), bswl, ref msg, out fret, out tret);
        return r;
    }

    /// <summary>Per le prove: msk144sync su cdat (nframes*864 complessi); uscita c in cOutRe/cOutIm.</summary>
    internal int TestSync144(float[] re, float[] im, int nframes, int ntol, float delf, int[] navmask, float fc,
        out float fest, int[] npk, out float xmax, float[] cOutRe, float[] cOutIm)
    {
        int nsucc;
        Sync(false, re, im, nframes, ntol, delf, navmask, 2, fc, out fest, npk, out nsucc, out xmax);
        Array.Copy(_cRe, cOutRe, Nspm); Array.Copy(_cIm, cOutIm, Nspm);
        return nsucc;
    }

    /// <summary>Per le prove: msk144decodeframe (c viene modificato come in WSJT-X).</summary>
    internal int TestFrame144(float[] re, float[] im, float[] softbits, out string msg)
    {
        msg = B37;
        return DecodeFrame144(re, im, softbits, ref msg);
    }

    public void Dispose()
    {
        _fftBig.Dispose();
        _fft864.Dispose();
        _fft240.Dispose();
    }
}
