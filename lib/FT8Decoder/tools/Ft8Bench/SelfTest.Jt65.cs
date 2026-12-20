using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

/// <summary>Prove JT65 contro la DLL di WSJT-X (packjt, Reed-Solomon, gen65, jt65_decode).</summary>
internal static partial class SelfTest
{
    private static readonly string[] Jt65Pfx = ["PJ4", "VP2E", "KH6", "3DA", "F", "DL", "9M2", "ZL7", "XX7", "QQ", "EA8", "W", "4U1I"];
    private static readonly string[] Jt65Sfx = ["P", "0", "7", "A", "QRP", "MM", "B", "12", "X"];

    private static string RandomJt65Grid(Random rng) => rng.Next(12) switch
    {
        0 => $"-{rng.Next(1, 31):00}",
        1 => $"R-{rng.Next(1, 31):00}",
        2 => "RO",
        3 => "RRR",
        4 => "73",
        5 => rng.Next(2) == 0 ? $"+{rng.Next(0, 50):00}" : $"R+{rng.Next(0, 50):00}",
        6 => $"-{rng.Next(31, 51)}",
        7 => "",
        _ => RandomGrid4(rng),
    };

    private static string RandomJt65Call(Random rng) => rng.Next(10) switch
    {
        0 => $"{Jt65Pfx[rng.Next(Jt65Pfx.Length)]}/{RandomCall(rng)}",
        1 => $"{RandomCall(rng)}/{Jt65Sfx[rng.Next(Jt65Sfx.Length)]}",
        _ => RandomCall(rng),
    };

    private const string Jt65Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ +-./?";

    internal static string RandomJt65Message(Random rng)
    {
        string g = RandomJt65Grid(rng);
        string s = rng.Next(14) switch
        {
            0 => $"CQ {RandomJt65Call(rng)} {g}",
            1 => $"CQ {rng.Next(1000):000} {RandomCall(rng)} {RandomGrid4(rng)}",
            2 => $"CQ DX {RandomCall(rng)} {RandomGrid4(rng)}",
            3 => $"CQ {(char)('A' + rng.Next(26))}{(char)('A' + rng.Next(26))} {RandomCall(rng)} {RandomGrid4(rng)}",
            4 => $"QRZ {RandomJt65Call(rng)} {g}",
            5 => $"DE {RandomJt65Call(rng)} {g}",
            6 => new[] { "RO", "RRR", "73" }[rng.Next(3)],
            7 => new string(Enumerable.Range(0, rng.Next(1, 23)).Select(_ => Jt65Alphabet[rng.Next(Jt65Alphabet.Length)]).ToArray()),
            8 => $"{RandomCall(rng)} {RandomCall(rng)} {g} OOO",
            9 => $"CQ {rng.Next(10)} {RandomCall(rng)} {RandomGrid4(rng)}",
            10 => $"{RandomCall(rng).ToLowerInvariant()}  {RandomCall(rng)}   {g}",
            _ => $"{RandomJt65Call(rng)} {RandomJt65Call(rng)} {g}",
        };
        return s.Length > 22 ? s[..22] : s;
    }

    /// <summary>packmsg/unpackmsg, Reed-Solomon, interleave, Gray e gen65 al bit contro la DLL.</summary>
    private static int TestJt65Tx(Random rng, int n)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        var types = new int[8];
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        var da = new int[12]; var db = new int[12];
        var sa = new int[63]; var sb = new int[63];
        var ta = new int[126]; var tb = new int[126];
        for (int q = 0; q < n; q++)
        {
            string msg = RandomJt65Message(rng);
            // packmsg
            Jt65Message.PackMsg(msg, da, out int ita);
            WsjtxReference.PackMsg(msg, db, out int itb);
            cases++;
            if (ita != itb || !da.AsSpan().SequenceEqual(db)) { Fail($"packmsg '{msg}': {ita} [{string.Join(",", da)}] vs {itb} [{string.Join(",", db)}]"); continue; }
            // unpackmsg
            string ua = Jt65Message.UnpackMsg(da), ub = WsjtxReference.UnpackMsg(db);
            cases++;
            if (ua != ub) Fail($"unpackmsg '{msg}': '{ua}' vs '{ub}'");
            // Reed-Solomon
            Jt65Codec.RsEncode(da, sa);
            WsjtxReference.RsEncode(db, sb);
            cases++;
            if (!sa.AsSpan().SequenceEqual(sb)) Fail($"rs_encode '{msg}'");
            // gen65
            Array.Clear(ta); Array.Clear(tb);
            Jt65Codec.Gen65(msg, ta, out string ma, out int ga);
            string mb = WsjtxReference.Gen65(msg, tb, out int gb);
            cases++;
            types[Math.Clamp(ga, 0, 7)]++;
            if (ma != mb || ga != gb || !ta.AsSpan().SequenceEqual(tb)) Fail($"gen65 '{msg}': '{ma}' {ga} vs '{mb}' {gb}");
        }

