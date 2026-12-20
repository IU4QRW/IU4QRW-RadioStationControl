using System.Diagnostics;
using Ft8Decoder;
using Ft8Decoder.Codec;

/// <summary>
/// Confronto bit per bit tra il port C# (Ft8Decoder.Codec) e le routine originali di
/// WSJT-X nella DLL nativa: CRC14 + codifica LDPC, pack77/unpack77, BP/OSD.
/// </summary>
internal static partial class SelfTest
{
    // Messaggi di prova di WSJT-X (lib/ft8/ft8_testmsg.f90) + casi limite
    private static readonly string[] Corpus =
    [
        "TNX BOB 73 GL", "K1ABC RR73; W9XYZ <KH1/KH7Z> -08", "K1ABC W9XYZ 6A WI", "W9XYZ K1ABC R 17B EMA",
        "123456789ABCDEF012", "CQ K1ABC FN42", "K1ABC W9XYZ EN37", "W9XYZ K1ABC -11", "K1ABC W9XYZ R-09",
        "W9XYZ K1ABC RRR", "K1ABC W9XYZ 73", "K1ABC W9XYZ RR73", "CQ FD K1ABC FN42", "CQ TEST K1ABC/R FN42",
        "K1ABC/R W9XYZ EN37", "W9XYZ K1ABC/R R FN42", "K1ABC/R W9XYZ RR73", "CQ TEST K1ABC FN42",
        "W9XYZ <PJ4/K1ABC> -11", "<PJ4/K1ABC> W9XYZ R-09", "CQ W9XYZ EN37", "<YW18FIFA> W9XYZ -11",
        "W9XYZ <YW18FIFA> R-09", "<YW18FIFA> KA1ABC", "KA1ABC <YW18FIFA> -11", "<YW18FIFA> KA1ABC R-17",
        "<YW18FIFA> KA1ABC 73", "CQ G4ABC/P IO91", "CQ TEST G4ABC/P IO91", "<PA9XYZ> <G4ABC/P> 570123 IO91NP",
        "<G4ABC/P> <PA9XYZ> R 580071 JO22DB", "G4ABC/P PA9XYZ JO22", "PA9XYZ G4ABC/P RR73", "K1ABC W9XYZ 579 WI",
        "W9XYZ K1ABC R 589 MA", "K1ABC KA0DEF 559 MO", "TU; KA0DEF K1ABC R 569 MA", "KA1ABC G3AAA 529 0013",
        "TU; G3AAA K1ABC R 559 MA", "CQ KH1/KH7Z", "CQ PJ4/K1ABC", "PJ4/K1ABC <W9XYZ>", "<W9XYZ> PJ4/K1ABC RRR",
        "PJ4/K1ABC <W9XYZ> 73", "<W9XYZ> YW18FIFA", "YW18FIFA <W9XYZ> RRR", "<W9XYZ> YW18FIFA 73", "CQ YW18FIFA",
        "<KA1ABC> YW18FIFA RR73",
        // casi aggiuntivi
        "", " ", "cq k1abc fn42", "  K1ABC   W9XYZ   EN37  ", "CQ 145 K1ABC FN42", "CQ DX K1ABC FN42", "QRZ W9XYZ EN37",
        "DE K1ABC FN42", "K1ABC W9XYZ +05", "K1ABC W9XYZ R+05", "K1ABC W9XYZ -30", "K1ABC W9XYZ -50", "K1ABC W9XYZ +49",
        "K1ABC FN42 37", "PJ4/K1ABC 37", "K1ABC/7 30", "<K1ABC> FN42AB", "3DA0XYZ W9XYZ -11", "3XA1B W9XYZ 73",
        "K1ABC W9XYZ 32A WI", "K1ABC W9XYZ 16A EMA", "000000000000000001", "FFFFFF", "ZZZ", "HELLO WORLD!!",
        "K1ABC W9XYZ R FN42", "K1ABC W9XYZ R", "CQ", "CQ K1ABC", "K1ABC", "W9XYZ K1ABC 559 0013", "TU; W9XYZ K1ABC 579 X55",
        "K1ABC RR73; W9XYZ <KH1/KH7Z> +31", "K1ABC/P W9XYZ/P R JO22", "K1ABC W9XYZ/R -15", "QU1RK W9XYZ 73",
        "<...> W9XYZ 73", "VERYLONGCALL W9XYZ", "A B C D E F G H I J K L M N O P Q R S", "IU4ABC IK4XYZ JN54",
        "$DX K1ABC -12", "K1ABC W9XYZ 73 GL", "CQ_TEST K1ABC FN42", "K1ABC W9XYZ RR73;",
    ];

    public static int Run(Dictionary<string, string> o)
    {
        int seed = int.Parse(o.GetValueOrDefault("seed", "12345"));
        int nrand = int.Parse(o.GetValueOrDefault("n", "5000"));
        o_verbose = o.ContainsKey("v");
        var rng = new Random(seed);
        int fails = 0;
        Console.WriteLine($"selftest: seme {seed}, {nrand} casi casuali per gruppo");

        // Stesso stato (tabelle hash) della DLL. Il fuzz va prima dei messaggi: i casi di
        // comportamento indefinito di pack77 in WSJT-X possono far divergere le tabelle.
        var packer = new MessagePacker77();
        var only = o.TryGetValue("only", out var ol) ? ol.Split(',', StringSplitOptions.RemoveEmptyEntries) : null;
        bool G(string name) => only == null || only.Contains(name);
        string wavDir = o.GetValueOrDefault("wav") ?? FindTestData();
        if (G("decode")) fails += TestDecode(rng, wavDir, int.Parse(o.GetValueOrDefault("threads", "0")), packer);   // per primo: stato della DLL ancora vuoto
        if (G("msg")) fails += TestUnpackFuzz(rng, nrand * 6, packer);
        if (G("msg")) fails += TestMessages(rng, nrand, packer);
        if (G("ldpc")) fails += TestEncode(rng, nrand * 4);
        if (G("ldpc")) fails += TestLdpc(rng, nrand);
        if (G("sync8")) fails += TestSync8(rng, wavDir);
        if (G("ft8b")) fails += TestFt8b(rng, wavDir, packer);
        if (G("sub")) fails += TestSubtract(rng, wavDir, packer);
        if (G("a7a8")) fails += TestA7A8(rng, wavDir, packer);
        if (G("tx")) fails += TestTx(rng, nrand / 5, packer);
        if (G("stream")) fails += TestStream(rng, wavDir);
        if (G("cat")) fails += CatTest.Run(rng);
        if (G("qso")) fails += QsoTest.Run(rng);
        if (G("ft4tx")) fails += TestFt4Tx(rng, nrand / 5, packer);
        if (G("ft4rx")) fails += TestFt4Rx(rng, Math.Max(4, nrand / 250));
        if (G("ft4rt")) fails += TestFt4Realtime(rng, Math.Max(4, nrand / 500));
        if (G("q65tx")) fails += TestQ65Tx(rng, nrand / 5, packer);
        if (G("q65rx")) fails += TestQ65Rx(rng, Math.Max(6, nrand / 200), packer);
        if (G("q65rt")) fails += TestQ65Realtime(rng, Math.Max(4, nrand / 800));
        if (G("fst4tx")) fails += TestFst4Tx(rng, nrand / 5, packer);
        if (G("fst4rx")) fails += TestFst4Rx(rng, Math.Max(6, nrand / 200), packer);
        if (G("fst4rt")) fails += TestFst4Realtime(rng, Math.Max(4, nrand / 800));
        if (G("wsprtx")) fails += TestWsprTx(rng, nrand / 5);
        if (G("wsprrx")) fails += TestWsprRx(rng, Math.Max(6, nrand / 400));
        if (G("wsprrt")) fails += TestWsprRealtime(rng, Math.Max(3, nrand / 800));
        if (G("jt65tx")) fails += TestJt65Tx(rng, nrand * 2);
        if (G("jt9tx")) fails += TestJt9Tx(rng, nrand);
        if (G("msk144tx")) fails += TestMskTx(rng, nrand);
        if (G("msk144rx")) fails += TestMskRx(rng, Math.Max(6, nrand / 200), o.ContainsKey("v"));
        if (G("msk144rt")) fails += TestMskRealtime(rng, Math.Max(8, nrand / 150));
        if (G("jt9rt")) fails += TestJt9Realtime(rng, Math.Max(3, nrand / 400));
        if (G("jt9rx")) fails += TestJt9Rx(rng, Math.Max(4, nrand / 250), o.ContainsKey("v"));
        if (G("jt65rt")) fails += TestJt65Realtime(rng, Math.Max(3, nrand / 400));
        if (G("jt65rx")) fails += TestJt65Rx(rng, Math.Max(4, nrand / 250), o.ContainsKey("v"));
        if (G("jt4tx")) fails += TestJt4Tx(rng, nrand);
        if (G("jt4rx")) fails += TestJt4Rx(rng, Math.Max(10, nrand / 100), o.ContainsKey("v"));
        if (G("jt4rt")) fails += TestJt4Realtime(rng, Math.Max(4, nrand / 400));

        Console.WriteLine(fails == 0 ? "TUTTO IDENTICO ALLA DLL WSJT-X" : $"DIFFERENZE: {fails}");
        return fails == 0 ? 0 : 1;
    }

