using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Parametri del decoder Q65 (come i params di WSJT-X per nmode 66).</summary>
public sealed record Q65DecodeOptions
{
    /// <summary>Durata del periodo T/R in secondi: 15, 30, 60, 120 o 300.</summary>
    public int TrPeriod { get; init; } = 30;
    /// <summary>Sottomodo 0..4 = A..E (spaziatura dei toni 2^SubMode volte il baud).</summary>
    public int SubMode { get; init; }
    /// <summary>Frequenza RX (Hz) e tolleranza (Ftol) per la ricerca vicino a essa.</summary>
    public int NfQso { get; init; } = 1500;
    public int Ntol { get; init; } = 50;
    /// <summary>Bit 0-1: 1 Fast, 2 Normal, 3 Deep; 16 = media dei periodi; 128 = azzeramento automatico della media.</summary>
    public int Depth { get; init; } = 3;
    public int Nfa { get; init; } = 200;
    public int Nfb { get; init; } = 4000;
    /// <summary>Deriva massima (Hz) cercata da q65_ccf_22.</summary>
    public int MaxDrift { get; init; }
    /// <summary>Ritardo EME aggiuntivo (s): 0, oppure 2,5 con "decode at 52 s".</summary>
    public float EmeDelay { get; init; }
    /// <summary>Stato del QSO 0..5 (CALLING ... SIGNOFF).</summary>
    public int QsoProgress { get; init; }
    public int Contest { get; init; }
    public bool ApCqOnly { get; init; }
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
    public string HisGrid { get; init; } = "";

    /// <summary>Campioni per simbolo a 12000 Hz per il periodo dato.</summary>
    public static int NspsOf(int trPeriod) => trPeriod switch
    {
        30 => 3600, 60 => 7200, 120 => 16000, 300 => 41472, _ => 1800,
    };
}

/// <summary>
/// Decoder Q65: porting di lib/q65_decode.f90 (decode), del modulo lib/qra/q65/q65.f90
/// (q65_dec0, sincronismo a 85 e a 22 simboli, decodifiche q3/q0/q1/q2, media, q65_snr),
/// di q65_loops, q65_ap, ana64, spec64 e twkfreq. Stesse operazioni in singola precisione,
/// stesse FFT (FFTW) e funzioni UCRT: decodifiche identiche al bit alla DLL di WSJT-X.
/// Lo stato fra i periodi (spettri mediati per sequenza pari/dispari, storico delle decodifiche,
/// maschere AP rimaste dai passaggi precedenti) e' conservato come nelle variabili di modulo
/// originali. Non thread-safe: un'istanza per flusso.
/// </summary>
public sealed class Q65Decoder : IDisposable
{
    public const int NSTEP = 8;
    private const float PlogMin = -242.0f;
    private const int MaxNcw = 206, MaxCallers = 40;
    private static readonly int[] Isync = Q65Tones.Isync;

    private readonly MessagePacker77 _packer;
    private readonly Q65Codec _codec = new();

    // ---- variabili del modulo q65 (persistono fra le chiamate)
    private int _ll0, _iz0, _jz0;
    private float[] _s1 = [], _s1w = [];
    private float[][] _s1a = [[], []];
    private float[] _ccf2 = [], _ccf2Avg = [];
    private readonly int[] _navg = new int[2];
    private readonly float[] _sync = new float[85];
    private bool _syncInit;
    private readonly int[] _codewords = new int[63 * MaxNcw];
    private int _ncw, _nsps, _mode, _nfa, _nfb, _ibwa, _ibwb, _maxiters, _maxDrift, _istep, _nsmo, _lag1, _lag2;
    private int _npasses, _iseq, _ncand, _i0, _j0, _nrc;
    private bool _lnewdat;
    private readonly float[,] _cand = new float[20, 3];
    private float _df, _dtstep, _ftol, _drift;
    private readonly int[] _apsym0 = new int[58], _aph10 = new int[10];
    private readonly int[] _apmask1 = new int[78], _apsymbols1 = new int[78];
    private readonly int[] _apmask = new int[13], _apsymbols = new int[13];
    private readonly int[,] _naptypes = new int[6, 4];
    private bool _naptypesInit;

    // ---- q65_hist e q65_hist2 (contest NA VHF, al posto del file tsil.3q)
    private readonly List<(int F0, string Msg)> _hist = [];
    private readonly List<Q65Caller> _callers = [];

    // ---- buffer di lavoro e FFT
    private float[] _s3 = [];
    private float[] _s3prob = new float[64 * 63];
    private float[] _ccf = [];
    private readonly int[] _ydec = new int[63];
    private readonly Dictionary<int, FftwR2C> _r2c = [];
    private readonly Dictionary<int, FftwC2C> _c2c = [];
    private readonly Dictionary<int, FftwC2C> _c2cInv = [];
    private float[] _c00 = [], _c0Loop = [];
    private int _c00Npts = -1;

    /// <param name="packer">Stato di packjt77 (tabelle hash) da usare; null = uno nuovo.</param>
    public Q65Decoder(MessagePacker77? packer = null) => _packer = packer ?? new MessagePacker77();

    public MessagePacker77 Packer => _packer;

    /// <summary>Periodi accumulati nella media per le sequenze pari e dispari (navg).</summary>
    public (int Even, int Odd) AverageCount => (_navg[0], _navg[1]);

    /// <summary>Frequenze suggerite per i tentativi q3 (solo contest NA VHF, Q65-60A).</summary>
    public int[] LastNqf { get; } = new int[20];

    /// <summary>Corrispondenti ricordati in modalita' contest NA VHF.</summary>
    public IReadOnlyList<Q65Caller> Callers => _callers;

    /// <summary>Azzera la media di entrambe le sequenze.</summary>
    public void ClearAverage()
    {
        for (int s = 0; s < 2; s++)
        {
            if (_s1a[s].Length > 0) Array.Clear(_s1a[s]);
            _navg[s] = 0;
        }
    }

    // =====================================================================================
    // decode (lib/q65_decode.f90)
    // =====================================================================================

    /// <summary>
    /// Decodifica un periodo Q65 (TrPeriod*12000 campioni a 12000 Hz dall'inizio del periodo).
    /// </summary>
    /// <param name="nutc">Ora d'inizio del periodo come hhmmss (determina la sequenza pari/dispari).</param>
    /// <param name="newData">Dati nuovi (aggiorna la media); false per ridecodificare lo stesso periodo.</param>
    /// <param name="clearAverage">Azzera la media prima di decodificare.</param>
    /// <param name="singleDecode">Solo la frequenza RX, senza gli altri candidati.</param>
    /// <param name="again">Decodifica manuale (doppio clic): profondita' Deep e storico per hiscall.</param>
    public List<Q65Decode> Decode(ReadOnlySpan<short> iwave, Q65DecodeOptions o, int nutc, bool newData = true,
        bool clearAverage = false, bool singleDecode = false, bool again = false)
    {
        var results = new List<Q65Decode>();
        int ntrperiod = o.TrPeriod, nsubmode = o.SubMode, nfqso = o.NfQso, ntol = o.Ntol, ndepth = o.Depth;
        int ncontest = o.Contest, nQSOprogress = o.QsoProgress;
        bool lapcqonly = o.ApCqOnly, lclearave = clearAverage;
        string mycall = F.Fix(o.MyCall, 12), hiscall = F.Fix(o.HisCall, 12), hisgrid = F.Fix(o.HisGrid, 6);
        int npts = ntrperiod * 12000;
        if (iwave.Length < npts)
        {
            var w = new short[npts];
            iwave.CopyTo(w);
            iwave = w;
        }

        _c00Valid = false;
        int ndecodes = 0;
        var decodes = new string[100];
        var f0decodes = new float[100];
        _nfa = o.Nfa;
        _nfb = o.Nfb;
        _lnewdat = newData;
        _maxDrift = o.MaxDrift;
        int idec = -1;
        _nrc = -2;
        _mode = 1 << nsubmode;
        _npasses = 1;
        if (again) ndepth |= 3;
        _packer.DxCall = hiscall;
        _packer.MyCall = mycall;
        int nhist2 = 0;
        if (ncontest == 1)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _callers.RemoveAll(c => (now - c.NSec) / 3600.0f > 24.0f);
            nhist2 = _callers.Count;
        }

