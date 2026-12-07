using System.IO;
using System.Windows.Threading;
using DualRigControl.Cat;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove del pannello completo della FT-991A: tutto con la radio simulata.</summary>
public static partial class SelfTest
{
    private static async Task TestYaesuPanel(Dispatcher dispatcher)
    {
        TestYaesuPanelFormats();
        await TestYaesuStationKeyer();
        await TestYaesuPanelTab(dispatcher);
    }

    private static void TestYaesuPanelFormats()
    {
        Report.AppendLine("FT-991A: comandi del pannello");
        Check(YaesuCat.Setting("IS0").Command(-200) == "IS0-0200;" && YaesuCat.Setting("IS0").Command(0) == "IS0+0000;" &&
              YaesuCat.Setting("FT").Command(1) == "FT3;" && YaesuCat.Setting("RL0").Command(8) == "RL008;" &&
              YaesuCat.Setting("IS0").TryRead("IS0-0420", out var shift) && shift == -420 &&
              YaesuCat.Setting("CN00").TryRead("CN00012", out var tone) && tone == 12, "formati delle impostazioni");
        var refused = YaesuCat.Settings.Where(s => !YaesuCat.IsAllowed(s.Command(s.Key switch
        {
            "PC" => 50, "SH0" => 16, "BP01" => 150, "CO01" => 800, "VD" or "SD" => 200, "KS" => 20, "RL0" => 8, _ => 0,
        }))).Select(s => s.Key).ToList();
        Check(refused.SequenceEqual(new[] { "VX", "BI" }), "tutte le impostazioni passano, tranne VOX e break-in che hanno un comando protetto (" + string.Join(" ", refused) + ")");
        Check(new[] { "PC101;", "SH022;", "IS0+1300;", "BP01321;", "CO010000;", "CN00050;", "CN01104;", "KS003;", "VD0010;", "MC000;", "MC118;" }
                  .All(c => !YaesuCat.IsAllowed(c)), "valori fuori dai limiti rifiutati");
        var channel = new YaesuChannel(5, 145_600_000, '4', 0, false, false, '2', '2', "Ripetit. è;");
        var command = channel.Command();
        Check(command == "MT005145600000+0000004020020Ripetit. e  ;" && YaesuChannel.IsWriteCommand(command) &&
              YaesuChannel.Parse(command) is { Number: 5, FrequencyHz: 145_600_000, Mode: '4', ToneMode: '2', Shift: '2', Tag: "Ripetit. e" },
            $"memoria della radio: scrittura e rilettura ({command})");
        Check(!YaesuChannel.IsWriteCommand(command.Replace("MT005", "MT000")) && !YaesuChannel.IsWriteCommand(command.Replace("MT005", "MT118")) &&
              !YaesuChannel.IsWriteCommand(command + "PS0;") && !YaesuChannel.IsWriteCommand(command.Replace("Ripetit. e  ", "a;TX1;      ")) &&
              YaesuChannel.Parse("MT001") == null && YaesuChannel.Label(99) == "099" && YaesuChannel.Label(100) == "P1L" &&
              YaesuChannel.Label(117) == "P9U", "memorie fuori formato rifiutate; nomi dei limiti di scansione");
        Check(YaesuInfo.Parse("IF003145500000-0120104100000;".Replace(";", "")) is
                  { MemoryChannel: 3, FrequencyHz: 145_500_000, ClarifierHz: -120, RxClarifier: true, TxClarifier: false, Mode: '4', VfoState: '1' },
            "lettura di «IF» (memoria, clarifier)");
        Check(YaesuCat.CleanCwText("cq test; de iu4à? =73") == "CQ TEST DE IU4? =73" && YaesuCat.WriteCwMemory(2, "tu 73") == "KM2TU 73;" &&
              YaesuCat.IsCwMemoryWrite("KM5CQ;") && !YaesuCat.IsCwMemoryWrite("KM6CQ;") && !YaesuCat.IsCwMemoryWrite("KM1CQ;PS0;") &&
              YaesuCat.PlayCw(1) == "KY6;" && YaesuCat.PlayCw(5) == "KYA;" && YaesuCat.PlayVoice(3) == "PB03;" &&
              YaesuCat.ReadCwMemory("KM3TU 73};", 3) == "TU 73", "memorie CW e comandi di invio");
        Check(new[] { "BI1;", "BI0;", "VX1;", "KY6;", "KM1TEST;", "PB01;", "PB00;", command, "AM;", "TX2;", "PS0;", "EX0010000;" }
                  .All(c => !YaesuCat.IsAllowed(c) && YaesuCat.Classify(c) == ProgramCommand.Blocked),
            "né la rete né i programmi mandano VOX, break-in, CW, voce, scritture in memoria, spegnimento o menu");
        Check(new[] { "MT001;", "KM1;", "IF;", "SH0;", "CS;" }.All(c => YaesuCat.Classify(c) == ProgramCommand.Read), "letture dei programmi");
    }