    private static int TestEncode(Random rng, int n)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0;
        var m = new byte[77]; var a = new byte[174]; var b = new byte[174];
        for (int t = 0; t < n; t++)
        {
            for (int i = 0; i < 77; i++) m[i] = (byte)rng.Next(2);
            Ldpc174_91.Encode(m, a);
            WsjtxReference.Encode174_91(m, b);
            if (!a.AsSpan().SequenceEqual(b)) { if (fails++ < 5) Console.WriteLine($"  encode diverso: {MessagePacker77.FromBits(m)}"); }
        }
        Report("CRC14 + encode174_91", n, fails, sw);
        return fails;
    }

    private static int TestMessages(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, count = 0, undefined = 0;
        var calls = new (string my, string dx)[] { ("", ""), ("K1ABC", "W9XYZ"), ("W9XYZ", "PJ4/K1ABC"), ("IU4ABC", "YW18FIFA"), ("", "KH1/KH7Z") };
        var msgs = Corpus.Concat(Enumerable.Range(0, n).Select(_ => RandomMessage(rng))).ToList();
        for (int k = 0; k < msgs.Count; k++)
        {
            if (k % 200 == 0)
            {
                var (my, dx) = calls[(k / 200) % calls.Length];
                cs.MyCall = my; cs.DxCall = dx;
                WsjtxReference.SetCalls(my, dx);
            }
            var msg = msgs[k];
            int i3a = -1, n3a = -1, i3b = -1, n3b = -1;
            var ca = cs.Pack77(msg, ref i3a, ref n3a);
            var cb = WsjtxReference.Pack77(msg, ref i3b, ref n3b);
            count++;
            if (cs.LastPackUndefined) { undefined++; continue; }   // WSJT-X legge variabili non inizializzate
            if (ca != cb || i3a != i3b || n3a != n3b)
            {
                if (fails++ < 10) Console.WriteLine($"  pack77 '{msg}': C# {i3a}.{n3a} {ca}\n{"",-17}WSJT {i3b}.{n3b} {cb}");
                continue;
            }
            if (cb.Any(c => c != '0' && c != '1')) continue;
            foreach (var nrx in new[] { 1, 0 })
            {
                var ua = cs.Unpack77(cb, nrx, out bool oka);
                var ub = WsjtxReference.Unpack77(cb, nrx, out bool okb);
                count++;
                if (ua != ub || oka != okb)
                    if (fails++ < 10) Console.WriteLine($"  unpack77 '{msg}' nrx={nrx}: C# '{ua}' {oka}  WSJT '{ub}' {okb}");
            }
        }
        Report($"pack77 / unpack77 (corpus + casuali; {undefined} esclusi: comportamento indefinito in WSJT-X)", count, fails, sw);
        return fails;
    }

    private static int TestUnpackFuzz(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, undefined = 0;
        var bits = new char[77];
        for (int t = 0; t < n; t++)
        {
            for (int i = 0; i < 77; i++) bits[i] = rng.Next(2) == 0 ? '0' : '1';
            // forza tipi diversi in modo uniforme
            int i3 = rng.Next(8), n3 = rng.Next(8);
            for (int i = 0; i < 3; i++) { bits[71 + i] = (char)('0' + ((n3 >> (2 - i)) & 1)); bits[74 + i] = (char)('0' + ((i3 >> (2 - i)) & 1)); }
            var c77 = new string(bits);
            int nrx = rng.Next(2);
            var ua = cs.Unpack77(c77, nrx, out bool oka);
            var ub = WsjtxReference.Unpack77(c77, nrx, out bool okb);
            if (ua == ub && oka == okb) continue;
            // WSJT-X a volte copia memoria non inizializzata nel testo (caratteri < 0x20):
            // il port mette spazi. Se e' l'unica differenza, il caso e' indefinito, non un errore.
            if (oka == okb && ub.Any(ch => ch < ' ') && new string(ub.Select(ch => ch < ' ' ? ' ' : ch).ToArray()) == ua)
            {
                undefined++;
                continue;
            }
            // WSPR tipo 3 (0.6) con griglia non valida: to_grid fallisce e grid6 resta non
            // inizializzata, quindi WSJT-X accoda al testo quello che trova in memoria
            // (cambia da una compilazione all'altra). Entrambi segnalano il fallimento.
            if (!oka && !okb && ua.Length > 0 && ub.StartsWith(ua, StringComparison.Ordinal) && c77[74..77] == "000" && c77[71..74] == "110")
            {
                undefined++;
                continue;
            }
            if (fails++ < 10) Console.WriteLine($"  fuzz {c77} nrx={nrx}: C# '{ua}' {oka}  WSJT '{ub}' {okb}");
        }
        Report($"unpack77 su bit casuali ({undefined} con memoria non inizializzata in WSJT-X)", n, fails, sw);
        return fails;
    }

    private static bool o_verbose;
    private static int TestLdpc(Random rng, int n)
    {
        var sw = Stopwatch.StartNew();
        var dec = new Ldpc174_91Decoder();
        int fails = 0, okCs = 0, okRef = 0, osd = 0;
        long tCs = 0, tRef = 0;
        var perCs = new long[7]; var perRef = new long[7];
        var m = new byte[77]; var cw = new byte[174]; var llr = new float[174]; var ap = new byte[174];
        var m91a = new byte[91]; var cwa = new byte[174]; var m91b = new byte[91]; var cwb = new byte[174];
        (int maxosd, int norder)[] cfg = [(-1, 0), (0, 1), (0, 2), (2, 2), (3, 3), (1, 4), (0, 0)];
        for (int t = 0; t < n; t++)
        {
            for (int i = 0; i < 77; i++) m[i] = (byte)rng.Next(2);
            Ldpc174_91.Encode(m, cw);
            double ebno = 1.0 + rng.NextDouble() * 4.0;            // dB, zona di transizione
            double sigma = Math.Sqrt(1.0 / (2.0 * (91.0 / 174.0) * Math.Pow(10, ebno / 10)));
            for (int i = 0; i < 174; i++)
            {
                double y = (2 * cw[i] - 1) + sigma * Gauss(rng);
                llr[i] = (float)(2.0 * y / (sigma * sigma)) * 0.4f;
            }
            Array.Clear(ap);
            if (rng.Next(4) == 0)   // ipotesi a priori sui primi 29 bit, come ft8b
                for (int i = 0; i < 29; i++) { ap[i] = 1; llr[i] = (2 * cw[i] - 1) * 7.0f; }
            var (maxosd, norder) = cfg[t % cfg.Length];
            long t0 = Stopwatch.GetTimestamp();
            var ra = dec.Decode(llr, 91, maxosd, norder, ap, m91a, cwa);
            long t1 = Stopwatch.GetTimestamp();
            var rb = WsjtxReference.Decode174_91(llr, 91, maxosd, norder, ap, m91b, cwb);
            long t2 = Stopwatch.GetTimestamp();
            tCs += t1 - t0; tRef += t2 - t1;
            perCs[t % cfg.Length] += t1 - t0; perRef[t % cfg.Length] += t2 - t1;
            if (rb.HardErrors >= 0) okRef++;
            if (ra.HardErrors >= 0) okCs++;
            if (rb.Type == 2) osd++;
            bool same = ra.Type == rb.Type && ra.HardErrors == rb.HardErrors;
            if (same && rb.HardErrors >= 0)
                same = BitConverter.SingleToInt32Bits(ra.Dmin) == BitConverter.SingleToInt32Bits(rb.Dmin) && cwa.AsSpan().SequenceEqual(cwb);
            if (!same && fails++ < 10)
                Console.WriteLine($"  ldpc t={t} osd={maxosd}/{norder}: C# {ra.Type}/{ra.HardErrors}/{ra.Dmin:R}  WSJT {rb.Type}/{rb.HardErrors}/{rb.Dmin:R}");
        }
        if (o_verbose) for (int i = 0; i < cfg.Length; i++)
            Console.WriteLine($"     maxosd={cfg[i].maxosd,2} norder={cfg[i].norder}: C# {perCs[i] * 1000.0 / Stopwatch.Frequency,8:0.0} ms   WSJT-X {perRef[i] * 1000.0 / Stopwatch.Frequency,8:0.0} ms");
        Report($"decode174_91 BP+OSD (riusciti {okRef}/{n}, di cui OSD {osd}; C# {tCs * 1000.0 / Stopwatch.Frequency:0} ms, WSJT-X {tRef * 1000.0 / Stopwatch.Frequency:0} ms)", n, fails, sw);
        return fails;
    }

    private static string FindTestData()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "testdata", "sim");
            if (Directory.Exists(p)) return p;
        }
        throw new DirectoryNotFoundException("testdata\\sim non trovata: usare --wav <cartella>");
    }

    private static int TestSync8(Random rng, string wavDir)
    {
        var sw = Stopwatch.StartNew();
        var files = Directory.GetFiles(wavDir, "*.wav").OrderBy(f => f).ToArray();
        using var sync = new Ft8Decoder.Dsp.Sync8();
        const int maxcand = 1000;
        var candA = new Ft8Decoder.Dsp.Ft8Candidate[maxcand];
        var candB = new float[3 * maxcand];
        var sbA = new float[1920]; var sbB = new float[1920];
        var dd = new float[180000];
        int fails = 0, cases = 0, totalCand = 0;
        long tCs = 0, tRef = 0;

        void Check(string name, int nfa, int nfb, float syncmin, int nfqso)
        {
            int fa1 = nfa, fb1 = nfb, fa2 = nfa, fb2 = nfb;
            long t0 = Stopwatch.GetTimestamp();
            int na = sync.Run(dd, ref fa1, ref fb1, syncmin, nfqso, candA, sbA);
            long t1 = Stopwatch.GetTimestamp();
            int nb = WsjtxReference.Sync8(dd, ref fa2, ref fb2, syncmin, nfqso, maxcand, candB, sbB);
            tCs += t1 - t0; tRef += Stopwatch.GetTimestamp() - t1;
            cases++; totalCand += nb;
            string? why = null;
            if (na != nb) why = $"ncand {na} vs {nb}";
            else if (fa1 != fa2 || fb1 != fb2) why = $"nfa/nfb {fa1}/{fb1} vs {fa2}/{fb2}";
            else
            {
                for (int i = 0; i < 1920 && why == null; i++)
                    if (BitConverter.SingleToInt32Bits(sbA[i]) != BitConverter.SingleToInt32Bits(sbB[i]))
                        why = $"sbase({i + 1}) {sbA[i]:R} vs {sbB[i]:R}";
                for (int i = 0; i < na && why == null; i++)
                {
                    var c = candA[i];
                    if (Bits(c.FrequencyHz) != Bits(candB[3 * i]) || Bits(c.Dt) != Bits(candB[3 * i + 1]) || Bits(c.Sync) != Bits(candB[3 * i + 2]))
                        why = $"cand {i + 1}: C# {c.FrequencyHz:R} {c.Dt:R} {c.Sync:R}  WSJT {candB[3 * i]:R} {candB[3 * i + 1]:R} {candB[3 * i + 2]:R}";
                }
            }
            if (why != null && fails++ < 10) Console.WriteLine($"  sync8 {name} nfa={nfa} nfb={nfb} syncmin={syncmin} nfqso={nfqso}: {why}");
        }

        foreach (var f in files)
        {
            var pcm = WavFile.ReadPcm16Mono12k(f);
            string name = Path.GetFileName(f);
            void Load(int nkeep) { Array.Clear(dd); for (int i = 0; i < Math.Min(nkeep, pcm.Length); i++) dd[i] = pcm[i]; }
            Load(180000); Check(name, 200, 4000, 1.3f, 1500);
            Check(name, 200, 4000, 2.1f, rng.Next(200, 4000));
            Check(name, 50, 5000, 1.3f, rng.Next(100, 4900));
            int fq = rng.Next(300, 3000); Check(name + " nagain", fq - 20, fq + 20, 1.3f, fq);
            Load(41 * 3456); Check(name + " nzhsym=41", 200, 4000, 1.3f, 1500);
            Load(47 * 3456); Check(name + " nzhsym=47", 200, 4000, 1.3f, 1500);
            // valori non interi, come dopo la sottrazione dei segnali
            Load(180000); for (int i = 0; i < dd.Length; i++) dd[i] = dd[i] * 0.37f + (float)(rng.NextDouble() - 0.5) * 3f;
            Check(name + " frazionario", 200, 4000, 1.3f, 1500);
        }
        Array.Clear(dd); Check("silenzio", 200, 4000, 1.3f, 1500);
        Report($"sync8 (+ get_spectrum_baseline) su {files.Length} WAV, {totalCand} candidati; C# {tCs * 1000.0 / Stopwatch.Frequency:0} ms, WSJT-X {tRef * 1000.0 / Stopwatch.Frequency:0} ms", cases, fails, sw);
        return fails;

        static int Bits(float v) => BitConverter.SingleToInt32Bits(v);
    }

    private static int TestFt8b(Random rng, string wavDir, MessagePacker77 packer)
    {
        var sw = Stopwatch.StartNew();
        var files = Directory.GetFiles(wavDir, "*.wav").OrderBy(f => f).ToArray();
        using var sync = new Ft8Decoder.Dsp.Sync8();
        using var ft8b = new Ft8Decoder.Dsp.Ft8b(packer);
        var cands = new Ft8Decoder.Dsp.Ft8Candidate[1000];
        var sbase = new float[1920];
        var dd = new float[180000];
        var apA = new int[58]; var a10A = new int[10]; var apB = new int[58]; var a10B = new int[10];
        var itB = new int[79];
        int fails = 0, cases = 0, decodes = 0, apDecodes = 0;
        long tCs = 0, tRef = 0;
        (string my, string his)[] calls = [("", ""), ("IU4ABC", "K1ABC"), ("K1ABC", "W9XYZ"), ("PJ4/K1ABC", "W9XYZ"), ("IU4ABC", "")];
        static int NInt(float x) => (int)MathF.Round(x, MidpointRounding.AwayFromZero);
        static int Bits(float v) => BitConverter.SingleToInt32Bits(v);

        for (int fi = 0; fi < files.Length; fi++)
        {
            var pcm = WavFile.ReadPcm16Mono12k(files[fi]);
            Array.Clear(dd);
            for (int i = 0; i < Math.Min(pcm.Length, dd.Length); i++) dd[i] = pcm[i];
            var (my, his) = calls[fi % calls.Length];
            int rxf = rng.Next(300, 3000);
            // Nella maggior parte dei file MyCall/HisCall vengono dal messaggio piu' debole
            // della verita', cosi' i passi AP (tipi 2..6) trovano davvero qualcosa.
            var truth = Path.ChangeExtension(files[fi], ".truth.txt");
            if (fi % 4 != 0 && File.Exists(truth))
            {
                var weakest = File.ReadAllLines(truth)
                    .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Where(p => p.Length >= 5 && p[3] != "CQ")
                    .OrderBy(p => float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
                if (weakest != null)
                {
                    my = weakest[3]; his = weakest[4];
                    rxf = (int)float.Parse(weakest[2], System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            int ncontest = fi % 7 == 6 ? rng.Next(0, 9) : 0;
            var o = new Ft8Decoder.Dsp.Ft8bOptions
            {
                MyCall = my, HisCall = his, ApOn = fi % 5 != 4, QsoProgress = fi % 6, Contest = ncontest,
                Depth = fi % 9 == 8 ? 2 : 3, Metric = (fi / 2) % 2 == 0 ? 1 : 2, Nzhsym = fi % 10 == 3 ? 41 : 50,
                Nagain = fi % 11 == 5, RxFrequencyHz = rxf, TxFrequencyHz = rng.Next(300, 3000),
            };
            string name = Path.GetFileName(files[fi]);
            Ft8Decoder.Dsp.Ft8b.ComputeApSymbols(packer, my, his, ncontest, apA, a10A);
            WsjtxReference.Ft8ApSet(my, his, ncontest, apB, a10B);
            if (!apA.SequenceEqual(apB) || !a10A.SequenceEqual(a10B))
                if (fails++ < 10) Console.WriteLine($"  ft8apset {name} '{my}' '{his}' {ncontest}: diversi");

            int nfa = 200, nfb = 4000;
            int nc = sync.Run(dd, ref nfa, ref nfb, o.Depth <= 2 ? 2.1f : 1.3f, o.RxFrequencyHz, cands, sbase);
            bool ndA = true, ndB = true;
            for (int c = 0; c < nc; c++)
            {
                float f1a = cands[c].FrequencyHz, xa = cands[c].Dt, f1b = f1a, xb = xa;
                float xbase = MathF.Pow(10.0f, 0.1f * (sbase[NInt(f1a / 3.125f) - 1] - 40.0f));
                long t0 = Stopwatch.GetTimestamp();
                var ra = ft8b.Decode(dd, ref ndA, o, ref f1a, ref xa, xbase, apA, a10A);
                long t1 = Stopwatch.GetTimestamp();
                var rb = WsjtxReference.Ft8b(dd, ref ndB, o, false, ref f1b, ref xb, xbase, apB, a10B, itB);
                tCs += t1 - t0; tRef += Stopwatch.GetTimestamp() - t1;
                cases++;
                if (rb.BadCrc == 0) { decodes++; if (rb.ApType > 0) apDecodes++; }
                string? why = null;
                if (Bits(f1a) != Bits(f1b) || Bits(xa) != Bits(xb)) why = $"f1/xdt {f1a:R}/{xa:R} vs {f1b:R}/{xb:R}";
                else if (ra.BadCrc != rb.BadCrc) why = $"nbadcrc {ra.BadCrc} vs {rb.BadCrc} ('{ra.Message}' / '{rb.Message}')";
                else if (ra.Pass != rb.Pass || ra.ApType != rb.ApType) why = $"ipass/iaptype {ra.Pass}/{ra.ApType} vs {rb.Pass}/{rb.ApType}";
                else if (ra.HardErrors != rb.HardErrors) why = $"nharderrors {ra.HardErrors} vs {rb.HardErrors}";
                else if (ra.HardErrors >= 0 && Bits(ra.Dmin) != Bits(rb.Dmin)) why = $"dmin {ra.Dmin:R} vs {rb.Dmin:R}";
                else if (ra.Message != rb.Message) why = $"msg '{ra.Message}' vs '{rb.Message}'";
                else if (Bits(ra.Snr) != Bits(rb.Snr)) why = $"xsnr {ra.Snr:R} vs {rb.Snr:R}";
                else if (ra.BadCrc == 0 && !ra.Tones.AsSpan().SequenceEqual(itB)) why = "itone";
                if (why != null && fails++ < 10)
                    Console.WriteLine($"  ft8b {name} cand {c + 1} f={cands[c].FrequencyHz} dt={cands[c].Dt}: {why}");
            }
        }
        Report($"ft8b (+ ft8apset, ft8_downsample, sync8d) su {files.Length} WAV, {decodes} decodifiche di cui {apDecodes} AP; C# {tCs * 1000.0 / Stopwatch.Frequency:0} ms, WSJT-X {tRef * 1000.0 / Stopwatch.Frequency:0} ms", cases, fails, sw);
        return fails;
    }

    /// <summary>Messaggi della verita' di un WAV: (snr, dt, freq, testo).</summary>
    private static List<(float Snr, float Dt, float Freq, string Msg)> ReadTruth(string wav)
    {
        var res = new List<(float, float, float, string)>();
        var truth = Path.ChangeExtension(wav, ".truth.txt");
        if (!File.Exists(truth)) return res;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var l in File.ReadAllLines(truth))
        {
            var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 4) continue;
            res.Add((float.Parse(p[0], ci), float.Parse(p[1], ci), float.Parse(p[2], ci), string.Join(' ', p.Skip(3))));
        }
        return res;
    }

    /// <summary>Toni FT8 di un messaggio (come genft8), null se non codificabile.</summary>
    private static int[]? Tones(MessagePacker77 packer, string msg)
    {
        int i3 = -1, n3 = -1;
        string c77 = packer.Pack77(msg, ref i3, ref n3);
        if (c77.Any(ch => ch != '0' && ch != '1')) return null;
        var bits = c77.Select(ch => (byte)(ch - '0')).ToArray();
        var t = new int[79];
        Ft8Tones.FromMessageBits(bits, t);
        return t;
    }

    private static int TestSubtract(Random rng, string wavDir, MessagePacker77 packer)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        long tCs = 0, tRef = 0;
        static int Bits(float v) => BitConverter.SingleToInt32Bits(v);

        // gen_ft8wave da sola, nelle due configurazioni usate (sottrazione e a8)
        var wa = new float[2 * 151680]; var wb = new float[2 * 151680];
        for (int n = 0; n < 40; n++)
        {
            var it = Enumerable.Range(0, 79).Select(_ => rng.Next(8)).ToArray();
            bool a8 = n % 2 == 1;
            int nsps = a8 ? 32 : 1920, nwave = 79 * nsps;
            float fs = a8 ? 200.0f : 12000.0f, f0 = a8 ? 0.0f : (float)(200 + rng.NextDouble() * 3000);
            Ft8Decoder.Dsp.Ft8Wave.Generate(it, 79, nsps, 2.0f, fs, f0, wa, nwave);
            WsjtxReference.GenFt8Wave(it, 79, nsps, 2.0f, fs, f0, wb, nwave);
            cases++;
            for (int i = 0; i < 2 * nwave; i++)
                if (Bits(wa[i]) != Bits(wb[i]))
                {
                    if (fails++ < 10) Console.WriteLine($"  gen_ft8wave nsps={nsps} f0={f0:R}: [{i}] {wa[i]:R} vs {wb[i]:R}");
                    break;
                }
        }

        var files = Directory.GetFiles(wavDir, "*.wav").OrderBy(f => f).ToArray();
        using var sub = new Ft8Decoder.Dsp.SignalSubtractor();
        var da = new float[180000]; var db = new float[180000];
        foreach (var f in files)
        {
            var pcm = WavFile.ReadPcm16Mono12k(f);
            Array.Clear(da);
            for (int i = 0; i < Math.Min(pcm.Length, da.Length); i++) da[i] = pcm[i];
            if (rng.Next(3) == 0) Array.Clear(da, 41 * 3456, 180000 - 41 * 3456);
            Array.Copy(da, db, da.Length);
            foreach (var (_, dt, freq, msg) in ReadTruth(f))
            {
                var it = Tones(packer, msg);
                if (it == null) continue;
                // stime realistiche: errori di qualche campione e frazioni di Hz
                float f0 = freq + (float)(rng.NextDouble() - 0.5) * 0.6f;
                float t0 = dt + 0.5f + (float)(rng.NextDouble() - 0.5) * 0.004f;
                if (rng.Next(10) == 0) t0 = dt + 0.5f + (float)(rng.NextDouble() - 0.5) * 0.04f;
                bool refine = rng.Next(2) == 0;
                long a = Stopwatch.GetTimestamp();
                sub.Subtract(da, it, f0, t0, refine);
                long b = Stopwatch.GetTimestamp();
                WsjtxReference.SubtractFt8(db, it, f0, t0, refine);
                tCs += b - a; tRef += Stopwatch.GetTimestamp() - b;
                cases++;
                for (int i = 0; i < da.Length; i++)
                    if (Bits(da[i]) != Bits(db[i]))
                    {
                        if (fails++ < 10) Console.WriteLine($"  subtractft8 {Path.GetFileName(f)} '{msg}' f0={f0:R} dt={t0:R} refine={refine}: dd({i + 1}) {da[i]:R} vs {db[i]:R}");
                        Array.Copy(db, da, da.Length);   // riallinea per i casi successivi
                        break;
                    }
            }
        }
        Report($"subtractft8 (+ gen_ft8wave) su {files.Length} WAV; C# {tCs * 1000.0 / Stopwatch.Frequency:0} ms, WSJT-X {tRef * 1000.0 / Stopwatch.Frequency:0} ms", cases, fails, sw);
        return fails;
    }

    private static int TestA7A8(Random rng, string wavDir, MessagePacker77 packer)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, a7ok = 0, a8ok = 0, n8 = 0;
        long t7c = 0, t7r = 0, t8c = 0, t8r = 0;
        static int Bits(float v) => BitConverter.SingleToInt32Bits(v);
        var files = Directory.GetFiles(wavDir, "*.wav").OrderBy(f => f).ToArray();
        using var ld = new Ft8Decoder.Dsp.Ft8ListDecoder(packer);
        var dd = new float[180000];
        string[] grids = ["FN42", "JN54", "IO91", "    ", "RR73"];

        for (int fi = 0; fi < files.Length; fi++)
        {
            var f = files[fi];
            var pcm = WavFile.ReadPcm16Mono12k(f);
            Array.Clear(dd);
            for (int i = 0; i < Math.Min(pcm.Length, dd.Length); i++) dd[i] = pcm[i];
            var truth = ReadTruth(f);
            string name = Path.GetFileName(f);
            bool ndA = true, ndB = true;
            float xbase = (float)(2e4 * Math.Exp(rng.NextDouble() * 3));

            // a7: coppie di nominativi della verita' (anche CQ e nominativi assenti)
            foreach (var (_, dt, freq, msg) in truth)
            {
                var w = msg.Split(' ');
                if (w.Length < 2) continue;
                string c1 = w[0], c2 = w[1], g4 = w.Length >= 3 && w[2].Length == 4 ? w[2] : "    ";
                if (c1 == "CQ" && w.Length >= 3) { c2 = w[1]; g4 = w[2].Length == 4 ? w[2] : "    "; }
                int r = rng.Next(10);
                if (r == 0) c2 = "W9XYZ";
                if (r == 1) g4 = grids[rng.Next(grids.Length)];
                if (r == 2) c1 = "<" + c1 + ">";
                float xa = dt + (float)(rng.NextDouble() - 0.5) * 0.08f, f1a = freq + (float)(rng.NextDouble() - 0.5) * 3f;
                float xb = xa, f1b = f1a;
                long t0 = Stopwatch.GetTimestamp();
                var ra = ld.A7d(dd, ref ndA, c1, c2, g4, ref xa, ref f1a, xbase);
                long t1 = Stopwatch.GetTimestamp();
                var rb = WsjtxReference.A7d(dd, ref ndB, c1, c2, g4, ref xb, ref f1b, xbase);
                t7c += t1 - t0; t7r += Stopwatch.GetTimestamp() - t1;
                cases++;
                if (rb.HardErrors >= 0) a7ok++;
                string? why = null;
                if (Bits(xa) != Bits(xb) || Bits(f1a) != Bits(f1b)) why = $"xdt/f1 {xa:R}/{f1a:R} vs {xb:R}/{f1b:R}";
                else if (ra.HardErrors != rb.HardErrors) why = $"nharderrors {ra.HardErrors} vs {rb.HardErrors} ('{ra.Message}' / '{rb.Message}')";
                else if (Bits(ra.Dmin) != Bits(rb.Dmin)) why = $"dmin {ra.Dmin:R} vs {rb.Dmin:R}";
                else if (ra.Message != rb.Message) why = $"msg '{ra.Message}' vs '{rb.Message}'";
                else if (Bits(ra.Snr) != Bits(rb.Snr)) why = $"xsnr {ra.Snr:R} vs {rb.Snr:R}";
                if (why != null && fails++ < 10) Console.WriteLine($"  a7d {name} '{c1}' '{c2}' '{g4}': {why}");
            }

            // a8: un caso ogni due file (e' lento: 206 messaggi x 118 ritardi)
            if (fi % 2 == 0 && truth.Count > 0)
            {
                var (_, _, freq, msg) = truth[rng.Next(truth.Count)];
                var w = msg.Split(' ');
                if (w.Length >= 2 && w[0] != "CQ")
                {
                    string my = w[0], his = w[1], grid = w.Length >= 3 && w[2].Length == 4 && char.IsLetter(w[2][0]) && char.IsDigit(w[2][2]) ? w[2] + "AB" : "JN54AB";
                    if (rng.Next(4) == 0) his = "W9XYZ";
                    float f1 = MathF.Round(freq + (float)(rng.NextDouble() - 0.5) * 8f);
                    float xa = -7f, sa = -7f, pa = -7f;
                    long t0 = Stopwatch.GetTimestamp();
                    string ma = ld.A8d(dd, my, his, grid, f1, ref xa, out float fa, ref sa, ref pa);
                    long t1 = Stopwatch.GetTimestamp();
                    var rb = WsjtxReference.A8d(dd, my, his, grid, f1);
                    t8c += t1 - t0; t8r += Stopwatch.GetTimestamp() - t1;
                    cases++; n8++;
                    if (rb.Message != "") a8ok++;
                    string? why = null;
                    if (ma != rb.Message) why = $"msg '{ma}' vs '{rb.Message}'";
                    else if (Bits(fa) != Bits(rb.FBest)) why = $"fbest {fa:R} vs {rb.FBest:R}";
                    else if (ma != "" && (Bits(xa) != Bits(rb.Xdt) || Bits(sa) != Bits(rb.Snr) || Bits(pa) != Bits(rb.Plog)))
                        why = $"xdt/xsnr/plog {xa:R}/{sa:R}/{pa:R} vs {rb.Xdt:R}/{rb.Snr:R}/{rb.Plog:R}";
                    if (why != null && fails++ < 10) Console.WriteLine($"  a8d {name} '{my}' '{his}' '{grid}' f1={f1}: {why}");
                }
            }
        }
        double ms(long t) => t * 1000.0 / Stopwatch.Frequency;
        Report($"ft8_a7d ({a7ok} decodifiche; C# {ms(t7c):0} ms, WSJT-X {ms(t7r):0} ms) + ft8_a8d ({n8} casi, {a8ok} decodifiche; C# {ms(t8c):0} ms, WSJT-X {ms(t8r):0} ms) su {files.Length} WAV", cases, fails, sw);
        return fails;
    }

    /// <summary>
    /// Decoder completo (ft8_decode, 41/47/50) C# contro la DLL, sulla stessa sequenza di periodi.
    /// Va eseguito per primo: lo stato globale della DLL (tabelle hash, a7) deve partire vuoto
    /// come quello della nuova istanza C#.
    /// </summary>
    private static int TestDecode(Random rng, string wavDir, int threads, MessagePacker77 packer)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, periods = 0, total = 0, n7 = 0, n8 = 0, nap = 0;
        long tCs = 0, tRef = 0;
        static int Bits(float v) => BitConverter.SingleToInt32Bits(v);
        var files = Directory.GetFiles(wavDir, "*.wav").OrderBy(f => f).ToArray();
        using var dec = new ManagedFt8Decoder();
        if (threads > 0) dec.MaxDegreeOfParallelism = threads;
        dec.ForceSpeculationMiss = Environment.GetEnvironmentVariable("FT8_FORCE_MISS") == "1";

        void Run(short[] pcm, int utc, Ft8DecodeOptions o, string name)
        {
            long t0 = Stopwatch.GetTimestamp();
            var a = dec.Decode(pcm, utc, o);
            long t1 = Stopwatch.GetTimestamp();
            var b = WsjtxFt8Decoder.Decode(pcm, utc, o);
            tCs += t1 - t0; tRef += Stopwatch.GetTimestamp() - t1;
            periods++; total += b.Count;
            n7 += b.Count(d => d.ApType == 7); n8 += b.Count(d => d.ApType == 8); nap += b.Count(d => d.ApType is > 0 and < 7);
            string? why = null;
            if (a.Count != b.Count) why = $"{a.Count} vs {b.Count} decodifiche";
            for (int i = 0; i < Math.Min(a.Count, b.Count) && why == null; i++)
            {
                var (x, y) = (a[i], b[i]);
                if (x.Message != y.Message || x.Snr != y.Snr || x.ApType != y.ApType || Bits(x.Dt) != Bits(y.Dt) ||
                    Bits(x.FrequencyHz) != Bits(y.FrequencyHz) || Bits(x.Quality) != Bits(y.Quality) || Bits(x.Sync) != Bits(y.Sync))
                    why = $"#{i + 1}: C# [{x.Snr} {x.Dt:R} {x.FrequencyHz:R} s={x.Sync:R} a{x.ApType} q={x.Quality:R} '{x.Message}']  WSJT [{y.Snr} {y.Dt:R} {y.FrequencyHz:R} s={y.Sync:R} a{y.ApType} q={y.Quality:R} '{y.Message}']";
            }
            if (why != null)
            {
                if (fails++ < 10)
                {
                    Console.WriteLine($"  decode {name} utc={utc:D6} depth={o.Depth} ap={o.EnableAp} '{o.MyCall}' '{o.HisCall}' '{o.HisGrid}' rx={o.RxFrequencyHz}: {why}");
                    if (o_verbose)
                    {
                        foreach (var d in a) Console.WriteLine($"     C#   {d}");
                        foreach (var d in b) Console.WriteLine($"     WSJT {d}");
                    }
                }
            }
        }

        // Copia piu' debole di un periodo (stesse stazioni): fa scattare a7 e a8
        short[] Weaker(short[] pcm)
        {
            double rms = Math.Sqrt(pcm.Average(v => (double)v * v));
            return pcm.Select(v => (short)Math.Clamp(Math.Round(v * 0.3 + Gauss(rng) * rms * 0.5), -32768, 32767)).ToArray();
        }

        var pcms = files.Select(WavFile.ReadPcm16Mono12k).ToArray();
        var utcs = files.Select(WavFile.UtcFromFileName).ToArray();
        // 1) sequenza normale, profondita' 3, AP senza nominativi
        var opt = new Ft8DecodeOptions { Depth = 3, EnableAp = true };
        for (int i = 0; i < files.Length; i++) Run(pcms[i], utcs[i], opt, Path.GetFileName(files[i]));

        // 2) periodo N, N+1, poi N+2 = N indebolito, con MyCall/HisCall/HisGrid da un messaggio di N
        int utc = 120000;
        for (int k = 0; k + 1 < files.Length && k < 12; k += 2)
        {
            var truth = ReadTruth(files[k]);
            var withGrid = truth.Where(t => t.Msg.Split(' ') is var w && w.Length == 3 && w[0] != "CQ" && w[2].Length == 4 &&
                char.IsLetter(w[2][0]) && char.IsLetter(w[2][1]) && char.IsDigit(w[2][2])).ToList();
            var pick = withGrid.Count > 0 ? withGrid[rng.Next(withGrid.Count)] : truth[rng.Next(truth.Count)];
            var ww = pick.Msg.Split(' ');
            var o2 = new Ft8DecodeOptions
            {
                Depth = k % 6 == 4 ? 2 : 3, EnableAp = true, QsoProgress = rng.Next(6),
                MyCall = ww[0] == "CQ" ? "IU4ABC" : ww[0], HisCall = ww[1], HisGrid = ww.Length >= 3 && ww[2].Length == 4 ? ww[2] : "JN54",
                RxFrequencyHz = (int)MathF.Round(pick.Freq),
            };
            string n0 = Path.GetFileName(files[k]);
            Run(pcms[k], utc, o2, n0);
            Run(pcms[k + 1], utc + 15, o2, Path.GetFileName(files[k + 1]));
            Run(Weaker(pcms[k]), utc + 30, o2, n0 + " indebolito");
            Run(Weaker(pcms[k + 1]), utc + 45, o2, Path.GetFileName(files[k + 1]) + " indebolito");
            utc += 100;
        }

        // 3) a8: il messaggio di HisCall e' sotto la soglia della decodifica normale (~ -23.5 dB)
        utc = 200000;
        for (int k = 0; k < Math.Min(8, files.Length); k++)
        {
            var truth = ReadTruth(files[k]).Where(t => t.Msg.Split(' ') is var w && w.Length >= 2 && w[0] != "CQ").ToList();
            if (truth.Count == 0) continue;
            var pick = truth.OrderByDescending(t => t.Snr).First();
            var ww = pick.Msg.Split(' ');
            double rms = Math.Sqrt(pcms[k].Average(v => (double)v * v));
            double fac = Math.Pow(10, (-23.5 - pick.Snr) / 20);
            var weak = pcms[k].Select(v => (short)Math.Clamp(Math.Round(v * fac + Gauss(rng) * rms), -32768, 32767)).ToArray();
            var o3 = new Ft8DecodeOptions
            {
                Depth = 3, EnableAp = true, QsoProgress = rng.Next(6), MyCall = ww[0], HisCall = ww[1],
                HisGrid = ww.Length >= 3 && ww[2].Length == 4 && char.IsLetter(ww[2][0]) ? ww[2] : "JN54",
                RxFrequencyHz = (int)MathF.Round(pick.Freq),
            };
            Run(weak, utc, o3, Path.GetFileName(files[k]) + $" a8 '{pick.Msg}'");
            utc += 15;
        }

        // 4) profondita' 1 e 2, AP spento
        for (int i = 0; i < Math.Min(6, files.Length); i++)
        {
            Run(pcms[i], utcs[i], new Ft8DecodeOptions { Depth = 1 + i % 2, EnableAp = i % 3 == 0, RxFrequencyHz = rng.Next(300, 3000) },
                Path.GetFileName(files[i]));
        }

        Report($"decoder completo (ft8_decode 41/47/50) su {periods} periodi, {total} decodifiche ({nap} AP, {n7} a7, {n8} a8); C# {tCs * 1000.0 / Stopwatch.Frequency:0} ms, WSJT-X {tRef * 1000.0 / Stopwatch.Frequency:0} ms", periods, fails, sw);
        // la DLL ora ha in memoria i nominativi decodificati (tabelle hash di packjt77): il packer C#
        // dei gruppi successivi riparte dallo stesso stato, che il decoder C# ha raggiunto identico
        packer.CopyFrom(dec.Packer);
        return fails;
    }

    /// <summary>
    /// Ft8RealtimeDecoder: gli stessi periodi passati come flusso continuo (blocchi di lunghezza
    /// casuale, ore con un po' di rumore) devono dare esattamente le decodifiche del decoder a
    /// file sulla stessa sequenza. Poi: partenza a periodo iniziato, buco nel flusso, orologio
    /// della scheda audio che deriva.
    /// </summary>
    private static int TestStream(Random rng, string wavDir)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, total = 0;
        var files = Directory.GetFiles(wavDir, "*.wav").OrderBy(f => f).ToArray();
        var pcms = files.Select(f => WavFile.ReadPcm16Mono12k(f)).ToArray();
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var starts = files.Select(f => { int u = WavFile.UtcFromFileName(f); return day + new TimeSpan(u / 10000, u / 100 % 100, u % 100); }).ToArray();
        // MyCall/HisCall/HisGrid da un messaggio della verita', cosi' possono scattare AP, a7 e a8
        var opts = new Ft8DecodeOptions { Depth = 3, RxFrequencyHz = 1500 };
        var tm = ReadTruth(files[0]).Select(t => t.Msg.Split(' ')).FirstOrDefault(p => p.Length == 3 && p[0] != "CQ" && p[2].Length == 4 && char.IsLetter(p[2][0]));
        if (tm != null) opts = opts with { MyCall = tm[0], HisCall = tm[1], HisGrid = tm[2], RxFrequencyHz = 1500 };

        // stream(i): campioni del periodo i come li vede il flusso (zeri prima di skip0 nel primo)
        void Scenario(string name, int skip0, double jitterMs, int gapPeriod, int gapStart, int gapLen)
        {
            // atteso: decoder a file sulla stessa sequenza, con gli stessi zeri
            var expected = new List<List<Ft8Decode>>();
            using (var batch = new ManagedFt8Decoder())
                for (int i = 0; i < files.Length; i++)
                {
                    var p = (short[])pcms[i].Clone();
                    if (i == 0) Array.Clear(p, 0, skip0);
                    if (i == gapPeriod) Array.Clear(p, gapStart, gapLen);
                    expected.Add(batch.Decode(p, WavFile.UtcFromFileName(files[i]), opts));
                }

            var got = new Dictionary<DateTime, List<Ft8Decode>>();
            using (var rt = new Ft8RealtimeDecoder(opts))
            {
                rt.Decoded += d => { lock (got) { if (!got.TryGetValue(d.PeriodStartUtc, out var l)) got[d.PeriodStartUtc] = l = []; l.Add(d.Decode); } };
                rt.Error += ex => { Console.WriteLine($"     {name}: errore {ex.Message}"); Interlocked.Increment(ref fails); };
                for (int i = 0; i < files.Length; i++)
                {
                    int k = i == 0 ? skip0 : 0;
                    while (k < 180000)
                    {
                        if (i == gapPeriod && k == gapStart) k += gapLen;   // campioni mai arrivati
                        int len = Math.Min(rng.Next(1, 4000), 180000 - k);
                        if (i == gapPeriod && k < gapStart) len = Math.Min(len, gapStart - k);
                        // il primo blocco e' esatto: un errore iniziale d'orologio sposterebbe tutto
                        double jit = i == 0 && k == skip0 ? 0 : (rng.NextDouble() * 2 - 1) * jitterMs;
                        var t = starts[i].AddTicks((long)Math.Round(k * (double)TimeSpan.TicksPerSecond / 12000 + jit * TimeSpan.TicksPerMillisecond));
                        rt.Write(pcms[i].AsSpan(k, len), t);
                        k += len;
                    }
                }
                rt.WaitIdle();
            }
            int bad = 0;
            for (int i = 0; i < files.Length; i++)
            {
                cases++;
                var g = got.GetValueOrDefault(starts[i]) ?? [];
                total += g.Count;
                if (!g.SequenceEqual(expected[i]))
                {
                    bad++;
                    if (o_verbose || bad <= 3)
                        Console.WriteLine($"     {name}, {Path.GetFileName(files[i])}: flusso {g.Count} decodifiche, file {expected[i].Count}");
                }
            }
            fails += bad;
        }

        Scenario("flusso continuo", 0, 0, -1, 0, 0);
        Scenario("ore con rumore +-20 ms", 0, 20, -1, 0, 0);
        Scenario("partenza a periodo iniziato", rng.Next(12000, 120000), 10, -1, 0, 0);
        int gp = files.Length / 2;
        Scenario("buco di 0,3 s nel flusso", 0, 0, gp, rng.Next(20000, 120000), 3600);

        // Orologio della scheda audio veloce di 300 ppm: il flusso si deve riallineare e
        // restare entro la tolleranza, con un passaggio 41/47/50 per periodo.
        {
            int stages = 0;
            double worst = 0;
            using var rt = new Ft8RealtimeDecoder(opts with { Depth = 1 }) { MaxDegreeOfParallelism = Environment.ProcessorCount };
            rt.StageCompleted += _ => Interlocked.Increment(ref stages);
            long written = 0;
            for (int i = 0; i < files.Length; i++)
                for (int k = 0; k < 180000; k += 600)
                {
                    // 600 campioni della scheda durano 600/(12000*(1+300e-6)) s veri
                    var t = starts[0].AddSeconds(written / (12000.0 * (1 + 300e-6)));
                    rt.Write(pcms[i].AsSpan(k, 600), t);
                    written += 600;
                    worst = Math.Max(worst, Math.Abs((rt.StreamTimeUtc!.Value - t.AddSeconds(600 / 12000.0)).TotalSeconds));
                }
            rt.Flush();
            rt.WaitIdle();
            cases++;
            bool ok = worst <= rt.ClockToleranceSeconds + 0.01 && stages >= 3 * files.Length - 1;
            if (!ok) { fails++; Console.WriteLine($"     deriva 300 ppm: scarto massimo {worst * 1000:0} ms, passaggi {stages}"); }
            else if (o_verbose) Console.WriteLine($"     deriva 300 ppm: scarto massimo {worst * 1000:0} ms, passaggi {stages}");
        }

        Report($"Ft8RealtimeDecoder (flusso, partenza a meta', buco, deriva) contro il decoder a file su {files.Length} periodi, {total} decodifiche", cases, fails, sw);
        return fails;
    }

    /// <summary>
    /// Trasmissione: genft8 (messaggio -> bit e toni) e gen_ft8wave reale contro la DLL, bit per
    /// bit; poi andata e ritorno: segnali sintetizzati a 48 kHz (come li trasmette WSJT-X),
    /// riportati a 12 kHz con rumore, devono essere decodificati con frequenza e DT giusti.
    /// </summary>
    private static int TestTx(Random rng, int n, MessagePacker77 cs)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, undefined = 0;

        // 1) genft8
        var calls = new (string my, string dx)[] { ("", ""), ("K1ABC", "W9XYZ"), ("IU4ABC", "YW18FIFA") };
        var msgs = Corpus.Concat(Enumerable.Range(0, n).Select(_ => RandomMessage(rng))).ToList();
        Span<byte> ba = stackalloc byte[77], bb = stackalloc byte[77];
        Span<int> ta = stackalloc int[79], tb = stackalloc int[79];
        for (int k = 0; k < msgs.Count; k++)
        {
            if (k % 200 == 0)
            {
                var (my, dx) = calls[(k / 200) % calls.Length];
                cs.MyCall = my; cs.DxCall = dx;
                WsjtxReference.SetCalls(my, dx);
            }
            string sa = Ft8Decoder.Dsp.Ft8ListDecoder.GenFt8(cs, msgs[k], ba, ta, out int i3a, out int n3a, null);
            var (sb, i3b, n3b) = WsjtxReference.GenFt8(msgs[k], bb, tb);
            cases++;
            if (cs.LastPackUndefined) { undefined++; continue; }
            if (sa != sb || i3a != i3b || n3a != n3b || !ba.SequenceEqual(bb) || !ta.SequenceEqual(tb))
            {
                if (fails++ < 10) Console.WriteLine($"  genft8 '{msgs[k]}': C# '{sa.TrimEnd()}' {i3a}.{n3a}, WSJT '{sb.TrimEnd()}' {i3b}.{n3b}");
            }
        }

        // 2) forma d'onda reale a 48000 (WSJT-X), 44100 e 12000 Hz
        int waves = 0;
        foreach (int fs in new[] { 48000, 44100, 12000 })
            for (int q = 0; q < (fs == 12000 ? 60 : 20); q++)
            {
                var tones = Enumerable.Range(0, 79).Select(_ => rng.Next(8)).ToArray();
                float f0 = (float)(100 + rng.NextDouble() * 2900);
                if (q % 5 == 0) f0 = rng.Next(100, 3000);   // frequenze intere, come la "Tx" di WSJT-X
                var a = Ft8Encoder.Synthesize(tones, f0, fs);
                var b = new float[a.Length];
                WsjtxReference.GenFt8WaveReal(tones, 79, fs / 25 * 4, 2.0f, fs, f0, b, b.Length);
                cases++; waves++;
                int bad = 0;
                for (int i = 0; i < a.Length; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) bad++;
                if (bad > 0 && fails++ < 10) Console.WriteLine($"  gen_ft8wave reale fs={fs} f0={f0}: {bad} campioni diversi");
            }

        // 3) andata e ritorno con il decoder
        int sent = 0, found = 0, missed = 0;
        var enc = new Ft8Encoder();
        using var dec = new ManagedFt8Decoder();
        string L(int k) => new(Enumerable.Range(0, k).Select(_ => (char)('A' + rng.Next(26))).ToArray());
        string Callsign() => $"{L(2)}{rng.Next(10)}{L(rng.Next(1, 4))}";
        string GridSq() => $"{(char)('A' + rng.Next(18))}{(char)('A' + rng.Next(18))}{rng.Next(10)}{rng.Next(10)}";
        for (int period = 0; period < 6; period++)
        {
            var dd = new double[180000];
            for (int i = 0; i < dd.Length; i++) dd[i] = 100.0 * Gauss(rng);
            var truth = new List<(string Msg, float F0, float Dt, double Snr)>();
            for (int s = 0; s < 8; s++)
            {
                string m = rng.Next(4) switch
                {
                    0 => $"CQ {Callsign()} {GridSq()}",
                    1 => $"{Callsign()} {Callsign()} {GridSq()}",
                    2 => $"{Callsign()} {Callsign()} {(rng.Next(2) == 0 ? "R" : "")}{rng.Next(-24, 10):+00;-00}",
                    _ => $"{Callsign()} {Callsign()} RR73",
                };
                var tx = enc.Encode(m);
                if (!tx.IsValid) { fails++; Console.WriteLine($"  Ft8Encoder: '{m}' non codificabile"); continue; }
                float f0 = rng.Next(0, 2) == 0 ? 300 + s * 320 + rng.Next(0, 200) : 300 + s * 320 + (float)rng.NextDouble() * 200;
                float dt = (float)(rng.NextDouble() * 1.6 - 0.4);
                double snr = -14 + rng.NextDouble() * 10;
                double amp = 100.0 * Math.Sqrt(2 * 2500.0 / 6000.0) * Math.Pow(10, snr / 20);
                var w48 = Ft8Encoder.Synthesize(tx.Tones, f0);   // forma d'onda di trasmissione a 48 kHz
                int start = (int)Math.Round((0.5 + dt) * 12000);
                for (int i = 0; 4 * i < w48.Length; i++)
                {
                    int j = start + i;
                    if (j >= 0 && j < dd.Length) dd[j] += amp * w48[4 * i];   // 48 -> 12 kHz (segnale a banda stretta)
                }
                truth.Add((tx.Sent, f0, dt, snr));
            }
            var pcm = dd.Select(v => (short)Math.Clamp(Math.Round(v), -32767, 32767)).ToArray();
            var got = dec.Decode(pcm, 120000 + period * 15, new Ft8DecodeOptions { Depth = 3, EnableAp = false });
            foreach (var t in truth)
            {
                sent++; cases++;
                var d = got.FirstOrDefault(g => g.Message == t.Msg);
                // stima di frequenza del decoder (identico a WSJT-X): +-2 Hz con rumore (toni a 6,25 Hz)
                if (d.Message != null && Math.Abs(d.FrequencyHz - t.F0) < 2.5f && Math.Abs(d.Dt - t.Dt) < 0.08f) found++;
                else if (d.Message == null && ++missed <= 2) { if (o_verbose) Console.WriteLine($"  andata e ritorno: '{t.Msg}' snr {t.Snr:0.0} non decodificato (tollerato)"); }
                else if (fails++ < 10)
                    Console.WriteLine($"  andata e ritorno: '{t.Msg}' f0 {t.F0:0.0} dt {t.Dt:0.00} snr {t.Snr:0.0} -> " +
                                      (d.Message == null ? "non decodificato" : $"f {d.FrequencyHz:0.0} dt {d.Dt:0.00}"));
            }
        }

        // 4) scelta del periodo di trasmissione (inizio nominale dell'audio a +0,5 s, ritardo max 2 s)
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        foreach (var (now, slot, expect) in new (double, Ft8Slot?, double)[]
                 { (0.3, null, 0), (2.4, null, 0), (2.6, null, 15), (3.0, Ft8Slot.Even, 30), (0.3, Ft8Slot.Odd, 15),
                   (14.9, Ft8Slot.Odd, 15), (16.0, Ft8Slot.Even, 30), (16.0, Ft8Slot.Odd, 15), (44.0, Ft8Slot.Even, 60), (59.99, null, 60) })
        {
            cases++;
            var got = Ft8Period.NextStart(t0.AddSeconds(now), slot, 2.0);
            if (got != t0.AddSeconds(expect) && fails++ < 10)
                Console.WriteLine($"  NextPeriodStart(+{now} s, {slot}): {got:HH:mm:ss.fff}, atteso {t0.AddSeconds(expect):HH:mm:ss}");
        }

        Report($"trasmissione: genft8 ({msgs.Count} messaggi, {undefined} esclusi) e gen_ft8wave reale ({waves} forme d'onda) contro la DLL; " +
               $"andata e ritorno {found}/{sent} decodificati con frequenza e DT giusti", cases, fails, sw);
        return fails;
    }

    private static void Report(string name, int n, int fails, Stopwatch sw) =>
        Console.WriteLine($"{(fails == 0 ? "OK  " : "FAIL")} {name}: {n} casi, {fails} differenze ({sw.ElapsedMilliseconds} ms)");

    private static double Gauss(Random r)
    {
        double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    private static string RandomMessage(Random r)
    {
        string[] pfx = ["K1", "W9", "N2", "G4", "F5", "DL1", "I2", "IK4", "EA3", "JA1", "VK2", "PY2", "3DA0", "3X", "KH1/KH", "PJ4/K1", "YW18", "Q", "1A", "4X"];
        const string L = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        string Call()
        {
            var c = pfx[r.Next(pfx.Length)] + new string(Enumerable.Range(0, r.Next(1, 4)).Select(_ => L[r.Next(26)]).ToArray());
            int k = r.Next(12);
            if (k == 0) c += "/P";
            else if (k == 1) c += "/R";
            else if (k == 2) c = "<" + c + ">";
            else if (k == 3) c += "/" + r.Next(10);
            return c;
        }
        string Grid() => $"{(char)('A' + r.Next(19))}{(char)('A' + r.Next(19))}{r.Next(10)}{r.Next(10)}";
        string Rpt() => $"{r.Next(-60, 60):+00;-00}";
        return r.Next(16) switch
        {
            0 => $"CQ {Call()} {Grid()}",
            1 => $"{Call()} {Call()} {Grid()}",
            2 => $"{Call()} {Call()} {Rpt()}",
            3 => $"{Call()} {Call()} R{Rpt()}",
            4 => $"{Call()} {Call()} {(r.Next(3) switch { 0 => "RRR", 1 => "RR73", _ => "73" })}",
            5 => $"CQ {(r.Next(2) == 0 ? r.Next(1000).ToString("000") : new string(Enumerable.Range(0, r.Next(1, 5)).Select(_ => L[r.Next(26)]).ToArray()))} {Call()} {Grid()}",
            6 => $"{Call()} RR73; {Call()} <{Call().Trim('<', '>')}> {Rpt()}",
            7 => $"{Call()} {Call()} {(r.Next(2) == 0 ? "R " : "")}{r.Next(1, 34)}{(char)('A' + r.Next(8))} {(r.Next(2) == 0 ? "EMA" : "WI")}",
            8 => $"{(r.Next(2) == 0 ? "TU; " : "")}{Call()} {Call()} {(r.Next(2) == 0 ? "R " : "")}5{r.Next(10)}9 {(r.Next(2) == 0 ? "MA" : r.Next(10000).ToString("0000"))}",
            9 => $"<{Call().Trim('<', '>')}> <{Call().Trim('<', '>')}> {(r.Next(2) == 0 ? "R " : "")}{r.Next(510000, 600000)} {Grid()}{(char)('A' + r.Next(24))}{(char)('A' + r.Next(24))}",
            10 => $"{Call()} {Grid()} {r.Next(0, 70)}",
            11 => $"{Call()} {r.Next(0, 70)}",
            12 => new string(Enumerable.Range(0, r.Next(1, 20)).Select(_ => " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ+-./?abc;<>"[r.Next(46)]).ToArray()),
            13 => string.Concat(Enumerable.Range(0, r.Next(1, 19)).Select(_ => "0123456789ABCDEF"[r.Next(16)])),
            14 => $"CQ {Call()}",
            _ => $"{Call()} {Call()}",
        };
    }
}



