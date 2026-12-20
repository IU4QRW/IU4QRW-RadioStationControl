using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Parametri di <see cref="Ft8b.Decode"/> (gli argomenti di ft8b.f90 che non cambiano per candidato).</summary>
public sealed record Ft8bOptions
{
    /// <summary>nQSOProgress (0..5): stato del QSO, sceglie le ipotesi AP.</summary>
    public int QsoProgress { get; init; }
    /// <summary>nfqso: frequenza RX (Hz).</summary>
    public int RxFrequencyHz { get; init; } = 1500;
    /// <summary>nftx: frequenza TX (Hz).</summary>
    public int TxFrequencyHz { get; init; } = 1500;
    /// <summary>ndepth (1..3).</summary>
    public int Depth { get; init; } = 3;
    /// <summary>nzhsym: 41, 47 o 50 (le decodifiche anticipate non usano AP).</summary>
    public int Nzhsym { get; init; } = 50;
    public bool ApOn { get; init; }
    public bool ApCqOnly { get; init; }
    /// <summary>napwid: larghezza (Hz) attorno a RX/TX in cui usare le AP di tipo 3..6.</summary>
    public int ApWidth { get; init; } = 75;
    public bool Nagain { get; init; }
    /// <summary>ncontest (0 = nessuno, 1 NA VHF, 2 EU VHF, 3 Field Day, 4 RTTY, 5 WW Digi, 6 Fox, 7 Hound, 8 ARRL Digi).</summary>
    public int Contest { get; init; }
    /// <summary>imetric (1 o 2).</summary>
    public int Metric { get; init; } = 1;
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
}

/// <summary>Esito di <see cref="Ft8b.Decode"/>.</summary>
public sealed class Ft8bResult
{
    /// <summary>nbadcrc: 0 = decodifica valida.</summary>
    public int BadCrc { get; internal set; } = 1;
    public string Message { get; internal set; } = "";
    public float Snr { get; internal set; }
    /// <summary>iaptype dell'ultimo passo (0 = nessuna AP).</summary>
    public int ApType { get; internal set; }
    /// <summary>Indice del passo di decodifica (1..13).</summary>
    public int Pass { get; internal set; }
    public int HardErrors { get; internal set; } = -1;
    public float Dmin { get; internal set; }
    /// <summary>nsync (0..21), -1 se non calcolato.</summary>
    public int HardSync { get; internal set; } = -1;
    /// <summary>79 toni del messaggio decodificato (per la sottrazione).</summary>
    public int[] Tones { get; } = new int[Ft8Tones.NN];
    public bool Success => BadCrc == 0;
    /// <summary>
    /// Messaggio valido raggiunto (nbadcrc=0 prima del controllo finale sull'SNR): in ft8b.f90 e'
    /// il punto in cui il segnale viene sottratto, anche se poi la decodifica viene scartata.
    /// </summary>
    public bool ReachedValid { get; internal set; }
}

/// <summary>
/// Demodulazione e decodifica di un candidato FT8: port fedele di lib/ft8/ft8b.f90
/// (WSJT-X 3.0.2) con ft8_downsample, sync8d, metriche a 1/2/3 simboli, normalizzazione,
/// passi AP, decode174_91, controlli sul messaggio e stima dell'SNR.
/// <para>
/// Differenza di struttura: la sottrazione del segnale (lsubtract) non e' fatta qui ma dal
/// chiamante con <see cref="Ft8bResult.Tones"/>; nel Fortran avviene subito prima del calcolo
/// dell'SNR, che non usa dd0, quindi l'esito e' lo stesso. twkfreq1 e' omesso perche' il suo
/// risultato viene sovrascritto dalla seconda chiamata a ft8_downsample.
/// </para>
/// Non thread-safe: un'istanza per thread.
/// </summary>
public sealed class Ft8b : IDisposable
{
    private const int NN = Ft8Tones.NN, NP2 = 2812, NDOWN = 60;

