using Ft8Decoder;

/// <summary>
/// Prova della sequenza automatica del QSO: due stazioni simulate (una chiama CQ, l'altra risponde)
/// si scambiano i messaggi periodo per periodo, passando dal codificatore FT8 (testo come lo
/// stamperebbe il decoder), con perdite casuali di messaggi.
/// </summary>
internal static class QsoTest
{
    private sealed class Station
    {
        public required Ft8QsoSequencer Seq;
        public required Ft8Encoder Enc;
        public readonly List<Ft8QsoLog> Logs = [];
        public readonly List<string> Sent = [];
    }

    public static int Run(Random rng)
    {
        int fails = 0;
        void Check(bool ok, string what) { if (!ok) { fails++; Console.WriteLine($"  QSO DIFF: {what}"); } }

        // ---------------------------------------------------------- parser
        var P = Ft8ParsedMessage.Parse;
        Check(P("CQ IU4QRW JN54") == new Ft8ParsedMessage(Ft8MessageKind.Cq, "CQ", "IU4QRW", "JN54", 0), "CQ");
        Check(P("CQ DX K1ABC FN42") is { Kind: Ft8MessageKind.Cq, From: "K1ABC", Grid: "FN42" }, "CQ DX");
        Check(P("CQ POTA K1ABC") is { Kind: Ft8MessageKind.Cq, From: "K1ABC", Grid: null }, "CQ POTA senza locatore");
        Check(P("CQ <PJ4/K1ABC>") is { Kind: Ft8MessageKind.Cq, From: "PJ4/K1ABC" }, "CQ con hash");
        Check(P("IU4QRW PD9JPV JO22") is { Kind: Ft8MessageKind.Call, To: "IU4QRW", From: "PD9JPV", Grid: "JO22" }, "chiamata");
        Check(P("IU4QRW PD9JPV -18") is { Kind: Ft8MessageKind.Report, Report: -18 }, "rapporto");
        Check(P("IU4QRW PD9JPV +05") is { Kind: Ft8MessageKind.Report, Report: 5 }, "rapporto +");
        Check(P("IU4QRW PD9JPV R-09") is { Kind: Ft8MessageKind.RogerReport, Report: -9 }, "R rapporto");
        Check(P("IU4QRW PD9JPV RR73").Kind == Ft8MessageKind.Rr73, "RR73 (non e' un locatore)");
        Check(P("IU4QRW PD9JPV RRR").Kind == Ft8MessageKind.Rrr, "RRR");
        Check(P("IU4QRW PD9JPV 73").Kind == Ft8MessageKind.SeventyThree, "73");
        Check(P("<IU4QRW> PJ4/K1ABC -10") is { To: "IU4QRW", From: "PJ4/K1ABC", Kind: Ft8MessageKind.Report }, "hash");
        Check(P("K1ABC RR73; W9XYZ <KH1/KH7Z> -08").Kind == Ft8MessageKind.Other, "DXpedition: ignorato");
        Check(P("TNX BOB 73 GL").Kind == Ft8MessageKind.Other, "testo libero");
        Check(P("K1ABC W9XYZ 579 WI").Kind == Ft8MessageKind.Other, "contest");

        // ---------------------------------------------------------- QSO senza perdite
        {
            var (a, b, t0) = Pair("IU4QRW", "JN54", "PD9JPV", "JO22");
            var trace = Simulate(a, b, t0, 10, _ => false, -12, -18);
            string[] expect =
            [
                "A CQ IU4QRW JN54", "B IU4QRW PD9JPV JO22", "A PD9JPV IU4QRW -12", "B IU4QRW PD9JPV R-18",
                "A PD9JPV IU4QRW RR73", "B IU4QRW PD9JPV 73", "A CQ IU4QRW JN54",
            ];
            Check(trace.Take(expect.Length).SequenceEqual(expect), "sequenza standard:\n    " + string.Join("\n    ", trace));
            Check(a.Logs.Count == 1 && a.Logs[0] is { DxCall: "PD9JPV", DxGrid: "JO22", ReportSent: -12, ReportReceived: -18 }, "log di A");
            Check(b.Logs.Count == 1 && b.Logs[0] is { DxCall: "IU4QRW", DxGrid: "JN54", ReportSent: -18, ReportReceived: -12 }, "log di B");
            Check(b.Seq.State == Ft8QsoState.Idle, "B fermo dopo il 73");
            if (o_verbose) Console.WriteLine("    " + string.Join("\n    ", trace));
        }

        // ---------------------------------------------------------- RRR invece di RR73
        {
            var (a, b, t0) = Pair("IU4QRW", "JN54", "K1ABC", "FN42");
            a.Seq.UseRR73 = false;
            var trace = Simulate(a, b, t0, 10, _ => false, 3, -1);
            Check(trace.Contains("A K1ABC IU4QRW RRR") && trace.Contains("B IU4QRW K1ABC 73") && a.Logs.Count == 1 && b.Logs.Count == 1,
                  "RRR:\n    " + string.Join("\n    ", trace));
        }

        // ---------------------------------------------------------- R-rapporto ripetuto dopo RR73: RR73 si ripete
        {
            var (a, b, t0) = Pair("IU4QRW", "JN54", "PD9JPV", "JO22");
            int n = 0;
            var trace = Simulate(a, b, t0, 12, s => s.StartsWith("A PD9JPV IU4QRW RR73") && n++ == 0, -12, -18);
            Check(trace.Count(x => x == "A PD9JPV IU4QRW RR73") == 2 && trace.Count(x => x == "B IU4QRW PD9JPV R-18") == 2 && b.Logs.Count == 1,
                  "RR73 perso:\n    " + string.Join("\n    ", trace));
        }

        // ---------------------------------------------------------- nessuna risposta: si rinuncia dopo MaxRepeats
        {
            var (a, b, t0) = Pair("IU4QRW", "JN54", "PD9JPV", "JO22");
            var trace = Simulate(a, b, t0, 30, s => s.StartsWith("A PD9JPV"), -12, -18);   // B non sente mai A dopo il CQ
            int calls = trace.Count(x => x == "B IU4QRW PD9JPV JO22");
            Check(calls == b.Seq.MaxRepeats && b.Seq.State == Ft8QsoState.Idle && a.Logs.Count == 0 && b.Logs.Count == 0,
                  $"rinuncia ({calls} chiamate):\n    " + string.Join("\n    ", trace));
        }

        // ---------------------------------------------------------- risposta a un CQ con hash (nominativo composto)
        {
            var (a, b, t0) = Pair("IU4QRW", "JN54", "PJ4/K1ABC", "");
            var trace = Simulate(a, b, t0, 10, _ => false, -7, -3);
            string[] expect =
            [
                "A CQ IU4QRW JN54", "B <IU4QRW> PJ4/K1ABC", "A <PJ4/K1ABC> IU4QRW -07", "B IU4QRW <PJ4/K1ABC> R-03",
                "A PJ4/K1ABC <IU4QRW> RR73", "B <IU4QRW> PJ4/K1ABC 73", "A CQ IU4QRW JN54",
            ];
            Check(trace.Take(expect.Length).SequenceEqual(expect) && a.Logs.Count == 1 && b.Logs.Count == 1 && a.Logs[0].DxCall == "PJ4/K1ABC",
                  "nominativo composto:\n    " + string.Join("\n    ", trace));
        }
        {
            var (a, b, t0) = Pair("PJ4/K1ABC", "", "IU4QRW", "JN54");
            var trace = Simulate(a, b, t0, 10, _ => false, -7, -3);
            string[] expect =
            [
                "A CQ PJ4/K1ABC", "B PJ4/K1ABC <IU4QRW>", "A IU4QRW <PJ4/K1ABC> -07", "B <PJ4/K1ABC> IU4QRW R-03",
                "A <IU4QRW> PJ4/K1ABC RR73", "B PJ4/K1ABC <IU4QRW> 73", "A CQ PJ4/K1ABC",
            ];
            Check(trace.Take(expect.Length).SequenceEqual(expect) && a.Logs.Count == 1 && b.Logs.Count == 1 && b.Logs[0].DxCall == "PJ4/K1ABC",
                  "CQ da nominativo composto:\n    " + string.Join("\n    ", trace));
        }
        {
            var (a, b, t0) = Pair("IU4QRW", "JN54", "G4ABC/P", "IO91");
            var trace = Simulate(a, b, t0, 10, _ => false, 1, -20);
            Check(trace.Take(3).SequenceEqual(["A CQ IU4QRW JN54", "B IU4QRW G4ABC/P IO91", "A G4ABC/P IU4QRW +01"]) && a.Logs.Count == 1 && b.Logs.Count == 1,
                  "nominativo /P:\n    " + string.Join("\n    ", trace));
        }
        Check(Ft8QsoSequencer.IsStandardCall("IU4QRW") && Ft8QsoSequencer.IsStandardCall("K1ABC/R") && !Ft8QsoSequencer.IsStandardCall("PJ4/K1ABC") &&
              !Ft8QsoSequencer.IsStandardCall("YW18FIFA"), "IsStandardCall");

        // ---------------------------------------------------------- perdite casuali
        int trials = 2000, bothLogged = 0, inconsistent = 0, hung = 0;
        for (int k = 0; k < trials; k++)
        {
            var (a, b, t0) = Pair("IU4QRW", "JN54", "PD9JPV", "JO22");
            double loss = rng.NextDouble() * 0.5;
            var r2 = new Random(rng.Next());
            int sa = r2.Next(-24, 10), sb = r2.Next(-24, 10);
            var trace = Simulate(a, b, t0, 40, _ => r2.NextDouble() < loss, sa, sb);
            if (b.Seq.State != Ft8QsoState.Idle) hung++;
            // A registra solo se ha ricevuto R+rapporto da B, quindi B aveva il rapporto di A
            foreach (var l in a.Logs)
                if (l.ReportReceived != sb || l.ReportSent != sa || !trace.Contains($"B IU4QRW PD9JPV R{sb:+00;-00}")) inconsistent++;
            foreach (var l in b.Logs)
                if (l.ReportReceived != sa || l.ReportSent != sb || !trace.Contains("A PD9JPV IU4QRW RR73")) inconsistent++;
            if (a.Logs.Count > 1 || b.Logs.Count > 1) inconsistent++;
            if (a.Logs.Count == 1 && b.Logs.Count == 1) bothLogged++;
            // mai due trasmissioni nello stesso periodo da parte della stessa stazione, mai nel periodo sbagliato: garantito da Simulate
        }
        Check(inconsistent == 0, $"perdite casuali: {inconsistent} log incoerenti");
        Check(hung == 0, $"perdite casuali: {hung} sequenze non terminate");
        Console.WriteLine($"  qso: {trials} QSO con perdite 0..50%: completati da entrambi {bothLogged}, incoerenti {inconsistent}, non terminati {hung}");

        Console.WriteLine($"qso (sequenza automatica): {(fails == 0 ? "OK" : $"{fails} errori")}");
        return fails;
    }

