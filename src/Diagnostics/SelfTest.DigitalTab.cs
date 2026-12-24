using System.IO;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Digital;
using DualRigControl.Storage;
using DualRigControl.ViewModels;
using Ft8Decoder;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della scheda «Modi digitali» (FT8 e FT4 con la libreria Ft8Decoder).</summary>
public static partial class SelfTest
{
    private static short[] Ft8Block(string text, DigitalMode mode, float hz, double seconds, double offset, int trPeriod = 0, int subMode = 0)
    {
        var message = new Ft8Encoder(mode, trPeriod, subMode) { MyCall = "K1ABC" }.Encode(text);
        var wave = Ft8Encoder.Synthesize(message, hz, 12000);
        var samples = new short[(int)(seconds * 12000)];
        var noise = new Random(5);
        for (var i = 0; i < samples.Length; i++) samples[i] = (short)(noise.Next(-300, 300));
        var start = (int)(offset * 12000);
        for (var i = 0; i < wave.Length && start + i < samples.Length; i++) samples[start + i] += (short)(wave[i] * 6000);
        return samples;
    }

    /// <summary>Un segnale del modo dato (un periodo intero, a rate 12000) iniettato come se arrivasse dalla radio.</summary>
    private static async Task<bool> DecodesMode(DigitalModesViewModel tab, string key, string text, float hz)
    {
        tab.ModeName = key;
        var info = DigitalModeCatalog.Find(key);
        var seconds = (int)info.PeriodSeconds;
        var period = Ft8Period.StartOf(DateTime.UtcNow.AddMinutes(-10), info.Mode, info.TrPeriod);
        var block = Ft8Block(text, info.Mode, hz, seconds, info.Mode == DigitalMode.Wspr ? 1.0 : 0.5, info.TrPeriod, info.SubMode);
        for (var second = 0; second <= seconds; second++)
        {
            var part = new short[12000];
            Array.Copy(block, second * 12000, part, 0, Math.Min(12000, Math.Max(0, block.Length - second * 12000)));
            tab.InjectSamples(part, period.AddSeconds(second));
        }
        return await Until(() => tab.BandActivity.Any(r => r.Message.Contains(text, StringComparison.Ordinal)), 90000);
    }

