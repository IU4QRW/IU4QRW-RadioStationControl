using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Parametri del decoder FST4/FST4W (come le impostazioni di WSJT-X).</summary>
public sealed record Fst4DecodeOptions
{
    /// <summary>Periodo T/R: 15, 30, 60, 120, 300, 900 o 1800 s (FST4W da 120 s).</summary>
    public int TrPeriod { get; init; } = 60;
    /// <summary>FST4W (messaggi WSPR a 50 bit, LDPC(240,74)) invece di FST4.</summary>
    public bool Wspr { get; init; }
    /// <summary>Frequenza RX (Hz): in FST4W centro della finestra di ricerca, in FST4 priorita'.</summary>
    public int NfQso { get; init; } = 1500;
    /// <summary>Tolleranza in frequenza (Hz): finestra FST4W e decodifica singola FST4.</summary>
    public int Ntol { get; init; } = 100;
    /// <summary>Limiti di ricerca FST4 (F Low / F High di WSJT-X).</summary>
    public int Nfa { get; init; } = 600;
    public int Nfb { get; init; } = 1400;
    /// <summary>1 = Fast, 2 = Normal, 3 = Deep (in FST4W Deep aggiunge la decodifica a 50 bit con lista).</summary>
    public int Depth { get; init; } = 3;
    /// <summary>Stato del QSO 0..5 per le ipotesi a priori (solo FST4).</summary>
    public int QsoProgress { get; init; }
    public bool ApCqOnly { get; init; }
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
    /// <summary>Ritardo EME (s): con 0 la ricerca DT copre 0..2 s attorno a 1 s.</summary>
    public float EmeDelay { get; init; }
    /// <summary>Decodifica singola (impostazione "Single decode" di WSJT-X).</summary>
    public bool SingleDecode { get; init; }
    /// <summary>Soppressore di disturbi NB di WSJT-X: 0..25 % fisso, -1/-2/-3 = prova 0..20 % a passi di 5/2/1.</summary>
    public int NoiseBlanker { get; init; }
    /// <summary>FST4W: mostra gli hash a 22 bit non risolti come &lt;nnnnnnn&gt; (modo 242 di WSJT-X).</summary>
    public bool PrintHash22 { get; init; }

    /// <summary>nexp_decode di WSJT-X (bit 32 = decodifica singola, 256*(NB+3)).</summary>
    public int NExpDecode => (SingleDecode ? 32 : 0) + 256 * (NoiseBlanker + 3);

    /// <summary>Campioni per simbolo a 12000 Hz.</summary>
    public static int NspsOf(int trPeriod) => trPeriod switch
    {
        15 => 720, 30 => 1680, 60 => 3888, 120 => 8200, 300 => 21504, 900 => 66560, 1800 => 134400,
        _ => throw new ArgumentOutOfRangeException(nameof(trPeriod), "T/R FST4: 15, 30, 60, 120, 300, 900 o 1800 s"),
    };
}

/// <summary>
/// Decoder FST4/FST4W equivalente bit per bit a lib/fst4_decode.f90 di WSJT-X 3.0.2 (con
/// blanker, get_candidates_fst4, fst4_baseline, fst4_downsample, fst4_sync_search, sync_fst4,
/// get_fst4_bitmetrics, decode240_101/74). Mantiene fra le chiamate lo stato di WSJT-X:
/// bit AP dei nominativi e lista dei nominativi FST4W (in WSJT-X il file fst4w_calls.txt).
/// Non thread-safe.
/// </summary>
public sealed class Fst4Decoder : IDisposable
{
    private const int NN = 160, MAXWCALLS = 100;

