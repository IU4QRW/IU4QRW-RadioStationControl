using System.Text;
using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Opzioni di wsprd. <see cref="Depth"/> imposta i valori che WSJT-X passa per Fast/Normal/Deep.</summary>
public sealed class WsprOptions
{
    /// <summary>Frequenza di dial in MHz (-f), arrotondata a 6 decimali come la riga di comando di WSJT-X.</summary>
    public double DialMHz { get; set; }

    /// <summary>Errore della frequenza di dial in Hz (-e).</summary>
    public double DialErrorHz { get; set; }

    /// <summary>Nessun jitter del tempo (-q).</summary>
    public bool Quick { get; set; }

    /// <summary>Numero di passate (3; 2 con -B; 1 con -s).</summary>
    public int Passes { get; set; } = 3;

    /// <summary>Sottrazione dei segnali decodificati (falsa con -s).</summary>
    public bool Subtraction { get; set; } = true;

    /// <summary>Limite di cicli per bit del Fano (-C).</summary>
    public uint MaxCycles { get; set; } = 10000;

    /// <summary>Profondita' dell'OSD (-o), -1 = disattivato.</summary>
    public int OsdDepth { get; set; } = -1;

    /// <summary>Piu' candidati (-d).</summary>
    public bool MoreCandidates { get; set; }

    /// <summary>Banda larga, +/-150 Hz (-w).</summary>
    public bool Wideband { get; set; }

    /// <summary>Bias della metrica di Fano (-z).</summary>
    public float Bias { get; set; } = 0.45f;

    /// <summary>Opzioni di WSJT-X per la profondita' 1 (Fast: -qB), 2 (Normal: -C 500 -o 4) o 3 (Deep: anche -d).</summary>
    public static WsprOptions ForDepth(int depth, double dialMHz = 0)
    {
        var o = new WsprOptions { DialMHz = dialMHz };
        if (depth <= 1) { o.Quick = true; o.Passes = 2; }
        else { o.MaxCycles = 500; o.OsdDepth = 4; o.MoreCandidates = depth >= 3; }
        return o;
    }

    /// <summary>Argomenti equivalenti per wsprd (senza -a e file).</summary>
    public List<string> ToArgs()
    {
        var a = new List<string>();
        if (Quick) a.Add("-q");
        if (!Subtraction) a.Add("-s");
        else if (Passes == 2) a.Add("-B");
        if (MaxCycles != 10000) { a.Add("-C"); a.Add(MaxCycles.ToString()); }
        if (OsdDepth >= 0) { a.Add("-o"); a.Add(OsdDepth.ToString()); }
        if (MoreCandidates) a.Add("-d");
        if (Wideband) a.Add("-w");
        if (DialErrorHz != 0) { a.Add("-e"); a.Add(DialErrorHz.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); }
        if (Bias != 0.45f) { a.Add("-z"); a.Add(Bias.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); }
        a.Add("-f"); a.Add(DialMHz.ToString("F6", System.Globalization.CultureInfo.InvariantCulture));
        return a;
    }
}

/// <summary>Una decodifica WSPR, con i campi della riga di ALL_WSPR.TXT.</summary>
public sealed record WsprDecode(
    string Date, string Time, float Snr, float Dt, double FreqMHz, float AudioHz, string Message, float Drift,
    float Sync, int Pass, int BlockSize, int Jitter, int DecodeType, int HardErrors, uint Cycles, uint Metric)
{
    /// <summary>Riga nel formato di ALL_WSPR.TXT.</summary>
    public string AllWsprLine() => Cfmt.Format(
        "{0,6} {1,4} {2} {3} {4}  {5,-22} {6,2} {7} {8,2} {9,2} {10,4} {11,2} {12,3} {13,5} {14,5}",
        Date, Time, Cfmt.F(Snr, 3, 0), Cfmt.F(Dt, 5, 2), Cfmt.F(FreqMHz, 11, 7), Message, (int)Drift, Cfmt.F(Sync, 5, 2),
        Pass, BlockSize, Jitter, DecodeType, HardErrors, Cycles / 81, (int)Metric);

    /// <summary>Riga come la stampa wsprd su console (e come la mostra WSJT-X).</summary>
    public string ConsoleLine() => $"{Time,4} {Cfmt.F(Snr, 3, 0)} {Cfmt.F(Dt, 4, 1)} {Cfmt.F(FreqMHz, 10, 6)} {(int)Drift,2}  {Message}";
}

/// <summary>printf("%w.pf") con arrotondamento corretto del valore double.</summary>
internal static class Cfmt
{
    public static string F(double v, int w, int p) =>
        v.ToString("F" + p, System.Globalization.CultureInfo.InvariantCulture).PadLeft(w);

    public static string Format(string f, params object[] a) => string.Format(System.Globalization.CultureInfo.InvariantCulture, f, a);
}

/// <summary>
/// Port di wsprd (lib/wsprd/wsprd.c di WSJT-X 3.0.2): ricerca dei candidati, sincronismo,
/// demodulazione non coerente a blocchi, Fano e OSD, sottrazione, su 114 s di audio a 12 kHz.
/// Identico al bit a WSJT-X.
/// </summary>
public sealed class WsprDecoder : IDisposable
{
    private const int Nfft2 = 46080, Nh2 = Nfft2 / 2, Nfft1 = Nfft2 * 32, NPoints = 114 * 12000, MaxPts = 65536;
    private const int Nbits = 81;

