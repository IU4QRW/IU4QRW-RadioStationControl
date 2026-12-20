using System.Diagnostics;
using System.Text;
using Ft8Decoder;
using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

/// <summary>Prove WSPR contro la DLL di WSJT-X (wsprd e genwspr).</summary>
internal static partial class SelfTest
{
    private static string RandomWsprAny(Random rng) => rng.Next(6) switch
    {
        0 => $"{RandomCall(rng)} {RandomGrid4(rng)} {rng.Next(-5, 70)}",
        1 => $"{(char)('A' + rng.Next(26))}{(char)('A' + rng.Next(26))}{rng.Next(10)}/{RandomCall(rng)} {WsprPowers[rng.Next(WsprPowers.Length)]}",
        2 => $"{RandomCall(rng)}/{(char)('A' + rng.Next(26))} {WsprPowers[rng.Next(WsprPowers.Length)]}",
        3 => $"{RandomCall(rng)}/{rng.Next(10, 99)} {WsprPowers[rng.Next(WsprPowers.Length)]}",
        _ => RandomWsprMessage(rng),
    };

    /// <summary>nhash, codice convoluzionale, metriche, Fano, OSD, genwspr, unpk_ e ricodifica al bit.</summary>
    private static int TestWsprTx(Random rng, int n)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, invalid = 0, fanoOk = 0, osdCases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        // 1) nhash
        for (int q = 0; q < 2000; q++)
        {
            var key = new byte[rng.Next(0, 30)];
            for (int i = 0; i < key.Length; i++) key[i] = (byte)rng.Next(32, 127);
            cases++;
            if (WsprCodec.NhashRaw(key) != WsjtxReference.WsprNhash(key)) Fail($"nhash '{Encoding.ASCII.GetString(key)}'");
        }

        // 2) codice convoluzionale e tabella delle metriche
        var data = new byte[11];
        var sa = new byte[176]; var sb = new byte[176];
        for (int q = 0; q < 500; q++)
        {
            rng.NextBytes(data.AsSpan(0, 7));
            data[6] &= 0xC0;
            for (int i = 7; i < 11; i++) data[i] = 0;
            WsprCodec.ConvEncode(sa, data, 11);
            WsjtxReference.WsprConvEncode(sb, data);
            cases++;
            if (!sa.AsSpan().SequenceEqual(sb)) Fail("encode");
        }
        foreach (float bias in new[] { 0.45f, 0.42f, 0.5f, 0.3f })
        {
            cases++;
            if (!WsprCodec.MetricTable(bias).AsSpan().SequenceEqual(WsjtxReference.WsprMetricTable(bias))) Fail($"mettab {bias}");
        }

