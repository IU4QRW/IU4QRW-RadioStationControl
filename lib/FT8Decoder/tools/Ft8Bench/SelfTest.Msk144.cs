using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

/// <summary>Prove MSK144 contro la DLL di WSJT-X (LDPC 128/90 e 32/16, genmsk, mskrtd).</summary>
internal static partial class SelfTest
{
    /// <summary>MSK144 codec: encode_128_90, encode_msk40, bpdecode128_90, bpdecode40, genmsk_128_90.</summary>
    private static int TestMskTx(Random rng, int n)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        var m77 = new byte[77]; var ca = new byte[128]; var cb = new byte[128];
        var m16 = new byte[16]; var c40a = new byte[32]; var c40b = new byte[32];
        for (int i = 0; i < n; i++)
        {
            for (int k = 0; k < 77; k++) m77[k] = (byte)rng.Next(2);
            Ldpc128_90.Encode(m77, ca);
            WsjtxReference.MskEnc128(m77, cb);
            cases++;
            if (!ca.AsSpan().SequenceEqual(cb)) Fail($"encode_128_90 #{i}");
            for (int k = 0; k < 16; k++) m16[k] = (byte)rng.Next(2);
            Ldpc32_16.Encode(m16, c40a);
            WsjtxReference.MskEnc40(m16, c40b);
            cases++;
            if (!c40a.AsSpan().SequenceEqual(c40b)) Fail($"encode_msk40 #{i}");
        }

        // BP su parole rumorose (vicino alla soglia: riuscite, fallite, CRC sbagliati)
        var llr = new float[128]; var oa = new byte[77]; var ob = new byte[77]; var wa = new byte[128]; var wb = new byte[128];
        int ok128 = 0, ok40 = 0;
        for (int i = 0; i < n / 2; i++)
        {
            for (int k = 0; k < 77; k++) m77[k] = (byte)rng.Next(2);
            Ldpc128_90.Encode(m77, ca);
            double sig = 0.5 + rng.NextDouble() * 0.6;
            for (int k = 0; k < 128; k++) llr[k] = (float)(2.0 * ((2 * ca[k] - 1) + sig * Gauss(rng)) / (sig * sig));
            Array.Clear(oa); Array.Clear(ob); Array.Clear(wa); Array.Clear(wb);
            int na = Ldpc128_90.BpDecode(llr, 10, oa, wa, out int ia);
            int nb = WsjtxReference.MskBp128(llr, 10, ob, wb, out int ib);
            cases++;
            if (na != nb || ia != ib || !oa.AsSpan().SequenceEqual(ob) || !wa.AsSpan().SequenceEqual(wb))
                Fail($"bpdecode128_90 #{i}: nh {na}/{nb} iter {ia}/{ib}");
            if (na >= 0) ok128++;

            for (int k = 0; k < 16; k++) m16[k] = (byte)rng.Next(2);
            Ldpc32_16.Encode(m16, c40a);
            var l40 = new float[32];
            for (int k = 0; k < 32; k++) l40[k] = (float)(2.0 * ((2 * c40a[k] - 1) + sig * Gauss(rng)) / (sig * sig));
            var da = new byte[16]; var db = new byte[16];
            int ra = Ldpc32_16.BpDecode(l40, 5, da);
            int rb = WsjtxReference.MskBp40(l40, 5, db);
            cases++;
            if (ra != rb || !da.AsSpan().SequenceEqual(db)) Fail($"bpdecode40 #{i}: {ra}/{rb}");
            if (ra >= 0) ok40++;
        }