    private static readonly float Dt = (float)(1.0 / 375.0), Df = 375.0f / 256.0f;
    private static readonly float PiF = (float)3.14159265358979323846;
    private static readonly float Df15 = (float)(Df * 1.5), Df05 = (float)(Df * 0.5);
    private static readonly float TwoPiDt = 2 * PiF * Dt;

    private struct Cand { public float Freq, Snr; public int Shift; public float Drift, Sync; }

    private readonly float[] _idat = new float[MaxPts], _qdat = new float[MaxPts];
    private FftwOutOfPlace? _fft1, _fft2, _fft3;
    private readonly WsprFano _fano = new();
    private readonly WsprOsd _osd = new();

    /// <summary>Tabella dei nominativi (hashtable.txt di wsprd), condivisa fra le decodifiche.</summary>
    public WsprHashTable HashTable { get; } = new();

    public void Dispose()
    {
        _fft1?.Dispose(); _fft2?.Dispose(); _fft3?.Dispose();
        _fft1 = _fft2 = _fft3 = null;
    }

    /// <summary>
    /// Decodifica un periodo WSPR: samples sono i campioni a 12 kHz dall'inizio del periodo (ne
    /// servono 114 s; i mancanti valgono zero). date e time compaiono nei risultati (yymmdd, hhmm).
    /// </summary>
    public List<WsprDecode> Decode(ReadOnlySpan<short> samples, WsprOptions opt, string date = "000000", string time = "0000")
    {
        ReadWave(samples);
        return DecodeData(opt, date, time);
    }

    /// <summary>Per le prove: idat/qdat (65536 float) dopo readwavfile.</summary>
    internal (float[] idat, float[] qdat) ReadWaveForTest(ReadOnlySpan<short> samples)
    {
        ReadWave(samples);
        return ((float[])_idat.Clone(), (float[])_qdat.Clone());
    }

    // ---------------------------------------------------------------- readwavfile

    private void ReadWave(ReadOnlySpan<short> samples)
    {
        _fft1 ??= new FftwOutOfPlace(Nfft1, true);
        _fft2 ??= new FftwOutOfPlace(Nfft2, false, +1);
        var realin = _fft1.In;
        int n = Math.Min(samples.Length, NPoints);
        for (int i = 0; i < n; i++) realin[i] = (float)(samples[i] / 32768.0);
        realin[n..].Clear();
        _fft1.Execute();
        double df = 12000.0 / Nfft1;
        int i0 = (int)(1500.0 / df + 0.5);
        var fout = _fft1.Out;
        var fin = _fft2.In;
        for (int i = 0; i < Nfft2; i++)
        {
            int j = i0 + i;
            if (i > Nh2) j -= Nfft2;
            fin[2 * i] = fout[2 * j];
            fin[2 * i + 1] = fout[2 * j + 1];
        }
        _fft2.Execute();
        var o = _fft2.Out;
        for (int i = 0; i < Nfft2; i++)
        {
            _idat[i] = (float)(o[2 * i] / 1000.0);
            _qdat[i] = (float)(o[2 * i + 1] / 1000.0);
        }
        Array.Clear(_idat, Nfft2, MaxPts - Nfft2);
        Array.Clear(_qdat, Nfft2, MaxPts - Nfft2);
    }

    // ---------------------------------------------------------------- main

