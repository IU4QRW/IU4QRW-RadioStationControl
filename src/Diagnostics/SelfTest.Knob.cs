using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using DualRigControl.Knob;
using DualRigControl.Localization;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della manopola CrowPanel: tutto con una manopola finta e un ESP32-S3 simulato.</summary>
public static partial class SelfTest
{
    private static async Task TestKnob(Dispatcher dispatcher)
    {
        TestKnobProtocol();
        await TestKnobSafety(dispatcher);
        await TestKnobWithRadios(dispatcher);
        TestKnobFlashing();
    }

    private static void TestKnobProtocol()
    {
        Report.AppendLine("Manopola CrowPanel: messaggi");
        Check(KnobProtocol.Parse("K1 HELLO fw=1.0.0") is { Kind: KnobEventKind.Hello, Version: "1.0.0" } &&
              KnobProtocol.Parse("K1 ENC -3 18\r") is { Kind: KnobEventKind.Turn, Steps: -3, MillisPerStep: 18 } &&
              KnobProtocol.Parse("K1 BTN") is { Kind: KnobEventKind.Press } && KnobProtocol.Parse("K1 BEAT") is { Kind: KnobEventKind.Beat } &&
              KnobProtocol.Parse("K1 TAP L") is { Steps: -1 } && KnobProtocol.Parse("K1 TAP R") is { Steps: 1 }, "messaggi della manopola");
        Check(new[] { "", "ESP-ROM:esp32s3", "K1 BTN 2", "K1 ENC 0 5", "K1 ENC 900 5", "K1 ENC x y", "K1 TAP Q", "K1 HELLO fw=abc", "k1 btn" }
            .All(l => KnobProtocol.Parse(l) == null), "righe estranee ignorate");
        var line = KnobProtocol.Show(new KnobRadioState(true, true, "Radio\tdi prova è molto lunga", 144_300_000, "FM", "12,5 kHz",
            2, "S9", 0.5, "50%", -1, "1.5", true), "Nota—con\naccapo");
        var fields = line.Split('\t');
        Check(fields.Length == KnobProtocol.ShowFields + 1 && fields[0] == "K1 SHOW" && fields[3] == "Radio di prova e m" &&
              fields[7] == "100" && fields[11] == "0" && fields[14] == "Nota-con accapo" && line.All(c => c == '\t' || c is >= ' ' and <= '~'),
            "schermata per la manopola: solo ASCII, campi e limiti");
        Check(KnobProtocol.Acceleration(10) == 4 && KnobProtocol.Acceleration(20) == 2 && KnobProtocol.Acceleration(30) == 1 &&
              KnobProtocol.Acceleration(200) == 1, "accelerazione girando veloce");
        Check(KnobProtocol.Parse("K1 RAW 1234 10") is { Kind: KnobEventKind.Record, Text: "1234 10" } &&
              KnobProtocol.Parse("K1 RAW 99 S-") is { Text: "99 S-" } && KnobProtocol.Parse("K1 RAW END 5") is { Text: "END 5" } &&
              new[] { "K1 RAW x 10", "K1 RAW 5 12", "K1 RAW END x", "K1 RAW 5" }.All(l => KnobProtocol.Parse(l) == null),
            "righe della registrazione dell'encoder");
    }

    private sealed class FakeKnob : IKnobTransport
    {
        public readonly List<string> Sent = new();
        public bool Disposed;
        public event Action<string>? Line;
        public event Action? Failed;
        public void Start() { }
        public void Send(string line) { lock (Sent) Sent.Add(line); }
        public void Emit(string line) => Line?.Invoke(line);
        public void Unplug() => Failed?.Invoke();
        public void Dispose() => Disposed = true;
        public string[]? LastShow()
        {
            lock (Sent) return Sent.LastOrDefault(l => l.StartsWith("K1 SHOW", StringComparison.Ordinal))?.Split('\t');
        }
    }

    private sealed class FakeKnobRadio : IKnobRadio
    {
        public string Name { get; set; } = "Radio A";
        public bool IsOnline { get; set; } = true;
        public bool IsTransmitting { get; set; }
        public bool Refuse;
        public int Tuned, StepChanges;
        public string Status { get; set; } = "";
        public void SetTransmit(bool transmit) => IsTransmitting = transmit && !Refuse;
        public KnobRadioState KnobState() => new(IsOnline, IsTransmitting, Name, 14_200_000, "USB", "100 Hz", 0.4, "S5", 0, "", 0, "", false);
        public void KnobTune(int steps) => Tuned += steps;
        public void KnobChangeStep(int direction) => StepChanges += direction;
    }

