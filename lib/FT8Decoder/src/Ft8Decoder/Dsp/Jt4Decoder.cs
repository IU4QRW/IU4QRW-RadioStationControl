using System.Globalization;
using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Parametri del decoder JT4 (decoder.f90, nmode 4; default della GUI di WSJT-X).</summary>
public sealed record Jt4Options
{
    /// <summary>Sottomodo 0..6 = A..G (spaziatura 4,375 Hz x 1, 2, 4, 9, 18, 36, 72).</summary>
    public int SubMode { get; init; }
    /// <summary>Frequenza RX (Hz, tono piu' basso); JT4 decodifica un solo segnale entro +/- Ntol.</summary>
    public int NfQso { get; init; } = 1500;
    /// <summary>Tolleranza in frequenza (Ftol, default 50 Hz).</summary>
    public int Ntol { get; init; } = 50;
    /// <summary>ndepth: bit 0-2 profondita' (>= 2: soglia piu' bassa per la ricerca profonda), 16 = media dei
    /// periodi ("Include averaging"), 32 = ricerca profonda ("Include correlation", con CALL3.TXT).</summary>
    public int Depth { get; init; } = 3;
    /// <summary>Sync minimo aggiuntivo (spinbox "Sync" della GUI, default 0).</summary>
    public int MinSync { get; init; }
    /// <summary>Larghezza minima (minw, 0 nella GUI).</summary>
    public int MinW { get; init; }
    /// <summary>Azzera la media dei periodi prima di questa decodifica ("Clear Avg").</summary>
    public bool ClearAverage { get; init; }
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
    public string HisGrid { get; init; } = "";
    /// <summary>Cartella di CALL3.TXT per la ricerca profonda (data_dir di WSJT-X); null = solo HisCall.</summary>
    public string? DataDir { get; init; }
}

/// <summary>
/// Una riga del decoder JT4 (jt4_decoded di decoder.f90). Senza sincronismo (<see cref="HaveSync"/> falso)
/// c'e' solo la riga "UTC dB DT Freq"; con sincronismo ma senza messaggio, il messaggio e' vuoto.
/// </summary>
/// <param name="Sync">'*' normale, '#' sincronismo invertito (messaggi "OOO").</param>
/// <param name="IsDeep">Dalla ricerca profonda (deep4): <see cref="Qual"/> e' la qualita'.</param>
/// <param name="IsAverage">Dalla media dei periodi: <see cref="Ave"/> periodi mediati.</param>
public readonly record struct Jt4Decode(int Snr, float Dt, int Freq, bool HaveSync, char Sync, bool IsDeep, string Message,
    float Qual, int Ich, bool IsAverage, int Ave)
{
    /// <summary>Riga come decoder.f90: i4.4,i4,f5.1,i5,1x,'$',a1,1x,a22,1x,a3 (flag f/d + qualita' + periodi).</summary>
    public string ConsoleLine(int nutc)
    {
        var ci = CultureInfo.InvariantCulture;
        string head = nutc.ToString("D4", ci) + Snr.ToString(ci).PadLeft(4) + Dt.ToString("F1", ci).PadLeft(5) +
                      Freq.ToString(ci).PadLeft(5) + " $";
        if (!HaveSync) return head;
        string decoded = F.Fix(Message, 22);
        string cflags = "   ";
        if (decoded != new string(' ', 22))
        {
            cflags = "f  ";
            if (IsDeep)
            {
                char q = Qual >= 10.0f ? '*' : (char)('0' + Math.Min((int)Qual, 9));
                cflags = "d" + q + " ";
                if (Qual < 3.0f) decoded = decoded[..21] + "?";
            }
            if (IsAverage)
            {
                char a = Ave >= 10 ? '*' : (char)('0' + Math.Min(Ave, 9));
                cflags = cflags[..2] + a;
                if (cflags[0] == 'f') cflags = "f" + a + " ";
            }
        }
        return head + Sync + " " + decoded + " " + cflags;
    }
}

/// <summary>Una riga della tabella della media (jt4_average di decoder.f90, file avemsg.txt).</summary>
public readonly record struct Jt4AverageLine(bool Used, int Utc, float Sync, float Dt, int Freq, bool Flip)
{
    /// <summary>a1,i5.4,f6.1,f6.2,i6,1x,a1</summary>
    public string Line()
    {
        var ci = CultureInfo.InvariantCulture;
        return (Used ? "$" : ".") + Utc.ToString("D4", ci).PadLeft(5) + Sync.ToString("F1", ci).PadLeft(6) +
               Dt.ToString("F2", ci).PadLeft(6) + Freq.ToString(ci).PadLeft(6) + " " + (Flip ? "$" : "*");
    }
}

/// <summary>
/// Port in C# del decoder JT4 di WSJT-X 3.0.2 (decoder.f90 nmode 4: wav11, jt4_decode: lpf1, wsjt4,
/// sync4, ps4, xcor4, slope, peakup, decode4, extract4, deep4, avg4, getsnr, averms, smo121), identico
/// al bit alla DLL compilata dai sorgenti originali. Lo stato che il Fortran conserva tra le chiamate
/// (modulo jt4, variabili SAVE di wsjt4, avg4, sync4, xcor4, deep4) e' per istanza.
/// JT4 decodifica un solo segnale per periodo, entro +/- Ntol dalla frequenza RX.
/// </summary>
public sealed class Jt4Decoder : IDisposable
{
    private const int NZ12 = 60 * 12000;
    private const int MaxAve = 64;
    private const int NH = 1260, NSMax = 525;