    private static readonly int[] Mcq = Pm1([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0]);
    private static readonly int[] Mcqru = Pm1([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0]);
    private static readonly int[] Mcqfd = Pm1([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 1, 0]);
    private static readonly int[] Mcqtest = Pm1([0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 0, 1, 0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 0]);
    private static readonly int[] Mcqww = Pm1([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 1, 1, 0]);
    private static readonly int[] Mrrr = Pm1([0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 1]);
    private static readonly int[] M73 = Pm1([0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1]);
    private static readonly int[] Mrr73 = Pm1([0, 1, 1, 1, 1, 1, 1, 0, 0, 1, 1, 1, 0, 1, 0, 1, 0, 0, 1]);
    private static readonly int[] NapPasses = [2, 2, 2, 4, 4, 3];
    private static readonly int[,] NapTypes = { { 1, 2, 0, 0 }, { 2, 3, 0, 0 }, { 2, 3, 0, 0 }, { 3, 4, 5, 6 }, { 3, 4, 5, 6 }, { 3, 1, 2, 0 } };

    private static int[] Pm1(int[] a) => a.Select(v => 2 * v - 1).ToArray();

    // csync(0:6,1:32) di sync8d: forme d'onda dei toni Costas
    private static readonly float[] CsyncRe = new float[7 * 32], CsyncIm = new float[7 * 32];

    static Ft8b()
    {
        float twopi = 8.0f * MathF.Atan(1.0f);
        for (int i = 0; i <= 6; i++)
        {
            float phi = 0.0f;
            float dphi = twopi * Ft8Tones.Icos7[i] / 32.0f;
            for (int j = 0; j < 32; j++)
            {
                CsyncRe[i * 32 + j] = MathF.Cos(phi);
                CsyncIm[i * 32 + j] = MathF.Sin(phi);
                phi = (phi + dphi) % twopi;
            }
        }
    }

    private readonly Ft8Downsampler _ds = new();
    private readonly FftwC2C _fft32 = new(32, -1);
    private readonly Ldpc174_91Decoder _ldpc = new();
    private readonly MessagePacker77 _packer;

    /// <summary>FFT lunga condivisa (vedi <see cref="Ft8Downsampler.Source"/>); null = propria.</summary>
    internal Ft8Downsampler? SharedSpectrum { get => _ds.Source; set => _ds.Source = value; }

    /// <summary>Se non null, registra ogni chiamata a unpack77 (c77, testo, esito) nell'ordine.</summary>
    internal List<(string C77, string Msg, bool Ok)>? UnpackLog { get; set; }

    private readonly float[] _csRe = new float[8 * (NN + 1)], _csIm = new float[8 * (NN + 1)];   // cs(t,k) -> [k*8+t]
    private readonly float[] _s8 = new float[8 * (NN + 1)];                                       // s8(t,k) -> [k*8+t]
    private readonly float[] _s2 = new float[512];
    private readonly float[] _bmeta = new float[175], _bmetb = new float[175], _bmetc = new float[175], _bmetd = new float[175], _bmete = new float[175];
    private readonly float[] _llrz = new float[174];
    private readonly byte[] _apmask = new byte[174], _m91 = new byte[91], _cw = new byte[174];
    private readonly float[] _ctwkRe = new float[32], _ctwkIm = new float[32];
    private readonly float[] _cd0 = new float[2 * 3200];

    /// <param name="packer">Stato di packjt77 (tabelle hash, MyCall/DxCall) condiviso con il resto del decoder.</param>
    public Ft8b(MessagePacker77 packer) => _packer = packer;