        // sequenza pari/dispari
        int n = nutc;
        if (ntrperiod >= 60 && nutc <= 2359) n = 100 * n;
        int ih = n / 10000 % 100, im = n / 100 % 100, isec = n % 100;
        int nsec = 3600 * ih + 60 * im + isec;
        _iseq = nsec / ntrperiod % 2;

        if (lclearave) ClrAvg();
        if (again) HistLookup(nfqso, ref hiscall, ref hisgrid);

        _nsps = Q65DecodeOptions.NspsOf(ntrperiod);
        float baud = 12000.0f / _nsps;
        _ibwa = 1;
        if (_mode == 2) _ibwa = 3;
        if (_mode == 4) _ibwa = 8;
        if (_mode == 8) _ibwa = 8;
        if (_mode == 16) _ibwa = 8;
        _ibwb = Math.Min(15, _ibwa + 6);
        _maxiters = 40;
        if ((ndepth & 3) == 2) _maxiters = 60;
        if ((ndepth & 3) == 3)
        {
            _ibwa = Math.Max(1, _ibwa - 2);
            _ibwb = Math.Min(15, _ibwb + 2);
            _maxiters = 100;
        }

        if (hiscall[0] == '\0') hiscall = F.Fix("", 12);
        if (hisgrid[0] == '\0') hisgrid = F.Fix("", 6);
        _ncw = 0;
        // nqd = 1 come in decoder.f90
        if (ncontest == 1)
            _ncw = Q65Lists.SetList2(_packer, _codec, mycall, hiscall, hisgrid, _callers.Take(nhist2).ToList(), _codewords);
        else
            _ncw = Q65Lists.SetList(_packer, _codec, mycall, hiscall, hisgrid, _codewords);
        // q65_enc(dgen=0, codewords): la prima parola della lista diventa quella nulla
        Array.Clear(_codewords, 0, 63);
        int nused = 1;
        int iavg = 0;

        ApSet(mycall, hiscall, ncontest);
        _npasses = 2;
        if (nQSOprogress == 5) _npasses = 3;

        var dat4 = new int[13];
        float xdt, f0, snr1, snr2 = 0, dtdec = 0, f0dec = 0;
        int stageno = 0;
        bool gotoAvg = false;

        Dec0(iavg, iwave, ntrperiod, nfqso, ntol, ref lclearave, o.EmeDelay, out xdt, out f0, out snr1, dat4, ref snr2, out idec, stageno);

        bool done = false;
        if (idec >= 0)
        {
            dtdec = xdt;
            f0dec = f0;
            done = true;
        }
        else if (ncontest == 1 && again && (ndepth & 16) == 16) gotoAvg = true;
        else if (ncontest == 1 && again && (ndepth & 16) == 0) done = true;

        if (!done && !gotoAvg)
        {
            int jpk0 = (int)((xdt + 1.0f) * 6000);
            if (ntrperiod <= 30) jpk0 = (int)((xdt + 0.5f) * 6000);
            if (jpk0 < 0) jpk0 = 0;
            Ana64(iwave, npts);
            if (lapcqonly) _npasses = 1;
            int iaptype = 0;
            for (int ipass = 0; ipass <= _npasses; ipass++)
            {
                PrepareAp(ipass, nQSOprogress, ncontest, lapcqonly, ref iaptype);
                Loops(npts / 2, _nsps / 2, nsubmode, ndepth, jpk0, xdt, f0, iaptype, out float xdt1, out float f1, ref snr2, dat4, out idec);
                if (idec >= 0)
                {
                    dtdec = xdt1;
                    f0dec = f1;
                    done = true;
                    break;
                }
            }
            if (!done && ((ndepth & 16) == 0 || _navg[_iseq] < 2)) done = true;
            if (!done) gotoAvg = true;
        }

        while (true)
        {
            if (gotoAvg)
            {
                gotoAvg = false;
                // label 50: decodifica dagli spettri mediati
                iavg = 1;
                Dec0(iavg, iwave, ntrperiod, nfqso, ntol, ref lclearave, o.EmeDelay, out xdt, out f0, out snr1, dat4, ref snr2, out idec, stageno);
                if (idec >= 0)
                {
                    dtdec = xdt;
                    f0dec = f0;
                    nused = _navg[_iseq];
                }
                else
                {
                    iavg = 2;
                    Dec0(iavg, iwave, ntrperiod, nfqso, ntol, ref lclearave, o.EmeDelay, out xdt, out f0, out snr1, dat4, ref snr2, out idec, stageno);
                    if (idec >= 0)
                    {
                        dtdec = xdt;
                        f0dec = f0;
                        nused = _navg[_iseq];
                    }
                }
            }

            // label 100
            if (idec < 0 && _maxDrift == 50)
            {
                stageno = 5;
                Dec0(iavg, iwave, ntrperiod, nfqso, ntol, ref lclearave, o.EmeDelay, out xdt, out f0, out snr1, dat4, ref snr2, out idec, stageno);
                if (idec >= 0)
                {
                    dtdec = xdt;
                    f0dec = f0;
                }
            }

            if (idec >= 0)
                Report(results, dat4, ref ndecodes, decodes, f0decodes, dtdec, f0dec, nutc, snr1, idec, nused, ntrperiod, ncontest,
                    ndepth, again, nfqso, ntol, ref nhist2);

            if (singleDecode || again) break;

            int ncandLoop = _ncand;
            for (int icand = 1; icand <= ncandLoop; icand++)
            {
                snr1 = _cand[icand - 1, 0];
                xdt = _cand[icand - 1, 1];
                f0 = _cand[icand - 1, 2];
                bool skip = false;
                for (int i = 0; i < ndecodes; i++)
                {
                    float fdiff = f0 - f0decodes[i];
                    if (fdiff > -baud * _mode && fdiff < 65 * baud * _mode) { skip = true; break; }
                }
                if (skip) continue;

                int jpk0 = (int)((xdt + 1.0f) * 6000);
                if (ntrperiod <= 30) jpk0 = (int)((xdt + 0.5f) * 6000);
                if (jpk0 < 0) jpk0 = 0;
                Ana64(iwave, npts);
                ApSet(mycall, hiscall, ncontest);
                _npasses = 2;
                if (nQSOprogress == 5) _npasses = 3;
                if (lapcqonly) _npasses = 1;
                int iaptype = 0;
                for (int ipass = 0; ipass <= _npasses; ipass++)
                {
                    PrepareAp(ipass, nQSOprogress, ncontest, lapcqonly, ref iaptype);
                    Loops(npts / 2, _nsps / 2, nsubmode, ndepth, jpk0, xdt, f0, iaptype, out float xdt1, out float f1, ref snr2, dat4, out idec);
                    if (idec >= 0)
                    {
                        dtdec = xdt1;
                        f0dec = f1;
                        break;
                    }
                }
                if (idec >= 0)
                    Report(results, dat4, ref ndecodes, decodes, f0decodes, dtdec, f0dec, nutc, snr1, idec, nused, ntrperiod, ncontest,
                        ndepth, again, nfqso, ntol, ref nhist2, setXdt: false);
            }
            if (iavg == 0 && _navg[_iseq] >= 2 && (ndepth & 16) != 0)
            {
                gotoAvg = true;
                continue;
            }
            break;
        }