    private readonly FftwR2CC2R _wav = new(64 * 12000, 64 * 11025);
    private readonly FftwR2CC2R _lpf = new(64 * 11025, 32 * 11025);
    private readonly FftwR2C _ps4 = new(2520);
    private readonly FftwR2C _snrFft = new(1260);
    private readonly float[] _dd = new float[NZ12];
    private readonly float[] _dat = new float[NZ12];

    // ---- modulo jt4
    private readonly int[] _iutc = new int[MaxAve + 1];               // 1-based
    private readonly int[] _nfsave = new int[MaxAve + 1];
    private readonly float[] _ppsave = new float[207 * 7 * (MaxAve + 1)];
    private readonly float[] _rsymbol = new float[207 * 7];           // (j,ich) -> (ich-1)*207 + j-1
    private readonly float[] _dtsave = new float[MaxAve + 1];
    private readonly float[] _syncsave = new float[MaxAve + 1];
    private readonly float[] _flipsave = new float[MaxAve + 1];
    private int _nsave, _ich1, _ich2;

    // ---- wsjt4 (SAVE)
    private bool _first = true;
    private int _nutc0 = -999, _nfreq0 = -999999;
    private float _dtx, _dfx, _snrx, _snrsync, _flip, _width;
    private string _decoded = new(' ', 22), _deepmsg = new(' ', 22), _deepmsg0 = new('\0', 22);
    private string _avemsg = new('\0', 22), _deepave = new('\0', 22), _deepave1 = new('\0', 22);
    private char _csync = '\0';
    private int _nfreq, _nfano, _ich, _ich0, _nfreq1, _nfanoave, _ndeepave;
    private float _qual, _dtx0, _dtx1, _qave;

    // ---- sync4 / xcor4 (SAVE)
    private readonly float[] _s2 = new float[NH * NSMax];
    private readonly float[] _ccfblue = new float[546];              // ccfblue(-5:540) -> [lag+5]
    private readonly float[] _ccfred = new float[NH + 1], _red = new float[NH + 1];
    private readonly float[] _a = new float[NSMax + 1];
    private int _s4ipk, _s4lagpk, _s4ichpk, _lagpk0, _lagmin;

    // ---- avg4 (SAVE)
    private bool _avgFirst = true;
    private float _dtdiff;
    private string _deepbest = new('\0', 22);
    private readonly float[] _asym = new float[207 * 7];

    // ---- deep4 (SAVE)
    private string? _mycall0, _hiscall0, _hisgrid0;
    private int _neme0 = -99, _ntot;
    private readonly List<string> _testmsg = new();
    private readonly List<sbyte[]> _code = new();

    /// <summary>
    /// Decodifica un periodo (campioni a 12000 Hz dall'inizio del minuto; zeri oltre quelli passati, fino a
    /// 52 s come decoder.f90) con nutc = hhmm. Le righe della tabella della media vanno in <paramref name="average"/>.
    /// </summary>
    public List<Jt4Decode> Decode(ReadOnlySpan<short> samples, int nutc, Jt4Options o, List<Jt4AverageLine>? average = null)
    {
        if (o.SubMode is < 0 or > 6) throw new ArgumentOutOfRangeException(nameof(o), "sottomodo JT4 0..6 (A..G)");
        var res = new List<Jt4Decode>();
        int jz = 52 * 12000;
        Wav11(samples, ref jz, _dd);
        int jz2 = Lpf1(_dd, jz, _dat);
        int mode4 = Jt4Codec.Nch[o.SubMode];
        Wsjt4(_dat, jz2, nutc, o.ClearAverage, o.MinSync, o.Ntol, mode4, o.MinW, F.Fix(o.MyCall, 12), F.Fix(o.HisCall, 12),
            F.Fix(o.HisGrid, 6), o.NfQso, o.Depth, 0, o.DataDir, res, average);
        return res;
    }

    /// <summary>Azzera tutto lo stato (come un nuovo processo jt9).</summary>
    public void Reset()
    {
        Array.Clear(_iutc); Array.Clear(_nfsave); Array.Clear(_ppsave); Array.Clear(_rsymbol);
        Array.Clear(_dtsave); Array.Clear(_syncsave); Array.Clear(_flipsave);
        _nsave = _ich1 = _ich2 = 0;
        _first = true; _nutc0 = -999; _nfreq0 = -999999;
        _dtx = _dfx = _snrx = _snrsync = _flip = _width = 0f;
        _decoded = new(' ', 22); _deepmsg = new(' ', 22); _deepmsg0 = new('\0', 22);
        _avemsg = new('\0', 22); _deepave = new('\0', 22); _deepave1 = new('\0', 22);
        _csync = '\0';
        _nfreq = _nfano = _ich = _ich0 = _nfreq1 = _nfanoave = _ndeepave = 0;
        _qual = _dtx0 = _dtx1 = _qave = 0f;
        Array.Clear(_s2); Array.Clear(_ccfblue); Array.Clear(_a);
        _s4ipk = _s4lagpk = _s4ichpk = _lagpk0 = _lagmin = 0;
        _avgFirst = true; _dtdiff = 0f; _deepbest = new('\0', 22);
        _mycall0 = _hiscall0 = _hisgrid0 = null; _neme0 = -99; _ntot = 0;
        _testmsg.Clear(); _code.Clear();
    }

    // ------------------------------------------------------------------ wav11, lpf1

    /// <summary>wav11: 12000 -> 11025 Hz con un filtro passa-basso a 5 kHz nel dominio della frequenza.</summary>
    internal void Wav11(ReadOnlySpan<short> d2, ref int npts, float[] dd)
    {
        const int nfft1 = 64 * 12000;
        var x = _wav.Data;
        int jz = Math.Min(NZ12, npts);
        x.Clear();
        int n = Math.Min(jz, d2.Length);
        for (int i = 0; i < n; i++) x[i] = d2[i];
        _wav.Forward();
        float df = 12000.0f / nfft1;
        int ia = (int)(5000.0f / df);
        x[(2 * ia)..(nfft1 + 2)].Clear();                       // cx(ia:) = 0
        _wav.Inverse();
        npts = (int)((float)jz * 11025.0f / 12000.0f);
        const float fac = 1.0e-6f;
        for (int i = 0; i < npts; i++) dd[i] = fac * x[i];
    }

