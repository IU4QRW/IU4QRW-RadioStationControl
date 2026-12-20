using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

/// <summary>Prove Q65 contro la DLL di WSJT-X.</summary>
internal static partial class SelfTest
{
    private static readonly int[] Q65Periods = [15, 30, 60, 120, 300];

    /// <summary>genq65, codifica QRA, genwave al bit; metrica fast-fading e decodifiche del codec.</summary>
    private static int TestQ65Tx(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, undefined = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        var codec = new Q65Codec();

        // 1) genq65
        var calls = new (string my, string dx)[] { ("", ""), ("K1ABC", "W9XYZ"), ("IU4ABC", "YW18FIFA") };
        var msgs = Corpus.Concat(["K1ABC W9XYZ RR73", "K1ABC W9XYZ EN37", "CQ K1ABC FN42", "@1234", "@", "\0"])
            .Concat(Enumerable.Range(0, n).Select(_ => RandomMessage(rng))).ToList();
        Span<int> ta = stackalloc int[85], tb = stackalloc int[85];
        for (int k = 0; k < msgs.Count; k++)
        {
            if (k % 200 == 0)
            {
                var (my, dx) = calls[(k / 200) % calls.Length];
                cs.MyCall = my; cs.DxCall = dx;
                WsjtxReference.SetCalls(my, dx);
            }
            ta.Clear(); tb.Clear();
            string sa = Q65Tones.GenQ65(cs, codec, msgs[k], ta, out int ia3, out int an3);
            cases++;
            // pack77 indefinito: genq65 di WSJT-X puo' fermarsi con "Bad value during integer read"
            if (cs.LastPackUndefined || Q65Tones.LastC77NotBinary) { undefined++; continue; }
            string sb = WsjtxReference.GenQ65(msgs[k], tb, out int ib3, out int bn3);
            bool tone = msgs[k].StartsWith('@');   // tono singolo: genq65 non assegna i3, n3
            if (sa != sb || !ta.SequenceEqual(tb) || (!tone && (ia3 != ib3 || an3 != bn3)))
                Fail($"genq65 '{msgs[k]}': C# '{sa.TrimEnd()}' i3={ia3}, WSJT '{sb.TrimEnd()}' i3={ib3}");
        }

        // 2) codifica QRA di 13 simboli casuali
        Span<int> dg = stackalloc int[13], ca = stackalloc int[63], cb = stackalloc int[63];
        for (int q = 0; q < 300; q++)
        {
            for (int i = 0; i < 13; i++) dg[i] = rng.Next(64);
            codec.Encode(dg, ca);
            WsjtxReference.Q65Encode(dg, cb);
            cases++;
            if (!ca.SequenceEqual(cb)) Fail("q65_enc diverso");
        }

        // 3) genwave a 48 kHz (trasmissione) e a 12 kHz
        int waves = 0;
        for (int q = 0; q < 30; q++)
        {
            int trp = Q65Periods[q % 5], sub = rng.Next(5);
            int nsps = Q65DecodeOptions.NspsOf(trp) * (q % 2 == 0 ? 4 : 1);
            float fs = q % 2 == 0 ? 48000f : 12000f;
            double spacing = (1 << sub) * 12000.0 / Q65DecodeOptions.NspsOf(trp);
            var tones = Enumerable.Range(0, 85).Select(_ => rng.Next(65)).ToArray();
            float f0 = q % 3 == 0 ? rng.Next(300, 2500) : (float)(300 + rng.NextDouble() * 2200);
            var a = new float[85 * nsps]; var b = new float[85 * nsps];
            FskWave.Generate(tones, 85, nsps, fs, spacing, f0, a);
            WsjtxReference.GenWave(tones, 85, nsps, fs, spacing, f0, b);
            int bad = 0;
            for (int i = 0; i < a.Length; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) bad++;
            cases++; waves++;
            if (bad > 0) Fail($"genwave T/R {trp} fs {fs} f0 {f0}: {bad} valori diversi");
        }

        // 4) metrica fast-fading, decodifica BP con e senza AP, lista, Es/No su energie simulate
        int decA = 0, decB = 0;
        Span<int> xa = stackalloc int[13], xb = stackalloc int[13], ya = stackalloc int[63];
        Span<int> am = stackalloc int[13], asy = stackalloc int[13];
        for (int q = 0; q < 120; q++)
        {
            int sub = rng.Next(5), mode = 1 << sub, ll = 64 * (2 + mode);
            for (int i = 0; i < 13; i++) dg[i] = rng.Next(64);
            dg[12] &= 62;
            codec.Encode(dg, ca);
            float sig = (float)(0.5 + rng.NextDouble() * 6);
            var s3 = new float[ll * 63];
            for (int j = 0; j < 63; j++)
                for (int i = 0; i < ll; i++)
                {
                    float re = Gauss(rng, 1), im = Gauss(rng, 1);
                    s3[j * ll + i] = re * re + im * im;
                }
            for (int j = 0; j < 63; j++)
            {
                int c = 64 + ca[j] * mode;            // tono del simbolo (bin centrale, come s3(-64:LL-65))
                for (int w = 0; w < mode; w++) s3[j * ll + c + w] += sig * sig / mode * (float)(0.5 + rng.NextDouble());
            }
            float b90ts = Crt.PowI(1.72f, 1 + rng.Next(14)) / (12000f / Q65DecodeOptions.NspsOf(Q65Periods[rng.Next(5)]));
            var pa = new float[64 * 63]; var pb = new float[64 * 63];
            codec.IntrinsicsFastFading(pa, s3, sub, b90ts, 1);
            WsjtxReference.Q65Intrinsics(s3, sub, b90ts, 1, pb);
            cases++;
            int bad = 0;
            for (int i = 0; i < pa.Length; i++) if (BitConverter.SingleToInt32Bits(pa[i]) != BitConverter.SingleToInt32Bits(pb[i])) bad++;
            if (bad > 0) { Fail($"q65_intrinsics_ff sub {sub} b90ts {b90ts}: {bad} diversi"); continue; }

            am.Clear(); asy.Clear();
            if (q % 3 == 1) for (int i = 0; i < 5; i++) { am[i] = 63; asy[i] = dg[i]; }
            if (q % 3 == 2) { am[0] = 0x3C; asy[0] = dg[0]; }
            int maxit = q % 2 == 0 ? 40 : 100;
            int rca = codec.Decode(ya, xa, pa, am, asy, maxit);
            float ea = rca >= 0 ? codec.EsNodBFastFading(ya, s3) : 0f;
            if (rca < 0) xa.Clear();
            int rcb = WsjtxReference.Q65Dec(s3, pb, am, asy, maxit, out float eb, xb);
            if (rcb < 0) xb.Clear();
            cases++;
            if (rca >= 0) decA++;
            if (rcb >= 0) decB++;
            if (rca != rcb || (rca >= 0 && (!xa.SequenceEqual(xb) || BitConverter.SingleToInt32Bits(ea) != BitConverter.SingleToInt32Bits(eb))))
                Fail($"q65_dec: C# rc={rca} es={ea}, WSJT rc={rcb} es={eb}");

            // lista: la parola giusta in mezzo a parole casuali
            int ncw = 1 + rng.Next(206);
            var cws = new int[63 * ncw];
            for (int i = 0; i < cws.Length; i++) cws[i] = rng.Next(64);
            int pos = rng.Next(ncw);
            if (q % 4 != 0) ca.CopyTo(cws.AsSpan(63 * pos));
            int la = codec.DecodeFullApList(ya, xa, pa, cws, ncw);
            float ela = la >= 0 ? codec.EsNodBFastFading(ya, s3) : 0f;
            float plogA = codec.LastLlh;
            int lb = WsjtxReference.Q65DecFullApList(s3, pb, cws, ncw, out float elb, xb, out float plogB);
            cases++;
            if (la != lb || BitConverter.SingleToInt32Bits(plogA) != BitConverter.SingleToInt32Bits(plogB) ||
                (la >= 0 && BitConverter.SingleToInt32Bits(ela) != BitConverter.SingleToInt32Bits(elb)))
                Fail($"q65_dec_fullaplist: C# {la} plog={plogA} es={ela}, WSJT {lb} plog={plogB} es={elb}");
        }

        // 5) q65_set_list
        var lists = new (string, string, string)[] { ("K1ABC", "W9XYZ", "EN37"), ("IU4QRW", "K1JT", "FN20"), ("K1ABC/P", "W9XYZ", "EN37"),
            ("K1ABC", "PJ4/W9XYZ", ""), ("IU4QRW", "", ""), ("KH1/KH7Z", "IU4QRW", "JN54") };
        foreach (var (my, his, grid) in lists)
        {
            var la = new int[63 * 206]; var lb = new int[63 * 206];
            int na = Q65Lists.SetList(cs, codec, my, his, grid, la);
            int nb = WsjtxReference.Q65SetList(my, his, grid, lb);
            cases++;
            if (na != nb || !la.AsSpan(0, 63 * na).SequenceEqual(lb.AsSpan(0, 63 * nb))) Fail($"q65_set_list {my} {his} {grid}: {na} / {nb}");
        }

        Report($"Q65 trasmissione e codec: genq65 ({msgs.Count} messaggi, {undefined} esclusi), q65_enc, genwave ({waves}), " +
               $"intrinseche, q65_dec ({decA}/{decB} decodifiche), lista e q65_set_list contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>Periodo Q65 simulato (12000 Hz, int16) con rumore gaussiano e segnali (messaggio, f0, dt, snr in 2500 Hz).</summary>
    private static short[] SimQ65(Random rng, MessagePacker77 cs, Q65Codec codec, int trp, int sub,
        IEnumerable<(string Msg, float F0, float Dt, float Snr)> signals, float driftHz = 0f)
    {
        int npts = trp * 12000, nsps = Q65DecodeOptions.NspsOf(trp);
        double spacing = (1 << sub) * 12000.0 / nsps;
        var x = new float[npts];
        for (int i = 0; i < npts; i++) x[i] = Gauss(rng, 1f);
        Span<int> itone = stackalloc int[85];
        var wave = new float[85 * nsps];
        foreach (var (msg, f0, dt, snr) in signals)
        {
            Q65Tones.GenQ65(cs, codec, msg, itone, out _, out _);
            float amp = (float)Math.Sqrt(2 * 2500.0 / 6000.0 * Math.Pow(10, snr / 10.0));
            if (driftHz == 0f)
                FskWave.Generate(itone.ToArray(), 85, nsps, 12000f, spacing, f0, wave);
            else
            {
                // deriva lineare: fase accumulata simbolo per simbolo
                double phi = 0;
                for (int k = 0; k < 85; k++)
                    for (int t = 0; t < nsps; t++)
                    {
                        int i = k * nsps + t;
                        double f = f0 + driftHz * ((double)i / wave.Length - 0.5) + itone[k] * spacing;
                        phi += 2 * Math.PI * f / 12000.0;
                        wave[i] = (float)Math.Sin(phi);
                    }
            }
            int i0 = (int)((dt + (trp <= 30 ? 0.5f : 1.0f)) * 12000);
            for (int i = 0; i < wave.Length; i++)
            {
                int j = i0 + i;
                if (j >= 0 && j < npts) x[j] += amp * wave[i];
            }
        }
        var iw = new short[npts];
        for (int i = 0; i < npts; i++) iw[i] = (short)Math.Clamp(MathF.Round(60f * x[i]), -32767, 32767);
        return iw;
    }

    private static bool SameQ65(List<Q65Decode> a, List<Q65Decode> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var p = a[i]; var q = b[i];
            if (p.Snr != q.Snr || p.DecodeType != q.DecodeType || p.NUsed != q.NUsed || p.Message != q.Message ||
                BitConverter.SingleToInt32Bits(p.SyncSnr) != BitConverter.SingleToInt32Bits(q.SyncSnr) ||
                BitConverter.SingleToInt32Bits(p.Dt) != BitConverter.SingleToInt32Bits(q.Dt) ||
                BitConverter.SingleToInt32Bits(p.FrequencyHz) != BitConverter.SingleToInt32Bits(q.FrequencyHz)) return false;
        }
        return true;
    }

    /// <summary>Decoder Q65 completo contro q65_decode di WSJT-X: stadi (ana64, twkfreq, spec64), periodi singoli
    /// con AP e lista, media su piu' periodi, contest NA VHF, deriva, EME, decodifica singola e manuale.</summary>
    private static int TestQ65Rx(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, decodes = 0, avgDecodes = 0;
        long tCs = 0, tRef = 0;
        var types = new int[6];
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        var codec = new Q65Codec();
        // Tabelle dei nominativi da zero su entrambi i lati: i gruppi FT4 precedenti riempiono quelle
        // della DLL senza aggiornare il packer condiviso, e con il limite di 1000 voci le due tabelle
        // scarterebbero nominativi diversi.
        WsjtxReference.ResetPackerTables();
        cs.CopyFrom(new MessagePacker77());
        using var dec = new Q65Decoder(cs);
        var simPk = new MessagePacker77();   // il simulatore non deve riempire le tabelle hash del decoder
        string refDir = Path.Combine(Path.GetTempPath(), "ft8decoder-q65ref");
        if (File.Exists(Path.Combine(refDir, "tsil.3q"))) File.Delete(Path.Combine(refDir, "tsil.3q"));

        bool BitEq(ReadOnlySpan<float> a, ReadOnlySpan<float> b, out int bad)
        {
            bad = 0;
            for (int i = 0; i < a.Length; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) bad++;
            return bad == 0;
        }

        // 1) stadi: ana64, twkfreq, spec64
        // Q65-15E sempre: righe di spec64 (LL = 1152) piu' lunghe della FFT di simbolo (nsps/2 = 900)
        foreach (var (trp, sub) in new[] { (15, 4), (15, rng.Next(5)), (30, rng.Next(5)), (60, rng.Next(5)) })
        {
            int nsps = Q65DecodeOptions.NspsOf(trp), npts = trp * 12000, mode = 1 << sub;
            var iw = SimQ65(rng, simPk, codec, trp, sub, [("K1ABC W9XYZ EN37", 1000f + rng.Next(800), 0.3f, -12f)]);
            var ca = dec.Ana64ForTest(iw, npts);
            var cb = new float[2 * npts];
            WsjtxReference.Ana64(iw, npts, cb);
            cases++;
            if (!BitEq(ca, cb.AsSpan(0, npts), out int bad)) { Fail($"ana64 T/R {trp}: {bad} diversi"); continue; }
            float[] a3 = [-(1200.5f), -0.5f * rng.Next(-20, 20), 0f];
            var ta = new float[npts]; var tb = new float[npts];
            Q65Decoder.TwkFreq(ca, ta, npts / 2, 6000f, a3);
            WsjtxReference.TwkFreq(ca, tb, npts / 2, 6000f, a3);
            cases++;
            if (!BitEq(ta, tb, out bad)) { Fail($"twkfreq T/R {trp}: {bad} diversi"); continue; }
            int ll = 64 * (2 + mode);
            foreach (int jpk in new[] { 0, 3000, 29000 })
            {
                var sa = new float[ll * 63]; var sb = new float[ll * 63];
                dec.Spec64(ta, npts / 2, nsps / 2, mode, jpk, sa, ll, 63);
                WsjtxReference.Spec64(ta, npts / 2, nsps / 2, mode, jpk, sb, ll);
                cases++;
                if (!BitEq(sa, sb, out bad)) Fail($"spec64 T/R {trp} sub {sub} jpk {jpk}: {bad} diversi");
            }
        }

        // 2) decodifiche complete
        string[] my = ["K1ABC", "IU4QRW", "W9XYZ", ""];
        string[] dx = ["W9XYZ", "K1JT", "", "G4ABC"];
        int[] periods = [15, 30, 60, 60, 30, 120];
        int nutc = 0;
        void Compare(string what, ReadOnlySpan<short> iw, Q65DecodeOptions o, int utc, bool newData = true, bool clear = false,
            bool single = false, bool again = false)
        {
            long t0 = Stopwatch.GetTimestamp();
            var a = dec.Decode(iw, o, utc, newData, clear, single, again);
            long t1 = Stopwatch.GetTimestamp();
            var b = WsjtxReference.Q65DecodeRef(iw, o, utc, newData, clear, single, again);
            long t2 = Stopwatch.GetTimestamp();
            tCs += t1 - t0; tRef += t2 - t1;
            cases++;
            decodes += b.Count;
            foreach (var d in b) { types[Math.Clamp(d.DecodeType, 0, 5)]++; if (d.NUsed >= 2) avgDecodes++; }
            var cA = dec.CandidatesForTest(out int na);
            var cB = new float[60];
            int nb = WsjtxReference.Q65Candidates(cB);
            var avA = dec.AverageCount;
            var avB = WsjtxReference.Q65Navg();
            if (!SameQ65(a, b) || na != nb || !BitEq(cA, cB, out _) || avA != avB)
            {
                Fail($"{what} T/R {o.TrPeriod}{(char)('A' + o.SubMode)} depth {o.Depth} utc {utc}: cand {na}/{nb} navg {avA}/{avB}");
                Console.WriteLine("    C#:   " + string.Join(" | ", a.Select(d => $"{d} snr1={d.SyncSnr:R} dt={d.Dt:R} f={d.FrequencyHz:R}")));
                Console.WriteLine("    WSJT: " + string.Join(" | ", b.Select(d => $"{d} snr1={d.SyncSnr:R} dt={d.Dt:R} f={d.FrequencyHz:R}")));
            }
        }

        for (int q = 0; q < n; q++)
        {
            int trp = periods[q % periods.Length];
            int sub = rng.Next(5);
            int k = rng.Next(my.Length);
            string mc = my[k], hc = dx[k];
            var sigs = new List<(string, float, float, float)>();
            int nsig = 1 + rng.Next(3);
            float spacing = (1 << sub) * 12000f / Q65DecodeOptions.NspsOf(trp);
            float fnext = 400 + rng.Next(300);
            for (int s = 0; s < nsig; s++)
            {
                string msg = rng.Next(4) switch
                {
                    0 when mc != "" && hc != "" => $"{mc} {hc} {(rng.Next(2) == 0 ? "RR73" : "-" + rng.Next(10, 30))}",
                    1 when mc != "" => $"{mc} {RandomCall(rng)} FN{rng.Next(10, 99)}",
                    2 => $"CQ {RandomCall(rng)} JN{rng.Next(10, 99)}",
                    _ => RandomMessage(rng),
                };
                float snr = -28f + (float)rng.NextDouble() * 20f;
                sigs.Add((msg, fnext, (float)(rng.NextDouble() * 1.6 - 0.4), snr));
                fnext += 66 * spacing + 50 + rng.Next(400);
                if (fnext > 3500) break;
            }
            var iw = SimQ65(rng, simPk, codec, trp, sub, sigs);
            var o = new Q65DecodeOptions
            {
                TrPeriod = trp, SubMode = sub, MyCall = mc, HisCall = hc, HisGrid = rng.Next(2) == 0 ? "EN37" : "",
                NfQso = rng.Next(3) == 0 ? (int)sigs[0].Item2 : 300 + rng.Next(3000), Ntol = new[] { 10, 50, 100, 500 }[rng.Next(4)],
                Depth = 1 + rng.Next(3), QsoProgress = rng.Next(6), ApCqOnly = rng.Next(8) == 0,
                MaxDrift = q % 7 == 3 ? 50 : (q % 5 == 2 ? 10 : 0), EmeDelay = q % 9 == 4 ? 2.5f : 0f,
            };
            nutc = (nutc + trp) % 86400;
            int utc = ToUtc(nutc, trp);
            Compare("singolo", iw, o, utc, clear: rng.Next(4) == 0, single: rng.Next(6) == 0);
            if (q % 6 == 5) Compare("manuale", iw, o, utc, newData: false, again: true);
        }

        // 3) media su periodi pari consecutivi, stesso messaggio debole
        for (int seq = 0; seq < Math.Max(1, n / 6); seq++)
        {
            int trp = new[] { 30, 60 }[seq % 2], sub = rng.Next(3);
            float f0 = 800 + rng.Next(1500), dt = (float)rng.NextDouble();
            string msg = $"CQ {RandomCall(rng)} FN{rng.Next(10, 99)}";
            var o = new Q65DecodeOptions { TrPeriod = trp, SubMode = sub, NfQso = (int)f0, Ntol = 20, Depth = 3 | 16 | (seq % 2 == 0 ? 128 : 0) };
            int t0 = (nutc / (2 * trp) + 1) * 2 * trp;
            for (int p = 0; p < 5; p++)
            {
                var iw = SimQ65(rng, simPk, codec, trp, sub, [(msg, f0, dt, -26.5f - (float)rng.NextDouble() * 2)]);
                int sec = (t0 + 2 * p * trp) % 86400;
                Compare("media", iw, o, ToUtc(sec, trp), clear: p == 0);
            }
            nutc = (t0 + 10 * trp) % 86400;
        }

        // 3b) segnali deboli sulla frequenza RX: lista (q3) e AP (q1, q2, q3 con QSO in corso)
        string[] tails = ["EN37", "R-15", "RR73", "73", "-09", "RRR"];
        for (int p = 0; p < Math.Max(4, n / 3); p++)
        {
            int trp = new[] { 30, 60, 15 }[p % 3], sub = rng.Next(3);
            string mc = p % 2 == 0 ? "IU4QRW" : "K1ABC", hc = p % 2 == 0 ? "K1JT" : "W9XYZ";
            string msg = rng.Next(5) switch
            {
                0 => $"CQ {hc} FN20",
                1 => $"{mc} {RandomCall(rng)} JN{rng.Next(10, 99)}",
                _ => $"{mc} {hc} {tails[rng.Next(tails.Length)]}",
            };
            float f0 = 600 + rng.Next(2000);
            var iw = SimQ65(rng, simPk, codec, trp, sub, [(msg, f0, (float)rng.NextDouble() * 0.8f, -27f + (float)rng.NextDouble() * 6)]);
            var o = new Q65DecodeOptions
            {
                TrPeriod = trp, SubMode = sub, MyCall = mc, HisCall = hc, HisGrid = "FN20", NfQso = (int)f0 + rng.Next(-5, 6),
                Ntol = 20, Depth = 2 + rng.Next(2), QsoProgress = rng.Next(6),
            };
            nutc = (nutc + trp) % 86400;
            Compare("debole", iw, o, ToUtc(nutc, trp), clear: true);
        }

        // 4) contest NA VHF (Q65-60A) con lista dei corrispondenti
        for (int p = 0; p < Math.Max(2, n / 10); p++)
        {
            var sigs = new List<(string, float, float, float)>
            {
                ($"CQ TEST {RandomCall(rng)} FN{rng.Next(10, 99)}", 700f + rng.Next(200), 0.2f, -18f),
                ($"IU4QRW {RandomCall(rng)} EN{rng.Next(10, 99)}", 1600f + rng.Next(200), 0.5f, -22f + rng.Next(8)),
            };
            var iw = SimQ65(rng, simPk, codec, 60, 0, sigs);
            var o = new Q65DecodeOptions { TrPeriod = 60, SubMode = 0, MyCall = "IU4QRW", Contest = 1, Depth = 3, NfQso = 1650, Ntol = 100 };
            nutc = (nutc + 60) % 86400;
            Compare("contest", iw, o, ToUtc(nutc, 60));
        }

        // 5) deriva con ricerca drift
        for (int p = 0; p < Math.Max(2, n / 10); p++)
        {
            var iw = SimQ65(rng, simPk, codec, 60, 1, [($"CQ {RandomCall(rng)} JN54", 1500f, 0.4f, -20f)], driftHz: rng.Next(-20, 20));
            var o = new Q65DecodeOptions { TrPeriod = 60, SubMode = 1, NfQso = 1500, Ntol = 50, Depth = 3, MaxDrift = p % 2 == 0 ? 50 : 20 };
            nutc = (nutc + 60) % 86400;
            Compare("deriva", iw, o, ToUtc(nutc, 60));
        }

        Report($"Q65 ricezione: ana64/twkfreq/spec64 e q65_decode completo ({decodes} decodifiche: q0..q5 = {string.Join("/", types)}, {avgDecodes} da media; " +
               $"C# {tCs * 1000 / Stopwatch.Frequency} ms, WSJT-X {tRef * 1000 / Stopwatch.Frequency} ms) contro la DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>nutc per il decoder: hhmmss per T/R &lt; 60, hhmm per T/R &gt;= 60 (come WSJT-X).</summary>
    private static int ToUtc(int sec, int trp)
    {
        sec -= sec % trp;
        int h = sec / 3600, m = sec / 60 % 60, s = sec % 60;
        return trp >= 60 ? 100 * h + m : 10000 * h + 100 * m + s;
    }

    private static string RandomCall(Random rng)
    {
        const string L = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        string[] pre = ["K", "W", "N", "G", "F", "I", "DL", "VK", "JA", "IU"];
        return pre[rng.Next(pre.Length)] + rng.Next(10) + L[rng.Next(26)] + L[rng.Next(26)] + (rng.Next(2) == 0 ? L[rng.Next(26)].ToString() : "");
    }

    /// <summary>
    /// Q65 in uso: flusso in tempo reale (stesse decodifiche, anche mediate, della decodifica per periodi
    /// troncati all'istante di decodifica di WSJT-X, e della DLL), calendario, catena di trasmissione
    /// (toni e onda a 48 kHz uguali a WSJT-X, ricezione con DT 0) e un QSO Q65 tra due stazioni simulate.
    /// </summary>
    private static int TestQ65Realtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        var codec = new Q65Codec();
        var simPk = new MessagePacker77();
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

        // 1) flusso continuo a blocchi di 50 ms, Q65-30A con media: un segnale forte che cambia e uno debole ripetuto
        foreach (var (trp, sub) in new[] { (30, 0), (60, 1) })
        {
            int per = trp * 12000, n = trp == 30 ? nper : Math.Max(3, nper / 2);
            float fw = 1300 + rng.Next(400);
            string weak = $"CQ {RandomCall(rng)} FN{rng.Next(10, 99)}";
            var periods = new List<short[]>();
            for (int p = 0; p < n; p++)
            {
                var sigs = new List<(string, float, float, float)> { ($"K1ABC {RandomCall(rng)} {rng.Next(-20, 0):+00;-00}", 600f + rng.Next(300), 0.1f, -15f) };
                if (p % 2 == 0) sigs.Add((weak, fw, 0.3f, -27.5f));
                periods.Add(SimQ65(rng, simPk, codec, trp, sub, sigs));
            }
            var opts = new Ft8DecodeOptions { RxFrequencyHz = (int)fw, MyCall = "IU4QRW", Depth = 3 };
            var q65o = new Q65DecodeOptions { TrPeriod = trp, SubMode = sub, Ntol = 20, Depth = 16 };
            var got = new List<(DateTime, Q65Decode)>();
            using (var rt = new Ft8RealtimeDecoder(opts, mode: DigitalMode.Q65, q65: q65o))
            {
                rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Q65!.Value)); };
                for (int p = 0; p < n; p++)
                    for (int i = 0; i < per; i += 600)
                        rt.Write(periods[p].AsSpan(i, 600), t0.AddSeconds(trp * p + i / 12000.0));
                rt.Flush();
                rt.WaitIdle();
            }
            var want = new List<(DateTime, Q65Decode)>();
            var refl = new List<(DateTime, Q65Decode)>();
            int stop = (int)Math.Round(Ft8RealtimeDecoder.Q65DecodeAtSeconds(trp) * 12000);
            var mo = Ft8RealtimeDecoder.MergeQ65Options(opts, q65o);
            WsjtxReference.Q65DecodeRef(new short[per], mo, 0, newData: false, clearAverage: true);   // media della DLL azzerata
            using (var dec = new Q65Decoder())
                for (int p = 0; p < n; p++)
                {
                    var cut = new short[per];
                    periods[p].AsSpan(0, stop).CopyTo(cut);
                    var st = t0.AddSeconds(trp * p);
                    int utc = trp >= 60 ? st.Hour * 100 + st.Minute : st.Hour * 10000 + st.Minute * 100 + st.Second;
                    foreach (var d in dec.Decode(cut, mo, utc)) want.Add((st, d));
                    foreach (var d in WsjtxReference.Q65DecodeRef(cut, mo, utc)) refl.Add((st, d));
                }
            cases++;
            bool same = got.Count == want.Count && got.Zip(want).All(z => z.First.Item1 == z.Second.Item1 && SameQ65([z.First.Item2], [z.Second.Item2]))
                        && refl.Count == want.Count && refl.Zip(want).All(z => z.First.Item1 == z.Second.Item1 && SameQ65([z.First.Item2], [z.Second.Item2]));
            if (!same) Fail($"tempo reale Q65-{trp}{(char)('A' + sub)}: {got.Count} decodifiche dal flusso, {want.Count} dai periodi, {refl.Count} dalla DLL");
            int avg = got.Count(g => g.Item2.NUsed >= 2);
            Console.WriteLine($"  flusso Q65-{trp}{(char)('A' + sub)}: {n} periodi, {got.Count} decodifiche ({avg} dalla media), attese {want.Count}, DLL {refl.Count}");
        }