    private List<WsprDecode> DecodeData(WsprOptions opt, string date, string time)
    {
        var idat = _idat; var qdat = _qdat;
        int npoints = Nfft2;
        float df = 375.0f / 256.0f / 2;
        float fmin = opt.Wideband ? -150.0f : -110f, fmax = opt.Wideband ? 150.0f : 110f;
        double dialfreq = double.Parse(opt.DialMHz.ToString("F6", System.Globalization.CultureInfo.InvariantCulture),
            System.Globalization.CultureInfo.InvariantCulture) - opt.DialErrorHz * 1.0e-06;
        int npasses = opt.Subtraction ? Math.Clamp(opt.Passes, 1, 3) : 1;
        bool subtraction = opt.Subtraction;
        int ndepth = opt.OsdDepth;
        uint maxcycles = opt.MaxCycles;
        const int iifac = 8, symfac = 50, delta = 60;
        const float minsync1 = 0.10f;
        float minsync2 = 0.12f;
        float minrms = (float)(52.0 * (symfac / 64.0));
        var mettab = WsprCodec.MetricTable(opt.Bias);
        var ht = HashTable;

        var symbols = new byte[Nbits * 2];
        var decdata = new byte[11];
        var channelSymbols = new byte[Nbits * 2];
        var cw = new byte[162];
        var callsign = new byte[16];
        var grid = new byte[5];
        var callLocPow = new byte[23];
        var message = new sbyte[11] { -9, 13, -35, 123, 57, -39, 64, 0, 0, 0, 0 };
        var fsymbs = new float[162];
        var allfreqs = new float[100];
        var allcalls = new string[100];
        var decodes = new List<WsprDecode>();
        int uniques = 0, ndecodesPass = 0;
        uint metric = 0, cycles = 0;

        int nffts = 4 * (npoints / 512) - 1;
        _fft3 ??= new FftwOutOfPlace(512, false, -1);
        var ps = new float[512 * nffts];
        var sps = new float[512 * nffts];
        var w = new float[512];
        for (int i = 0; i < 512; i++) w[i] = (float)Crt.Sin(0.006147931 * i);
        var psavg = new float[512];
        var cand = new Cand[200];
        float minSnr = (float)Math.Pow(10.0, -8.0 / 10.0);
        const float snrScale = 26.3f;
        var pr3 = WsprCodec.Pr3.ToArray();

        for (int ipass = 0; ipass < npasses; ipass++)
        {
            if (ipass == 1 && ndecodesPass == 0 && npasses > 2) ipass = 2;
            int nblocksize = 1, maxdrift = 4;
            if (ipass < 2) { nblocksize = 1; maxdrift = 4; minsync2 = 0.12f; }
            if (ipass == 2) { nblocksize = 4; maxdrift = 0; minsync2 = 0.10f; }
            ndecodesPass = 0;

            // spettri a finestra su 2 simboli, passo mezzo simbolo
            var fin = _fft3.In; var fout = _fft3.Out;
            for (int i = 0; i < nffts; i++)
            {
                for (int j = 0; j < 512; j++)
                {
                    int k = i * 128 + j;
                    fin[2 * j] = idat[k] * w[j];
                    fin[2 * j + 1] = qdat[k] * w[j];
                }
                _fft3.Execute();
                for (int j = 0; j < 512; j++)
                {
                    int k = j + 256;
                    if (k > 511) k -= 512;
                    float re = fout[2 * k], im = fout[2 * k + 1];
                    ps[j * nffts + i] = re * re + im * im;
                }
            }
            for (int q = 0; q < ps.Length; q++) sps[q] = MathF.Sqrt(ps[q]);

            Array.Clear(psavg);
            for (int i = 0; i < nffts; i++)
                for (int j = 0; j < 512; j++) psavg[j] = psavg[j] + ps[j * nffts + i];

            var smspec = new float[411];
            for (int i = 0; i < 411; i++)
            {
                smspec[i] = 0.0f;
                for (int j = -3; j <= 3; j++) smspec[i] = smspec[i] + psavg[256 - 205 + i + j];
            }
            var tmpsort = (float[])smspec.Clone();
            Array.Sort(tmpsort);
            float noiseLevel = tmpsort[122];
            for (int j = 0; j < 411; j++)
            {
                smspec[j] = (float)(smspec[j] / noiseLevel - 1.0);
                if (smspec[j] < minSnr) smspec[j] = (float)(0.1 * minSnr);
            }

            Array.Clear(cand);
            int npk = 0;
            for (int j = 1; j < 410; j++)
            {
                if (smspec[j] > smspec[j - 1] && smspec[j] > smspec[j + 1] && npk < 200)
                {
                    cand[npk].Freq = (j - 205) * df;
                    cand[npk].Snr = (float)(10 * Crt.Log10(smspec[j]) - snrScale);
                    npk++;
                }
            }
            if (opt.MoreCandidates)
            {
                for (int j = 0; j < 411; j += 3)
                {
                    if (smspec[j] > minSnr && npk < 200)
                    {
                        cand[npk].Freq = (j - 205) * df;
                        cand[npk].Snr = (float)(10 * Crt.Log10(smspec[j]) - snrScale);
                        npk++;
                    }
                }
            }

            fmin = (float)(fmin + opt.DialErrorHz);
            fmax = (float)(fmax + opt.DialErrorHz);
            {
                int i = 0;
                for (int j = 0; j < npk; j++)
                    if (cand[j].Freq >= fmin && cand[j].Freq <= fmax) cand[i++] = cand[j];
                npk = i;
            }
            for (int pass = 1; pass <= npk - 1; pass++)
                for (int k = 0; k < npk - pass; k++)
                    if (cand[k].Snr < cand[k + 1].Snr) (cand[k], cand[k + 1]) = (cand[k + 1], cand[k]);

            // stime grossolane di shift, frequenza e drift
            int md = maxdrift;
            Parallel.For(0, npk, j => CoarseSearch(ref cand[j], sps, nffts, md, df, pr3));

            // affinamento con sync_and_demodulate
            int ip = ipass;
            Parallel.For(0, npk, j => Refine(ref cand[j], ip, symfac, minsync1, npoints, pr3));

            int nwat = 0;
            for (int j = 0; j < npk; j++)
            {
                bool idupe = false;
                int k;
                for (k = 0; k < nwat; k++)
                {
                    if (MathF.Abs(cand[j].Freq - cand[k].Freq) < 0.05 && Math.Abs(cand[j].Shift - cand[k].Shift) < 16)
                    {
                        idupe = true;
                        break;
                    }
                }
                if (idupe) { if (cand[j].Sync > cand[k].Sync) cand[k] = cand[j]; }
                else if (cand[j].Sync > minsync2) cand[nwat++] = cand[j];
            }

            int ii = 0, blocksize = 1, bitmetric = 0, nhardmin = 0;
            for (int j = 0; j < nwat; j++)
            {
                Array.Clear(symbols); Array.Clear(callsign); Array.Clear(grid); Array.Clear(callLocPow);
                float f1 = cand[j].Freq;
                int shift1 = cand[j].Shift;
                float drift1 = cand[j].Drift;
                bool notDecoded = true;
                int osdDecode = 0;

                int ib = 1;
                while (ib <= nblocksize && notDecoded)
                {
                    if (ib < 4) { blocksize = ib; bitmetric = 0; }
                    if (ib == 4) { blocksize = 1; bitmetric = 1; }
                    int idt = 0; ii = 0;
                    while (notDecoded && idt <= 128 / iifac)
                    {
                        ii = (idt + 1) / 2;
                        if (idt % 2 == 1) ii = -ii;
                        ii = iifac * ii;
                        int jitteredShift = shift1 + ii;
                        nhardmin = 0;
                        NoncoherentSequenceDetection(idat, qdat, npoints, symbols, f1, jitteredShift, drift1, symfac, blocksize, bitmetric, pr3);
                        float sq = 0.0f;
                        for (int i = 0; i < 162; i++)
                        {
                            float y = (float)(symbols[i] - 128.0);
                            sq += y * y;
                        }
                        float rms = (float)Math.Sqrt(sq / 162.0);
                        if (rms > minrms)
                        {
                            WsprCodec.Deinterleave(symbols);
                            notDecoded = _fano.Decode(out metric, out cycles, out _, decdata, symbols, Nbits, mettab, delta, maxcycles) != 0;
                            if (ndepth >= 0 && notDecoded)
                            {
                                for (int i = 0; i < 162; i++) fsymbs[i] = (float)(symbols[i] - 128.0);
                                _osd.Decode(fsymbs, ref ndepth, cw, out nhardmin, out _);
                                for (int i = 0; i < 162; i++) symbols[i] = (byte)(255 * cw[i]);
                                _fano.Decode(out metric, out cycles, out _, decdata, symbols, Nbits, mettab, delta, maxcycles);
                                for (int i = 0; i < 11; i++) message[i] = (sbyte)decdata[i];
                                if (OsdCheck(message, callsign, grid, ht)) { notDecoded = false; osdDecode = 1; }
                                else if (_osdBreak) break;
                            }
                        }
                        idt++;
                        if (opt.Quick) break;
                    }
                    ib++;
                }

                if (!notDecoded)
                {
                    ndecodesPass++;
                    for (int i = 0; i < 11; i++) message[i] = (sbyte)decdata[i];
                    int noprint = WsprMessage.Unpk(message, ht, callLocPow, callsign);
                    if (subtraction && noprint == 0)
                    {
                        if (WsprMessage.GetChannelSymbols(callLocPow, ht, channelSymbols))
                        {
                            SubtractSignal2(idat, qdat, npoints, f1, shift1, drift1, channelSymbols);
                            if (osdDecode == 0) nhardmin = CountHardErrors(symbols, channelSymbols);
                        }
                        else break;
                    }

                    string cs = CStr.Get(callsign, 0);
                    bool dupe = false;
                    for (int i = 0; i < uniques; i++)
                        if (cs == allcalls[i] && Math.Abs(f1 - allfreqs[i]) < 4.0) dupe = true;
                    if (!dupe && noprint == 0)
                    {
                        allcalls[uniques] = cs;
                        allfreqs[uniques] = f1;
                        uniques++;
                        double freqPrint = dialfreq + (1500 + f1) / 1e6;
                        float dtPrint = (float)(shift1 * Dt - 1.0);
                        decodes.Add(new WsprDecode(date, time, cand[j].Snr, dtPrint, freqPrint, 1500 + f1,
                            CStr.Get(callLocPow, 0), drift1, cand[j].Sync, ipass + 1, blocksize + 3 * bitmetric, ii,
                            osdDecode, nhardmin, cycles, metric));
                    }
                }
            }
        }

        // ordinamento per frequenza crescente (bubble sort come wsprd)
        for (int j = 1; j <= decodes.Count - 1; j++)
            for (int k = 0; k < decodes.Count - j; k++)
                if (decodes[k].FreqMHz > decodes[k + 1].FreqMHz) (decodes[k], decodes[k + 1]) = (decodes[k + 1], decodes[k]);
        return decodes;
    }