    /// <summary>lpf1: passa-basso e decimazione per 2 (11025 -> 5512,5 Hz).</summary>
    internal int Lpf1(float[] dd, int jz, float[] dat)
    {
        const int nfft1 = 64 * 11025, nfft2 = 32 * 11025;
        var x = _lpf.Data;
        x.Clear();
        float fac = 1.0f / nfft1;
        for (int i = 0; i < jz; i++) x[i] = fac * dd[i];
        _lpf.Forward();
        x[nfft2..(nfft1 + 2)].Clear();                          // cx(NFFT2/2:) = 0
        _lpf.Inverse();
        int jz2 = jz / 2;
        for (int i = 0; i < jz2; i++) dat[i] = x[i];
        return jz2;
    }

    // ------------------------------------------------------------------ wsjt4

    private void Emit(List<Jt4Decode> res, int snr, float dt, int freq, bool haveSync, char sync, bool isDeep, string decoded,
        float qual, int ich, bool isAverage, int ave) =>
        res.Add(new Jt4Decode(snr, dt, freq, haveSync, sync, isDeep, decoded, qual, ich, isAverage, ave));

    private void Wsjt4(float[] dat, int npts, int nutc, bool clearAve, int minsync, int ntol, int mode4, int minw,
        string mycall, string hiscall, string hisgrid, int nfqso, int ndepth, int neme, string? dataDir,
        List<Jt4Decode> res, List<Jt4AverageLine>? average)
    {
        string blank = new(' ', 22);
        if (_first) { _nsave = 0; _first = false; }
        float syncmin = 1.0f + minsync;
        int naggressive = (ndepth & 7) >= 2 ? 1 : 0;
        int nq1 = naggressive == 1 ? 1 : 3;
        if (clearAve)
        {
            _nsave = 0;
            Array.Fill(_iutc, -1);
            Array.Clear(_nfsave);
            Array.Clear(_ppsave);
            Array.Clear(_rsymbol);
            Array.Clear(_dtsave);
            Array.Clear(_syncsave);
            _nfanoave = 0;
            _ndeepave = 0;
        }

        Sync4(dat, npts, ntol, nfqso, mode4, minw + 1);
        float sync = _snrsync;
        float dtxz = _dtx - 0.8f;
        int nfreqz = F.NInt(_dfx);

        int nsnr = -26;
        if (sync < syncmin)
        {
            Emit(res, nsnr, dtxz, nfreqz, false, _csync, false, _decoded, 0f, _ich, false, 0);
            return;
        }

        nsnr = F.NInt(_snrsync - 22.9f);
        _decoded = blank;
        _deepmsg = blank;
        _csync = _flip < 0.0f ? '#' : '*';
        float qbest = 0f, qabest = 0f;
        bool prtavg = false;
        const int idf = 0;

        for (int idt = -2; idt <= 2; idt++)
        {
            _dtx = dtxz + 0.03f * idt;
            _nfreq = nfreqz + 2 * idf;
            Decode4(dat, npts, _dtx, _nfreq, _flip, mode4, ndepth, neme, minw, mycall, hiscall, hisgrid, dataDir,
                ref _decoded, ref _nfano, ref _deepmsg, out _qual, ref _ich);
            if (_nfano > 0)
            {
                nsnr = GetSnr(dat, npts, mode4, _dtx, _decoded);
                Emit(res, nsnr, _dtx, _nfreq, true, _csync, false, _decoded, 99f, _ich, false, 0);
                return;
            }
            if (_qual > qbest)
            {
                _dtx0 = _dtx;
                _nfreq0 = _nfreq;
                _deepmsg0 = _deepmsg;
                _ich0 = _ich;
                qbest = _qual;
            }
            if (idt != 0) continue;

            _qave = 0f;
            if ((ndepth & 16) == 16 && !prtavg)
            {
                if (nutc != _nutc0 || Math.Abs(_nfreq - _nfreq0) > ntol)
                {
                    _nutc0 = nutc;
                    _nfreq0 = _nfreq;
                    _nsave++;
                    _nsave = (_nsave - 1) % 64 + 1;
                    Avg4(nutc, sync, _dtx, _flip, _nfreq, mode4, ntol, ndepth, neme, mycall, hiscall, hisgrid, dataDir, average);
                }
                if (_nfanoave > 0)
                {
                    Emit(res, nsnr, _dtx, _nfreq, true, _csync, false, _avemsg, 99f, _ich, true, _nfanoave);
                    prtavg = true;
                    continue;
                }
                if (_qave > qabest)
                {
                    _dtx1 = _dtx;
                    _nfreq1 = _nfreq;
                    _deepave1 = _deepave;
                    _ich1 = _ich;                                  // ich1 del modulo jt4, come in WSJT-X
                    qabest = _qave;
                }
            }
        }

        _dtx = _dtx0;
        _nfreq = _nfreq0;
        _deepmsg = _deepmsg0;
        _ich = _ich0;
        _qual = qbest;
        if (_qual > 0.0f) nsnr = GetSnr(dat, npts, mode4, _dtx, _deepmsg);
        if ((int)_qual >= nq1) Emit(res, nsnr, _dtx, nfreqz, true, _csync, true, _deepmsg, _qual, _ich, false, 0);
        else Emit(res, nsnr, dtxz, nfreqz, true, _csync, false, blank, 0f, _ich, false, 0);

        _dtx = _dtx1;
        _nfreq = _nfreq1;
        _deepave = _deepave1;
        _ich = _ich1;
        _qave = qabest;
        if (_ndeepave >= 2 && (int)_qave >= nq1)
            Emit(res, nsnr, _dtx, _nfreq, true, _csync, true, _deepave, _qave, _ich, true, _ndeepave);
    }