    private static async Task TestYaesuStationKeyer()
    {
        Report.AppendLine("FT-991A in una stazione remota: CW, messaggi vocali, VOX e memorie");
        var radio = new SimulatedFt991();
        var share = new YaesuShare("r", "FT-991A", radio);
        using (var host = TestStation(share))
        {
            host.Start();
            var home = new TestClient();
            await home.Connect(host, "r");
            await Until(() => home.Last is { RadioOnline: true, Values.Count: > 40 }, 12000);
            Check(home.Last?.Values?.Count >= YaesuCat.Settings.Length, $"la base riceve tutte le impostazioni ({home.Last?.Values?.Count})");
            Check(home.Last?.AppVersion == Common.AppInfo.Version && Common.AppInfo.Version.Length > 0,
                $"la stazione dice la versione del suo programma ({home.Last?.AppVersion})");
            home.Client.Send("vox", value: 1);
            home.Client.Send("cat", "VX1;");
            home.Client.Send("cat", "KY6;");
            await Task.Delay(500);
            Check(radio.Value("VX") == "0" && !radio.Received.Any(c => c is "VX1;" or "KY6;"), "da remoto il VOX non si accende, né con un comando generico");

            home.Client.Send("cat", YaesuCat.Mode('3'));
            home.Client.Send("break-in", value: 1);
            home.Client.Send("cw-play", value: 1);
            await Until(() => radio.SendingMessage, 2000);
            var sending = radio.SendingMessage && radio.Received.Contains("KY6;");
            var dropped = Environment.TickCount64;
            home.Drop();
            await Until(() => !radio.SendingMessage, 2000);
            Check(sending && !radio.SendingMessage && Environment.TickCount64 - dropped < 1200 && radio.Value("BI") == "0",
                "collegamento caduto durante il CW: si ferma subito e il break-in si spegne");

            home = new TestClient();
            await home.Connect(host, "r");
            await Until(() => home.Last is { RadioOnline: true }, 4000);
            home.Client.Send("voice-play", value: 2);
            await Until(() => radio.SendingMessage, 2000);
            sending = radio.SendingMessage;
            dropped = Environment.TickCount64;
            home.Client.Muted = true;
            await Until(() => !radio.SendingMessage, 3000);
            Check(sending && !radio.SendingMessage && radio.Received.Contains("PB00;"), "rete muta durante un messaggio vocale: «PB00»");
            home.Client.Muted = false;
            await Task.Delay(400);

            home.Client.Send("voice-play", value: 1);
            await Until(() => radio.SendingMessage, 2000);
            sending = radio.SendingMessage;
            home.Client.Send("stop-all");
            await Until(() => !radio.SendingMessage, 1500);
            Check(sending && !radio.SendingMessage, "STOP ferma il messaggio vocale");

            var memory = new YaesuChannel(20, 7_074_000, 'C', 0, false, false, '0', '0', "FT8").Command();
            home.Client.Send("cat", memory);
            await Task.Delay(300);
            var viaCat = radio.Memory(20);
            home.Client.Send("mem-write", memory);
            home.Client.Send("km-write", "KM4TEST DE REMOTO;");
            home.Client.Send("mem-write", "MT001PS0;");
            home.Client.Send("km-write", "KM1A;PS0;");
            await Until(() => radio.Memory(20) != null && radio.CwMemory(4) == "TEST DE REMOTO", 2000);
            Check(viaCat == null && radio.Memory(20)?.Tag == "FT8" && radio.CwMemory(4) == "TEST DE REMOTO" &&
                  !radio.Received.Any(c => c.Contains("PS0", StringComparison.Ordinal)),
                "memorie scritte solo con il comando dedicato e ben formate");
            home.Client.Send("ptt", value: 1);
            await Until(() => radio.Transmitting, 2000);
            home.Client.Send("mem-write", new YaesuChannel(21, 7_000_000, '1', 0, false, false, '0', '0', "NO").Command());
            await Task.Delay(500);
            home.Client.Send("ptt", value: 0);
            await Until(() => !radio.Transmitting, 2000);
            Check(radio.Memory(21) == null, "in trasmissione le memorie non si scrivono");
            home.Dispose();
        }

        var timed = new SimulatedFt991();
        using (var host = TestStation(new YaesuShare("r", "FT-991A", timed, transmitTimeoutSeconds: 1)))
        {
            host.Start();
            using var home = new TestClient();
            await home.Connect(host, "r");
            await Until(() => home.Last is { RadioOnline: true }, 4000);
            home.Client.Send("voice-play", value: 1);
            await Until(() => timed.Received.Contains("PB00;"), 3000);
            Check(timed.Received.Contains("PB00;"), "anche i messaggi vocali rispettano il tempo massimo di trasmissione");
        }

        var listen = new SimulatedFt991();
        using (var host = TestStation(new YaesuShare("r", "FT-991A", listen, allowTransmit: false)))
        {
            host.Start();
            using var home = new TestClient();
            await home.Connect(host, "r");
            await Until(() => home.Last is { RadioOnline: true }, 4000);
            home.Client.Send("cw-play", value: 1);
            home.Client.Send("voice-play", value: 1);
            home.Client.Send("break-in", value: 1);
            await Task.Delay(500);
            Check(!listen.Received.Any(c => c.StartsWith("KY", StringComparison.Ordinal) || c is "PB01;" or "BI1;"),
                "solo ascolto: niente CW, messaggi vocali o break-in");
        }

        var local = new SimulatedFt991();
        using (var host = TestStation(new YaesuShare("r", "FT-991A", local, allowVox: true)))
        {
            host.Start();
            var home = new TestClient();
            await home.Connect(host, "r");
            await Until(() => home.Last is { RadioOnline: true }, 4000);
            home.Client.Send("vox", value: 1);
            await Until(() => local.Value("VX") == "1", 2000);
            var on = local.Value("VX") == "1";
            home.Drop();
            await Until(() => local.Value("VX") == "0", 2000);
            Check(on && local.Value("VX") == "0", "VOX sulla radio di questo PC: si spegne se il collegamento si chiude");
        }
    }