    /// <summary>
    /// ft8apset: simboli AP (±1, 99 = non disponibile) per MyCall/HisCall. Aggiorna le tabelle hash.
    /// </summary>
    public static void ComputeApSymbols(MessagePacker77 packer, string mycall12, string hiscall12, int ncontest,
        Span<int> apsym, Span<int> aph10)
    {
        apsym[..58].Clear(); apsym[0] = 99; apsym[29] = 99;
        aph10[..10].Clear(); aph10[0] = 99;
        mycall12 = F.Fix(mycall12, 12);
        if (F.LenTrim(mycall12) < 3) return;

        bool nohiscall = false;
        string hiscall = F.Fix(hiscall12, 12);
        if (F.LenTrim(hiscall) < 3)
        {
            hiscall = F.Fix("KA1ABC", 12);
            nohiscall = true;
        }
        else
        {
            int n10 = 0, n12 = 0, n22 = 0;
            packer.SaveHashCall(F.Fix(hiscall, 13), ref n10, ref n12, ref n22);
            int v = n10 & 0x3FF;
            for (int b = 0; b < 10; b++) aph10[b] = 2 * ((v >> (9 - b)) & 1) - 1;
        }

        string msg = F.Trim(mycall12) + " " + F.Trim(hiscall) + " RRR";
        if (!Ft8Tones.IsStandardCall(mycall12)) msg = "<" + F.Trim(mycall12) + "> " + F.Trim(hiscall) + " RRR";
        msg = F.Fix(msg, 37);
        int i3 = 0, n3 = 0;
        string c77 = packer.Pack77(msg, ref i3, ref n3);
        string msgchk = F.Fix(packer.Unpack77(c77, 1, out bool ok), 37);
        if (ncontest == 7 && (i3 != 1 || !ok)) return;
        if (ncontest <= 5 && (i3 != 1 || msg != msgchk || !ok)) return;

        for (int i = 0; i < 58; i++)
        {
            char ch = c77[i];
            if (ch != '0' && ch != '1')
            {
                apsym[..58].Clear(); apsym[0] = 99; apsym[29] = 99;
                return;
            }
            apsym[i] = 2 * (ch - '0') - 1;
        }
        if (nohiscall)
        {
            apsym[29] = 99;
            aph10[0] = 99;
        }
    }