        // unpackmsg su parole casuali (tutti i 72 bit)
        for (int q = 0; q < n; q++)
        {
            for (int i = 0; i < 12; i++) da[i] = rng.Next(64);
            if (rng.Next(3) == 0) da[9] &= 0x37;          // anche ng < 32768 (non testo)
            cases++;
            string ua = Jt65Message.UnpackMsg(da), ub = WsjtxReference.UnpackMsg(da);
            if (ua != ub) Fail($"unpackmsg [{string.Join(",", da)}]: '{ua}' vs '{ub}'");
        }

        // interleave63 / Gray (ida e ritorno)
        for (int q = 0; q < 200; q++)
        {
            for (int i = 0; i < 63; i++) sa[i] = sb[i] = rng.Next(64);
            Jt65Codec.Interleave63(sa, 1); Jt65Codec.GrayCode65(sa, 1);
            Jt65Codec.GrayCode65(sa, -1); Jt65Codec.Interleave63(sa, -1);
            cases++;
            if (!sa.AsSpan().SequenceEqual(sb)) Fail("interleave/gray");
        }

        Console.WriteLine($"JT65 tx: {cases} casi, tipi 1..7 = [{string.Join(" ", types[1..])}], {fails} differenze ({sw.ElapsedMilliseconds} ms)");
        return fails;
    }

    /// <summary>Messaggio JT65 realistico (standard, con prefisso, testo libero).</summary>
    private static string RandomJt65Traffic(Random rng) => rng.Next(10) switch
    {
        0 => $"CQ {RandomCall(rng)} {RandomGrid4(rng)}",
        1 => $"{RandomCall(rng)} {RandomCall(rng)} -{rng.Next(1, 31):00}",
        2 => $"{RandomCall(rng)} {RandomCall(rng)} R-{rng.Next(1, 31):00}",
        3 => $"{RandomCall(rng)} {RandomCall(rng)} RRR",
        4 => $"{RandomCall(rng)} {RandomCall(rng)} 73",
        5 => $"CQ {RandomJt65Call(rng)} {RandomGrid4(rng)}",
        6 => new string(Enumerable.Range(0, 13).Select(_ => Jt65Alphabet[rng.Next(Jt65Alphabet.Length)]).ToArray()).Trim() is { Length: > 0 } t ? t : "TNX 73 GL",
        _ => $"{RandomCall(rng)} {RandomCall(rng)} {RandomGrid4(rng)}",
    };

    /// <summary>
    /// Un periodo JT65 di 60 s a 12 kHz: nsig segnali (sottomodo dato) con SNR (in 2500 Hz), DT, deriva,
    /// frequenze distanziate, piu' rumore gaussiano. Restituisce anche i messaggi attesi.
    /// </summary>
    internal static (short[] wave, List<string> msgs) Jt65Period(Random rng, int nsig, int submode = 0, float snrMin = -26, float snrMax = -8)
    {
        const int n = 60 * 12000;
        const float sigma = 300f;
        var x = new double[n];
        var msgs = new List<string>();
        var used = new List<float>();
        int mode65 = 1 << submode;
        float bw = 66 * 2.6917f * mode65 + 30;
        var itone = new int[126];
        for (int s = 0; s < nsig; s++)
        {
            float f0 = 0;
            for (int tries = 0; tries < 50; tries++)
            {
                f0 = 300 + (float)rng.NextDouble() * (2400 - bw);
                if (used.All(u => MathF.Abs(u - f0) > bw)) break;
                f0 = -1;
            }
            if (f0 < 0) continue;
            used.Add(f0);
            string msg = RandomJt65Traffic(rng);
            Jt65Codec.Gen65(msg, itone, out string sent, out int itype);
            if (itype == 7) continue;
            msgs.Add(sent.TrimEnd());
            float snr = snrMin + (float)rng.NextDouble() * (snrMax - snrMin);
            double amp = Math.Sqrt(2 * sigma * sigma * 2500.0 / 6000.0 * Math.Pow(10, snr / 10.0));
            double dt = -0.8 + rng.NextDouble() * 2.6;
            double drift = rng.Next(3) == 0 ? (rng.NextDouble() - 0.5) * 4 : 0;   // Hz/min
            double tsym = 4096.0 / 11025.0;
            double phi = rng.NextDouble() * 2 * Math.PI;
            double t0 = 1.0 + dt;
            int i0 = (int)Math.Max(0, t0 * 12000);
            int i1 = (int)Math.Min(n, (t0 + 126 * tsym) * 12000);
            for (int i = i0; i < i1; i++)
            {
                double t = i / 12000.0 - t0;
                int k = (int)(t / tsym);
                if (k < 0 || k >= 126) continue;
                double f = f0 + itone[k] * 2.6917 * mode65 + drift * (t - 23.4) / 60.0;
                phi += 2 * Math.PI * f / 12000.0;
                x[i] += amp * Math.Sin(phi);
            }
        }
        var w = new short[n];
        for (int i = 0; i < n; i++) w[i] = (short)Math.Clamp(Math.Round(x[i] + Gauss(rng, sigma)), -32767, 32767);
        return (w, msgs);
    }

    /// <summary>
    /// Ricezione JT65 contro la DLL: extract (demod64a, Reed-Solomon soft di Franke-Taylor), symspec65,
    /// sync65, decode65a, subtract65 e jt65_decode completo su periodi simulati.
    /// </summary>
    private static int TestJt65Rx(Random rng, int nper, bool verbose)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 20) Console.WriteLine("  " + what); }
        using var dec = new Jt65Decoder();

        // 1) extract su spettri s3(64,63) sintetici
        var dgen = new int[12]; var sent = new int[63];
        var s3 = new float[64 * 63]; var s3b = new float[64 * 63];
        int nftOk = 0, hard = 0;
        var pa = new int[10]; var ca = new int[63]; var s1d = new float[512 * 126];
        for (int q = 0; q < 300; q++)
        {
            Jt65Message.PackMsg(RandomJt65Traffic(rng), dgen, out _);
            Jt65Codec.RsEncode(dgen, sent);
            Jt65Codec.Interleave63(sent, 1);
            Jt65Codec.GrayCode65(sent, 1);
            float sig = 1.5f + 6f * (float)rng.NextDouble();
            for (int j = 0; j < 63; j++)
                for (int i = 0; i < 64; i++)
                {
                    float re = Gauss(rng, 1f), im = Gauss(rng, 1f);
                    if (i == sent[j] && rng.Next(10) > 0) re += sig;
                    s3[i + 64 * j] = re * re + im * im;
                }
            if (q % 50 == 7) for (int j = 0; j < 63; j++) s3[17 + 64 * j] += 40f;   // "birdie"
            Array.Copy(s3, s3b, s3.Length);
            int ntr = q % 3 == 0 ? 100 : 1000;
            string da = dec.Extract(s3, 0, ntr, 0, out int nca, out bool lta, out int nfa, out float qa);
            string db = WsjtxReference.Jt65Extract(s3b, 0, 1, ntr, 0, 3, 1, out int ncb, out _, out bool ltb, out int nfb, out float qb);
            WsjtxReference.Jt65State(pa, s1d, ca);
            cases++;
            if (da != db || nca != ncb || lta != ltb || nfa != nfb || qa != qb || !pa.AsSpan().SequenceEqual(dec.Param)
                || (nfa > 0 && !ca.AsSpan().SequenceEqual(dec.Correct)))
                Fail($"extract #{q}: '{da.TrimEnd()}' nft={nfa} q={qa} p=[{string.Join(",", dec.Param)}] vs '{db.TrimEnd()}' nft={nfb} q={qb} p=[{string.Join(",", pa)}]");
            if (nfa == 1) { nftOk++; if (dec.Param[0] == 0) hard++; }
        }
        Console.WriteLine($"  extract: 300 casi, {nftOk} decodificati ({hard} senza erasure)");

        // 2) periodi simulati: stadi e decoder completo
        var o = new Jt65Options();
        int nmsg = 0, nfound = 0, ndec = 0;
        var savgA = new float[3413]; var savgB = new float[3413];
        var ssA = new float[552 * 3413]; var ssB = new float[552 * 3413];
        var caA = new float[1200]; var caB = new float[1200];
        double tCs = 0, tRef = 0;
        for (int p = 0; p < nper; p++)
        {
            int nsig = rng.Next(0, 7);
            int sub = p % 4 == 3 ? 1 + p / 4 % 2 : 0;
            o = o with { SubMode = sub };
            var (wave, msgs) = Jt65Period(rng, nsig, sub);
            nmsg += msgs.Count;
            var dd = new float[Jt65Decoder.NZMax];
            for (int i = 0; i < Jt65Decoder.NptsDecode; i++) dd[i] = wave[i];

            if (p < 3)
            {
                // symspec65 + sync65
                int nqA = dec.TestSymspec(dd, Jt65Decoder.NptsDecode, savgA, ssA);
                int nqB = WsjtxReference.Jt65Symspec(dd.AsSpan(0, Jt65Decoder.NptsDecode), savgB, ssB);
                cases++;
                if (nqA != nqB || !savgA.AsSpan().SequenceEqual(savgB) || !ssA.AsSpan().SequenceEqual(ssB))
                {
                    int k = 0; while (k < savgA.Length && savgA[k] == savgB[k]) k++;
                    int m = 0; while (m < ssA.Length && ssA[m] == ssB[m]) m++;
                    Fail($"symspec65 periodo {p}: nq {nqA}/{nqB}, savg diff a {k}, ss diff a {m}");
                }
                foreach (bool rob in new[] { false, true })
                {
                    int ncA = dec.TestSync65(o.Nfa, o.Nfb, nqA, rob, 2.0f, caA);
                    int ncB = WsjtxReference.Jt65Sync65(o.Nfa, o.Nfb, 20, nqB, rob, false, 2.0f, caB);
                    cases++;
                    if (ncA != ncB || !caA.AsSpan(0, 4 * ncA).SequenceEqual(caB.AsSpan(0, 4 * ncB)))
                        Fail($"sync65 periodo {p} robust={rob}: {ncA} vs {ncB} candidati");
                }
            }

            var t0 = Stopwatch.GetTimestamp();
            var ra = dec.Decode(wave, o, 1200 + p);
            tCs += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            t0 = Stopwatch.GetTimestamp();
            var rb = WsjtxReference.Jt65DecodeRef(wave, o, 1200 + p);
            tRef += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            cases++;
            ndec += rb.Count;
            bool same = ra.Count == rb.Count;
            for (int i = 0; same && i < ra.Count; i++)
            {
                var x = ra[i]; var y = rb[i];
                same = x.Sync == y.Sync && x.Snr == y.Snr && x.Dt == y.Dt && x.Freq == y.Freq && x.Drift == y.Drift && x.Flip == y.Flip
                    && x.Width == y.Width && x.Message == y.Message && x.Ft == y.Ft && x.Qual == y.Qual && x.Smo == y.Smo && x.Sum == y.Sum;
            }
            if (!same)
            {
                Fail($"periodo {p}: C# {ra.Count} decodifiche, DLL {rb.Count}");
                if (fails <= 20)
                {
                    foreach (var x in ra) Console.WriteLine($"     C#  {x.Sync,7:F3} {x.Snr,4} {x.Dt,6:F3} {x.Freq,5} {x.Drift,3} q={x.Qual} {x.Message}");
                    foreach (var y in rb) Console.WriteLine($"     DLL {y.Sync,7:F3} {y.Snr,4} {y.Dt,6:F3} {y.Freq,5} {y.Drift,3} q={y.Qual} {y.Message}");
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
        Report("JT65 ricezione (extract, symspec65, sync65, jt65_decode) contro la DLL", cases, fails, sw);
        return fails;
    }
    /// <summary>
    /// JT65 trasmissione e tempo reale: Ft8Encoder in JT65 (toni = gen65 della DLL), onda del Modulator
    /// (contro una sintesi indipendente), periodi trasmessi con Ft8Encoder e rumore decodificati da
    /// Ft8RealtimeDecoder in flusso, da Jt65Decoder sui periodi e da jt65_decode della DLL: tutto identico.
    /// </summary>
    private static int TestJt65Realtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        // 1) codifica (A, B, C)
        var tb = new int[126];
        for (int i = 0; i < 300; i++)
        {
            int sub = i % 3;
            var enc0 = new Ft8Encoder(DigitalMode.Jt65, 0, sub);
            string m = i % 10 == 9 ? new[] { "RO", "RRR", "73" }[rng.Next(3)] : RandomJt65Traffic(rng);
            var tx = enc0.Encode(m);
            string sb = WsjtxReference.Gen65(m, tb, out int itb);
            cases++;
            if (!tx.IsValid || !tx.Tones.AsSpan().SequenceEqual(tb) || tx.Sent != sb.TrimEnd() || tx.I3 != itb || tx.TrPeriod != 60 || tx.SubMode != sub
                || tx.Bits.Length != (itb == 7 ? 0 : 72))
                Fail($"Encode '{m}': '{tx.Sent}' tipo {tx.I3} vs gen65 '{sb.TrimEnd()}' tipo {itb}");
        }

        // 2) onda: contro una sintesi indipendente (fase continua, Math.Sin), a 12 e 48 kHz
        var enc = new Ft8Encoder(DigitalMode.Jt65);
        var t1 = enc.Encode("CQ IU4QRW JN54");
        foreach (int fs in new[] { 12000, 48000 })
        {
            int sub = rng.Next(3);
            float f0 = 1000 + rng.Next(500);
            var w = Ft8Encoder.SynthesizeJt65(t1.Tones, sub, f0, fs);
            double fps = fs == 48000 ? 4.0 * (4096.0 * 12000.0 / 11025.0) : 4096.0 * fs / 11025.0;
            uint i0 = (uint)((126 - 0.017) * fps), i1 = (uint)(126 * fps);
            double phi = 0, err = 0;
            for (uint i = 0; i <= i0; i++)
            {
                int s = (int)(i / fps);
                phi += 2 * Math.PI * (f0 + t1.Tones[s] * (1 << sub) * 11025.0 / 4096.0) / fs;
                err = Math.Max(err, Math.Abs(w[i] - Math.Sin(phi)));
            }
            cases++;
            if (w.Length != i1 || err > 1e-4) Fail($"SynthesizeJt65 {fs} Hz: {w.Length} campioni (attesi {i1}), errore {err:E1}");
            var pcm = Ft8Encoder.SynthesizeJt65Pcm16(t1.Tones, sub, f0, fs);
            cases++;
            int bad = 0;
            for (int i = 0; i < pcm.Length; i++) if (Math.Abs(pcm[i] - 32767.0 * w[i]) > 0.51) bad++;
            if (bad > 0) Fail($"SynthesizeJt65Pcm16 {fs} Hz: {bad} campioni fuori di mezzo passo");
        }

        // 3) periodi trasmessi con Ft8Encoder (12 kHz, audio a 1 s come il modulatore): flusso, periodi, DLL
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        const int per = 60 * 12000;
        var periods = new List<short[]>();
        var sentList = new List<List<(string m, float f)>>();
        int sent = 0, found = 0;
        for (int p = 0; p < nper; p++)
        {
            var acc = new double[per];
            for (int i = 0; i < per; i++) acc[i] = 300 * Gauss(rng);
            var sl = new List<(string, float)>();
            for (int s = 0; s < 4; s++)
            {
                var m = enc.Encode(RandomJt65Traffic(rng));
                if (!m.IsValid || m.I3 == 7) continue;
                float f0 = 400 + 450 * s + rng.Next(100);
                double snr = -22 + rng.NextDouble() * 12;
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
        var dopt = new Ft8DecodeOptions { Depth = 3, MinFrequencyHz = 200, MaxFrequencyHz = 2700, RxFrequencyHz = 1270 };
        var got = new List<(DateTime, Jt65Decode)>();
        using (var rt = new Ft8RealtimeDecoder(dopt, mode: DigitalMode.Jt65))
        {
            rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Jt65!.Value)); };
            for (int p = 0; p < nper; p++)
                for (int i = 0; i < per; i += 600)
                    rt.Write(periods[p].AsSpan(i, 600), t0.AddSeconds(60 * p + i / 12000.0));
            rt.Flush();
            rt.WaitIdle();
            cases++;
            if (rt.TrPeriod != 60 || rt.FinalStage != 174) Fail($"tempo reale: T/R {rt.TrPeriod}, passaggio {rt.FinalStage}");
        }
        using var dec = new Jt65Decoder();
        var opt = Ft8RealtimeDecoder.MergeJt65Options(dopt, new Jt65Options());
        for (int p = 0; p < nper; p++)
        {
            var st = t0.AddSeconds(60 * p);
            var cut = new short[per];
            periods[p].AsSpan(0, 174 * 3456).CopyTo(cut);
            int nutc = st.Hour * 100 + st.Minute;
            var want = dec.Decode(cut, opt, nutc);
            var mine = got.Where(g => g.Item1 == st).Select(g => g.Item2).ToList();
            var b = WsjtxReference.Jt65DecodeRef(cut, opt, nutc);
            cases++;
            bool same = mine.SequenceEqual(want) && want.Count == b.Count;
            for (int i = 0; same && i < want.Count; i++)
            {
                var x = want[i]; var y = b[i];
                same = x.Sync == y.Sync && x.Snr == y.Snr && x.Dt == y.Dt && x.Freq == y.Freq && x.Message == y.Message && x.Qual == y.Qual;
            }
            if (!same) Fail($"periodo {p}: flusso {mine.Count}, periodo {want.Count}, DLL {b.Count}");
            foreach (var (m, f0) in sentList[p])
            {
                sent++;
                var d = want.FirstOrDefault(d => d.Message.TrimEnd() == m);
                if (d.Message == null) continue;
                found++;
                cases++;
                if (Math.Abs(d.Freq - f0) > 2 || Math.Abs(d.Dt) > 0.2) Fail($"'{m}' a {f0} Hz: decodificato a {d.Freq} Hz, DT {d.Dt}");
            }
            if (o_verbose) foreach (var d in want) Console.WriteLine("     " + d.ConsoleLine(nutc));
        }
        cases++;
        if (found < sent * 9 / 10) Fail($"decodificati solo {found} segnali su {sent}");

        // 4) calendario e durata
        foreach (var (now, slot, expect) in new (double, Ft8Slot?, double)[] { (0, null, 0), (1.9, null, 0), (3.1, null, 60), (1, Ft8Slot.Odd, 60), (70, Ft8Slot.Even, 120) })
        {
            var r = Ft8Period.NextStart(t0.AddSeconds(now), slot, 2.0, DigitalMode.Jt65);
            cases++;
            if (r != t0.AddSeconds(expect)) Fail($"NextStart JT65 (+{now} s, {slot}): {r:HH:mm:ss}, atteso {t0.AddSeconds(expect):HH:mm:ss}");
        }
        cases++;
        if (Ft8Period.PeriodSeconds(DigitalMode.Jt65) != 60 || Ft8Period.TxAudioDelaySeconds(DigitalMode.Jt65) != 1.0
            || Math.Abs(Ft8Period.SignalSeconds(DigitalMode.Jt65) - 126 * 4096 / 11025.0) > 1e-9)
            Fail("Ft8Period JT65: periodo, ritardo o durata errati");
        Report($"JT65 trasmissione e tempo reale: {nper} periodi, {found}/{sent} segnali trasmessi decodificati, flusso = periodi = DLL", cases, fails, sw);
        return fails;
    }
}