    private static async Task TestYaesuPanelTab(Dispatcher dispatcher)
    {
        Report.AppendLine("Pannello completo della FT-991A (simulata)");
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        device.Yaesu!.Link = LinkKind.Demo;
        var radio = new SimulatedFt991();
        using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false, DemoRadio = () => radio };
        var answer = true;
        var questions = new List<string>();
        model.Confirm = (_, message) =>
        {
            questions.Add(message);
            return answer;
        };
        await model.ConnectAsync();
        var c = model.Controls;
        await Until(() => c.All.All(x => x.IsKnown), 15000);
        Check(c.All.All(x => x.IsKnown), "tutti i comandi mostrano il valore della radio (mancano: " +
              string.Join(", ", c.All.Where(x => !x.IsKnown).Select(x => x.Label)) + ")");
        Check(c.Width.Selected?.Label == "2400 Hz" && c.KeyerPitch.Text == "700 Hz" && c.KeyerSpeed.Text == "20 wpm" &&
              c.CtcssTone.Selected?.Label.StartsWith("88", StringComparison.Ordinal) == true, "valori leggibili");

        c.Width.Selected = c.Width.Options[9];
        await Until(() => radio.Value("SH0") == "09", 2000);
        var narrow = radio.Value("SH0") == "09" && radio.Value("NA0") == "1";
        c.Width.Selected = c.Width.Options[16];
        await Until(() => radio.Value("SH0") == "16", 2000);
        Check(narrow && radio.Value("NA0") == "0", "larghezza del filtro, con «Stretto» coerente");
        c.Shift.Value = -205;
        c.NoiseBlanker.IsOn = true;
        c.NoiseBlankerLevel.Value = 7;
        c.NoiseReduction.IsOn = true;
        c.NoiseReductionLevel.Value = 11;
        c.AutoNotch.IsOn = true;
        c.Notch.IsOn = true;
        c.NotchFrequency.Value = 120;
        c.Contour.IsOn = true;
        c.ContourFrequency.Value = 1230;
        c.MicGain.Value = 33;
        c.Processor.IsOn = true;
        c.ProcessorLevel.Value = 42;
        c.Monitor.IsOn = true;
        c.MonitorLevel.Value = 12;
        c.KeyerSpeed.Value = 25;
        c.RepeaterShift.Selected = c.RepeaterShift.Options[2];
        c.ToneMode.Selected = c.ToneMode.Options[2];
        c.CtcssTone.Selected = c.CtcssTone.Options[12];
        c.DcsCode.Selected = c.DcsCode.Options[3];
        c.Lock.IsOn = true;
        c.Tuner.IsOn = true;
        var expected = new Dictionary<string, string>
        {
            ["IS0"] = "-0200", ["NB0"] = "1", ["NL0"] = "007", ["NR0"] = "1", ["RL0"] = "11", ["BC0"] = "1", ["BP00"] = "001",
            ["BP01"] = "120", ["CO00"] = "0001", ["CO01"] = "1230", ["MG"] = "033", ["PR0"] = "1", ["PL"] = "042", ["ML0"] = "001",
            ["ML1"] = "012", ["KS"] = "025", ["OS0"] = "2", ["CT0"] = "2", ["CN00"] = "012", ["CN01"] = "003", ["LK"] = "1", ["AC"] = "001",
        };
        await Until(() => expected.All(e => radio.Value(e.Key) == e.Value), 4000);
        var wrong = expected.Where(e => radio.Value(e.Key) != e.Value).Select(e => $"{e.Key}={radio.Value(e.Key)}").ToList();
        Check(wrong.Count == 0, "filtri, disturbi, microfono, FM, blocco e accordatore arrivano alla radio " + string.Join(" ", wrong));
        await Task.Delay(2500);
        Check(c.Shift.Value == -200 && c.NotchFrequency.Text == "1200 Hz" && c.Processor.IsOn && c.RepeaterShift.Selected?.Value == 2,
            "e restano mostrati dopo la rilettura");

