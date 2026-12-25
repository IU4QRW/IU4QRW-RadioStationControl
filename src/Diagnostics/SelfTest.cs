using System.IO;
using System.Text;
using System.Windows.Threading;
using DualRigControl.Antenna;
using DualRigControl.Audio;
using DualRigControl.Cat;
using DualRigControl.Civ;
using DualRigControl.Net;
using DualRigControl.Sim;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>
/// Opzione --selftest report.txt: prova codifiche e comunicazione con le radio simulate.
/// Non apre porte seriali. NON sostituisce la prova con le radio vere.
/// </summary>
public static partial class SelfTest
{
    private static readonly StringBuilder Report = new();
    private static int _failures;
    private static int _passed;

    private static void Check(bool ok, string name)
    {
        if (ok) _passed++;
        else _failures++;
        Report.AppendLine((ok ? "  ok     " : "  ERRORE ") + name);
    }

    private static bool Same(byte[] actual, params byte[] expected) => actual.SequenceEqual(expected);

    public static async Task<int> RunAsync(string path, Dispatcher dispatcher)
    {
        Store.ReadOnly = true;
        // Le prove non guardano e non toccano le porte del computer.
        VirtualPorts.Override = Array.Empty<VirtualPair>();
        Report.AppendLine("Codifiche CI-V");
        Check(Same(CivBcd.EncodeFrequency(14_074_000), 0x00, 0x40, 0x07, 0x14, 0x00), "frequenza 14,074 MHz");
        Check(CivBcd.DecodeFrequency(CivBcd.EncodeFrequency(1_296_200_000)) == 1_296_200_000, "frequenza 1296,2 MHz andata e ritorno");
        Check(Same(CivBcd.EncodeLevel(128), 0x01, 0x28), "livello 128");
        Check(Same(CivBcd.EncodeTone(88.5), 0x00, 0x08, 0x85) && CivBcd.DecodeTone(CivBcd.EncodeTone(136.5)) == 136.5, "toni");
        Check(CivBcd.DecodeRit(CivBcd.EncodeRit(-1230)) == -1230, "RIT negativo");
        Check(CivBcd.DecodeOffset(CivBcd.EncodeOffset(1_600_000)) == 1_600_000, "offset duplex");
        Check(CivBcd.DecodeReference(CivBcd.EncodeReference(-7.5)) == -7.5, "riferimento scope");
        Check(Scales.FilterWidthHz(9, "USB") == 500 && Scales.FilterWidthHz(10, "USB") == 600 && Scales.FilterWidthHz(40, "USB") == 3600, "larghezza filtro");
        Check(Scales.SMeterText(120) == "S9" && Scales.SMeterText(241) == "S9+60 dB", "S-meter");
        Check(RadioViewModel.ParseFrequency("14,074") == 14_074_000 && RadioViewModel.ParseFrequency("1.296.200.000") == 1_296_200_000, "frequenza scritta a mano");
        Check(RadioViewModel.CleanCw("cq test {x}") == "CQ TEST X", "testo CW ripulito");
        Check(RadioViewModel.ParseHex("FE FE 94 E0 14 01 FD") is { } hex && Same(hex, 0x14, 0x01) && RadioViewModel.ParseHex("1Z") == null, "console esadecimale");

        var frames = new List<CivFrame>();
        var parser = new CivFrameParser();
        var stream = new byte[] { 0x11, 0xFD, 0xFE, 0xFE, 0xE0, 0x94, 0x03, 0x00, 0x40, 0x07, 0x14, 0x00, 0xFD, 0xFE, 0xFE, 0xE0, 0x94, 0xFB, 0xFD };
        foreach (var b in stream) parser.Feed(new[] { b }, frames.Add);
        Check(frames.Count == 2 && frames[0].From == 0x94 && frames[1].IsOk, "messaggi ricevuti un byte alla volta");

        Report.AppendLine("Regole di funzionamento delle radio");
        var mk2 = RadioProfile.Ic7300();
        var vhf = RadioProfile.Ic9700();
        Check(mk2.Name == "IC-7300MK2" && MemoryRecord.DataLength(mk2) == 45 && MemoryRecord.DataLength(vhf) == 64,
            "canale di memoria: 45 byte IC-7300MK2, 64 byte IC-9700");
        var sampleRecord = new MemoryRecord { Group = 1, Channel = 7, FrequencyHz = 145_600_000, Mode = 5, Filter = 1, Duplex = 1, OffsetHz = 600_000, ToneType = 1, Name = "Nome di 16 lett." };
        foreach (var profile in new[] { mk2, vhf })
        {
            var command = sampleRecord.WriteCommand(profile);
            var read = MemoryRecord.Parse(profile, command);
            Check(read is { Complete: true } && read.FrequencyHz == sampleRecord.FrequencyHz && read.Name == "Nome di 16 lett." && read.ToneType == 1,
                $"{profile.Name}: scrittura e rilettura del canale ({command.Length} byte), nome di 16 caratteri");
        }
        // Messaggi completi come li riceve la radio: 54 byte (MK2) e 74 byte (9700).
        Check(sampleRecord.WriteCommand(mk2).Length + 5 == 54 && sampleRecord.WriteCommand(vhf).Length + 5 == 74, "lunghezze dei messaggi di memoria (54 e 74)");
        var wake = RadioViewModel.PowerOnBytes(115200, 0xB6);
        Check(wake.TakeWhile(b => b == 0xFE).Count() == 182 && wake[^2] == 0x01, "accensione: 180 FE prima del comando");
        Check(CivFrame.DefaultController == 0xF4, "indirizzo del computer F4");
        Check(Same(mk2.IpPlusCommand, 0x16, 0x65) && Same(mk2.TimeOutTimerCommand, 0x1A, 0x05, 0x00, 0x32) &&
              Same(vhf.TimeOutTimerCommand, 0x1A, 0x05, 0x00, 0x41), "IP+ e timer TX dei due modelli");
        Check(mk2.MaxPowerWatts(70_200_000) == 50 && mk2.MaxPowerWatts(14_000_000) == 100, "50 W in 4 m");
        var noise = new List<CivFrame>();
        new CivFrameParser().Feed(new byte[] { 0xFE, 0xFE, 0xF4, 0xB6, 0x03, 0xFC, 0xFC, 0xFE, 0xFE, 0xF4, 0xB6, 0xFB, 0xFD }, noise.Add);
        Check(noise.Count == 1 && noise[0].IsOk, "collisione FC: messaggio scartato");

        var folder = Path.Combine(Path.GetTempPath(), "DualRigControl-prova-" + Guid.NewGuid().ToString("N"));
        Store.FolderOverride = folder;
        try
        {
            var app = new AppSettings();
            using var radio9700 = new RadioViewModel(RadioProfile.Ic9700(), new RadioSettings(), app, dispatcher);
            using var radio7300 = new RadioViewModel(RadioProfile.Ic7300(), new RadioSettings(), app, dispatcher);
            var lines = new Dictionary<RadioViewModel, ScopeLine>();
            foreach (var radio in new[] { radio9700, radio7300 })
            {
                radio.Confirm = (_, _) => true;
                radio.ScopeLineArrived += line => lines[radio] = line;
                radio.Connect();
            }
            await Until(() => radio9700.LinkState == LinkState.Online && radio7300.LinkState == LinkState.Online, 4000);
            Report.AppendLine("Due radio simulate insieme");
            Check(radio9700.LinkState == LinkState.Online && radio7300.LinkState == LinkState.Online, "entrambe collegate");
            await Until(() => lines.Count == 2, 4000);
            Check(lines.Count == 2 && lines.Values.All(l => l.Points.Length == ScopeAssembler.PointCount), "waterfall da entrambe (475 punti in 11 parti)");

            await TestSelectionButtons(radio7300);
            await TestSelectionButtons(radio9700);

            await TestRadio(radio7300, 21_200_000, 50);
            await TestRadio(radio9700, 145_350_000, 50);

            await TestCat(radio7300, () => lines.GetValueOrDefault(radio7300));
            await TestVirtualPorts(radio7300, radio9700);
            await TestAntenna(radio7300, radio9700, dispatcher);

            radio7300.Disconnect();
            radio9700.Disconnect();
            await TestNetwork(radio9700, radio7300);

            Report.AppendLine("Archivio memorie sul PC");
            var csv = Path.Combine(folder, "prova.csv");
            Directory.CreateDirectory(folder);
            var sample = new PcMemory { Name = "Con ; e \"virgolette\"", Group = "g", FrequencyHz = 145_600_000, Mode = 5, Duplex = 1, OffsetHz = 600_000, ToneType = 1, ToneHz = 88.5 };
            MemoryCsv.Export(csv, new[] { sample }, code => radio9700.Profile.ModeName((byte)code));
            var back = MemoryCsv.Import(csv, name => radio9700.Profile.Modes.FirstOrDefault(m => m.Name == name)?.Code);
            Check(back.Count == 1 && back[0].Name == sample.Name && back[0].FrequencyHz == sample.FrequencyHz && back[0].OffsetHz == 600_000, "esporta e importa CSV");

            TestMemoryOrder(dispatcher);

            await TestRemoteStation(dispatcher);

            await TestOriginalIc7300(dispatcher);

            await TestIc705(dispatcher);

            await TestIc7760(dispatcher);

            await TestDevices(dispatcher);

            await TestKnob(dispatcher);

            await TestYaesuPower(dispatcher);

            await TestYaesuTransmitAudio(dispatcher);

            await TestYaesuPttLine(dispatcher);

            TestMap();

            await TestAutoUsbAudio();

            TestYaesuPcMemories(dispatcher);

            TestVersion115(dispatcher);

            await TestExitActions(dispatcher);

            await TestPowerOffOnExit(dispatcher);

            await TestRotorAssociations(dispatcher);

            await TestAntennaAutoConnect(dispatcher);

            TestInstallScope();

            TestUsbRadioAudio(dispatcher);

            await TestIcomAudioMenu(dispatcher);

            TestRadioAudioChoice(dispatcher);

            TestAudioQueue();

            await TestRxRecorder(dispatcher);

            await TestDigitalModes(dispatcher);

            await TestDigitalTab(dispatcher);

            await TestLog4OmFollow(dispatcher);

            await TestLog4OmRotor(dispatcher);

            await TestLocalAutoAudio(dispatcher);

            await TestYaesuTune(dispatcher);

            TestAlignment(dispatcher);

            TestLanguages(dispatcher);

            await TestUpdates();

            TestManual();

            radio7300.Disconnect();
            radio9700.Disconnect();
            Check(!radio7300.IsOpen && !radio9700.IsOpen, "scollegamento");
        }
        finally
        {
            Store.FolderOverride = null;
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        Report.AppendLine().AppendLine($"Prove superate: {_passed}, fallite: {_failures}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Report.ToString());
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>Riordino delle memorie sul PC, con salvataggio nella cartella temporanea delle prove.</summary>
    private static void TestMemoryOrder(Dispatcher dispatcher)
    {
        Report.AppendLine("Riordino delle memorie sul PC");
        var app = new AppSettings();
        var own = new RadioSettings();
        using var radio = new RadioViewModel(RadioProfile.Ic9700(), own, app, dispatcher);
        radio.Confirm = (_, _) => true;
        radio.PcMemories.Clear();
        foreach (var (name, hz) in new[] { ("A", 432_000_000L), ("B", 144_100_000L), ("C", 433_000_000L), ("D", 144_200_000L), ("E", 145_000_000L) })
        {
            radio.PcMemories.Add(new PcMemoryItem(new PcMemory { Name = name, FrequencyHz = hz }, code => radio.Profile.ModeName((byte)code)));
        }
        string Order() => string.Concat(radio.PcMemories.Select(m => m.Name));
        PcMemoryItem Named(string name) => radio.PcMemories.Single(m => m.Name == name);

        var up = radio.MovePcMemory(Named("C"), MemoryMove.Up) && Order() == "ACBDE";
        var down = radio.MovePcMemory(Named("A"), MemoryMove.Down) && Order() == "CABDE";
        var top = radio.MovePcMemory(Named("D"), MemoryMove.Top) && Order() == "DCABE";
        var bottom = radio.MovePcMemory(Named("D"), MemoryMove.Bottom) && Order() == "CABED";
        var edge = !radio.MovePcMemory(Named("C"), MemoryMove.Up) && !radio.MovePcMemory(Named("D"), MemoryMove.Down) && Order() == "CABED";
        Check(up && down && top && bottom && edge, "pulsanti: su, giù, in cima, in fondo (" + Order() + ")");

        var before = radio.MovePcMemory(Named("E"), Named("C"), after: false) && Order() == "ECABD";
        var after = radio.MovePcMemory(Named("E"), Named("B"), after: true) && Order() == "CABED";
        var same = !radio.MovePcMemory(Named("A"), Named("C"), after: true) && !radio.MovePcMemory(Named("A"), Named("A"), after: false);
        Check(before && after && same && ReferenceEquals(radio.SelectedPcMemory, Named("E")),
            "trascinamento: prima e dopo una memoria, che resta selezionata");

        // Con «Cerca» si vedono solo le memorie dei 70 cm: lo spostamento riguarda quelle.
        radio.Search = "43";
        var visible = string.Concat(radio.PcMemoryView.Cast<PcMemoryItem>().Select(m => m.Name));
        var filtered = radio.MovePcMemory(Named("A"), MemoryMove.Up) &&
                       string.Concat(radio.PcMemoryView.Cast<PcMemoryItem>().Select(m => m.Name)) == "AC";
        radio.Search = "";
        Check(visible == "CA" && filtered && Order() == "ACBED", "con «Cerca» attivo si spostano le memorie visibili");

        // Un clic sul titolo di una colonna ordina attraverso la tabella: l'app deve accorgersene.
        var grid = new System.Windows.Controls.DataGrid { ItemsSource = radio.PcMemoryView };
        var noticed = false;
        radio.PropertyChanged += (_, e) => noticed |= e.PropertyName == nameof(RadioViewModel.IsPcSorted);
        grid.Items.SortDescriptions.Add(new System.ComponentModel.SortDescription("FrequencyHz", System.ComponentModel.ListSortDirection.Ascending));
        Check(noticed && radio.IsPcSorted, "l'ordinamento dalla tabella viene riconosciuto");
        grid.Items.SortDescriptions.Clear();

        radio.PcMemoryView.SortDescriptions.Add(new System.ComponentModel.SortDescription("FrequencyHz", System.ComponentModel.ListSortDirection.Ascending));
        var refused = radio.IsPcSorted && !radio.MovePcMemory(Named("C"), MemoryMove.Top) && !radio.MovePcMemory(Named("C"), Named("A"), false) &&
                      Order() == "ACBED";
        radio.RestoreOwnOrder();
        Check(refused && !radio.IsPcSorted && string.Concat(radio.PcMemoryView.Cast<PcMemoryItem>().Select(m => m.Name)) == "ACBED",
            "ordinando per colonna il tuo ordine non cambia e si può ritrovare");

        radio.PcMemoryView.SortDescriptions.Add(new System.ComponentModel.SortDescription("FrequencyHz", System.ComponentModel.ListSortDirection.Ascending));
        radio.Confirm = (_, _) => false;
        radio.KeepSortedOrder();
        var cancelled = radio.IsPcSorted && Order() == "ACBED";
        radio.Confirm = (_, _) => true;
        radio.KeepSortedOrder();
        Check(cancelled && !radio.IsPcSorted && Order() == "BDEAC", "«Tieni quest'ordine» solo dopo conferma (" + Order() + ")");

        radio.MovePcMemory(Named("C"), MemoryMove.Top);
        Store.ReadOnly = false;
        try
        {
            radio.SaveMemories();
            using var reopened = new RadioViewModel(RadioProfile.Ic9700(), own, app, dispatcher);
            Check(string.Concat(reopened.PcMemories.Select(m => m.Name)) == "CBDEA", "il tuo ordine resta dopo la riapertura");
        }
        finally { Store.ReadOnly = true; }
    }

    /// <summary>La porta di un programma esterno, finta: si scrive come lui e si legge ciò che riceve.</summary>
    private sealed class ProgramPort : ICivTransport
    {
        private readonly List<byte> _received = new();

        public bool Closed { get; private set; }
        public string Description => "programma finto";
        public event Action<byte[]>? DataReceived;
        public event Action<string>? Failed { add { } remove { } }
        public void Open() { }

        public void Write(byte[] data)
        {
            lock (_received) _received.AddRange(data);
        }

        public void Dispose() => Closed = true;

        private List<CivFrame> Frames()
        {
            var frames = new List<CivFrame>();
            lock (_received) new CivFrameParser().Feed(_received.ToArray(), frames.Add);
            return frames;
        }

        /// <summary>Invia un comando come fa un programma (da E0) e raccoglie quello che torna.</summary>
        public async Task<List<CivFrame>> Ask(byte radio, int expected, params byte[] body)
        {
            lock (_received) _received.Clear();
            DataReceived?.Invoke(CivFrame.Build(radio, 0xE0, body));
            await Until(() => Frames().Count >= expected, 2500);
            await Task.Delay(150);
            return Frames();
        }

        /// <summary>La risposta (l'ultimo messaggio diretto al programma).</summary>
        public async Task<byte[]> Reply(params byte[] body) =>
            (await Ask(0x94, 2, body)).LastOrDefault(f => f.To == 0xE0)?.Body ?? Array.Empty<byte>();
    }

    private static async Task TestCat(RadioViewModel radio, Func<ScopeLine?> lastScopeLine)
    {
        Report.AppendLine("Porte CAT per altri programmi (con un programma finto)");
        var pairs = VirtualPorts.ParsePairs(new[]
        {
            (@"\Device\Serial0", "COM1"), (@"\Device\com0com10", "COM21"), (@"\Device\com0com20", "COM121"),
            (@"\Device\com0com13", "COM11"), (@"\Device\com0com23", "COM12"), (@"\Device\com0com14", "COM13"),
        });
        Check(pairs.Count == 2 && pairs[0] == new VirtualPair("COM121", "COM21", 0) && pairs[1] == new VirtualPair("COM11", "COM12", 3),
            "riconoscimento delle coppie com0com e del loro numero");

        var port = new ProgramPort();
        radio.CatTransportFactory = _ => port;
        Check(radio.CatPorts.Count == 6 && radio.CatPorts.Select((p, i) => p.Description == $"Porta CAT {i + 1}" && p.BaudRate == 38400 && p.Echo).All(ok => ok),
            "sei porte generiche pronte: 38400 baud, eco accesa");
        var row = radio.CatPorts[0];
        row.Settings.Port = "PROVA";
        row.IsEnabled = true;
        Check(row.IsActive, "porta condivisa aperta: " + row.Status);

        // Il programma usa 94h anche se la radio ha un altro indirizzo: la risposta deve venire da 94h.
        var frames = await port.Ask(0x94, 2, 0x03);
        Check(frames.Count == 2 && frames[0] is { To: 0x94, From: 0xE0 } && frames[1] is { To: 0xE0, From: 0x94 } &&
              frames[1].Body.Length == 6 && CivBcd.DecodeFrequency(frames[1].Body.AsSpan(1, 5)) == radio.Frequency,
            "lettura della frequenza: eco e risposta dall'indirizzo usato dal programma");

        var set = await port.Reply(new byte[] { 0x05 }.Concat(CivBcd.EncodeFrequency(14_100_000)).ToArray());
        var followed = await Until(() => radio.Frequency == 14_100_000, 2500);
        Check(Same(set, 0xFB) && followed, "il programma cambia frequenza e l'app la segue");
        var mode = await port.Reply(0x04);
        Check(mode.Length == 3 && mode[1] == radio.ModeCode, "lettura del modo");
        Check(Same(await port.Reply(0x19, 0x00), 0x19, 0x00, 0x94), "identificativo coerente con l'indirizzo del programma");

        var on = await port.Reply(0x1C, 0x00, 0x01);
        var transmitting = radio.IsTransmitting;
        var off = await port.Reply(0x1C, 0x00, 0x00);
        Check(Same(on, 0xFB) && transmitting && Same(off, 0xFB) && !radio.IsTransmitting, "PTT dal programma, visto e gestito dall'app");

        radio.CatAllowPtt = false;
        var deniedPtt = await port.Reply(0x1C, 0x00, 0x01);
        var deniedCw = await port.Reply(0x17, 0x43, 0x51);
        Check(Same(deniedPtt, 0xFA) && Same(deniedCw, 0xFA) && !radio.IsTransmitting, "PTT dei programmi spento: PTT e CW rifiutati");
        radio.CatAllowPtt = true;

        // Come STOP TX: sospende il PTT esterno e torna in ricezione.
        await port.Reply(0x1C, 0x00, 0x01);
        radio.SuspendCatPtt();
        radio.SetTransmit(false);
        var again = await port.Reply(0x1C, 0x00, 0x01);
        var stayedOff = radio.IsCatPttSuspended && Same(again, 0xFA) && !radio.IsTransmitting;
        radio.ResumeCatPttCommand.Execute(null);
        var resumed = await port.Reply(0x1C, 0x00, 0x01);
        await port.Reply(0x1C, 0x00, 0x00);
        Check(stayedOff && Same(resumed, 0xFB) && !radio.IsTransmitting, "STOP TX blocca il PTT dei programmi finché non lo si riattiva");

        var scopeOff = await port.Reply(0x27, 0x11, 0x00);
        var before = lastScopeLine();
        var stillDrawing = await Until(() => !ReferenceEquals(lastScopeLine(), before), 2500);
        Check(Same(scopeOff, 0xFB) && stillDrawing, "il programma non può fermare la cascata dell'app");

        row.Echo = false;
        frames = await port.Ask(0x94, 1, 0x03);
        Check(frames.Count == 1 && frames[0].To == 0xE0, "eco spenta: solo la risposta");
        row.Echo = true;

        await port.Reply(0x1C, 0x00, 0x01);
        var keyed = radio.IsTransmitting;
        row.IsEnabled = false;
        Check(keyed && !radio.IsTransmitting && port.Closed && !row.IsActive, "chiudendo la porta mentre trasmette si torna in ricezione");

        radio.IsRadioPort = name => name == "COM3";
        row.Settings.Port = "COM3";
        row.IsEnabled = true;
        Check(!row.IsActive && !row.IsEnabled, "la porta CI-V di una radio non si può condividere");

        port = new ProgramPort();
        row.Settings.Port = "PROVA";
        row.IsEnabled = true;
        radio.Disconnect();
        frames = await port.Ask(0x94, 2, 0x03);
        Check(frames.Count == 1 && frames[0].To == 0x94, "radio scollegata: nessuna risposta, come una radio spenta");
        row.IsEnabled = false;
    }

    /// <summary>Creazione, uso insieme ed eliminazione delle porte, con un finto com0com.</summary>
    private static async Task TestVirtualPorts(RadioViewModel radio, RadioViewModel other)
    {
        Report.AppendLine("Porte create dall'app (com0com FINTO: nessuna porta del PC viene toccata)");
        Check(VirtualPorts.ParseHelper(new[] { "crea", "31:131", "32:132" }) is { Count: 2 } commands &&
              commands[0] == "install PortName=COM#,RealPortName=COM31,EmuOverrun=yes PortName=COM#,RealPortName=COM131,EmuOverrun=yes" &&
              VirtualPorts.ParseHelper(new[] { "elimina", "3" }) is ["remove 3"],
            "comandi per com0com");
        Check(new[]
            {
                new[] { "crea", "31:131 & calc" }, new[] { "crea", "31:999" }, new[] { "crea", "0:100" }, new[] { "crea", "31:31" },
                new[] { "elimina", "3;calc" }, new[] { "elimina", "-1" }, new[] { "installa", "1" }, new[] { "crea" },
            }.All(a => VirtualPorts.ParseHelper(a) == null),
            "la modalità amministratore accetta solo numeri validi");

        radio.Connect();
        await Until(() => radio.LinkState == LinkState.Online, 4000);
        await Task.Delay(800);

        var system = new List<VirtualPair>();
        var created = new List<IReadOnlyList<PairRequest>>();
        var removed = new List<int>();
        var opened = new Dictionary<string, (ProgramPort Port, int Baud)>();
        var nextIndex = 0;
        string? failure = null;
        VirtualPorts.Override = system.ToArray();
        foreach (var station in new[] { radio, other })
        {
            station.DriverInstalled = () => true;
            station.Cat.StationPorts = () => new[] { radio, other }.SelectMany(r => r.CatPorts.Select(p => (r.Cat, p)));
            station.CatTransportFactory = settings =>
            {
                var fake = new ProgramPort();
                opened[settings.Port] = (fake, settings.BaudRate);
                return fake;
            };
            station.PairCreator = requests =>
            {
                created.Add(requests);
                if (failure != null) return Task.FromResult<string?>(failure);
                system.AddRange(requests.Select(r => new VirtualPair($"COM{r.App}", $"COM{r.Program}", nextIndex++)));
                VirtualPorts.Override = system.ToArray();
                return Task.FromResult<string?>(null);
            };
            station.PairRemover = index =>
            {
                removed.Add(index);
                system.RemoveAll(p => p.Index == index);
                VirtualPorts.Override = system.ToArray();
                return Task.FromResult<string?>(null);
            };
        }

        foreach (var port in radio.CatPorts)
        {
            port.Settings.Port = "";
            port.Settings.ProgramPort = "";
        }
        radio.RefreshCatChoices();
        Check(radio.CatPorts.Select(p => p.ChoiceKey).SequenceEqual(Enumerable.Range(31, 6).Select(n => $"COM{n}")) &&
              radio.CatChoices.Any(c => c.Key == "COM40" && c.Label.EndsWith("da creare", StringComparison.Ordinal)),
            "numeri COM già proposti alle sei righe");

        var names = new[] { "Log di stazione", "FT8", "Contest", "Rotore", "Amplificatore", "Cluster" };
        var speeds = new[] { 4800, 9600, 19200, 38400, 57600, 115200 };
        for (var i = 0; i < 6; i++)
        {
            radio.CatPorts[i].Description = names[i];
            radio.CatPorts[i].BaudRate = speeds[i];
        }
        radio.ActivateAllCatCommand.Execute(null);
        await Until(() => radio.CatPorts.All(p => p.IsActive), 3000);
        Check(radio.CatPorts.All(p => p.IsActive) && created.Count == 1 && created[0].Count == 6 &&
              created[0][0] == new PairRequest(31, 131), "sei porte create con una sola richiesta e attivate");
        Check(Enumerable.Range(0, 6).All(i => opened.TryGetValue($"COM{131 + i}", out var o) && o.Baud == speeds[i]),
            "ogni porta aperta dal lato dell'app con la propria velocità");

        var first = await opened["COM131"].Port.Reply(0x03);
        var last = await opened["COM136"].Port.Reply(0x04);
        Check(first.Length == 6 && last.Length == 3, "due programmi collegati insieme alla stessa radio");

        var saved = System.Text.Json.JsonSerializer.Deserialize<RadioSettings>(System.Text.Json.JsonSerializer.Serialize(radio.Settings));
        Check(saved!.CatPorts.Select(p => p.Program).SequenceEqual(names) && saved.CatPorts.Select(p => p.BaudRate).SequenceEqual(speeds) &&
              saved.CatPorts[5].ProgramPort == "COM36" && saved.CatPorts[5].Enabled, "descrizioni, porte e velocità salvate");

        var foreign = other.CatPorts[0];
        foreign.Settings.ProgramPort = "COM31";
        foreign.IsEnabled = true;
        await Task.Delay(100);
        Check(!foreign.IsActive && !foreign.IsEnabled && foreign.Status.Contains(names[0]), "una COM non può servire due righe: " + foreign.Status);
        foreign.Settings.ProgramPort = "";

        var sixth = radio.CatPorts[5];
        var index = system.Single(p => p.ProgramSide == "COM36").Index;
        sixth.DeletePortCommand.Execute(null);
        await Until(() => removed.Count == 1, 3000);
        await Task.Delay(100);
        Check(removed.SequenceEqual(new[] { index }) && !sixth.IsActive && !sixth.IsEnabled && system.Count == 5 &&
              radio.CatPorts.Take(5).All(p => p.IsActive), "eliminata solo la porta della riga scelta");

        radio.Confirm = (_, _) => false;
        sixth.IsEnabled = true;
        await Task.Delay(100);
        Check(!sixth.IsEnabled && created.Count == 1, "senza conferma non si crea nulla");
        radio.Confirm = (_, _) => true;
        failure = "com0com ha segnalato un problema.";
        sixth.IsEnabled = true;
        await Task.Delay(300);
        Check(!sixth.IsEnabled && !sixth.IsActive && sixth.Status == failure, "errore di com0com mostrato sulla riga");

        // Riavvio del programma: le porte attive si riaprono, quelle sparite non vengono ricreate da sole.
        foreach (var port in radio.CatPorts.Take(5))
        {
            radio.StopCatPort(port);
        }
        sixth.Settings.Enabled = true;
        var requestsBefore = created.Count;
        radio.StartCatPorts();
        Check(radio.CatPorts.Take(5).All(p => p.IsActive) && !sixth.IsEnabled && created.Count == requestsBefore,
            "all'avvio le porte si riaprono e nulla viene creato senza chiedere");

        radio.AddCatPortCommand.Execute(null);
        var seven = radio.CatPorts.Count;
        radio.RemoveCatRowCommand.Execute(null);
        radio.RemoveCatRowCommand.Execute(null);
        Check(seven == 7 && radio.CatPorts.Count == 6, "righe aggiuntive; le prime sei restano");

        foreach (var port in radio.CatPorts.Where(p => p.IsEnabled).ToList()) port.IsEnabled = false;
        VirtualPorts.Override = Array.Empty<VirtualPair>();

        // com0com disinstallato: spariscono il driver e le porte che aveva creato.
        system.Clear();
        radio.DriverInstalled = () => false;
        var gone = radio.CatPorts[0];
        gone.Settings.Enabled = true;
        radio.StartCatPorts();
        var atStart = !gone.IsActive && !gone.IsEnabled && gone.Status.Contains("manca com0com", StringComparison.Ordinal);
        requestsBefore = created.Count;
        gone.IsEnabled = true;
        await Task.Delay(150);
        Check(atStart && !gone.IsActive && !gone.IsEnabled && created.Count == requestsBefore &&
              radio.CatMessage.StartsWith("Manca com0com", StringComparison.Ordinal),
            "senza com0com: le porte create non si aprono e l'app lo dice");

        // Una porta fatta con un altro strumento (qui finta) non dipende da com0com.
        gone.Settings.ProgramPort = "";
        gone.Settings.Port = "ALTRA";
        gone.IsEnabled = true;
        var answered = gone.IsActive ? await opened["ALTRA"].Port.Reply(0x03) : Array.Empty<byte>();
        Check(answered.Length == 6, "senza com0com: con una porta di un altro strumento i comandi passano");
        gone.IsEnabled = false;
    }

    /// <summary>Antenna Ultrabeam con la centralina simulata: nessuna porta del PC viene aperta.</summary>
    private static async Task TestAntenna(RadioViewModel radio, RadioViewModel other, Dispatcher dispatcher)
    {
        Report.AppendLine("Antenna Ultrabeam (centralina SIMULATA: nessuna antenna viene mossa)");
        Check(Same(UltrabeamProtocol.Message(1, UltrabeamProtocol.CommandStatus), 0xF5, 0x01, 0x01, 0x55, 0xFA),
            "richiesta di stato: F5 01 01, controllo 55, FA");

        var payload = new byte[] { 0x81, 0x03, 0xF5, 0xF6, 0xFA, 0x00 };
        var frame = UltrabeamProtocol.Frame(payload);
        var decoded = new List<byte[]>();
        var decoder = new UltrabeamProtocol.Decoder();
        foreach (var value in new byte[] { 0x12, 0xFA }.Concat(frame)) decoder.Feed(new[] { value }, decoded.Add);
        var broken = frame.ToArray();
        broken[2] ^= 0x01;
        decoder.Feed(broken, decoded.Add);
        Check(frame.Skip(1).SkipLast(1).All(b => b is not (0xF5 or 0xFA)) && decoded.Count == 1 && decoded[0].SequenceEqual(payload),
            "byte speciali protetti con F6; messaggi con controllo errato scartati");

        var parsed = UltrabeamProtocol.ParseStatus(new byte[] { 5, 0, 7, 2, 0, 0xB4, 0xC3, 0, 2, 0x00, 0x01, 1 });
        Check(parsed is { FrequencyKHz: 50100, VersionMajor: 2, VersionMinor: 7, Direction: AntennaDirection.Bidirectional, Moving: true, Flags: 0x100 },
            "lettura dello stato (frequenza, versione, direzione, movimento)");

        radio.Connect();
        await Until(() => radio.LinkState == LinkState.Online, 4000);
        radio.Tune(14_074_000);
        await Task.Delay(700);

        var simulator = new SimulatedUltrabeam { MoveMilliseconds = 1200 };
        var settings = new AntennaSettings { Port = AntennaViewModel.Simulator };
        using var antenna = new AntennaViewModel(settings, dispatcher, AntennaRadios(other, radio))
        {
            TransportFactory = _ => simulator,
            Confirm = (_, _) => true,
            SettleMilliseconds = 300,
        };
        radio.TransmitBlock = () => antenna.TransmitBlockReason(radio);

        byte[] Last()
        {
            lock (simulator.Commands) return simulator.Commands.LastOrDefault() ?? Array.Empty<byte>();
        }
        int Count()
        {
            lock (simulator.Commands) return simulator.Commands.Count;
        }
        byte[] Move(int kHz) => new byte[] { 3, (byte)kHz, (byte)(kHz >> 8) };
        async Task Still() => await Until(() => !antenna.IsBusy, 6000);

        antenna.Connect();
        await Until(() => antenna.IsLinked, 3000);
        Check(antenna.IsLinked && antenna.Status!.FrequencyKHz == 14200 && antenna.VersionText.Contains("1.2"), "centralina collegata e stato letto");
        await Task.Delay(900);
        Check(Count() == 0, "con «Segui» spento non si muove nulla");

        antenna.Follow = true;
        await Until(() => Count() == 1, 3000);
        Check(Last().SequenceEqual(Move(14074)) && antenna.IsBusy, "segue la radio: comando 3 con i kHz della frequenza");

        radio.SetTransmit(true);
        var pttBlocked = !radio.IsTransmitting && radio.Status.Contains("Antenna", StringComparison.Ordinal);
        var program = new ProgramPort();
        radio.CatTransportFactory = _ => program;
        var row = radio.CatPorts[0];
        row.Settings.ProgramPort = "";
        row.Settings.Port = "PROVA";
        row.IsEnabled = true;
        var catPtt = await program.Reply(0x1C, 0x00, 0x01);
        var catCw = await program.Reply(0x17, 0x43, 0x51);
        Check(pttBlocked && Same(catPtt, 0xFA) && Same(catCw, 0xFA) && !radio.IsTransmitting,
            "in movimento: bloccati PTT dell'app, PTT e CW dei programmi");
        Check(antenna.TransmitBlockReason(other) == null, "il blocco vale solo per la radio collegata all'antenna");

        await Still();
        radio.SetTransmit(true);
        var free = radio.IsTransmitting;
        radio.SetTransmit(false);
        row.IsEnabled = false;
        Check(free && antenna.Status!.FrequencyKHz == 14074, "antenna ferma: la trasmissione è di nuovo possibile");

        await Task.Delay(900);
        radio.Tune(14_079_000);
        await Task.Delay(900);
        var ignored = Count() == 1;
        radio.Tune(14_150_000);
        await Until(() => Count() == 2, 3000);
        Check(ignored && Last().SequenceEqual(Move(14150)), "piccoli ritocchi ignorati (soglia 10 kHz), spostamenti più grandi seguiti");
        await Still();

        radio.SetTransmit(true);
        radio.Tune(14_300_000);
        await Task.Delay(1200);
        var heldWhileTransmitting = Count() == 2;
        await antenna.SelectBandAsync(21200);
        var manualRefused = Count() == 2 && antenna.Message.Contains("trasmette", StringComparison.Ordinal);
        Check(heldWhileTransmitting && manualRefused, "mentre la radio trasmette l'antenna non si muove, nemmeno a mano");
        antenna.Follow = true;
        radio.SetTransmit(false);
        await Until(() => Count() == 3, 3000);
        Check(Last().SequenceEqual(Move(14300)), "tornata in ricezione, l'antenna raggiunge la frequenza");
        await Still();

        radio.Tune(3_650_000);
        await Task.Delay(1200);
        Check(Count() == 3 && antenna.RadioInfo.Contains("fuori", StringComparison.Ordinal), "fuori dal campo dell'antenna: nessun comando");

        await antenna.SelectBandAsync(21200);
        Check(Last() is [3, 0xD0, 0x52] && !antenna.Follow, "pulsante 15 m: 21200 kHz e «Segui» spento");
        await Still();
        await antenna.StepAsync(UltrabeamProtocol.ManualStepKHz);
        Check(Last().SequenceEqual(Move(21225)), "ritocco di 25 kHz");
        await Still();
        await antenna.SetDirectionAsync(AntennaDirection.Reverse);
        var reverse = Last().SequenceEqual(new byte[] { 3, 0xE9, 0x52, 1 });
        await Still();
        Check(reverse && antenna.Status!.Direction == AntennaDirection.Reverse, "direzione 180°: frequenza attuale e codice 1");

        antenna.Confirm = (_, _) => false;
        var before = Count();
        await antenna.RetractAsync();
        var keptOut = Count() == before;
        antenna.Confirm = (_, _) => true;
        await antenna.RetractAsync();
        var retract = Last() is [2];
        await Still();
        Check(keptOut && retract && antenna.FrequencyText == "RITIRATA", "ritiro solo dopo conferma: comando 2");
        antenna.Disconnect();

        // All'avvio, con «Segui» rimasto acceso, un'antenna ritirata non viene estesa da sola.
        radio.Tune(14_074_000);
        var later = new SimulatedUltrabeam { FrequencyKHz = 0, MoveMilliseconds = 400 };
        using var restarted = new AntennaViewModel(new AntennaSettings { Port = AntennaViewModel.Simulator, Follow = true }, dispatcher, AntennaRadios(other, radio))
        {
            TransportFactory = _ => later,
            SettleMilliseconds = 300,
        };
        restarted.Connect();
        await Until(() => restarted.IsLinked, 3000);
        await Task.Delay(1500);
        var stayed = later.Commands.Count == 0;
        restarted.Follow = false;
        restarted.Follow = true;
        await Until(() => later.Commands.Count == 1, 3000);
        Check(stayed && later.Commands.Count == 1 && later.FrequencyKHz == 14074,
            "un'antenna ritirata si estende solo se si chiede di nuovo di seguire la radio");
        await Until(() => !restarted.IsBusy, 4000);

        later.Silent = true;
        await Task.Delay(2600);
        await restarted.SelectBandAsync(28500);
        Check(later.Commands.Count == 1 && restarted.Message.Contains("non è collegata", StringComparison.Ordinal),
            "centralina muta: non si mandano comandi alla cieca");
        restarted.Disconnect();

        var asked = false;
        using var busyPort = new AntennaViewModel(new AntennaSettings { Port = "COM9" }, dispatcher, AntennaRadios(other, radio))
        {
            IsPortInUse = name => name == "COM9",
            TransportFactory = _ =>
            {
                asked = true;
                return new SimulatedUltrabeam();
            },
        };
        busyPort.Connect();
        Check(!asked && !busyPort.IsOpen, "una porta già usata da radio o porte CAT non viene aperta");
        radio.TransmitBlock = () => null;
    }

    private static async Task TestNetwork(RadioViewModel radio9700, RadioViewModel radio7300)
    {
        Report.AppendLine("Collegamento di rete (con due radio di rete FINTE su questo PC)");
        var table = IcomPackets.SubstitutionTable.ToArray();
        Check(table.Length == 95 && table.OrderBy(b => b).SequenceEqual(Enumerable.Range(32, 95).Select(i => (byte)i)),
            "tabella di utente e password: 95 valori tutti diversi");

        var usual = new LanOptions("radio", 50010, "u", "p");
        var chosen = new LanOptions("radio", 50010, "u", "p", 50021, 50022);
        Check(usual.CivPort == 50011 && usual.AudioPort == 50012 && chosen.CivPort == 50021 && chosen.AudioPort == 50022,
            "porte CI-V e audio: successive a quella di controllo, oppure quelle scritte");

        // La prima radio finta ha porte CI-V e audio tutte sue e le comunica da sé; la seconda no.
        using var server9700 = new FakeLanRadio(RadioProfile.Ic9700(), "operatore", "Segreta-123", ownPorts: true);
        using var server7300 = new FakeLanRadio(RadioProfile.Ic7300(), "operatore", "Segreta-123");

        var refused = "";
        try
        {
            using var wrong = new LanTransport(new LanOptions("127.0.0.1", server9700.ControlPort, "operatore", "sbagliata"));
            await Task.Run(wrong.Open);
        }
        catch (IcomLanException ex) { refused = ex.Message; }
        Check(refused.Contains("errati", StringComparison.Ordinal), "password errata: rifiutata con un messaggio chiaro");

        var audio = new Dictionary<RadioViewModel, int>();
        var scopes = new Dictionary<RadioViewModel, ScopeLine>();
        foreach (var (radio, server) in new[] { (radio9700, server9700), (radio7300, server7300) })
        {
            radio.AudioEnabled = false;
            radio.Settings.Port = RadioViewModel.LanPort;
            radio.Settings.NetHost = "127.0.0.1";
            radio.Settings.NetPort = server.ControlPort;
            radio.Settings.NetUser = "operatore";
            radio.SetNetPassword("Segreta-123");
            radio.ScopeLineArrived += line => scopes[radio] = line;
        }
        Check(radio9700.Settings.NetSecret.Length > 0 && !radio9700.Settings.NetSecret.Contains("Segreta") && radio9700.GetNetPassword() == "Segreta-123",
            "password salvata protetta, non in chiaro");

        // L'indirizzo CI-V scritto è sbagliato apposta: il programma deve trovare quello giusto.
        radio7300.AddressText = "94";
        // Il registro a video conserva solo le ultime righe: quelle di rete si raccolgono man mano che arrivano.
        var record = new List<string>();
        void Collect(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            foreach (string line in e.NewItems ?? Array.Empty<string>())
                if (line.StartsWith("RETE ", StringComparison.Ordinal)) record.Add(line);
        }
        radio9700.ConsoleLog.CollectionChanged += Collect;
        radio9700.Connect();
        radio7300.Connect();
        await Until(() => radio9700.LinkState == LinkState.Online && radio7300.LinkState == LinkState.Online, 12000);
        Check(radio9700.LinkState == LinkState.Online && radio7300.LinkState == LinkState.Online && radio9700.BadgeText == "IN RETE",
            $"due radio in rete insieme ({radio9700.Status} | {radio7300.Status})");
        Check(radio7300.Settings.Address == 0xB6, "indirizzo CI-V trovato da solo");
        var session = radio9700.LanSession;
        if (session == null) return;
        session.AudioReceived += pcm => audio[radio9700] = audio.GetValueOrDefault(radio9700) + pcm.Length;
        Check(session.RadioName == "IC-9700", "nome dichiarato dalla radio");
        await Until(() => record.Any(l => l.Contains("7. La radio risponde")), 2000);
        radio9700.ConsoleLog.CollectionChanged -= Collect;
        var logged = record.Any(l => l.Contains("[annuncio]")) && record.Any(l => l.Contains("6. Apertura")) && record.Any(l => l.Contains("7. La radio risponde"));
        Check(logged, "registro di rete: annuncio spontaneo ignorato, tutti i passaggi annotati" +
                      (logged ? "" : " [" + string.Join(" | ", record.Take(30)) + "]"));
        Check(record.All(l => !l.Contains("Segreta") && !l.Contains("operatore")), "registro di rete senza utente né password");

        await Until(() => scopes.Count == 2 && audio.GetValueOrDefault(radio9700) > 20_000, 6000);
        Check(scopes.Count == 2 && scopes.Values.All(l => l.Points.Length == ScopeAssembler.PointCount), "waterfall in rete (475 punti in un solo messaggio)");
        Check(audio.GetValueOrDefault(radio9700) > 20_000, "audio ricevuto dalla radio");

        radio9700.Tune(144_310_000);
        await Task.Delay(1200);
        radio9700.ConsoleLog.Clear();
        radio9700.ConsoleInput = "03";
        radio9700.SendConsoleCommand.Execute(null);
        await Until(() => radio9700.ConsoleLog.Count >= 2, 2000);
        Check(radio9700.ConsoleLog.Any(l => l.EndsWith("RX ← 03 00 00 31 44 01", StringComparison.Ordinal)), "comandi CI-V in rete (frequenza)");

        var before = server9700.AudioBytesReceived;
        session.SendAudio(new byte[IcomPackets.AudioFrameBytes]);
        await Until(() => server9700.AudioBytesReceived >= before + IcomPackets.AudioFrameBytes, 2000);
        Check(server9700.AudioBytesReceived - before == IcomPackets.AudioFrameBytes, "audio del microfono inviato in due pacchetti");

        var repeated = server9700.Repeated;
        server9700.AskRetransmission();
        await Until(() => server9700.Repeated > repeated, 2000);
        Check(server9700.Repeated > repeated, "pacchetto richiesto dalla radio: ritrasmesso");

        // Apre gli altoparlanti predefiniti senza riprodurre suoni; il microfono non viene toccato.
        try
        {
            using var speakers = new RadioAudio();
            speakers.StartPlayback(-1);
            speakers.Play(new byte[IcomPackets.AudioFrameBytes]);
            await Task.Delay(150);
            Check(true, $"altoparlanti del PC apribili ({RadioAudio.Outputs().Count - 1} uscite, {RadioAudio.Inputs().Count - 1} microfoni elencati)");
        }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException)
        {
            Report.AppendLine("  info   nessun altoparlante disponibile su questo PC: " + ex.Message);
        }

        var gain = RadioAudio.Scale(new byte[] { 0x00, 0x40, 0x00, 0xC0 }, 4f, out var peak);
        Check(gain.SequenceEqual(new byte[] { 0xFF, 0x7F, 0x00, 0x80 }) && peak > 0.99, "guadagno audio senza distorsione oltre il fondo scala");
        Check(server9700.DeclaredPortsMatch && server9700.CivOpen, "porte e flusso CI-V aperti come richiesto");

        // Quando il microfono del PC va (e non va) in rete. In questa prova nessun microfono viene aperto.
        await Task.Delay(900);
        var quiet = !radio9700.IsMicrophoneLive;
        radio9700.SetTransmit(true);
        var liveOnPtt = radio9700.IsMicrophoneLive;
        radio9700.SetTransmit(false);
        var closedAfter = !radio9700.IsMicrophoneLive;
        Check(quiet && liveOnPtt && closedAfter, "microfono in rete solo mentre si trasmette da qui");
        await Task.Delay(900);
        // VOX trovato acceso sulla radio (come se l'avesse lasciato acceso qualcuno alla stazione).
        radio9700.Vox.TryApply(new byte[] { 0x16, 0x46, 0x01 });
        var radioVoxIgnored = radio9700.Vox.IsOn && !radio9700.IsMicrophoneLive;
        radio9700.Vox.IsOn = false;
        radio9700.Vox.IsOn = true;
        var voxFromHere = radio9700.IsMicrophoneLive;
        radio9700.StopRemoteVox();
        Check(radioVoxIgnored && voxFromHere && !radio9700.Vox.IsOn && !radio9700.IsMicrophoneLive,
            "VOX: microfono solo se acceso da qui; STOP TX lo spegne");

        radio9700.Disconnect();
        radio7300.Disconnect();
        await Until(() => server9700.Deauthorized && server9700.Disconnects >= 3 && !server9700.CivOpen, 3000);
        Check(server9700.Deauthorized && server9700.Disconnects >= 3 && !server9700.CivOpen, "chiusura ordinata: accesso liberato");
    }

    private static async Task<bool> Until(Func<bool> condition, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > until) return false;
            await Task.Delay(25);
        }
        return true;
    }

