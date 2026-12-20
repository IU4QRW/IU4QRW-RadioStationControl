using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;

/// <summary>Prove FT4 contro la DLL di WSJT-X.</summary>
internal static partial class SelfTest
{
    /// <summary>genft4, toni dai 77 bit e gen_ft4wave (complessa a 12 kHz, reale a 48 kHz) al bit.</summary>
    private static int TestFt4Tx(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, undefined = 0;

        // 1) genft4
        var calls = new (string my, string dx)[] { ("", ""), ("K1ABC", "W9XYZ"), ("IU4ABC", "YW18FIFA") };
        var msgs = Corpus.Concat(["  K1ABC W9XYZ EN37", "   CQ K1ABC FN42", "\0"]).Concat(Enumerable.Range(0, n).Select(_ => RandomMessage(rng))).ToList();
        Span<byte> ba = stackalloc byte[77], bb = stackalloc byte[77];
        Span<int> ta = stackalloc int[103], tb = stackalloc int[103];
        for (int k = 0; k < msgs.Count; k++)
        {
            if (k % 200 == 0)
            {
                var (my, dx) = calls[(k / 200) % calls.Length];
                cs.MyCall = my; cs.DxCall = dx;
                WsjtxReference.SetCalls(my, dx);
            }
            string sa = Ft4Tones.GenFt4(cs, msgs[k], ba, ta, out _, out _);
            string sb = WsjtxReference.GenFt4(msgs[k], bb, tb);
            cases++;
            if (cs.LastPackUndefined) { undefined++; continue; }
            if (sa != sb || !ba.SequenceEqual(bb) || !ta.SequenceEqual(tb))
                if (fails++ < 10) Console.WriteLine($"  genft4 '{msgs[k]}': C# '{sa.TrimEnd()}', WSJT '{sb.TrimEnd()}'");
        }

        // 2) toni da 77 bit casuali
        for (int q = 0; q < 200; q++)
        {
            for (int i = 0; i < 77; i++) ba[i] = (byte)rng.Next(2);
            Ft4Tones.FromMessageBits(ba, ta);
            WsjtxReference.Ft4TonesFromBits(ba, tb);
            cases++;
            if (!ta.SequenceEqual(tb) && fails++ < 10) Console.WriteLine("  get_ft4_tones_from_77bits diversi");
        }

        // 3) forme d'onda: complessa a 12000 Hz (sottrazione), reale a 48000 Hz (trasmissione)
        int waves = 0;
        for (int q = 0; q < 80; q++)
        {
            bool tx = q % 2 == 1;
            int fs = tx ? 48000 : 12000, nsps = tx ? 2304 : 576;
            var tones = Enumerable.Range(0, 103).Select(_ => rng.Next(4)).ToArray();
            float f0 = q % 5 == 0 ? rng.Next(100, 3000) : (float)(100 + rng.NextDouble() * 2900);
            int nwave = 105 * nsps;
            int bad = 0;
            if (tx)
            {
                var a = new float[nwave]; var b = new float[nwave];
                Ft8Decoder.Dsp.Ft4Wave.GenerateReal(tones, 103, nsps, fs, f0, a, nwave);
                WsjtxReference.GenFt4WaveReal(tones, 103, nsps, fs, f0, b, nwave);
                for (int i = 0; i < nwave; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) bad++;
            }
            else
            {
                var a = new float[2 * nwave]; var b = new float[2 * nwave];
                Ft8Decoder.Dsp.Ft4Wave.Generate(tones, 103, nsps, fs, f0, a, nwave);
                WsjtxReference.GenFt4Wave(tones, 103, nsps, fs, f0, b, nwave);
                for (int i = 0; i < 2 * nwave; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) bad++;
            }
            cases++; waves++;
            if (bad > 0 && fails++ < 10) Console.WriteLine($"  gen_ft4wave {(tx ? "reale 48 kHz" : "complessa 12 kHz")} f0={f0}: {bad} valori diversi");
        }

        Report($"FT4 trasmissione: genft4 ({msgs.Count} messaggi, {undefined} esclusi), toni da 77 bit e gen_ft4wave ({waves} forme d'onda) contro la DLL",
               cases, fails, sw);
        return fails;
    }

