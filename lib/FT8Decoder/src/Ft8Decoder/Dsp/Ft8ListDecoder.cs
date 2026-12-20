using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Esito di <see cref="Ft8ListDecoder.A7d"/>.</summary>
internal readonly record struct A7Result(int HardErrors, float Dmin, string Message, float Snr);

/// <summary>
/// Decodifiche "a lista" di WSJT-X: port di ft8_a7d (lib/ft8/ft8_a7.f90: confronto con i 206
/// messaggi possibili tra due nominativi gia' visti nel periodo precedente) e di ft8_a8d
/// (lib/ft8/ft8_a8d.f90: correlazione con le forme d'onda dei messaggi attesi da DxCall alla
/// frequenza RX), con genft8, getmsg e twkfreq1. Non thread-safe.
/// </summary>
internal sealed class Ft8ListDecoder : IDisposable
{
    private const int NN = Ft8Tones.NN, NP2 = 2812, NDOWN = 60, NMSGS = 206;
    private const int NZZ = 3200, NFFT = NZZ, NH = NFFT / 2, NWAVE = NN * 32;

    private readonly MessagePacker77 _packer;
    private readonly Ft8Downsampler _ds = new();
    private readonly FftwC2C _fft32 = new(32, -1);
    private readonly FftwC2C _fft3200 = new(NFFT, -1);
    private readonly float[] _cd0 = new float[2 * NZZ];
    private readonly float[] _csRe = new float[8 * (NN + 1)], _csIm = new float[8 * (NN + 1)];
    private readonly float[] _s8 = new float[8 * (NN + 1)];
    private readonly float[] _s2 = new float[512];
    private readonly float[] _bmeta = new float[175], _bmetb = new float[175], _bmetc = new float[175], _bmetd = new float[175];
    private readonly float[] _ctwkRe = new float[32], _ctwkIm = new float[32];
    private readonly byte[] _cw = new byte[174];
    private readonly int[] _itone = new int[NN];

    public Ft8ListDecoder(MessagePacker77 packer) => _packer = packer;

    /// <summary>FFT lunga condivisa (vedi <see cref="Ft8Downsampler.Source"/>); null = propria.</summary>
    internal Ft8Downsampler? SharedSpectrum { get => _ds.Source; set => _ds.Source = value; }

    /// <summary>Una chiamata a pack77 o unpack77 con il suo esito.</summary>
    internal readonly record struct PackerCall(bool Pack, string Input, int Nrx, string Output, int I3, int N3, bool Ok);

    /// <summary>Se non null, registra in ordine le chiamate al packer fatte da genft8.</summary>
    internal List<PackerCall>? Log { get; set; }

    /// <summary>Rigioca le chiamate su un packer; false al primo esito diverso.</summary>
    internal static bool Replay(MessagePacker77 packer, List<PackerCall> log)
    {
        foreach (var e in log)
        {
            if (e.Pack)
            {
                int i3 = -1, n3 = -1;
                string c = packer.Pack77(e.Input, ref i3, ref n3);
                if (c != e.Output || i3 != e.I3 || n3 != e.N3) return false;
            }
            else
            {
                string m = packer.Unpack77(e.Input, e.Nrx, out bool ok);
                if (m != e.Output || ok != e.Ok) return false;
            }
        }
        return true;
    }

    // ---------------------------------------------------------------- genft8

    /// <summary>genft8(msg, i3, n3, msgsent, msgbits, itone) con i3 = n3 = -1.</summary>
    internal string GenFt8(string msg37, Span<byte> msgbits, Span<int> itone) =>
        GenFt8(_packer, msg37, msgbits, itone, out _, out _, Log);

    /// <summary>genft8 con un packer qualunque; i3/n3 come li lascia pack77.</summary>
    internal static string GenFt8(MessagePacker77 packer, string msg37, Span<byte> msgbits, Span<int> itone,
        out int i3, out int n3, List<PackerCall>? log)
    {
        i3 = -1; n3 = -1;
        string pin = F.Fix(msg37, 37);
        string c77 = packer.Pack77(pin, ref i3, ref n3);
        log?.Add(new PackerCall(true, pin, 0, c77, i3, n3, false));
        string raw = packer.Unpack77(c77, 0, out bool ok);
        log?.Add(new PackerCall(false, c77, 0, raw, 0, 0, ok));
        string msgsent = F.Fix(raw, 37);
        bool readOk = c77.Length >= 77;
        for (int i = 0; i < 77 && readOk; i++)
        {
            char ch = c77[i];
            if (ch >= '0' && ch <= '9') msgbits[i] = (byte)(ch - '0');
            else if (ch == ' ') msgbits[i] = 0;
            else readOk = false;
        }
        if (readOk && ok)
        {
            Ft8Tones.FromMessageBits(msgbits, itone);
            return msgsent;
        }
        msgbits[..77].Clear();
        itone[..NN].Clear();
        return F.Fix("*** bad message ***", 37);
    }