    // ------------------------------------------------------------------ avg4

    private void Avg4(int nutc, float snrsync, float dtxx, float flip, int nfreq, int mode4, int ntol, int ndepth, int neme,
        string mycall, string hiscall, string hisgrid, string? dataDir, List<Jt4AverageLine>? average)
    {
        if (_avgFirst)
        {
            Array.Fill(_iutc, -1);
            Array.Clear(_nfsave);
            _dtdiff = 0.2f;
            _avgFirst = false;
            _nsave = 1;
        }
        bool found = false;
        for (int i = 1; i <= 64; i++)
            if (nutc == _iutc[i] && Math.Abs(nfreq - _nfsave[i]) <= ntol) { found = true; break; }
        if (!found)
        {
            _iutc[_nsave] = nutc;
            _syncsave[_nsave] = snrsync;
            _dtsave[_nsave] = dtxx;
            _nfsave[_nsave] = nfreq;
            _flipsave[_nsave] = flip;
            Array.Copy(_rsymbol, 0, _ppsave, (_nsave - 1) * 207 * 7, 207 * 7);
        }

        var sym = _asym;
        Array.Clear(sym);
        float syncsum = 0f, dtsum = 0f;
        int nfsum = 0, nsum = 0;
        Span<bool> used = stackalloc bool[65];
        for (int i = 1; i <= 64; i++)
        {
            if (_iutc[i] < 0) continue;
            if (_iutc[i] % 2 != nutc % 2) continue;
            if (MathF.Abs(dtxx - _dtsave[i]) > _dtdiff) continue;
            if (Math.Abs(nfreq - _nfsave[i]) > ntol) continue;
            if (flip != _flipsave[i]) continue;
            int b = (i - 1) * 207 * 7;
            for (int k = 0; k < 207 * 7; k++) sym[k] = sym[k] + _ppsave[b + k];
            syncsum += _syncsave[i];
            dtsum += _dtsave[i];
            nfsum += _nfsave[i];
            used[i] = true;
            nsum++;
        }
        if (nsum > 0)
            for (int k = 0; k < 207 * 7; k++) sym[k] = sym[k] / nsum;

        if (average != null)
            for (int i = 1; i <= _nsave; i++)
                average.Add(new Jt4AverageLine(used[i], _iutc[i], _syncsave[i], _dtsave[i], _nfsave[i], _flipsave[i] < 0.0f));

        int kbest = _ich1;
        var nch = Jt4Codec.Nch;
        for (int k = _ich1; k <= _ich2; k++)
        {
            _avemsg = Jt4Codec.Extract4(sym.AsSpan((k - 1) * 207, 207), out int ncount);
            _nfanoave = 0;
            if (ncount >= 0)
            {
                _ich = k;
                _nfanoave = nsum;
                return;
            }
            if (nch[k - 1] >= mode4) break;
        }

        _deepave = new string(' ', 22);
        _qave = 0f;
        if ((ndepth & 32) == 32)
        {
            float qb = 0f;
            for (int k = _ich1; k <= _ich2; k++)
            {
                _deepave = Deep4(sym.AsSpan((k - 1) * 207 + 1, 206), neme, 1.0f, mycall, hiscall, hisgrid, dataDir, out _qave);
                if (_qave > qb)
                {
                    qb = _qave;
                    _deepbest = _deepave;
                    kbest = k;
                    _ndeepave = nsum;
                }
                if (nch[k - 1] >= mode4) break;
            }
            _deepave = _deepbest;
            _qave = qb;
            _ich = kbest;
        }
    }

    // ------------------------------------------------------------------ sync4, ps4, xcor4