    /// <summary>
    /// ft8b su un candidato.
    /// </summary>
    /// <param name="dd0">180000 campioni (non modificati: la sottrazione la fa il chiamante).</param>
    /// <param name="newdat">true se dd0 e' cambiato dall'ultima chiamata (ricalcola la FFT lunga); torna false.</param>
    /// <param name="f1">Frequenza del candidato (Hz), aggiornata con la stima fine.</param>
    /// <param name="xdt">DT del candidato (s), aggiornato.</param>
    /// <param name="xbase">10^(0.1*(sbase(nint(f1/3.125))-40)).</param>
    /// <param name="apsym">58 simboli AP da <see cref="ComputeApSymbols"/>.</param>
    /// <param name="aph10">10 bit dell'hash del corrispondente (Hound).</param>
    public Ft8bResult Decode(ReadOnlySpan<float> dd0, ref bool newdat, Ft8bOptions o, ref float f1, ref float xdt,
        float xbase, ReadOnlySpan<int> apsym, ReadOnlySpan<int> aph10)
    {
        var r = new Ft8bResult();
        _packer.DxCall = F.Fix(o.HisCall, 12);
        _packer.MyCall = F.Fix(o.MyCall, 12);

        float fs2 = 12000.0f / NDOWN;
        float dt2 = 1.0f / fs2;
        float twopi = 8.0f * MathF.Atan(1.0f);
        float delfbest = 0f;
        int ibest = 0;

        _ds.Downsample(dd0, ref newdat, f1);
        var cd0 = _cd0;
        _ds.Output.CopyTo(cd0);

        int i0 = F.NInt((xdt + 0.5f) * fs2);
        float smax = 0.0f;
        for (int idt = i0 - 10; idt <= i0 + 10; idt++)
        {
            float sync = Sync8d(cd0, idt, null, null);
            if (sync > smax) { smax = sync; ibest = idt; }
        }

        smax = 0.0f;
        for (int ifr = -5; ifr <= 5; ifr++)
        {
            float delf = ifr * 0.5f;
            float dphi = twopi * delf * dt2;
            float phi = 0.0f;
            for (int i = 0; i < 32; i++)
            {
                _ctwkRe[i] = MathF.Cos(phi);
                _ctwkIm[i] = MathF.Sin(phi);
                phi = (phi + dphi) % twopi;
            }
            float sync = Sync8d(cd0, ibest, _ctwkRe, _ctwkIm);
            if (sync > smax) { smax = sync; delfbest = delf; }
        }
        f1 = f1 + delfbest;

        bool no = false;
        _ds.Downsample(dd0, ref no, f1);
        _ds.Output.CopyTo(cd0);

        Span<float> ss = stackalloc float[9];
        for (int idt = -4; idt <= 4; idt++) ss[idt + 4] = Sync8d(cd0, ibest + idt, null, null);
        int iloc = MaxLoc(ss);   // 1-based
        ibest = iloc - 5 + ibest;
        xdt = (ibest - 1) * dt2;

        // Spettri dei 79 simboli
        var csRe = _csRe; var csIm = _csIm; var s8 = _s8;
        var cs32 = _fft32.Data;
        for (int k = 1; k <= NN; k++)
        {
            int i1 = ibest + (k - 1) * 32;
            cs32.Clear();
            if (i1 >= 0 && i1 + 31 <= NP2 - 1) cd0.AsSpan(2 * i1, 64).CopyTo(cs32);
            _fft32.Execute();
            for (int t = 0; t < 8; t++)
            {
                float re = cs32[2 * t], im = cs32[2 * t + 1];
                csRe[k * 8 + t] = re / 1e3f;
                csIm[k * 8 + t] = im / 1e3f;
                s8[k * 8 + t] = Crt.CAbs(re, im);
            }
        }

        // Controllo della sincronizzazione (somma hard, massimo 21)
        int is1 = 0, is2 = 0, is3 = 0;
        for (int k = 1; k <= 7; k++)
        {
            if (Ft8Tones.Icos7[k - 1] == MaxLoc8(s8, k) - 1) is1++;
            if (Ft8Tones.Icos7[k - 1] == MaxLoc8(s8, k + 36) - 1) is2++;
            if (Ft8Tones.Icos7[k - 1] == MaxLoc8(s8, k + 72) - 1) is3++;
        }
        int nsync = is1 + is2 + is3;
        r.HardSync = nsync;
        int syncmin = 6;
        if (o.Metric == 2) syncmin = 7;
        if (o.Depth <= 2) syncmin = 8;
        if (nsync <= syncmin) { r.BadCrc = 1; return r; }

        // Metriche dei bit con 1, 2 e 3 simboli
        var s2 = _s2; var gm = Ft8Tones.GrayMap;
        var bmeta = _bmeta; var bmetb = _bmetb; var bmetc = _bmetc; var bmetd = _bmetd; var bmete = _bmete;
        for (int nsym = 1; nsym <= 3; nsym++)
        {
            int nt = 1 << (3 * nsym);
            for (int ihalf = 1; ihalf <= 2; ihalf++)
            {
                for (int k = 1; k <= 29; k += nsym)
                {
                    int ks = ihalf == 1 ? k + 7 : k + 43;
                    for (int i = 0; i < nt; i++)
                    {
                        int i1 = i / 64, i2 = (i & 63) / 8, i3 = i & 7;
                        if (nsym == 1)
                            s2[i] = Crt.CAbs(csRe[ks * 8 + gm[i3]], csIm[ks * 8 + gm[i3]]);
                        else if (nsym == 2)
                            s2[i] = Crt.CAbs(csRe[ks * 8 + gm[i2]] + csRe[(ks + 1) * 8 + gm[i3]],
                                             csIm[ks * 8 + gm[i2]] + csIm[(ks + 1) * 8 + gm[i3]]);
                        else
                            s2[i] = Crt.CAbs(csRe[ks * 8 + gm[i1]] + csRe[(ks + 1) * 8 + gm[i2]] + csRe[(ks + 2) * 8 + gm[i3]],
                                             csIm[ks * 8 + gm[i1]] + csIm[(ks + 1) * 8 + gm[i2]] + csIm[(ks + 2) * 8 + gm[i3]]);
                    }
                    if (o.Metric == 2) for (int i = 0; i < nt; i++) s2[i] = s2[i] * s2[i];
                    int i32 = 1 + (k - 1) * 3 + (ihalf - 1) * 87;
                    int ibmax = nsym == 1 ? 2 : nsym == 2 ? 5 : 8;
                    for (int ib = 0; ib <= ibmax; ib++)
                    {
                        int bit = 1 << (ibmax - ib);
                        float a1 = MaskedMax(s2, nt, bit, true), a0 = MaskedMax(s2, nt, bit, false);
                        float bm = a1 - a0;
                        if (i32 + ib > 174) continue;
                        if (nsym == 1)
                        {
                            bmeta[i32 + ib] = bm;
                            float den = FMax(a1, a0);
                            bmetd[i32 + ib] = den > 0.0f ? bm / den : 0.0f;
                        }
                        else if (nsym == 2) bmetb[i32 + ib] = bm;
                        else bmetc[i32 + ib] = bm;
                    }
                }
            }
        }
        Span<float> temp = stackalloc float[3];
        for (int i = 1; i <= 174; i++)
        {
            temp[0] = bmeta[i]; temp[1] = bmetb[i]; temp[2] = bmetc[i];
            int ip = 1; float best = MathF.Abs(temp[0]);
            for (int q = 1; q < 3; q++) if (MathF.Abs(temp[q]) > best) { best = MathF.Abs(temp[q]); ip = q + 1; }
            bmete[i] = temp[ip - 1];
        }
        NormalizeBmet(bmeta); NormalizeBmet(bmetb); NormalizeBmet(bmetc); NormalizeBmet(bmetd); NormalizeBmet(bmete);
        const float scalefac = 2.83f;
        for (int i = 1; i <= 174; i++)
        {
            bmeta[i] = scalefac * bmeta[i]; bmetb[i] = scalefac * bmetb[i]; bmetc[i] = scalefac * bmetc[i];
            bmetd[i] = scalefac * bmetd[i]; bmete[i] = scalefac * bmete[i];
        }
        float[] llra = bmeta, llrb = bmetb, llrc = bmetc, llrd = bmetd, llre = bmete;   // 1-based

        int npasses;
        if (o.ApOn || o.Contest == 7) npasses = !o.ApCqOnly ? 5 + 2 * NapPasses[o.QsoProgress] : 7;
        else npasses = 5;
        if (o.Nzhsym < 50) npasses = 5;

        var llrz = _llrz; var apmask = _apmask;
        int ncontest = o.Contest;
        int iaptype = 0;
        for (int ipass = 1; ipass <= npasses; ipass++)
        {
            float[] src = ipass switch { 2 => llrb, 3 => llrc, 4 => llrd, 5 => llre, _ => llra };
            if (ipass > 5) src = (ipass - 5) % 2 == 0 ? llrc : llra;
            Array.Copy(src, 1, llrz, 0, 174);
            r.Pass = ipass;
            if (ipass <= 5)
            {
                Array.Clear(apmask);
                iaptype = 0;
            }
            if (ipass > 5)
            {
                float amax = float.MinValue; bool any = false;
                for (int i = 0; i < 174; i++) { float v = MathF.Abs(llrz[i]); if (!any || v > amax) { amax = v; any = true; } }
                float apmag = amax * 1.1f;
                iaptype = !o.ApCqOnly ? NapTypes[o.QsoProgress, (ipass - 4) / 2 - 1] : 1;
                r.ApType = iaptype;

                if (ncontest <= 5 && iaptype >= 3 && (MathF.Abs(f1 - o.RxFrequencyHz) > o.ApWidth && MathF.Abs(f1 - o.TxFrequencyHz) > o.ApWidth)) continue;
                if (ncontest == 6) continue;
                if (ncontest == 7 && f1 > 950.0f) continue;
                if (iaptype >= 2 && apsym[0] > 1) continue;
                if (ncontest == 7 && iaptype >= 2 && aph10[0] > 1) continue;
                if (iaptype >= 3 && apsym[29] > 1) continue;

                // Helper 1-based come nel Fortran: llrz(a:b) e apmask(a:b)
                void Mask(int a, int b) { for (int i = a; i <= b; i++) apmask[i - 1] = 1; }
                void Set(int a, int b, ReadOnlySpan<int> v, int v0) { for (int i = a; i <= b; i++) llrz[i - 1] = apmag * v[v0 + i - a]; }
                void SetC(int a, int b, int s) { for (int i = a; i <= b; i++) llrz[i - 1] = apmag * s; }

                if (iaptype == 1)
                {
                    Array.Clear(apmask);
                    Mask(1, 29);
                    int[]? m = ncontest switch { 0 => Mcq, 1 => Mcqtest, 2 => Mcqtest, 3 => Mcqfd, 4 => Mcqru, 5 => Mcqww, 7 => Mcq, 8 => Mcqtest, _ => null };
                    if (m != null) Set(1, 29, m, 0);
                    Mask(75, 77);
                    SetC(75, 76, -1);
                    SetC(77, 77, +1);
                }
                if (iaptype == 2)
                {
                    Array.Clear(apmask);
                    if (ncontest == 0 || ncontest == 1 || ncontest == 5 || ncontest == 8)
                    {
                        Mask(1, 29); Set(1, 29, apsym, 0);
                        Mask(75, 77); SetC(75, 76, -1); SetC(77, 77, +1);
                    }
                    else if (ncontest == 2)
                    {
                        Mask(1, 28); Set(1, 28, apsym, 0);
                        Mask(72, 74); SetC(72, 72, -1); SetC(73, 73, +1); SetC(74, 74, -1);
                        Mask(75, 77); SetC(75, 77, -1);
                    }
                    else if (ncontest == 3)
                    {
                        Mask(1, 28); Set(1, 28, apsym, 0);
                        Mask(75, 77); SetC(75, 77, -1);
                    }
                    else if (ncontest == 4)
                    {
                        Mask(2, 29); Set(2, 29, apsym, 0);
                        Mask(75, 77); SetC(75, 75, -1); SetC(76, 77, +1);
                    }
                    else if (ncontest == 7)
                    {
                        Mask(29, 56); Set(29, 56, apsym, 0);
                        Mask(57, 66); Set(57, 66, aph10, 0);
                        Mask(72, 77); SetC(72, 73, -1); SetC(74, 74, +1); SetC(75, 77, -1);
                    }
                }
                if (iaptype == 3)
                {
                    Array.Clear(apmask);
                    if (ncontest == 0 || ncontest == 1 || ncontest == 2 || ncontest == 5 || ncontest == 7 || ncontest == 8)
                    {
                        Mask(1, 58); Set(1, 58, apsym, 0);
                        Mask(75, 77); SetC(75, 76, -1); SetC(77, 77, +1);
                    }
                    else if (ncontest == 3)
                    {
                        Mask(1, 56); Set(1, 28, apsym, 0); Set(29, 56, apsym, 29);
                        Mask(72, 74); Mask(75, 77); SetC(75, 77, -1);
                    }
                    else if (ncontest == 4)
                    {
                        Mask(2, 57); Set(2, 29, apsym, 0); Set(30, 57, apsym, 29);
                        Mask(75, 77); SetC(75, 75, -1); SetC(76, 77, +1);
                    }
                }
                if (iaptype == 5 && ncontest == 7) continue;
                if (iaptype == 4 || iaptype == 5 || iaptype == 6)
                {
                    Array.Clear(apmask);
                    if (ncontest <= 5 || (ncontest == 7 && iaptype == 6) || ncontest == 8)
                    {
                        Mask(1, 77);
                        Set(1, 58, apsym, 0);
                        if (iaptype == 4) Set(59, 77, Mrrr, 0);
                        if (iaptype == 5) Set(59, 77, M73, 0);
                        if (iaptype == 6) Set(59, 77, Mrr73, 0);
                    }
                    else if (ncontest == 7 && iaptype == 4)
                    {
                        Mask(1, 28); Set(1, 28, apsym, 0);
                        Mask(57, 66); Set(57, 66, aph10, 0);
                        Mask(72, 77); SetC(72, 73, -1); SetC(74, 74, 1); SetC(75, 77, -1);
                    }
                }
            }
            else r.ApType = 0;

            Array.Clear(_cw);
            int maxosd = 2;
            const int norder = 2;
            if (o.Depth == 1) maxosd = -1;
            var res = _ldpc.Decode(llrz, 91, maxosd, norder, apmask, _m91, _cw);
            int nharderrors = res.HardErrors;
            r.HardErrors = nharderrors;
            r.Dmin = res.Dmin;
            r.Message = "";
            r.BadCrc = 1;
            if (nharderrors < 0 || nharderrors > 36) continue;
            bool allZero = true;
            for (int i = 0; i < 174; i++) if (_cw[i] != 0) { allZero = false; break; }
            if (allZero) continue;
            var m77 = _m91.AsSpan(0, 77);
            int n3 = (m77[71] << 2) | (m77[72] << 1) | m77[73];
            int i3 = (m77[74] << 2) | (m77[75] << 1) | m77[76];
            if (i3 > 5 || (i3 == 0 && n3 > 6)) continue;
            if (i3 == 0 && n3 == 2) continue;
            string c77s = MessagePacker77.FromBits(m77);
            string raw = _packer.Unpack77(c77s, 1, out bool ok);
            UnpackLog?.Add((c77s, raw, ok));
            string msg37 = F.Fix(raw, 37);
            r.Message = F.Trim(msg37);
            if (!ok || F.Index(msg37, "/R") > 0 || F.Sub(msg37, 1, 4) == "TU; ")
                if (i3 >= 1 && i3 <= 3 && ncontest == 0) continue;
            if (!ok) continue;

            r.BadCrc = 0;
            r.ReachedValid = true;
            Ft8Tones.FromMessageBits(m77, r.Tones);
            float xsig = 0.0f, xnoi = 0.0f;
            for (int i = 1; i <= 79; i++)
            {
                int it = r.Tones[i - 1];
                float a = s8[i * 8 + it];
                xsig = xsig + a * a;
                int ios = (it + 4) % 7;
                float b = s8[i * 8 + ios];
                xnoi = xnoi + b * b;
            }
            float xsnr = 0.001f, xsnr2 = 0.001f;
            float arg = xsig / xnoi - 1.0f;
            if (arg > 0.1f) xsnr = arg;
            arg = xsig / xbase / 3.0e6f - 1.0f;
            if (arg > 0.1f) xsnr2 = arg;
            xsnr = 10.0f * MathF.Log10(xsnr) - 27.0f;
            xsnr2 = 10.0f * MathF.Log10(xsnr2) - 27.0f;
            if (!o.Nagain) xsnr = xsnr2;
            r.Snr = xsnr;
            if (nsync <= 10 && xsnr < -25.0f) { r.BadCrc = 1; return r; }
            if (xsnr < -25.0f) r.Snr = -25.0f;
            return r;
        }
        r.Pass = npasses + 1;   // valore della variabile del DO a ciclo concluso
        return r;
    }

