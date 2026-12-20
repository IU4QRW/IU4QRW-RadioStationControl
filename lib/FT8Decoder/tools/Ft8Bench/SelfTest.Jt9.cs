using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

internal static partial class SelfTest
{
    /// <summary>JT9 trasmissione: gen9, interleave9, jt9fano (Fano K=32) contro la DLL.</summary>
    private static int TestJt9Tx(Random rng, int n)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        // 1) gen9
        var ta = new int[85]; var tb = new int[85];
        for (int i = 0; i < n; i++)
        {
            string m = i % 4 == 0 ? RandomJt65Message(rng) : RandomJt65Traffic(rng);
            if (m.TrimStart().StartsWith('@')) continue;
            Jt9Codec.Gen9(m, ta, out string sa, out int ita);
            string sb = WsjtxReference.Gen9(m, tb, out int itb);
            cases++;
            if (!ta.AsSpan().SequenceEqual(tb) || sa != sb || ita != itb)
                Fail($"gen9 '{m}': '{sa}' tipo {ita} vs '{sb}' tipo {itb}");
        }

        // 2) interleave9
        var ia = new sbyte[206]; var oa = new sbyte[206]; var ob = new sbyte[206];
        for (int i = 0; i < 200; i++)
        {
            rng.NextBytes((byte[])(Array)ia);
            int dir = i % 2 == 0 ? 1 : -1;
            Jt9Codec.Interleave9(ia, dir, oa);
            WsjtxReference.Interleave9(ia, dir, ob);
            cases++;
            if (!oa.AsSpan().SequenceEqual(ob)) Fail($"interleave9 dir {dir}");
        }