        model.ModeCommand.Execute(model.Modes.First(m => m.Label == "CW-U"));
        await Until(() => model.IsCwMode && c.Width.Options.Count == YaesuCat.NarrowWidths.Length, 4000);
        Check(model.IsCwMode && c.Width.Options.Count == YaesuCat.NarrowWidths.Length, "in CW compaiono le larghezze strette e l'APF");
        c.Rit.IsOn = true;
        model.ClarifierStepCommand.Execute("100");
        model.ClarifierStepCommand.Execute("-30");
        await Until(() => model.ClarifierText == "+70 Hz", 3000);
        Check(model.ClarifierText == "+70 Hz" && c.Rit.IsOn, "clarifier (RIT) a passi (" + model.ClarifierText + ")");
        model.QuickCommand.Execute("RC;");
        c.Split.IsOn = true;
        await Until(() => model.ClarifierText == "0 Hz" && radio.Value("FT") == "1", 3000);
        Check(model.ClarifierText == "0 Hz" && radio.Value("FT") == "1", "azzera clarifier e SPLIT");
        c.Split.IsOn = false;

        Report.AppendLine("Memorie della radio");
        await model.ReadRadioMemoriesAsync();
        var read = model.RadioMemories.Where(m => m.HasData).ToList();
        Check(read.Count == 5 && read[0].Tag == "SKED 40" && read[3] is { FrequencyText.Length: > 0, Extra: "TONE −" } &&
              read[4].Label == "P1L" && model.RadioMemoryView.Cast<object>().Count() == 5 && model.MemoryProgress.StartsWith("5 canali", StringComparison.Ordinal),
            $"lettura dei 117 canali ({model.MemoryProgress})");
        model.RecallChannel(read[2]);
        await Until(() => model.InMemoryMode && model.Frequency == 145_500_000, 3000);
        Check(model.InMemoryMode && model.VfoText == "MEM 003" && model.Frequency == 145_500_000 && model.ModeBadge == "FM",
            $"richiamo del canale: la scheda mostra la memoria ({model.VfoText} {model.FrequencyText})");
        model.QuickCommand.Execute("CH0;");
        await Until(() => model.VfoText == "MEM 004", 3000);
        Check(model.VfoText == "MEM 004", "canale successivo");
        model.SetFrequency(14_250_000);
        await Task.Delay(2500);
        Check(!model.InMemoryMode && model.Frequency == 14_250_000, "cambiando frequenza si torna al VFO");
        model.CopyChannelToVfo(read[3]);
        await Task.Delay(2500);
        Check(!model.InMemoryMode && model.Frequency == 430_900_000 && model.ModeBadge == "FM" && radio.Value("CT0") == "2" &&
              radio.Value("OS0") == "2", $"copia nel VFO con tono e ripetitore ({model.FrequencyText} {model.ModeBadge})");