    /// <summary>sync8d(cd0, i0, ctwk, itwk, sync).</summary>
    internal static float Sync8d(float[] cd0, int i0, float[]? twkRe, float[]? twkIm)
    {
        float sync = 0f;
        Span<float> c2r = stackalloc float[32];
        Span<float> c2i = stackalloc float[32];
        for (int i = 0; i <= 6; i++)
        {
            int i1 = i0 + i * 32, i2 = i1 + 36 * 32, i3 = i1 + 72 * 32;
            for (int j = 0; j < 32; j++)
            {
                float br = CsyncRe[i * 32 + j], bi = CsyncIm[i * 32 + j];
                if (twkRe != null)
                {
                    float ar = twkRe[j], ai = twkIm![j];
                    c2r[j] = ar * br - ai * bi;
                    c2i[j] = ar * bi + ai * br;
                }
                else { c2r[j] = br; c2i[j] = bi; }
            }
            float p1 = 0f, p2 = 0f, p3 = 0f;
            if (i1 >= 0 && i1 + 31 <= NP2 - 1) p1 = Power(CorrConj(cd0, i1, c2r, c2i));
            if (i2 >= 0 && i2 + 31 <= NP2 - 1) p2 = Power(CorrConj(cd0, i2, c2r, c2i));
            if (i3 >= 0 && i3 + 31 <= NP2 - 1) p3 = Power(CorrConj(cd0, i3, c2r, c2i));
            sync = sync + p1 + p2 + p3;
        }
        return sync;
    }

