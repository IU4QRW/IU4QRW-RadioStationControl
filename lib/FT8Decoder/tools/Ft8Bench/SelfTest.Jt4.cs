using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

internal static partial class SelfTest
{
    private static string RandomJt4Message(Random rng)
    {
        int r = rng.Next(10);
        string m = RandomJt65Traffic(rng);
        if (r == 0) m = F.Fix(m, 18).TrimEnd() + " OOO";                       // sincronismo invertito
        else if (r == 1) m = $"IU4QRW K1ABC -{rng.Next(1, 31):D2}";            // '-' + cifra 0..3: '#'
        else if (r == 2) m = $"K1ABC IU4QRW R-{rng.Next(1, 31):D2}";
        return m;
    }

    /// <summary>JT4 trasmissione: gen4 (toni, messaggio inviato, tipo), encode4 ed extract4 (Fano) contro la DLL.</summary>
    private static int TestJt4Tx(Random rng, int n)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, ndec = 0, ninv = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        var ta = new int[206]; var tb = new int[206];
        var na = new int[206]; var nb = new int[206];
        for (int i = 0; i < n; i++)
        {
            string m = RandomJt4Message(rng);
            Jt4Codec.Gen4(m, 0, ta, out string sa, out int ita);
            string sb = WsjtxReference.Gen4(m, tb, out int itb);
            cases++;
            if (!ta.AsSpan().SequenceEqual(tb) || F.Fix(sa, 22) != sb || ita != itb)
                Fail($"gen4 '{m}': '{sa}' {ita} vs '{sb}' {itb}");
            int nsync = 0;
            for (int j = 0; j < 206; j++) if ((ta[j] & 1) != Jt4Codec.Npr[j + 1]) nsync++;
            if (nsync == 206) ninv++;

            string mm = F.Fix(m.ToUpperInvariant(), 22);
            Jt4Codec.Encode4(ref mm, na);
            WsjtxReference.Encode4(F.Fix(m.ToUpperInvariant(), 22), nb);
            cases++;
            if (!na.AsSpan().SequenceEqual(nb)) Fail($"encode4 '{m}'");

            // simboli soft rumorosi: sym(1) libero, sym(2..207) = +/-A + rumore (come rsymbol)
            if (i % 4 == 0)
            {
                var sym = new float[207];
                double a = 0.5 + rng.NextDouble() * 2.0;
                sym[0] = (float)Gauss(rng);
                for (int j = 0; j < 206; j++) sym[j + 1] = (float)((2 * nb[j] - 1) * a + Gauss(rng));
                string da = Jt4Codec.Extract4(sym, out int ca);
                string db = WsjtxReference.Extract4(sym, out int cb);
                cases++;
                if (da != db || ca != cb) Fail($"extract4 '{m}': {ca} '{da}' vs {cb} '{db}'");
                if (ca >= 0) ndec++;
            }
        }
        Report($"JT4 trasmissione: gen4 ({ninv} con sincronismo invertito), encode4, extract4 ({ndec} decodificati) contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>Un periodo JT4 simulato: rumore e (di solito) un segnale trasmesso con Ft8Encoder.</summary>
    internal static (short[] wave, string? msg, float f0, float dt) Jt4Period(Random rng, Ft8Encoder enc, int nfqso, int ntol, double snrMin, double snrMax,
        string? forced = null, float? fixedF0 = null, float? fixedDt = null)
    {
        const int per = 60 * 12000;
        var acc = new double[per];
        for (int i = 0; i < per; i++) acc[i] = 300 * Gauss(rng);
        string? sent = null;
        float f0 = 0, dt = 0;
        if (forced != null || rng.Next(8) != 0)
        {
            var m = enc.Encode(forced ?? RandomJt4Message(rng));
            if (m.IsValid)
            {
                sent = m.Sent;
                f0 = fixedF0 ?? nfqso + (float)((rng.NextDouble() * 2 - 1) * 0.7 * ntol);
                dt = fixedDt ?? (float)(rng.NextDouble() - 0.5);
                double snr = snrMin + rng.NextDouble() * (snrMax - snrMin);
                double amp = Math.Sqrt(2 * Math.Pow(10, snr / 10) * 300.0 * 300.0 * 2500.0 / 6000.0);
                var w = Ft8Encoder.Synthesize(m, f0, 12000);
                int i0 = (int)((1.0 + dt) * 12000);
                for (int i = 0; i < w.Length && i0 + i < per; i++) if (i0 + i >= 0) acc[i0 + i] += amp * w[i];
            }
        }
        var pcm = new short[per];
        for (int i = 0; i < per; i++) pcm[i] = (short)Math.Clamp(Math.Round(acc[i]), -32767, 32767);
        return (pcm, sent, f0, dt);
    }

    private static string WriteCall3(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string> { "// CALL3.TXT di prova", "K1ABC,FN42,EME,,", "W1XYZ,FN31,,", "DL1ABC,JO62,EME", "G4ABC,IO91,,", "BAD,X,", "JA1ABC,PM95,EME,", "VK2ABC,QF56", "OH2ABC,KP20,EME,", "ZZZZ" };
        File.WriteAllLines(Path.Combine(dir, "CALL3.TXT"), lines);
        return dir;
    }

    private static bool SameJt4(List<Jt4Decode> a, List<Jt4AverageLine> av, List<Jt4RefLine> b, int nutc, out string why)
    {
        var bd = b.Where(x => x.Kind == 0).ToList();
        var ba = b.Where(x => x.Kind == 1).ToList();
        why = "";
        if (a.Count != bd.Count || av.Count != ba.Count) { why = $"righe {a.Count}+{av.Count} vs {bd.Count}+{ba.Count}"; return false; }
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i]; var y = bd[i];
            if (x.ConsoleLine(nutc).TrimEnd() != y.Line || x.Snr != y.Snr || BitConverter.SingleToInt32Bits(x.Dt) != BitConverter.SingleToInt32Bits(y.Dt)
                || x.Freq != y.Freq || BitConverter.SingleToInt32Bits(x.Qual) != BitConverter.SingleToInt32Bits(y.Qual) || x.Ave != y.Ave)
            {
                why = $"'{x.ConsoleLine(nutc)}' q {x.Qual:R} dt {x.Dt:R} vs '{y.Line}' q {y.Qual:R} dt {y.Dt:R}";
                return false;
            }
        }
        for (int i = 0; i < av.Count; i++)
            if (av[i].Line() != ba[i].Line) { why = $"media '{av[i].Line()}' vs '{ba[i].Line}'"; return false; }
        return true;
    }

    /// <summary>
    /// JT4 ricezione contro la DLL: periodi interi in sequenza (stato persistente: media dei periodi, ricerca
    /// profonda con CALL3.TXT, sottomodi A..G), poi gli stadi (wav11, lpf1, sync4, decode4, getsnr, deep4).
    /// </summary>
    private static int TestJt4Rx(Random rng, int nper, bool verbose)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 20) Console.WriteLine("  " + what); }
        string dataDir = WriteCall3(Path.Combine(Path.GetTempPath(), "ft8decoder-jt4-call3"));
        using var dec = new Jt4Decoder();
        int nsent = 0, nfound = 0, nfano = 0, ndeep = 0, navg = 0;
        double tCs = 0, tRef = 0;
        var keep = new List<(short[] w, int sub, int nfqso)>();
        for (int p = 0; p < nper; p++)
        {
            int sub = p % 5 == 4 ? rng.Next(1, 7) : 0;
            int depth = new[] { 3, 3 | 16, 3 | 32, 3 | 16 | 32, 1 }[p % 5 == 4 ? 0 : p % 5];
            bool blk = (p / 6) % 2 == 1;                         // blocchi di 6 periodi: stesso segnale debole, minuti pari
            int nfqso = blk ? 1200 : 800 + rng.Next(1000);
            int ntol = blk ? 50 : new[] { 50, 100, 20, 200 }[rng.Next(4)];
            var enc = new Ft8Encoder(DigitalMode.Jt4, 60, sub);
            // segnali ripetuti a basso SNR (per la media) e messaggi attesi dalla ricerca profonda
            string? forced = blk ? (p % 12 < 9 ? "IU4QRW K1ABC FN42" : "IU4QRW K1ABC -15") : null;
            var (wave, msg, f0, dt) = blk
                ? Jt4Period(rng, new Ft8Encoder(DigitalMode.Jt4, 60, 0), nfqso, 50, -31, -26, forced, 1203f, 0.05f)
                : Jt4Period(rng, enc, nfqso, Math.Min(ntol, 50), -27, -14, forced);
            if (blk) { sub = 0; depth = p % 2 == 0 ? 3 | 16 | 32 : 3 | 16; }
            var o = new Jt4Options
            {
                SubMode = sub, NfQso = nfqso, Ntol = ntol, Depth = depth, MyCall = "IU4QRW", HisCall = p % 7 == 3 ? "" : "K1ABC",
                HisGrid = "FN42", ClearAverage = p % 11 == 10, DataDir = dataDir, MinSync = p % 13 == 12 ? 2 : 0,
            };
            int nutc = 1200 + 2 * p;
            var av = new List<Jt4AverageLine>();
            var t0 = Stopwatch.GetTimestamp();
            var ra = dec.Decode(wave, nutc, o, av);
            tCs += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            t0 = Stopwatch.GetTimestamp();
            var rb = WsjtxReference.Jt4DecodeRef(wave, nutc, o);
            tRef += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            cases++;
            if (!SameJt4(ra, av, rb, nutc, out string why))
            {
                Fail($"periodo {p} (sub {sub}, prof. {depth}, ntol {ntol}): {why}");
                if (fails <= 20)
                {
                    foreach (var x in ra) Console.WriteLine("     C#  " + x.ConsoleLine(nutc));
                    foreach (var y in rb.Where(y => y.Kind == 0)) Console.WriteLine("     DLL " + y.Line);
                }
            }
            if (msg != null)
            {
                nsent++;
                if (ra.Any(d => d.Message.Trim().TrimEnd('?').Trim() == msg.Trim())) nfound++;
            }
            nfano += ra.Count(d => d.HaveSync && !d.IsDeep && d.Message.Trim().Length > 0);
            ndeep += ra.Count(d => d.IsDeep);
            navg += ra.Count(d => d.IsAverage);
            if (verbose)
            {
                Console.WriteLine($"  periodo {p}: '{msg}' {f0:F1} Hz dt {dt:F2} sub {sub} prof. {depth}");
                foreach (var x in ra) Console.WriteLine("     " + x.ConsoleLine(nutc));
            }
            if (keep.Count < 6 && msg != null) keep.Add((wave, sub, nfqso));
        }
        Console.WriteLine($"  {nper} periodi: {nsent} segnali, {nfound} decodificati (Fano {nfano}, profonda {ndeep}, da media {navg}); C# {tCs:F1} s, DLL {tRef:F1} s");

        // ---- stadi
        int nst = 0;
        using var st = new Jt4Decoder();
        foreach (var (w, sub, nfqso) in keep)
        {
            nst++;
            int jz = 52 * 12000;
            var dd = new float[60 * 12000];
            st.Wav11(w, ref jz, dd);
            var ddb = WsjtxReference.Jt4Wav11(w, 52 * 12000);
            cases++;
            if (jz != ddb.Length || !dd.AsSpan(0, jz).SequenceEqual(ddb)) { Fail($"wav11: {jz}/{ddb.Length} campioni, diversi"); continue; }
            var dat = new float[60 * 12000];
            int jz2 = st.Lpf1(dd, jz, dat);
            var datb = WsjtxReference.Jt4Lpf1(ddb);
            cases++;
            if (jz2 != datb.Length || !dat.AsSpan(0, jz2).SequenceEqual(datb)) { Fail($"lpf1: {jz2}/{datb.Length} campioni, diversi"); continue; }
            var d2 = datb;
            int mode4 = Jt4Codec.Nch[sub];
            WsjtxReference.Jt4Sync4(d2, 50, nfqso, mode4, 1, out float dtx, out float dfx, out float snrx, out float snrsync, out float flip, out float width);
            var dec2 = new Jt4Decoder();
            var o2 = new Jt4Options { SubMode = sub, NfQso = nfqso, Ntol = 50, Depth = 3 };
            // sync4 via un periodo completo non serve: confronto diretto degli stadi successivi con i valori della DLL
            string ma = dec2.TestDecode4(d2, dtx - 0.8f, F.NInt(dfx), flip, mode4, 3, 0, out int nfa, out int icha, out float[] rsa);
            var rsb = new float[207 * 7];
            string mb = WsjtxReference.Jt4Decode4(d2, dtx - 0.8f, F.NInt(dfx), flip, mode4, 3, 0, out int nfb, out int ichb, rsb);
            cases++;
            bool rsame = true;
            for (int ich = 1; ich <= (nfa > 0 ? icha : Jt4Codec.Nch.ToArray().Count(c => c <= mode4)); ich++)   // oltre: righe vecchie nella DLL
                for (int j = 0; j < 207; j++) if (rsa[(ich - 1) * 207 + j] != rsb[(ich - 1) * 207 + j]) rsame = false;
            if (ma != mb || nfa != nfb || icha != ichb || !rsame) Fail($"decode4: '{ma}' {nfa} {icha} vs '{mb}' {nfb} {ichb} rsymbol {(rsame ? "=" : "diversi")}");
            var s4 = dec2.TestSync4(d2, 50, nfqso, mode4, 1);
            cases++;
            if (s4.dtx != dtx || s4.dfx != dfx || s4.snrsync != snrsync || s4.flip != flip || s4.width != width
                || BitConverter.SingleToInt32Bits(s4.snrx) != BitConverter.SingleToInt32Bits(snrx))
                Fail($"sync4: dtx {s4.dtx}/{dtx} dfx {s4.dfx}/{dfx} snrsync {s4.snrsync}/{snrsync} flip {s4.flip}/{flip} width {s4.width}/{width} snrx {s4.snrx}/{snrx}");
            if (nfa > 0)
            {
                int sa = dec2.TestGetSnr(d2, mode4, dtx - 0.8f, ma);
                int sb = WsjtxReference.Jt4GetSnr(d2, mode4, dtx - 0.8f, mb);
                cases++;
                if (sa != sb) Fail($"getsnr '{ma.Trim()}': {sa} vs {sb}");
            }
            // deep4 sui simboli di decode4 (anche con nominativi diversi: tabella ricostruita)
            foreach (var (my, his) in new[] { ("IU4QRW", "K1ABC"), ("IU4QRW", ""), ("IU4QRW/P", "K1ABC") })
            {
                string qa = dec2.Deep4(rsb.AsSpan(1, 206), 0, flip, F.Fix(my, 12), F.Fix(his, 12), F.Fix("FN42", 6), dataDir, out float qla);
                string qb = WsjtxReference.Jt4Deep4(rsb.AsSpan(1, 206), flip, my, his, "FN42", dataDir, out float qlb);
                cases++;
                if (qa != qb || BitConverter.SingleToInt32Bits(qla) != BitConverter.SingleToInt32Bits(qlb))
                    Fail($"deep4 ({my}, {his}): '{qa}' {qla:R} vs '{qb}' {qlb:R}");
            }
            dec2.Dispose();
        }
        Report($"JT4 ricezione: {nper} periodi interi in sequenza (sottomodi, media, ricerca profonda) e stadi su {nst} periodi contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>
    /// JT4 trasmissione e tempo reale: Ft8Encoder in JT4 (toni = gen4 della DLL), onda del Modulator (contro una
    /// sintesi indipendente), periodi trasmessi con Ft8Encoder e rumore decodificati da Ft8RealtimeDecoder in
    /// flusso (a 50,688 s come WSJT-X), da Jt4Decoder sui periodi e dalla DLL: tutto identico.
    /// </summary>
    private static int TestJt4Realtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        var tb = new int[206];
        for (int i = 0; i < 300; i++)
        {
            int sub = i % 7;
            var enc = new Ft8Encoder(DigitalMode.Jt4, 0, sub);
            string m = RandomJt4Message(rng);
            var tx = enc.Encode(m);
            string sb = WsjtxReference.Gen4(m.ToUpperInvariant(), tb, out int itb);
            cases++;
            if (!tx.IsValid || !tx.Tones.AsSpan().SequenceEqual(tb) || tx.Sent != sb.TrimEnd() || tx.I3 != itb || tx.TrPeriod != 60
                || tx.SubMode != sub || tx.Bits.Length != 72)
                Fail($"Encode '{m}': '{tx.Sent}' vs gen4 '{sb.TrimEnd()}'");
        }
        cases++;
        if (new Ft8Encoder(DigitalMode.Jt4).Encode("@1500").IsValid) Fail("Encode '@1500' valido");

        foreach (var (fs, sub) in new[] { (12000, 0), (48000, 2), (48000, 6) })
        {
            var t1 = new Ft8Encoder(DigitalMode.Jt4, 0, sub).Encode("CQ IU4QRW JN54");
            float f0 = 1000 + rng.Next(500);
            var w = Ft8Encoder.SynthesizeJt4(t1.Tones, sub, f0, fs);
            double nsps = 2520.0 * 12000.0 / 11025.0;
            double fps = fs == 48000 ? 4.0 * nsps : nsps * fs / 12000.0;
            uint i0 = (uint)((206 - 0.017) * fps), i1 = (uint)(206 * fps);
            double phi = 0, err = 0;
            for (uint i = 0; i <= i0; i++)
            {
                int s = (int)(i / fps);
                phi += 2 * Math.PI * (f0 + t1.Tones[s] * 4.375 * Jt4Codec.Nch[sub]) / fs;
                err = Math.Max(err, Math.Abs(w[i] - Math.Sin(phi)));
            }
            cases++;
            if (w.Length != i1 || err > 1e-4) Fail($"SynthesizeJt4 {fs} Hz sub {sub}: {w.Length} campioni (attesi {i1}), errore {err:E1}");
            var pcm = Ft8Encoder.SynthesizeJt4Pcm16(t1.Tones, sub, f0, fs);
            int bad = 0;
            for (int i = 0; i < pcm.Length; i++) if (Math.Abs(pcm[i] - 32767.0 * w[i]) > 0.51) bad++;
            cases++;
            if (bad > 0) Fail($"SynthesizeJt4Pcm16 {fs} Hz: {bad} campioni fuori di mezzo passo");
        }

        var t0 = new DateTime(2026, 12, 20, 13, 0, 0, DateTimeKind.Utc);
        const int per = 60 * 12000;
        var encA = new Ft8Encoder(DigitalMode.Jt4);
        var periods = new List<short[]>();
        var sentList = new List<string?>();
        const int nfqso = 1500;
        for (int p = 0; p < nper; p++)
        {
            var (w, msg, _, _) = Jt4Period(rng, encA, nfqso, 50, -24, -12);
            periods.Add(w);
            sentList.Add(msg);
        }
        var dopt = new Ft8DecodeOptions { Depth = 3, RxFrequencyHz = nfqso, MyCall = "IU4QRW", HisCall = "K1ABC" };
        var jopt = new Jt4Options { Ntol = 50 };
        var got = new List<(DateTime, Jt4Decode)>();
        using (var rt = new Ft8RealtimeDecoder(dopt, mode: DigitalMode.Jt4, jt4: jopt))
        {
            rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Jt4!.Value)); };
            for (int p = 0; p < nper; p++)
                for (int i = 0; i < per; i += 600)
                    rt.Write(periods[p].AsSpan(i, 600), t0.AddSeconds(60 * p + i / 12000.0));
            rt.Flush();
            rt.WaitIdle();
            cases++;
            if (rt.TrPeriod != 60 || rt.FinalStage != 176) Fail($"tempo reale: T/R {rt.TrPeriod}, passaggio {rt.FinalStage}");
        }
        using var dec = new Jt4Decoder();
        var opt = Ft8RealtimeDecoder.MergeJt4Options(dopt, jopt);
        int sent = 0, found = 0;
        for (int p = 0; p < nper; p++)
        {
            var st = t0.AddSeconds(60 * p);
            int nutc = st.Hour * 100 + st.Minute;
            var cut = new short[per];
            periods[p].AsSpan(0, 176 * 3456).CopyTo(cut);
            var want = dec.Decode(cut, nutc, opt).Where(d => d.HaveSync).ToList();
            var mine = got.Where(g => g.Item1 == st).Select(g => g.Item2).ToList();
            var b = WsjtxReference.Jt4DecodeRef(cut, nutc, opt).Where(x => x.Kind == 0 && x.Line.Length > 20).ToList();
            cases++;
            bool same = mine.SequenceEqual(want) && want.Count == b.Count;
            for (int i = 0; same && i < want.Count; i++) same = want[i].ConsoleLine(nutc).TrimEnd() == b[i].Line;
            if (!same)
            {
                Fail($"periodo {p}: flusso {mine.Count}, periodo {want.Count}, DLL {b.Count}");
                foreach (var x in want) Console.WriteLine("     C#  " + x.ConsoleLine(nutc));
                foreach (var y in b) Console.WriteLine("     DLL " + y.Line);
            }
            if (sentList[p] is { } m)
            {
                sent++;
                if (want.Any(d => d.Message.Trim() == m.Trim())) found++;
            }
        }
        cases++;
        if (found < sent * 8 / 10) Fail($"decodificati solo {found} segnali su {sent}");
        cases++;
        if (Ft8Period.PeriodSeconds(DigitalMode.Jt4) != 60 || Ft8Period.TxAudioDelaySeconds(DigitalMode.Jt4) != 1.0
            || Math.Abs(Ft8Period.SignalSeconds(DigitalMode.Jt4) - 206 * 2520 / 11025.0) > 1e-9)
            Fail("Ft8Period JT4: periodo, ritardo o durata errati");
        Report($"JT4 trasmissione e tempo reale: {nper} periodi, {found}/{sent} segnali trasmessi decodificati, flusso = periodi = DLL", cases, fails, sw);
        return fails;
    }
}