using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

/// <summary>Prove FST4/FST4W contro la DLL di WSJT-X.</summary>
internal static partial class SelfTest
{
    private static readonly int[] Fst4Periods = [15, 30, 60, 120, 300, 900, 1800];
    private static readonly int[] WsprPowers = [0, 3, 7, 10, 13, 17, 20, 23, 27, 30, 33, 37, 40, 43, 47, 50, 53, 57, 60];

    private static string RandomWsprMessage(Random rng) => rng.Next(4) switch
    {
        0 => $"{RandomCall(rng)} {RandomGrid4(rng)} {WsprPowers[rng.Next(WsprPowers.Length)]}",
        1 => $"PJ4/{RandomCall(rng)} {WsprPowers[rng.Next(WsprPowers.Length)]}",
        2 => $"<{RandomCall(rng)}> {RandomGrid4(rng)}{(char)('A' + rng.Next(24))}{(char)('A' + rng.Next(24))} {WsprPowers[rng.Next(WsprPowers.Length)]}",
        _ => $"{RandomCall(rng)}/{rng.Next(10)} {WsprPowers[rng.Next(WsprPowers.Length)]}",
    };

    private static string RandomGrid4(Random rng) => $"{(char)('A' + rng.Next(18))}{(char)('A' + rng.Next(18))}{rng.Next(10)}{rng.Next(10)}";

    private static bool SameBits(ReadOnlySpan<byte> a, ReadOnlySpan<sbyte> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static int Diff(float[] a, float[] b)
    {
        int bad = 0;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) bad++;
        return bad + Math.Abs(a.Length - b.Length);
    }