    private static float Power((float re, float im) z) => z.re * z.re + z.im * z.im;

    /// <summary>sum(cd0(i:i+31)*conjg(c)).</summary>
    private static (float, float) CorrConj(float[] cd0, int i, ReadOnlySpan<float> cr, ReadOnlySpan<float> ci)
    {
        float zr = 0f, zi = 0f;
        for (int j = 0; j < 32; j++)
        {
            float ar = cd0[2 * (i + j)], ai = cd0[2 * (i + j) + 1];
            float br = cr[j], bi = -ci[j];
            zr += ar * br - ai * bi;
            zi += ar * bi + ai * br;
        }
        return (zr, zi);
    }

    /// <summary>maxval(s2(0:nt-1), mask) con mask = bit impostato (sel=true) o non impostato.</summary>
    internal static float MaskedMax(float[] s2, int nt, int bit, bool sel)
    {
        float best = -float.MaxValue;
        bool found = false;
        for (int i = 0; i < nt; i++)
        {
            if (((i & bit) != 0) != sel) continue;
            float v = s2[i];
            if (!found) { if (v >= best) { best = v; found = true; } }
            else if (v > best) best = v;
        }
        return best;
    }

    internal static float FMax(float a, float b)
    {
        if (float.IsNaN(a)) return b;
        if (float.IsNaN(b)) return a;
        return b > a ? b : a;
    }