    private bool _osdBreak;

    /// <summary>
    /// Controllo dopo l'OSD: il messaggio deve corrispondere a un nominativo (e locatore) gia' nella
    /// tabella. _osdBreak indica i casi in cui wsprd esce dal ciclo del jitter (break).
    /// </summary>
    private bool OsdCheck(sbyte[] message, byte[] callsign, byte[] grid, WsprHashTable ht)
    {
        _osdBreak = false;
        WsprMessage.Unpack50(message, out int n1, out int n2);
        if (!WsprMessage.UnpackCall(n1, callsign)) { _osdBreak = true; return false; }
        callsign[12] = 0;
        if (!WsprMessage.UnpackGrid(n2, grid)) { _osdBreak = true; return false; }
        grid[4] = 0;
        int ntype = (n2 & 127) - 64;
        if (ntype < 0 || ntype > 62) return false;
        int nu = ntype % 10;
        int itype = 1;
        if (!(nu == 0 || nu == 3 || nu == 7))
        {
            int nadd = nu;
            if (nu > 3) nadd = nu - 3;
            if (nu > 7) nadd = nu - 7;
            int n3 = n2 / 128 + 32768 * (nadd - 1);
            if (!WsprMessage.UnpackPfx(n3, callsign)) { _osdBreak = true; return false; }
            itype = 2;
        }
        int len = CStr.Len(callsign, 0);
        if (len == 0) return false;
        int ihash = (int)WsprCodec.NhashRaw(callsign.AsSpan(0, len));
        if (!StrnEq(ht.Calls, ihash * 13, callsign, 13)) return false;
        return itype == 2 || StrnEq(ht.Locs, ihash * 5, grid, 5);
    }