        // 3) Fano e OSD su parole di codice rumorose
        var fano = new WsprFano();
        var osd = new WsprOsd();
        var mettab = WsprCodec.MetricTable();
        var soft = new byte[162]; var fs = new float[162];
        var da = new byte[11]; var db = new byte[11];
        var ca = new byte[162]; var cb = new byte[162];
        for (int q = 0; q < n; q++)
        {
            rng.NextBytes(data.AsSpan(0, 7));
            data[6] &= 0xC0;
            for (int i = 7; i < 11; i++) data[i] = 0;
            WsprCodec.ConvEncode(sa, data, 11);
            float amp = (float)(10 + rng.NextDouble() * 60), sigma = 50f;
            for (int i = 0; i < 162; i++)
            {
                float v = (sa[i] == 1 ? amp : -amp) + (float)(sigma * Gauss(rng));
                v = MathF.Max(-128, MathF.Min(127, v));
                soft[i] = (byte)(int)(v + 128);
                fs[i] = soft[i] - 128.0f;
            }
            uint maxc = q % 3 == 0 ? 10000u : 500u;
            Array.Clear(da); Array.Clear(db);
            int ra = fano.Decode(out uint ma, out uint cya, out uint npa, da, soft, 81, mettab, 60, maxc);
            int rb = WsjtxReference.WsprFano(out uint mb, out uint cyb, out uint npb, db, soft, 81, mettab, 60, maxc);
            cases++;
            // in caso di timeout i byte di uscita vengono da nodi mai visitati (memoria non inizializzata in C)
            if (ra != rb || ma != mb || cya != cyb || npa != npb || (ra == 0 && !da.AsSpan().SequenceEqual(db)))
                Fail($"fano r {ra}/{rb} metric {ma}/{mb} cycles {cya}/{cyb} maxnp {npa}/{npb}");
            if (ra == 0) fanoOk++;
            if (q % 4 == 0)
            {
                int nd = q % 20 == 0 ? 1 + rng.Next(5) : 4;
                int ndA = nd;
                osd.Decode(fs, ref ndA, ca, out int nha, out float dma);
                WsjtxReference.WsprOsd(fs, nd, cb, out int nhb, out float dmb);
                cases++; osdCases++;
                if (!ca.AsSpan().SequenceEqual(cb) || nha != nhb || BitConverter.SingleToInt32Bits(dma) != BitConverter.SingleToInt32Bits(dmb))
                    Fail($"osdwspr ndeep {nd}: nhard {nha}/{nhb} dmin {dma}/{dmb}");
            }
        }

        // 4) genwspr
        var msgs = new List<string> { "K1ABC FN42 37", "PJ4/K1ABC 37", "K1ABC/P 37", "K1ABC/12 33", "<PJ4/K1ABC> FK52UD 37",
            "<K1ABC> FN42 37", "IU4QRW JN54 30", "3DA0XYZ KG53 20", "3XA1BC IJ12 10", "IU4QRW JN54", "HELLO", "" };
        for (int q = 0; q < n; q++) msgs.Add(RandomWsprAny(rng));
        var ta = new int[162]; var tb = new int[162];
        foreach (var m in msgs)
        {
            cases++;
            if (!WsprMessage.GenWspr(m, ta)) { invalid++; continue; }
            if (o_verbose) Console.Error.WriteLine($"genwspr '{m}'");
            WsjtxReference.GenWspr(m, tb);
            if (!ta.AsSpan().SequenceEqual(tb)) Fail($"genwspr '{m}'");
        }

        // 5) unpk_ e get_wspr_channel_symbols con le tabelle dei nominativi
        var ht = new WsprHashTable();
        var hb = new byte[32768 * 13]; var lb = new byte[32768 * 5];
        var clp = new byte[23]; var csb = new byte[13];
        var msg = new sbyte[11];
        var syA = new byte[162]; var syB = new byte[162];
        int unpkCases = 0, chCases = 0;
        for (int q = 0; q < n * 2; q++)
        {
            if (q % 3 == 0)
            {
                // messaggio valido (spesso con nominativi gia' visti, per le ricerche hash)
                string m = RandomWsprAny(rng);
                var d = new byte[11];
                if (!WsprMessage.WqEncode(F.Fix(m, 22), out _, d)) continue;
                for (int i = 0; i < 11; i++) msg[i] = (sbyte)d[i];
            }
            else
            {
                for (int i = 0; i < 7; i++) msg[i] = (sbyte)rng.Next(256);
                msg[6] = (sbyte)(msg[6] & 0xC0);
                for (int i = 7; i < 11; i++) msg[i] = 0;
            }
            Array.Clear(clp); Array.Clear(csb);
            int na = WsprMessage.Unpk(msg, ht, clp, csb);
            int nb = WsjtxReference.WsprUnpk(msg, hb, lb, out string clpB, out string csB);
            string clpA = CStr.Get(clp, 0), csA = CStr.Get(csb, 0);
            cases++; unpkCases++;
            if (na != nb || clpA != clpB || csA != csB) { Fail($"unpk_ noprint {na}/{nb} '{clpA}'/'{clpB}' call '{csA}'/'{csB}'"); continue; }
            if (na != 0) continue;
            bool ga = WsprMessage.GetChannelSymbols(clp, ht, syA);
            int gb = WsjtxReference.WsprChannelSymbols(clpB, hb, lb, syB);
            cases++; chCases++;
            if (ga != (gb != 0) || (ga && !syA.AsSpan().SequenceEqual(syB))) Fail($"get_wspr_channel_symbols '{clpA}' {ga}/{gb}");
        }
        cases++;
        if (!ht.Calls.AsSpan().SequenceEqual(hb) || !ht.Locs.AsSpan().SequenceEqual(lb)) Fail("tabelle dei nominativi diverse");