    private static bool o_verbose => Environment.GetEnvironmentVariable("FT8_QSO_TRACE") == "1";

    private static (Station A, Station B, DateTime T0) Pair(string callA, string gridA, string callB, string gridB)
    {
        var t0 = new DateTime(2026, 12, 19, 22, 0, 0, DateTimeKind.Utc);     // periodo pari
        var a = new Station { Seq = new Ft8QsoSequencer(callA, gridA.Length > 0 ? gridA : "   "), Enc = new Ft8Encoder { MyCall = callA, DxCall = callB } };
        var b = new Station { Seq = new Ft8QsoSequencer(callB, gridB.Length > 0 ? gridB : "   "), Enc = new Ft8Encoder { MyCall = callB, DxCall = callA } };
        a.Seq.QsoLogged += a.Logs.Add;
        b.Seq.QsoLogged += b.Logs.Add;
        a.Seq.CallCq(Ft8Slot.Even);
        b.Seq.Call(callA);       // B aspetta di sentire A
        a.Seq.ContinueCq = true;
        return (a, b, t0);
    }

    /// <summary>
    /// Fa scorrere i periodi: chi ha il periodo trasmette, l'altro riceve (salvo perdita).
    /// <paramref name="snrAtA"/> = come A riceve B, <paramref name="snrAtB"/> = come B riceve A.
    /// </summary>
    private static List<string> Simulate(Station a, Station b, DateTime t0, int periods, Func<string, bool> lost, int snrAtA, int snrAtB)
    {
        var trace = new List<string>();
        for (int i = 0; i < periods; i++)
        {
            var t = t0.AddSeconds(15 * i);
            foreach (var (tx, rx, name, snr) in new[] { (a, b, "A", snrAtB), (b, a, "B", snrAtA) })
            {
                var req = tx.Seq.Next(t);
                if (req == null) continue;
                if (req.Slot != Ft8Period.SlotOf(t)) throw new InvalidOperationException("trasmissione nel periodo sbagliato");
                var m = tx.Enc.Encode(req.Message);
                if (!m.IsValid) throw new InvalidOperationException($"messaggio non codificabile: {req.Message}");
                string line = $"{name} {m.Sent}";
                trace.Add(line);
                tx.Sent.Add(m.Sent);
                if (!lost(line)) rx.Seq.OnDecode(t, new Ft8Decode(snr, 0.1f, 1500, 10, 0, 0, m.Sent));
            }
            if (b.Seq.State == Ft8QsoState.Idle && a.Seq.State is Ft8QsoState.CallingCq or Ft8QsoState.Idle && i > 2) break;
        }
        return trace;
    }
}