    private void Sync4(float[] dat, int jz, int ntol, int nfqso, int mode4, int minwidth)
    {
        const int nsym = 207, nfft = 2520, nq = nfft / 4;
        int nsteps = jz / nq - 1;
        float df = 0.5f * 11025.0f / nfft;
        float ftop = nfqso + 7 * mode4 * df;
        if (ftop > 11025.0f / 4.0f) return;                    // "*** Rx Freq is set too high for this submode ***"

        for (int j = 1; j <= nsteps; j++) Ps4(dat, (j - 1) * nq, j);

        int ia = (int)((nfqso - ntol) / df);
        int ib = (int)((nfqso + ntol) / df);
        int iamin = F.NInt(100.0f / df);
        if (ia < iamin) ia = iamin;
        int ibmax = F.NInt(2700.0f / df) - 6 * mode4;
        if (ib > ibmax) ib = ibmax;

        const int lag1 = -5, lag2 = 59;
        float syncbest = -1.0e30f;
        _snrx = -26.0f;
        Array.Clear(_ccfred);
        Array.Clear(_red);
        var nch = Jt4Codec.Nch;
        int iaa = 0, ibb = -1;
        float ccf0 = 0f;
        for (int ich = minwidth; ich <= 7; ich++)
        {
            int kz = nch[ich - 1] / 2;
            bool savered = false;
            iaa = ia + kz;
            ibb = ib - kz;
            for (int i = iaa; i <= ibb; i++)
            {
                Xcor4(i, nsteps, nsym, lag1, lag2, ich, mode4, ref ccf0, ref _lagpk0, ref _flip);
                _ccfred[i] = ccf0;
                Slope(_ccfblue, 0, lag2 - lag1 + 1, _lagpk0 - lag1 + 1.0f);
                float sync = MathF.Abs(_ccfblue[_lagpk0 + 5]);
                if (sync > syncbest * 1.03f)
                {
                    _s4ipk = i;
                    _s4lagpk = _lagpk0;
                    _s4ichpk = ich;
                    syncbest = sync;
                    savered = true;
                }
            }
            if (savered) Array.Copy(_ccfred, _red, _red.Length);
        }
        if (syncbest < -1.0e29f) return;
        Array.Copy(_red, _ccfred, _red.Length);
        float base0 = SpectrumBaseline.Pctile(_ccfred, iaa, ibb - iaa + 1, 45);
        for (int i = 1; i <= NH; i++) _ccfred[i] = _ccfred[i] - base0;

        _dfx = _s4ipk * df;

        float ccfmax = 0f;
        Xcor4(_s4ipk, nsteps, nsym, lag1, lag2, _s4ichpk, mode4, ref ccfmax, ref _s4lagpk, ref _flip);
        int lagpk = _s4lagpk;
        float xlag = lagpk;
        if (lagpk > lag1 && lagpk < lag2)
        {
            float dx2 = Peakup(_ccfblue[lagpk - 1 + 5], ccfmax, _ccfblue[lagpk + 1 + 5]);
            xlag = lagpk + dx2;
        }
        Slope(_ccfblue, 0, lag2 - lag1 + 1, xlag - lag1 + 1.0f);
        float sq = 0f;
        int nsq = 0;
        for (int lag = lag1; lag <= lag2; lag++)
        {
            if (MathF.Abs(lag - xlag) > 2.0f)
            {
                sq += _ccfblue[lag + 5] * _ccfblue[lag + 5];
                nsq++;
            }
        }
        float rms = MathF.Sqrt(sq / nsq);
        _snrsync = MathF.Max(0.0f, Db(MathF.Abs(_ccfblue[lagpk + 5] / rms - 1.0f)) - 4.5f);
        float dt = 2.0f / 11025.0f;
        int istart = (int)(xlag * nq);
        _dtx = istart * dt;

        int ipk1a = 1;
        float cmax = _ccfred[1];
        for (int i = 2; i <= NH; i++) if (_ccfred[i] > cmax) { cmax = _ccfred[i]; ipk1a = i; }
        float ccf10 = 0.5f * cmax;
        int ii;
        for (ii = ipk1a; ii >= ia; ii--) if (_ccfred[ii] <= ccf10) break;
        int i1 = ii;
        for (ii = ipk1a; ii <= ib; ii++) if (_ccfred[ii] <= ccf10) break;
        int nw = ii - i1;
        _width = nw * df;

        sq = 0f;
        int ns = 0;
        iaa = Math.Max(ipk1a - 10 * nw, ia);
        ibb = Math.Min(ipk1a + 10 * nw, ib);
        int jmax = 2 * mode4 / 3;
        for (int i = iaa; i <= ibb; i++)
        {
            int j = Math.Abs(i - ipk1a);
            if (j > nw && j < jmax)
            {
                sq += _ccfred[j] * _ccfred[j];
                ns++;
            }
        }
        rms = MathF.Sqrt(sq / ns);
        _snrx = 10.0f * Crt.Log10f(_ccfred[ipk1a] / rms) - 41.2f;
    }

    /// <summary>ps4: spettro di potenza di nfft = 2520 campioni (la seconda meta' a zero), colonna j di s2.</summary>
    private void Ps4(float[] dat, int off, int j)
    {
        const int nfft = 2520, nh = nfft / 2;
        var c = _ps4.Data;
        for (int i = 0; i < nh; i++) c[i] = dat[off + i] / 128.0f;
        c[nh..].Clear();
        _ps4.Execute();
        const float fac = 1.0f / nfft;
        int b = (j - 1) * NH;
        for (int i = 1; i <= nh; i++)
        {
            float re = c[2 * i], im = c[2 * i + 1];
            _s2[b + i - 1] = fac * (re * re + im * im);
        }
    }

    private float S2(int i, int j) => _s2[(j - 1) * NH + i - 1];

    private void Xcor4(int ipk, int nsteps, int nsym, int lag1, int lag2, int ich, int mode4, ref float ccf0, ref int lagpk, ref float flip)
    {
        var npr = Jt4Codec.Npr;
        float ccfmax = 0f, ccfmin = 0f;
        int nw = Jt4Codec.Nch[Math.Min(Math.Max(ich, 1), 7) - 1];
        for (int j = 1; j <= nsteps; j++)
        {
            int n = 2 * mode4;
            if (mode4 == 1)
            {
                _a[j] = FMax(S2(ipk + n, j), S2(ipk + 3 * n, j)) - FMax(S2(ipk, j), S2(ipk + 2 * n, j));
            }
            else
            {
                int kz = Math.Max(1, nw / 2);
                float ss0 = 0f, ss1 = 0f, ss2 = 0f, ss3 = 0f, wsum = 0f;
                for (int k = -kz + 1; k <= kz - 1; k++)
                {
                    float w = (float)(kz - Math.Abs(k)) / nw;
                    wsum += w;
                    ss0 += w * S2(ipk + k, j);
                    ss1 += w * S2(ipk + n + k, j);
                    ss2 += w * S2(ipk + 2 * n + k, j);
                    ss3 += w * S2(ipk + 3 * n + k, j);
                }
                _a[j] = (FMax(ss1, ss3) - FMax(ss0, ss2)) / MathF.Sqrt(wsum);
            }
        }
        for (int lag = lag1; lag <= lag2; lag++)
        {
            float x = 0f;
            for (int i = 1; i <= nsym; i++)
            {
                int j = 2 * i - 1 + lag;
                if (j >= 1 && j <= nsteps) x += _a[j] * (2 * npr[i - 1] - 1);
            }
            float v = 2 * x;
            _ccfblue[lag + 5] = v;
            if (v > ccfmax) { ccfmax = v; lagpk = lag; }
            if (v < ccfmin) { ccfmin = v; _lagmin = lag; }
        }
        ccf0 = ccfmax;
        flip = 1.0f;
        if (-ccfmin > ccfmax)
        {
            for (int lag = lag1; lag <= lag2; lag++) _ccfblue[lag + 5] = -_ccfblue[lag + 5];
            lagpk = _lagmin;
            ccf0 = -ccfmin;
            flip = -1.0f;
        }
    }