        Report($"WSPR nhash/encode/mettab/Fano ({fanoOk} decodificati)/OSD ({osdCases})/genwspr ({invalid} non codificabili)/unpk_ ({unpkCases})/ricodifica ({chCases})",
            cases, fails, sw);
        return fails;
    }

    // ================================================================ ricezione

    /// <summary>Segnale WSPR simulato: toni a 12000/8192 Hz di passo, fase continua, deriva lineare.</summary>
    private static void AddWspr(double[] acc, int[] tones, double f0, double dtSec, double driftHz, double amp)
    {
        const int nsps = 8192;
        double spacing = 12000.0 / nsps;
        int start = (int)Math.Round((1.0 + dtSec) * 12000);
        double phi = 0;
        for (int s = 0; s < 162; s++)
        {
            double fs = f0 - 1.5 * spacing + tones[s] * spacing + driftHz * (s - 81) / 162.0;
            double dphi = 2 * Math.PI * fs / 12000.0;
            for (int k = 0; k < nsps; k++)
            {
                int i = start + s * nsps + k;
                phi += dphi;
                if (i >= 0 && i < acc.Length) acc[i] += amp * Math.Sin(phi);
            }
        }
    }

    private static (short[] wave, List<string> msgs) WsprPeriod(Random rng, int nsig, List<string> pool)
    {
        const int npts = 120 * 12000;
        const double sigma = 700;
        var acc = new double[npts];
        for (int i = 0; i < npts; i++) acc[i] = sigma * Gauss(rng);
        var msgs = new List<string>();
        var tones = new int[162];
        var used = new HashSet<string>();
        for (int s = 0; s < nsig; s++)
        {
            // stazioni realistiche: tipo 1 o 2 (nominativo in chiaro), poi tipo 3 (hash + locatore a 6)
            // spesso con un nominativo gia' trasmesso, cosi' la tabella dei nominativi entra in gioco
            string call = pool.Count > 0 && rng.Next(2) == 0 ? pool[rng.Next(pool.Count)] : RandomCall(rng);
            if (!used.Add(call.Split('/')[^1])) continue;
            int pwr = WsprPowers[rng.Next(WsprPowers.Length)];
            string grid6 = RandomGrid4(rng) + (char)('A' + rng.Next(24)) + (char)('A' + rng.Next(24));
            string m = rng.Next(5) switch
            {
                0 or 1 => call.Contains('/') ? $"{call} {pwr}" : $"{call} {grid6[..4]} {pwr}",
                2 => rng.Next(2) == 0 ? $"PJ4/{call.Split('/')[^1]} {pwr}" : $"{call.Split('/')[^1]}/{rng.Next(10)} {pwr}",
                _ => $"<{call}> {grid6} {pwr}",
            };
            if (!WsprMessage.GenWspr(m, tones)) continue;
            if (!m.StartsWith('<')) pool.Add(m.Split(' ')[0]);
            double snr = rng.Next(5) < 2 ? -31.5 + rng.NextDouble() * 4.5 : -31 + rng.NextDouble() * 22;   // molti vicino alla soglia
            double amp = Math.Sqrt(2 * Math.Pow(10, snr / 10) * sigma * sigma * 2500.0 / 6000.0);
            double f0 = 1500 + (rng.NextDouble() * 2 - 1) * 105;
            double dt = -1.0 + rng.NextDouble() * 3.0;
            double drift = rng.Next(4) == 0 ? (rng.NextDouble() * 2 - 1) * 3 : 0;
            AddWspr(acc, tones, f0, dt, drift, amp);
            msgs.Add(m);
        }
        var w = new short[npts];
        for (int i = 0; i < npts; i++) w[i] = (short)Math.Clamp(Math.Round(acc[i]), -32767, 32767);
        return (w, msgs);
    }

    private static bool SameWspr(WsprDecode a, WsjtxReference.WsprRecord b) =>
        a.Message == b.Message && (float)b.Snr == a.Snr && (float)b.Dt == a.Dt && b.Freq == a.FreqMHz
        && (int)a.Drift == b.Drift && (float)b.Sync == a.Sync && a.Pass == b.Pass && a.BlockSize == b.BlockSize
        && a.Jitter == b.Jitter && a.DecodeType == b.DecodeType && a.HardErrors == b.HardErrors
        && a.Cycles / 81 == b.Cycles81 && a.Metric == b.Metric;

    private static string ShowW(WsprDecode d) => $"{d.Snr} {d.Dt} {d.FreqMHz:F7} {d.Message} d{d.Drift} s{d.Sync} p{d.Pass} b{d.BlockSize} j{d.Jitter} t{d.DecodeType} h{d.HardErrors} c{d.Cycles / 81} m{d.Metric}";
    private static string ShowW(WsjtxReference.WsprRecord d) => $"{(float)d.Snr} {(float)d.Dt} {d.Freq:F7} {d.Message} d{d.Drift} s{(float)d.Sync} p{d.Pass} b{d.BlockSize} j{d.Jitter} t{d.DecodeType} h{d.HardErrors} c{d.Cycles81} m{d.Metric}";

    /// <summary>
    /// Stadi (readwavfile, sync_and_demodulate, rilevazione non coerente, sottrazione) e decodifica
    /// completa di periodi simulati, con le tre profondita' di WSJT-X, contro wsprd della DLL.
    /// </summary>
    private static int TestWsprRx(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0, sent = 0, found = 0, decA = 0, nOsd = 0, nPass3 = 0, nBlock = 0;
        double tA = 0, tB = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }
        string dir = Path.Combine(Path.GetTempPath(), "ft8decoder-wspr-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        foreach (var f in new[] { "hashtable.txt", "ALL_WSPR.TXT", "wspr_spots.txt", "wspr_timer.out", "wspr_wisdom.dat" })
            File.Delete(Path.Combine(dir, f));
        using var dec = new WsprDecoder();
        var pool = new List<string>();
        var pr3 = WsprCodec.Pr3.ToArray();

        for (int p = 0; p < nper; p++)
        {
            int nsig = p % 5 == 4 ? 0 : 2 + rng.Next(7);
            var (wave, msgs) = WsprPeriod(rng, nsig, pool);
            string wav = Path.Combine(dir, $"2601{p / 60 % 28 + 1:00}_{p % 24:00}{p * 2 % 60:00}.wav");
            WavFile.WritePcm16Mono(wav, wave);
            string name = Path.GetFileNameWithoutExtension(wav);

            if (p == 0)
            {
                // stadi su questo periodo
                var (ia, qa) = dec.ReadWaveForTest(wave);
                var ib = new float[65536]; var qb = new float[65536];
                uint np = WsjtxReference.WsprReadWav(wav, ib, qb);
                cases++;
                int bad = Diff(ia, ib) + Diff(qa, qb);
                if (np != 46080 || bad != 0) Fail($"readwavfile: np {np}, {bad} valori diversi");
                var symA = new byte[162]; var symB = new byte[162];
                for (int t = 0; t < 40; t++)
                {
                    float f1 = (float)((rng.NextDouble() * 2 - 1) * 110), drift = rng.Next(3) == 0 ? (float)(rng.Next(-8, 9) * 0.5) : 0f;
                    int shift = rng.Next(-1280, 2816);
                    int mode = t % 2;
                    float fa = f1, fb = f1; int sa = shift, sb = shift;
                    float step = mode == 1 ? (t % 4 == 1 ? 0.25f : 0.05f) : 0f;
                    WsprDecoder.SyncAndDemodulate(ia, qa, 46080, null, ref fa, -2, 2, step, ref sa, shift - 128, shift + 128, 64, drift, 50, out float ya, mode, pr3);
                    WsjtxReference.WsprSyncAndDemodulate(ib, qb, 46080, symB, ref fb, -2, 2, step, ref sb, shift - 128, shift + 128, 64, drift, 50, out float yb, mode);
                    cases++;
                    if (BitConverter.SingleToInt32Bits(fa) != BitConverter.SingleToInt32Bits(fb) || sa != sb || BitConverter.SingleToInt32Bits(ya) != BitConverter.SingleToInt32Bits(yb))
                        Fail($"sync_and_demodulate mode {mode}: f {fa}/{fb} shift {sa}/{sb} sync {ya}/{yb}");
                    int nb = 1 + t % 3, bm = t % 7 == 0 ? 1 : 0;
                    WsprDecoder.NoncoherentSequenceDetection(ia, qa, 46080, symA, f1, shift, drift, 50, nb, bm, pr3);
                    WsjtxReference.WsprNoncoherent(ib, qb, 46080, symB, f1, shift, drift, 50, nb, bm);
                    cases++;
                    if (!symA.AsSpan().SequenceEqual(symB)) Fail($"noncoherent_sequence_detection nblock {nb} bitmetric {bm}");
                }
                for (int t = 0; t < 3; t++)
                {
                    var ch = new byte[162];
                    for (int i = 0; i < 162; i++) ch[i] = (byte)rng.Next(4);
                    float f1 = (float)((rng.NextDouble() * 2 - 1) * 100), drift = (float)(rng.Next(-4, 5) * 0.5);
                    int shift = rng.Next(-500, 1000);
                    WsprDecoder.SubtractSignal2(ia, qa, 46080, f1, shift, drift, ch);
                    WsjtxReference.WsprSubtractSignal2(ib, qb, 46080, f1, shift, drift, ch);
                    cases++;
                    bad = Diff(ia, ib) + Diff(qa, qb);
                    if (bad != 0) Fail($"subtract_signal2: {bad} valori diversi");
                }
            }

            int depth = 1 + p % 3;
            var opt = WsprOptions.ForDepth(depth, 14.0956);
            var args = opt.ToArgs();
            args.AddRange(["-a", dir, wav]);
            var t0 = Stopwatch.GetTimestamp();
            var b = WsjtxReference.WsprdRun(args, out int rc);
            tB += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            t0 = Stopwatch.GetTimestamp();
            var a = dec.Decode(wave, opt, name[..6], name[7..11]);
            tA += Stopwatch.GetElapsedTime(t0).TotalSeconds;
            cases++;
            decA += a.Count;
            nOsd += a.Count(d => d.DecodeType == 1); nPass3 += a.Count(d => d.Pass == 3); nBlock += a.Count(d => d.BlockSize > 1);
            sent += msgs.Count;
            found += msgs.Distinct().Count(m => a.Any(d => d.Message.Trim() == WsprShown(m)));
            bool same = rc == 0 && a.Count == b.Length;
            for (int i = 0; same && i < a.Count; i++) same = SameWspr(a[i], b[i]);
            if (!same)
            {
                Fail($"periodo {p} profondita' {depth} rc {rc}: C# {a.Count}, WSJT-X {b.Length}");
                for (int i = 0; i < Math.Max(a.Count, b.Length) && fails < 15; i++)
                    Console.WriteLine($"     C# {(i < a.Count ? ShowW(a[i]) : "-")}\n     WS {(i < b.Length ? ShowW(b[i]) : "-")}");
            }
            if (o_verbose)
            {
                Console.WriteLine($"  periodo {p} d{depth}: {msgs.Count} inviati, {a.Count} decodificati ({tA:F1}/{tB:F1} s)");
                foreach (var m in msgs.Distinct().Where(m => !a.Any(d => d.Message.Trim() == WsprShown(m))))
                    Console.WriteLine($"     non trovato '{WsprShown(m)}'");
                foreach (var d in a) Console.WriteLine($"     '{d.Message}'");
            }
        }
        cases++;
        var htFile = new WsprHashTable();
        htFile.Load(Path.Combine(dir, "hashtable.txt"));
        if (!htFile.Calls.AsSpan().SequenceEqual(dec.HashTable.Calls)) Fail("hashtable.txt diversa dalla tabella C#");
        Report($"WSPR ricezione: {nper} periodi, {sent} segnali, {found} trovati, {decA} decodifiche, {nOsd} con OSD, {nPass3} in 3a passata, {nBlock} a blocchi (C# {tA:F1} s, WSJT-X {tB:F1} s)", cases, fails, sw);
        return fails;
    }

    /// <summary>
    /// Trasmissione e tempo reale: Ft8Encoder in WSPR (toni = genwspr della DLL), onda del Modulator
    /// (contro una sintesi indipendente), periodi trasmessi con Ft8Encoder e rumore decodificati da
    /// Ft8RealtimeDecoder in flusso, da WsprDecoder sui periodi e da wsprd della DLL: tutto identico.
    /// </summary>
    private static int TestWsprRealtime(Random rng, int nper)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, cases = 0;
        void Fail(string what) { if (fails++ < 15) Console.WriteLine("  " + what); }

        // 1) codifica
        var enc = new Ft8Encoder(DigitalMode.Wspr);
        var tb = new int[162];
        for (int i = 0; i < 300; i++)
        {
            string m = RandomWsprAny(rng);
            var tx = enc.Encode(m);
            bool okB = WsprMessage.MessageType(m) != 0;
            cases++;
            if (tx.IsValid != okB) { Fail($"Encode '{m}': valido {tx.IsValid}, atteso {okB}"); continue; }
            if (!okB) continue;
            WsjtxReference.GenWspr(m, tb);
            if (!tx.Tones.AsSpan().SequenceEqual(tb) || tx.TrPeriod != 120 || tx.Bits.Length != 50) Fail($"Encode '{m}': toni diversi da genwspr");
        }

        // 2) onda: contro una sintesi indipendente (fase continua, Math.Sin), a 12 e 48 kHz
        var t1 = enc.Encode("IU4QRW JN54 30");
        foreach (int fs in new[] { 12000, 48000 })
        {
            float fc = 1400 + rng.Next(200);
            var w = Ft8Encoder.SynthesizeWspr(t1.Tones, fc, fs);
            int nsps = 8192 * fs / 12000, i0 = (int)((162 - 0.017) * nsps);
            // fase a inizio simbolo ridotta a (-pi, pi], poi fase esatta k*dphi dentro il simbolo
            double phiSym = 0, err = 0;
            for (int s = 0; s < 162; s++)
            {
                double dphi = 2 * Math.PI * (fc - 1.5 * 12000 / 8192 + t1.Tones[s] * 12000.0 / 8192) / fs;
                for (int k = 0; k < nsps; k++)
                {
                    int i = s * nsps + k;
                    if (i <= i0) err = Math.Max(err, Math.Abs(w[i] - Math.Sin(phiSym + (k + 1) * dphi)));
                }
                phiSym = Math.IEEERemainder(phiSym + nsps * dphi, 2 * Math.PI);
            }
            cases++;
            // chiusura: 0,98 a campione per 0,017 simboli (557 campioni a 48 kHz, 140 a 12 kHz)
            double tail = Math.Pow(0.98, 162 * nsps - 1 - i0);
            if (w.Length != 162 * nsps || err > 1e-6 || Math.Abs(w[^1]) > tail * 1.0001) Fail($"SynthesizeWspr {fs} Hz: {w.Length} campioni, errore {err:E1}, ultimo {w[^1]}");
            var pcm = Ft8Encoder.SynthesizeWsprPcm16(t1.Tones, fc, fs);
            cases++;
            int bad = 0;
            for (int i = 0; i < pcm.Length; i++) if (Math.Abs(pcm[i] - 32767.0 * w[i]) > 0.51) bad++;
            if (bad > 0) Fail($"SynthesizeWsprPcm16 {fs} Hz: {bad} campioni fuori di mezzo passo");
        }

        // 3) periodi trasmessi con Ft8Encoder (12 kHz, audio a 1 s come il modulatore): flusso, periodi, DLL
        string dir = Path.Combine(Path.GetTempPath(), "ft8decoder-wsprrt-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        foreach (var f in new[] { "hashtable.txt", "ALL_WSPR.TXT", "wspr_spots.txt", "wspr_timer.out", "wspr_wisdom.dat" })
            File.Delete(Path.Combine(dir, f));
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        const int per = 120 * 12000;
        var periods = new List<short[]>();
        var sentList = new List<List<(string m, float f)>>();
        int sent = 0, found = 0;
        for (int p = 0; p < nper; p++)
        {
            var acc = new double[per];
            for (int i = 0; i < per; i++) acc[i] = 700 * Gauss(rng);
            var sl = new List<(string, float)>();
            var used = new HashSet<float>();
            for (int s = 0; s < 3; s++)
            {
                var m = enc.Encode($"{RandomCall(rng)} {RandomGrid4(rng)} {WsprPowers[rng.Next(WsprPowers.Length)]}");
                if (!m.IsValid) continue;
                float fc = 1420 + 40 * s + rng.Next(20);
                double snr = -26 + rng.NextDouble() * 10;
                double amp = Math.Sqrt(2 * Math.Pow(10, snr / 10) * 700.0 * 700.0 * 2500.0 / 6000.0);
                var w = Ft8Encoder.Synthesize(m, fc, 12000);
                for (int i = 0; i < w.Length && 12000 + i < per; i++) acc[12000 + i] += amp * w[i];
                sl.Add((m.Sent, fc));
            }
            var pcm = new short[per];
            for (int i = 0; i < per; i++) pcm[i] = (short)Math.Clamp(Math.Round(acc[i]), -32767, 32767);
            periods.Add(pcm);
            sentList.Add(sl);
        }
        var got = new List<(DateTime, WsprDecode)>();
        using (var rt = new Ft8RealtimeDecoder(new Ft8DecodeOptions { Depth = 3 }, mode: DigitalMode.Wspr) { WsprDialMHz = 14.0956 })
        {
            rt.Decoded += d => { lock (got) got.Add((d.PeriodStartUtc, d.Wspr!)); };
            for (int p = 0; p < nper; p++)
                for (int i = 0; i < per; i += 600)
                    rt.Write(periods[p].AsSpan(i, 600), t0.AddSeconds(120 * p + i / 12000.0));
            rt.Flush();
            rt.WaitIdle();
            cases++;
            if (rt.TrPeriod != 120 || rt.FinalStage != 396) Fail($"tempo reale: T/R {rt.TrPeriod}, passaggio {rt.FinalStage}");
        }
        using var dec = new WsprDecoder();
        var opt = WsprOptions.ForDepth(3, 14.0956);
        for (int p = 0; p < nper; p++)
        {
            var st = t0.AddSeconds(120 * p);
            var cut = new short[per];
            periods[p].AsSpan(0, 396 * 3456).CopyTo(cut);
            var want = dec.Decode(cut, opt, st.ToString("yyMMdd"), st.ToString("HHmm"));
            var mine = got.Where(g => g.Item1 == st).Select(g => g.Item2).ToList();
            string wav = Path.Combine(dir, $"{st:yyMMdd_HHmm}.wav");
            WavFile.WritePcm16Mono(wav, periods[p]);
            var args = opt.ToArgs();
            args.AddRange(["-a", dir, wav]);
            var b = WsjtxReference.WsprdRun(args, out int rc);
            cases++;
            bool same = rc == 0 && mine.Count == want.Count && want.Count == b.Length;
            for (int i = 0; same && i < want.Count; i++) same = mine[i] == want[i] && SameWspr(want[i], b[i]);
            if (!same)
            {
                Fail($"periodo {p}: flusso {mine.Count}, periodo {want.Count}, DLL {b.Length} (rc {rc})");
                for (int i = 0; i < Math.Max(mine.Count, Math.Max(want.Count, b.Length)) && fails < 15; i++)
                    Console.WriteLine($"     RT {(i < mine.Count ? mine[i].AllWsprLine() : "-")}\n     C# {(i < want.Count ? want[i].AllWsprLine() : "-")}\n     WS {(i < b.Length ? ShowW(b[i]) : "-")}");
            }
            foreach (var (m, fc) in sentList[p])
            {
                sent++;
                var d = want.FirstOrDefault(d => d.Message.Trim() == WsprShown(m));
                if (d == null) continue;
                found++;
                cases++;
                if (Math.Abs(d.AudioHz - fc) > 1 || Math.Abs(d.Dt) > 0.6 || Math.Abs(d.FreqMHz - (14.0956 + fc / 1e6)) > 2e-6)
                    Fail($"'{m}' a {fc} Hz: decodificato a {d.AudioHz} Hz ({d.FreqMHz:F6} MHz), DT {d.Dt}");
            }
            if (o_verbose) foreach (var d in want) Console.WriteLine("     " + d.AllWsprLine());
        }
        cases++;
        if (found < sent * 9 / 10) Fail($"decodificati solo {found} segnali su {sent}");

        // 4) calendario e durata
        foreach (var (now, slot, expect) in new (double, Ft8Slot?, double)[] { (0, null, 0), (2.9, null, 0), (3.1, null, 120), (1, Ft8Slot.Odd, 120), (130, Ft8Slot.Even, 240) })
        {
            var r = Ft8Period.NextStart(t0.AddSeconds(now), slot, 2.0, DigitalMode.Wspr);
            cases++;
            if (r != t0.AddSeconds(expect)) Fail($"NextStart WSPR (+{now} s, {slot}): {r:HH:mm:ss}, atteso {t0.AddSeconds(expect):HH:mm:ss}");
        }
        cases++;
        if (Ft8Period.PeriodSeconds(DigitalMode.Wspr) != 120 || Ft8Period.TxAudioDelaySeconds(DigitalMode.Wspr) != 1.0 || Math.Abs(Ft8Period.SignalSeconds(DigitalMode.Wspr) - 110.592) > 1e-9)
            Fail("Ft8Period WSPR: periodo, ritardo o durata errati");
        Report($"WSPR trasmissione e tempo reale: {nper} periodi, {found}/{sent} segnali trasmessi decodificati, flusso = periodi = DLL", cases, fails, sw);
        return fails;
    }

    /// <summary>Messaggio come lo stampa wsprd (potenza su 2 cifre allineata a destra).</summary>
    private static string WsprShown(string m)
    {
        var w = m.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length < 2 || !int.TryParse(w[^1], out int p)) return m;
        int[] nu = [0, -1, 1, 0, -1, 2, 1, 0, -1, 1];
        p = Math.Clamp(p, 0, 60); p += nu[p % 10];
        return string.Join(' ', w[..^1]) + " " + p.ToString().PadLeft(2);
    }
}