    private static async Task TestKnobSafety(Dispatcher dispatcher)
    {
        Report.AppendLine("Manopola CrowPanel: comandi e protezioni del PTT");
        var a = new FakeKnobRadio();
        var b = new FakeKnobRadio { Name = "Radio B" };
        IKnobRadio? selected = a;
        var settings = new KnobSettings();
        long now = 100_000;
        var links = new List<FakeKnob>();
        var searches = 0;
        using var knob = new KnobViewModel(settings, dispatcher, () => selected, () => new IKnobRadio[] { a, b })
        {
            Clock = () => now,
            FindPorts = () => { searches++; return new[] { "COM99" }; },
            OpenTransport = _ => { var link = new FakeKnob(); links.Add(link); return link; },
        };
        knob.Start();
        knob.Tick();
        Check(links.Count == 0 && searches == 0, "spenta nelle impostazioni: non cerca e non apre porte");

        knob.Enabled = true;
        now += 3000;
        knob.Tick();
        knob.Tick();
        var link = links.LastOrDefault();
        Check(link != null && link.Sent.Contains(KnobProtocol.HelloRequest) && !knob.IsConnected && link.LastShow() == null,
            "apre la porta e chiede chi c'è prima di mandare altro");
        if (link == null) return;
        knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.0.0"));
        knob.Tick();
        Check(knob.IsConnected && knob.DeviceVersion == "1.0.0" && link.LastShow() is { } first && first[3] == "Radio A" && first[1] == "0",
            "riconosciuta: mostra la radio della scheda aperta");

        knob.Handle(new KnobEvent(KnobEventKind.Press));
        Check(!a.IsTransmitting, "una pressione appena collegata non trasmette");
        now += 1000;
        knob.Handle(new KnobEvent(KnobEventKind.Press));
        var keyed = a.IsTransmitting && knob.KeyedByKnob && link.LastShow() is { } tx && tx[1] == "1";
        now += 100;
        knob.Handle(new KnobEvent(KnobEventKind.Press));
        Check(keyed && !a.IsTransmitting && !knob.KeyedByKnob, "una pressione trasmette, la successiva torna in ricezione");
        now += 100;
        knob.Handle(new KnobEvent(KnobEventKind.Press));
        Check(!a.IsTransmitting, "una doppia pressione non riavvia subito la trasmissione");

        async Task<bool> Key()
        {
            now += 1000;
            knob.Handle(new KnobEvent(KnobEventKind.Press));
            await Task.Yield();
            return a.IsTransmitting;
        }

        var on = await Key();
        now += 1000;
        knob.Handle(new KnobEvent(KnobEventKind.Beat));
        now += 1000;
        knob.Tick();
        var stillOn = a.IsTransmitting;
        now += 700;
        knob.Tick();
        Check(on && stillOn && !a.IsTransmitting && a.Status.Contains("non risponde", StringComparison.Ordinal),
            "senza battiti per 1,5 s torna in ricezione");

        on = await Key();
        selected = b;
        knob.Retarget();
        Check(on && !a.IsTransmitting && !b.IsTransmitting && knob.Radio == b, "cambiando radio torna in ricezione");
        selected = null;
        knob.Retarget();
        Check(knob.Radio == b, "su una scheda che non è una radio resta l'ultima radio");
        selected = a;
        knob.Retarget();

        on = await Key();
        now += 3000;
        knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.0.0"));
        Check(on && !a.IsTransmitting, "se la manopola si riavvia torna in ricezione");

        on = await Key();
        link.Unplug();
        await Task.Delay(100);
        Check(on && !a.IsTransmitting && !knob.IsConnected && link.Disposed, "staccando il cavo torna in ricezione");

        now += 3000;
        knob.Tick();
        var second = links[^1];
        second.Emit("K1 HELLO fw=1.0.0");
        await Task.Delay(100);
        Check(links.Count == 2 && knob.IsConnected, "ricollegando il cavo si ricollega da sola");

        a.IsTransmitting = true;
        now += 1000;
        knob.Handle(new KnobEvent(KnobEventKind.Press));
        Check(!a.IsTransmitting, "se la radio trasmette per altro, la pressione la ferma");

        a.Refuse = true;
        on = await Key();
        Check(!on && !knob.KeyedByKnob && second.LastShow() is { } refused && refused[^1] == "TX non possibile", "se non si può trasmettere lo dice");
        a.Refuse = false;

        on = await Key();
        a.IsTransmitting = false;
        knob.Tick();
        a.IsTransmitting = true;
        now += 5000;
        knob.Tick();
        Check(on && a.IsTransmitting, "una trasmissione fermata e ripartita da altro non è più della manopola");
        a.IsTransmitting = false;
        knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.0.0"));

        void Spin(params (int Steps, int Millis)[] turns)
        {
            foreach (var (steps, millis) in turns)
            {
                now += 40;
                knob.Handle(new KnobEvent(KnobEventKind.Turn, steps, millis));
            }
        }

        Spin((1, 500), (2, 20), (2, 10), (3, 5), (-1, 8));
        Check(!knob.Acceleration && a.Tuned == 1 + 2 + 2 + 3 - 1, "sintonia senza accelerazione: ogni scatto è un passo, anche girando in fretta");
        knob.Acceleration = true;
        now += 500;
        var plain = a.Tuned;
        Spin((2, 20), (2, 20), (1, 10), (-1, 10), (-1, 500));
        Check(a.Tuned - plain == 2 + 2 * 2 + 4 - 1 - 1,
            "con l'accelerazione: passi più rapidi solo continuando a girare in fretta nello stesso verso");
        knob.Acceleration = false;
        var before = a.Tuned;
        a.IsTransmitting = true;
        knob.Handle(new KnobEvent(KnobEventKind.Turn, 3, 500));
        a.IsTransmitting = false;
        a.IsOnline = false;
        knob.Handle(new KnobEvent(KnobEventKind.Turn, 3, 500));
        a.IsOnline = true;
        Check(a.Tuned == before, "in trasmissione e con la radio scollegata la frequenza non cambia");
        knob.Handle(new KnobEvent(KnobEventKind.Tap, 1));
        knob.Handle(new KnobEvent(KnobEventKind.Tap, 1));
        knob.Handle(new KnobEvent(KnobEventKind.Tap, -1));
        Check(a.StepChanges == 1, "il tocco cambia il passo");
        now += 5000;
        knob.Handle(new KnobEvent(KnobEventKind.Press));
        knob.Handle(new KnobEvent(KnobEventKind.Tap, 1));
        now += 2000;
        knob.Handle(new KnobEvent(KnobEventKind.Tap, 1));
        var whileOnAir = a.StepChanges;
        knob.Handle(new KnobEvent(KnobEventKind.Press));
        now += 400;
        knob.Handle(new KnobEvent(KnobEventKind.Tap, 1));
        Check(whileOnAir == 1 && a.StepChanges == 1 && !a.IsTransmitting,
            "premendo per trasmettere il passo non cambia, né in trasmissione né subito dopo");
        now += 2000;

        var current = links[^1];
        int Requests()
        {
            lock (current.Sent) return current.Sent.Count(l => l == KnobProtocol.RecordRequest);
        }
        knob.StartRecording();
        Check(!knob.IsRecording && Requests() == 0 && knob.RecordText.Contains("aggiorna", StringComparison.OrdinalIgnoreCase),
            "registrazione: con un firmware precedente alla 1.3.0 chiede di aggiornarlo");
        knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.3.0"));
        now += 1000;
        knob.StartRecording();
        var began = knob.IsRecording && Requests() == 1;
        now += 200;
        knob.Handle(new KnobEvent(KnobEventKind.Turn, 2, 40));
        var screen = current.LastShow();
        foreach (var text in new[] { "0 11", "15000 01", "17500 S+", "END 3" })
            knob.Handle(new KnobEvent(KnobEventKind.Record, Text: text));
        var saved = File.Exists(knob.RecordFile) ? File.ReadAllText(knob.RecordFile) : "";
        Check(began && screen != null && screen[^1] == "REGISTRO: gira" && !knob.IsRecording && saved.Contains("17500 S+", StringComparison.Ordinal) &&
              saved.Contains("scatti 2", StringComparison.Ordinal) && saved.Contains("completa: sì", StringComparison.Ordinal),
            "registrazione: salva i segnali della manopola e ciò che ha fatto il programma");

        // Lingua dei testi disegnati dalla manopola: segue quella del programma, solo dal firmware 1.5.0.
        int LanguageLines(string code) { lock (current.Sent) return current.Sent.Count(l => l == code); }
        knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.4.0"));
        var oldFirmware = LanguageLines("K1 LANG IT") + LanguageLines("K1 LANG EN");
        knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.5.0"));
        var italian = LanguageLines("K1 LANG IT");
        L.Use(L.English);
        knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.5.0"));
        L.Use(L.Italian);
        Check(oldFirmware == 0 && italian == 1 && LanguageLines("K1 LANG EN") == 1 &&
              KnobProtocol.Language("it") == "K1 LANG IT" && KnobProtocol.Language("en") == "K1 LANG EN" &&
              FirmwarePackage.Embedded.Version == "1.6.0",
            "la manopola riceve la lingua del programma (IT o EN) a ogni collegamento, dal firmware 1.5.0; il pacchetto incluso è la 1.6.0");

        // Secondo modello (CrowPanel 1,46"): lo dichiara la manopola stessa e il firmware proposto è quello giusto.
        var package128 = FirmwarePackage.For(KnobModels.CrowPanel128);
        var package146 = FirmwarePackage.For(KnobModels.CrowPanel146);
        var startedWith128 = knob.Model.Id == "128" && settings.Model == "128" && ReferenceEquals(knob.Package(), package128);
        knob.Handle(new KnobEvent(KnobEventKind.Board, Text: "146"));
        var switched = knob.Model.Id == "146" && settings.Model == "146" && ReferenceEquals(knob.Package(), package146) && knob.ModelText.Contains("1.46", StringComparison.Ordinal);
        knob.Handle(new KnobEvent(KnobEventKind.Board, Text: "128"));
        var back = knob.Model.Id == "128" && ReferenceEquals(knob.Package(), package128);
        knob.Model = KnobModels.CrowPanel146;
        var chosen = settings.Model == "146" && knob.BundledVersion == "1.6.0";
        knob.Model = KnobModels.CrowPanel128;
        Check(startedWith128 && switched && back && chosen && package128.Version == package146.Version && package128.Parts.Count == 4 && package146.Parts.Count == 4 &&
              !package128.Parts[3].Data.AsSpan().SequenceEqual(package146.Parts[3].Data) &&
              KnobProtocol.Parse("K1 BOARD 146") is { Kind: KnobEventKind.Board, Text: "146" } &&
              KnobProtocol.Parse("K1 BOARD 128") is { Text: "128" } && KnobProtocol.Parse("K1 BOARD 999") == null && KnobProtocol.Parse("K1 BOARD") == null &&
              KnobModels.Find("146") == KnobModels.CrowPanel146 && KnobModels.Find("x") == null && new KnobSettings().Model == "128",
            "due modelli di manopola (1,28\" e 1,46\"): ognuno ha il suo firmware incluso e la manopola dichiara il proprio modello");
        File.Delete(knob.RecordFile);
        knob.StartRecording();
        knob.Handle(new KnobEvent(KnobEventKind.Record, Text: "0 10"));
        now += KnobViewModel.RecordTimeoutMs + 1000;
        knob.Handle(new KnobEvent(KnobEventKind.Beat));
        knob.Tick();
        Check(!knob.IsRecording && knob.RecordText.Contains("incompleta", StringComparison.Ordinal) && File.Exists(knob.RecordFile),
            "registrazione: se non arriva la fine salva ciò che c'è");
        now += 2000;

        on = await Key();
        knob.Enabled = false;
        Check(on && !a.IsTransmitting && links[^1].Disposed, "disattivando la manopola torna in ricezione");
    }