        // 2) calendario Q65: periodi di 60 s con audio a 1 s, di 15 s con audio a 0,5 s
        foreach (var (tr, now, slot, expect) in new (int, double, Ft8Slot?, double)[]
                 { (60, 0.0, null, 0), (60, 2.9, null, 0), (60, 3.1, null, 60), (60, 5.0, Ft8Slot.Odd, 60), (60, 61, Ft8Slot.Odd, 60), (60, 64, Ft8Slot.Odd, 180),
                   (15, 2.4, null, 0), (15, 2.6, null, 15), (120, 1, Ft8Slot.Odd, 120), (300, 400, null, 600) })
        {
            var r = Ft8Period.NextStart(t0.AddSeconds(now), slot, 2.0, DigitalMode.Q65, tr);
            cases++;
            if (r != t0.AddSeconds(expect)) Fail($"NextStart Q65-{tr} (+{now} s, {slot}): {r:HH:mm:ss}, atteso {t0.AddSeconds(expect):HH:mm:ss}");
        }
        cases++;
        if (Ft8Period.SlotOf(t0.AddSeconds(60), DigitalMode.Q65, 60) != Ft8Slot.Odd || Ft8Period.SlotOf(t0.AddSeconds(120), DigitalMode.Q65, 60) != Ft8Slot.Even
            || Math.Abs(Ft8Period.SignalSeconds(DigitalMode.Q65, 60) - 51.0) > 1e-9 || Ft8Period.TxAudioDelaySeconds(DigitalMode.Q65, 30) != 0.5)
            Fail("calendario Q65 errato");