        // genmsk_128_90 / genmsk40 (stato di packjt77 azzerato da entrambe le parti)
        WsjtxReference.MskReset();
        var packer = new MessagePacker77();
        var ta = new int[144]; var tb = new int[144];
        int nshort = 0, nexcl = 0;
        for (int i = 0; i < n; i++)
        {
            string m = rng.Next(5) switch
            {
                0 => $"<{RandomCall(rng)} {RandomCall(rng)}> {Msk144Codec.Rpt[rng.Next(16)].Trim()}",
                1 => $"<{RandomCall(rng)}  {RandomCall(rng)}> {Msk144Codec.Rpt[rng.Next(16)].Trim()}",
                _ => RandomMessage(rng),
            };
            if (m.TrimStart().StartsWith('@')) continue;
            Array.Fill(ta, 7); Array.Fill(tb, 7);
            var snap = new MessagePacker77(); snap.CopyFrom(packer);
            string sa = Msk144Codec.Gen(packer, m, 0, ta, out int ita);
            if (packer.LastPackUndefined || ita < 0)
            {
                // comportamento indefinito in WSJT-X: si salta e si riallinea la DLL ripartendo da zero
                nexcl++;
                WsjtxReference.MskReset(); packer = new MessagePacker77();
                continue;
            }
            string sb = WsjtxReference.MskGen(m, 0, tb, out int itb);
            cases++;
            if (ita == 7) nshort++;
            if (!ta.AsSpan().SequenceEqual(tb) || sa != sb || ita != itb)
                Fail($"genmsk '{m}': '{sa.TrimEnd()}' tipo {ita} vs '{sb.TrimEnd()}' tipo {itb}");
        }
        Report($"MSK144 codec: encode_128_90, encode_msk40, bpdecode128_90 ({ok128}/{n / 2}), bpdecode40 ({ok40}/{n / 2}), genmsk ({nshort} brevi, {nexcl} esclusi) contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>
    /// Periodo MSK144 simulato: rumore gaussiano e ping meteorici (salita rapida, decadimento esponenziale)
    /// con il messaggio ripetuto a 2000 baud, toni a fc-500+df e fc+500+df. Restituisce i messaggi inviati.
    /// </summary>
    internal static (short[] wave, List<string> msgs) MskSimPeriod(Random rng, int trPeriod, int nping, MessagePacker77 packer,
        string myCall, string hisCall, bool shortMsgs, float snrMin = -2, float snrMax = 14)
    {
        int n = trPeriod * 12000;
        const double sigma = 300;
        var x = new double[n];
        var msgs = new List<string>();
        var tones = new int[144];
        for (int p = 0; p < nping; p++)
        {
            string m = shortMsgs && rng.Next(3) == 0
                ? $"<{myCall} {hisCall}> {Msk144Codec.Rpt[7 + rng.Next(9)].Trim()}"
                : (rng.Next(3) == 0 ? $"{myCall} {hisCall} {RandomGrid4(rng)}" : RandomJt65Traffic(rng));
            string sent = Msk144Codec.Gen(packer, m, 0, tones, out int itype);
            if (itype < 0) continue;
            int nsym = tones[40] < 0 ? 40 : 144;
            msgs.Add(sent.TrimEnd());
            double df = (rng.NextDouble() - 0.5) * 40;
            double t0 = 0.1 + rng.NextDouble() * (trPeriod - 1.2);
            double dur = 0.08 + rng.NextDouble() * 0.6;
            double snr = snrMin + rng.NextDouble() * (snrMax - snrMin);
            double amp = Math.Sqrt(2 * sigma * sigma * 2500.0 / 6000.0 * Math.Pow(10, snr / 10.0));
            double phi = rng.NextDouble() * 2 * Math.PI;
            int isym0 = rng.Next(nsym);
            int i0 = (int)(t0 * 12000), i1 = Math.Min(n, (int)((t0 + 3 * dur) * 12000));
            for (int i = i0; i < i1; i++)
            {
                double t = (i - i0) / 12000.0;
                double env = Math.Min(1.0, t / 0.005) * Math.Exp(-t / dur);
                int isym = (isym0 + (i - i0) / 6) % nsym;
                double f = 1000 + df + tones[isym] * 1000.0;
                phi += 2 * Math.PI * f / 12000.0;
                x[i] += amp * env * Math.Sin(phi);
            }
        }
        var w = new short[n];
        for (int i = 0; i < n; i++) w[i] = (short)Math.Clamp(Math.Round(x[i] + sigma * Gauss(rng)), -32767, 32767);
        return (w, msgs);
    }

    private static bool SameMsk(List<Msk144Decode> a, List<Msk144RefDecode> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].ConsoleLine() != b[i].Line) return false;
        return true;
    }

    /// <summary>MSK144 ricezione contro la DLL: analytic, msk144spd, msk144sync, decodeframe e periodi interi (mskrtd via hspec).</summary>
    private static int TestMskRx(Random rng, int nper, bool verbose)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 20) Console.WriteLine("  " + what); }
        using var dec = new Msk144Decoder();
        var simPacker = new MessagePacker77();
        string my = "IU4QRW", his = "K1ABC";

        // ---- stadi sul primo blocco con un ping
        var aRe = new float[8192]; var aIm = new float[8192]; var cref = new float[2 * 8192];
        int nst = 0;
        for (int p = 0; p < 6; p++)
        {
            var (wave, _) = MskSimPeriod(rng, 15, 3, simPacker, my, his, false, 4, 14);
            // blocco con il massimo di energia
            int best = 7168; double be = -1;
            for (int k = 7168; k <= wave.Length; k += 3584)
            {
                double e = 0; for (int i = k - 7168; i < k; i++) e += (double)wave[i] * wave[i];
                if (e > be) { be = e; best = k; }
            }
            var d = new float[7168];
            float s = 0f;
            for (int i = 0; i < 7168; i++) { d[i] = wave[best - 7168 + i]; s += d[i] * d[i]; }
            float rms = MathF.Sqrt(s / 7168);
            for (int i = 0; i < 7168; i++) d[i] = 1.0f / rms * d[i];
            dec.TestAnalytic(d, aRe, aIm);
            WsjtxReference.MskAnalytic(d, cref);
            cases++; nst++;
            int bad = 0;
            for (int i = 0; i < 8192; i++) if (aRe[i] != cref[2 * i] || aIm[i] != cref[2 * i + 1]) bad++;
            if (bad > 0) { Fail($"analytic periodo {p}: {bad} campioni diversi"); continue; }

            int na = dec.TestSpd(false, aRe, aIm, 100, 1500, "", "", false, out string ma, out float fa, out float tta);
            int nb = WsjtxReference.MskSpd144(cref, 6912, 100, 1500, out string mb, out float fb, out float ttb);
            cases++;
            if (na != nb || ma != mb || fa != fb || tta != ttb) Fail($"msk144spd periodo {p}: {na} '{ma.Trim()}' f {fa} t {tta} vs {nb} '{mb.Trim()}' f {fb} t {ttb}");

            int[] mask = [1, 1, 1, 1, 0, 0, 0, 0];
            var npa = new int[2]; var npb = new int[2];
            var cRe = new float[864]; var cIm = new float[864]; var cb2 = new float[2 * 864];
            int sa = dec.TestSync144(aRe, aIm, 8, 100, 2.5f, mask, 1500, out float fea, npa, out float xa, cRe, cIm);
            int sb = WsjtxReference.MskSync144(cref, 8, 100, 2.5f, mask, 1500, out float feb, npb, out float xb, cb2);
            cases++;
            bool cs = true;
            for (int i = 0; i < 864; i++) if (cRe[i] != cb2[2 * i] || cIm[i] != cb2[2 * i + 1]) cs = false;
            if (sa != sb || fea != feb || xa != xb || !npa.SequenceEqual(npb) || !cs)
                Fail($"msk144sync periodo {p}: {sa}/{sb} fest {fea}/{feb} xmax {xa}/{xb} pk {npa[0]},{npa[1]}/{npb[0]},{npb[1]} c {(cs ? "=" : "diverso")}");
            var sfa = new float[144]; var sfb = new float[144];
            int fa1 = dec.TestFrame144(cRe, cIm, sfa, out string mfa);
            int fb1 = WsjtxReference.MskFrame144(cb2, sfb, out string mfb);
            cases++;
            if (fa1 != fb1 || mfa != mfb || !sfa.AsSpan().SequenceEqual(sfb)) Fail($"msk144decodeframe periodo {p}: {fa1} '{mfa.Trim()}' vs {fb1} '{mfb.Trim()}'");
        }

        // ---- periodi interi, stato persistente da entrambe le parti
        WsjtxReference.MskReset();
        dec.Reset();
        int nsent = 0, nfound = 0, ndec = 0, nshort = 0;
        double tCs = 0, tRef = 0;
        for (int p = 0; p < nper; p++)
        {
            int tr = p % 3 == 2 ? 30 : 15;
            bool sh = p % 4 >= 2;
            var o = new Msk144Options
            {
                Depth = 1 + p % 3, Ntol = new[] { 50, 100, 20, 200 }[p % 4], RxFrequencyHz = 1500,
                MyCall = p % 7 == 6 ? "IK4XYZ" : my, HisCall = his, ShortMessages = sh,
            };
            var (wave, msgs) = MskSimPeriod(rng, tr, 2 + rng.Next(6), simPacker, o.MyCall, his, sh);
            nsent += msgs.Count;
            int nutc = 120000 + p * 15;
            var t0 = Stopwatch.GetTimestamp();
            var ra = dec.DecodePeriod(wave, nutc, o);
            tCs += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            t0 = Stopwatch.GetTimestamp();
            var rb = WsjtxReference.MskPeriod(wave, nutc, tr, o);
            tRef += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            cases++;
            ndec += rb.Count;
            nshort += ra.Count(d => d.Short);
            if (!SameMsk(ra, rb))
            {
                Fail($"periodo {p} (T/R {tr}, prof. {o.Depth}, ntol {o.Ntol}, Sh {sh}): C# {ra.Count}, DLL {rb.Count}");
                if (fails <= 20)
                {
                    foreach (var x in ra) Console.WriteLine("     C#  " + x.ConsoleLine());
                    foreach (var y in rb) Console.WriteLine("     DLL " + y.Line);
                }
            }
            foreach (var m in msgs) if (rb.Any(r => r.Message.Trim() == m.Trim())) nfound++;
            if (verbose)
            {
                Console.WriteLine($"  periodo {p}: {msgs.Count} ping, {rb.Count} righe");
                foreach (var y in rb) Console.WriteLine("     " + y.Line);
            }
        }
        Console.WriteLine($"  {nper} periodi: {nsent} ping, {nfound} messaggi trovati, {ndec} righe ({nshort} brevi); C# {tCs:F1} s, DLL {tRef:F1} s");
        Report($"MSK144 ricezione (analytic, msk144spd, msk144sync, decodeframe su {nst} blocchi; mskrtd su periodi interi) contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>
    /// MSK144 trasmissione e tempo reale: Ft8Encoder in MSK144 (toni = genmsk_128_90 della DLL), onda del
    /// Modulator in modo fast (contro una sintesi indipendente), periodi con ping costruiti dall'onda
    /// trasmessa decodificati da Ft8RealtimeDecoder in flusso, da Msk144Decoder sui periodi e da mskrtd
    /// della DLL (via hspec): tutto identico.
    /// </summary>
    private static int TestMskRealtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        string my = "IU4QRW", his = "K1ABC";

        var enc = new Ft8Encoder(DigitalMode.Msk144, 15);
        var tb = new int[144];
        WsjtxReference.MskReset();
        for (int i = 0; i < 300; i++)
        {
            string m = i % 4 == 0 ? $"<{my} {his}> {Msk144Codec.Rpt[7 + rng.Next(9)].Trim()}"
                : i % 4 == 1 ? $"{my} {his} {RandomGrid4(rng)}" : RandomJt65Traffic(rng);
            var tx = enc.Encode(m);
            if (!tx.IsValid) continue;
            string sb = WsjtxReference.MskGen(m.ToUpperInvariant(), 0, tb, out int itb);
            cases++;
            int nsym = Ft8Encoder.Msk144FrameSymbols(tx.Tones);
            if (!tx.Tones.AsSpan(0, nsym).SequenceEqual(tb.AsSpan(0, nsym)) || tx.Sent != sb.Trim() || tx.I3 != itb || tx.TrPeriod != 15
                || (itb == 7) != (nsym == 40))
                Fail($"Encode '{m}': '{tx.Sent}' ({tx.I3}) vs genmsk '{sb.Trim()}' ({itb})");
        }
        cases++;
        if (enc.Encode("@1000").IsValid) Fail("Encode '@1000' valido");

        foreach (var (msg, tr, fs) in new[] { ("CQ IU4QRW JN54", 15, 12000), ($"<{my} {his}> R+05", 30, 48000), ("IU4QRW K1ABC RR73", 5, 48000) })
        {
            var tx = enc.Encode(msg);
            var w = Ft8Encoder.SynthesizeMsk144(tx.Tones, tr, fs);
            int nsym = Ft8Encoder.Msk144FrameSymbols(tx.Tones);
            long i1 = tr * (long)fs - fs / 2, i0 = i1 - 816L * fs / 48000;
            double phi = 0, err = 0;
            for (long i = 0; i <= i0; i++)
            {
                long s = i / (6L * fs / 12000) % nsym;
                phi += 2 * Math.PI * (1000.0 + 1000.0 * tx.Tones[s]) / fs;
                err = Math.Max(err, Math.Abs(w[i] - Math.Sin(phi)));
            }
            cases++;
            if (w.Length != i1 + 1 || err > 1e-4 || Math.Abs(w[^1]) > Math.Pow(0.98, 816.0 * fs / 48000) * 1.01)
                Fail($"SynthesizeMsk144 {tr} s {fs} Hz: {w.Length} campioni (attesi {i1 + 1}), errore {err:E1}, ultimo {w[^1]}");
            var pcm = Ft8Encoder.SynthesizeMsk144Pcm16(tx.Tones, tr, fs);
            int bad = 0;
            for (int i = 0; i < pcm.Length; i++) if (Math.Abs(pcm[i] - 32767.0 * w[i]) > 0.51) bad++;
            cases++;
            if (bad > 0) Fail($"SynthesizeMsk144Pcm16 {fs} Hz: {bad} campioni fuori di mezzo passo");
        }

        // periodi T/R 15: rumore + ping (inviluppo meteorico) dell'onda trasmessa
        const int tr15 = 15, per = tr15 * 12000;
        var t0 = new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc);
        var periods = new List<short[]>();
        var sentList = new List<List<string>>();
        for (int p = 0; p < nper; p++)
        {
            var acc = new double[per];
            for (int i = 0; i < per; i++) acc[i] = 300 * Gauss(rng);
            var sl = new List<string>();
            int nping = 1 + rng.Next(3);
            for (int k = 0; k < nping; k++)
            {
                string m = k == 0 && p % 2 == 1 ? $"<{my} {his}> {Msk144Codec.Rpt[7 + rng.Next(9)].Trim()}" : RandomJt65Traffic(rng);
                var tx = enc.Encode(m);
                if (!tx.IsValid) continue;
                sl.Add(tx.Sent);
                var w = Ft8Encoder.SynthesizeMsk144(tx.Tones, tr15, 12000);
                double snr = 0 + rng.NextDouble() * 12;
                double amp = Math.Sqrt(2 * 300.0 * 300.0 * 2500.0 / 6000.0 * Math.Pow(10, snr / 10.0));
                int i0 = (int)((0.2 + rng.NextDouble() * (tr15 - 1.5)) * 12000);
                double dur = 0.1 + rng.NextDouble() * 0.5;
                for (int i = i0; i < Math.Min(w.Length, i0 + (int)(3 * dur * 12000)); i++)
                {
                    double t = (i - i0) / 12000.0;
                    acc[i] += amp * Math.Min(1.0, t / 0.005) * Math.Exp(-t / dur) * w[i];
                }
            }
            var pcm = new short[per];
            for (int i = 0; i < per; i++) pcm[i] = (short)Math.Clamp(Math.Round(acc[i]), -32767, 32767);
            periods.Add(pcm);
            sentList.Add(sl);
        }
        var dopt = new Ft8DecodeOptions { Depth = 3, RxFrequencyHz = 1500, MyCall = my, HisCall = his };
        var mopt = new Msk144Options { Ntol = 100, ShortMessages = true };
        var got = new List<(DateTime, Msk144Decode)>();
        using (var rt = new Ft8RealtimeDecoder(dopt, mode: DigitalMode.Msk144, msk144: mopt, mskTrPeriod: tr15))
        {
            rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Msk144!.Value)); };
            for (int p = 0; p < nper; p++)
                for (int i = 0; i < per; i += 480)
                    rt.Write(periods[p].AsSpan(i, 480), t0.AddSeconds(tr15 * p + i / 12000.0));
            rt.Flush();
            rt.WaitIdle();
            cases++;
            if (rt.TrPeriod != 15 || rt.FinalStage != per / 3584) Fail($"tempo reale: T/R {rt.TrPeriod}, passaggio {rt.FinalStage}");
        }
        using var dec = new Msk144Decoder();
        WsjtxReference.MskReset();
        var opt = Ft8RealtimeDecoder.MergeMsk144Options(dopt, mopt);
        int sent = 0, found = 0;
        for (int p = 0; p < nper; p++)
        {
            var st = t0.AddSeconds(tr15 * p);
            int utc = st.Hour * 10000 + st.Minute * 100 + st.Second;
            var want = dec.DecodePeriod(periods[p], utc, opt);
            var mine = got.Where(g => g.Item1 == st).Select(g => g.Item2).ToList();
            var b = WsjtxReference.MskPeriod(periods[p], utc, tr15, opt);
            cases++;
            if (!mine.SequenceEqual(want) || !SameMsk(want, b))
            {
                Fail($"periodo {p}: flusso {mine.Count}, periodo {want.Count}, DLL {b.Count}");
                foreach (var x in mine) Console.WriteLine("     flusso " + x.ConsoleLine());
                foreach (var y in b) Console.WriteLine("     DLL    " + y.Line);
            }
            foreach (var m in sentList[p])
            {
                sent++;
                if (want.Any(d => d.Message.Trim() == m.Trim())) found++;
            }
        }
        cases++;
        if (found < sent * 7 / 10) Fail($"decodificati solo {found} messaggi su {sent}");
        cases++;
        if (Ft8Period.PeriodSeconds(DigitalMode.Msk144) != 15 || Ft8Period.PeriodSeconds(DigitalMode.Msk144, 30) != 30
            || Ft8Period.TxAudioDelaySeconds(DigitalMode.Msk144) != 0 || Ft8Period.SignalSeconds(DigitalMode.Msk144, 30) != 29.5)
            Fail("Ft8Period MSK144: periodo, ritardo o durata errati");
        Report($"MSK144 trasmissione e tempo reale: {nper} periodi, {found}/{sent} messaggi trasmessi decodificati, flusso = periodi = DLL", cases, fails, sw);
        return fails;
    }
}