    /// <summary>Rumore gaussiano di deviazione sigma.</summary>
    private static float Gauss(Random rng, float sigma)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
    }

    /// <summary>
    /// FT4 in uso: flusso in tempo reale (stesse decodifiche della decodifica per periodi), catena
    /// di trasmissione (encoder, forma d'onda 48 kHz uguale a WSJT-X, tempi, ricezione) e un QSO
    /// FT4 completo tra due stazioni simulate con audio, rumore e decoder veri.
    /// </summary>
    private static int TestFt4Realtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        const int per = 90000;

        // 1) flusso continuo a blocchi di 50 ms contro la decodifica dei singoli periodi
        var gen = new MessagePacker77();
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var periods = new List<short[]>();
        for (int p = 0; p < nper; p++)
        {
            var (w, _) = Ft4Period(rng, 1 + rng.Next(8), gen, "");
            var full = new short[per];
            w.CopyTo(full, 0);
            for (int i = w.Length; i < per; i++) full[i] = (short)MathF.Round(Gauss(rng, 300));
            periods.Add(full);
        }
        var opts = new Ft8DecodeOptions { RxFrequencyHz = 1200, MyCall = "IU4QRW" };
        var got = new List<(DateTime, Ft8Decode)>();
        using (var rt = new Ft8RealtimeDecoder(opts, mode: DigitalMode.Ft4))
        {
            rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Decode)); };
            for (int p = 0; p < nper; p++)
                for (int i = 0; i < per; i += 600)
                    rt.Write(periods[p].AsSpan(i, 600), t0.AddSeconds(7.5 * p + i / 12000.0));
            rt.Flush();
            rt.WaitIdle();
        }
        using (var dec = new Ft8Decoder.Dsp.Ft4Decoder())
        {
            var want = new List<(DateTime, Ft8Decode)>();
            for (int p = 0; p < nper; p++)
                foreach (var d in dec.Decode(periods[p].AsSpan(0, Ft8Decoder.Dsp.Ft4Decoder.NMAX), Ft8RealtimeDecoder.Ft4Options(opts)))
                    want.Add((t0.AddSeconds(7.5 * p), d));
            cases++;
            if (!got.SequenceEqual(want)) Fail($"tempo reale FT4: {got.Count} decodifiche dal flusso, {want.Count} dai periodi");
            Console.WriteLine($"  flusso FT4: {nper} periodi da 7,5 s, {got.Count} decodifiche (attese {want.Count})");
        }

        // 2) calendario FT4
        foreach (var (now, slot, expect) in new (double, Ft8Slot?, double)[]
                 { (0.0, null, 0), (1.2, null, 0), (1.4, null, 7.5), (2.0, Ft8Slot.Odd, 7.5), (8.0, Ft8Slot.Even, 15), (8.7, Ft8Slot.Odd, 7.5), (9.0, Ft8Slot.Odd, 22.5) })
        {
            var r = Ft8Period.NextStart(t0.AddSeconds(now), slot, 1.0, DigitalMode.Ft4);
            cases++;
            if (r != t0.AddSeconds(expect)) Fail($"NextStart FT4 (+{now} s, {slot}): {r:HH:mm:ss.f}, atteso {t0.AddSeconds(expect):HH:mm:ss.f}");
        }
        cases++;
        if (Ft8Period.SlotOf(t0.AddSeconds(7.5), DigitalMode.Ft4) != Ft8Slot.Odd || Ft8Period.SlotOf(t0.AddSeconds(15), DigitalMode.Ft4) != Ft8Slot.Even)
            Fail("SlotOf FT4 errato");

        // 3) catena di trasmissione: encoder, onda a 48 kHz = WSJT-X, segnale a 0,3 s ricevuto con DT ~ -0,152 s
        var enc = new Ft8Encoder(DigitalMode.Ft4) { MyCall = "IU4QRW" };
        using (var dec = new Ft8Decoder.Dsp.Ft4Decoder())
            for (int q = 0; q < 20; q++)
            {
                string text = q % 2 == 0 ? $"CQ IU4QRW JN54" : $"K1ABC IU4QRW {rng.Next(-20, 10):+00;-00}";
                var m = enc.Encode(text);
                float f0 = rng.Next(300, 2700);
                var w48 = Ft8Encoder.Synthesize(DigitalMode.Ft4, m.Tones, f0);
                var refw = new float[w48.Length];
                WsjtxReference.GenFt4WaveReal(m.Tones, 103, 2304, 48000, f0, refw, refw.Length);
                cases++;
                if (!m.IsValid || m.Mode != DigitalMode.Ft4 || Diff(w48, refw) > 0) { Fail($"trasmissione FT4 '{text}': onda diversa da WSJT-X"); continue; }
                var w12 = Ft8Encoder.Synthesize(DigitalMode.Ft4, m.Tones, f0, 12000);
                var x = new short[Ft8Decoder.Dsp.Ft4Decoder.NMAX];
                int at = (int)(Ft8Period.TxAudioDelaySeconds(DigitalMode.Ft4) * 12000);
                for (int i = 0; i < x.Length; i++)
                {
                    float v = Gauss(rng, 300) + (i >= at && i - at < w12.Length ? 600 * w12[i - at] : 0);
                    x[i] = (short)Math.Clamp(MathF.Round(v), -32767, 32767);
                }
                var ds = dec.Decode(x, new Ft8Decoder.Dsp.Ft4DecodeOptions { NfQso = (int)f0 });
                cases++;
                if (ds.Count != 1 || ds[0].Message != m.Sent || MathF.Abs(ds[0].FrequencyHz - f0) > 2.5f || MathF.Abs(ds[0].Dt - (0.3f + 0.048f - 0.5f)) > 0.02f)
                    Fail($"ricezione FT4 '{m.Sent}' a {f0} Hz: {(ds.Count == 0 ? "nessuna decodifica" : string.Join("; ", ds.Select(d => $"{d.Message} {d.FrequencyHz:0.0} Hz DT {d.Dt:0.000}")))}");
            }

        // 4) QSO FT4 completo: A chiama CQ, B risponde; audio, rumore e decoder veri in ogni periodo
        int qsos = 0;
        for (int trial = 0; trial < 3; trial++)
        {
            var stations = new[]
            {
                (Seq: new Ft8QsoSequencer("IU4QRW", "JN54") { Mode = DigitalMode.Ft4, TxFrequencyHz = 1000 }, Enc: new Ft8Encoder(DigitalMode.Ft4) { MyCall = "IU4QRW" }, Dec: new Ft8Decoder.Dsp.Ft4Decoder(), Logs: new List<Ft8QsoLog>()),
                (Seq: new Ft8QsoSequencer("DL1ABC", "JO62") { Mode = DigitalMode.Ft4, TxFrequencyHz = 1800 }, Enc: new Ft8Encoder(DigitalMode.Ft4) { MyCall = "DL1ABC" }, Dec: new Ft8Decoder.Dsp.Ft4Decoder(), Logs: new List<Ft8QsoLog>()),
            };
            foreach (var s in stations) { var l = s.Logs; s.Seq.QsoLogged += l.Add; }
            stations[0].Seq.CallCq(Ft8Slot.Even);
            stations[0].Seq.ContinueCq = false;
            stations[1].Seq.Call("IU4QRW");
            var trace = new List<string>();
            for (int k = 0; k < 24; k++)
            {
                var start = t0.AddSeconds(7.5 * k);
                var x = new float[Ft8Decoder.Dsp.Ft4Decoder.NMAX];
                for (int i = 0; i < x.Length; i++) x[i] = Gauss(rng, 300);
                var transmitting = new bool[2];
                for (int s = 0; s < 2; s++)
                {
                    var st = stations[s];
                    var req = st.Seq.Next(start);
                    if (req == null) continue;
                    if (req.Slot != Ft8Period.SlotOf(start, DigitalMode.Ft4)) Fail("QSO FT4: trasmissione nel periodo sbagliato");
                    st.Enc.DxCall = st.Seq.DxCall ?? "";
                    var m = st.Enc.Encode(req.Message);
                    trace.Add($"{start:HHmmss.f} {(s == 0 ? "A" : "B")} {req.Step} {m.Sent}");
                    var w = Ft8Encoder.Synthesize(DigitalMode.Ft4, m.Tones, st.Seq.TxFrequencyHz, 12000);
                    int at = 3600 + rng.Next(-300, 300);
                    float amp = 300 * (0.3f + (float)rng.NextDouble());
                    for (int i = 0; i < w.Length && at + i < x.Length; i++) x[at + i] += amp * w[i];
                    transmitting[s] = true;
                }
                var pcm = x.Select(v => (short)Math.Clamp(MathF.Round(v), -32767, 32767)).ToArray();
                for (int s = 0; s < 2; s++)
                {
                    if (transmitting[s]) continue;   // half duplex
                    var st = stations[s];
                    var o = new Ft8Decoder.Dsp.Ft4DecodeOptions
                    {
                        MyCall = st.Seq.MyCall, HisCall = st.Seq.DxCall ?? "", QsoProgress = st.Seq.QsoProgress,
                        NfQso = (int)Math.Round(st.Seq.DxFrequencyHz ?? st.Seq.TxFrequencyHz),
                    };
                    foreach (var d in st.Dec.Decode(pcm, o)) st.Seq.OnDecode(start, d);
                }
                if (stations[0].Logs.Count > 0 && stations[1].Logs.Count > 0 && stations[1].Seq.State == Ft8QsoState.Idle) break;
            }
            foreach (var s in stations) s.Dec.Dispose();
            cases++;
            var (la, lb) = (stations[0].Logs, stations[1].Logs);
            bool ok = la.Count == 1 && lb.Count == 1 && la[0].DxCall == "DL1ABC" && lb[0].DxCall == "IU4QRW"
                      && la[0].ReportReceived == lb[0].ReportSent && lb[0].ReportReceived == la[0].ReportSent
                      && trace.Any(t => t.EndsWith("RR73"));
            if (ok) qsos++;
            else
            {
                Fail($"QSO FT4 simulato {trial}: log A {la.Count}, B {lb.Count}");
                foreach (var t in trace) Console.WriteLine("     " + t);
            }
            if (trial == 0 && ok) foreach (var t in trace) Console.WriteLine("     " + t);
        }
        Report($"FT4 in uso: flusso in tempo reale, calendario 7,5 s, trasmissione e {qsos}/3 QSO simulati con decoder veri", cases, fails, sw);
        return fails;
    }

    private static readonly string[] Ft4Calls = ["K1ABC", "W9XYZ", "IU4QRW", "DL1ABC", "JA1XYZ", "VK2AB", "G4ABC", "PY2XX", "OH8XYZ", "EA3ABC", "KA1ZZZ", "I0ABC"];

    /// <summary>Periodo FT4 simulato: nsig segnali a frequenze e DT casuali, rumore gaussiano.</summary>
    private static (short[] wave, List<string> msgs) Ft4Period(Random rng, int nsig, MessagePacker77 cs, string myCall)
    {
        const int nmax = Ft8Decoder.Dsp.Ft4Decoder.NMAX;
        var x = new float[nmax];
        var msgs = new List<string>();
        const float sigma = 300f;
        for (int i = 0; i < nmax; i++)
        {
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            x[i] = (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
        }
        Span<byte> bits = stackalloc byte[77];
        var tones = new int[103];
        for (int k = 0; k < nsig; k++)
        {
            string a = Ft4Calls[rng.Next(Ft4Calls.Length)], b = Ft4Calls[rng.Next(Ft4Calls.Length)];
            if (a == b) b = "N0CALL";
            if (rng.Next(4) == 0 && myCall.Length > 0) a = myCall;
            string m = rng.Next(5) switch
            {
                0 => $"CQ {b} FN{rng.Next(10)}{rng.Next(10)}",
                1 => $"{a} {b} JN{rng.Next(10)}{rng.Next(10)}",
                2 => $"{a} {b} {rng.Next(-24, 10):+00;-00}",
                3 => $"{a} {b} R{rng.Next(-24, 10):+00;-00}",
                _ => $"{a} {b} {(rng.Next(2) == 0 ? "RR73" : "73")}",
            };
            Ft4Tones.GenFt4(cs, m, bits, tones, out _, out _);
            msgs.Add(m);
            float f0 = 300 + (float)rng.NextDouble() * 2500;
            float dt = -0.2f + (float)rng.NextDouble() * 0.9f;
            float snr = -18 + (float)rng.NextDouble() * 20;
            // SNR WSJT-X in 2500 Hz: A^2/2 / (sigma^2 * 2500/6000)
            float amp = (float)(Math.Sqrt(2 * sigma * sigma * 2500.0 / 6000.0) * Math.Pow(10, snr / 20.0));
            int nw = 105 * 576;
            var w = new float[nw];
            Ft8Decoder.Dsp.Ft4Wave.GenerateReal(tones, 103, 576, 12000f, f0, w, nw);
            int start = (int)((0.5f + dt) * 12000) - 576;
            for (int i = 0; i < nw; i++)
            {
                int j = start + i;
                if (j >= 0 && j < nmax) x[j] += amp * w[i];
            }
        }
        var s = new short[nmax];
        for (int i = 0; i < nmax; i++) s[i] = (short)Math.Clamp(MathF.Round(x[i]), -32767, 32767);
        return (s, msgs);
    }

    private static int Diff(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int bad = 0;
        for (int i = 0; i < a.Length; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) bad++;
        return bad;
    }

    /// <summary>Decoder FT4: stadi (candidati, downsample, sync4d, metriche, sottrazione) e decodifica completa.</summary>
    private static int TestFt4Rx(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, ndecC = 0, ndecW = 0, nsent = 0;
        const int nmax = Ft8Decoder.Dsp.Ft4Decoder.NMAX;
        var gen = new MessagePacker77();
        using var dec = new Ft8Decoder.Dsp.Ft4Decoder();
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        for (int p = 0; p < nper; p++)
        {
            string my = p % 3 == 0 ? "" : "IU4QRW", his = p % 3 == 2 ? Ft4Calls[rng.Next(Ft4Calls.Length)] : "";
            var (wave, msgs) = Ft4Period(rng, 1 + rng.Next(12), gen, my);
            nsent += msgs.Count;
            var dd = new float[nmax];
            for (int i = 0; i < nmax; i++) dd[i] = wave[i];

            // getcandidates4
            float fa = 200, fb = 4000;
            int nfqso = 500 + rng.Next(2000);
            var savgA = new float[1152]; var sbA = new float[1152]; var candA = new float[400];
            var savgB = new float[1152]; var sbB = new float[1152]; var candB = new float[400];
            int na = dec.GetCandidates4(dd, fa, fb, 1.18f, nfqso, 200, savgA, candA, sbA);
            int nb = WsjtxReference.GetCandidates4(dd, fa, fb, 1.18f, nfqso, 200, savgB, candB, sbB);
            cases++;
            int nfa = 38, nfb = (int)(fb / (12000f / 2304));
            if (na != nb || Diff(candA, candB) > 0 || Diff(savgA, savgB) > 0 || Diff(sbA.AsSpan(nfa - 1, nfb - nfa + 1), sbB.AsSpan(nfa - 1, nfb - nfa + 1)) > 0)
                Fail($"getcandidates4 periodo {p}: ncand {na}/{nb}, cand {Diff(candA, candB)}, savg {Diff(savgA, savgB)}, sbase {Diff(sbA.AsSpan(nfa - 1, nfb - nfa + 1), sbB.AsSpan(nfa - 1, nfb - nfa + 1))}");

            // ft4_downsample, sync4d, get_ft4_bitmetrics su alcuni candidati
            var cA = new float[2 * 4032]; var cB = new float[2 * 4032];
            for (int k = 0; k < Math.Min(na, 6); k++)
            {
                float f0 = candA[2 * k] + rng.Next(-3, 4);
                dec.Downsample(dd, k == 0, f0, cA);
                WsjtxReference.Ft4Downsample(dd, k == 0, f0, cB);
                cases++;
                if (Diff(cA, cB) > 0) { Fail($"ft4_downsample f0={f0}: {Diff(cA, cB)} valori diversi"); continue; }
                for (int q = 0; q < 40; q++)
                {
                    int i0 = rng.Next(-360, 1030);
                    int idf = rng.Next(-16, 17);
                    var tw = Ft8Decoder.Dsp.Ft4Decoder.Twk(idf);
                    float sa = Ft8Decoder.Dsp.Ft4Decoder.Sync4d(cA, i0, tw);
                    float sb = WsjtxReference.Sync4d(cB, i0, tw, 1);
                    cases++;
                    if (BitConverter.SingleToInt32Bits(sa) != BitConverter.SingleToInt32Bits(sb)) Fail($"sync4d i0={i0} idf={idf}: {sa} / {sb}");
                }
                int ib = rng.Next(-300, 900);
                var cd = new float[2 * 3296];
                if (ib >= 0) Array.Copy(cA, 2 * ib, cd, 0, 2 * Math.Min(3296, 4032 - ib));
                else Array.Copy(cA, 0, cd, -2 * ib, 2 * (3296 + 2 * ib));
                var bmA = new float[618]; var bmB = new float[618];
                bool badA = dec.Bitmetrics(cd, bmA), badB = WsjtxReference.Ft4Bitmetrics(cd, bmB);
                cases++;
                if (badA != badB || (!badA && Diff(bmA, bmB) > 0)) Fail($"get_ft4_bitmetrics ib={ib}: bad {badA}/{badB}, {Diff(bmA, bmB)} diversi");
            }

            // subtractft4
            {
                var tones = Enumerable.Range(0, 103).Select(_ => rng.Next(4)).ToArray();
                float f0 = 300 + (float)rng.NextDouble() * 2500, dt = (rng.Next(-340, 1000)) / 666.67f;
                var a = (float[])dd.Clone(); var b = (float[])dd.Clone();
                dec.Subtract(a, tones, f0, dt);
                WsjtxReference.SubtractFt4(b, tones, f0, dt);
                cases++;
                if (Diff(a, b) > 0) Fail($"subtractft4 f0={f0} dt={dt}: {Diff(a, b)} campioni diversi");
            }

            // decodifica completa
            var opt = new Ft8Decoder.Dsp.Ft4DecodeOptions
            {
                NfQso = nfqso, Depth = p % 5 == 4 ? 1 + rng.Next(2) : 3, QsoProgress = rng.Next(6),
                MyCall = my, HisCall = his, ApCqOnly = p % 7 == 6,
            };
            var la = dec.Decode(wave, opt);
            var lb = WsjtxReference.Ft4Decode(wave, opt.NfQso, opt.Nfa, opt.Nfb, opt.Depth, opt.QsoProgress, opt.ApCqOnly, opt.Contest, my, his);
            cases++;
            ndecC += la.Count; ndecW += lb.Count;
            bool same = la.Count == lb.Count;
            for (int i = 0; same && i < la.Count; i++)
            {
                var (x, y) = (la[i], lb[i]);
                same = x.Message == y.Message && x.Snr == y.Snr && x.ApType == y.ApType
                    && BitConverter.SingleToInt32Bits(x.Dt) == BitConverter.SingleToInt32Bits(y.Dt)
                    && BitConverter.SingleToInt32Bits(x.FrequencyHz) == BitConverter.SingleToInt32Bits(y.FrequencyHz)
                    && BitConverter.SingleToInt32Bits(x.Sync) == BitConverter.SingleToInt32Bits(y.Sync)
                    && BitConverter.SingleToInt32Bits(x.Quality) == BitConverter.SingleToInt32Bits(y.Quality);
            }
            if (!same)
            {
                Fail($"ft4_decode periodo {p} (depth {opt.Depth}, qso {opt.QsoProgress}): C# {la.Count}, WSJT {lb.Count}");
                if (fails <= 3)
                {
                    foreach (var d in la) Console.WriteLine($"     C#   {d.Snr,4} {d.Dt,5:F2} {d.FrequencyHz,7:F1} {d.Sync:F3} a{d.ApType} q{d.Quality:F3} {d.Message}");
                    foreach (var d in lb) Console.WriteLine($"     WSJT {d.Snr,4} {d.Dt,5:F2} {d.FrequencyHz,7:F1} {d.Sync:F3} a{d.ApType} q{d.Quality:F3} {d.Message}");
                }
            }
        }
        Report($"FT4 ricezione: {nper} periodi, {nsent} segnali, decodificati C# {ndecC} / WSJT-X {ndecW}; stadi e decodifica contro la DLL",
               cases, fails, sw);
        return fails;
    }
}