        model.ModeCommand.Execute(model.Modes.First(m => m.Label == "DATA-U"));
        model.SetFrequency(7_074_000);
        await Task.Delay(2500);
        model.QuickSplit(5000);
        await Until(() => model.FrequencyBText.Contains("7.079.000", StringComparison.Ordinal) && c.Split.IsOn, 4000);
        Check(radio.Value("FT") == "1" && c.Split.IsOn && model.FrequencyBText.Contains("7.079.000", StringComparison.Ordinal) &&
              model.Frequency == 7_074_000, $"SPLIT +5 kHz con un clic ({model.FrequencyBText})");
        c.Split.IsOn = false;
        c.Rit.IsOn = true;
        model.QuickCommand.Execute("RC;");
        model.ClarifierStepCommand.Execute("-120");
        await Until(() => model.ClarifierText == "-120 Hz", 3000);
        await model.WriteRadioMemoryAsync(model.RadioMemories[9]);
        Check(radio.Memory(10) is { ClarifierHz: -120, RxClarifier: true, TxClarifier: false } &&
              model.Status.Contains("salvato e riletto", StringComparison.Ordinal), "con il RIT acceso il canale salva anche il clarifier");
        c.Rit.IsOn = false;
        model.QuickCommand.Execute("RC;");
        await Task.Delay(1500);
        model.CopyChannelToVfo(model.RadioMemories[9]);
        await Until(() => model.ClarifierText == "-120 Hz" && c.Rit.IsOn, 4000);
        Check(model.ClarifierText == "-120 Hz" && c.Rit.IsOn, "copiando il canale nel VFO torna anche il clarifier");
        c.Rit.IsOn = false;
        model.QuickCommand.Execute("RC;");
        await Task.Delay(2000);
        questions.Clear();
        model.RadioMemoryName = "FT8 40 metri e oltre";
        answer = false;
        await model.WriteRadioMemoryAsync(model.RadioMemories[0]);
        var untouched = radio.Memory(1)?.Tag == "SKED 40" && questions.Count == 1 && questions[0].Contains("SKED 40", StringComparison.Ordinal);
        Check(untouched, "prima di scrivere chiede conferma mostrando il contenuto del canale; senza conferma non scrive");
        answer = true;
        await model.WriteRadioMemoryAsync(model.RadioMemories[0]);
        var backup = Store.Load<List<YaesuMemoryBackup>>($"memorie-radio-copie-{device.DataKey}.json");
        var written = radio.Memory(1);
        Check(written is { FrequencyHz: 7_074_000, Mode: 'C', Tag: "FT8 40 metri" } && model.Status.Contains("salvato e riletto", StringComparison.Ordinal),
            $"canale salvato e riletto ({model.Status})");
        Check(Store.ReadOnly || backup != null && backup.Any(b => b.Channel == 1 && b.Previous.Contains("SKED 40", StringComparison.Ordinal)),
            "il contenuto precedente resta in una copia sul PC");
        var csv = Path.Combine(Store.FolderOverride ?? Path.GetTempPath(), "memorie-radio.csv");
        var withData = model.RadioMemories.Count(m => m.HasData);
        Check(withData == 6 && model.ExportRadioMemories(csv) && File.ReadAllLines(csv).Length == 7, "esportazione CSV dei canali");