    private static float FMax(float a, float b) => a > b ? a : b;

    /// <summary>slope: toglie la retta di regressione (ignorando +/-4 punti attorno a xpk) e normalizza all'rms.</summary>
    internal static void Slope(float[] y, int off, int npts, float xpk)
    {
        float sumw = 0f, sumx = 0f, sumy = 0f, sumx2 = 0f, sumxy = 0f, sumy2 = 0f;
        for (int i = 1; i <= npts; i++)
        {
            if (MathF.Abs(i - xpk) > 4.0f)
            {
                float yi = y[off + i - 1];
                sumw += 1.0f;
                float x = i;
                sumx += x;
                sumy += yi;
                sumx2 += x * x;
                sumxy += x * yi;
                sumy2 += yi * yi;
            }
        }
        float delta = sumw * sumx2 - sumx * sumx;
        float a = (sumx2 * sumy - sumx * sumxy) / delta;
        float b = (sumw * sumxy - sumx * sumy) / delta;
        float sq = 0f;
        for (int i = 1; i <= npts; i++)
        {
            y[off + i - 1] = y[off + i - 1] - (a + b * i);
            if (MathF.Abs(i - xpk) > 4.0f) sq += y[off + i - 1] * y[off + i - 1];
        }
        float rms = MathF.Sqrt(sq / (sumw - 4.0f));
        for (int i = 0; i < npts; i++) y[off + i] = y[off + i] / rms;
    }

    private static float Peakup(float ym, float y0, float yp)
    {
        float b = yp - ym;
        float c = yp + ym - 2.0f * y0;
        return -b / (2.0f * c);
    }

    private static float Db(float x) => x > 1.259e-10f ? 10.0f * Crt.Log10f(x) : -99.0f;

    // ------------------------------------------------------------------ decode4

    private void Decode4(float[] dat, int npts, float dtx, int nfreq, float flip, int mode4, int ndepth, int neme, int minw,
        string mycall, string hiscall, string hisgrid, string? dataDir, ref string decoded, ref int nfano, ref string deepbest,
        out float qbest, ref int ichbest)
    {
        double twopi = 8 * Math.Atan(1.0);
        const double dt = 2.0 / 11025;
        const double df = 11025.0 / 2520.0;
        const int nsym = 206;
        const float amp = 15.0f;
        int istart = F.NInt((dtx + 0.8f) / dt);
        if (istart < 0) istart = 0;
        qbest = 0f;
        ichbest = -1;
        var nch = Jt4Codec.Nch;
        var npr = Jt4Codec.Npr;
        _ich1 = minw + 1;
        for (int ich = 1; ich <= 7; ich++) if (nch[ich - 1] <= mode4) _ich2 = ich;

        Span<float> sym = stackalloc float[207];
        for (int ich = _ich1; ich <= _ich2; ich++)
        {
            int nchips = Math.Min(nch[ich - 1], 70);
            int nspchip = 1260 / nchips;
            int k = istart;
            float fac2 = 1.0e-8f * MathF.Sqrt(mode4);
            for (int j = 1; j <= nsym + 1; j++)
            {
                int p = npr[j - 1];
                double f0, f1;
                if (flip > 0.0f)
                {
                    f0 = nfreq + p * mode4 * df;
                    f1 = nfreq + (2 + p) * mode4 * df;
                }
                else
                {
                    f0 = nfreq + (1 - p) * mode4 * df;
                    f1 = nfreq + (3 - p) * mode4 * df;
                }
                double dphi = twopi * dt * f0;
                double dphi1 = twopi * dt * f1;
                float sq0 = 0f, sq1 = 0f;
                for (int nc = 1; nc <= nchips; nc++)
                {
                    double phi = 0.0, phi1 = 0.0;
                    double c0r = 0, c0i = 0, c1r = 0, c1i = 0;
                    for (int i = 1; i <= nspchip; i++)
                    {
                        k++;
                        phi += dphi;
                        phi1 += dphi1;
                        if (k <= npts)
                        {
                            double czr = Crt.Cos(phi), czi = -Crt.Sin(phi);
                            double cz1r = Crt.Cos(phi1), cz1i = -Crt.Sin(phi1);
                            double d = dat[k - 1];
                            c0r += d * czr; c0i += d * czi;
                            c1r += d * cz1r; c1i += d * cz1i;
                        }
                    }
                    sq0 = (float)(sq0 + c0r * c0r + c0i * c0i);
                    sq1 = (float)(sq1 + c1r * c1r + c1i * c1i);
                }
                sq0 = fac2 * sq0;
                sq1 = fac2 * sq1;
                float rsym = amp * (sq1 - sq0);
                _rsymbol[(ich - 1) * 207 + j - 1] = rsym;
                sym[j - 1] = rsym;
            }

            decoded = Jt4Codec.Extract4(sym, out int ncount);
            nfano = 0;
            if (ncount >= 0)
            {
                nfano = 1;
                ichbest = ich;
                break;
            }
            if ((ndepth & 32) == 32)
            {
                string deepmsg = Deep4(sym[1..], neme, flip, mycall, hiscall, hisgrid, dataDir, out float qual);
                if (qual > qbest)
                {
                    qbest = qual;
                    deepbest = deepmsg;
                    ichbest = ich;
                }
            }
        }
    }