    /// <summary>strncmp(a+off, b, n) == 0.</summary>
    private static bool StrnEq(byte[] a, int off, byte[] b, int n)
    {
        for (int i = 0; i < n; i++)
        {
            if (a[off + i] != b[i]) return false;
            if (b[i] == 0) return true;
        }
        return true;
    }

    // ---------------------------------------------------------------- ricerca grossolana

    private static void CoarseSearch(ref Cand c, float[] sps, int nffts, int maxdrift, float df, byte[] pr3)
    {
        float smax = -1e30f;
        int if0 = (int)(c.Freq / df + 256);
        for (int ifr = if0 - 2; ifr <= if0 + 2; ifr++)
            for (int k0 = -10; k0 < 22; k0++)
                for (int idrift = -maxdrift; idrift <= maxdrift; idrift++)
                {
                    float ss = 0.0f, pow = 0.0f;
                    for (int k = 0; k < 162; k++)
                    {
                        int ifd = (int)(ifr + ((float)k - 81.0) / 81.0 * (float)idrift / (2.0 * df));
                        int kindex = k0 + 2 * k;
                        if (kindex >= 0 && kindex < nffts)
                        {
                            float p0 = sps[(ifd - 3) * nffts + kindex];
                            float p1 = sps[(ifd - 1) * nffts + kindex];
                            float p2 = sps[(ifd + 1) * nffts + kindex];
                            float p3 = sps[(ifd + 3) * nffts + kindex];
                            ss = ss + (2 * pr3[k] - 1) * ((p1 + p3) - (p0 + p2));
                            pow = pow + p0 + p1 + p2 + p3;
                        }
                    }
                    float sync1 = ss / pow;
                    if (sync1 > smax)
                    {
                        smax = sync1;
                        c.Shift = 128 * (k0 + 1);
                        c.Drift = idrift;
                        c.Freq = (ifr - 256) * df;
                        c.Sync = sync1;
                    }
                }
    }

    private void Refine(ref Cand c, int ipass, int symfac, float minsync1, int npoints, byte[] pr3)
    {
        var idat = _idat; var qdat = _qdat;
        float f1 = c.Freq, drift1 = c.Drift, sync1;
        int shift1 = c.Shift;
        int lagmin = shift1 - 128, lagmax = shift1 + 128, lagstep = 64;
        SyncAndDemodulate(idat, qdat, npoints, null, ref f1, 0, 0, 0.0f, ref shift1, lagmin, lagmax, lagstep, drift1, symfac, out sync1, 0, pr3);
        SyncAndDemodulate(idat, qdat, npoints, null, ref f1, -2, 2, 0.25f, ref shift1, lagmin, lagmax, lagstep, drift1, symfac, out sync1, 1, pr3);
        int ifmin = -2, ifmax = 2;
        float fstep = 0.25f;
        if (ipass < 2)
        {
            fstep = 0.0f; ifmin = 0; ifmax = 0;
            float driftp = drift1 + 0.5f, driftm = drift1 - 0.5f;
            SyncAndDemodulate(idat, qdat, npoints, null, ref f1, ifmin, ifmax, fstep, ref shift1, lagmin, lagmax, lagstep, driftp, symfac, out float syncp, 1, pr3);
            SyncAndDemodulate(idat, qdat, npoints, null, ref f1, ifmin, ifmax, fstep, ref shift1, lagmin, lagmax, lagstep, driftm, symfac, out float syncm, 1, pr3);
            if (syncp > sync1) { drift1 = driftp; sync1 = syncp; }
            else if (syncm > sync1) { drift1 = driftm; sync1 = syncm; }
        }
        if (sync1 > minsync1)
        {
            lagmin = shift1 - 32; lagmax = shift1 + 32; lagstep = 16;
            SyncAndDemodulate(idat, qdat, npoints, null, ref f1, ifmin, ifmax, fstep, ref shift1, lagmin, lagmax, lagstep, drift1, symfac, out sync1, 0, pr3);
            SyncAndDemodulate(idat, qdat, npoints, null, ref f1, -2, 2, 0.05f, ref shift1, lagmin, lagmax, lagstep, drift1, symfac, out sync1, 1, pr3);
            c.Freq = f1;
            c.Shift = shift1;
            c.Drift = drift1;
            c.Sync = sync1;
        }
    }