    /// <summary>Le due radio come le vede un'antenna: «9700» e «7300».</summary>
    private static Func<IReadOnlyList<AntennaRadio>> AntennaRadios(RadioViewModel nine, RadioViewModel seven) =>
        () => new[] { new AntennaRadio("9700", nine), new AntennaRadio("7300", seven) };

    private static async Task TestRadio(RadioViewModel radio, long frequency, int channel)
    {
        Report.AppendLine(radio.Name);
        await Task.Delay(1500);

        radio.Tune(frequency);
        radio.SetMode(0x05, 2);
        await Task.Delay(1500);
        Check(radio.Frequency == frequency && radio.ModeName == "FM" && radio.Filter == 2, "frequenza e modo restano dopo la rilettura");

        radio.AfGain.Value = 201;
        radio.NoiseBlanker.IsOn = true;
        radio.Agc.Selected = radio.Agc.Options[0];
        radio.Scope.Span.Selected = radio.Scope.Span.Options[5];
        await Task.Delay(1200);
        radio.AllParameters.OfType<LevelParam>().First().TryApply(new byte[] { 0x14, 0x01, 0x02, 0x01 });
        Check(radio.AfGain.Raw == 201 && radio.NoiseBlanker.IsOn && radio.Agc.Selected?.Label == "FAST", "comandi inviati e confermati");

        radio.ConsoleInput = "14 01";
        radio.SendConsoleCommand.Execute(null);
        await Until(() => radio.ConsoleLog.Any(l => l.Contains("RX ← 14 01")), 2000);
        Check(radio.ConsoleLog.Any(l => l.Contains("RX ← 14 01 02 01")), "la radio ha ricevuto il volume 201 (console CI-V)");

        await radio.ReadRadioMemoriesAsync();
        var used = radio.RadioMemories.Count(r => r.HasData);
        Check(used >= 4 && radio.RadioMemories.All(r => r.Record != null), $"lettura canali ({used} occupati)");

        // Per il 9700 il canale va scritto nel gruppo della banda in uso.
        var row = radio.RadioMemories.First(r => r.Channel == channel);
        radio.SelectedRadioMemory = row;
        radio.ChannelName = "Prova canale 50";
        var expectedName = radio.ChannelName[..Math.Min(radio.ChannelName.Length, radio.ChannelNameLength)].Trim();
        radio.ChannelName = expectedName;
        await radio.WriteRadioMemoryAsync(row);
        Check(row.HasData && row.Record!.FrequencyHz == frequency && row.Record.Mode == 0x05 && row.Name == expectedName &&
              radio.MemoryStatus.EndsWith("verificato.", StringComparison.Ordinal), "scrittura canale con nome: " + radio.MemoryStatus);
        await Task.Delay(800);
        Check(!radio.MemoryMode && radio.Frequency == frequency, "la scrittura non sposta il VFO");

        // La memoria sul PC porta con sé squelch, filtri, spostamento della banda passante e potenza.
        radio.SetMode(0x01, 2);
        await Task.Delay(900);
        radio.Squelch.Value = 90;
        radio.PbtInner.Value = 150;
        radio.NoiseReduction.IsOn = true;
        radio.RfPower.Value = 51;
        radio.AddMemoryCommand.Execute(null);
        var full = radio.SelectedPcMemory!;
        var held = full.Data.Settings ?? new();
        Check(held.GetValueOrDefault("SQL") == 90 && held.GetValueOrDefault("PBT1") == 150 && held.GetValueOrDefault("NR") == 1 &&
              held.GetValueOrDefault("PWR") == 51 && full.Details?.Contains("Squelch", StringComparison.Ordinal) == true,
            "la memoria sul PC salva squelch, filtri, PBT e potenza");
        radio.Squelch.Value = 10;
        radio.PbtInner.Value = 128;
        radio.NoiseReduction.IsOn = false;
        radio.RfPower.Value = 200;
        radio.SetMode(0x05, 2);
        await Task.Delay(900);
        radio.RecallPcMemory(full);
        await Task.Delay(900);
        radio.ConsoleLog.Clear();
        radio.ConsoleInput = "14 03";
        radio.SendConsoleCommand.Execute(null);
        await Until(() => radio.ConsoleLog.Count >= 2, 2000);
        Check(radio.Squelch.Raw == 90 && radio.PbtInner.Raw == 150 && radio.NoiseReduction.IsOn && radio.RfPower.Raw == 51 &&
              radio.ConsoleLog.Any(l => l.Contains("RX ← 14 03 00 90")), "richiamandola tornano nella radio");
        radio.PcMemories.Remove(full);
        radio.SetMode(0x05, 2);
        radio.Tune(frequency);
        await Task.Delay(900);

        // Passo automatico e arrotondamento del clic (FM = fonia).
        radio.TuneStep = RadioViewModel.AutoStep;
        radio.Tune(frequency + 35);
        radio.TuneSteps(1);
        var voiceWheel = radio.Frequency == frequency + 135;
        radio.TuneFromClick(frequency + 1_600);
        var voiceClick = radio.Frequency == (frequency + 1_600 + 500) / 1000 * 1000;
        radio.SetMode(0x03);
        var from = radio.Frequency;
        radio.TuneSteps(1);
        var digitalWheel = radio.Frequency == from + 10;
        radio.TuneFromClick(from + 260);
        var digitalClick = radio.Frequency == (from + 260 + 50) / 100 * 100;
        Check(voiceWheel && voiceClick && digitalWheel && digitalClick, "passo Auto (100/10 Hz) e clic (1 kHz/100 Hz)");
        radio.SetMode(0x05, 2);
        radio.Tune(frequency);
        await Task.Delay(900);

        var timer = radio.RadioTimeOut;
        timer.Selected = timer.Options[3];
        await Task.Delay(1200);
        radio.ConsoleLog.Clear();
        radio.ConsoleInput = CivBcd.Hex(radio.Profile.TimeOutTimerCommand);
        radio.SendConsoleCommand.Execute(null);
        await Until(() => radio.ConsoleLog.Count >= 2, 2000);
        Check(radio.ConsoleLog.Any(l => l.EndsWith("RX ← " + radio.ConsoleInput + " 03", StringComparison.Ordinal)), "timer TX della radio impostato a 10 minuti");

        var first = radio.RadioMemories.First(r => r.Channel == 1);
        var expected = first.Record!.FrequencyHz;
        await radio.RecallRadioMemoryAsync(first);
        await Until(() => radio.Frequency == expected, 2500);
        Check(radio.MemoryMode && radio.Frequency == expected, "richiamo canale 1");
        radio.BackToVfoCommand.Execute(null);
        await Until(() => radio.Frequency == frequency, 2500);
        Check(!radio.MemoryMode && radio.Frequency == frequency, "ritorno al VFO");

        await radio.ClearRadioMemoryAsync(row);
        Check(row.Record is { Empty: true }, "cancellazione canale: " + radio.MemoryStatus);

        var memory = radio.PcMemories[0];
        radio.RecallPcMemory(memory);
        await Task.Delay(1200);
        Check(radio.Frequency == memory.FrequencyHz && radio.ModeCode == memory.Data.Mode && radio.DataMode == memory.Data.DataMode, "richiamo memoria del PC");

        radio.SetTransmit(true);
        var power = await Until(() => radio.MainMeterCaption == "Po" && radio.MainMeterValue > 0, 2500);
        Check(radio.IsTransmitting && power, "trasmissione e misura di potenza (simulata)");
        radio.SetTransmit(false);
        await Task.Delay(900);
        Check(!radio.IsTransmitting, "ritorno in ricezione");

        // Ogni lettura periodica deve avere una risposta valida.
        var rejected = new List<string>();
        foreach (var parameter in radio.AllParameters.Where(p => p.Readable))
        {
            radio.ConsoleLog.Clear();
            radio.ConsoleInput = CivBcd.Hex(parameter.Prefix);
            radio.SendConsoleCommand.Execute(null);
            // I comandi lunghi che iniziano per 1C chiedono conferma: qui è automatica.
            await Until(() => radio.ConsoleLog.Count >= 2, 1500);
            if (!radio.ConsoleLog.Any(l => l.Contains("RX ← " + CivBcd.Hex(parameter.Prefix)))) rejected.Add(parameter.Label);
        }
        Check(rejected.Count == 0, $"{radio.AllParameters.Count(p => p.Readable)} comandi rileggibili" +
                                    (rejected.Count > 0 ? ": senza risposta " + string.Join(", ", rejected) : ""));
    }
}