        radio.NoMemoryNames = true;
        await model.ReadRadioMemoriesAsync();
        Check(model.RadioMemories.Count(m => m.HasData) == 6 && model.MemoryProgress.Contains("non ha dato il nome", StringComparison.Ordinal),
            $"radio che non desse i nomi: i canali pieni si leggono lo stesso ({model.MemoryProgress})");
        answer = false;
        questions.Clear();
        await model.WriteRadioMemoryAsync(model.RadioMemories[2]);
        Check(questions.Count == 1 && questions[0].Contains("contiene: 145", StringComparison.Ordinal),
            "e un canale pieno non viene mai presentato come vuoto");
        answer = true;
        await model.WriteRadioMemoryAsync(model.RadioMemories[2]);
        Check(radio.Memory(3)?.FrequencyHz == 145_500_000 && model.Status.StartsWith("ATTENZIONE", StringComparison.Ordinal),
            "se la radio non accetta la scrittura, lo dice");
        radio.NoMemoryNames = false;

        // Come visto con una radio vera: dopo il primo canale diversi di seguito restano senza risposta.
        radio.SilentChannels = n => n is 2 or >= 5 and <= 9;
        await model.ReadRadioMemoriesAsync();
        Check(model.RadioMemories.Count(m => m.HasData) == 5 && model.RadioMemories[1].Tag == "senza risposta" &&
              model.RadioMemories[99].HasData && model.MemoryProgress.Contains("Senza risposta: 6", StringComparison.Ordinal),
            $"canali senza risposta, anche molti di seguito, non fermano la lettura ({model.MemoryProgress})");
        radio.SilentChannels = null;
        Check(Store.ReadOnly || File.Exists(YaesuViewModel.MemoryLogPath), "le risposte della radio alla lettura restano scritte in un file");

        // Le risposte della radio vera portano sempre «001»: ogni canale resta al suo posto, con il suo contenuto.
        await model.ReadRadioMemoriesAsync();
        var asOne = model.RadioMemories.Where(m => m.HasData).Select(m => $"{m.Number} {m.Tag} {m.Channel!.Number}").ToList();
        radio.AnswersAsChannelOne = false;
        await model.ReadRadioMemoriesAsync();
        var asAsked = model.RadioMemories.Where(m => m.HasData).Select(m => $"{m.Number} {m.Tag} {m.Channel!.Number}").ToList();
        radio.AnswersAsChannelOne = true;
        var real = YaesuChannel.Parse("MT001431225000+0000104020010PONTE UHF   ;");
        Check(asOne.Count == 6 && asOne.SequenceEqual(asAsked) && model.RadioMemories[99].HasData &&
              real is { FrequencyHz: 431_225_000, Mode: '4', ToneMode: '2', Shift: '1', Tag: "PONTE UHF" },
            "la radio che risponde sempre «001» (come quella vera) viene letta canale per canale");