        // 3) catena di trasmissione: toni = genq65, onda a 48 kHz = genwave di WSJT-X, ricezione con DT 0
        using (var dec = new Q65Decoder())
            for (int q = 0; q < 15; q++)
            {
                int tr = Q65Periods[q % 4], sub = rng.Next(tr == 15 ? 3 : 5);
                var enc = new Ft8Encoder(DigitalMode.Q65, tr, sub) { MyCall = "IU4QRW" };
                string text = q % 3 == 0 ? "CQ IU4QRW JN54" : q % 3 == 1 ? $"K1ABC IU4QRW {rng.Next(-30, 0):+00;-00}" : "K1ABC IU4QRW RR73";
                var m = enc.Encode(text);
                var refTones = new int[85];
                WsjtxReference.SetCalls("IU4QRW", "");
                string refSent = WsjtxReference.GenQ65(text, refTones, out _, out _);
                int nsps = Q65DecodeOptions.NspsOf(tr);
                // tutto il segnale (65 toni) sotto i 5000 Hz analizzati dal decoder
                float f0 = rng.Next(400, Math.Max(500, Math.Min(2000, (int)(4800 - 69 * (1 << sub) * 12000.0 / nsps))));
                var w48 = Ft8Encoder.Synthesize(m, f0);
                var refw = new float[w48.Length];
                WsjtxReference.GenWave(refTones, 85, 4 * nsps, 48000f, (1 << sub) * 12000.0 / nsps, f0, refw);
                cases++;
                if (!m.IsValid || m.Mode != DigitalMode.Q65 || m.TrPeriod != tr || m.Sent != refSent.TrimEnd() || !m.Tones.SequenceEqual(refTones) || Diff(w48, refw) > 0)
                { Fail($"trasmissione Q65-{tr}{(char)('A' + sub)} '{text}': diversa da WSJT-X"); continue; }
                var w12 = Ft8Encoder.Synthesize(m, f0, 12000);
                var x = new short[tr * 12000];
                int at = (int)(Ft8Period.TxAudioDelaySeconds(DigitalMode.Q65, tr) * 12000);
                for (int i = 0; i < x.Length; i++)
                {
                    float v = Gauss(rng, 300) + (i >= at && i - at < w12.Length ? 150 * w12[i - at] : 0);
                    x[i] = (short)Math.Clamp(MathF.Round(v), -32767, 32767);
                }
                var ds = dec.Decode(x, new Q65DecodeOptions { TrPeriod = tr, SubMode = sub, NfQso = (int)f0, Ntol = 20, MyCall = "K1ABC" }, 1000, clearAverage: true);
                cases++;
                float baud = 12000f / nsps;
                if (ds.Count != 1 || ds[0].Message != m.Sent || MathF.Abs(ds[0].FrequencyHz - f0) > baud || MathF.Abs(ds[0].Dt) > 0.1f * nsps / 1800)
                    Fail($"ricezione Q65-{tr}{(char)('A' + sub)} '{m.Sent}' a {f0} Hz: {(ds.Count == 0 ? "nessuna decodifica" : string.Join("; ", ds.Select(d => $"{d.Message} {d.FrequencyHz:0.0} Hz DT {d.Dt:0.000}")))}");
            }