    /// <summary>CRC24, codifica LDPC(240,*), genfst4, gen_fst4wave e decodifica BP+OSD al bit.</summary>
    private static int TestFst4Tx(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, undefined = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        // 1) CRC24 e codifica
        var mb = new byte[101]; var ms = new sbyte[101];
        var ca = new byte[240]; var cb = new sbyte[240];
        for (int q = 0; q < 400; q++)
        {
            int len = q % 2 == 0 ? 101 : 74;
            for (int i = 0; i < len; i++) { mb[i] = (byte)rng.Next(2); ms[i] = (sbyte)mb[i]; }
            cases++;
            if (Crc24.Get(mb.AsSpan(0, len)) != WsjtxReference.Crc24(ms.AsSpan(0, len))) Fail($"crc24 len {len}");
            (len == 101 ? Ldpc240Code.C101 : Ldpc240Code.C74).Encode(mb.AsSpan(0, len), ca);
            WsjtxReference.Encode240(ms.AsSpan(0, len), cb);
            cases++;
            if (!SameBits(ca, cb)) Fail($"encode240_{len}");
        }

        // 2) genfst4 (FST4 e FST4W) e toni dai bit
        var calls = new (string my, string dx)[] { ("", ""), ("K1ABC", "W9XYZ"), ("IU4ABC", "YW18FIFA") };
        var msgs = Corpus.Concat(["K1ABC W9XYZ RR73", "CQ K1ABC FN42", "K1ABC FN42 37", "PJ4/K1ABC 37", "<PJ4/K1ABC> FN42AB 37",
                "  K1ABC W9XYZ EN37", "   CQ IU4QRW JN54", "\0"])
            .Concat(Enumerable.Range(0, n).Select(_ => rng.Next(3) == 0 ? RandomWsprMessage(rng) : RandomMessage(rng))).ToList();
        var ta = new int[160]; var tb = new int[160];
        var ba = new byte[101]; var bb = new sbyte[101];
        for (int k = 0; k < msgs.Count; k++)
        {
            if (k % 200 == 0)
            {
                var (my, dx) = calls[(k / 200) % calls.Length];
                cs.MyCall = my; cs.DxCall = dx;
                WsjtxReference.SetCalls(my, dx);
            }
            int wa = k % 3 == 0 ? 1 : 0, wb = wa;
            Array.Clear(ta); Array.Clear(tb); Array.Clear(ba); Array.Clear(bb);
            string sa = Fst4Tones.GenFst4(cs, msgs[k], false, ba, ta, ref wa);
            cases++;
            if (cs.LastPackUndefined || Fst4Tones.LastC77NotBinary) { undefined++; continue; }
            string sb = WsjtxReference.GenFst4(msgs[k], false, bb, tb, ref wb);
            if (sa != sb || wa != wb || !ta.AsSpan().SequenceEqual(tb) || !SameBits(ba, bb))
                Fail($"genfst4 '{msgs[k]}' w={k % 3 == 0}: C# '{sa.TrimEnd()}' iwspr={wa}, WSJT '{sb.TrimEnd()}' iwspr={wb}");
        }
        for (int q = 0; q < 100; q++)
        {
            int w = q % 2;
            for (int i = 0; i < 101; i++) { ba[i] = (byte)rng.Next(2); bb[i] = (sbyte)ba[i]; }
            Fst4Tones.TonesFromBits(ba, ta, w);
            WsjtxReference.Fst4TonesFromBits(bb, tb, w);
            cases++;
            if (!ta.AsSpan().SequenceEqual(tb)) Fail($"get_fst4_tones_from_bits iwspr={w}");
        }

        // 3) gen_fst4wave: 48 kHz reale (trasmissione) e 12 kHz complessa (ogni nsps sempre con la stessa
        //    frequenza di campionamento: gen_fst4wave ricalcola dt e tsym solo quando cambia nsps)
        int waves = 0;
        for (int q = 0; q < 24; q++)
        {
            int trp = Fst4Periods[q % 5];
            bool tx = q % 2 == 0;
            int nsps = Fst4DecodeOptions.NspsOf(trp) * (tx ? 4 : 1);
            float fs = tx ? 48000f : 12000f;
            int hmod = new[] { 1, 1, 2, 4 }[rng.Next(4)];
            var tones = Enumerable.Range(0, 160).Select(_ => rng.Next(4)).ToArray();
            float f0 = q % 3 == 0 ? rng.Next(300, 2500) : (float)(300 + rng.NextDouble() * 2200);
            int nwave = (160 + 2) * nsps;
            float[] a, b;
            if (tx)
            {
                a = new float[nwave]; b = new float[nwave];
                Fst4Wave.Generate(tones, nsps, nwave, fs, hmod, f0, default, a);
                WsjtxReference.GenFst4Wave(tones, nsps, fs, hmod, f0, b);
            }
            else
            {
                a = new float[2 * nwave]; b = new float[2 * nwave];
                Fst4Wave.Generate(tones, nsps, nwave, fs, hmod, f0, a, default);
                WsjtxReference.GenFst4WaveComplex(tones, nsps, fs, hmod, f0, b);
            }
            int bad = Diff(a, b);
            cases++; waves++;
            if (bad > 0) Fail($"gen_fst4wave T/R {trp} fs {fs} hmod {hmod} f0 {f0}: {bad} valori diversi");
        }

        // 4) decode240_101 / decode240_74 su LLR rumorosi, con e senza AP
        var dec = new Ldpc240Decoder();
        var llr = new float[240];
        var apA = new byte[240]; var apB = new sbyte[240];
        var m101a = new byte[101]; var m101b = new sbyte[101]; var m74a = new byte[74]; var m74b = new sbyte[74];
        var cwa = new byte[240]; var cwb = new sbyte[240];
        int okA = 0, okB = 0, osdA = 0;
        int q240 = Math.Max(60, n / 4);
        for (int q = 0; q < q240; q++)
        {
            bool c101 = q % 2 == 0;
            int k = c101 ? 101 : 74, kinfo = c101 ? 77 : 50;
            var msg = new byte[k];
            for (int i = 0; i < kinfo; i++) msg[i] = (byte)rng.Next(2);
            int crc = Crc24.Get(msg);
            for (int b2 = 0; b2 < 24; b2++) msg[kinfo + b2] = (byte)((crc >> (23 - b2)) & 1);
            var code = c101 ? Ldpc240Code.C101 : Ldpc240Code.C74;
            code.Encode(msg, ca);
            float a = (float)(q % 5 == 0 ? 0 : q % 3 == 0 ? 0.5 + rng.NextDouble() * 0.6 : 1.0 + rng.NextDouble() * 2.5);
            float sigma = (float)(q % 3 == 0 ? 1.2 + rng.NextDouble() : 0.8 + rng.NextDouble() * 0.9);
            for (int i = 0; i < 240; i++) llr[i] = (2 * ca[i] - 1) * a + Gauss(rng, sigma);
            Array.Clear(apA); Array.Clear(apB);
            if (c101 && q % 3 == 1)
            {
                int nap = new[] { 29, 58, 77 }[rng.Next(3)];
                for (int i = 0; i < nap; i++) { apA[i] = 1; apB[i] = 1; llr[i] = (2 * ca[i] - 1) * 3 * a; }
            }
            int keff, maxosd, norder;
            if (c101) { keff = 91; maxosd = new[] { 2, 2, 1, 0, -1, 3 }[rng.Next(6)]; norder = new[] { 3, 3, 2, 1, 4, 0 }[rng.Next(6)]; }
            else if (q % 4 == 1) { keff = 50; maxosd = 1; norder = 4; }
            else { keff = 66; maxosd = new[] { 2, 2, 1, 0 }[rng.Next(4)]; norder = new[] { 3, 3, 2, 1, 0 }[rng.Next(5)]; }
            Array.Clear(cwa); Array.Clear(cwb);
            LdpcResult r;
            int ntb, nhb; float dmb;
            if (c101)
            {
                Array.Clear(m101a); Array.Clear(m101b);
                r = dec.Decode(llr, keff, maxosd, norder, apA, m101a, cwa);
                WsjtxReference.Decode240(llr, keff, maxosd, norder, apB, m101b, cwb, out ntb, out nhb, out dmb);
            }
            else
            {
                Array.Clear(m74a); Array.Clear(m74b);
                r = dec.Decode(llr, keff, maxosd, norder, apA, m74a, cwa);
                WsjtxReference.Decode240(llr, keff, maxosd, norder, apB, m74b, cwb, out ntb, out nhb, out dmb);
            }
            cases++;
            if (r.HardErrors >= 0 && (c101 ? m101a.AsSpan().SequenceEqual(msg) : m74a.AsSpan().SequenceEqual(msg))) okA++;
            if (nhb >= 0) okB++;
            if (r.Type >= 2) osdA++;
            bool same = r.Type == ntb && r.HardErrors == nhb && SameBits(cwa, cwb) &&
                        (c101 ? SameBits(m101a, m101b) : SameBits(m74a, m74b)) &&
                        (r.HardErrors < 0 || BitConverter.SingleToInt32Bits(r.Dmin) == BitConverter.SingleToInt32Bits(dmb));
            if (!same) Fail($"decode240_{k} keff {keff} maxosd {maxosd} norder {norder}: C# t={r.Type} nh={r.HardErrors} dmin={r.Dmin}, WSJT t={ntb} nh={nhb} dmin={dmb}");
        }

        Report($"FST4 trasmissione e codec: CRC24, encode240_101/74, genfst4 ({msgs.Count} messaggi, {undefined} esclusi), " +
               $"gen_fst4wave ({waves}), decode240 ({q240} casi: {okB} parole di codice, {okA} messaggi giusti, {osdA} con OSD) contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>Periodo FST4/FST4W simulato come fst4sim (rumore gaussiano, guadagno 100): (messaggio, f0 del tono 0, dt, snr in 2500 Hz).</summary>
    private static short[] SimFst4(Random rng, MessagePacker77 cs, int trp, bool wspr,
        IEnumerable<(string Msg, float F0, float Dt, float Snr)> signals, int npts = 0)
    {
        int nmax = trp * 12000, nsps = Fst4DecodeOptions.NspsOf(trp);
        if (npts <= 0) npts = nmax;
        float baud = 12000f / nsps;
        var x = new float[nmax];
        for (int i = 0; i < nmax; i++) x[i] = Gauss(rng, 1f);
        var itone = new int[160];
        var bits = new byte[101];
        int nwave = (160 + 2) * nsps;
        var wave = new float[nwave];
        foreach (var (msg, f0, dt, snr) in signals)
        {
            int iw = wspr ? 1 : 0;
            Fst4Tones.GenFst4(cs, msg, false, bits, itone, ref iw);
            float sig = (float)(Math.Sqrt(2 * 2500.0 / 6000.0) * Math.Pow(10, 0.05 * snr));
            Fst4Wave.Generate(itone, nsps, nwave, 12000f, 1, f0 + 1.5f * baud, default, wave);
            int k = (int)Math.Round((dt + (trp == 15 ? 0.5 : 1.0)) * 12000);
            for (int i = 0; i < 160 * nsps + nsps / 4; i++)
            {
                int j = k + i;
                if (j >= 0 && j < nmax) x[j] += sig * wave[i];
            }
        }
        var w = new short[npts];
        for (int i = 0; i < Math.Min(npts, nmax); i++) w[i] = (short)Math.Clamp(MathF.Round(100f * x[i]), -32768, 32767);
        return w;
    }

    private static bool SameFst4(List<Fst4Decode> a, List<Fst4Decode> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var p = a[i]; var q = b[i];
            if (p.Snr != q.Snr || p.ApType != q.ApType || p.Message != q.Message ||
                BitConverter.SingleToInt32Bits(p.Dt) != BitConverter.SingleToInt32Bits(q.Dt) ||
                BitConverter.SingleToInt32Bits(p.FrequencyHz) != BitConverter.SingleToInt32Bits(q.FrequencyHz)) return false;
        }
        return true;
    }

    private static string Show(List<Fst4Decode> l) => string.Join(" | ", l.Select(d => $"{d.Snr} {d.Dt} {d.FrequencyHz} a{d.ApType} {d.Message}"));

    /// <summary>Decoder FST4/FST4W contro fst4_decode di WSJT-X: stadi e decodifica completa di periodi simulati.</summary>
    private static int TestFst4Rx(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, decodes = 0, apDecodes = 0, wsprDecodes = 0;
        long tCs = 0, tRef = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        WsjtxReference.ResetPackerTables();
        cs.CopyFrom(new MessagePacker77());
        using var dec = new Fst4Decoder(cs);
        var simPk = new MessagePacker77();

        // 1) stadi: blanker + FFT, candidati, baseline, sottocampionamento, sincronismo, metriche di bit
        foreach (int trp in new[] { 15, 60, 120 })
        {
            int nsps = Fst4DecodeOptions.NspsOf(trp);
            var (ndown, nfft1) = trp switch { 15 => (18, 180000), 30 => (42, 359856), 60 => (108, 720000), _ => (205, 1440000) };
            int nfft2 = nfft1 / ndown, nss = nsps / ndown;
            float fs2 = 12000f / ndown, baud = 12000f / nsps;
            var sigs = new List<(string, float, float, float)>
            {
                ("K1ABC W9XYZ EN37", 900f + rng.Next(300), (float)(rng.NextDouble() - 0.5), -12f),
                ("CQ IU4QRW JN54", 1500f + rng.Next(300), (float)(rng.NextDouble() - 0.5), -18f),
            };
            var iw = SimFst4(rng, simPk, trp, false, sigs);
            iw[rng.Next(iw.Length)] = -32768;
            for (int i = 0; i < 50; i++) iw[rng.Next(iw.Length)] = (short)(rng.Next(2) == 0 ? 32000 : -32000);
            int npct = rng.Next(2) == 0 ? 0 : rng.Next(1, 10);
            var wa = new short[nfft1]; var wb = new short[nfft1];
            Array.Copy(iw, wa, Math.Min(iw.Length, nfft1)); Array.Copy(iw, wb, Math.Min(iw.Length, nfft1));
            dec.EnsureBuffers(nfft1, nfft2);
            var bigA = dec.BigFftForTest(wa, nfft1, npct);
            var bigB = new float[nfft1 + 2];
            WsjtxReference.Fst4BigFft(wb, nfft1, 1, npct, bigB);
            cases++;
            int bad = Diff(bigA, bigB);
            if (bad > 0 || !wa.AsSpan().SequenceEqual(wb)) { Fail($"blanker+four2a T/R {trp} npct {npct}: {bad} diversi"); continue; }

            float fa = 700, fb = 2000;
            var candA = new float[1000]; var candB = new float[1000];
            int nca = dec.GetCandidates(bigB, nfft1, nsps, 1, 12000f, fa, fb, 500, 2100, 1.2f, candA);
            int ncb = WsjtxReference.Fst4Candidates(bigB, nfft1, nsps, 1, 12000f, fa, fb, 500, 2100, 1.2f, candB);
            cases++;
            if (nca != ncb || Diff(candA, candB) > 0)
            {
                Fail($"get_candidates_fst4 T/R {trp}: {nca}/{ncb}, {Diff(candA, candB)} diversi");
                for (int i = 0; i < 1000; i++)
                    if (BitConverter.SingleToInt32Bits(candA[i]) != BitConverter.SingleToInt32Bits(candB[i]))
                        Console.WriteLine($"    cand({i % 200 + 1},{i / 200 + 1}): C# {candA[i]:R} WSJT {candB[i]:R}");
                continue;
            }

            var sb2 = new float[400]; for (int i = 1; i < 400; i++) sb2[i] = (float)(1 + rng.NextDouble() * 3 + Math.Sin(i / 40.0));
            var basA = new float[400]; var basB = new float[399];
            Fst4Decoder.Baseline(sb2, 399, 20, 380, 30, basA);
            WsjtxReference.Fst4Baseline(sb2.AsSpan(1), 20, 380, 30, basB);
            cases++;
            if (Diff(basA[1..], basB) > 0) Fail($"fst4_baseline: {Diff(basA[1..], basB)} diversi");

            for (int ic = 1; ic <= Math.Min(nca, 3); ic++)
            {
                float fc0 = candB[ic - 1];
                var c2a = new float[2 * nfft2]; var c2b = new float[2 * nfft2];
                dec.Downsample(bigB, nfft1, ndown, fc0, 4 * baud, c2a);
                WsjtxReference.Fst4Downsample(bigB, nfft1, ndown, fc0, 4 * baud, c2b);
                cases++;
                if (Diff(c2a, c2b) > 0) { Fail($"fst4_downsample T/R {trp} f {fc0}: {Diff(c2a, c2b)} diversi"); continue; }
                int isa = 0, isb = 0;
                dec.SyncSearch(c2b, nfft2, 1, fs2, nss, trp, 8, 0f, out float sba, out float fca, ref isa);
                WsjtxReference.Fst4SyncSearch(c2b, nfft2, 1, fs2, nss, trp, 8, 0f, out float sbb, out float fcb, ref isb);
                cases++;
                if (isa != isb || BitConverter.SingleToInt32Bits(sba) != BitConverter.SingleToInt32Bits(sbb) ||
                    BitConverter.SingleToInt32Bits(fca) != BitConverter.SingleToInt32Bits(fcb))
                { Fail($"fst4_sync_search T/R {trp}: C# {isa} {fca} {sba}, WSJT {isb} {fcb} {sbb}"); continue; }
                var c3 = new float[2 * nfft2];
                WsjtxReference.Fst4Downsample(bigB, nfft1, ndown, fc0 + fcb, 4 * baud, c3);
                foreach (int off in new[] { 0, 1, -1, 7 })
                {
                    int is0 = isb + off;
                    if (is0 < 0 || is0 + 160 * nss > nfft2) continue;
                    var fr = c3.AsSpan(2 * is0, 2 * 160 * nss).ToArray();
                    var bmA = new float[1280]; var bmB = new float[1280]; var s4a = new float[640]; var s4b = new float[640];
                    bool badA = dec.BitMetrics(fr, nss, bmA, s4a, out int nqa);
                    bool badB = WsjtxReference.Fst4BitMetrics(fr, nss, bmB, s4b, out int nqb);
                    cases++;
                    if (badA != badB || Diff(s4a, s4b) > 0 || (!badA && (Diff(bmA, bmB) > 0 || nqa != nqb)))
                        Fail($"get_fst4_bitmetrics T/R {trp} off {off}: bad {badA}/{badB} nq {nqa}/{nqb} s4 {Diff(s4a, s4b)} bm {Diff(bmA, bmB)}");
                }
            }
        }

        // 2) decodifica completa
        string[] my = ["IU4QRW", "K1ABC", ""], dx = ["K1JT", "W9XYZ", ""];
        int nutc = 0;
        for (int q = 0; q < n; q++)
        {
            bool wspr = q % 4 == 3;
            int trp = wspr ? (q == 11 ? 900 : q % 8 == 3 ? 120 : 300) : new[] { 15, 30, 60, 15, 60, 120 }[q % 6];
            int nsps = Fst4DecodeOptions.NspsOf(trp);
            float baud = 12000f / nsps;
            int k = rng.Next(my.Length);
            string mc = my[k], hc = dx[k];
            var o = new Fst4DecodeOptions
            {
                TrPeriod = trp, Wspr = wspr, MyCall = mc, HisCall = hc,
                NfQso = 1200 + rng.Next(600), Ntol = new[] { 20, 50, 100 }[rng.Next(3)],
                Nfa = 700 + rng.Next(200), Nfb = 1900 + rng.Next(300), Depth = 1 + rng.Next(3),
                QsoProgress = rng.Next(6), ApCqOnly = rng.Next(10) == 0, SingleDecode = rng.Next(6) == 0,
                NoiseBlanker = q % 7 == 2 ? -1 : (q % 5 == 1 ? rng.Next(1, 8) : 0),
                EmeDelay = q % 11 == 5 ? 2.5f : 0f, PrintHash22 = wspr && rng.Next(2) == 0,
            };
            var sigs = new List<(string, float, float, float)>();
            if (wspr)
            {
                for (int s = 0; s < 1 + rng.Next(3); s++)
                    sigs.Add((RandomWsprMessage(rng), o.NfQso - o.Ntol / 2 + rng.Next(o.Ntol), (float)(rng.NextDouble() - 0.5),
                        -33f + (float)rng.NextDouble() * 12f));
            }
            else
            {
                float fnext = o.Nfa + 20 + rng.Next(80);
                for (int s = 0; s < 1 + rng.Next(4); s++)
                {
                    string msg = rng.Next(4) switch
                    {
                        0 when mc != "" && hc != "" => $"{mc} {hc} {(rng.Next(2) == 0 ? "RR73" : "-" + rng.Next(10, 25))}",
                        1 when mc != "" => $"{mc} {RandomCall(rng)} FN{rng.Next(10, 99)}",
                        2 => $"CQ {RandomCall(rng)} JN{rng.Next(10, 99)}",
                        _ => RandomMessage(rng),
                    };
                    float snr = (trp >= 60 ? -30f : -24f) + (float)rng.NextDouble() * 14f;
                    if (s == 0 && rng.Next(2) == 0) fnext = o.NfQso + rng.Next(-8, 8);
                    sigs.Add((msg, fnext, (float)(rng.NextDouble() * 1.2 - 0.5), snr));
                    fnext += 6 * baud + 20 + rng.Next(150);
                    if (fnext > o.Nfb - 10) break;
                }
            }
            var iw = SimFst4(rng, simPk, trp, wspr, sigs);
            nutc = (nutc + trp) % 86400;
            int utc = trp >= 60 ? nutc / 3600 * 100 + nutc / 60 % 60 : nutc / 3600 * 10000 + nutc / 60 % 60 * 100 + nutc % 60;
            long t0 = Stopwatch.GetTimestamp();
            var a = dec.Decode(iw, o, utc);
            long t1 = Stopwatch.GetTimestamp();
            var b = WsjtxReference.Fst4DecodeRef(iw, o, utc);
            long t2 = Stopwatch.GetTimestamp();
            tCs += t1 - t0; tRef += t2 - t1;
            cases++;
            decodes += a.Count;
            apDecodes += a.Count(d => d.ApType > 0);
            if (wspr) wsprDecodes += a.Count;
            if (!SameFst4(a, b))
            {
                Fail($"fst4_decode T/R {trp} {(wspr ? "W" : "")} depth {o.Depth} nb {o.NoiseBlanker} qso {o.QsoProgress} {mc}/{hc}:");
                Console.WriteLine("    C#:   " + Show(a));
                Console.WriteLine("    WSJT: " + Show(b));
            }
            else if (o_verbose) Console.WriteLine($"  T/R {trp}{(wspr ? "W" : "")}: {Show(a)}");
        }

        void Run(short[] iw, Fst4DecodeOptions o, int utc, string what)
        {
            long t0 = Stopwatch.GetTimestamp();
            var a = dec.Decode(iw, o, utc);
            long t1 = Stopwatch.GetTimestamp();
            var b = WsjtxReference.Fst4DecodeRef(iw, o, utc);
            long t2 = Stopwatch.GetTimestamp();
            tCs += t1 - t0; tRef += t2 - t1;
            cases++;
            decodes += a.Count;
            apDecodes += a.Count(d => d.ApType > 0);
            if (o.Wspr) wsprDecodes += a.Count;
            if (!SameFst4(a, b))
            {
                Fail($"fst4_decode {what}:");
                Console.WriteLine("    C#:   " + Show(a));
                Console.WriteLine("    WSJT: " + Show(b));
            }
            else if (o_verbose) Console.WriteLine($"  {what}: {Show(a)}");
        }

        // 3) segnali deboli sulla frequenza RX con i nominativi del QSO: ipotesi a priori
        for (int p = 0; p < Math.Max(4, n / 2); p++)
        {
            int trp = new[] { 15, 30, 60 }[p % 3];
            int nqso = rng.Next(6);
            string tail = nqso switch { 0 => "", 1 => "JN54", 2 => "-12", 3 => "R-09", _ => rng.Next(2) == 0 ? "RR73" : "73" };
            string msg = nqso == 0 ? $"CQ K1JT FN20" : $"IU4QRW K1JT {tail}".Trim();
            var o = new Fst4DecodeOptions
            {
                TrPeriod = trp, MyCall = "IU4QRW", HisCall = nqso == 0 ? "" : "K1JT", NfQso = 1000 + rng.Next(400), Ntol = 50,
                Nfa = 800, Nfb = 1600, Depth = 2 + rng.Next(2), QsoProgress = nqso, ApCqOnly = nqso == 0 && rng.Next(2) == 0,
            };
            float snr = (trp == 15 ? -21f : trp == 30 ? -24.5f : -28f) + (float)rng.NextDouble() * 3f;
            var iw = SimFst4(rng, simPk, trp, false, [(msg, o.NfQso + rng.Next(-3, 4), (float)(rng.NextDouble() * 0.6 - 0.3), snr)]);
            nutc = (nutc + trp) % 86400;
            Run(iw, o, nutc / 3600 * 10000 + nutc / 60 % 60 * 100 + nutc % 60, $"AP T/R {trp} qso {nqso} snr {snr:0.0}");
        }

        // 4) FST4W Deep: lo stesso nominativo forte poi debole (decodifica a 50 bit con la lista fst4w_calls)
        for (int p = 0; p < Math.Max(2, n / 6); p++)
        {
            int trp = p % 3 == 2 ? 300 : 120;
            string call = RandomCall(rng), grid = RandomGrid4(rng);
            var o = new Fst4DecodeOptions { TrPeriod = trp, Wspr = true, NfQso = 1500, Ntol = 100, Depth = 3 };
            for (int r = 0; r < 3; r++)
            {
                float snr = r == 0 ? -25f : -36f + (float)rng.NextDouble() * 4f;
                string msg = $"{call} {grid} {WsprPowers[rng.Next(WsprPowers.Length)]}";
                var iw = SimFst4(rng, simPk, trp, true, [(msg, 1450f + rng.Next(100), (float)(rng.NextDouble() - 0.5), snr)]);
                nutc = (nutc + trp) % 86400;
                Run(iw, o, nutc / 3600 * 100 + nutc / 60 % 60, $"FST4W T/R {trp} snr {snr:0.0}");
            }
        }
        if (dec.WsprCalls.Count == 0) Fail("lista FST4W vuota");

        Report($"FST4 ricezione: stadi e fst4_decode completo ({cases} casi, {decodes} decodifiche, {apDecodes} AP, {wsprDecodes} FST4W, lista {dec.WsprCalls.Count}; " +
               $"C# {tCs * 1000 / Stopwatch.Frequency} ms, WSJT-X {tRef * 1000 / Stopwatch.Frequency} ms) contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>FST4/FST4W in uso: flusso in tempo reale, calendario, catena di trasmissione e QSO FST4-15 simulato.</summary>
    private static int TestFst4Realtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        var simPk = new MessagePacker77();
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

        // 1) flusso continuo a blocchi di 50 ms: FST4-15 e FST4-60 (anche contro la DLL), FST4W-120
        foreach (var (mode, trp) in new[] { (DigitalMode.Fst4, 15), (DigitalMode.Fst4, 60), (DigitalMode.Fst4W, 120) })
        {
            bool wspr = mode == DigitalMode.Fst4W;
            int per = trp * 12000, n = trp == 15 ? nper : Math.Max(2, nper / 3);
            var periods = new List<short[]>();
            for (int p = 0; p < n; p++)
            {
                var sigs = new List<(string, float, float, float)>();
                if (wspr) sigs.Add(($"{RandomCall(rng)} {RandomGrid4(rng)} {WsprPowers[rng.Next(WsprPowers.Length)]}", 1450f + rng.Next(100), 0.2f, -27f));
                else
                {
                    sigs.Add(($"CQ {RandomCall(rng)} FN{rng.Next(10, 99)}", 900f + rng.Next(200), 0.1f, -14f));
                    sigs.Add(($"IU4QRW {RandomCall(rng)} {rng.Next(-20, 0):+00;-00}", 1400f + rng.Next(200), -0.2f, trp == 15 ? -18f : -24f));
                }
                periods.Add(SimFst4(rng, simPk, trp, wspr, sigs));
            }
            var opts = new Ft8DecodeOptions { RxFrequencyHz = 1500, MinFrequencyHz = 700, MaxFrequencyHz = 2000, MyCall = "IU4QRW", Depth = 3 };
            var fo = new Fst4DecodeOptions { TrPeriod = trp, Ntol = 100 };
            var got = new List<(DateTime, Fst4Decode)>();
            using (var rt = new Ft8RealtimeDecoder(opts, mode: mode, fst4: fo))
            {
                rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Fst4!.Value)); };
                for (int p = 0; p < n; p++)
                    for (int i = 0; i < per; i += 600)
                        rt.Write(periods[p].AsSpan(i, 600), t0.AddSeconds(trp * p + i / 12000.0));
                rt.Flush();
                rt.WaitIdle();
            }
            var want = new List<(DateTime, Fst4Decode)>();
            var refl = new List<(DateTime, Fst4Decode)>();
            int stop = Ft8RealtimeDecoder.Fst4DecodeAtBlocks(trp) * 3456;
            var mo = Ft8RealtimeDecoder.MergeFst4Options(opts, fo with { Wspr = wspr });
            using (var dec = new Fst4Decoder(null))
                for (int p = 0; p < n; p++)
                {
                    var cut = new short[per];
                    periods[p].AsSpan(0, Math.Min(stop, per)).CopyTo(cut);
                    var st = t0.AddSeconds(trp * p);
                    int utc = trp >= 60 ? st.Hour * 100 + st.Minute : st.Hour * 10000 + st.Minute * 100 + st.Second;
                    foreach (var d in dec.Decode(cut, mo, utc)) want.Add((st, d));
                    if (!wspr) foreach (var d in WsjtxReference.Fst4DecodeRef(cut, mo, utc)) refl.Add((st, d));
                }
            cases++;
            static bool Same(List<(DateTime, Fst4Decode)> a, List<(DateTime, Fst4Decode)> b) =>
                a.Count == b.Count && a.Zip(b).All(z => z.First.Item1 == z.Second.Item1 && SameFst4([z.First.Item2], [z.Second.Item2]));
            bool same = Same(got, want) && (wspr || Same(refl, want));
            string name = $"{(wspr ? "FST4W" : "FST4")}-{trp}";
            if (!same) Fail($"tempo reale {name}: {got.Count} decodifiche dal flusso, {want.Count} dai periodi, {refl.Count} dalla DLL");
            Console.WriteLine($"  flusso {name}: {n} periodi, {got.Count} decodifiche, attese {want.Count}{(wspr ? "" : $", DLL {refl.Count}")}");
        }