    // ------------------------------------------------------------------ getsnr

    private readonly int[] _itone = new int[206];
    private readonly float[] _savg = new float[631];

    private int GetSnr(float[] dat, int npts, int mode4, float dtx, string decoded)
    {
        const int nsps = 1260, nh = nsps / 2;
        Jt4Codec.Gen4(decoded, 0, _itone, out _, out _);
        float dt = 1.0f / 5512.5f;
        float df = 5512.5f / nsps;
        int istart = (int)((dtx + 1.08f) / dt);
        var savg = _savg;
        Array.Clear(savg);
        var x = _snrFft.Data;
        Span<float> s = stackalloc float[nh + 1];
        for (int j = 1; j <= 206; j++)
        {
            x.Clear();
            for (int i = 1; i <= nsps; i++)
            {
                int k = (j - 1) * nsps + i + istart;
                if (k >= 1 && k <= npts) x[i - 1] = dat[k - 1];
            }
            _snrFft.Execute();
            for (int i = 1; i <= nh; i++) s[i] = x[2 * i] * x[2 * i] + x[2 * i + 1] * x[2 * i + 1];
            int nshift = mode4 * _itone[j - 1];
            for (int i = 1; i <= nh; i++)
            {
                int m = (i - 1 + nshift) % nh;
                if (m < 0) m += nh;
                savg[i] = savg[i] + s[1 + m];
            }
        }
        int nskip = mode4 / 2;
        Averms(savg, nh, nskip, out float ave, out float rms);
        for (int i = 1; i <= nh; i++) savg[i] = (savg[i] - ave) / rms;
        for (int i = 1; i <= mode4 / 4; i++) Smo121(savg, nh);
        int ipk = 1;
        for (int i = 2; i <= nh; i++) if (savg[i] > savg[ipk]) ipk = i;
        float psig = 0f;
        for (int i = ipk; i >= 1; i--)
        {
            if (savg[i] < 0) break;
            psig += savg[i];
        }
        for (int i = ipk; i <= nh; i++)
        {
            if (savg[i] < 0) break;
            psig += savg[i];
        }
        float pnoise = 2500.0f * MathF.Sqrt(206.0f) / df;
        float snrdb = Db(psig / pnoise);
        return F.NInt(snrdb);
    }

    private static void Averms(float[] x, int n, int nskip, out float ave, out float rms)
    {
        int ipk = 1;
        for (int i = 2; i <= n; i++) if (x[i] > x[ipk]) ipk = i;
        int ns = 0;
        float s = 0f, sq = 0f;
        for (int i = 1; i <= n; i++)
        {
            if (nskip < 0 || Math.Abs(i - ipk) > nskip)
            {
                s += x[i];
                sq += x[i] * x[i];
                ns++;
            }
        }
        ave = s / ns;
        rms = MathF.Sqrt(sq / ns - ave * ave);
    }

    private static void Smo121(float[] x, int nz)
    {
        float x0 = x[1];
        for (int i = 2; i <= nz - 1; i++)
        {
            float x1 = x[i];
            x[i] = 0.5f * x[i] + 0.25f * (x0 + x[i + 1]);
            x0 = x1;
        }
    }

    // ------------------------------------------------------------------ deep4

    private static readonly string[] Rpt =
    [
        "-01", "-02", "-03", "-04", "-05", "-06", "-07", "-08", "-09", "-10",
        "-11", "-12", "-13", "-14", "-15", "-16", "-17", "-18", "-19", "-20",
        "-21", "-22", "-23", "-24", "-25", "-26", "-27", "-28", "-29", "-30",
        "R-01", "R-02", "R-03", "R-04", "R-05", "R-06", "R-07", "R-08", "R-09", "R-10",
        "R-11", "R-12", "R-13", "R-14", "R-15", "R-16", "R-17", "R-18", "R-19", "R-20",
        "R-21", "R-22", "R-23", "R-24", "R-25", "R-26", "R-27", "R-28", "R-29", "R-30",
        "RO", "RRR", "73",
    ];