    private static async Task TestOtherModes(DigitalModesViewModel tab, RadioViewModel radio)
    {
        var keys = DigitalModeCatalog.Keys;
        Check(keys.Length == 9 && keys.Contains("MSK144") && keys.Contains("JT65") && keys.Contains("Q65") && keys.Contains("WSPR") &&
              DigitalModeCatalog.Find("sconosciuto").Key == "FT8" && tab.ModeChoices.Length == keys.Length &&
              DigitalModeCatalog.All.Where(m => !m.CanTransmit).Select(m => m.Key).SequenceEqual(new[] { "WSPR", "FST4W" }),
            "elenco dei modi: FT8, FT4, JT65, JT9, Q65, FST4 (anche in trasmissione), WSPR e FST4W (solo ricezione)");
        var allPresets = true;
        foreach (var band in DigitalBands.All)
            foreach (var mode in new[] { DigitalMode.Jt65, DigitalMode.Jt9, DigitalMode.Wspr, DigitalMode.Msk144 })
            {
                var hz = band.DialHz(mode);
                if (hz != 0 && (hz < band.LowHz || hz > band.HighHz)) allPresets = false;
            }
        Check(allPresets && DigitalBands.All.First(b => b.Name == "20").DialHz(DigitalMode.Jt65) == 14_076_000 &&
              DigitalBands.All.First(b => b.Name == "20").DialHz(DigitalMode.Wspr) == 14_095_600 &&
              DigitalBands.All.First(b => b.Name == "20").DialHz(DigitalMode.Q65) == 0,
            "frequenze di chiamata di JT65, JT9 e WSPR dentro le bande; Q65 e FST4 senza frequenza fissa");

        // Le bande portano la radio sulla frequenza del modo; senza frequenza fissa resta dov'è.
        var twenty = DigitalBands.All.First(b => b.Name == "20");
        tab.ModeName = "JT65";
        tab.BandCommand.Execute(twenty);
        await Until(() => radio.Frequency == 14_076_000, 4000);
        var jt65 = radio.Frequency == 14_076_000 && tab.HeaderText == "JT65 20 m" && Math.Abs(tab.PeriodSeconds - 60) < 0.01;
        tab.ModeName = "Q65";
        tab.BandCommand.Execute(twenty);
        await Task.Delay(300);
        var q65 = radio.Frequency == 14_076_000 && tab.Status.Contains("Q65", StringComparison.Ordinal) && Math.Abs(tab.PeriodSeconds - 30) < 0.01;
        tab.ModeName = "WSPR";
        tab.BandCommand.Execute(twenty);
        await Until(() => radio.Frequency == 14_095_600, 4000);
        tab.CallCq();
        Check(jt65 && q65 && radio.Frequency == 14_095_600 && !tab.CanTransmit && !tab.TxEnabled && tab.Status.Contains("soltanto", StringComparison.Ordinal),
            "JT65 e WSPR vanno sulla loro frequenza; Q65 non sposta la radio; il WSPR si riceve soltanto");

        // Decodifica vera di un segnale sintetico per ogni modo (60 s in JT65, 30 s in Q65...).
        tab.AutoTx = false;
        var started = DateTime.UtcNow;
        var decoded = new List<string>();
        foreach (var (key, text, hz) in new[]
                 {
                     ("JT65", "CQ K1ABC FN42", 1200f), ("JT9", "CQ W9XYZ EN37", 1000f), ("Q65", "CQ N0ABC EM28", 1500f),
                     ("FST4", "CQ VE3ABC FN25", 1400f), ("WSPR", "K1ABC FN42 37", 1500f), ("MSK144", "CQ HB9ABC JN47", 1500f),
                 })
            if (await DecodesMode(tab, key, text, hz)) decoded.Add(key);
        Check(decoded.Count == 6, $"decodifica di JT65, JT9, Q65, FST4, WSPR e MSK144 (riusciti: {string.Join(", ", decoded)}; {(DateTime.UtcNow - started).TotalSeconds:0} s)");
        var wspr = tab.BandActivity.LastOrDefault(r => r.Message.Contains("FN42 37", StringComparison.Ordinal));
        Check(wspr is { Country: "United States" } && tab.BandActivity.Any(r => r.Message.StartsWith("CQ W9XYZ", StringComparison.Ordinal) && r.Kind == DecodeKind.Cq),
            $"WSPR: nazione dal primo nominativo; JT9: CQ riconosciuto (WSPR: «{wspr?.Message}» {wspr?.Country}; righe: {string.Join(" | ", tab.BandActivity.Select(r => r.Message + "/" + r.Kind))})");
        // Parametri del modo: periodo T/R, sottomodo, F Tol, Sh e SWL; il Fast Graph solo in MSK144.
        tab.ModeName = "Q65";
        var periods = tab.HasPeriods && tab.PeriodChoices.SequenceEqual(new[] { 15, 30, 60, 120, 300 }) && tab.PeriodChoice == 30;
        tab.PeriodChoice = 45;
        var refused = tab.PeriodChoice == 30;
        tab.PeriodChoice = 60;
        var changed = tab.PeriodChoice == 60 && Math.Abs(tab.PeriodSeconds - 60) < 0.01;
        tab.SubModeName = "C";
        var sub = tab.HasSubModes && tab.SubModeName == "C" && tab.SubModeChoices.Length == 5;
        var tol = tab.HasFTol && tab.FTol == 50;
        tab.FTolText = "80";
        var tol80 = tab.FTol == 80;
        tab.FTolText = "5000";
        var tolMax = tab.FTol == 1000;
        tab.ModeName = "FST4";
        var other = tab.PeriodChoice == 60 && tab.PeriodChoices.Contains(1800) && !tab.HasSubModes && tab.FTol == 100;
        tab.ModeName = "Q65";
        var remembered = tab.PeriodChoice == 60 && tab.SubModeName == "C" && tab.FTol == 1000;
        tab.ModeName = "FT8";
        var plain = !tab.HasPeriods && !tab.HasFTol && !tab.HasSubModes && !tab.FastGraph && !tab.IsMsk144;
        tab.ModeName = "MSK144";
        var msk = tab.FastGraph && tab.IsMsk144 && tab.HasFTol && tab.FTol == 100 && tab.PeriodChoices.SequenceEqual(new[] { 5, 10, 15, 30 }) &&
                  tab.ShortMessages && !tab.Swl && DigitalBands.All.First(b => b.Name == "2").DialHz(DigitalMode.Msk144) == 144_360_000;
        Check(periods && refused && changed && sub && tol && tol80 && tolMax && other && remembered && plain && msk,
            $"parametri del modo: T/R, sottomodo e F Tol per modo e ricordati; Fast Graph e Sh/SWL solo in MSK144; 2 m MSK144 su 144,360 " +
            $"({periods} {refused} {changed} {sub} {tol} {tol80} {tolMax} {other} {remembered} {plain} {msk})");
        tab.ModeName = "FT8";
        tab.BandCommand.Execute(twenty);
        await Task.Delay(300);
        tab.AutoTx = true;
    }