        // 2) calendario
        foreach (var (mode, tr, now, slot, expect) in new (DigitalMode, int, double, Ft8Slot?, double)[]
                 { (DigitalMode.Fst4, 60, 0.0, null, 0), (DigitalMode.Fst4, 60, 3.1, null, 60), (DigitalMode.Fst4, 15, 2.4, null, 0), (DigitalMode.Fst4, 15, 2.6, null, 15),
                   (DigitalMode.Fst4W, 0, 1, Ft8Slot.Odd, 120), (DigitalMode.Fst4W, 1800, 100, null, 1800), (DigitalMode.Fst4, 900, 5, Ft8Slot.Even, 1800) })
        {
            var r = Ft8Period.NextStart(t0.AddSeconds(now), slot, 2.0, mode, tr);
            cases++;
            if (r != t0.AddSeconds(expect)) Fail($"NextStart {mode}-{tr} (+{now} s, {slot}): {r:HH:mm:ss}, atteso {t0.AddSeconds(expect):HH:mm:ss}");
        }
        cases++;
        if (Ft8Period.PeriodSeconds(DigitalMode.Fst4W, 0) != 120 || Ft8Period.PeriodSeconds(DigitalMode.Fst4, 0) != 60
            || Math.Abs(Ft8Period.SignalSeconds(DigitalMode.Fst4, 60) - 51.84) > 1e-9 || Ft8Period.TxAudioDelaySeconds(DigitalMode.Fst4, 15) != 0.5
            || Ft8Period.TxAudioDelaySeconds(DigitalMode.Fst4W, 120) != 1.0)
            Fail("calendario FST4 errato");
        try { Ft8Period.PeriodSeconds(DigitalMode.Fst4W, 60); Fail("FST4W-60 accettato"); } catch (ArgumentException) { }