    /// <summary>
    /// deep4: correlazione dei 206 simboli con i messaggi attesi (MyCall + HisCall + griglia o rapporto, e per
    /// ogni nominativo di CALL3.TXT MyCall + call + griglia e CQ + call + griglia). Qualita' = p1 - max(1,15 p2, 70).
    /// </summary>
    internal string Deep4(ReadOnlySpan<float> sym0, int neme, float flip, string mycall, string hiscall, string hisgrid,
        string? dataDir, out float qual)
    {
        const int maxcalls = 7000, maxrpt = 63;
        Span<float> sym = stackalloc float[206];
        sym0[..206].CopyTo(sym);
        if (!(mycall == _mycall0 && hiscall == _hiscall0 && hisgrid == _hisgrid0 && neme == _neme0))
        {
            _testmsg.Clear();
            _code.Clear();
            IEnumerator<string>? lines = null;
            string? path = dataDir == null ? null : Path.Combine(dataDir, "CALL3.TXT");
            if (path != null && File.Exists(path)) lines = File.ReadLines(path, System.Text.Encoding.Latin1).GetEnumerator();
            var ncode = new int[206];
            void Add(string message)
            {
                message = F.Fix(message, 22);
                _testmsg.Add(message);
                string m = message;
                Jt4Codec.Encode4(ref m, ncode);
                var c = new sbyte[206];
                for (int j = 0; j < 206; j++) c[j] = (sbyte)(2 * ncode[j] - 1);
                _code.Add(c);
            }
            try
            {
                for (int n = 1; n <= maxcalls; n++)
                {
                    string callsign, grid;
                    if (n == 1)
                    {
                        var cs = F.Fix(hiscall, 12).ToCharArray();
                        for (int i = 4; i <= 12; i++) if (cs[i - 1] == '\0') cs[i - 1] = ' ';
                        callsign = new string(cs);
                        var g = F.Sub(F.Fix(hisgrid, 6), 1, 4).ToCharArray();
                        if (g[2] == '\0') g[2] = ' ';
                        if (g[3] == '\0') g[3] = ' ';
                        grid = new string(g);
                    }
                    else
                    {
                        if (lines == null || !lines.MoveNext()) break;
                        string line = F.Fix(F.Fix(lines.Current, 80), 180);
                        if (F.Sub(line, 1, 4) == "ZZZZ") break;
                        if (F.Sub(line, 1, 2) == "//") continue;
                        int i1 = F.Index(line, ",");
                        if (i1 < 4) continue;
                        int i2 = F.Index(F.Sub(line, i1 + 1, 180), ",");
                        if (i2 < 5) continue;
                        i2 += i1;
                        int i3 = F.Index(F.Sub(line, i2 + 1, 180), ",");
                        if (i3 < 1) i3 = F.Index(F.Sub(line, i2 + 1, 180), " ");
                        i3 = i2 + i3;
                        callsign = F.Fix(F.Sub(line, 1, i1 - 1), 12);
                        grid = F.Fix(F.Sub(line, i1 + 1, i2 - 1), 4);
                        string ceme = F.Fix(F.Sub(line, i2 + 1, i3 - 1), 3);
                        if (neme == 1 && ceme != "EME") continue;
                    }

                    int j1 = F.Index(mycall, " ") - 1;
                    if (j1 <= -1) j1 = 12;
                    if (j1 < 3) j1 = 6;
                    int j2 = F.Index(callsign, " ") - 1;
                    if (j2 <= -1) j2 = 12;
                    if (j2 < 3) j2 = 6;
                    int j3 = F.Index(mycall, "/");
                    int j4 = F.Index(callsign, "/");
                    string callgrid = F.Fix(F.Sub(callsign, 1, j2), 15);

                    int mz = 1;
                    if (n == 1 && j3 < 1 && j4 < 1 && F.Sub(callsign, 1, 6) != "      ") mz = maxrpt + 1;
                    for (int m = 1; m <= mz; m++)
                    {
                        if (m > 1) grid = F.Fix(Rpt[m - 2], 4);
                        if (j3 < 1 && j4 < 1) callgrid = F.Fix(F.Sub(callsign, 1, j2) + " " + grid, 15);
                        Add(F.Sub(mycall, 1, j1) + " " + callgrid);
                        if (n >= 2)
                        {
                            if (j4 < 1) callgrid = F.Fix(F.Sub(callsign, 1, j2) + " " + grid, 15);
                            Add("CQ " + callgrid);
                        }
                    }
                }
            }
            finally { lines?.Dispose(); }
            _ntot = _testmsg.Count;
        }
        _mycall0 = mycall;
        _hiscall0 = hiscall;
        _hisgrid0 = hisgrid;
        _neme0 = neme;

        float sq = 0f;
        for (int j = 0; j < 206; j++) sq += sym[j] * sym[j];
        float rms = MathF.Sqrt(sq / 206.0f);
        for (int j = 0; j < 206; j++) sym[j] = sym[j] / rms;

        float p1 = -1.0e30f, p2 = -1.0e30f;
        int ip1 = -1;
        var pp = new float[_ntot];
        for (int k = 0; k < _ntot; k++)
        {
            if (flip > 0.0f || !_testmsg[k].StartsWith("CQ ", StringComparison.Ordinal))
            {
                float p = 0f;
                var c = _code[k];
                for (int j = 0; j < 206; j++) p += c[j] * sym[j];
                pp[k] = p;
                if (p > p1) { p1 = p; ip1 = k; }
            }
        }
        string best = ip1 >= 0 ? _testmsg[ip1] : "";
        for (int i = 0; i < _ntot; i++)
            if (pp[i] > p2 && _testmsg[i] != best) p2 = pp[i];

        qual = p1 - MathF.Max(1.15f * p2, 70.0f);
        string decoded;
        if (qual > 1.0f) decoded = best;
        else
        {
            decoded = new string(' ', 22);
            qual = 0f;
        }
        return decoded.ToUpperInvariant();
    }

    // ------------------------------------------------------------------ agganci per le prove

    internal string TestDecode4(float[] dat, float dtx, int nfreq, float flip, int mode4, int ndepth, int minw,
        out int nfano, out int ich, out float[] rsymbol)
    {
        string decoded = new(' ', 22), deep = new(' ', 22);
        nfano = 0; ich = 0;
        Decode4(dat, dat.Length, dtx, nfreq, flip, mode4, ndepth & ~32, 0, minw, new string(' ', 12), new string(' ', 12),
            new string(' ', 6), null, ref decoded, ref nfano, ref deep, out _, ref ich);
        rsymbol = (float[])_rsymbol.Clone();
        return decoded;
    }

    internal (float dtx, float dfx, float snrx, float snrsync, float flip, float width) TestSync4(float[] dat, int ntol, int nfqso, int mode4, int minwidth)
    {
        Sync4(dat, dat.Length, ntol, nfqso, mode4, minwidth);
        return (_dtx, _dfx, _snrx, _snrsync, _flip, _width);
    }

    internal int TestGetSnr(float[] dat, int mode4, float dtx, string decoded) => GetSnr(dat, dat.Length, mode4, dtx, decoded);

    public void Dispose()
    {
        _wav.Dispose();
        _lpf.Dispose();
        _ps4.Dispose();
        _snrFft.Dispose();
    }
}