        // Le memorie sul PC portano con sé squelch, filtri, shift e le altre impostazioni.
        model.ModeCommand.Execute(model.Modes.First(m => m.Label == "USB"));
        model.SetFrequency(14_200_000);
        model.Squelch = 40;
        c.Shift.Value = -200;
        c.NoiseReduction.IsOn = true;
        await Task.Delay(2500);
        model.AddMemoryCommand.Execute(null);
        var full = model.SelectedMemory!;
        var held = full.Settings ?? new();
        Check(held.GetValueOrDefault("SQ0") == 40 && held.GetValueOrDefault("IS0") == -200 && held.GetValueOrDefault("NR0") == 1 &&
              held.ContainsKey("SH0") && held.ContainsKey("PC") && !held.ContainsKey("CT0") && full.Details?.Contains("Squelch: 40", StringComparison.Ordinal) == true,
            "FT-991A: la memoria sul PC salva squelch, filtri, shift e potenza (non i toni in SSB)");
        var memoryCsv = Path.Combine(Store.FolderOverride ?? Path.GetTempPath(), "memorie-pc.csv");
        var exported = model.ExportPcMemories(memoryCsv);
        var reread = MemoryCsv.Import(memoryCsv, _ => 1).Last().Settings;
        Check(exported && reread != null && reread.GetValueOrDefault("IS0") == -200 && reread.Count == held.Count,
            "le impostazioni restano anche nel CSV");
        model.Squelch = 5;
        c.Shift.Value = 0;
        c.NoiseReduction.IsOn = false;
        await Task.Delay(1500);
        model.Recall(full);
        await Until(() => radio.Value("SQ0") == "040" && radio.Value("IS0") == "-0200" && radio.Value("NR0") == "1", 4000);
        Check(radio.Value("SQ0") == "040" && radio.Value("IS0") == "-0200" && radio.Value("NR0") == "1",
            "richiamandola tornano nella radio");
        model.Memories.Remove(full);

        Report.AppendLine("CW, messaggi vocali e VOX");
        c.Lock.IsOn = false;
        await model.ReadKeyerCommandAsync();
        Check(model.KeyerMemories[0].Text == "CQ CQ CQ DE TEST K" && model.KeyerMemories[2].Text == "TU 73", "memorie CW lette dalla radio");
        model.KeyerMemories[3].Text = "test de prova;";
        model.WriteKeyerCommand.Execute(model.KeyerMemories[3]);
        await Until(() => model.KeyerMemories[3].State == "salvata nella radio", 3000);
        Check(radio.CwMemory(4) == "TEST DE PROVA" && model.KeyerMemories[3].State == "salvata nella radio", "memoria CW salvata e controllata");
        model.ModeCommand.Execute(model.Modes.First(m => m.Label == "CW-U"));
        await Task.Delay(1800);
        model.PlayCw(1);
        await Task.Delay(600);
        Check(!radio.SendingMessage && model.KeyerHint.Contains("BK-IN spento", StringComparison.Ordinal), "senza BK-IN il CW non va in aria, e la scheda lo dice");
        c.BreakIn.IsOn = true;
        await Until(() => radio.Value("BI") == "1", 2000);
        model.PlayCw(2);
        await Until(() => radio.SendingMessage && model.IsTransmitting, 2000);
        var onAir = radio.SendingMessage && model.IsTransmitting;
        model.StopKeyer();
        await Until(() => !radio.SendingMessage, 1500);
        Check(onAir && !radio.SendingMessage && radio.Value("BI") == "0", "«Ferma» interrompe il CW e spegne il BK-IN");

        model.PlayVoice(1);
        await Until(() => radio.SendingMessage, 2000);
        onAir = radio.SendingMessage;
        model.SetTransmit(false);
        await Until(() => !radio.SendingMessage, 1000);
        Check(onAir && !radio.SendingMessage, "tornare in ricezione ferma anche il messaggio vocale");

        model.TransmitBlock = () => "antenna in movimento";
        var before = radio.Received.Count(x => x is "VX1;" or "BI1;" or "PB01;" or "KY6;");
        c.Vox.IsOn = true;
        c.BreakIn.IsOn = true;
        model.PlayVoice(1);
        model.PlayCw(1);
        await Task.Delay(600);
        Check(!c.Vox.IsOn && !c.BreakIn.IsOn && radio.Received.Count(x => x is "VX1;" or "BI1;" or "PB01;" or "KY6;") == before &&
              model.Status == "antenna in movimento", "con l'antenna in movimento niente VOX, break-in, CW o voce");
        model.TransmitBlock = () => null;
        c.Vox.IsOn = true;
        await Until(() => radio.Value("VX") == "1", 2000);
        onAir = radio.Value("VX") == "1" && model.VoxAvailable;
        model.PlayVoice(3);
        await Until(() => radio.SendingMessage, 2000);
        model.StopAll();
        await Until(() => radio.Value("VX") == "0" && !radio.SendingMessage, 2000);
        Check(onAir && radio.Value("VX") == "0" && !radio.SendingMessage, "STOP TX spegne VOX e messaggi");