        // 4) QSO Q65-15A completo: A chiama CQ, B risponde; audio, rumore e decoder veri in ogni periodo
        int qsos = 0;
        for (int trial = 0; trial < 2; trial++)
        {
            const int tr = 15;
            var stations = new[]
            {
                (Seq: new Ft8QsoSequencer("IU4QRW", "JN54") { Mode = DigitalMode.Q65, TrPeriod = tr, TxFrequencyHz = 1000 }, Enc: new Ft8Encoder(DigitalMode.Q65, tr, 0) { MyCall = "IU4QRW" }, Dec: new Q65Decoder(), Logs: new List<Ft8QsoLog>()),
                (Seq: new Ft8QsoSequencer("DL1ABC", "JO62") { Mode = DigitalMode.Q65, TrPeriod = tr, TxFrequencyHz = 1800 }, Enc: new Ft8Encoder(DigitalMode.Q65, tr, 0) { MyCall = "DL1ABC" }, Dec: new Q65Decoder(), Logs: new List<Ft8QsoLog>()),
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
                    if (req.Slot != Ft8Period.SlotOf(start, DigitalMode.Q65, tr)) Fail("QSO Q65: trasmissione nel periodo sbagliato");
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
                    var o = new Q65DecodeOptions
                    {
                        TrPeriod = tr, MyCall = st.Seq.MyCall, HisCall = st.Seq.DxCall ?? "", QsoProgress = st.Seq.QsoProgress,
                        NfQso = (int)Math.Round(st.Seq.DxFrequencyHz ?? st.Seq.TxFrequencyHz), Ntol = 50,
                    };
                    foreach (var d in st.Dec.Decode(pcm, o, start.Hour * 10000 + start.Minute * 100 + start.Second))
                        st.Seq.OnDecode(start, new Ft8Decode(d.Snr, d.Dt, d.FrequencyHz, d.SyncSnr, d.DecodeType, d.NUsed, d.Message));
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
                Fail($"QSO Q65 simulato {trial}: log A {la.Count}, B {lb.Count}");
                foreach (var t in trace) Console.WriteLine("     " + t);
            }
            if (trial == 0 && ok) foreach (var t in trace) Console.WriteLine("     " + t);
        }
        Report($"Q65 in uso: flusso in tempo reale con media, calendario, trasmissione e {qsos}/2 QSO simulati con decoder veri", cases, fails, sw);
        return fails;
    }
}