        // label 900: frequenze per i tentativi q3 in contest NA VHF (Q65-60A)
        if (ncontest == 1 && !again && ntrperiod == 60 && nsubmode == 0)
        {
            Array.Clear(LastNqf);
            int k = 0;
            float bw = baud * _mode * 65;
            for (int i = 1; i <= _ncand; i++)
            {
                float fc = _cand[i - 1, 2];
                bool near = false;
                for (int j = 0; j < ndecodes; j++)
                {
                    float fj = f0decodes[j];
                    if (fc > fj - 5.0f && fc < fj + bw + 5.0f) { near = true; break; }
                }
                if (near) continue;
                LastNqf[k++] = F.NInt(fc);
            }
        }
        return results;
    }

    private void Report(List<Q65Decode> results, int[] dat4, ref int ndecodes, string[] decodes, float[] f0decodes, float dtdec,
        float f0dec, int nutc, float snr1, int idec, int nused, int ntrperiod, int ncontest, int ndepth, bool again, int nfqso,
        int ntol, ref int nhist2, bool setXdt = true)
    {
        string c77 = Q65Tones.Dat4ToC77(dat4);
        string decoded = F.Fix(_packer.Unpack77(c77, 1, out _), 37);
        for (int i = 0; i < ndecodes; i++) if (decodes[i] == decoded) return;
        ndecodes = Math.Min(ndecodes + 1, 100);
        decodes[ndecodes - 1] = decoded;
        f0decodes[ndecodes - 1] = f0dec;
        float snr2 = Snr(dat4, dtdec, f0dec);
        int nsnr = F.NInt(snr2);
        results.Add(new Q65Decode(nsnr, snr1, dtdec, f0dec, idec, nused, decoded.TrimEnd()));
        if (ncontest == 1) Hist2(F.NInt(f0dec), decoded, ref nhist2);
        else HistAdd(F.NInt(f0dec), decoded);
        if ((ndepth & 128) != 0 && !again && (int)MathF.Abs(f0dec - nfqso) <= ntol) ClrAvg();
    }

    // ft8apset + where(apsym0.eq.-1) apsym0=0
    private void ApSet(string mycall, string hiscall, int ncontest)
    {
        Ft8b.ComputeApSymbols(_packer, mycall, hiscall, ncontest, _apsym0, _aph10);
        for (int i = 0; i < 58; i++) if (_apsym0[i] == -1) _apsym0[i] = 0;
    }

    // apmask=0, apsymbols=0; per ipass>=1 q65_ap e conversione 78 bit -> 13 simboli
    private void PrepareAp(int ipass, int nQSOprogress, int ncontest, bool lapcqonly, ref int iaptype)
    {
        Array.Clear(_apmask);
        Array.Clear(_apsymbols);
        if (ipass < 1) return;
        Ap(nQSOprogress, ipass, ncontest, lapcqonly, ref iaptype);
        for (int i = 0; i < 13; i++)
        {
            int m = 0, s = 0;
            for (int b = 0; b < 6; b++)
            {
                m = 2 * m + _apmask1[6 * i + b];
                s = 2 * s + _apsymbols1[6 * i + b];
            }
            _apmask[i] = m;
            _apsymbols[i] = s;
        }
    }

    private void ClrAvg()
    {
        if (_s1a[_iseq].Length > 0) Array.Clear(_s1a[_iseq]);
        _navg[_iseq] = 0;
    }

    // =====================================================================================
    // q65_dec0 e routine del modulo q65
    // =====================================================================================

    private void Dec0(int iavg, ReadOnlySpan<short> iwave, int ntrperiod, int nfqso, int ntol, ref bool lclearave, float emedelay,
        out float xdt, out float f0, out float snr1, int[] dat4, ref float snr2, out int idec, int stageno)
    {
        _nrc = -2;
        idec = -1;
        snr1 = 0f;
        Array.Clear(dat4);
        int ll = 64 * (2 + _mode);
        int nfft = _nsps;
        _df = 12000.0f / nfft;
        _istep = _nsps / NSTEP;
        int iz = (int)(5000.0f / _df);
        float txt = 85.0f * _nsps / 12000.0f;
        int jz = (int)((txt + 1.0f) * 12000.0f / _istep);
        if (_nsps >= 6912) jz = (int)((txt + 2.0f) * 12000.0f / _istep);
        _ftol = ntol;
        int ia = (int)(ntol / _df);
        int ia2 = Math.Max(Math.Max(ia, 10 * _mode), F.NInt(100.0f / _df));
        _nsmo = (int)(0.5f * _mode * _mode);
        if (_nsmo < 1) _nsmo = 1;
        if (!_syncInit)
        {
            Array.Fill(_sync, -22.0f / 63.0f);
            for (int k = 0; k < 22; k++) _sync[Isync[k] - 1] = 1.0f;
            _syncInit = true;
        }

        if (_s3.Length != ll * 63) _s3 = new float[ll * 63];
        var s3 = _s3;
        var ccf1 = new float[2 * ia2 + 1];
        if (ll != _ll0 || iz != _iz0 || jz != _jz0 || lclearave)
        {
            _s1 = new float[iz * jz];
            _s1a = [new float[iz * jz], new float[iz * jz]];
            _ccf2 = new float[iz];
            _ccf2Avg = new float[iz];
            _navg[0] = _navg[1] = 0;
            _ll0 = ll;
            _iz0 = iz;
            _jz0 = jz;
            lclearave = false;
        }
        if (iavg == 0) Array.Clear(_ccf2);
        _dtstep = _nsps / (NSTEP * 12000.0f);
        _lag1 = (int)(-1.0f / _dtstep);
        _lag2 = (int)(1.0f / _dtstep + 0.9999f);
        if (_nsps >= 3600 && emedelay > 0) _lag2 = (int)(5.5f / _dtstep + 0.9999f);
        if (ntrperiod == 15 && _nsps >= 900 && emedelay > 0) _lag2 = (int)(4 / _dtstep + 0.9999f);
        _j0 = (int)(0.5f / _dtstep);
        if (_nsps >= 7200) _j0 = (int)(1.0f / _dtstep);

        Array.Clear(s3);
        if (iavg == 0) SymSpec(iwave, ntrperiod * 12000, iz, jz, _s1);
        else Array.Copy(_s1a[_iseq], _s1, iz * jz);

        _i0 = F.NInt(nfqso / _df);
        Array.Clear(dat4);
        int ipk = 0, jpk = 0;
        xdt = 0f;
        f0 = 0f;
        if (_ncw > 0 && iavg <= 1)
        {
            Ccf85(_s1, iz, jz, nfqso, ia, ia2, ref ipk, ref jpk, ref f0, ref xdt, out float better, ccf1);
            if (better >= 1.10f || _mode >= 8) DecQ3(_s1, iz, jz, s3, ll, ipk, jpk, ref snr2, dat4, ref idec);
        }

        float f0a, xdta;
        if (iavg == 0) Ccf22(_s1, iz, jz, nfqso, ntol, out ipk, out jpk, out f0a, out xdta, _ccf2);
        else Ccf22(_s1, iz, jz, nfqso, ntol, out ipk, out jpk, out f0a, out xdta, _ccf2Avg);
        if (idec < 0)
        {
            f0 = f0a;
            xdt = xdta;
        }

        float rms2 = SyncCurve(_ccf2);
        float smax = MaxOf(_ccf2);
        snr1 = 0f;
        if (rms2 > 0) snr1 = smax / rms2;

        if (idec <= 0) S1ToS3(_s1, iz, jz, ipk, jpk, ll, s3);

        // q65_write_red: normalizza di nuovo in place le due curve (il resto va solo su file)
        SyncCurve(_ccf2Avg);
        SyncCurve(_ccf2);

        if (idec < 0 && (iavg == 0 || iavg == 2)) DecQ012(s3, ll, ref snr2, dat4, ref idec);

        if (idec < 0 && _maxDrift == 50 && stageno == 5)
        {
            _s1w = (float[])_s1.Clone();
            for (int w3t = 1; w3t <= jz; w3t++)
                for (int w3f = 1; w3f <= iz; w3f++)
                {
                    int mm = w3f + F.NInt(_drift * w3t / (jz * _df));
                    if (mm >= 1 && mm <= iz) _s1w[(w3t - 1) * iz + w3f - 1] = _s1[(w3t - 1) * iz + mm - 1];
                }
            if (_ncw > 0 && iavg <= 1)
            {
                Ccf85(_s1w, iz, jz, nfqso, ia, ia2, ref ipk, ref jpk, ref f0, ref xdt, out float better, ccf1);
                if (better >= 1.10f) DecQ3(_s1w, iz, jz, s3, ll, ipk, jpk, ref snr2, dat4, ref idec);
            }
            if (idec == 3) idec = 5;
        }
    }

    /// <summary>q65_symspec: spettri di simbolo con NSTEP passi per simbolo; aggiorna la media se lnewdat.</summary>
    private void SymSpec(ReadOnlySpan<short> iwave, int nmax, int iz, int jz, float[] s1)
    {
        int nfft = _nsps;
        float fac = 1 / 32767.0f;
        var fft = R2C(nfft);
        var c = fft.Data;
        for (int j = 1; j <= jz; j += 2)
        {
            int i1 = (j - 1) * _istep;
            for (int t = 0; t < _nsps; t++) c[t] = fac * iwave[i1 + t];
            c[_nsps] = 0f;
            c[_nsps + 1] = 0f;
            fft.Execute();
            int col = (j - 1) * iz;
            for (int i = 1; i <= iz; i++)
            {
                float re = c[2 * i], im = c[2 * i + 1];
                s1[col + i - 1] = re * re + im * im;
            }
            if (_nsmo <= 1) _nsmo = 0;
            for (int i = 1; i <= _nsmo; i++) Smo121(s1.AsSpan(col, iz));
            if (j >= 3)
            {
                int cm2 = (j - 3) * iz, cm1 = (j - 2) * iz;
                for (int i = 0; i < iz; i++) s1[cm1 + i] = 0.5f * (s1[cm2 + i] + s1[col + i]);
            }
        }
        if (_lnewdat)
        {
            _navg[_iseq]++;
            int ntc = Math.Min(_navg[_iseq], 4);
            float u = 1.0f / ntc;
            var a = _s1a[_iseq];
            for (int i = 0; i < iz * jz; i++) a[i] = u * s1[i] + (1.0f - u) * a[i];
        }
    }

    private static void AddTo(Span<float> dst, ReadOnlySpan<float> src)
    {
        int n = dst.Length, i = 0;
        ref float d = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(dst);
        ref float s = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(src);
        for (; i <= n - 8; i += 8)
            System.Runtime.Intrinsics.Vector256.StoreUnsafe(
                System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref d, (nuint)i) + System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref s, (nuint)i),
                ref d, (nuint)i);
        for (; i < n; i++) System.Runtime.CompilerServices.Unsafe.Add(ref d, i) += System.Runtime.CompilerServices.Unsafe.Add(ref s, i);
    }

    private static void Smo121(Span<float> x)
    {
        int nz = x.Length;
        float x0 = x[0];
        for (int i = 1; i < nz - 1; i++)
        {
            float x1 = x[i];
            x[i] = 0.5f * x[i] + 0.25f * (x0 + x[i + 1]);
            x0 = x1;
        }
    }

    private void DecQ3(float[] s1, int iz, int jz, float[] s3, int ll, int ipk, int jpk, ref float snr2, int[] dat4, ref int idec)
    {
        S1ToS3(s1, iz, jz, ipk, jpk, ll, s3);
        int nsubmode = SubmodeOf(_mode, allowF: true);
        float baud = 12000.0f / _nsps;
        for (int ibw = _ibwa; ibw <= _ibwb; ibw++)
        {
            float b90 = Crt.PowI(1.72f, ibw);
            float b90ts = b90 / baud;
            Dec1(s3, nsubmode, b90ts, out float esnodb, out int irc, dat4);
            _nrc = irc;
            if (irc >= 0)
            {
                snr2 = esnodb - Db(2500.0f / baud) + 3.0f;
                idec = 3;
                break;
            }
        }
    }

    private void DecQ012(float[] s3, int ll, ref float snr2, int[] dat4, ref int idec)
    {
        int nsubmode = SubmodeOf(_mode, allowF: false);
        float baud = 12000.0f / _nsps;
        int iaptype = 0;
        for (int ipass = 0; ipass <= _npasses; ipass++)
        {
            // nQSOprogress=0, ncontest=0, lapcqonly=.false. (come in WSJT-X)
            PrepareAp(ipass, 0, 0, false, ref iaptype);
            for (int ibw = _ibwa; ibw <= _ibwb; ibw++)
            {
                float b90 = Crt.PowI(1.72f, ibw);
                float b90ts = b90 / baud;
                Dec2(s3, nsubmode, b90ts, out float esnodb, out int irc, dat4);
                _nrc = irc;
                if (irc >= 0)
                {
                    snr2 = esnodb - Db(2500.0f / baud) + 3.0f;
                    idec = iaptype;
                    return;
                }
            }
        }
    }

    private static int SubmodeOf(int mode, bool allowF) => mode switch
    {
        2 => 1, 4 => 2, 8 => 3, 16 => 4, 32 when allowF => 5, _ => 0,
    };

    private void Ccf85(float[] s1, int iz, int jz, int nfqso, int ia, int ia2, ref int ipk, ref int jpk, ref float f0, ref float xdt,
        out float better, float[] ccf1)
    {
        int w = 2 * ia2 + 1;
        const int Nlag = 214 + 53 + 1;
        if (_ccf.Length != w * Nlag) _ccf = new float[w * Nlag];
        var ccf = _ccf;
        var best = new float[_ncw];
        Span<int> itone = stackalloc int[85];
        ipk = 0;
        jpk = 0;
        float ccfBest = 0f;
        int imsgBest = -1;
        int iia = (int)(200.0f / _df);
        for (int imsg = 1; imsg <= _ncw; imsg++)
        {
            int si = 0, k = 0;
            for (int j = 1; j <= 85; j++)
            {
                if (si < 22 && j == Isync[si]) { si++; itone[j - 1] = 0; }
                else { itone[j - 1] = _codewords[(imsg - 1) * 63 + k] + 1; k++; }
            }
            Array.Clear(ccf);
            for (int lag = _lag1; lag <= _lag2; lag++)
            {
                int row = (lag + 53) * w + ia2;
                for (int kk = 1; kk <= 85; kk++)
                {
                    int j = _j0 + NSTEP * (kk - 1) + 1 + lag;
                    if (j < 1 || j > jz) continue;
                    int col = (j - 1) * iz;
                    int ibase = _i0 + _mode * itone[kk - 1];
                    // i con iia <= ibase+i <= iz: somma elemento per elemento (stesso ordine per ogni cella)
                    int lo = Math.Max(-ia2, iia - ibase), hi = Math.Min(ia2, iz - ibase);
                    if (hi >= lo) AddTo(ccf.AsSpan(row + lo, hi - lo + 1), s1.AsSpan(col + ibase + lo - 1, hi - lo + 1));
                }
            }
            // maxval / maxloc su ccf(-ia:ia, -53:214), ordine per colonne
            float ccfmax = float.NegativeInfinity;
            int bi = 0, bl = 0;
            for (int lag = -53; lag <= 214; lag++)
            {
                int row = (lag + 53) * w + ia2;
                for (int i = -ia; i <= ia; i++)
                {
                    float v = ccf[row + i];
                    if (v > ccfmax) { ccfmax = v; bi = i; bl = lag; }
                }
            }
            if (ccfmax > ccfBest)
            {
                ccfBest = ccfmax;
                ipk = bi;
                jpk = bl;
                f0 = nfqso + ipk * _df;
                xdt = jpk * _dtstep;
                imsgBest = imsg;
                Array.Copy(ccf, (jpk + 53) * w, ccf1, 0, w);
            }
            best[imsg - 1] = ccfmax;
        }
        better = 0f;
        if (imsgBest > 0)
        {
            best[imsgBest - 1] = 0f;
            better = ccfBest / MaxOf(best);
        }
    }

    private void Ccf22(float[] s1, int iz, int jz, int nfqso, int ntol, out int ipk, out int jpk, out float f0, out float xdt, float[] ccf2)
    {
        var xdt2 = new float[iz + 1];
        var s1avg = new float[iz + 1];
        int ia = (int)(Math.Max(_nfa, 100) / _df);
        int ib = (int)(Math.Min(_nfb, 4900) / _df);
        if (_maxDrift != 0)
        {
            ia = Math.Max(F.NInt(100 / _df), F.NInt((nfqso - ntol) / _df));
            ib = Math.Min(F.NInt(4900 / _df), F.NInt((nfqso + ntol) / _df));
        }
        if (ia >= ib) ia = (int)(ib - ntol / _df);

        for (int i = ia; i <= ib; i++)
        {
            float s = 0f;
            for (int j = 0; j < jz; j++) s += s1[j * iz + i - 1];
            s1avg[i] = s;
        }

        float ccfbest = 0f;
        int ibest = 0, lagpk = 0, lagbest = 0, idriftMax = 0, idriftBest = 0;
        float c22 = 22.0f / jz;
        for (int i = ia; i <= ib; i++)
        {
            float ccfmax = 0f;
            for (int lag = _lag1; lag <= _lag2; lag++)
                for (int idrift = -_maxDrift; idrift <= _maxDrift; idrift++)
                {
                    float ccft = 0f;
                    for (int kk = 0; kk < 22; kk++)
                    {
                        int k = Isync[kk];
                        int ii = i + F.NInt(idrift * (k - 43) / 85.0f);
                        if (ii < 1 || ii > iz) continue;
                        int nn = NSTEP * (k - 1) + 1;
                        int j = nn + lag + _j0;
                        if (j >= 1 && j <= jz) ccft += s1[(j - 1) * iz + ii - 1];
                    }
                    ccft = ccft - c22 * s1avg[i];
                    if (ccft > ccfmax)
                    {
                        ccfmax = ccft;
                        lagpk = lag;
                        idriftMax = idrift;
                    }
                }
            ccf2[i - 1] = ccfmax;
            xdt2[i] = lagpk * _dtstep;
            if (ccfmax > ccfbest && MathF.Abs(i * _df - nfqso) <= _ftol)
            {
                ccfbest = ccfmax;
                ibest = i;
                lagbest = lagpk;
                idriftBest = idriftMax;
            }
        }

        ipk = ibest - _i0;
        jpk = lagbest;
        f0 = nfqso + ipk * _df;
        xdt = jpk * _dtstep;
        _drift = _df * idriftBest;
        Array.Clear(ccf2, 0, Math.Max(0, Math.Min(ia, iz)));
        if (ib >= 1 && ib <= iz) Array.Clear(ccf2, ib - 1, iz - ib + 1);

        int jzz = ib - ia + 1;
        var arr = new float[jzz + 1];
        Array.Copy(ccf2, ia - 1, arr, 1, jzz);
        var indx = new int[jzz + 1];
        Ldpc174_91Decoder.Indexx(arr, jzz, indx);
        float ave = SpectrumBaseline.Pctile(ccf2, ia - 1, jzz, 50);
        float bas = SpectrumBaseline.Pctile(ccf2, ia - 1, jzz, 84);
        float rms = bas - ave;
        _ncand = 0;
        const int Maxcand = 20;
        for (int j = 1; j <= 20; j++)
        {
            int k = jzz - j + 1;
            if (k < 1 || k > iz) continue;
            int i = indx[k] + ia - 1;
            float f = i * _df;
            int i3 = Math.Max(1, i - _mode);
            int i4 = Math.Min(iz, i + _mode);
            float biggest = float.NegativeInfinity;
            for (int q = i3; q <= i4; q++) if (ccf2[q - 1] > biggest) biggest = ccf2[q - 1];
            if (ccf2[i - 1] != biggest) continue;
            float snr = (ccf2[i - 1] - ave) / rms;
            if (snr < 6.0f) break;
            _cand[_ncand, 0] = snr;
            _cand[_ncand, 1] = xdt2[i];
            _cand[_ncand, 2] = f;
            _ncand++;
            if (_ncand >= Maxcand) break;
        }

        // riordina i candidati per frequenza
        var tmp = new float[_ncand, 3];
        for (int i = 0; i < _ncand; i++) for (int c = 0; c < 3; c++) tmp[i, c] = _cand[i, c];
        Array.Clear(_cand);
        var fr = new float[_ncand + 1];
        for (int i = 0; i < _ncand; i++) fr[i + 1] = tmp[i, 2];
        var ix = new int[_ncand + 1];
        Ldpc174_91Decoder.Indexx(fr, _ncand, ix);
        for (int i = 1; i <= _ncand; i++) for (int c = 0; c < 3; c++) _cand[i - 1, c] = tmp[ix[i] - 1, c];
    }

    private void Dec1(float[] s3, int nsubmode, float b90ts, out float esnodb, out int irc, int[] dat4)
    {
        _codec.IntrinsicsFastFading(_s3prob, s3, nsubmode, b90ts, 1);
        irc = _codec.DecodeFullApList(_ydec, dat4, _s3prob, _codewords.AsSpan(0, 63 * _ncw), _ncw);
        float plog = _codec.LastLlh;
        esnodb = 0f;
        if (irc >= 0) esnodb = _codec.EsNodBFastFading(_ydec, s3);
        if (Sum(dat4) <= 0) irc = -2;
        if (!(irc >= 0 && plog > PlogMin)) irc = -1;
        _nrc = irc;
    }

    private void Dec2(float[] s3, int nsubmode, float b90ts, out float esnodb, out int irc, int[] dat4)
    {
        _codec.IntrinsicsFastFading(_s3prob, s3, nsubmode, b90ts, 1);
        irc = _codec.Decode(_ydec, dat4, _s3prob, _apmask, _apsymbols, _maxiters);
        esnodb = 0f;
        if (irc >= 0) esnodb = _codec.EsNodBFastFading(_ydec, s3);
        if (Sum(dat4) <= 0) irc = -2;
        _nrc = irc;
    }

    private static int Sum(int[] a)
    {
        int s = 0;
        foreach (int v in a) s += v;
        return s;
    }

    private void S1ToS3(float[] s1, int iz, int jz, int ipk, int jpk, int ll, float[] s3)
    {
        int i1 = _i0 + ipk - 64 + _mode;
        int i2 = i1 + ll - 1;
        if (i1 >= 1 && i2 <= iz)
        {
            int j = _j0 + jpk - 7;
            int n = 0;
            for (int k = 1; k <= 85; k++)
            {
                j += 8;
                if (_sync[k - 1] > 0.0f) continue;
                n++;
                if (j >= 1 && j <= jz) Array.Copy(s1, (j - 1) * iz + i1 - 1, s3, (n - 1) * ll, ll);
            }
        }
        Bzap(s3, ll);
    }

    private static void Bzap(float[] s3, int ll)
    {
        const int Nbzap = 15;
        var hist = new int[ll];
        for (int j = 0; j < 63; j++)
        {
            int b = j * ll, ipk = 0;
            float m = s3[b];
            for (int i = 1; i < ll; i++) if (s3[b + i] > m) { m = s3[b + i]; ipk = i; }
            hist[ipk]++;
        }
        int hmax = 0;
        foreach (int h in hist) if (h > hmax) hmax = h;
        if (hmax > Nbzap)
            for (int i = 0; i < ll; i++)
                if (hist[i] > Nbzap)
                    for (int j = 0; j < 63; j++) s3[j * ll + i] = 1.0f;
    }

    /// <summary>q65_sync_curve(ccf1, 1, iz, rms1): toglie la linea di base, normalizza in place.</summary>
    private static float SyncCurve(float[] ccf1)
    {
        int ia = 1, ib = ccf1.Length;
        if (ib == 0) return 0f;
        int ic = (ib - ia) / 8;
        int nsum = 2 * (ic + 1);
        float s1 = 0f, s2 = 0f;
        for (int i = ia; i <= ia + ic; i++) s1 += ccf1[i - 1];
        for (int i = ib - ic; i <= ib; i++) s2 += ccf1[i - 1];
        float base1 = (s1 + s2) / nsum;
        for (int i = 0; i < ib; i++) ccf1[i] = ccf1[i] - base1;
        float d1 = 0f, d2 = 0f;
        for (int i = ia; i <= ia + ic; i++) d1 += ccf1[i - 1] * ccf1[i - 1];
        for (int i = ib - ic; i <= ib; i++) d2 += ccf1[i - 1] * ccf1[i - 1];
        float sq = d1 + d2;
        float rms1 = 0f;
        if (nsum > 0) rms1 = MathF.Sqrt(sq / nsum);
        if (rms1 > 0.0f) for (int i = 0; i < ib; i++) ccf1[i] = ccf1[i] / rms1;
        return rms1;
    }

    private static float MaxOf(float[] a)
    {
        float m = float.NegativeInfinity;
        foreach (float v in a) if (v > m) m = v;
        return m;
    }

    private static float Db(float x) => x > 1.259e-10f ? 10.0f * Crt.Log10f(x) : -99.0f;

    /// <summary>q65_snr: SNR del messaggio decodificato allineando gli spettri dei suoi 85 simboli.</summary>
    private float Snr(int[] dat4, float dtdec, float f0dec)
    {
        Span<int> codeword = stackalloc int[63];
        Span<int> itone = stackalloc int[85];
        _codec.Encode(dat4, codeword);
        Q65Tones.FromCodeword(codeword, itone);
        int iz0 = _iz0, jz0 = _jz0;
        var spec = new float[iz0 + 1];
        int lagpk = F.NInt(dtdec / _dtstep);
        for (int k = 1; k <= 85; k++)
        {
            int j = _j0 + NSTEP * (k - 1) + 1 + lagpk;
            if (j < 1 || j > jz0) continue;
            int col = (j - 1) * iz0;
            for (int i = 1; i <= iz0; i++)
            {
                int ii = i + _mode * itone[k - 1];
                if (ii >= 1 && ii <= iz0) spec[i] += _s1[col + ii - 1];
            }
        }
        _i0 = F.NInt(f0dec / _df);
        int nsum = Math.Max(10 * _mode, F.NInt(50.0f / _df));
        int ia = Math.Max(1, _i0 - 2 * nsum);
        int ib = Math.Min(iz0, _i0 + 2 * nsum);
        float sum1 = 0f, sum2 = 0f;
        for (int i = ia; i <= ia + nsum - 1; i++) sum1 += spec[i];
        for (int i = ib - nsum + 1; i <= ib; i++) sum2 += spec[i];
        float avg = (sum1 + sum2) / (2.0f * nsum);
        for (int i = 1; i <= iz0; i++) spec[i] = spec[i] / avg;
        float sigArea = 0f;
        for (int i = ia + nsum; i <= ib - nsum; i++) sigArea += spec[i] - 1.0f;
        return Db(MathF.Max(1.0f, sigArea)) - Db(2500.0f / _df);
    }

    // =====================================================================================
    // q65_loops, q65_ap, ana64, spec64, twkfreq
    // =====================================================================================

    private void Loops(int npts2, int nsps2, int nsubmode, int ndepth, int jpk0, float xdt0, float f0, int iaptype,
        out float xdt1, out float f1, ref float snr2, int[] dat4, out int idec)
    {
        const int NN = 63;
        int ll = 64 * (_mode + 2);
        var s3 = new float[ll * NN];
        if (_c0Loop.Length != 2 * npts2) _c0Loop = new float[2 * npts2];
        var c0 = _c0Loop;
        idec = -1;
        int irc = -99;
        const float S3lim = 20.0f;
        float baud = 6000.0f / nsps2;
        int idfmax = 1, idtmax = 1, maxdist = 4;
        int ibw0 = (_ibwa + _ibwb) / 2;
        if ((ndepth & 3) == 2) { idfmax = 3; idtmax = 3; maxdist = 5; }
        if ((ndepth & 3) == 3) { idfmax = 5; idtmax = 5; maxdist = 5; }
        xdt1 = xdt0;
        f1 = f0;
        int ndf = 0, ndt = 0;
        float esnodb = 0f;
        Span<float> a = stackalloc float[3];
        for (int idf = 1; idf <= idfmax; idf++)
        {
            ndf = idf / 2;
            if (idf % 2 == 0) ndf = -ndf;
            a.Clear();
            a[0] = -(f0 + 0.5f * baud * ndf);
            a[1] = -0.5f * _drift;
            TwkFreq(_c00, c0, npts2, 6000.0f, a);
            for (int idt = 1; idt <= idtmax; idt++)
            {
                ndt = idt / 2;
                if (idt % 2 == 0) ndt = -ndt;
                int jpk = jpk0 + nsps2 * ndt / 16;
                jpk = Math.Max(0, jpk);
                jpk = Math.Min(29000, jpk);
                Spec64(c0, npts2, nsps2, _mode, jpk, s3, ll, NN);
                float bas = SpectrumBaseline.Pctile(s3, 0, ll * NN, 40);
                for (int i = 0; i < s3.Length; i++) s3[i] = s3[i] / bas;
                for (int i = 0; i < s3.Length; i++) if (s3[i] > S3lim) s3[i] = S3lim;
                Bzap(s3, ll);
                for (int ibw = _ibwa; ibw <= _ibwb; ibw++)
                {
                    int ndist = ndf * ndf + ndt * ndt + (ibw - ibw0) * (ibw - ibw0);
                    if (ndist > maxdist) continue;
                    float b90 = Crt.PowI(1.72f, ibw);
                    if (b90 > 345.0f) continue;
                    float b90ts = b90 / baud;
                    Dec2(s3, nsubmode, b90ts, out esnodb, out irc, dat4);
                    if (irc >= 0)
                    {
                        _nrc = irc;
                        goto Done;
                    }
                }
            }
        }
    Done:
        if (irc >= 0)
        {
            idec = iaptype;
            snr2 = esnodb - Db(2500.0f / baud);
            xdt1 = xdt0 + nsps2 * ndt / (16.0f * 6000.0f);
            f1 = f0 + 0.5f * baud * ndf;
        }
    }

    /// <summary>q65_ap: maschere AP (78 bit) per il passaggio ipass; i valori restano se non riassegnati.</summary>
    private void Ap(int nQSOprogress, int ipass, int ncontest, bool lapcqonly, ref int iaptype)
    {
        int[] mcq = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0];
        int[] mcqru = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0];
        int[] mcqfd = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 1, 0];
        int[] mcqtest = [0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 0, 1, 0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 0];
        int[] mcqww = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 1, 1, 0];
        int[] mrrr = [0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 1];
        int[] m73 = [0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1];
        int[] mrr73 = [0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 1, 1, 0, 1, 0, 1, 0, 0, 1];
        if (!_naptypesInit)
        {
            int[][] t = [[1, 2, 0, 0], [2, 3, 0, 0], [2, 3, 0, 0], [3, 4, 5, 6], [3, 4, 5, 6], [3, 1, 2, 0]];
            for (int q = 0; q < 6; q++) for (int p = 0; p < 4; p++) _naptypes[q, p] = t[q][p];
            _naptypesInit = true;
        }
        var apmask = _apmask1;
        var apsymbols = _apsymbols1;
        var apsym0 = _apsym0;
        Array.Clear(apsymbols);
        iaptype = _naptypes[nQSOprogress, ipass - 1];
        if (lapcqonly) iaptype = 1;

        // apmask(a:b)=v con indici 1-based
        void M(int a, int b, int v) { for (int i = a; i <= b; i++) apmask[i - 1] = v; }
        void S(int a, ReadOnlySpan<int> v) { for (int i = 0; i < v.Length; i++) apsymbols[a - 1 + i] = v[i]; }

        if (ncontest >= 6) return;
        if (iaptype >= 2 && apsym0[0] > 1) return;
        if (ncontest == 7 && iaptype >= 2 && _aph10[0] > 1) return;
        if (iaptype >= 3 && apsym0[29] > 1) return;

        if (iaptype == 1)
        {
            M(1, 78, 0);
            M(1, 29, 1);
            if (ncontest == 0) S(1, mcq);
            if (ncontest == 1) S(1, mcqtest);
            if (ncontest == 2) S(1, mcqtest);
            if (ncontest == 3) S(1, mcqfd);
            if (ncontest == 4) S(1, mcqru);
            if (ncontest == 5) S(1, mcqww);
            if (ncontest == 7) S(1, mcq);
            M(75, 78, 1);
            S(75, [0, 0, 1, 0]);
        }

        if (iaptype == 2)
        {
            M(1, 78, 0);
            if (ncontest == 0 || ncontest == 1 || ncontest == 5)
            {
                M(1, 29, 1);
                S(1, apsym0.AsSpan(0, 29));
                M(75, 78, 1);
                S(75, [0, 0, 1, 0]);
            }
            else if (ncontest == 2)
            {
                M(1, 28, 1);
                S(1, apsym0.AsSpan(0, 28));
                M(72, 74, 1);
                S(72, [0, 1, 0]);
                M(75, 78, 1);
                S(75, [0, 0, 0, 0]);
            }
            else if (ncontest == 3)
            {
                M(1, 28, 1);
                S(1, apsym0.AsSpan(0, 28));
                M(75, 78, 1);
                S(75, [0, 0, 0, 0]);
            }
            else if (ncontest == 4)
            {
                M(2, 29, 1);
                S(2, apsym0.AsSpan(0, 28));
                M(75, 78, 1);
                S(75, [0, 0, 1, 0]);
            }
        }

        if (iaptype == 3)
        {
            M(1, 78, 0);
            if (ncontest == 0 || ncontest == 1 || ncontest == 2 || ncontest == 5 || ncontest == 7)
            {
                M(1, 58, 1);
                S(1, apsym0.AsSpan(0, 58));
                M(75, 78, 1);
                S(75, [0, 0, 1, 0]);
            }
            else if (ncontest == 3)
            {
                M(1, 56, 1);
                S(1, apsym0.AsSpan(0, 28));
                S(29, apsym0.AsSpan(29, 28));
                M(72, 78, 1);
                S(75, [0, 0, 0, 0]);
            }
            else if (ncontest == 4)
            {
                M(2, 57, 1);
                S(2, apsym0.AsSpan(0, 28));
                S(30, apsym0.AsSpan(29, 28));
                M(75, 78, 1);
                S(75, [0, 0, 1, 0]);
            }
        }

        if (iaptype == 4 || iaptype == 5 || iaptype == 6)
        {
            M(1, 78, 0);
            if (ncontest <= 5)
            {
                M(1, 78, 1);
                M(72, 74, 0);
                S(1, apsym0.AsSpan(0, 58));
                if (iaptype == 4) S(59, mrrr);
                if (iaptype == 5) S(59, m73);
                if (iaptype == 6) S(59, mrr73);
            }
        }
    }

    private void Ana64(ReadOnlySpan<short> iwave, int npts)
    {
        // c00 e' lo stesso per tutti i candidati di un periodo: lo si calcola una volta
        if (_c00Npts == npts && _c00Valid) return;
        Ana64Core(iwave, npts);
        _c00Npts = npts;
        _c00Valid = true;
    }

    private bool _c00Valid;

    /// <summary>ana64: segnale analitico a 6000 Hz (c00 interleaved, npts/2 complessi).</summary>
    private void Ana64Core(ReadOnlySpan<short> iwave, int npts)
    {
        int nfft1 = npts, nfft2 = nfft1 / 2;
        float fac = 2.0f / (32767.0f * nfft1);
        var f1 = C2C(nfft1, -1);
        var c = f1.Data;
        for (int i = 0; i < npts; i++)
        {
            c[2 * i] = fac * iwave[i];
            c[2 * i + 1] = 0f;
        }
        f1.Execute();
        c.Slice(2 * (nfft2 / 2 + 1), 2 * (nfft2 - 1 - nfft2 / 2)).Clear();
        c[0] = 0.5f * c[0];
        c[1] = 0.5f * c[1];
        var f2 = C2C(nfft2, 1);
        c[..(2 * nfft2)].CopyTo(f2.Data);
        f2.Execute();
        if (_c00.Length != 2 * nfft2) _c00 = new float[2 * nfft2];
        f2.Data.CopyTo(_c00);
    }

    /// <summary>Esposto per le prove: ana64 su un periodo (c0 interleaved, npts/2 complessi).</summary>
    internal float[] Ana64ForTest(ReadOnlySpan<short> iwave, int npts)
    {
        Ana64Core(iwave, npts);
        return (float[])_c00.Clone();
    }

    /// <summary>Candidati dell'ultima q65_ccf_22: (20,3) per colonne come candidates(20,3).</summary>
    internal float[] CandidatesForTest(out int ncand)
    {
        ncand = _ncand;
        var r = new float[60];
        for (int i = 0; i < 20; i++) for (int c = 0; c < 3; c++) r[c * 20 + i] = _cand[i, c];
        return r;
    }

    internal void Spec64(float[] c0, int npts, int nsps, int mode, int jpk, float[] s3, int ll, int nn)
    {
        var fft = C2C(nsps, -1);
        var cs = fft.Data;
        int j = 0, n = 0;
        for (int k = 1; k <= 84; k++)
        {
            if (n < 22 && k == Isync[n]) { n++; continue; }
            j++;
            int ja = (k - 1) * nsps + jpk;
            int jb = ja + nsps - 1;
            if (ja < 0) ja = 0;
            if (jb > npts - 1) jb = npts - 1;
            int nz = jb - ja;
            if (nz >= 0) c0.AsSpan(2 * ja, 2 * (nz + 1)).CopyTo(cs);
            if (nz < nsps - 1 && nz >= 0) cs[(2 * (nz + 1))..].Clear();
            fft.Execute();
            int col = (j - 1) * ll;
            for (int ii = 1; ii <= ll; ii++)
            {
                int i = ii - 65 + mode;
                if (i < 0) i += nsps;
                // cs(0:MAXFFT-1) e' statico (gfortran senza -frecursive): oltre nsps vale sempre 0
                // (solo azzerato da cs(nz+1:)=0, mai scritto dalla FFT). Succede con LL > nsps, es. Q65-15E.
                if (i >= nsps) { s3[col + ii - 1] = 0f; continue; }
                float re = cs[2 * i], im = cs[2 * i + 1];
                s3[col + ii - 1] = re * re + im * im;
            }
        }

        var xbase0 = new float[ll + 1];
        var xbase = new float[ll + 1];
        var row = new float[nn];
        for (int i = 1; i <= ll; i++)
        {
            for (int q = 0; q < nn; q++) row[q] = s3[q * ll + i - 1];
            xbase0[i] = SpectrumBaseline.Pctile(row, 0, nn, 45);
        }
        const int nh = 25;
        float s = 0f;
        for (int i = 1; i <= nh - 1; i++) s += xbase0[i];
        for (int i = 1; i <= nh - 1; i++) xbase[i] = s / (nh - 1.0f);
        s = 0f;
        for (int i = ll - nh + 1; i <= ll; i++) s += xbase0[i];
        for (int i = ll - nh + 1; i <= ll; i++) xbase[i] = s / (nh - 1.0f);
        for (int i = nh; i <= ll - nh; i++)
        {
            float t = 0f;
            for (int q = i - nh + 1; q <= i + nh; q++) t += xbase0[q];
            xbase[i] = t / (2 * nh + 1);
        }
        for (int i = 1; i <= ll; i++)
        {
            float d = xbase[i] + 0.001f;
            for (int q = 0; q < nn; q++) s3[q * ll + i - 1] = s3[q * ll + i - 1] / d;
        }
    }

    /// <summary>twkfreq: sposta in frequenza c3 (interleaved) di a(1) Hz con deriva lineare a(2) e quadratica a(3).</summary>
    internal static void TwkFreq(ReadOnlySpan<float> c3, Span<float> c4, int npts, float fsample, ReadOnlySpan<float> a)
    {
        const float Twopi = 6.283185307f;
        float wr = 1.0f, wi = 0f;
        float x0 = 0.5f * (npts + 1);
        float s = 2.0f / npts;
        for (int i = 1; i <= npts; i++)
        {
            float x = s * (i - x0);
            float p2 = 1.5f * x * x - 0.5f;
            float dphi = (a[0] + x * a[1] + p2 * a[2]) * (Twopi / fsample);
            float sr = Crt.Cosf(dphi), si = Crt.Sinf(dphi);
            float nr = wr * sr - wi * si;
            float ni = wr * si + wi * sr;
            wr = nr;
            wi = ni;
            float cr = c3[2 * (i - 1)], ci = c3[2 * (i - 1) + 1];
            c4[2 * (i - 1)] = wr * cr - wi * ci;
            c4[2 * (i - 1) + 1] = wr * ci + wi * cr;
        }
    }

    // =====================================================================================
    // q65_hist, q65_hist2
    // =====================================================================================

    private void HistAdd(int if0, string msg0)
    {
        const int MaxHist = 100;
        if (_hist.Count == MaxHist) _hist.RemoveAt(0);
        _hist.Add((if0, F.Fix(msg0, 37)));
    }

    private void HistLookup(int if0, ref string dxcall, ref string dxgrid)
    {
        if (dxcall[..3] != "   ") return;
        dxcall = F.Fix("", 12);
        dxgrid = F.Fix("", 6);
        for (int i = _hist.Count - 1; i >= 0; i--)
        {
            if (Math.Abs(_hist[i].F0 - if0) > 10) continue;
            string msg = _hist[i].Msg;
            int i1 = msg.IndexOf(' ') + 1;
            if (i1 >= 4 && i1 <= 13)
            {
                int i2 = msg[i1..].IndexOf(' ') + 1 + i1;
                dxcall = F.Fix(msg[i1..(i2 - 1)], 12);
                string g1 = F.Fix(i2 < msg.Length ? msg[i2..Math.Min(msg.Length, i2 + 4)] : "", 6);
                if (Q65Lists.IsGrid(g1[..4])) dxgrid = F.Fix(g1[..4], 6);
                break;
            }
        }
    }

    private void Hist2(int nfreq, string msg0, ref int nhist2)
    {
        string msg = F.Fix(msg0, 37);
        if (msg.Contains('/')) return;
        int i0 = msg.IndexOf(" R ", StringComparison.Ordinal) + 1;
        if (i0 >= 7) msg = F.Fix(msg[..i0] + msg[(i0 + 2)..], 37);
        int i1 = msg.IndexOf(' ') + 1;
        string c6 = "      ", g4 = "    ";
        if (i1 >= 4 && i1 <= 13)
        {
            int i2 = msg[i1..].IndexOf(' ') + 1 + i1;
            c6 = F.Fix(msg[i1..(i2 - 1)], 6);
            g4 = F.Fix(msg[i2..Math.Min(msg.Length, i2 + 4)], 4);
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool newcall = true;
        for (int i = 0; i < nhist2 && i < _callers.Count; i++)
        {
            if (F.Fix(_callers[i].Call, 6) == c6)
            {
                newcall = false;
                _callers[i] = _callers[i] with { NSec = now, NFreq = nfreq };
                break;
            }
        }
        if (newcall && Q65Lists.IsGrid(g4))
        {
            if (nhist2 == MaxCallers)
            {
                _callers.RemoveAt(0);
                nhist2--;
            }
            while (_callers.Count > nhist2) _callers.RemoveAt(_callers.Count - 1);
            _callers.Add(new Q65Caller(c6.TrimEnd(), g4, now, nfreq));
            nhist2++;
        }
    }

    // =====================================================================================
    // FFT
    // =====================================================================================

    private FftwR2C R2C(int n)
    {
        if (!_r2c.TryGetValue(n, out var f)) _r2c[n] = f = new FftwR2C(n);
        return f;
    }

    private FftwC2C C2C(int n, int sign)
    {
        var d = sign < 0 ? _c2c : _c2cInv;
        if (!d.TryGetValue(n, out var f)) d[n] = f = new FftwC2C(n, sign);
        return f;
    }

    public void Dispose()
    {
        foreach (var f in _r2c.Values) f.Dispose();
        foreach (var f in _c2c.Values) f.Dispose();
        foreach (var f in _c2cInv.Values) f.Dispose();
        _r2c.Clear();
        _c2c.Clear();
        _c2cInv.Clear();
    }
}