        var program = new TextPort();
        model.Cat.DriverInstalled = () => false;
        model.Cat.CatTransportFactory = _ => program;
        model.Cat.CatPorts[0].ChoiceKey = CatPortViewModel.AppKeyPrefix + "COM79";
        model.Cat.CatPorts[0].IsEnabled = true;
        await Until(() => model.Cat.CatPorts[0].IsActive, 2000);
        var denied = new List<string>();
        foreach (var command in new[] { "BI1;", "VX1;", "KY6;", "PB01;" }) denied.Add(await program.Ask(command));
        var channelReply = await program.Ask("MT002;");
        // Il programma riceve la risposta com'è: la radio (vera o simulata) vi scrive «001».
        Check(denied.All(r => r == "?;") && radio.Value("BI") == "0" && radio.Value("VX") == "0" && !radio.SendingMessage &&
              channelReply.StartsWith("MT001014200000", StringComparison.Ordinal),
            "un programma legge le memorie ma non accende VOX, break-in, CW o voce");

        // Un programma mette la radio in DATA: il filtro «di serie» (500 Hz) diventa 3000 Hz.
        bool Wide() => radio.Value("SH0") == "17" && radio.Value("NA0") == "0";
        model.ModeCommand.Execute(model.Modes.First(m => m.Label == "USB"));
        model.SetFrequency(14_200_000);
        await Task.Delay(1500);
        model.Controls.Width.Selected = model.Controls.Width.Options[0];
        c.Narrow.IsOn = true;
        await Until(() => radio.Value("NA0") == "1" && radio.Value("SH0") == "00", 3000);
        model.TciSetMode("digu");
        await Until(Wide, 4000);
        var onMode = Wide();
        await Task.Delay(1500);
        model.Controls.Width.Selected = model.Controls.Width.Options[16];
        await Until(() => radio.Value("SH0") == "16", 3000);
        model.TciSetFrequency(14_080_000);
        await Task.Delay(1500);
        var sameBand = radio.Value("SH0") == "16";
        model.TciSetFrequency(7_074_000);
        await Until(Wide, 4000);
        Check(onMode && sameBand && Wide(), "WSJT-X via TCI in DATA: 3000 Hz alla scelta del modo e al cambio banda, non dentro la banda");
        await Task.Delay(1500);
        model.Controls.Width.Selected = model.Controls.Width.Options[10];
        await Until(() => radio.Value("SH0") == "10", 3000);
        await program.Ask("MD0C;", expectsReply: false);
        await Until(Wide, 4000);
        var byPort = Wide();
        model.ModeCommand.Execute(model.Modes.First(m => m.Label == "USB"));
        await Task.Delay(1500);
        model.Controls.Width.Selected = model.Controls.Width.Options[14];
        await Until(() => radio.Value("SH0") == "14", 3000);
        model.TciSetFrequency(21_200_000);
        await Task.Delay(1500);
        Check(byPort && radio.Value("SH0") == "14", "anche dalla porta CAT; negli altri modi il filtro non si tocca");

        c.Vox.IsOn = true;
        await Until(() => radio.Value("VX") == "1", 2000);
        model.PlayVoice(1);
        await Until(() => radio.SendingMessage, 2000);
        model.Disconnect();
        await Until(() => radio.Value("VX") == "0" && !radio.SendingMessage, 2000);
        Check(radio.Value("VX") == "0" && !radio.SendingMessage && c.All.All(x => !x.IsKnown) && !model.InMemoryMode,
            "scollegando: VOX e messaggi fermi, comandi spenti");
    }
}