        // 3) jt9fano su simboli soft rumorosi (molti al limite: decodifica, fallimento, limite di cicli)
        Span<int> dgen = stackalloc int[12];
        var bytes = new byte[13];
        var enc = new sbyte[207];
        var soft = new sbyte[207];
        int ok = 0;
        for (int i = 0; i < n / 4; i++)
        {
            Jt65Message.PackMsg(RandomJt65Traffic(rng), dgen, out _);
            Jt9Codec.Entail(dgen, bytes);
            Jt9Codec.Encode232(bytes, 206, enc);
            double amp = 10 + rng.NextDouble() * 50, sigma = 25 + rng.NextDouble() * 40;
            for (int k = 0; k < 207; k++)
            {
                double v = (enc[k] == 1 ? amp : -amp) + sigma * Gauss(rng);
                soft[k] = (sbyte)Math.Clamp(Math.Round(v), -127, 127);
            }
            if (i % 50 == 0) Array.Clear(soft);
            int limit = new[] { 5000, 10000, 30000, 100 }[i % 4];
            string ma = Jt9Codec.Jt9Fano(soft, limit, out int na);
            string mb = WsjtxReference.Jt9Fano(soft, limit, out int nb);
            cases++;
            if (ma != mb || na != nb) Fail($"jt9fano #{i}: '{ma}' nlim {na} vs '{mb}' nlim {nb}");
            if (ma.Trim().Length > 0) ok++;
        }
        Report($"JT9 trasmissione: gen9, interleave9, jt9fano ({ok}/{n / 4} decodificati) contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>
    /// Un periodo JT9 di 60 s a 12 kHz: nsig segnali JT9A (85 simboli da 6912 campioni, spaziatura
    /// 12000/6912 Hz, sync a f0) con SNR (in 2500 Hz), DT, deriva, piu' rumore gaussiano.
    /// </summary>
    internal static (short[] wave, List<string> msgs) Jt9Period(Random rng, int nsig, float snrMin = -28, float snrMax = -12)
    {
        const int n = 60 * 12000;
        const float sigma = 300f;
        var x = new double[n];
        var msgs = new List<string>();
        var used = new List<float>();
        var itone = new int[85];
        for (int s = 0; s < nsig; s++)
        {
            float f0 = -1;
            for (int tries = 0; tries < 50 && f0 < 0; tries++)
            {
                float f = 250 + (float)rng.NextDouble() * 2350;
                if (used.All(u => MathF.Abs(u - f) > 25)) f0 = f;
            }
            if (f0 < 0) continue;
            used.Add(f0);
            Jt9Codec.Gen9(RandomJt65Traffic(rng), itone, out string sent, out _);
            msgs.Add(sent.TrimEnd());
            float snr = snrMin + (float)rng.NextDouble() * (snrMax - snrMin);
            double amp = Math.Sqrt(2 * sigma * sigma * 2500.0 / 6000.0 * Math.Pow(10, snr / 10.0));
            double dt = -0.8 + rng.NextDouble() * 2.3;
            double drift = rng.Next(3) == 0 ? (rng.NextDouble() - 0.5) * 2 : 0;
            double tsym = 6912 / 12000.0, phi = rng.NextDouble() * 2 * Math.PI, t0 = 1.0 + dt;
            int i0 = (int)Math.Max(0, t0 * 12000), i1 = (int)Math.Min(n, (t0 + 85 * tsym) * 12000);
            for (int i = i0; i < i1; i++)
            {
                double t = i / 12000.0 - t0;
                int k = (int)(t / tsym);
                if (k < 0 || k >= 85) continue;
                double f = f0 + itone[k] * 12000.0 / 6912 + drift * (t - 24.5) / 60.0;
                phi += 2 * Math.PI * f / 12000.0;
                x[i] += amp * Math.Sin(phi);
            }
        }
        var w = new short[n];
        for (int i = 0; i < n; i++) w[i] = (short)Math.Clamp(Math.Round(x[i] + Gauss(rng, sigma)), -32767, 32767);
        return (w, msgs);
    }

    /// <summary>JT9 ricezione contro la DLL: symspec, sync9, softsym e jt9_decode completo su periodi simulati.</summary>
    private static int TestJt9Rx(Random rng, int nper, bool verbose)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 20) Console.WriteLine("  " + what); }
        using var dec = new Jt9Decoder();
        const int NS = Jt9Decoder.NsMax;
        var ssA = new float[184 * NS]; var ssB = new float[184 * NS];
        var saA = new float[NS]; var saB = new float[NS];
        var cA = new float[NS]; var cB = new float[NS]; var rA = new float[NS]; var rB = new float[NS];
        var sA = new sbyte[207]; var sB = new sbyte[207];
        int nmsg = 0, nfound = 0, ndec = 0;
        double tCs = 0, tRef = 0;
        for (int p = 0; p < nper; p++)
        {
            var (wave, msgs) = Jt9Period(rng, rng.Next(0, 8));
            nmsg += msgs.Count;
            var o = new Jt9Options { Depth = 1 + p % 3, NfQso = 300 + rng.Next(2200), LowSidelobes = p % 5 != 4 };
            if (p < 4)
            {
                var id2 = new short[173 * 3456];
                wave.AsSpan(0, id2.Length).CopyTo(id2);
                dec.TestSymspec(id2, 173, o.LowSidelobes, ssA, saA);
                WsjtxReference.Jt9Symspec(id2, 173, o.LowSidelobes, ssB, saB);
                cases++;
                if (!ssA.AsSpan().SequenceEqual(ssB) || !saA.AsSpan().SequenceEqual(saB))
                {
                    int k = 0; while (k < ssA.Length && ssA[k] == ssB[k]) k++;
                    Fail($"symspec periodo {p}: ss diverso a {k} ({(k < ssA.Length ? $"{ssA[k]} vs {ssB[k]}" : "-")})");
                }
                int ia = 273, ib = 3686;
                int pa = dec.TestSync9(173, -9, 18, ia, ib, cA, rA);
                int pb = WsjtxReference.Jt9Sync9(ssB, 173, -9, 18, ia, ib, cB, rB);
                cases++;
                if (pa != pb || !cA.AsSpan().SequenceEqual(cB) || !rA.AsSpan().SequenceEqual(rB))
                {
                    int k = 0; while (k < NS && cA[k] == cB[k] && rA[k] == rB[k]) k++;
                    Fail($"sync9 periodo {p}: ipk {pa}/{pb}, diverso a {k}");
                }
                // softsym sui migliori candidati (la DLL ha in memoria l'audio di jt9w_symspec)
                var cand = Enumerable.Range(ia, ib - ia + 1).OrderByDescending(i => cA[i - 1]).Take(6).ToList();
                bool nd = true;
                foreach (int i in cand)
                {
                    float fpk = 1500.0f / 2048.0f * (i - 1);
                    dec.TestSoftsym(id2, 74736, nd, fpk, out float y1, out float y2, out float y3, out float y4, out float y5, out float y6, out float y7, sA);
                    WsjtxReference.Jt9Softsym(74736, nd, fpk, out float z1, out float z2, out float z3, out float z4, out float z5, out float z6, out float z7, sB);
                    nd = false;
                    cases++;
                    if (y1 != z1 || y2 != z2 || y3 != z3 || y4 != z4 || y5 != z5 || y6 != z6 || y7 != z7 || !sA.AsSpan(0, 206).SequenceEqual(sB.AsSpan(0, 206)))
                        Fail($"softsym periodo {p} f={fpk}: sync {y1}/{z1} snr {y2}/{z2} dt {y3}/{z3} f {y4}/{z4} drift {y5}/{z5} a3 {y6}/{z6} schk {y7}/{z7}");
                }
            }
            var t0 = Stopwatch.GetTimestamp();
            var ra = dec.Decode(wave, o);
            tCs += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            t0 = Stopwatch.GetTimestamp();
            var rb = WsjtxReference.Jt9DecodeRef(wave, o);
            tRef += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            cases++;
            ndec += rb.Count;
            bool same = ra.Count == rb.Count;
            for (int i = 0; same && i < ra.Count; i++)
            {
                var x = ra[i]; var y = rb[i];
                same = x.Sync == y.Sync && x.Snr == y.Snr && x.Dt == y.Dt && x.Freq == y.Freq && x.Drift == y.Drift && x.Message == y.Message;
            }
            if (!same)
            {
                Fail($"periodo {p}: C# {ra.Count} decodifiche, DLL {rb.Count}");
                if (fails <= 20)
                {
                    foreach (var x in ra) Console.WriteLine($"     C#  {x.Sync,7:F3} {x.Snr,4} {x.Dt,6:F3} {x.Freq,8:F2} {x.Drift,3} {x.Message}");
                    foreach (var y in rb) Console.WriteLine($"     DLL {y.Sync,7:F3} {y.Snr,4} {y.Dt,6:F3} {y.Freq,8:F2} {y.Drift,3} {y.Message}");
                }
            }
            foreach (var m in msgs) if (rb.Any(r => r.Message.TrimEnd() == m)) nfound++;
            if (verbose)
            {
                Console.WriteLine($"  periodo {p}: {msgs.Count} segnali, {rb.Count} decodifiche");
                foreach (var m in msgs) Console.WriteLine($"     {(rb.Any(r => r.Message.TrimEnd() == m) ? "+" : "-")} {m}");
            }
        }
        Console.WriteLine($"  {nper} periodi: {nmsg} segnali, {nfound} trovati, {ndec} decodifiche; C# {tCs:F1} s, DLL {tRef:F1} s");
        Report("JT9 ricezione (symspec, sync9, softsym, jt9_decode) contro la DLL", cases, fails, sw);
        return fails;
    }
    /// <summary>
    /// JT9 trasmissione e tempo reale: Ft8Encoder in JT9 (toni = gen9 della DLL), onda del Modulator
    /// (contro una sintesi indipendente), periodi trasmessi con Ft8Encoder e rumore decodificati da
    /// Ft8RealtimeDecoder in flusso, da Jt9Decoder sui periodi e da jt9_decode della DLL: tutto identico.
    /// </summary>
    private static int TestJt9Realtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        var enc = new Ft8Encoder(DigitalMode.Jt9);
        var tb = new int[85];
        for (int i = 0; i < 300; i++)
        {
            string m = RandomJt65Traffic(rng);
            var tx = enc.Encode(m);
            string sb = WsjtxReference.Gen9(m, tb, out int itb);
            cases++;
            if (!tx.IsValid || !tx.Tones.AsSpan().SequenceEqual(tb) || tx.Sent != sb.TrimEnd() || tx.I3 != itb || tx.TrPeriod != 60 || tx.Bits.Length != 72)
                Fail($"Encode '{m}': '{tx.Sent}' vs gen9 '{sb.TrimEnd()}'");
        }

        var t1 = enc.Encode("CQ IU4QRW JN54");
        foreach (int fs in new[] { 12000, 48000 })
        {
            float f0 = 1000 + rng.Next(500);
            var w = Ft8Encoder.SynthesizeJt9(t1.Tones, f0, fs);
            double fps = fs == 48000 ? 4.0 * 6912.0 : 6912.0 * fs / 12000.0;
            uint i0 = (uint)((85 - 0.017) * fps), i1 = (uint)(85 * fps);
            double phi = 0, err = 0;
            for (uint i = 0; i <= i0; i++)
            {
                int s = (int)(i / fps);
                phi += 2 * Math.PI * (f0 + t1.Tones[s] * 12000.0 / 6912.0) / fs;
                err = Math.Max(err, Math.Abs(w[i] - Math.Sin(phi)));
            }
            cases++;
            if (w.Length != i1 || err > 1e-4) Fail($"SynthesizeJt9 {fs} Hz: {w.Length} campioni (attesi {i1}), errore {err:E1}");
            var pcm = Ft8Encoder.SynthesizeJt9Pcm16(t1.Tones, f0, fs);
            cases++;
            int bad = 0;
            for (int i = 0; i < pcm.Length; i++) if (Math.Abs(pcm[i] - 32767.0 * w[i]) > 0.51) bad++;
            if (bad > 0) Fail($"SynthesizeJt9Pcm16 {fs} Hz: {bad} campioni fuori di mezzo passo");
        }

        var t0 = new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc);
        const int per = 60 * 12000;
        var periods = new List<short[]>();
        var sentList = new List<List<(string m, float f)>>();
        int sent = 0, found = 0;
        for (int p = 0; p < nper; p++)
        {
            var acc = new double[per];
            for (int i = 0; i < per; i++) acc[i] = 300 * Gauss(rng);
            var sl = new List<(string, float)>();
            for (int s = 0; s < 5; s++)
            {
                var m = enc.Encode(RandomJt65Traffic(rng));
                if (!m.IsValid) continue;
                float f0 = 400 + 400 * s + rng.Next(100);
                double snr = -24 + rng.NextDouble() * 10;
                double amp = Math.Sqrt(2 * Math.Pow(10, snr / 10) * 300.0 * 300.0 * 2500.0 / 6000.0);
                var w = Ft8Encoder.Synthesize(m, f0, 12000);
                for (int i = 0; i < w.Length && 12000 + i < per; i++) acc[12000 + i] += amp * w[i];
                sl.Add((m.Sent, f0));
            }
            var pcm = new short[per];
            for (int i = 0; i < per; i++) pcm[i] = (short)Math.Clamp(Math.Round(acc[i]), -32767, 32767);
            periods.Add(pcm);
            sentList.Add(sl);
        }
        var dopt = new Ft8DecodeOptions { Depth = 3, MinFrequencyHz = 200, MaxFrequencyHz = 2700, RxFrequencyHz = 1500 };
        var got = new List<(DateTime, Jt9Decode)>();
        using (var rt = new Ft8RealtimeDecoder(dopt, mode: DigitalMode.Jt9))
        {
            rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Jt9!.Value)); };
            for (int p = 0; p < nper; p++)
                for (int i = 0; i < per; i += 600)
                    rt.Write(periods[p].AsSpan(i, 600), t0.AddSeconds(60 * p + i / 12000.0));
            rt.Flush();
            rt.WaitIdle();
            cases++;
            if (rt.TrPeriod != 60 || rt.FinalStage != 173) Fail($"tempo reale: T/R {rt.TrPeriod}, passaggio {rt.FinalStage}");
        }
        using var dec = new Jt9Decoder();
        var opt = Ft8RealtimeDecoder.MergeJt9Options(dopt, new Jt9Options());
        for (int p = 0; p < nper; p++)
        {
            var st = t0.AddSeconds(60 * p);
            var cut = new short[per];
            periods[p].AsSpan(0, 173 * 3456).CopyTo(cut);
            var want = dec.Decode(cut, opt);
            var mine = got.Where(g => g.Item1 == st).Select(g => g.Item2).ToList();
            var b = WsjtxReference.Jt9DecodeRef(cut, opt);
            cases++;
            bool same = mine.SequenceEqual(want) && want.Count == b.Count;
            for (int i = 0; same && i < want.Count; i++)
            {
                var x = want[i]; var y = b[i];
                same = x.Sync == y.Sync && x.Snr == y.Snr && x.Dt == y.Dt && x.Freq == y.Freq && x.Drift == y.Drift && x.Message == y.Message;
            }
            if (!same) Fail($"periodo {p}: flusso {mine.Count}, periodo {want.Count}, DLL {b.Count}");
            foreach (var (m, f0) in sentList[p])
            {
                sent++;
                var d = want.FirstOrDefault(d => d.Message.TrimEnd() == m);
                if (d.Message == null) continue;
                found++;
                cases++;
                if (Math.Abs(d.Freq - f0) > 1.5 || Math.Abs(d.Dt) > 0.3) Fail($"'{m}' a {f0} Hz: decodificato a {d.Freq} Hz, DT {d.Dt}");
            }
            if (o_verbose) foreach (var d in want) Console.WriteLine("     " + d.ConsoleLine(st.Hour * 100 + st.Minute));
        }
        cases++;
        if (found < sent * 9 / 10) Fail($"decodificati solo {found} segnali su {sent}");
        cases++;
        if (Ft8Period.PeriodSeconds(DigitalMode.Jt9) != 60 || Ft8Period.TxAudioDelaySeconds(DigitalMode.Jt9) != 1.0
            || Math.Abs(Ft8Period.SignalSeconds(DigitalMode.Jt9) - 48.96) > 1e-9)
            Fail("Ft8Period JT9: periodo, ritardo o durata errati");
        Report($"JT9 trasmissione e tempo reale: {nper} periodi, {found}/{sent} segnali trasmessi decodificati, flusso = periodi = DLL", cases, fails, sw);
        return fails;
    }
}