        // 3) catena di trasmissione: genfst4 e gen_fst4wave a 48 kHz come WSJT-X, ricezione a 12 kHz con DT 0
        using (var dec = new Fst4Decoder(null))
            for (int q = 0; q < 12; q++)
            {
                bool wspr = q % 4 == 3;
                var mode = wspr ? DigitalMode.Fst4W : DigitalMode.Fst4;
                int tr = wspr ? (q == 11 ? 300 : 120) : new[] { 15, 30, 60 }[q % 3];
                var enc = new Ft8Encoder(mode, tr) { MyCall = "IU4QRW" };
                string text = wspr ? $"IU4QRW JN54 {WsprPowers[rng.Next(WsprPowers.Length)]}" :
                    q % 3 == 0 ? "CQ IU4QRW JN54" : q % 3 == 1 ? $"K1ABC IU4QRW {rng.Next(-30, 0):+00;-00}" : "K1ABC IU4QRW RR73";
                var m = enc.Encode(text);
                var refTones = new int[160]; var refBits = new sbyte[101];
                WsjtxReference.SetCalls("IU4QRW", "");
                int iw = wspr ? 1 : 0;
                string refSent = WsjtxReference.GenFst4(text, false, refBits, refTones, ref iw);
                int nsps = Fst4DecodeOptions.NspsOf(tr);
                float f0 = wspr ? 1450 + rng.Next(100) : rng.Next(600, 2200);
                var w48 = Ft8Encoder.Synthesize(m, f0);
                var refw = new float[162 * 4 * nsps];
                WsjtxReference.GenFst4Wave(refTones, 4 * nsps, 48000f, 1, f0 + 1.5f * 12000f / nsps, refw);
                cases++;
                bool tail0 = refw.AsSpan(w48.Length).IndexOfAnyExcept(0f) < 0;
                if (!m.IsValid || m.Mode != mode || m.TrPeriod != tr || m.Sent != refSent.TrimEnd() || !m.Tones.SequenceEqual(refTones)
                    || !SameBits(m.Bits, refBits.AsSpan(0, m.Bits.Length)) || Diff(w48, refw[..w48.Length]) > 0 || !tail0)
                { Fail($"trasmissione {mode}-{tr} '{text}': diversa da WSJT-X"); continue; }
                if (tr == 300) continue;
                var w12 = Ft8Encoder.Synthesize(m, f0, 12000);
                var x = new short[tr * 12000];
                int at = (int)(Ft8Period.TxAudioDelaySeconds(mode, tr) * 12000);
                for (int i = 0; i < x.Length; i++)
                {
                    float v = Gauss(rng, 300) + (i >= at && i - at < w12.Length ? 100 * w12[i - at] : 0);
                    x[i] = (short)Math.Clamp(MathF.Round(v), -32767, 32767);
                }
                var o = new Fst4DecodeOptions { TrPeriod = tr, Wspr = wspr, NfQso = (int)f0, Ntol = 20, Nfa = (int)f0 - 100, Nfb = (int)f0 + 200, MyCall = "K1ABC" };
                var ds = dec.Decode(x, o, tr >= 60 ? 1000 : 100000);
                cases++;
                float baud = 12000f / nsps;
                if (ds.Count != 1 || ds[0].Message != m.Sent || MathF.Abs(ds[0].FrequencyHz - f0) > baud || MathF.Abs(ds[0].Dt) > 0.05f * nsps / 720)
                    Fail($"ricezione {mode}-{tr} '{m.Sent}' a {f0} Hz: {(ds.Count == 0 ? "nessuna decodifica" : string.Join("; ", ds.Select(d => $"{d.Message} {d.FrequencyHz:0.0} Hz DT {d.Dt:0.000}")))}");
            }