    /// <summary>maxloc 1-based: primo massimo, NaN ignorati.</summary>
    internal static int MaxLoc(ReadOnlySpan<float> a)
    {
        int j = 0;
        for (; j < a.Length; j++) if (!float.IsNaN(a[j])) break;
        if (j == a.Length) return 1;
        float best = a[j]; int pos = j;
        for (j++; j < a.Length; j++) if (a[j] > best) { best = a[j]; pos = j; }
        return pos + 1;
    }

    /// <summary>maxloc(s8(:,k)) 1-based.</summary>
    internal static int MaxLoc8(float[] s8, int k) => MaxLoc(s8.AsSpan(k * 8, 8));

    /// <summary>normalizebmet(bmet, 174) su un array 1-based.</summary>
    internal static void NormalizeBmet(float[] bmet)
    {
        const int n = 174;
        float s = 0f, s2 = 0f;
        for (int i = 1; i <= n; i++) s += bmet[i];
        for (int i = 1; i <= n; i++) s2 += bmet[i] * bmet[i];
        float bmetav = s / n;
        float bmet2av = s2 / n;
        float var = bmet2av - bmetav * bmetav;
        float bmetsig = var > 0.0f ? MathF.Sqrt(var) : MathF.Sqrt(bmet2av);
        for (int i = 1; i <= n; i++) bmet[i] = bmet[i] / bmetsig;
    }

    public void Dispose()
    {
        _ds.Dispose();
        _fft32.Dispose();
    }
}