    private static async Task TestKnobWithRadios(Dispatcher dispatcher)
    {
        Report.AppendLine("Manopola CrowPanel con le radio simulate");
        var settings = new AppSettings { Devices = new() };
        var icom = DeviceCatalog.Create(DeviceKind.Ic7300Mk2, settings.Devices);
        settings.Devices.Add(icom);
        var yaesuDevice = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        yaesuDevice.Yaesu!.Link = LinkKind.Demo;
        yaesuDevice.Yaesu.AutoConnect = true;
        settings.Devices.Add(yaesuDevice);
        settings.Knob.Enabled = true;
        using var main = new MainViewModel(settings, dispatcher);
        var radio = (RadioViewModel)main.Devices[0];
        var yaesu = (YaesuViewModel)main.Devices[1];
        yaesu.AudioEnabled = false;
        var link = new FakeKnob();
        long now = 500_000;
        main.Knob.Clock = () => now;
        main.Knob.FindPorts = () => new[] { "COM99" };
        main.Knob.OpenTransport = _ => link;
        main.SelectedTab = 0;
        main.ConnectAtStartup();
        await Until(() => radio.IsOnline && yaesu.IsOnline, 8000);
        now += 3000;
        main.Knob.Tick();
        main.Knob.Handle(new KnobEvent(KnobEventKind.Hello, Version: "1.0.0"));
        now += 1000;
        main.Knob.Tick();
        // Passo «Auto»: 100 Hz in fonia, 10 Hz negli altri modi (compresi i modi dati, come USB-D).
        var auto = radio.IsVoiceMode ? 100 : 10;
        var start = radio.Frequency;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Turn, 3, 500));
        var shown = link.LastShow();
        Check(radio.IsOnline && radio.Frequency == start + 3 * auto && shown != null && shown[4] == radio.Frequency.ToString() &&
              shown[6] == $"Auto {auto} Hz",
            $"Icom: la manopola sintonizza con il passo del programma ({radio.ModeBadge}: {auto} Hz) e mostra la frequenza");
        main.Knob.Handle(new KnobEvent(KnobEventKind.Tap, 1));
        Check(radio.TuneStep == 1, "Icom: il tocco a destra passa da Auto al passo successivo");
        radio.TuneStep = RadioViewModel.AutoStep;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Press));
        var sent = await Until(() => radio.IsTransmitting, 2000);
        await Task.Delay(1200);
        now += 100;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Beat));
        main.Knob.Tick();
        var onAir = radio.IsTransmitting && link.LastShow() is { } tx && tx[1] == "1";
        now += 1000;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Press));
        await Task.Delay(900);
        Check(sent && onAir && !radio.IsTransmitting, "Icom: PTT dalla manopola e ritorno in ricezione");

        now += 1000;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Press));
        var wasOn = radio.IsTransmitting;
        main.SelectedTab = 1;
        Check(wasOn && !radio.IsTransmitting && ReferenceEquals(main.Knob.Radio, yaesu), "cambiando scheda l'Icom torna in ricezione e la manopola passa alla FT-991A");
        await Task.Delay(300);
        var from = yaesu.Frequency;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Turn, 2, 500));
        await Task.Delay(1700);
        Check(yaesu.Frequency == from + 200 && link.LastShow() is { } view && view[3] == yaesu.Name, "FT-991A: sintonia");
        now += 1500;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Tap, 1));
        Check(yaesu.TuneStep == 500, "FT-991A: il tocco cambia il passo");
        now += 1000;
        main.Knob.Handle(new KnobEvent(KnobEventKind.Press));
        await Task.Delay(900);
        var yaesuOn = yaesu.IsPttOn && yaesu.IsTransmitting;
        main.Knob.Tick();
        main.StopAll();
        await Task.Delay(900);
        main.Knob.Tick();
        Check(yaesuOn && !yaesu.IsTransmitting && !main.Knob.KeyedByKnob, "FT-991A: PTT dalla manopola, STOP TX lo ferma");
    }

    /// <summary>Un ESP32-S3 finto: capisce il protocollo del bootloader e ha 16 MB di memoria.</summary>
    private sealed class SimulatedEsp32 : IEspPort
    {
        public byte[] Flash = new byte[EspLoader.FlashSize];
        public bool Downloading;
        public int ChipId = 9, Writes, Restarts;
        public bool SecureBoot, CorruptNextWrite, CorruptNextRead;
        private readonly Queue<byte> _output = new();
        private readonly List<byte> _input = new();
        private bool _dtr, _rts, _bootRequested;
        private int _writeAt, _writeLeft;

        public SimulatedEsp32() => Array.Fill(Flash, (byte)0xFF);

        public void SetDtr(bool on) { _dtr = on; Lines(); }
        public void SetRts(bool on) { _rts = on; Lines(); }

        private bool _inReset;

        private void Lines()
        {
            if (_dtr && !_rts) _bootRequested = true;
            var reset = _rts && !_dtr;
            if (reset && !_inReset)
            {
                Downloading = _bootRequested;
                _bootRequested = false;
                _output.Clear();
            }
            _inReset = reset;
        }

        public int ReadByte(int timeoutMs) => _output.Count > 0 ? _output.Dequeue() : -1;
        public void DiscardInput() => _output.Clear();
        public void Reopen() { }
        public void Dispose() { }

        public void Write(byte[] data)
        {
            foreach (var value in data)
            {
                if (value != 0xC0) { _input.Add(value); continue; }
                if (_input.Count > 0)
                {
                    var frame = new List<byte>();
                    for (var i = 0; i < _input.Count; i++)
                        frame.Add(_input[i] == 0xDB ? (_input[++i] == 0xDC ? (byte)0xC0 : (byte)0xDB) : _input[i]);
                    _input.Clear();
                    if (Downloading) Handle(frame.ToArray());
                }
            }
        }

        private void Answer(byte command, byte[] payload, uint value = 0, byte error = 0)
        {
            var reply = new byte[8 + payload.Length + 2];
            reply[0] = 1;
            reply[1] = command;
            BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(2), (ushort)(payload.Length + 2));
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4), value);
            payload.CopyTo(reply, 8);
            if (error != 0) (reply[8 + payload.Length], reply[9 + payload.Length]) = (1, error);
            foreach (var b in EspLoader.SlipEncode(reply)) _output.Enqueue(b);
        }

        private void Handle(byte[] packet)
        {
            var command = packet[1];
            var data = packet.AsSpan(8).ToArray();
            uint Word(int index) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index * 4));
            switch (command)
            {
                case 0x08: Answer(command, Array.Empty<byte>()); break;
                case 0x14:
                    var security = new byte[20];
                    security[0] = (byte)(SecureBoot ? 1 : 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(security.AsSpan(12), (uint)ChipId);
                    Answer(command, security);
                    break;
                case 0x0A: Answer(command, Array.Empty<byte>(), Word(0) == 0x60007044 ? 0x11223344u : 0x5566u); break;
                case 0x09:
                    Answer(command, Array.Empty<byte>());
                    // Come il chip vero: dal bootloader si esce solo con il riavvio completo.
                    if (Word(0) == EspLoader.WatchdogConfig0 && Word(1) == EspLoader.WatchdogRestartChip)
                    {
                        Downloading = false;
                        Restarts++;
                    }
                    break;
                case 0x0B or 0x0D: Answer(command, Array.Empty<byte>()); break;
                case 0x13:
                    Answer(command, Encoding.ASCII.GetBytes(Convert.ToHexString(MD5.HashData(Flash.AsSpan((int)Word(0), (int)Word(1)))).ToLowerInvariant()));
                    break;
                case 0x0E:
                    var block = new byte[EspLoader.ReadBlock];
                    Flash.AsSpan((int)Word(0), (int)Word(1)).CopyTo(block);
                    if (CorruptNextRead) { block[3] ^= 1; CorruptNextRead = false; }
                    Answer(command, block);
                    break;
                case 0x02:
                    Writes++;
                    _writeAt = (int)Word(3);
                    _writeLeft = (int)Word(1);
                    Array.Fill(Flash, (byte)0xFF, _writeAt, (int)Word(0));
                    Answer(command, Array.Empty<byte>());
                    break;
                case 0x03:
                    var chunk = data.AsSpan(16, (int)Word(0));
                    var sequence = (int)Word(1);
                    var checksum = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(4));
                    if (sequence >= _writeLeft || checksum != EspLoader.Checksum(chunk))
                    {
                        Answer(command, Array.Empty<byte>(), 0, 0x07);
                        break;
                    }
                    chunk.CopyTo(Flash.AsSpan(_writeAt + sequence * EspLoader.WriteBlock));
                    if (CorruptNextWrite) { Flash[_writeAt + sequence * EspLoader.WriteBlock] ^= 0x10; CorruptNextWrite = false; }
                    Answer(command, Array.Empty<byte>());
                    break;
                default: Answer(command, Array.Empty<byte>(), 0, 0x05); break;
            }
        }
    }

    private static void TestKnobFlashing()
    {
        Report.AppendLine("Manopola CrowPanel: caricamento del firmware (ESP32-S3 simulato)");
        var package = FirmwarePackage.Embedded;
        Check(Version.TryParse(package.Version, out _) && package.Parts.Select(p => p.Address).SequenceEqual(new[] { 0, 0x8000, 0xE000, 0x10000 }) &&
              package.Parts[^1].Data.Length > 100_000, $"firmware {package.Version} incluso nel programma, con le impronte giuste");
        var tampered = false;
        try
        {
            FirmwarePackage.Load(name =>
            {
                if (name == "descrizione.json")
                    return Encoding.UTF8.GetBytes("{\"versione\":\"1.0.0\",\"chip\":\"ESP32-S3\",\"flashByte\":16777216,\"parti\":[{\"file\":\"x\",\"indirizzo\":0,\"byte\":3,\"sha256\":\"00\"}]}");
                return new byte[] { 1, 2, 3 };
            });
        }
        catch (EspException) { tampered = true; }
        Check(tampered, "un firmware danneggiato si rifiuta");

        // Un firmware «di fabbrica» finto: qualche zona piena in 16 MB.
        var chip = new SimulatedEsp32();
        var random = new Random(7);
        random.NextBytes(chip.Flash.AsSpan(0, 40_000));
        random.NextBytes(chip.Flash.AsSpan(0x10000, 90_000));
        random.NextBytes(chip.Flash.AsSpan(0x310000, 5000));
        random.NextBytes(chip.Flash.AsSpan(0xFF0000, 100));
        var factory = (byte[])chip.Flash.Clone();
        var folder = Path.Combine(Store.FolderOverride!, "crowpanel-prova");
        var flasher = new KnobFlasher(() => chip, folder) { PauseMs = 0 };
        var progress = new Collector();

        string? Fails(Action action)
        {
            try { action(); return null; }
            catch (EspException ex) { return ex.Message; }
        }

        chip.ChipId = 5;
        var wrong = Fails(() => flasher.Install(package, false, progress));
        chip.ChipId = 9;
        chip.SecureBoot = true;
        var secure = Fails(() => flasher.Install(package, false, progress));
        chip.SecureBoot = false;
        Check(wrong?.Contains("ESP32-S3", StringComparison.Ordinal) == true && secure != null && chip.Writes == 0 && !flasher.HasAnyBackup(),
            "altro chip o protezioni attive: non si scrive nulla");

        chip.CorruptNextRead = true;
        var badCopy = Fails(() => flasher.Install(package, false, progress));
        Check(badCopy != null && chip.Writes == 0 && !flasher.HasAnyBackup() && chip.Flash.AsSpan().SequenceEqual(factory),
            "se la copia non corrisponde, non si salva e non si scrive");

        flasher.Install(package, false, progress);
        var backups = Directory.GetFiles(folder, "firmware-originale-*.bin");
        Check(backups.Length == 1 && File.ReadAllBytes(backups[0]).AsSpan().SequenceEqual(factory) && File.Exists(backups[0] + ".sha256"),
            "prima installazione: copia completa e identica del firmware di prima");
        Check(package.Parts.All(p => chip.Flash.AsSpan(p.Address, p.Data.Length).SequenceEqual(p.Data)) && !chip.Downloading &&
              chip.Restarts > 0 && progress.Last >= 0.99, "firmware scritto, controllato e riavviato");

        var stamp = File.GetLastWriteTimeUtc(backups[0]);
        flasher.Install(package, false, progress);
        Check(Directory.GetFiles(folder, "firmware-originale-*.bin").Length == 1 && File.GetLastWriteTimeUtc(backups[0]) == stamp &&
              File.ReadAllBytes(backups[0]).AsSpan().SequenceEqual(factory), "la copia di fabbrica non si sovrascrive mai");

        chip.CorruptNextWrite = true;
        var badWrite = Fails(() => flasher.Install(package, true, progress));
        Check(badWrite?.Contains("non torna", StringComparison.Ordinal) == true, "una scrittura sbagliata viene scoperta");

        flasher.Restore(progress);
        Check(chip.Flash.AsSpan().SequenceEqual(factory) && !chip.Downloading, "ripristino: memoria identica a prima");

        File.WriteAllBytes(backups[0], new byte[100]);
        var writes = chip.Writes;
        Check(Fails(() => flasher.Restore(progress)) != null && chip.Writes == writes, "una copia danneggiata non si ripristina");
    }

    private sealed class Collector : IProgress<FlashProgress>
    {
        public double Last;
        public void Report(FlashProgress value) => Last = value.Fraction;
    }
}