    // ---------------------------------------------------------------- sync_and_demodulate

    /// <summary>
    /// sync_and_demodulate: mode 0 cerca il ritardo, 1 la frequenza, 2 calcola i simboli soft.
    /// </summary>
    internal static void SyncAndDemodulate(float[] id, float[] qd, int np, byte[]? symbols, ref float f1, int ifmin, int ifmax,
        float fstep, ref int shift1, int lagmin, int lagmax, int lagstep, float drift1, int symfac, out float sync, int mode, byte[] pr3)
    {
        Span<float> c0 = stackalloc float[256], s0 = stackalloc float[256], c1 = stackalloc float[256], s1 = stackalloc float[256];
        Span<float> c2 = stackalloc float[256], s2 = stackalloc float[256], c3 = stackalloc float[256], s3 = stackalloc float[256];
        Span<float> fsymb = stackalloc float[162];
        float syncmax = -1e30f, fbest = 0.0f;
        int bestShift = 0;
        if (mode == 0) { ifmin = 0; ifmax = 0; fstep = 0.0f; }
        if (mode == 1) { lagmin = shift1; lagmax = shift1; }
        if (mode == 2) { lagmin = shift1; lagmax = shift1; ifmin = 0; ifmax = 0; }
        float fplast = -10000.0f;
        bool have = false;
        for (int ifreq = ifmin; ifreq <= ifmax; ifreq++)
        {
            float f0 = f1 + ifreq * fstep;
            for (int lag = lagmin; lag <= lagmax; lag += lagstep)
            {
                float ss = 0.0f, totp = 0.0f;
                for (int i = 0; i < 162; i++)
                {
                    float fp = (float)(f0 + (drift1 / 2.0) * ((float)i - 81.0) / 81.0);
                    if (!have || fp != fplast)
                    {
                        Tones(fp, c0, s0, c1, s1, c2, s2, c3, s3, 256);
                        fplast = fp; have = true;
                    }
                    float i0 = 0, q0 = 0, i1 = 0, q1 = 0, i2 = 0, q2 = 0, i3 = 0, q3 = 0;
                    int kbase = lag + i * 256;
                    int jlo = Math.Max(0, 1 - kbase), jhi = Math.Min(256, np - kbase);
                    for (int j = jlo; j < jhi; j++)
                    {
                        float x = id[kbase + j], y = qd[kbase + j];
                        i0 = i0 + x * c0[j] + y * s0[j];
                        q0 = q0 - x * s0[j] + y * c0[j];
                        i1 = i1 + x * c1[j] + y * s1[j];
                        q1 = q1 - x * s1[j] + y * c1[j];
                        i2 = i2 + x * c2[j] + y * s2[j];
                        q2 = q2 - x * s2[j] + y * c2[j];
                        i3 = i3 + x * c3[j] + y * s3[j];
                        q3 = q3 - x * s3[j] + y * c3[j];
                    }
                    float p0 = MathF.Sqrt(i0 * i0 + q0 * q0);
                    float p1 = MathF.Sqrt(i1 * i1 + q1 * q1);
                    float p2 = MathF.Sqrt(i2 * i2 + q2 * q2);
                    float p3 = MathF.Sqrt(i3 * i3 + q3 * q3);
                    totp = totp + p0 + p1 + p2 + p3;
                    float cmet = (p1 + p3) - (p0 + p2);
                    ss = pr3[i] == 1 ? ss + cmet : ss - cmet;
                    if (mode == 2) fsymb[i] = pr3[i] == 1 ? p3 - p1 : p2 - p0;
                }
                ss = ss / totp;
                if (ss > syncmax) { syncmax = ss; bestShift = lag; fbest = f0; }
            }
        }
        if (mode <= 1)
        {
            sync = syncmax;
            shift1 = bestShift;
            f1 = fbest;
            return;
        }
        sync = syncmax;
        Normalize(fsymb, symfac, symbols!);
    }

    /// <summary>Normalizzazione dei simboli soft (fsum, f2sum in doppia precisione come in C).</summary>
    private static void Normalize(Span<float> fsymb, int symfac, byte[] symbols)
    {
        float fsum = 0.0f, f2sum = 0.0f;
        for (int i = 0; i < 162; i++)
        {
            fsum = (float)(fsum + fsymb[i] / 162.0);
            f2sum = (float)(f2sum + fsymb[i] * fsymb[i] / 162.0);
        }
        float fac = (float)Math.Sqrt(f2sum - fsum * fsum);
        for (int i = 0; i < 162; i++)
        {
            float v = symfac * fsymb[i] / fac;
            if (v > 127) v = 127.0f;
            if (v < -128) v = -128.0f;
            symbols[i] = (byte)(int)(v + 128);
        }
    }