    private static readonly int[] Mcq0 = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0];
    private static readonly int[] Mrrr0 = [0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 1];
    private static readonly int[] M730 = [0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1];
    private static readonly int[] Mrr730 = [0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 1, 1, 0, 1, 0, 1, 0, 0, 1];
    private static readonly int[] Mcq = Pm(Mcq0, 0), Mrrr = Pm(Mrrr0, 58), M73 = Pm(M730, 58), Mrr73 = Pm(Mrr730, 58);
    private static readonly int[] NapPasses = [2, 2, 2, 2, 2, 3];
    private static readonly int[,] NapTypes = { { 1, 2, 0, 0 }, { 2, 3, 0, 0 }, { 2, 3, 0, 0 }, { 3, 6, 0, 0 }, { 3, 6, 0, 0 }, { 3, 1, 2, 0 } };
    private static readonly float[] Xdb = [0.25f, 0.50f, 0.75f, 1.0f, 0.75f, 0.50f, 0.25f];
    private static readonly float TwoPi = 8.0f * MathF.Atan(1.0f);

    private static int[] Pm(int[] m, int off)
    {
        var r = new int[m.Length];
        for (int i = 0; i < m.Length; i++) r[i] = 2 * ((m[i] + Fst4Tones.Rvec[off + i]) % 2) - 1;
        return r;
    }

    private readonly MessagePacker77 _packer;
    private readonly Ldpc240Decoder _ldpc = new();
    private readonly int[] _apbits = new int[240];
    private string _mycall0 = F.Fix("", 12), _hiscall0 = F.Fix("", 12);
    private readonly List<string> _wcalls = [];
    private int _ncandLast;
    private float[] _cand0 = new float[200 * 5];

    private FftwR2C? _big;
    private FftwC2C? _c2;

    public Fst4Decoder(MessagePacker77? packer = null) => _packer = packer ?? new MessagePacker77();

    public MessagePacker77 Packer => _packer;

    /// <summary>Nominativi FST4W gia' ricevuti (fst4w_calls.txt di WSJT-X), usati dalla decodifica a 50 bit (Deep).</summary>
    public IReadOnlyList<string> WsprCalls => _wcalls.Select(F.Trim).ToList();

    /// <summary>Carica la lista FST4W (come fst4w_calls.txt alla prima decodifica di WSJT-X).</summary>
    public void SetWsprCalls(IEnumerable<string> calls)
    {
        _wcalls.Clear();
        foreach (var c in calls)
        {
            string w = F.Fix(c.Trim(), 20);
            if (w.Trim().Length == 0) break;
            if (_wcalls.Count == MAXWCALLS) break;
            _wcalls.Add(w);
        }
    }

    /// <summary>Decodifica un periodo (campioni int16 @ 12000 Hz dall'inizio del periodo; il resto vale 0).</summary>
    public List<Fst4Decode> Decode(ReadOnlySpan<short> iwave, Fst4DecodeOptions o, int nutc)
    {
        var res = new List<Fst4Decode>();
        int iwspr = o.Wspr ? 1 : 0;
        _packer.DxCall = o.HisCall;      // dxcall13=hiscall; mycall13=mycall
        _packer.MyCall = o.MyCall;

        string mycall = F.Fix(o.MyCall, 12), hiscall = F.Fix(o.HisCall, 12);
        int l1 = mycall.IndexOf('\0'); if (l1 >= 0) mycall = F.Fix(mycall[..l1], 12);
        l1 = hiscall.IndexOf('\0'); if (l1 >= 0) hiscall = F.Fix(hiscall[..l1], 12);
        if (mycall != _mycall0 || hiscall != _hiscall0) SetApBits(mycall, hiscall);

        int nqsoProgress = o.QsoProgress;
        if (o.NfQso + nqsoProgress == -999) return res;
        int ntrperiod = o.TrPeriod;
        int nsps, nmax, ndown, nfft1;
        switch (ntrperiod)
        {
            case 15: nsps = 720; nmax = 15 * 12000; ndown = 18; nfft1 = nmax / ndown * ndown; break;
            case 30: nsps = 1680; nmax = 30 * 12000; ndown = 42; nfft1 = 359856; break;
            case 60: nsps = 3888; nmax = 60 * 12000; ndown = 108; nfft1 = 7500 * 96; break;
            case 120: nsps = 8200; nmax = 120 * 12000; ndown = 205; nfft1 = 7200 * 200; break;
            case 300: nsps = 21504; nmax = 300 * 12000; ndown = 512; nfft1 = 7020 * 512; break;
            case 900: nsps = 66560; nmax = 900 * 12000; ndown = 1664; nfft1 = 6480 * 1664; break;
            case 1800: nsps = 134400; nmax = 1800 * 12000; ndown = 3360; nfft1 = 6426 * 3360; break;
            default: throw new ArgumentOutOfRangeException(nameof(o), "T/R FST4: 15, 30, 60, 120, 300, 900 o 1800 s");
        }
        int depth = o.Depth & 3;
        if (depth < 1) throw new ArgumentOutOfRangeException(nameof(o), "Depth 1..3");
        int nss = nsps / ndown;
        float fs = 12000.0f;
        float fs2 = fs / ndown;
        int nspsec = F.NInt(fs2);
        float dt = 1.0f / fs;
        float dt2 = 1.0f / fs2;
        float tt = nsps * dt;
        float baud = 1.0f / tt;
        float sigbw = 4.0f * baud;
        int nfft2 = nfft1 / ndown;
        nfft1 = nfft2 * ndown;
        const int hmod = 1;

        EnsureBuffers(nfft1, nfft2);

        int jittermax = 2, nblock = 4;
        bool doK50 = false;
        if (depth == 3) { nblock = 4; jittermax = 2; doK50 = true; }
        else if (depth == 2) { nblock = 4; jittermax = 2; doK50 = false; }
        else { nblock = 4; jittermax = 0; doK50 = false; }

        const int ndropmax = 1;
        int nexp = o.NExpDecode;
        bool singleDecode = (nexp & 32) != 0;
        int npct = 0;
        int nb = nexp / 256 - 3;
        if (nb >= 0) npct = nb;
        int inb1 = 20, inb2 = 5;
        if (nb == -1) inb2 = 5;
        else if (nb == -2) inb2 = 2;
        else if (nb == -3) inb2 = 1;
        else inb1 = 0;

        int nfqso = o.NfQso, ntol = o.Ntol, nfa = o.Nfa, nfb = o.Nfb;
        float fa, fb;
        if (iwspr == 1)
        {
            nfa = Math.Max(100, nfqso - ntol - 100);
            nfb = Math.Min(4800, nfqso + ntol + 100);
            fa = Math.Max(100, F.NInt(nfqso + 1.5f * baud - ntol));
            fb = Math.Min(4800, F.NInt(nfqso + 1.5f * baud + ntol));
        }
        else
        {
            fa = Math.Max(100, F.NInt(nfa + 1.5f * baud));
            fb = Math.Min(4800, F.NInt(nfb + 1.5f * baud));
            nfa = Math.Max(100, nfa - 100);
            nfb = Math.Min(4800, nfb + 100);
        }

        // iwave(30*60*12000): campioni oltre quelli forniti a zero; il blanker li modifica in loco
        var wave = new short[nfft1];
        iwave[..Math.Min(iwave.Length, nfft1)].CopyTo(wave);

        var decodes = new List<string>();
        var cand = new float[200 * 5];
        var c2 = new float[2 * nfft2];
        var cframe = new float[2 * NN * nss];
        var bitmetrics = new float[320 * 4];
        var s4 = new float[4 * NN];
        var llrs = new float[240 * 4];
        var llr = new float[240];
        var apmask = new byte[240];
        var message101 = new byte[101];
        var message74 = new byte[74];
        var cw = new byte[240];
        var itone = new int[NN];
        int isbest = 0;
        float sbest, fcbest;

        for (int inb = 0; inb <= inb1; inb += inb2)
        {
            if (nb < 0) npct = inb;
            Blanker(wave, nfft1, ndropmax, npct, _big!.Data);
            _big.Execute();
            ReadOnlySpan<float> cbig = _big.Data;
            const int nsyncoh = 8;
            float minsync = 1.20f;
            if (ntrperiod == 15) minsync = 1.15f;

            int ncand = GetCandidates(cbig, nfft1, nsps, hmod, fs, fa, fb, nfa, nfb, minsync, _cand0);
            var cand0 = _cand0;
            for (int icand = 1; icand <= ncand; icand++)
            {
                float fc0 = cand0[Ci(icand, 1)];
                if (iwspr == 0 && nb < 0 && npct != 0 && MathF.Abs(fc0 - (nfqso + 1.5f * baud)) > ntol) continue;
                Downsample(cbig, nfft1, ndown, fc0, sigbw, c2);
                SyncSearch(c2, nfft2, hmod, fs2, nss, ntrperiod, nsyncoh, o.EmeDelay, out sbest, out fcbest, ref isbest);
                cand0[Ci(icand, 3)] = fc0 + fcbest;
                cand0[Ci(icand, 4)] = isbest;
            }

            for (int icand = 1; icand <= ncand; icand++)
            {
                float fc = cand0[Ci(icand, 3)];
                int isb = F.NInt(cand0[Ci(icand, 4)]);
                for (int ic2 = icand + 1; ic2 <= ncand; ic2++)
                {
                    float fc2 = cand0[Ci(ic2, 3)];
                    int isbest2 = F.NInt(cand0[Ci(ic2, 4)]);
                    if (fc2 > 0.0f && MathF.Abs(fc2 - fc) < 0.10f * baud && Math.Abs(isbest2 - isb) <= 2)
                        cand0[Ci(ic2, 3)] = -1;
                }
            }
            int ic = 0;
            for (int icand = 1; icand <= ncand; icand++)
                if (cand0[Ci(icand, 3)] > 0)
                {
                    ic++;
                    for (int c = 1; c <= 5; c++) cand0[Ci(ic, c)] = cand0[Ci(icand, c)];
                }
            ncand = ic;

            if (iwspr == 0 && !singleDecode)
            {
                int k = 0;
                for (int i = 1; i <= ncand; i++)
                    if (MathF.Abs(cand0[Ci(i, 3)] - (nfqso + 1.5f * baud)) <= 20)
                    { k++; for (int c = 1; c <= 5; c++) cand[Ci(k, c)] = cand0[Ci(i, c)]; }
                for (int i = 1; i <= ncand; i++)
                    if (MathF.Abs(cand0[Ci(i, 3)] - (nfqso + 1.5f * baud)) > 20)
                    { k++; for (int c = 1; c <= 5; c++) cand[Ci(k, c)] = cand0[Ci(i, c)]; }
            }
            else Array.Copy(cand0, cand, cand.Length);

            for (int icand = 1; icand <= ncand; icand++)
            {
                float fcSynced = cand[Ci(icand, 3)];
                isbest = F.NInt(cand[Ci(icand, 4)]);
                float xdt = (isbest - nspsec) / fs2;
                if (ntrperiod == 15) xdt = (isbest - nspsec / 2.0f) / fs2;
                Downsample(cbig, nfft1, ndown, fcSynced, sigbw, c2);

                for (int ijitter = 0; ijitter <= jittermax; ijitter++)
                {
                    int ioffset = ijitter == 1 ? 1 : ijitter == 2 ? -1 : 0;
                    int is0 = isbest + ioffset;
                    int iend = is0 + 160 * nss - 1;
                    if (is0 < 0 || iend > nfft2 - 1) continue;
                    Array.Copy(c2, 2 * is0, cframe, 0, 2 * 160 * nss);
                    Array.Clear(bitmetrics);
                    if (BitMetrics(cframe, nss, bitmetrics, s4)) continue;

                    for (int il = 0; il < 4; il++)
                    {
                        Array.Copy(bitmetrics, il * 320 + 16, llrs, il * 240, 60);
                        Array.Copy(bitmetrics, il * 320 + 92, llrs, il * 240 + 60, 60);
                        Array.Copy(bitmetrics, il * 320 + 168, llrs, il * 240 + 120, 60);
                        Array.Copy(bitmetrics, il * 320 + 244, llrs, il * 240 + 180, 60);
                    }
                    float amax = 0f;
                    for (int i = 0; i < 240; i++) amax = MathF.Max(amax, MathF.Abs(llrs[3 * 240 + i]));
                    float apmag = amax * 1.1f;
                    int ntmax = nblock + NapPasses[nqsoProgress];
                    if (o.ApCqOnly) ntmax = nblock + 1;
                    if (depth == 1) ntmax = nblock;
                    Array.Clear(apmask);
                    if (iwspr == 1) { nblock = 4; ntmax = nblock; }

                    int iaptype = 0;
                    for (int itry = 1; itry <= ntmax; itry++)
                    {
                        if (itry <= nblock) Array.Copy(llrs, (itry - 1) * 240, llr, 0, 240);
                        if (itry <= nblock) { Array.Clear(apmask); iaptype = 0; }
                        if (itry > nblock && iwspr == 0)
                        {
                            Array.Copy(llrs, (nblock - 1) * 240, llr, 0, 240);
                            iaptype = NapTypes[nqsoProgress, itry - nblock - 1];
                            if (o.ApCqOnly) iaptype = 1;
                            if (iaptype >= 2 && _apbits[0] > 1) continue;
                            if (iaptype >= 3 && _apbits[29] > 1) continue;
                            if (iaptype == 1)
                            {
                                Array.Clear(apmask);
                                for (int i = 0; i < 29; i++) { apmask[i] = 1; llr[i] = apmag * Mcq[i]; }
                            }
                            if (iaptype == 2)
                            {
                                Array.Clear(apmask);
                                for (int i = 0; i < 29; i++) { apmask[i] = 1; llr[i] = apmag * _apbits[i]; }
                            }
                            if (iaptype == 3)
                            {
                                Array.Clear(apmask);
                                for (int i = 0; i < 58; i++) { apmask[i] = 1; llr[i] = apmag * _apbits[i]; }
                            }
                            if (iaptype is 4 or 5 or 6)
                            {
                                Array.Clear(apmask);
                                for (int i = 0; i < 77; i++) apmask[i] = 1;
                                for (int i = 0; i < 58; i++) llr[i] = apmag * _apbits[i];
                                var tail = iaptype == 4 ? Mrrr : iaptype == 5 ? M73 : Mrr73;
                                for (int i = 0; i < 19; i++) llr[58 + i] = apmag * tail[i];
                            }
                        }

                        int nharderrors = -1;
                        bool ok = false;
                        string msg = "";
                        LdpcResult r;
                        if (iwspr == 0)
                        {
                            r = _ldpc.Decode(llr, 91, 2, 3, apmask, message101, cw);
                            nharderrors = r.HardErrors;
                            if (!HasOne(cw)) { continue; }
                            var c77 = new char[77];
                            for (int i = 0; i < 77; i++) c77[i] = (char)('0' + ((message101[i] + Fst4Tones.Rvec[i]) & 1));
                            msg = F.Fix(_packer.Unpack77(new string(c77), 1, out ok), 37);
                        }
                        else
                        {
                            r = _ldpc.Decode(llr, 66, 2, 3, apmask, message74, cw);
                            nharderrors = r.HardErrors;
                            if (nharderrors >= 0)
                            {
                                if (!HasOne(cw)) { continue; }
                                string c77 = Wspr50(message74);
                                msg = F.Fix(_packer.Unpack77(c77, 1, out ok), 37);
                                if (o.PrintHash22 && ok && msg.Contains("<...>"))
                                {
                                    int n22 = Convert.ToInt32(c77[..22], 2);
                                    int i1 = msg.IndexOf(' ');
                                    string wp = F.Trim(F.Fix(msg[(i1 + 1)..], 20));
                                    msg = F.Fix("<" + n22.ToString("D7") + ">" + " " + wp, 37);
                                }
                                if (ok && doK50) UpdateWsprCalls(msg);
                            }
                            iaptype = 0;
                            if (!ok && doK50)
                            {
                                r = _ldpc.Decode(llr, 50, 1, 4, apmask, message74, cw);
                                nharderrors = r.HardErrors;
                                if (!HasOne(cw)) { continue; }
                                string c77 = Wspr50(message74);
                                msg = F.Fix(_packer.Unpack77(c77, 1, out ok), 37);
                                if (ok)
                                {
                                    ok = false;
                                    foreach (var w in _wcalls)
                                    {
                                        string tw = F.Trim(w);
                                        if (tw.Length == 0 || msg.Contains(tw, StringComparison.Ordinal)) ok = true;
                                    }
                                }
                            }
                        }

                        if (nharderrors >= 0 && ok)
                        {
                            if (decodes.Contains(msg)) goto nextCandidate;
                            decodes.Add(msg);
                            if (iwspr == 0) Fst4Tones.TonesFromBits(message101, itone, 0);
                            else Fst4Tones.TonesFromBits(message74, itone, 1);
                            float xsig = 0;
                            for (int i = 0; i < NN; i++) xsig += s4[4 * i + itone[i]];
                            float bas = cand[Ci(icand, 5)];
                            float calfac = ntrperiod switch
                            {
                                15 => 800.0f, 30 => 600.0f, 60 => 430.0f, 120 => 390.0f, 300 => 340.0f, 900 => 320.0f, 1800 => 320.0f, _ => 430.0f,
                            };
                            float arg = calfac * xsig / bas - 1.0f;
                            float xsnr = arg > 0.0f
                                ? 10 * Crt.Log10f(arg) + SnrBandTerm + 10 * Crt.Log10f(8200.0f / nsps)
                                : -99.9f;
                            int nsnr = F.NInt(xsnr);
                            float fsig = fcSynced - 1.5f * baud;
                            res.Add(new Fst4Decode(nsnr, xdt, fsig, iaptype, 0.0f, F.Trim(msg)));
                            goto nextCandidate;
                        }
                    }
                }
            nextCandidate:;
            }
        }
        return res;
    }

    /// <summary>Buffer FFTW (allineati) per la FFT dell'intero periodo e il sottocampionamento.</summary>
    internal void EnsureBuffers(int nfft1, int nfft2)
    {
        if (_big == null || _big.N != nfft1) { _big?.Dispose(); _big = new FftwR2C(nfft1); }
        if (_c2 == null || _c2.N != nfft2) { _c2?.Dispose(); _c2 = new FftwC2C(nfft2, +1); }
    }

    /// <summary>blanker + FFT r2c dell'intero periodo (per le prove): restituisce nfft1+2 float.</summary>
    internal float[] BigFftForTest(short[] wave, int nfft1, int npct)
    {
        EnsureBuffers(nfft1, _c2?.N ?? 16);
        Blanker(wave, nfft1, 1, npct, _big!.Data);
        _big.Execute();
        return _big.Data.ToArray();
    }

    /// <summary>10*log10(1.46/2500): costante piegata dal compilatore (log10 arrotondato correttamente).</summary>
    private static readonly float SnrBandTerm = 10 * (float)Math.Log10(1.46f / 2500f);

    private static int Ci(int i, int c) => (c - 1) * 200 + (i - 1);   // candidates(200,5) per colonne

    private static bool HasOne(byte[] cw)
    {
        foreach (var b in cw) if (b == 1) return true;
        return false;
    }

    private static string Wspr50(byte[] m74)
    {
        var c = new char[77];
        for (int i = 0; i < 50; i++) c[i] = (char)('0' + m74[i]);
        "000000000000000000000110000".CopyTo(0, c, 50, 27);
        return new string(c);
    }

    private void UpdateWsprCalls(string msg)
    {
        int i1 = msg.IndexOf(' ');
        int i2 = i1 + 1 + msg[(i1 + 1)..].IndexOf(' ') + 1;   // i2 = i1 + index(msg(i1+1:),' ') (1-based)
        string wpart = F.Fix(F.Trim(msg[..i2]), 20);
        if (wpart.Contains('/') || wpart.Contains('<')) return;
        foreach (var w in _wcalls) if (w.Contains(wpart, StringComparison.Ordinal)) return;
        if (_wcalls.Count < MAXWCALLS) _wcalls.Add(wpart);
        else { _wcalls.RemoveAt(0); _wcalls.Add(wpart); }
    }

    private void SetApBits(string mycall, string hiscall)
    {
        Array.Clear(_apbits);
        _apbits[0] = 99;
        _apbits[29] = 99;
        if (F.Trim(mycall).Length >= 3)
        {
            bool nohiscall = false;
            string hc0 = hiscall;
            if (F.Trim(hc0).Length < 3) { hc0 = mycall; nohiscall = true; }
            string msg = F.Fix(F.Trim(mycall) + " " + F.Trim(hc0) + " RR73", 37);
            int i3 = -1, n3 = -1;
            string c77 = _packer.Pack77(msg, ref i3, ref n3);
            string msgsent = F.Fix(_packer.Unpack77(c77, 1, out bool ok), 37);
            if (i3 == 1 && msg == msgsent && ok)
            {
                for (int i = 0; i < 77; i++) _apbits[i] = 2 * (((c77[i] == '1' ? 1 : 0) + Fst4Tones.Rvec[i]) % 2) - 1;
                if (nohiscall) _apbits[29] = 99;
            }
        }
        _mycall0 = mycall;
        _hiscall0 = hiscall;
    }

    // ================================================================== stadi

    /// <summary>blanker(iwave, nz, ndropmax, npct, c_bigfft): campioni (eventualmente azzerati) nel buffer r2c.</summary>
    internal static void Blanker(short[] iwave, int nz, int ndropmax, int npct, Span<float> big)
    {
        float fblank = 0.01f * npct;
        var hist = new int[32769];
        for (int i = 0; i < nz; i++)
        {
            if (iwave[i] == -32768) iwave[i] = -32767;
            hist[Math.Abs((int)iwave[i])]++;
        }
        int n = 0, ii;
        int lim = F.NInt(nz * fblank / ndropmax);
        for (ii = 32768; ii >= 0; ii--)
        {
            n += hist[ii];
            if (n >= lim) break;
        }
        int nthresh = ii;
        int ndrop = 0;
        for (int i = 1; i <= nz; i++)
        {
            int i0 = iwave[i - 1];
            if (ndrop > 0) { i0 = 0; ndrop--; }
            if (Math.Abs(i0) > nthresh) { i0 = 0; ndrop = ndropmax; }
            big[i - 1] = i0;
        }
    }

    /// <summary>get_candidates_fst4: candidates(200,5) per colonne. Restituisce ncand.</summary>
    internal int GetCandidates(ReadOnlySpan<float> cbig, int nfft1, int nsps, int hmod, float fs, float fa, float fb,
        int nfa, int nfb, float minsync, float[] candidates)
    {
        float df1 = fs / nfft1;
        float baud = fs / nsps;
        float df2 = baud / 2.0f;
        int nd = (int)(df2 / df1);
        int ndh = nd / 2;
        int ia = F.NInt(MathF.Max(100.0f, fa) / df2);
        int ib = F.NInt(MathF.Min(4800.0f, fb) / df2);
        int ina = F.NInt(MathF.Max(100.0f, nfa) / df2);
        int inb = F.NInt(MathF.Min(4800.0f, nfb) / df2);
        if (ia < ina) ia = ina;
        if (ib > inb) ib = inb;
        int nnw = F.NInt(48000.0f * nsps * 2.0f / fs);
        var s = new float[nnw + 1];
        for (int i = ina; i <= inb; i++)
        {
            int j0 = F.NInt(i * df2 / df1);
            for (int j = j0 - ndh; j <= j0 + ndh; j++)
            {
                float re = cbig[2 * j], im = cbig[2 * j + 1];
                s[i] = s[i] + re * re + im * im;           // (s + re**2) + im**2
            }
        }
        ina = Math.Max(ina, 1 + 3 * hmod);
        inb = Math.Min(inb, nnw - 3 * hmod);
        var s2 = new float[nnw + 1];
        for (int i = ina; i <= inb; i++) s2[i] = s[i - hmod * 3] + s[i - hmod] + s[i + hmod] + s[i + hmod * 3];
        var sbase = new float[nnw + 1];
        Baseline(s2, nnw, ina + hmod * 3, inb - hmod * 3, 30, sbase);
        for (int i = ina; i <= inb; i++) if (sbase[i] <= 0.0f) return _ncandLast;   // come in WSJT-X: lista invariata
        for (int i = ina; i <= inb; i++) s2[i] = s2[i] / sbase[i];

        int ncand = 0;
        Array.Clear(candidates);
        if (ia < 3) ia = 3;
        if (ib > nnw - 2) ib = nnw - 2;
        while (ncand < 200)
        {
            int iploc = ia;                              // maxloc: primo massimo; intervallo vuoto -> 0
            if (ib < ia) iploc = ia - 1;
            float pval = s2[iploc];
            for (int i = ia + 1; i <= ib; i++) if (s2[i] > pval) { pval = s2[i]; iploc = i; }
            if (pval < minsync) break;
            for (int i = -3; i <= 3; i++)
            {
                int k = iploc + 2 * hmod * i;
                if (k >= ia && k <= ib) s2[k] = MathF.Max(0.0f, s2[k] - 0.9f * pval * Xdb[i + 3]);
            }
            ncand++;
            candidates[Ci(ncand, 1)] = df2 * iploc;
            candidates[Ci(ncand, 2)] = pval;
            candidates[Ci(ncand, 5)] = sbase[iploc];
        }
        _ncandLast = ncand;
        return ncand;
    }

    /// <summary>fst4_baseline(s, np, ia, ib, npct, sbase): s e sbase 1-based (np+1 elementi).</summary>
    internal static void Baseline(float[] s, int np, int ia, int ib, int npct, float[] sbase)
    {
        var sw = new float[np + 1];
        for (int i = ia; i <= ib; i++) sw[i] = 10.0f * Crt.Log10f(s[i]);
        const int nterms = 3, nseg = 8;
        int nlen = (ib - ia + 1) / nseg;
        int i0 = (ib - ia + 1) / 2;
        int k = 0;
        var x = new double[1001]; var y = new double[1001];
        for (int n = 1; n <= nseg; n++)
        {
            int ja = ia + (n - 1) * nlen;
            int jb = ja + nlen - 1;
            float bas = SpectrumBaseline.Pctile(sw, ja, nlen, npct);
            for (int i = ja; i <= jb; i++)
                if (sw[i] <= bas)
                {
                    if (k < 1000) k++;
                    x[k] = i - i0;
                    y[k] = sw[i];
                }
        }
        Span<double> a = stackalloc double[6];
        a.Clear();
        SpectrumBaseline.Polyfit(x, y, k, nterms, a);
        Array.Clear(sbase);
        for (int i = ia; i <= ib; i++)
        {
            double t = i - i0;
            sbase[i] = (float)(a[1] + t * (a[2] + t * a[3]) + (double)0.2f);
        }
        for (int i = 1; i <= np; i++) sbase[i] = Crt.Powf(10.0f, sbase[i] / 10.0f);
    }

    /// <summary>fst4_downsample: c1 interleaved (2*nfft2), FFT inversa c2c.</summary>
    internal void Downsample(ReadOnlySpan<float> cbig, int nfft1, int ndown, float f0, float sigbw, float[] c1Out)
    {
        int nfft2 = nfft1 / ndown;
        var c2 = _c2!;
        if (c2.N != nfft2) throw new InvalidOperationException();
        var c1 = c2.Data;
        float df = 12000.0f / nfft1;
        int i0 = F.NInt(f0 / df);
        int ih = F.NInt((f0 + 1.3f * sigbw / 2.0f) / df);
        int nbw = ih - i0 + 1;
        c1.Clear();
        c1[0] = cbig[2 * i0]; c1[1] = cbig[2 * i0 + 1];
        for (int i = 1; i <= nbw; i++)
        {
            if (i0 + i <= nfft1 / 2) { c1[2 * i] = cbig[2 * (i0 + i)]; c1[2 * i + 1] = cbig[2 * (i0 + i) + 1]; }
            if (i0 - i >= 0) { c1[2 * (nfft2 - i)] = cbig[2 * (i0 - i)]; c1[2 * (nfft2 - i) + 1] = cbig[2 * (i0 - i) + 1]; }
        }
        float fn = nfft2;
        for (int i = 0; i < 2 * nfft2; i++) c1[i] = c1[i] / fn;
        c2.Execute();
        c1.CopyTo(c1Out);
    }

    // stato di sync_fst4 (variabili SAVE e common /sync240com/)
    private float[] _csync1 = [], _csync2 = [], _csynct1 = [], _csynct2 = [];
    private int _nss0 = -1, _ntr0 = -1;
    private float _f0save = -99.9f, _sdt;

    /// <summary>sync_fst4(cd0, i0, f0, hmod, ncoh, np, nss, ntr, fs): cd0 interleaved (np complessi).</summary>
    internal float Sync(ReadOnlySpan<float> cd0, int i0, float f0, int hmod, int ncoh, int np, int nss, int ntr, float fs)
    {
        int nz = 8 * nss;
        float twopi = TwoPi;
        if (nss != _nss0 || ntr != _ntr0)
        {
            _sdt = 1 / fs;
            _csync1 = new float[2 * nz]; _csync2 = new float[2 * nz];
            _csynct1 = new float[2 * nz]; _csynct2 = new float[2 * nz];
            int k = 0;
            float phi1 = 0.0f, phi2 = 0.0f;
            for (int i = 0; i <= 7; i++)
            {
                float dphi1 = twopi * hmod * (Fst4Tones.Sync1[i] - 1.5f) / nss;
                float dphi2 = twopi * hmod * (Fst4Tones.Sync2[i] - 1.5f) / nss;
                for (int j = 1; j <= nss; j++)
                {
                    _csync1[2 * k] = Crt.Cosf(phi1); _csync1[2 * k + 1] = Crt.Sinf(phi1);
                    _csync2[2 * k] = Crt.Cosf(phi2); _csync2[2 * k + 1] = Crt.Sinf(phi2);
                    phi1 = (phi1 + dphi1) % twopi;
                    phi2 = (phi2 + dphi2) % twopi;
                    k++;
                }
            }
            _nss0 = nss;
            _ntr0 = ntr;
            _f0save = -1.0e30f;
        }
        if (f0 != _f0save)
        {
            float dphi = twopi * f0 * _sdt;
            float phi = 0.0f;
            for (int i = 0; i < nz; i++)
            {
                float cr = Crt.Cosf(phi), ci = Crt.Sinf(phi);
                float a1 = _csync1[2 * i], b1 = _csync1[2 * i + 1];
                _csynct1[2 * i] = cr * a1 - ci * b1; _csynct1[2 * i + 1] = cr * b1 + ci * a1;
                float a2 = _csync2[2 * i], b2 = _csync2[2 * i + 1];
                _csynct2[2 * i] = cr * a2 - ci * b2; _csynct2[2 * i + 1] = cr * b2 + ci * a2;
                phi = (phi + dphi) % twopi;
            }
            _f0save = f0;
            _nss0 = nss;
        }

        int i1 = i0, i2 = i0 + 38 * nss, i3 = i0 + 76 * nss, i4 = i0 + 114 * nss, i5 = i0 + 152 * nss;
        float s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0;
        if (ncoh <= 0) throw new NotSupportedException("sync_fst4: ncoh <= 0 non usato dal decoder");
        int nsec = 8 / ncoh;
        int len = ncoh * nss;
        for (int i = 1; i <= nsec; i++)
        {
            int isx = (i - 1) * ncoh * nss;
            float z1 = 0, z2, z3, z4, z5 = 0;
            if (i1 + isx >= 1) z1 = CorrAbs(cd0, i1 + isx, _csynct1, isx, len);
            z2 = CorrAbs(cd0, i2 + isx, _csynct2, isx, len);
            z3 = CorrAbs(cd0, i3 + isx, _csynct1, isx, len);
            z4 = CorrAbs(cd0, i4 + isx, _csynct2, isx, len);
            if (i5 + isx + ncoh * nss - 1 <= np) z5 = CorrAbs(cd0, i5 + isx, _csynct1, isx, len);
            s1 = s1 + z1 / nz;
            s2 = s2 + z2 / nz;
            s3 = s3 + z3 / nz;
            s4 = s4 + z4 / nz;
            s5 = s5 + z5 / nz;
        }
        return s1 + s2 + s3 + s4 + s5;
    }

    /// <summary>abs(sum(cd0(a:a+len-1)*conjg(cs(b+1:b+len)))) con somma sequenziale.</summary>
    private static float CorrAbs(ReadOnlySpan<float> cd0, int a, float[] cs, int b, int len)
    {
        float sr = 0f, si = 0f;
        var x = cd0.Slice(2 * a, 2 * len);
        var y = cs.AsSpan(2 * b, 2 * len);
        for (int k = 0; k < len; k++)
        {
            float ar = x[2 * k], ai = x[2 * k + 1], br = y[2 * k], bi = y[2 * k + 1];
            sr += ar * br + ai * bi;
            si += ai * br - ar * bi;
        }
        return Crt.CAbs(sr, si);
    }

    /// <summary>fst4_sync_search: c2 interleaved (nfft2 complessi).</summary>
    internal void SyncSearch(ReadOnlySpan<float> c2, int nfft2, int hmod, float fs2, int nss, int ntrperiod, int nsyncoh,
        float emedelay, out float sbest, out float fcbest, ref int isbest)
    {
        int nspsec = (int)fs2;
        float baud = fs2 / nss;
        float fc1 = 0.0f;
        int is0, ishw;
        if (emedelay < 0.1f) { is0 = (int)(1.5f * nspsec); ishw = (int)(1.5f * nspsec); }
        else { is0 = F.NInt((emedelay + 1.0f) * nspsec); ishw = (int)(1.5f * nspsec); }
        sbest = -1.0e30f;
        fcbest = 0f;
        for (int iff = -12; iff <= 12; iff++)
        {
            float fc = fc1 + 0.1f * baud * iff;
            for (int istart = Math.Max(1, is0 - ishw); istart <= is0 + ishw; istart += 4 * hmod)
            {
                float sync = Sync(c2, istart, fc, hmod, nsyncoh, nfft2, nss, ntrperiod, fs2);
                if (sync > sbest) { fcbest = fc; isbest = istart; sbest = sync; }
            }
        }
        fc1 = fcbest;
        is0 = isbest;
        ishw = 4 * hmod;
        int isst = 1 * hmod;
        sbest = 0.0f;
        for (int iff = -7; iff <= 7; iff++)
        {
            float fc = fc1 + 0.02f * baud * iff;
            for (int istart = Math.Max(1, is0 - ishw); istart <= is0 + ishw; istart += isst)
            {
                float sync = Sync(c2, istart, fc, hmod, nsyncoh, nfft2, nss, ntrperiod, fs2);
                if (sync > sbest) { fcbest = fc; isbest = istart; sbest = sync; }
            }
        }
    }

    // ============================================================ metriche di bit

    private float[] _ci = [];
    private int _nssBm = -1;
    private static readonly int[] GrayMap = [0, 1, 3, 2];
    private static readonly int[] HbSync1 = [0, 0, 0, 1, 1, 0, 1, 1, 0, 1, 0, 0, 1, 1, 1, 0];
    private static readonly int[] HbSync2 = [1, 1, 1, 0, 0, 1, 0, 0, 1, 0, 1, 1, 0, 0, 0, 1];
    private readonly float[] _cs = new float[2 * 4 * NN];
    private readonly float[] _s2 = new float[65536], _rowMax = new float[256], _colMax = new float[256];

    /// <summary>
    /// get_fst4_bitmetrics(cd, nss, bitmetrics, s4, nsync_qual, badsync): cd interleaved (160*nss
    /// complessi), bitmetrics(320,4) e s4(0:3,160) per colonne. Restituisce badsync.
    /// </summary>
    internal bool BitMetrics(ReadOnlySpan<float> cd, int nss, float[] bitmetrics, float[] s4) => BitMetrics(cd, nss, bitmetrics, s4, out _);

    internal bool BitMetrics(ReadOnlySpan<float> cd, int nss, float[] bitmetrics, float[] s4, out int nsyncQual)
    {
        nsyncQual = 0;
        if (nss != _nssBm)
        {
            _ci = new float[2 * nss * 4];
            float twopi = TwoPi;
            float dphi = twopi / nss;
            for (int itone = 0; itone <= 3; itone++)
            {
                float dp = (itone - 1.5f) * dphi;
                float phi = 0.0f;
                for (int j = 0; j < nss; j++)
                {
                    _ci[2 * (itone * nss + j)] = Crt.Cosf(phi);
                    _ci[2 * (itone * nss + j) + 1] = Crt.Sinf(phi);
                    phi = (phi + dp) % twopi;
                }
            }
            _nssBm = nss;
        }
        var cs = _cs;
        for (int k = 0; k < NN; k++)
        {
            int i1 = k * nss;
            for (int itone = 0; itone <= 3; itone++)
            {
                float sr = 0f, si = 0f;
                int cb = itone * nss;
                for (int j = 0; j < nss; j++)
                {
                    float ar = cd[2 * (i1 + j)], ai = cd[2 * (i1 + j) + 1];
                    float br = _ci[2 * (cb + j)], bi = _ci[2 * (cb + j) + 1];
                    sr += ar * br + ai * bi;
                    si += ai * br - ar * bi;
                }
                cs[2 * (4 * k + itone)] = sr; cs[2 * (4 * k + itone) + 1] = si;
                float a = Crt.CAbs(sr, si);
                s4[4 * k + itone] = a * a;
            }
        }

        int nsync = 0;
        for (int k = 1; k <= 8; k++)
        {
            if (Fst4Tones.Sync1[k - 1] == MaxLoc4(s4, k)) nsync++;
            if (Fst4Tones.Sync2[k - 1] == MaxLoc4(s4, k + 38)) nsync++;
            if (Fst4Tones.Sync1[k - 1] == MaxLoc4(s4, k + 76)) nsync++;
            if (Fst4Tones.Sync2[k - 1] == MaxLoc4(s4, k + 114)) nsync++;
            if (Fst4Tones.Sync1[k - 1] == MaxLoc4(s4, k + 152)) nsync++;
        }
        if (nsync < 16) return true;

        Array.Clear(bitmetrics);
        Span<float> c1 = stackalloc float[2 * 4 * 8];     // c1(4,8)
        Span<float> c2 = stackalloc float[2 * 16 * 4];    // c2(16,4)
        Span<float> c4 = stackalloc float[2 * 256 * 2];   // c4(256,2)
        Span<float> sv = stackalloc float[256];
        for (int k = 1; k <= NN; k += 8)
        {
            for (int m = 1; m <= 8; m++)
            {
                for (int n = 1; n <= 4; n++)
                {
                    int src = 2 * (4 * (k + m - 2) + GrayMap[n - 1]);
                    c1[2 * ((m - 1) * 4 + n - 1)] = cs[src];
                    c1[2 * ((m - 1) * 4 + n - 1) + 1] = cs[src + 1];
                    sv[n - 1] = Crt.CAbs(cs[src], cs[src + 1]);
                }
                int ipt = (k - 1) * 2 + 2 * (m - 1) + 1;
                for (int ib = 0; ib <= 1; ib++)
                {
                    float bm = MaskMax(sv, 4, 1 - ib, true) - MaskMax(sv, 4, 1 - ib, false);
                    if (ipt + ib > 2 * NN) continue;
                    bitmetrics[ipt + ib - 1] = bm;
                }
            }
            for (int m = 1; m <= 4; m++)
            {
                for (int i = 1; i <= 4; i++)
                    for (int j = 1; j <= 4; j++)
                    {
                        int isx = (i - 1) * 4 + j;
                        int a = 2 * ((2 * m - 2) * 4 + i - 1), b = 2 * ((2 * m - 1) * 4 + j - 1);
                        float re = c1[a] - c1[b], im = c1[a + 1] - c1[b + 1];
                        c2[2 * ((m - 1) * 16 + isx - 1)] = re; c2[2 * ((m - 1) * 16 + isx - 1) + 1] = im;
                        sv[isx - 1] = Crt.CAbs(re, im);
                    }
                int ipt = (k - 1) * 2 + 4 * (m - 1) + 1;
                for (int ib = 0; ib <= 3; ib++)
                {
                    float bm = MaskMax(sv, 16, 3 - ib, true) - MaskMax(sv, 16, 3 - ib, false);
                    if (ipt + ib > 2 * NN) continue;
                    bitmetrics[320 + ipt + ib - 1] = bm;
                }
            }
            for (int m = 1; m <= 2; m++)
            {
                for (int i = 1; i <= 16; i++)
                    for (int j = 1; j <= 16; j++)
                    {
                        int isx = (i - 1) * 16 + j;
                        int a = 2 * ((2 * m - 2) * 16 + i - 1), b = 2 * ((2 * m - 1) * 16 + j - 1);
                        float re = c2[a] + c2[b], im = c2[a + 1] + c2[b + 1];
                        c4[2 * ((m - 1) * 256 + isx - 1)] = re; c4[2 * ((m - 1) * 256 + isx - 1) + 1] = im;
                        sv[isx - 1] = Crt.CAbs(re, im);
                    }
                int ipt = (k - 1) * 2 + 8 * (m - 1) + 1;
                for (int ib = 0; ib <= 7; ib++)
                {
                    float bm = MaskMax(sv, 256, 7 - ib, true) - MaskMax(sv, 256, 7 - ib, false);
                    if (ipt + ib > 2 * NN) continue;
                    bitmetrics[640 + ipt + ib - 1] = bm;
                }
            }
            // 65536 correlazioni a 8 simboli: s2(is-1), is=(i-1)*256+j -> indice = 256*(i-1)+(j-1).
            // I bit 15..8 dell'indice sono quelli di i-1, i bit 7..0 quelli di j-1: i massimi con
            // maschera si ottengono dai massimi per riga e per colonna (il massimo e' esatto).
            var rowMax = _rowMax; var colMax = _colMax;
            Array.Clear(rowMax); Array.Clear(colMax);
            for (int i = 0; i < 256; i++)
            {
                float ar = c4[2 * i], ai = c4[2 * i + 1];
                float rm = 0f;
                for (int j = 0; j < 256; j++)
                {
                    float re = ar + c4[2 * (256 + j)], im = ai + c4[2 * (256 + j) + 1];
                    float v = Crt.CAbs(re, im);
                    if (v > rm) rm = v;
                    if (v > colMax[j]) colMax[j] = v;
                }
                rowMax[i] = rm;
            }
            int ipt8 = (k - 1) * 2 + 1;
            for (int ib = 0; ib <= 15; ib++)
            {
                int bit = 15 - ib;
                float[] src = bit >= 8 ? rowMax : colMax;
                int bb = bit >= 8 ? bit - 8 : bit;
                float m1 = float.MinValue, m0 = float.MinValue;
                for (int q = 0; q < 256; q++)
                {
                    if (((q >> bb) & 1) != 0) { if (src[q] > m1) m1 = src[q]; }
                    else if (src[q] > m0) m0 = src[q];
                }
                float bm = m1 - m0;
                if (ipt8 + ib > 2 * NN) continue;
                bitmetrics[960 + ipt8 + ib - 1] = bm;
            }
        }

        int nq = 0;
        for (int i = 0; i < 16; i++)
        {
            if (Hb(bitmetrics, i) == HbSync1[i]) nq++;
            if (Hb(bitmetrics, 76 + i) == HbSync2[i]) nq++;
            if (Hb(bitmetrics, 152 + i) == HbSync1[i]) nq++;
            if (Hb(bitmetrics, 228 + i) == HbSync2[i]) nq++;
            if (Hb(bitmetrics, 304 + i) == HbSync1[i]) nq++;
        }
        nsyncQual = nq;
        if (nq < 46) return true;

        for (int c = 0; c < 4; c++) NormalizeBmet(bitmetrics.AsSpan(c * 320, 320));
        const float scalefac = 2.83f;
        for (int i = 0; i < bitmetrics.Length; i++) bitmetrics[i] = scalefac * bitmetrics[i];
        return false;
    }

    private static int Hb(float[] bm, int i) => bm[i] >= 0 ? 1 : 0;

    /// <summary>maxloc(s4(:,k)) - 1 (primo massimo).</summary>
    private static int MaxLoc4(float[] s4, int k)
    {
        int b = 4 * (k - 1), ip = 0;
        float m = s4[b];
        for (int i = 1; i < 4; i++) if (s4[b + i] > m) { m = s4[b + i]; ip = i; }
        return ip;
    }

    /// <summary>maxval(s(0:n-1), mask = bit 'bit' dell'indice == set).</summary>
    private static float MaskMax(ReadOnlySpan<float> s, int n, int bit, bool set)
    {
        float m = float.MinValue;
        for (int i = 0; i < n; i++)
            if ((((i >> bit) & 1) != 0) == set && s[i] > m) m = s[i];
        return m;
    }

    /// <summary>normalizebmet (lib/ft8/ft8b.f90).</summary>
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

    public void Dispose()
    {
        _big?.Dispose(); _big = null;
        _c2?.Dispose(); _c2 = null;
    }
}