    private static async Task TestDigitalTab(Dispatcher dispatcher)
    {
        Report.AppendLine("Scheda Modi digitali (FT8 e FT4)");
        var qso = new Ft8QsoLog("K1ABC", "FN42", -10, -12, new DateTime(2026, 12, 20, 12, 0, 15, DateTimeKind.Utc),
            new DateTime(2026, 12, 20, 12, 1, 0, DateTimeKind.Utc), 1500, 1480);
        var adif = AdifLog.Format(qso, DigitalMode.Ft8, 14_074_000, "IU4QRW", "JN54");
        var adif4 = AdifLog.Format(qso, DigitalMode.Ft4, 14_080_000, "IU4QRW", "JN54");
        Check(adif.Contains("<CALL:5>K1ABC", StringComparison.Ordinal) && adif.Contains("<MODE:3>FT8", StringComparison.Ordinal) &&
              adif.Contains("<BAND:3>20m", StringComparison.Ordinal) && adif.Contains("<FREQ:9>14.075500", StringComparison.Ordinal) &&
              adif.Contains("<RST_SENT:3>-10", StringComparison.Ordinal) && adif.Contains("<TIME_ON:6>120015", StringComparison.Ordinal) &&
              adif.EndsWith("<EOR>", StringComparison.Ordinal) && adif4.Contains("<SUBMODE:3>FT4", StringComparison.Ordinal),
            "registro ADIF di un QSO FT8 e FT4");
        Check(DigitalBands.Of(14_074_000)?.Name == "20" &&
              DigitalBands.All.All(b => b.Ft8Hz >= b.LowHz && b.Ft8Hz <= b.HighHz && b.Ft4Hz >= b.LowHz && b.Ft4Hz <= b.HighHz),
            "frequenze di chiamata dentro le bande");
        Check(DeviceCatalog.Info(DeviceKind.DigitalModes).DataKey == "digitali" &&
              DeviceCatalog.SharableKinds.All(k => k.Kind != DeviceKind.DigitalModes) &&
              !DeviceCatalog.IsRadio(DeviceKind.DigitalModes),
            "tipo di dispositivo «Modi digitali»: non si condivide dalla stazione remota");

        // L'ora UTC dei campioni resta stabile anche con blocchi che arrivano a tempi irregolari.
        var rx = new DigitalRx();
        var firsts = new List<DateTime>();
        var total = 0;
        rx.Samples += (s, t) => { firsts.Add(t); total += s.Length; };
        var origin = DateTime.UtcNow;
        var random = new Random(9);
        for (var i = 0; i < 400; i++)
        {
            var block = new byte[640 * 2];   // 640 campioni a 16 kHz = 40 ms
            rx.Feed(block, 16000, origin.AddMilliseconds((i + 1) * 40 + random.Next(0, 25)));
        }
        var expected = (firsts[^1] - firsts[0]).TotalSeconds;
        Check(total >= 400 * 480 - 10 && Math.Abs(expected - (firsts.Count - 1) * 0.04) < 0.05,
            "audio della radio portato a 12000 Hz con ore stabili");

        // Decodifiche sbagliate: ignorate (testo libero e «R locatore»; a priori di bassa qualità); i messaggi veri restano.
        Ft8Decode Dec(string text, int ap = 0, float quality = 0.8f) => new(-17, 0.1f, 1500, 0, ap, quality, text);
        Check(DigitalModesViewModel.IsDoubtful(Dec("IU4QRW 8T4YPT R BF92"), Ft8ParsedMessage.Parse("IU4QRW 8T4YPT R BF92")) &&
              DigitalModesViewModel.IsDoubtful(Dec("K1ABC W9XYZ -12", 2, 0.1f), Ft8ParsedMessage.Parse("K1ABC W9XYZ -12")) &&
              !DigitalModesViewModel.IsDoubtful(Dec("K1ABC W9XYZ -12", 2, 0.5f), Ft8ParsedMessage.Parse("K1ABC W9XYZ -12")) &&
              !DigitalModesViewModel.IsDoubtful(Dec("CQ DX JA1XYZ PM95"), Ft8ParsedMessage.Parse("CQ DX JA1XYZ PM95")) &&
              !DigitalModesViewModel.IsDoubtful(Dec("OK3MB SV0LS RR73"), Ft8ParsedMessage.Parse("OK3MB SV0LS RR73")),
            "decodifiche dubbie ignorate: testo libero, «R locatore» e a priori di bassa qualità; messaggi standard tenuti");

        // La nazione DXCC dal prefisso (elenco cty.dat incluso), anche per i portatili.
        Check(Dxcc.Count > 1000 && Dxcc.Country("IU4QRW") == "Italy" && Dxcc.Country("K1ABC") == "United States" &&
              Dxcc.Country("JA1XYZ") == "Japan" && Dxcc.Country("IS0ABC") == "Sardinia" && Dxcc.Country("DL1ABC/P") == "Fed. Rep. of Germany" &&
              Dxcc.Country("PJ4/K1ABC") != Dxcc.Country("K1ABC") && Dxcc.Country("<IU4QRW>") == "Italy" &&
              Dxcc.Country("") == null && Dxcc.Country(null) == null,
            "nazione DXCC dal nominativo: prefisso più lungo, isole, portatili e nominativi tra <>");
        Check(new DecodeRow(DateTime.UtcNow, Dec("CQ DX JA1XYZ PM95"), DecodeKind.Cq).Country == "Japan" &&
              new DecodeRow(DateTime.UtcNow, Dec("K1ABC IU4QRW JN54"), DecodeKind.Sent).Country == "United States" &&
              new DecodeRow(DateTime.UtcNow, Dec("IU4QRW OK2XYZ JN89"), DecodeKind.ToMe).Country == "Czech Republic",
            "nella lista dei messaggi si vede la nazione del mittente (di chi si chiama, per i nostri messaggi)");

        // La radio simulata, la scheda e un segnale FT8 vero.
        var app = new AppSettings { Devices = new() };
        using var radio = new RadioViewModel(RadioProfile.Ic7300(), new RadioSettings { Port = "" }, app, dispatcher) { AudioEnabled = false };
        radio.Confirm = (_, _) => true;
        radio.Connect();
        await Until(() => radio.IsOnline, 8000);
        radio.TestAudioRate = 16000;
        var device = DeviceCatalog.Create(DeviceKind.DigitalModes, new List<DeviceSettings>());
        using var tab = new DigitalModesViewModel(device, app, dispatcher, () => new[] { new DigitalRadio("r1", "IC-7300MK2", radio) });
        Check(tab.RadioChoices.Length == 2 && !tab.HasRadio && tab.ModeName == "FT8", "scheda nuova: nessuna radio scelta");
        tab.RadioKey = "r1";
        tab.MyCall = "iu4qrw";
        tab.MyGrid = "jn54";
        Check(tab.HasRadio && tab.MyCall == "IU4QRW" && device.DigitalModes!.Radio == "r1" && device.DigitalModes.MyGrid == "JN54",
            "la scheda ricorda radio, nominativo e locatore");

        // Le frequenze audio di Rx e Tx si scelgono da 0 a 3000 Hz (scritte o con il clic) e si leggono in numeri.
        tab.RxHzText = "0";
        tab.TxHzText = "3000";
        var edges = tab.RxHz == 0 && tab.TxHz == 3000 && tab.RxHzText == "0" && tab.TxHzText == "3000";
        tab.RxHzText = "3500";
        tab.TxHzText = "-20";
        var clamped = tab.RxHz == 3000 && tab.TxHz == 0;
        tab.SetFrequencies(1234, true, true);
        Check(edges && clamped && tab.RxHz == 1234 && tab.TxHz == 1234, "Rx e Tx Hz: da 0 a 3000 Hz, oltre i limiti si ferma al limite");
        tab.SetFrequencies(1500, true, true);

        tab.BandCommand.Execute(DigitalBands.All.First(b => b.Name == "20"));
        await Task.Delay(400);
        Check(radio.Frequency == 14_074_000 && radio.TciMode == "digu" && tab.HeaderText == "FT8 20 m", "banda 20 m: la radio va su 14,074 MHz in USB-D");
        await Until(() => radio.FilterWidth.Index == RadioViewModel.DigitalWidthIndex, 3000);
        Check(radio.FilterWidth.Index == RadioViewModel.DigitalWidthIndex && Scales.FilterWidthHz(radio.FilterWidth.Index, radio.ModeName) == 3000,
            "scegliendo la banda la radio va anche a 3000 Hz di larghezza di banda");

        tab.Monitor = true;
        var period = Ft8Period.StartOf(DateTime.UtcNow.AddMinutes(-5), DigitalMode.Ft8);
        var signal = Ft8Block("CQ K1ABC FN42", DigitalMode.Ft8, 1000, 15, 0.5);
        var calling = Ft8Block("IU4QRW K1ABC -12", DigitalMode.Ft8, 2000, 15, 0.5);
        for (var i = 0; i < signal.Length; i++) signal[i] = (short)Math.Clamp(signal[i] + calling[i], short.MinValue, short.MaxValue);
        for (var second = 0; second < 16; second++)
        {
            var part = new short[12000];
            Array.Copy(signal, second * 12000, part, 0, Math.Min(12000, Math.Max(0, signal.Length - second * 12000)));
            tab.InjectSamples(part, period.AddSeconds(second));
        }
        await Until(() => tab.BandActivity.Count >= 2, 20000);
        var cq = tab.BandActivity.FirstOrDefault(r => r.Message.StartsWith("CQ K1ABC", StringComparison.Ordinal));
        var toMe = tab.BandActivity.FirstOrDefault(r => r.Message.StartsWith("IU4QRW K1ABC", StringComparison.Ordinal));
        Check(cq is { Kind: DecodeKind.Cq } && Math.Abs(cq.Hz - 1000) <= 3 && toMe is { Kind: DecodeKind.ToMe } && Math.Abs(toMe.Hz - 2000) <= 3 &&
              tab.RxFrequency.Contains(toMe),
            "decodifica FT8: un CQ e un messaggio per noi, con le loro frequenze");

        // Doppio clic sul CQ: risponde con il periodo opposto e trasmette il messaggio giusto.
        tab.Answer(cq);
        Check(tab.TxEnabled && tab.DxCall == "K1ABC" && tab.RxHz == cq!.Hz && tab.TxHz == 1500 && tab.HasMoveTx && !tab.MoveTx,
            "doppio clic in FT8: risponde alla stazione e porta la Rx sulla sua frequenza, ma la Tx resta dov'è");
        tab.Halt();
        tab.MoveTx = true;
        tab.Answer(cq);
        Check(tab.TxEnabled && tab.TxHz == cq!.Hz && tab.RxHz == cq.Hz, "con «Tx sul corrispondente» acceso anche la Tx va sulla sua frequenza");
        tab.Halt();
        tab.MoveTx = false;
        tab.SetFrequencies(1500, true, true);
        Check(!tab.TxEnabled && !tab.IsTransmitting, "STOP TX");

        // Con «Trasmetti subito» spento il contatto si sceglie ma si trasmette solo con «Abilita TX».
        tab.AutoTx = false;
        tab.Answer(cq);
        Check(!tab.TxEnabled && tab.DxCall == "K1ABC" && tab.Status.Contains("Abilita TX", StringComparison.Ordinal),
            "con «Trasmetti subito» spento il doppio clic sceglie il contatto ma non trasmette");
        var tx1 = tab.Steps[0];
        Check(tx1 is { Step: "Tx1", IsCurrent: true } && tx1.Message == "K1ABC IU4QRW JN54" &&
              tab.Steps[1].Message.StartsWith("K1ABC IU4QRW ", StringComparison.Ordinal) && tab.Steps[5].Message == "CQ IU4QRW JN54",
            "i passi Tx1…Tx6 mostrano i messaggi, con quello in corso evidenziato");
        // «Rapporto»: un numero scelto a mano al posto di quello misurato; vuoto torna al misurato.
        tab.ReportText = "-5";
        var fixedReport = tab.Steps[1].Message == "K1ABC IU4QRW -05" && tab.Steps[2].Message == "K1ABC IU4QRW R-05" && tab.ReportText == "-05";
        tab.ReportText = "";
        Check(fixedReport && tab.ReportText == "" && tab.Steps[1].Message != "K1ABC IU4QRW -05",
            "«Rapporto» scelto a mano nei messaggi Tx2 e Tx3; vuoto torna a quello misurato");
        tab.ToggleEnableTx();
        Check(tab.TxEnabled, "«Abilita TX» abilita la trasmissione");
        tab.SelectStepCommand.Execute(tab.Steps[2]);
        Check(tab.Steps[2].IsCurrent && !tab.Steps[0].IsCurrent && tab.Steps[2].Message.StartsWith("K1ABC IU4QRW R", StringComparison.Ordinal),
            "si può scegliere a mano il passo (Tx3: R + rapporto)");
        tab.ToggleEnableTx();
        Check(!tab.TxEnabled, "«TX abilitato» premuto di nuovo disabilita");
        tab.Halt();
        tab.AutoTx = true;

        // La sequenza nella libreria: anteprima e passo scelto a mano.
        var sequencer = new Ft8QsoSequencer("IU4QRW", "JN54");
        var evenPeriod = Ft8Period.StartOf(DateTime.UtcNow, DigitalMode.Ft8);
        if (Ft8Period.SlotOf(evenPeriod) != Ft8Slot.Even) evenPeriod = evenPeriod.AddSeconds(15);
        Check(sequencer.Preview().Count == 6 && sequencer.Preview()[0].Message == "" && sequencer.Preview()[5].Message == "CQ IU4QRW JN54" &&
              !sequencer.SetStep(Ft8QsoState.Report, Ft8Slot.Even), "anteprima dei passi senza corrispondente: solo il CQ; niente passo senza contatto");
        sequencer.Call("K1ABC", Ft8Slot.Even, "FN42");
        Check(sequencer.SetStep(Ft8QsoState.Rogers, Ft8Slot.Even) && sequencer.State == Ft8QsoState.Rogers &&
              sequencer.Next(evenPeriod) is { Step: "Tx4", Message: "K1ABC IU4QRW RR73" },
            "passo scelto a mano: la sequenza trasmette proprio quello");

        // Regioni IARU: bande e limiti.
        var fortyR1 = DigitalBands.For(1).First(b => b.Name == "40");
        var fortyR2 = DigitalBands.For(2).First(b => b.Name == "40");
        Check(fortyR1.HighHz == 7_200_000 && fortyR2.HighHz == 7_300_000 && DigitalBands.Of(7_250_000, 1) == null &&
              DigitalBands.Of(7_250_000, 2)?.Name == "40" && DigitalBands.For(1).First(b => b.Name == "6").HighHz == 52_000_000 &&
              DigitalBands.For(3).First(b => b.Name == "80").HighHz == 3_900_000 && DigitalBands.ValidRegion(9) == 1,
            "bande e limiti delle regioni IARU 1, 2 e 3");
        // Bande alte: VHF e UHF, per regione e per la radio scelta.
        var twoR1 = DigitalBands.For(1).First(b => b.Name == "2");
        Check(DigitalBands.For(1).Select(b => b.Adif).Intersect(new[] { "4m", "2m", "70cm", "23cm" }).Count() == 4 &&
              !DigitalBands.For(2).Any(b => b.Name == "4") && twoR1.HighHz == 146_000_000 &&
              DigitalBands.For(2).First(b => b.Name == "2").HighHz == 148_000_000 &&
              DigitalBands.Of(432_174_000)?.Label == "70 cm" && DigitalBands.Of(144_174_000)?.Adif == "2m" &&
              DigitalBands.Of(1_296_174_000, 1)?.Adif == "23cm" && DigitalBands.Of(147_000_000, 1) == null &&
              DigitalBands.Of(147_000_000, 2)?.Name == "2",
            "bande VHF e UHF (4 m, 2 m, 70 cm, 23 cm) con i limiti per regione");
        Check(tab.Bands.Any(b => b.Name == "4") && tab.Bands.All(b => b.Unit == "m" && b.Name != "2") && tab.Bands.Any(b => b.Name == "6"),
            "la scheda mostra solo le bande che la radio scelta riceve (la IC-7300MK2 arriva ai 70 MHz)");
        tab.DialText = "7074.000";
        await Task.Delay(500);
        var inBand = radio.Frequency == 7_074_000;
        tab.DialText = "7250";
        await Task.Delay(500);
        Check(inBand && radio.Frequency == 7_074_000 && tab.Status.Contains("fuori", StringComparison.Ordinal) && tab.Region == 1,
            "frequenza scritta a mano: accettata in banda, rifiutata fuori dai limiti della regione");
        tab.Region = 2;
        tab.DialText = "7250";
        await Task.Delay(500);
        Check(radio.Frequency == 7_250_000 && tab.Bands.First(b => b.Name == "40").HighHz == 7_300_000 && tab.DialStatus.StartsWith("40 m", StringComparison.Ordinal),
            "cambiando regione cambiano i limiti: 7,250 MHz va bene in IARU 2");
        tab.Region = 1;
        tab.BandCommand.Execute(DigitalBands.All.First(b => b.Name == "20"));
        await Task.Delay(400);

        // Log4OM: i messaggi UDP di WSJT-X.
        var adifFile = Path.Combine(Path.GetTempPath(), "prova-adif-" + Guid.NewGuid().ToString("N") + ".adi");
        AdifLog.PathOverride = adifFile;
        try
        {
            using var listener = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            var port = ((System.Net.IPEndPoint)listener.Client.LocalEndPoint!).Port;
            tab.Log4Om = true;
            tab.Log4OmAddress = $"127.0.0.1:{port}";
            var logged = new Ft8QsoLog("K1ABC", "FN42", -10, -12, new DateTime(2026, 12, 20, 12, 0, 15, DateTimeKind.Utc),
                new DateTime(2026, 12, 20, 12, 1, 0, DateTimeKind.Utc), 1500, 1480);
            tab.LogQso(logged);
            listener.Client.ReceiveTimeout = 3000;
            System.Net.IPEndPoint? remote = null;
            var first = listener.Receive(ref remote);
            var second = listener.Receive(ref remote);
            var parsedFirst = WsjtxUdp.Parse(first);
            var parsedSecond = WsjtxUdp.Parse(second);
            Check(parsedFirst is { Type: WsjtxUdp.QsoLoggedType, Id: "IU4QRW" } && parsedSecond is { Type: WsjtxUdp.LoggedAdifType } &&
                  parsedSecond.Value.Adif!.Contains("<CALL:5>K1ABC", StringComparison.Ordinal) &&
                  parsedSecond.Value.Adif.Contains("<EOH>", StringComparison.Ordinal) && parsedSecond.Value.Adif.EndsWith("<EOR>", StringComparison.Ordinal) &&
                  File.Exists(adifFile) && tab.Qsos.Count == 1 && tab.Status.Contains("Log4OM", StringComparison.Ordinal) &&
                  tab.Log4OmAddress == $"127.0.0.1:{port}",
                "QSO registrato: file ADIF e messaggi UDP di WSJT-X (QSO registrato e ADIF registrato) per Log4OM");
            Check(first.Length > 60 && first[0] == 0xAD && first[1] == 0xBC && first[2] == 0xCB && first[3] == 0xDA && first[7] == 2 && first[11] == 5,
                "intestazione dei messaggi: numero magico, schema 2, tipo 5");

            // Il corrispondente che si sta chiamando va a Log4OM (messaggio «Stato») perché ne trovi il locatore.
            tab.AutoTx = false;
            tab.CallStation("K1ABC");
            (ulong DialHz, string DxCall, string DxGrid)? statusSeen = null;
            for (var attempt = 0; attempt < 6 && statusSeen is not { DxCall: "K1ABC" }; attempt++)
                statusSeen = WsjtxUdp.ParseStatus(listener.Receive(ref remote));
            Check(statusSeen is { DxCall: "K1ABC" } && statusSeen.Value.DialHz == (ulong)radio.Frequency,
                "con Log4OM acceso, chi si sta chiamando viene mandato come «Stato» di WSJT-X (frequenza e nominativo)");
            tab.Halt();

            // Il QSO finito si mette a log solo se l'operatore conferma.
            var asked = new List<string>();
            var answer = false;
            tab.Confirm = (_, message) => { asked.Add(message); return answer; };
            tab.AskAndLog(logged);
            var refused = tab.Qsos.Count == 1 && tab.Status.Contains("non messo a log", StringComparison.Ordinal);
            answer = true;
            tab.AskAndLog(logged);
            Check(asked.Count == 2 && asked[0].Contains("K1ABC", StringComparison.Ordinal) && refused && tab.Qsos.Count == 2,
                "a QSO concluso (RRR, RR73 o 73) chiede sempre «Mettere a log il QSO?»: no non registra, sì registra");
            tab.Confirm = (_, _) => true;

            // I messaggi trasmessi compaiono nella «Frequenza di ricezione», in colore diverso e con «TX» al posto del rapporto.
            tab.AddSentRow(DateTime.UtcNow, 1500, "K1ABC IU4QRW JN54");
            var sentRow = tab.RxFrequency.LastOrDefault();
            tab.Answer(sentRow);
            Check(sentRow is { Kind: DecodeKind.Sent, Snr: "TX", Message: "K1ABC IU4QRW JN54" } &&
                  !ReferenceEquals(sentRow.Brush, new DecodeRow(DateTime.UtcNow, sentRow.Decode, DecodeKind.Normal).Brush),
                "il messaggio trasmesso si vede nella frequenza di ricezione, in un altro colore");
        }
        finally
        {
            AdifLog.PathOverride = null;
            tab.Log4Om = false;
            try { File.Delete(adifFile); } catch (IOException) { }
        }

        // Gli altri modi: elenco, frequenze di chiamata, solo ricezione e decodifica vera di segnali sintetici.
        await TestOtherModes(tab, radio);

        // Trasmissione: il «Tune» manda un tono alla radio e la rimette in ricezione.
        var sentBefore = radio.ProgramAudioSent;
        tab.ToggleTune();
        var keyed = await Until(() => radio.IsTransmitting && tab.IsTuning, 4000);
        await Until(() => radio.ProgramAudioSent - sentBefore >= 16000, 4000);
        tab.ToggleTune();
        var released = await Until(() => !radio.IsTransmitting && !tab.IsTransmitting, 4000);
        Check(keyed && released && radio.ProgramAudioSent - sentBefore >= 16000, "Tune: PTT, audio alla radio e ritorno in ricezione");

        // Un CQ vero: il messaggio parte nel periodo scelto, dura quanto un segnale FT8 e il PTT si rilascia.
        var cqSent = radio.ProgramAudioSent;
        // Il CQ parte nel periodo che sta per cominciare.
        tab.TxEven = Ft8Period.SlotOf(Ft8Period.StartOf(DateTime.UtcNow, DigitalMode.Ft8).AddSeconds(15)) == Ft8Slot.Even;
        tab.CallCq();
        var begun = await Until(() => tab.IsTransmitting && radio.IsTransmitting, 40000);
        var finished = await Until(() => !radio.IsTransmitting && !tab.IsTransmitting, 20000);
        var seconds = (radio.ProgramAudioSent - cqSent) / 2.0 / 16000;
        Check(begun && finished && seconds is > 11.5 and < 13.5 && tab.NextText.StartsWith("Tx6: CQ IU4QRW JN54", StringComparison.Ordinal),
            $"CQ FT8 trasmesso ({seconds:0.0} s di audio) e PTT rilasciato");
        tab.Halt();
        tab.Monitor = false;
        radio.Disconnect();

        // Una scheda salvata ritrova la sua radio; togliendo la radio la scelta si azzera.
        var radios = new List<DigitalRadio> { new("r1", "IC-7300MK2", radio) };
        using var again = new DigitalModesViewModel(device, app, dispatcher, () => radios);
        Check(again.HasRadio && again.RadioKey == "r1", "al riavvio ritrova la radio scelta");
        radios.Clear();
        again.RadiosChanged();
        Check(!again.HasRadio && device.DigitalModes!.Radio == "", "se la radio viene tolta, la scheda resta senza radio");
    }
}