    /// <summary>Fasori dei 4 toni per la frequenza fp (ricorrenza in float, come wsprd).</summary>
    private static void Tones(float fp, Span<float> c0, Span<float> s0, Span<float> c1, Span<float> s1,
        Span<float> c2, Span<float> s2, Span<float> c3, Span<float> s3, int n)
    {
        float dphi0 = TwoPiDt * (fp - Df15);
        float cdphi0 = (float)Crt.Cos(dphi0), sdphi0 = (float)Crt.Sin(dphi0);
        float dphi1 = TwoPiDt * (fp - Df05);
        float cdphi1 = (float)Crt.Cos(dphi1), sdphi1 = (float)Crt.Sin(dphi1);
        float dphi2 = TwoPiDt * (fp + Df05);
        float cdphi2 = (float)Crt.Cos(dphi2), sdphi2 = (float)Crt.Sin(dphi2);
        float dphi3 = TwoPiDt * (fp + Df15);
        float cdphi3 = (float)Crt.Cos(dphi3), sdphi3 = (float)Crt.Sin(dphi3);
        c0[0] = 1; s0[0] = 0; c1[0] = 1; s1[0] = 0; c2[0] = 1; s2[0] = 0; c3[0] = 1; s3[0] = 0;
        for (int j = 1; j < n; j++)
        {
            c0[j] = c0[j - 1] * cdphi0 - s0[j - 1] * sdphi0;
            s0[j] = c0[j - 1] * sdphi0 + s0[j - 1] * cdphi0;
            c1[j] = c1[j - 1] * cdphi1 - s1[j - 1] * sdphi1;
            s1[j] = c1[j - 1] * sdphi1 + s1[j - 1] * cdphi1;
            c2[j] = c2[j - 1] * cdphi2 - s2[j - 1] * sdphi2;
            s2[j] = c2[j - 1] * sdphi2 + s2[j - 1] * cdphi2;
            c3[j] = c3[j - 1] * cdphi3 - s3[j - 1] * sdphi3;
            s3[j] = c3[j - 1] * sdphi3 + s3[j - 1] * cdphi3;
        }
    }

    // ---------------------------------------------------------------- noncoherent_sequence_detection

    internal static void NoncoherentSequenceDetection(float[] id, float[] qd, int np, byte[] symbols, float f1, int shift1,
        float drift1, int symfac, int nblock, int bitbybit, byte[] pr3)
    {
        Span<float> c0 = stackalloc float[257], s0 = stackalloc float[257], c1 = stackalloc float[257], s1 = stackalloc float[257];
        Span<float> c2 = stackalloc float[257], s2 = stackalloc float[257], c3 = stackalloc float[257], s3 = stackalloc float[257];
        Span<float> isv = stackalloc float[4 * 162], qsv = stackalloc float[4 * 162], cf = stackalloc float[4 * 162], sf = stackalloc float[4 * 162];
        Span<float> p = stackalloc float[512], fsymb = stackalloc float[162];
        int lag = shift1, nseq = 1 << nblock;
        float fplast = -10000.0f;
        for (int i = 0; i < 162; i++)
        {
            float fp = (float)(f1 + (drift1 / 2.0) * ((float)i - 81.0) / 81.0);
            if (i == 0 || fp != fplast)
            {
                Tones(fp, c0, s0, c1, s1, c2, s2, c3, s3, 257);
                fplast = fp;
            }
            cf[i] = c0[256]; sf[i] = s0[256];
            cf[162 + i] = c1[256]; sf[162 + i] = s1[256];
            cf[324 + i] = c2[256]; sf[324 + i] = s2[256];
            cf[486 + i] = c3[256]; sf[486 + i] = s3[256];
            float i0 = 0, q0 = 0, i1 = 0, q1 = 0, i2 = 0, q2 = 0, i3 = 0, q3 = 0;
            int kbase = lag + i * 256;
            int jlo = Math.Max(0, 1 - kbase), jhi = Math.Min(256, np - kbase);
            for (int j = jlo; j < jhi; j++)
            {
                float x = id[kbase + j], y = qd[kbase + j];
                i0 = i0 + x * c0[j] + y * s0[j];
                q0 = q0 - x * s0[j] + y * c0[j];
                i1 = i1 + x * c1[j] + y * s1[j];
                q1 = q1 - x * s1[j] + y * c1[j];
                i2 = i2 + x * c2[j] + y * s2[j];
                q2 = q2 - x * s2[j] + y * c2[j];
                i3 = i3 + x * c3[j] + y * s3[j];
                q3 = q3 - x * s3[j] + y * c3[j];
            }
            isv[i] = i0; qsv[i] = q0; isv[162 + i] = i1; qsv[162 + i] = q1;
            isv[324 + i] = i2; qsv[324 + i] = q2; isv[486 + i] = i3; qsv[486 + i] = q3;
        }

        for (int i = 0; i < 162; i += nblock)
        {
            for (int j = 0; j < nseq; j++)
            {
                float xi = 0.0f, xq = 0.0f, cm = 1, sm = 0;
                for (int ib = 0; ib < nblock; ib++)
                {
                    int b = (j & (1 << (nblock - 1 - ib))) >> (nblock - 1 - ib);
                    int t = (pr3[i + ib] + 2 * b) * 162 + i + ib;
                    xi = xi + isv[t] * cm + qsv[t] * sm;
                    xq = xq + qsv[t] * cm - isv[t] * sm;
                    float cmp = cf[t] * cm - sf[t] * sm;
                    float smp = sf[t] * cm + cf[t] * sm;
                    cm = cmp; sm = smp;
                }
                p[j] = MathF.Sqrt(xi * xi + xq * xq);
            }
            for (int ib = 0; ib < nblock; ib++)
            {
                int imask = 1 << (nblock - 1 - ib);
                float xm1 = 0.0f, xm0 = 0.0f;
                for (int j = 0; j < nseq; j++)
                {
                    if ((j & imask) != 0) { if (p[j] > xm1) xm1 = p[j]; }
                    if ((j & imask) == 0) { if (p[j] > xm0) xm0 = p[j]; }
                }
                fsymb[i + ib] = xm1 - xm0;
                if (bitbybit == 1) fsymb[i + ib] = fsymb[i + ib] / (xm1 > xm0 ? xm1 : xm0);
            }
        }
        Normalize(fsymb, symfac, symbols);
    }