    /// <summary>Iw.m con i3.2 per i rapporti; il primo spazio diventa '+'.</summary>
    private static string Report(string msg, int j0, int i, int isnr)
    {
        if ((i & 1) == 1)
        {
            msg = F.Set(msg, j0, j0 + 2, F.FormatI(isnr, 3, 2));
            if (F.Ch(msg, j0) == ' ') msg = F.Set(msg, j0, j0, "+");
        }
        else
        {
            msg = F.Set(msg, j0, j0 + 3, "R" + F.FormatI(isnr, 3, 2));
            if (F.Ch(msg, j0 + 1) == ' ') msg = F.Set(msg, j0 + 1, j0 + 1, "+");
        }
        return msg;
    }

    // ---------------------------------------------------------------- a7

    /// <summary>
    /// ft8_a7d(dd0, newdat, call_1, call_2, grid4, xdt, f1, xbase, nharderrors, dmin, msg37, xsnr).
    /// </summary>
    public A7Result A7d(ReadOnlySpan<float> dd0, ref bool newdat, string call1, string call2, string grid4,
        ref float xdt, ref float f1, float xbase)
    {
        call1 = F.Fix(call1, 12); call2 = F.Fix(call2, 12); grid4 = F.Fix(grid4, 4);
        bool std1 = Ft8Tones.IsStandardCall(call1);
        if (F.Sub(call1, 1, 3) == "CQ ") std1 = true;
        bool std2 = Ft8Tones.IsStandardCall(call2);

        float fs2 = 12000.0f / NDOWN;
        float dt2 = 1.0f / fs2;
        float twopi = 8.0f * MathF.Atan(1.0f);
        float delfbest = 0.0f;
        int ibest = 0;

        var cd0 = _cd0;
        _ds.Downsample(dd0, ref newdat, f1);
        _ds.Output.CopyTo(cd0);

        int i0 = F.NInt((xdt + 0.5f) * fs2);
        float smax = 0.0f;
        for (int idt = i0 - 10; idt <= i0 + 10; idt++)
        {
            float sync = Ft8b.Sync8d(cd0, idt, null, null);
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
            float sync = Ft8b.Sync8d(cd0, ibest, _ctwkRe, _ctwkIm);
            if (sync > smax) { smax = sync; delfbest = delf; }
        }
        // twkfreq1 omesso: cd0 viene subito ricalcolato da ft8_downsample
        f1 = f1 + delfbest;
        bool no = false;
        _ds.Downsample(dd0, ref no, f1);
        _ds.Output.CopyTo(cd0);

        Span<float> ss = stackalloc float[9];
        for (int idt = -4; idt <= 4; idt++) ss[idt + 4] = Ft8b.Sync8d(cd0, ibest + idt, null, null);
        int iloc = Ft8b.MaxLoc(ss);
        ibest = iloc - 5 + ibest;
        xdt = (ibest - 1) * dt2 - 0.5f;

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

        // Metriche a 1, 2 e 3 simboli (come ft8b con imetric=1)
        var s2 = _s2; var gm = Ft8Tones.GrayMap;
        var bmeta = _bmeta; var bmetb = _bmetb; var bmetc = _bmetc; var bmetd = _bmetd;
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
                    int i32 = 1 + (k - 1) * 3 + (ihalf - 1) * 87;
                    int ibmax = nsym == 1 ? 2 : nsym == 2 ? 5 : 8;
                    for (int ib = 0; ib <= ibmax; ib++)
                    {
                        int bit = 1 << (ibmax - ib);
                        float a1 = Ft8b.MaskedMax(s2, nt, bit, true), a0 = Ft8b.MaskedMax(s2, nt, bit, false);
                        float bm = a1 - a0;
                        if (i32 + ib > 174) continue;
                        if (nsym == 1)
                        {
                            bmeta[i32 + ib] = bm;
                            float den = Ft8b.FMax(a1, a0);
                            bmetd[i32 + ib] = den > 0.0f ? bm / den : 0.0f;
                        }
                        else if (nsym == 2) bmetb[i32 + ib] = bm;
                        else bmetc[i32 + ib] = bm;
                    }
                }
            }
        }
        Ft8b.NormalizeBmet(bmeta); Ft8b.NormalizeBmet(bmetb); Ft8b.NormalizeBmet(bmetc); Ft8b.NormalizeBmet(bmetd);
        const float scalefac = 2.83f;
        for (int i = 1; i <= 174; i++)
        {
            bmeta[i] = scalefac * bmeta[i]; bmetb[i] = scalefac * bmetb[i];
            bmetc[i] = scalefac * bmetc[i]; bmetd[i] = scalefac * bmetd[i];
        }
        float[] llra = bmeta, llrb = bmetb, llrc = bmetc, llrd = bmetd;   // 1-based

        Span<float> dmm = stackalloc float[NMSGS];
        Span<byte> msgbits = stackalloc byte[77];
        var itone = _itone; var cw = _cw;
        float pbest = 0.0f, dmin = 1.0e30f;
        int nharderrors = -1;
        string msgbest = F.Fix("", 37);
        string c1 = F.Trim(call1), c2 = F.Trim(call2);
        bool cq1 = F.Sub(call1, 1, 3) == "CQ ";

        for (int imsg = 1; imsg <= NMSGS; imsg++)
        {
            int i = imsg;
            string msg = F.Fix(c1 + " " + c2, 37);
            if (cq1 && i != 5) msg = F.Fix("QU1RK " + c2, 37);
            if (!std1)
            {
                if (i == 1 || i >= 6) msg = F.Fix("<" + c1 + "> " + c2, 37);
                if (i >= 2 && i <= 4) msg = F.Fix(c1 + " <" + c2 + ">", 37);
            }
            else if (!std2)
            {
                if (i <= 4 || i == 6) msg = F.Fix("<" + c1 + "> " + c2, 37);
                if (i >= 7) msg = F.Fix(c1 + " <" + c2 + ">", 37);
            }
            int j0 = F.LenTrim(msg) + 2;
            if (i == 2) msg = F.Set(msg, j0, j0 + 2, "RRR");
            if (i == 3) msg = F.Set(msg, j0, j0 + 3, "RR73");
            if (i == 4) msg = F.Set(msg, j0, j0 + 1, "73");
            if (i == 5)
            {
                if (std2)
                {
                    msg = F.Fix("CQ " + c2, 37);
                    if (F.Ch(call1, 3) == '_') msg = F.Fix(c1 + " " + c2, 37);
                    if (grid4 != "RR73") msg = F.Fix(F.Trim(msg) + " " + grid4, 37);
                }
                if (!std2) msg = F.Fix("CQ " + c2, 37);
            }
            if (i == 6 && std2) msg = F.Set(msg, j0, j0 + 3, grid4);
            if (i >= 7) msg = Report(msg, j0, i, -50 + (i - 7) / 2);

            string msgsent = GenFt8(msg, msgbits, itone);
            Ldpc174_91.Encode(msgbits, cw);
            float pow = 0.0f;
            for (int q = 1; q <= 79; q++) { float v = s8[q * 8 + itone[q - 1]]; pow = pow + v * v; }

            float da = Dist(llra, cw), dbb = Dist(llrb, cw), dc = Dist(llrc, cw), dd = Dist(llrd, cw);
            float dm = FMin(FMin(FMin(da, dbb), dc), dd);
            dmm[imsg - 1] = dm;
            if (dm < dmin)
            {
                dmin = dm;
                msgbest = msgsent;
                pbest = pow;
                if (dm == da) nharderrors = HardErrors(llra, cw);
                else if (dm == dbb) nharderrors = HardErrors(llrb, cw);
                else if (dm == dc) nharderrors = HardErrors(llrc, cw);
                else if (dm == dd) nharderrors = HardErrors(llrd, cw);
            }
        }

        int il = MinLoc(dmm);
        dmm[il - 1] = 1.0e30f;
        il = MinLoc(dmm);
        float dmin2 = dmm[il - 1];
        float xsnr = -25.0f;
        float arg = pbest / xbase / 3.0e6f - 1.0f;
        if (arg > 0.0f) xsnr = FMax2(-25.0f, Db(arg) - 27.0f);
        if (dmin > 100.0f || dmin2 / dmin < 1.3f) nharderrors = -1;
        string msg37 = msgbest;
        if (F.Sub(msg37, 1, 3) == "CQ " && std2 && grid4 == "    ") nharderrors = -1;
        if (F.Sub(msg37, 1, 6) == "QU1RK ") nharderrors = -1;
        return new A7Result(nharderrors, dmin, F.Trim(msg37), xsnr);
    }

    /// <summary>sum(nxor*abs(llr)) con nxor = ieor(hdec, cw), hdec = (llr >= 0).</summary>
    private static float Dist(float[] llr, byte[] cw)
    {
        float s = 0.0f;
        for (int i = 0; i < 174; i++)
        {
            float l = llr[i + 1];
            int hdec = l >= 0.0f ? 1 : 0;
            s = s + (hdec ^ cw[i]) * MathF.Abs(l);
        }
        return s;
    }

    /// <summary>count((2*cw-1)*llr &lt; 0).</summary>
    private static int HardErrors(float[] llr, byte[] cw)
    {
        int n = 0;
        for (int i = 0; i < 174; i++) if ((2 * cw[i] - 1) * llr[i + 1] < 0.0f) n++;
        return n;
    }

    // MIN/MAX di gfortran: se un argomento e' NaN restituisce l'altro
    private static float FMin(float a, float b) => float.IsNaN(a) ? b : float.IsNaN(b) ? a : (b < a ? b : a);
    private static float FMax2(float a, float b) => float.IsNaN(a) ? b : float.IsNaN(b) ? a : (b > a ? b : a);

    /// <summary>minloc 1-based: primo minimo, NaN ignorati.</summary>
    private static int MinLoc(ReadOnlySpan<float> a)
    {
        int j = 0;
        for (; j < a.Length; j++) if (!float.IsNaN(a[j])) break;
        if (j == a.Length) return 1;
        float best = a[j]; int pos = j;
        for (j++; j < a.Length; j++) if (a[j] < best) { best = a[j]; pos = j; }
        return pos + 1;
    }

    /// <summary>db(x) di WSJT-X.</summary>
    internal static float Db(float x) => x > 1.259e-10f ? 10.0f * MathF.Log10(x) : -99.0f;

    // ---------------------------------------------------------------- a8

    /// <summary>getmsg(i, mycall, hiscall, hisgrid, msg) del modulo ft8_a7.</summary>
    internal static string GetMsg(int i, string mycall, string hiscall, string hisgrid)
    {
        mycall = F.Fix(mycall, 12); hiscall = F.Fix(hiscall, 12); hisgrid = F.Fix(hisgrid, 6);
        bool myStd = Ft8Tones.IsStandardCall(mycall), hisStd = Ft8Tones.IsStandardCall(hiscall);
        string my = F.Trim(mycall), his = F.Trim(hiscall);
        int isnr = 0;
        string msg = F.Fix(my + " " + his, 37);
        if (!myStd)
        {
            if (i == 1 || i >= 6) msg = F.Fix("<" + my + "> " + his, 37);
            if (i >= 2 && i <= 4) msg = F.Fix(my + " <" + his + ">", 37);
        }
        else if (!hisStd)
        {
            if (i <= 4 || i == 6) msg = F.Fix("<" + my + "> " + his, 37);
            if (i >= 7) msg = F.Fix(my + " <" + his + ">", 37);
        }
        int j0 = F.LenTrim(msg) + 2;
        if (i == 2) msg = F.Set(msg, j0, j0 + 2, "RRR");
        if (i == 3) msg = F.Set(msg, j0, j0 + 3, "RR73");
        if (i == 4) msg = F.Set(msg, j0, j0 + 1, "73");
        if (i == 5)
        {
            if (hisStd) msg = F.Fix("CQ " + his + " " + F.Sub(hisgrid, 1, 4), 37);
            if (!hisStd) msg = F.Fix("CQ " + his, 37);
        }
        if (i == 6 && hisStd) msg = F.Set(msg, j0, j0 + 3, F.Sub(hisgrid, 1, 4));
        if (i >= 7 && i <= 206)
        {
            isnr = -50 + (i - 7) / 2;
            msg = Report(msg, j0, i, isnr);
        }
        if (Math.Abs(isnr) > 30) msg = F.Fix("", 37);
        return msg;
    }

    /// <summary>twkfreq1(ca, npts, fsample, a, cb) in place su complessi interleaved.</summary>
    internal static void TwkFreq1(Span<float> c, int npts, float fsample, ReadOnlySpan<float> a)
    {
        const float twopi = 6.283185307f;
        float wr = 1.0f, wi = 0.0f;
        float x0 = 0.5f * (npts + 1);
        float s = 2.0f / npts;
        for (int i = 1; i <= npts; i++)
        {
            float x = s * (i - x0);
            float p2 = 1.5f * x * x - 0.5f;
            float x2 = x * x;
            float p3 = 2.5f * (x2 * x) - 1.5f * x;
            float p4 = 4.375f * (x2 * x2) - 3.75f * x2 + 0.375f;
            float dphi = (a[0] + x * a[1] + p2 * a[2] + p3 * a[3] + p4 * a[4]) * (twopi / fsample);
            float sr = MathF.Cos(dphi), si = MathF.Sin(dphi);
            float nr = wr * sr - wi * si, ni = wr * si + wi * sr;
            wr = nr; wi = ni;
            float cr = c[2 * (i - 1)], ci = c[2 * (i - 1) + 1];
            c[2 * (i - 1)] = wr * cr - wi * ci;
            c[2 * (i - 1) + 1] = wr * ci + wi * cr;
        }
    }

    /// <summary>
    /// ft8_a8d(dd, mycall, dxcall, dxgrid, f1a, xdt, fbest, xsnr, plog, msgbest).
    /// xdt, xsnr e plog restano invariati nei casi in cui il Fortran non li assegna.
    /// </summary>
    /// <returns>msgbest (vuoto = nessuna decodifica).</returns>
    public string A8d(ReadOnlySpan<float> dd, string mycall, string dxcall, string dxgrid, float f1a,
        ref float xdt, out float fbest, ref float xsnr, ref float plog)
    {
        float f1 = f1a;
        bool newdat = true;
        var cd = new float[2 * NZZ];
        _ds.Downsample(dd, ref newdat, f1);
        _ds.Output.CopyTo(cd);
        var s1 = new float[NFFT + 1];
        Span<byte> msgbits = stackalloc byte[77];
        var itoneBest = new int[NN];
        float sbest = 0.0f, tbest = 0.0f;
        fbest = 0.0f;
        string msgbest = F.Fix("", 37);

        // 1) in ordine: messaggi, pack77 e genft8 (aggiornano le tabelle hash come nel Fortran)
        var msgs = new string[NMSGS + 1];
        var itones = new int[NMSGS + 1][];
        for (int imsg = 1; imsg <= NMSGS; imsg++)
        {
            msgs[imsg] = GetMsg(imsg, mycall, dxcall, dxgrid);
            int pi3 = -1, pn3 = -1;
            _packer.Pack77(msgs[imsg], ref pi3, ref pn3);
            itones[imsg] = new int[NN];
            GenFt8(msgs[imsg], msgbits, itones[imsg]);
        }

        // 2) ricerca del ritardo: ogni messaggio e' indipendente (in parallelo se richiesto)
        var res = new A8Fit[NMSGS + 1];
        if (MaxDegreeOfParallelism > 1)
            Parallel.For(1, NMSGS + 1, new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism },
                () => _a8Pool.TryTake(out var w) ? w : new A8Work(),
                (imsg, _, w) => { res[imsg] = w.Fit(cd, itones[imsg], f1); return w; },
                w => _a8Pool.Add(w));
        else
        {
            if (!_a8Pool.TryTake(out var w)) w = new A8Work();
            for (int imsg = 1; imsg <= NMSGS; imsg++) res[imsg] = w.Fit(cd, itones[imsg], f1);
            _a8Pool.Add(w);
        }

        // 3) in ordine: il primo messaggio con il picco piu' alto
        for (int imsg = 1; imsg <= NMSGS; imsg++)
        {
            var r = res[imsg];
            if (r.Spk > sbest)
            {
                sbest = r.Spk;
                fbest = r.Fpk;
                tbest = r.Tpk;
                msgbest = msgs[imsg];
                Array.Copy(itones[imsg], itoneBest, NN);
                Array.Copy(r.S0, s1, s1.Length);
            }
        }
        Span<float> a = stackalloc float[5];
        a.Clear();
        a[0] = f1 - fbest;
        if (MathF.Abs(a[0]) > 5.0f) return "";
        TwkFreq1(cd, NZZ, 200.0f, a);

        xdt = tbest;
        float sa = 0.0f, sb = 0.0f;
        for (int j = -200; j <= -100; j++) sa = sa + s1[j + NH];
        for (int j = 100; j <= 200; j++) sb = sb + s1[j + NH];
        float ave = (sa + sb) / 202.0f;
        for (int j = 0; j <= NFFT; j++) s1[j] = s1[j] / ave - 1.0f;
        float s1pk = float.NaN;
        for (int j = -32; j <= 32; j++) { float v = s1[j + NH]; if (float.IsNaN(s1pk) ? !float.IsNaN(v) : v > s1pk) s1pk = v; }
        float sig = 0.0f;
        int nsig = 0;
        for (int j = -32; j <= 32; j++)
        {
            if (s1[j + NH] < 0.5f * s1pk) continue;
            sig = sig + s1[j + NH];
            nsig++;
        }
        sig = sig / nsig;
        xsnr = Db(sig) - 35.0f;
        if (xsnr < -30) xsnr = -30;

        if (F.Trim(msgbest) != "")
        {
            float pl = 0.0f;
            int nhard = 0, nsum = 0;
            float sumSync = 0.0f, sumSig = 0.0f, sumBig = 0.0f;
            var cs = _fft32.Data;
            Span<float> s8 = stackalloc float[8];
            int ioff = F.NInt((tbest + 0.5f) / 0.005f);
            for (int k = 1; k <= NN; k++)
            {
                int i0 = 32 * (k - 1) + ioff;
                cs.Clear();
                for (int i = 0; i <= 31; i++)
                    if (i0 + i >= 0 && i0 + i <= NZZ - 1) { cs[2 * i] = cd[2 * (i0 + i)]; cs[2 * i + 1] = cd[2 * (i0 + i) + 1]; }
                _fft32.Execute();
                for (int i = 0; i <= 7; i++) s8[i] = cs[2 * i] * cs[2 * i] + cs[2 * i + 1] * cs[2 * i + 1];
                float s8sum = 0.0f;
                for (int i = 0; i <= 7; i++) s8sum = s8sum + s8[i];
                int tb = itoneBest[k - 1];
                if (s8sum > 0.0f)
                {
                    float p = s8[tb] / s8sum;
                    pl = pl + MathF.Log(p);
                    nsum++;
                }
                int ipk = Ft8b.MaxLoc(s8) - 1;
                if (ipk != tb) nhard++;
                if (k <= 7 || (k >= 37 && k <= 43) || k >= 73) sumSync = sumSync + s8[tb];
                else sumSig = sumSig + s8[tb];
                sumBig = sumBig + s8[ipk];
            }
            if (nsum < NN) pl = pl + (NN - nsum) * MathF.Log(0.125f);
            plog = pl;
            float sigobig = (sumSync + sumSig) / sumBig;
            if (nhard > 54 || pl < -159.0f || sigobig < 0.71f) msgbest = "";
        }
        return F.Trim(msgbest);
    }

    /// <summary>Numero massimo di thread per la ricerca a8 (1 = sequenziale).</summary>
    public int MaxDegreeOfParallelism { get; set; } = 1;

    private readonly System.Collections.Concurrent.ConcurrentBag<A8Work> _a8Pool = [];

    private sealed class A8Fit
    {
        public float Spk, Fpk, Tpk;
        public readonly float[] S0 = new float[NFFT + 1];
    }

    /// <summary>Buffer per la ricerca del ritardo di un messaggio a8.</summary>
    private sealed class A8Work : IDisposable
    {
        private readonly FftwC2C _fft = new(NFFT, -1);
        private readonly float[] _s = new float[NFFT + 1], _sRaw = new float[NFFT + 1];
        private readonly float[] _cwave = new float[2 * NZZ], _cwaveConj = new float[2 * NZZ];

        /// <summary>Correlazione con la forma d'onda del messaggio su ritardi -200..200 e affinamento.</summary>
        public A8Fit Fit(float[] cd, int[] itone, float f1)
        {
            const float fac = 1.0e-6f, fsd = 200.0f, bt = 2.0f;
            float dt = 1.0f / fsd, df = 200.0f / NFFT;
            var cwave = _cwave; var cwaveConj = _cwaveConj; var s = _s; var sRaw = _sRaw;
            var fit = new A8Fit();
            Ft8Wave.Generate(itone, NN, 32, bt, fsd, 0.0f, cwave, NWAVE);
            cwave.AsSpan(2 * NWAVE).Clear();
            for (int i = 0; i < NWAVE; i++) { cwaveConj[2 * i] = cwave[2 * i]; cwaveConj[2 * i + 1] = -cwave[2 * i + 1]; }
            var c0 = _fft.Data;
            float spk = 0.0f, fpk = 0.0f, tpk = 0.0f;
            int lagpk = 0, lag1 = -200, lag2 = 200, lagstep = 4;
            for (int iter = 1; iter <= 2; iter++)
            {
                if (iter == 2) { lag1 = lagpk - 8; lag2 = lagpk + 8; lagstep = 1; }
                for (int lag = lag1; lag <= lag2; lag += lagstep)
                {
                    // cd0(i) = cd(i+lag+100)*conjg(cwave(i)) dove l'indice e' in 0..NWAVE-1, altrove 0
                    int ia = Math.Max(0, -(lag + 100)), ib = Math.Min(NWAVE - 1, NWAVE - 1 - (lag + 100));
                    if (ib < ia) { ia = 0; ib = -1; }
                    c0[..(2 * ia)].Clear();
                    if (ib >= ia)
                    {
                        cd.AsSpan(2 * (ia + lag + 100), 2 * (ib - ia + 1)).CopyTo(c0[(2 * ia)..]);
                        SignalSubtractor.ComplexMultiply(c0.Slice(2 * ia, 2 * (ib - ia + 1)), cwaveConj.AsSpan(2 * ia, 2 * (ib - ia + 1)));
                    }
                    c0[(2 * (ib + 1))..].Clear();
                    _fft.Execute();
                    for (int i = 0; i < NFFT; i++)
                    {
                        int j = i > NH ? i - NFFT : i;
                        float re = c0[2 * i], im = c0[2 * i + 1];
                        sRaw[j + NH] = fac * (re * re + im * im);
                    }
                    Smo121(sRaw, s);
                    // massimo con aggiornamento stretto: vince il primo indice del massimo
                    int jm = 0; float vm = s[0];
                    for (int q = 1; q <= NFFT; q++) if (s[q] > vm) { vm = s[q]; jm = q; }
                    if (vm > spk)
                    {
                        spk = vm;
                        fpk = (jm - NH) * df + f1;
                        lagpk = lag;
                        tpk = lag * dt;
                        Array.Copy(s, fit.S0, s.Length);   // s0 = s (s non cambia nel ciclo su j)
                    }
                }
            }
            fit.Spk = spk; fit.Fpk = fpk; fit.Tpk = tpk;
            return fit;
        }

        public void Dispose() => _fft.Dispose();
    }

    /// <summary>
    /// smo121(x, nz) fuori posto: y(i) = 0.5*x(i) + 0.25*(x(i-1) + x(i+1)) con i valori originali
    /// (nel Fortran x0 conserva il vecchio x(i-1)); primo e ultimo invariati.
    /// </summary>
    private static void Smo121(float[] x, float[] y)
    {
        int nz = x.Length;
        y[0] = x[0];
        y[nz - 1] = x[nz - 1];
        int i = 1;
        var h = new System.Numerics.Vector<float>(0.5f);
        var q = new System.Numerics.Vector<float>(0.25f);
        int w = System.Numerics.Vector<float>.Count;
        for (; i + w <= nz - 1; i += w)
        {
            var c = new System.Numerics.Vector<float>(x, i);
            var l = new System.Numerics.Vector<float>(x, i - 1);
            var r = new System.Numerics.Vector<float>(x, i + 1);
            (h * c + q * (l + r)).CopyTo(y, i);
        }
        for (; i < nz - 1; i++) y[i] = 0.5f * x[i] + 0.25f * (x[i - 1] + x[i + 1]);
    }

    public void Dispose()
    {
        _ds.Dispose();
        _fft32.Dispose();
        _fft3200.Dispose();
        while (_a8Pool.TryTake(out var w)) w.Dispose();
    }
}