        // 4) QSO FST4-15 completo: A chiama CQ, B risponde; audio, rumore e decoder veri in ogni periodo
        int qsos = 0;
        for (int trial = 0; trial < 2; trial++)
        {
            const int tr = 15;
            var stations = new[]
            {
                (Seq: new Ft8QsoSequencer("IU4QRW", "JN54") { Mode = DigitalMode.Fst4, TrPeriod = tr, TxFrequencyHz = 1000 }, Enc: new Ft8Encoder(DigitalMode.Fst4, tr) { MyCall = "IU4QRW" }, Dec: new Fst4Decoder(null), Logs: new List<Ft8QsoLog>()),
                (Seq: new Ft8QsoSequencer("DL1ABC", "JO62") { Mode = DigitalMode.Fst4, TrPeriod = tr, TxFrequencyHz = 1800 }, Enc: new Ft8Encoder(DigitalMode.Fst4, tr) { MyCall = "DL1ABC" }, Dec: new Fst4Decoder(null), Logs: new List<Ft8QsoLog>()),
            };
            foreach (var s in stations) { var l = s.Logs; s.Seq.QsoLogged += l.Add; }
            stations[0].Seq.CallCq(Ft8Slot.Even);
            stations[0].Seq.ContinueCq = false;
            stations[1].Seq.Call("IU4QRW");
            var trace = new List<string>();
            for (int k = 0; k < 24; k++)
            {
                var start = t0.AddSeconds(tr * k);
                var x = new float[tr * 12000];
                for (int i = 0; i < x.Length; i++) x[i] = Gauss(rng, 300);
                var transmitting = new bool[2];
                for (int s = 0; s < 2; s++)
                {
                    var st = stations[s];
                    var req = st.Seq.Next(start);
                    if (req == null) continue;
                    if (req.Slot != Ft8Period.SlotOf(start, DigitalMode.Fst4, tr)) Fail("QSO FST4: trasmissione nel periodo sbagliato");
                    st.Enc.DxCall = st.Seq.DxCall ?? "";
                    var m = st.Enc.Encode(req.Message);
                    trace.Add($"{start:HHmmss} {(s == 0 ? "A" : "B")} {req.Step} {m.Sent}");
                    var w = Ft8Encoder.Synthesize(m, st.Seq.TxFrequencyHz, 12000);
                    int at = 6000 + rng.Next(-600, 600);
                    float amp = 60 * (0.3f + (float)rng.NextDouble());
                    for (int i = 0; i < w.Length && at + i < x.Length; i++) x[at + i] += amp * w[i];
                    transmitting[s] = true;
                }
                var pcm = x.Select(v => (short)Math.Clamp(MathF.Round(v), -32767, 32767)).ToArray();
                for (int s = 0; s < 2; s++)
                {
                    if (transmitting[s]) continue;   // half duplex
                    var st = stations[s];
                    var o = new Fst4DecodeOptions
                    {
                        TrPeriod = tr, MyCall = st.Seq.MyCall, HisCall = st.Seq.DxCall ?? "", QsoProgress = st.Seq.QsoProgress,
                        NfQso = (int)Math.Round(st.Seq.DxFrequencyHz ?? st.Seq.TxFrequencyHz), Ntol = 50, Nfa = 300, Nfb = 2500,
                    };
                    foreach (var d in st.Dec.Decode(pcm, o, start.Hour * 10000 + start.Minute * 100 + start.Second))
                        st.Seq.OnDecode(start, new Ft8Decode(d.Snr, d.Dt, d.FrequencyHz, 0f, d.ApType, d.Quality, d.Message));
                }
                if (stations[0].Logs.Count > 0 && stations[1].Logs.Count > 0 && stations[1].Seq.State == Ft8QsoState.Idle) break;
            }
            foreach (var s in stations) s.Dec.Dispose();
            cases++;
            var (la, lb) = (stations[0].Logs, stations[1].Logs);
            bool ok = la.Count == 1 && lb.Count == 1 && la[0].DxCall == "DL1ABC" && lb[0].DxCall == "IU4QRW"
                      && la[0].ReportReceived == lb[0].ReportSent && lb[0].ReportReceived == la[0].ReportSent;
            if (ok) qsos++;
            else
            {
                Fail($"QSO FST4 simulato {trial}: log A {la.Count}, B {lb.Count}");
                foreach (var t in trace) Console.WriteLine("     " + t);
            }
            if (trial == 0 && ok) foreach (var t in trace) Console.WriteLine("     " + t);
        }
        Report($"FST4 in uso: flusso in tempo reale (FST4-15/60 anche contro la DLL, FST4W-120), calendario, trasmissione e {qsos}/2 QSO simulati con decoder veri", cases, fails, sw);
        return fails;
    }
}