    // ---------------------------------------------------------------- subtract_signal2

    internal static void SubtractSignal2(float[] id, float[] qd, int np, float f0, int shift0, float drift0, byte[] channelSymbols)
    {
        const int nsym = 162, nspersym = 256, nfilt = 360, nsig = nsym * nspersym, nc2 = 45000;
        float dt = (float)(1.0 / 375.0), df = (float)(375.0 / 256.0);
        float pi = (float)(4.0 * Math.Atan(1.0));
        float phi = 0;
        var refi = new float[nc2]; var refq = new float[nc2];
        var ci = new float[nc2]; var cq = new float[nc2];
        var cfi = new float[nc2]; var cfq = new float[nc2];
        float twopidt = (float)(2.0 * pi * dt);

        for (int i = 0; i < nsym; i++)
        {
            float cs = channelSymbols[i];
            float dphi = (float)(twopidt *
                (f0 + (drift0 / 2.0) * ((float)i - (float)nsym / 2.0) / ((float)nsym / 2.0) + (cs - 1.5) * df));
            for (int j = 0; j < nspersym; j++)
            {
                int ii = nspersym * i + j;
                refi[ii] = (float)Crt.Cos(phi);
                refq[ii] = (float)Crt.Sin(phi);
                phi = phi + dphi;
            }
        }

        var w = new float[nfilt];
        var partialsum = new float[nfilt];
        float norm = 0;
        for (int i = 0; i < nfilt; i++)
        {
            w[i] = (float)Crt.Sin(pi * (float)i / (float)(nfilt - 1));
            norm = norm + w[i];
        }
        for (int i = 0; i < nfilt; i++) w[i] = w[i] / norm;
        for (int i = 1; i < nfilt; i++) partialsum[i] = partialsum[i - 1] + w[i];

        for (int i = 0; i < nsig; i++)
        {
            int k = shift0 + i;
            if (k > 0 && k < np)
            {
                ci[i + nfilt] = id[k] * refi[i] + qd[k] * refq[i];
                cq[i + nfilt] = qd[k] * refi[i] - id[k] * refq[i];
            }
        }

        Lpf(ci, cfi, w, nfilt);
        Lpf(cq, cfq, w, nfilt);

        for (int i = 0; i < nsig; i++)
        {
            if (i < nfilt / 2) norm = partialsum[nfilt / 2 + i];
            else if (i > nsig - 1 - nfilt / 2) norm = partialsum[nfilt / 2 + nsig - 1 - i];
            else norm = 1.0f;
            int k = shift0 + i;
            int j = i + nfilt;
            if (k > 0 && k < np)
            {
                id[k] = id[k] - (cfi[j] * refi[i] - cfq[j] * refq[i]) / norm;
                qd[k] = qd[k] - (cfi[j] * refq[i] + cfq[j] * refi[i]) / norm;
            }
        }
    }

    /// <summary>Filtro passa-basso di subtract_signal2: per ogni i la somma su j e' sequenziale (vettori su i).</summary>
    private static void Lpf(float[] x, float[] y, float[] w, int nfilt)
    {
        int lo = nfilt / 2, hi = 45000 - nfilt / 2;
        int vl = System.Numerics.Vector<float>.Count;
        int i = lo;
        for (; i + vl <= hi; i += vl)
        {
            var acc = System.Numerics.Vector<float>.Zero;
            for (int j = 0; j < nfilt; j++)
                acc = acc + new System.Numerics.Vector<float>(w[j]) * new System.Numerics.Vector<float>(x, i - nfilt / 2 + j);
            acc.CopyTo(y, i);
        }
        for (; i < hi; i++)
        {
            float s = 0.0f;
            for (int j = 0; j < nfilt; j++) s = s + w[j] * x[i - nfilt / 2 + j];
            y[i] = s;
        }
    }

    internal static int CountHardErrors(byte[] symbols, byte[] channelSymbols)
    {
        Span<byte> cw = stackalloc byte[162];
        for (int i = 0; i < 162; i++) cw[i] = (byte)(channelSymbols[i] >= 2 ? 1 : 0);
        WsprCodec.Deinterleave(cw);
        int nerrors = 0;
        for (int i = 0; i < 162; i++)
        {
            int isb = symbols[i] > 127 ? 1 : 0;
            nerrors += isb == cw[i] ? 0 : 1;
        }
        return nerrors;
    }
}
