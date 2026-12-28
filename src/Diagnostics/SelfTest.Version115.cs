using System.IO;
using System.Windows.Threading;
using DualRigControl.Audio;
using DualRigControl.Remote;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Geo;
using DualRigControl.Knob;
using DualRigControl.Localization;
using DualRigControl.Sim;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della versione 1.15: S-meter in punti S, puntamento con il locatore, auto-muto, versione della stazione, modello della manopola.</summary>
public static partial class SelfTest
{
    /// <summary>Alla chiusura, solo se scelto: l'antenna si ritira e il rotore va al parcheggio, e si aspetta che finiscano.</summary>
    private static async Task TestExitActions(Dispatcher dispatcher)
    {
        Report.AppendLine("Alla chiusura: ritira l'antenna e parcheggia il rotore");
        var settings = new AppSettings { Devices = new() };
        var antennaDevice = DeviceCatalog.Create(DeviceKind.Ultrabeam, settings.Devices);
        antennaDevice.Antenna!.Port = AntennaViewModel.Simulator;
        settings.Devices.Add(antennaDevice);
        var rotorDevice = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        rotorDevice.Rotor!.Link = LinkKind.Demo;
        settings.Devices.Add(rotorDevice);
        Check(!new AntennaSettings().RetractOnExit && !new RotorSettings().ParkOnExit, "di base alla chiusura non si muove nulla");

        using var main = new MainViewModel(settings, dispatcher);
        var antenna = (AntennaViewModel)main.Devices[0];
        var rotor = (RotatorViewModel)main.Devices[1];
        antenna.Connect();
        await rotor.ConnectAsync();
        await Until(() => antenna.IsLinked && rotor.RotatorReady, 6000);
        await Until(() => antenna.Status is { Retracted: false, Moving: false }, 6000);
        Check(!main.HasExitActions, "con le opzioni spente non c'è nulla da fare alla chiusura");

        rotor.ParkOnExit = true;
        Check(!main.HasExitActions && !rotor.ParkForExit(), "senza la posizione di parcheggio il rotore non viene mosso");
        antenna.RetractOnExit = true;
        Check(main.HasExitActions, "con «Ritira alla chiusura» acceso e l'antenna collegata la chiusura ha qualcosa da fare");
        settings.Devices[1].Rotor!.ParkDegrees = 100;
        Check(main.HasExitActions, "con le opzioni accese e il parcheggio impostato la chiusura ha qualcosa da fare");

        var texts = new List<string>();
        var finished = await main.RunExitActionsAsync(texts.Add, CancellationToken.None);
        Check(finished && antenna.Status is { Retracted: true } && !antenna.IsBusy && rotor.IsParked,
            $"alla chiusura l'antenna è ritirata e il rotore è a 100° (finito {finished}, antenna ritirata {antenna.Status?.Retracted}, occupata {antenna.IsBusy}, rotore {rotor.AzimuthText}, parcheggiato {rotor.IsParked}, {texts.LastOrDefault()})");

        // «Chiudi subito» smette di aspettare.
        antenna.Disconnect();
        antenna.Connect();
        await Until(() => antenna.IsLinked, 6000);
        rotor.GoTo(10);
        await Until(() => rotor.AzimuthText == "10°", 8000);
        using var cancel = new CancellationTokenSource(1800);
        var started = Environment.TickCount64;
        var early = await main.RunExitActionsAsync(_ => { }, cancel.Token);
        Check(Environment.TickCount64 - started < 6000, "«Chiudi subito» non aspetta la fine del movimento" + (early ? " (era già finito)" : ""));
        rotor.StopRotor();
        main.StopAll();
    }

    /// <summary>Alla chiusura, solo se scelto: le radio si spengono.</summary>
    private static async Task TestPowerOffOnExit(Dispatcher dispatcher)
    {
        Report.AppendLine("Alla chiusura: spegne le radio");
        var settings = new AppSettings { Devices = new() };
        settings.Devices.Add(DeviceCatalog.Create(DeviceKind.Ic7300Mk2, settings.Devices));
        var yaesuDevice = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        yaesuDevice.Yaesu!.Link = LinkKind.Demo;
        yaesuDevice.Yaesu.AutoConnect = true;
        settings.Devices.Add(yaesuDevice);
        Check(!new RadioSettings().PowerOffOnExit && !new YaesuSettings().PowerOffOnExit, "di base le radio restano accese alla chiusura");
        using var main = new MainViewModel(settings, dispatcher);
        var icom = (RadioViewModel)main.Devices[0];
        var yaesu = (YaesuViewModel)main.Devices[1];
        icom.AudioEnabled = false;
        yaesu.AudioEnabled = false;
        main.ConnectAtStartup();
        await Until(() => icom.IsOnline && yaesu.IsOnline, 8000);
        Check(!main.HasExitActions, "con l'opzione spenta alla chiusura non c'è nulla da fare");

        icom.PowerOffOnExit = true;
        yaesu.PowerOffOnExit = true;
        Check(main.HasExitActions && settings.Devices[0].Radio!.PowerOffOnExit && settings.Devices[1].Yaesu!.PowerOffOnExit,
            "«Spegni a chiusura» acceso: la chiusura ha qualcosa da fare, e la scelta si salva");
        var texts = new List<string>();
        var finished = await main.RunExitActionsAsync(texts.Add, CancellationToken.None);
        // La radio simulata, spenta, smette di rispondere.
        var icomOff = await Until(() => !icom.IsOnline, 8000);
        Check(finished && !yaesu.IsOnline && icomOff &&
              texts.Count(t => t.StartsWith("Spegnimento della radio", StringComparison.Ordinal)) == 2,
            $"alla chiusura le due radio ricevono il comando di spegnimento, senza chiedere (finito {finished}, FT-991A acceso {yaesu.IsOnline}, stato «{icom.Status}», {string.Join(" / ", texts.Distinct())})");
    }

    /// <summary>«Auto» dell'antenna: la centralina si collega da sola all'avvio solo se il pulsante è acceso.</summary>
    private static async Task TestAntennaAutoConnect(Dispatcher dispatcher)
    {
        Report.AppendLine("Antenna: collegamento automatico all'avvio («Auto»)");
        Check(new AntennaSettings().AutoConnect, "di base la centralina si collega da sola, come prima");
        foreach (var auto in new[] { false, true })
        {
            var settings = new AppSettings { Devices = new() };
            var device = DeviceCatalog.Create(DeviceKind.Ultrabeam, settings.Devices);
            device.Antenna!.Port = AntennaViewModel.Simulator;
            device.Antenna.AutoConnect = auto;
            settings.Devices.Add(device);
            using var main = new MainViewModel(settings, dispatcher);
            var antenna = (AntennaViewModel)main.Devices[0];
            Check(antenna.AutoConnect == auto, $"il pulsante «Auto» mostra la scelta salvata ({auto})");
            main.ConnectAtStartup();
            var linked = await Until(() => antenna.IsLinked, auto ? 6000 : 1500);
            Check(linked == auto, auto ? "con «Auto» acceso la centralina si collega all'avvio" : "con «Auto» spento non si collega da sola");
            antenna.Disconnect();
        }
    }

    /// <summary>Rotori associati alle radio: nella scheda della radio compare il widget di puntamento.</summary>
    private static async Task TestRotorAssociations(Dispatcher dispatcher)
    {
        Report.AppendLine("Rotori associati alle radio");
        var settings = new AppSettings { Devices = new() };
        settings.Devices.Add(DeviceCatalog.Create(DeviceKind.Ic7300Mk2, settings.Devices));
        settings.Devices.Add(DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices));
        var rotorA = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        rotorA.Rotor!.Link = LinkKind.Demo;
        settings.Devices.Add(rotorA);
        var rotorB = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        rotorB.Name = "Rotore 2";
        rotorB.Rotor!.Link = LinkKind.Demo;
        settings.Devices.Add(rotorB);
        using var main = new MainViewModel(settings, dispatcher);
        var icom = (RadioViewModel)main.Devices[0];
        var yaesu = (YaesuViewModel)main.Devices[1];
        var first = (RotatorViewModel)main.Devices[2];
        var second = (RotatorViewModel)main.Devices[3];
        icom.AudioEnabled = false;
        yaesu.AudioEnabled = false;

        Check(first.RadioLinks.Count == 2 && second.RadioLinks.Count == 2 && !icom.Rotors.HasAny && !yaesu.Rotors.HasAny &&
              first.RadioLinks.All(l => !l.IsLinked) && new RotorSettings().RadioIds.Count == 0,
            "di base nessuna radio è associata e nessun widget compare");

        first.RadioLinks[0].IsLinked = true;
        second.RadioLinks[0].IsLinked = true;
        first.RadioLinks[1].IsLinked = true;
        Check(icom.Rotors.HasAny && icom.Rotors.Items.SequenceEqual(new[] { first, second }) && yaesu.Rotors.Items.SequenceEqual(new[] { first }) &&
              rotorA.Rotor.RadioIds.Count == 2 && rotorB.Rotor.RadioIds.Count == 1,
            "un rotore per più radio e una radio con più rotori: ognuna mostra i suoi");

        first.RadioLinks[0].IsLinked = false;
        Check(icom.Rotors.Items.SequenceEqual(new[] { second }) && !rotorA.Rotor.RadioIds.Contains(settings.Devices[0].Id),
            "togliendo la spunta il widget sparisce da quella radio");

        await first.ConnectAsync();
        await Until(() => first.RotatorReady, 6000);
        first.GoTo(60);
        await Until(() => first.AzimuthText == "60°", 10000);
        first.Nudge(10);
        await Until(() => first.AzimuthText == "70°", 10000);
        var up = first.AzimuthText == "70°";
        // Oltre lo zero: dal 70° meno 80° è 350° (basta vedere dove il rotore è diretto, senza aspettare che arrivi).
        first.Nudge(-80);
        await Until(() => first.RotatorTarget == 350, 5000);
        Check(up && first.RotatorTarget == 350, $"il widget sposta il puntamento di qualche grado, anche oltre lo zero ({first.RotatorTarget})");
        // Dal widget si punta anche con il locatore: da Roma a Vienna (circa 20°) e, con «Lungo», dalla parte opposta.
        first.PositionText = "JN61fv";
        first.LocatorTargetText = "48.2, 16.4";
        first.GoToLocatorCommand.Execute(null);
        await Until(() => first.RotatorTarget is > 5 and < 40, 5000);
        var shortTarget = first.RotatorTarget;
        first.LongPath = true;
        first.GoToLocatorCommand.Execute(null);
        await Until(() => first.RotatorTarget is > 185 and < 220, 5000);
        Check(shortTarget is > 5 and < 40 && first.RotatorTarget is > 185 and < 220 && Math.Abs((shortTarget + 180) % 360 - first.RotatorTarget) <= 1,
            $"il widget punta anche con il locatore, breve ({shortTarget}°) e lungo ({first.RotatorTarget}°)");
        first.LongPath = false;
        first.StopRotor();
        main.StopAll();

        // Togliendo una radio, l'associazione sparisce; rinominandola, il nome si aggiorna.
        var yaesuId = settings.Devices[1].Id;
        main.Rename(yaesu, "Radio nuova");
        var renamed = first.RadioLinks.Any(l => l.Id == yaesuId && l.Name == "Radio nuova");
        main.Remove(yaesu);
        Check(renamed && rotorA.Rotor.RadioIds.Count == 0 && first.RadioLinks.Count == 1 && !first.RadioLinks.Any(l => l.Id == yaesuId),
            "rinominando una radio il nome si aggiorna; togliendola, l'associazione sparisce");
    }

    /// <summary>FT-991A su questo PC: con «Menu audio auto» il programma imposta l'audio USB nel menu e alla fine lo rimette com'era.</summary>
    private static async Task TestLocalAutoAudio(Dispatcher dispatcher)
    {
        Report.AppendLine("FT-991A su questo PC: menu audio automatico");
        Check(!new YaesuSettings().AutoUsbAudio, "di base il menu della radio non viene toccato");
        foreach (var auto in new[] { false, true })
        {
            var settings = new AppSettings { Devices = new() };
            var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
            device.Yaesu!.Link = LinkKind.Demo;
            device.Yaesu.AutoUsbAudio = auto;
            var radio = new SimulatedFt991();
            radio.SetSsbAudio(0, 0, 0);
            using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false, DemoRadio = () => radio };
            await model.ConnectAsync();
            var changed = await Until(() => radio.MenuItem(106) == "1" && radio.MenuItem(109) == "1", auto ? 10000 : 2500);
            var during = (radio.MenuItem(106), radio.MenuItem(109));
            model.Disconnect();
            var back = radio.MenuItem(106) == "0" && radio.MenuItem(109) == "0";
            Check(changed == auto && back, auto
                ? $"con «Menu audio auto» il menu passa all'audio USB ({during.Item1}/{during.Item2}) e scollegandosi torna com'era"
                : "con «Menu audio auto» spento il menu della radio non cambia");
        }
    }

    /// <summary>FT-991A collegata al PC: «ACCORDA» avvia l'accordatore una volta sola, mostra gli strumenti e lascia acceso TUNER.</summary>
    private static async Task TestYaesuTune(Dispatcher dispatcher)
    {
        Report.AppendLine("FT-991A su questo PC: accordatore");
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        device.Yaesu!.Link = LinkKind.Demo;
        var radio = new SimulatedFt991();
        using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false, DemoRadio = () => radio };
        await model.ConnectAsync();
        var online = await Until(() => model.IsOnline, 8000);
        bool Received(string command) { lock (radio.Received) return radio.Received.Contains(command); }
        int IndexOf(string command) { lock (radio.Received) return radio.Received.LastIndexOf(command); }

        model.TuneCommand.Execute(null);
        var started = await Until(() => Received("AC002;"), 4000);
        var order = IndexOf("AC001;") >= 0 && IndexOf("AC001;") < IndexOf("AC002;");
        // Un secondo clic subito dopo non deve fermare l'accordatura.
        model.TuneCommand.Execute(null);
        var meters = await Until(() => model.IsTransmitting && model.Swr > 0 && model.Alc > 0 && model.Controls.Tuner.IsOn, 3000);
        var once = radio.Tuning;
        lock (radio.Received) once &= radio.Received.Count(c => c == "AC002;") == 1;
        var finished = await Until(() => !radio.Tuning && !model.IsTransmitting && model.Swr == 0 && model.Controls.Tuner.IsOn, 6000);
        Check(online && started && order && model.Status.Contains("Accordatura avviata", StringComparison.Ordinal),
            "«ACCORDA»: inserisce l'accordatore (AC001) e lo avvia (AC002)");
        Check(once, "un doppio clic non ferma l'accordatura appena avviata");
        Check(meters && finished && model.IsOnline,
            "mentre accorda si vedono ROS e ALC, alla fine TUNER resta acceso e le letture riprendono");

        radio.DropsTuner = true;
        await Task.Delay(1100);
        model.TuneCommand.Execute(null);
        var restored = await Until(() => model.Status.Contains("reinserito", StringComparison.Ordinal) &&
                                         radio.Value("AC") == "001" && model.Controls.Tuner.IsOn, 8000);
        Check(restored, "se la radio lascia spento l'accordatore viene reinserito, e la scheda lo dice");
        Check(File.Exists(RadioController.TuneLogPath) || Store.ReadOnly,
            "le risposte della radio all'accordatura restano scritte in un file");

        radio.DropsTuner = false;
        radio.RefuseTune = true;
        await Task.Delay(1100);
        model.TuneCommand.Execute(null);
        var told = await Until(() => model.Status.Contains("rifiutato", StringComparison.Ordinal), 4000);
        Check(told, "se la radio rifiuta l'accordatura («?») la scheda lo dice");
        model.Disconnect();
        model.TuneCommand.Execute(null);
        Check(model.Status.Contains("Non posso accordare", StringComparison.Ordinal), "da scollegata «ACCORDA» dice perché non fa nulla");
    }

    /// <summary>Radio Icom con il cavo USB: altoparlanti e microfono del PC si usano anche con la porta COM.</summary>
    private static void TestUsbRadioAudio(Dispatcher dispatcher)
    {
        Report.AppendLine("Radio Icom con il cavo USB: audio del PC");
        var app = new AppSettings { Devices = new() };
        RadioViewModel Make(string port) => new(RadioProfile.Ic9700(),new RadioSettings { Port = port }, app, dispatcher) { AudioEnabled = false };
        using var demo = Make("");
        using var cable = Make("COM9");
        using var lan = Make(RadioViewModel.LanPort);
        using var remote = Make(RadioViewModel.RemotePort);
        Check(!demo.HasPcmAudio && !demo.IsComSelected && cable.HasPcmAudio && cable.IsComSelected && !cable.HasNetworkAudio &&
              lan.HasPcmAudio && !lan.IsComSelected && remote.HasPcmAudio && !remote.IsComSelected,
            "l'audio del PC si usa con il cavo USB, la rete e la stazione remota, non nel simulatore");
        cable.FromRadioLevel = 500;
        cable.ToRadioLevel = -5;
        var radioSettings = new RadioSettings();
        Check(cable.FromRadioLevel == 200 && cable.ToRadioLevel == 0 && radioSettings.FromRadioLevel == 100 && radioSettings.ToRadioLevel == 50 &&
              radioSettings.UsbAudioInput == "" && radioSettings.UsbAudioOutput == "" && !cable.IsUsbAudioOpen,
            "livelli dell'audio USB limitati e di base 100 e 50; senza prove di apparati veri l'audio non si apre da solo");
        var none = UsbRadioAudio.Start(null, new AudioDevice("x", 0), 100, 50, out var problem);
        var noOutput = UsbRadioAudio.Start(new AudioDevice("x", 0), null, 100, 50, out var problem2);
        Check(none == null && noOutput == null && problem.Contains("due schede", StringComparison.Ordinal) && problem2.Length > 0,
            "senza le due schede audio USB della radio l'audio non parte e lo dice");
    }

    /// <summary>Radio Icom con il cavo USB: controllo e impostazione del menu audio, con il ripristino alla fine.</summary>
    private static async Task TestIcomAudioMenu(Dispatcher dispatcher)
    {
        Report.AppendLine("Icom: menu audio USB via CI-V");
        Check(IcomAudioMenu.For(RadioProfile.Ic7300Original()) != null && IcomAudioMenu.For(RadioProfile.Ic7300()) != null &&
              IcomAudioMenu.For(RadioProfile.Ic9700()) != null && !new RadioSettings().AutoMenuAudio,
            "il menu si controlla solo sui modelli con i codici dal manuale (IC-7300, IC-7300MK2 e IC-9700) e di base non si tocca");

        // I codici dai manuali CI-V: IC-7300MK2 e IC-9700.
        var mk2Items = IcomAudioMenu.For(RadioProfile.Ic7300())!.Items;
        var nineItems = IcomAudioMenu.For(RadioProfile.Ic9700())!.Items;
        Check(Same(mk2Items[0].Code, 0x1A, 0x05, 0x00, 0x84) && mk2Items[0].Wanted == 1 && Same(mk2Items[1].Code, 0x1A, 0x05, 0x00, 0x85) &&
              Same(mk2Items[2].Code, 0x1A, 0x05, 0x00, 0x69) && Same(IcomAudioMenu.For(RadioProfile.Ic7300())!.LevelCode!, 0x1A, 0x05, 0x00, 0x70) &&
              Same(nineItems[0].Code, 0x1A, 0x05, 0x01, 0x15) && nineItems[0].Wanted == 3 && Same(nineItems[1].Code, 0x1A, 0x05, 0x01, 0x16) &&
              Same(nineItems[2].Code, 0x1A, 0x05, 0x01, 0x05) && Same(IcomAudioMenu.For(RadioProfile.Ic9700())!.LevelCode!, 0x1A, 0x05, 0x01, 0x06),
            "codici del menu: MK2 00 84/00 85 (USB = 1), 00 69, 00 70; IC-9700 01 15/01 16 (USB = 3), 01 05, 01 06");

        // I codici dal manuale dell'IC-7300 (prima versione): 00 66 e 00 67 (USB = 3), 00 59, 00 60.
        var oldMenu = IcomAudioMenu.For(RadioProfile.Ic7300Original())!;
        Check(Same(oldMenu.Items[0].Code, 0x1A, 0x05, 0x00, 0x66) && oldMenu.Items[0].Wanted == 3 && Same(oldMenu.Items[1].Code, 0x1A, 0x05, 0x00, 0x67) &&
              Same(oldMenu.Items[2].Code, 0x1A, 0x05, 0x00, 0x59) && Same(oldMenu.LevelCode!, 0x1A, 0x05, 0x00, 0x60),
            "codici del menu IC-7300 (prima versione): 00 66/00 67 (USB = 3), 00 59, 00 60");

        foreach (var profile in new[] { RadioProfile.Ic7300(), RadioProfile.Ic7300Original(), RadioProfile.Ic9700() })
        {
            var menu = IcomAudioMenu.For(profile)!;
            var wanted = menu.Items[0].Wanted;
            var first = menu.Items[0].Code;
            var second = menu.Items[1].Code;
            var select = menu.Items[2].Code;

            // Controllo e basta: la radio non cambia e la persona viene avvisata.
            using (var sim = new SimulatedRadio(profile))
            using (var client = new CivClient(sim, profile.DefaultAddress))
            {
                client.Start();
                var result = await menu.CheckAsync(client, false, () => false, () => true);
                var summary = IcomAudioMenu.Summary(result, false);
                Check(result.Answered && result.Wrong.Count == 2 && result.Changed.Count == 0 && !menu.HasSaved &&
                      sim.MenuValue(first)![0] == 0 && sim.MenuValue(second)![0] == 0 &&
                      summary.Contains("DATA OFF MOD = MIC", StringComparison.Ordinal) && summary.Contains("Menu audio auto", StringComparison.Ordinal),
                    $"{profile.Name}: con «Menu audio auto» spento il programma legge, avvisa ({result.Wrong.Count} voci) e non scrive nulla");
            }

            // Impostazione automatica e ripristino.
            using (var sim = new SimulatedRadio(profile))
            using (var client = new CivClient(sim, profile.DefaultAddress))
            {
                client.Start();
                sim.SetMenuValue(select, 1);   // uscita IF invece di AF
                var result = await menu.CheckAsync(client, true, () => false, () => true);
                var set = sim.MenuValue(first)![0] == wanted && sim.MenuValue(second)![0] == wanted && sim.MenuValue(select)![0] == 0;
                Check(result.Answered && result.Changed.Count == 3 && result.Wrong.Count == 0 && result.Failed.Count == 0 && menu.Saved.Count == 3 && set &&
                      IcomAudioMenu.Summary(result, true).Contains("tornerà com'era", StringComparison.Ordinal),
                    $"{profile.Name}: con «Menu audio auto» imposta ingresso USB e uscita AF e ricorda i valori di prima");

                // Una seconda lettura non cambia né dimentica nulla.
                var again = await menu.CheckAsync(client, true, () => false, () => true);
                Check(again.AllGood && menu.Saved.Count == 3, $"{profile.Name}: a voci già giuste non scrive e conserva i valori originali");

                var count = menu.Restore(client);
                client.Flush(2000);
                Check(count == 3 && !menu.HasSaved && sim.MenuValue(first)![0] == 0 && sim.MenuValue(second)![0] == 0 && sim.MenuValue(select)![0] == 1,
                    $"{profile.Name}: alla fine le tre voci tornano com'erano (MIC, MIC, IF)");
            }

            // Durante la trasmissione non si scrive.
            using (var sim = new SimulatedRadio(profile))
            using (var client = new CivClient(sim, profile.DefaultAddress))
            {
                client.Start();
                menu.WaitWhileTransmittingMs = 200;
                var result = await menu.CheckAsync(client, true, () => true, () => true);
                Check(result.Changed.Count == 0 && !menu.HasSaved && sim.MenuValue(first)![0] == 0 && result.Wrong.Count == 2,
                    $"{profile.Name}: mentre la radio trasmette il menu non viene toccato");
                menu.WaitWhileTransmittingMs = 20_000;
            }

            // Livello di uscita a zero: avviso senza scrivere.
            using (var sim = new SimulatedRadio(profile))
            using (var client = new CivClient(sim, profile.DefaultAddress))
            {
                client.Start();
                sim.SetMenuValue(menu.Items[0].Code, wanted);
                sim.SetMenuValue(second, wanted);
                sim.SetMenuValue(menu.LevelCode!, 0x00, 0x00);
                var result = await menu.CheckAsync(client, false, () => false, () => true);
                Check(result.LevelZero && result.Wrong.Count == 0 && IcomAudioMenu.Summary(result, false).Contains("zero", StringComparison.Ordinal),
                    $"{profile.Name}: con il livello di uscita USB a zero avvisa di alzarlo");
            }
        }

        // La radio non conosce le voci (indirizzo giusto, codici di un altro modello): niente scritto, lo dice.
        var wrongMenu = IcomAudioMenu.For(RadioProfile.Ic9700())!;
        using (var sim = new SimulatedRadio(RadioProfile.Ic7300()))
        using (var client = new CivClient(sim, RadioProfile.Ic7300().DefaultAddress))
        {
            client.Start();
            var result = await wrongMenu.CheckAsync(client, true, () => false, () => true);
            Check(!result.Answered && !wrongMenu.HasSaved && IcomAudioMenu.Summary(result, true).Contains("non letto", StringComparison.Ordinal),
                "se la radio rifiuta le voci il programma non cambia nulla e lo dice");
        }

        // In rete l'ingresso di modulazione deve essere LAN (valore 5 su MK2 e IC-9700, WLAN = 3 sull'IC-705).
        var mk2Lan = IcomAudioMenu.ForNetwork(RadioProfile.Ic7300())!;
        var nineLan = IcomAudioMenu.ForNetwork(RadioProfile.Ic9700())!;
        Check(mk2Lan.Items.Count == 2 && Same(mk2Lan.Items[1].Code, 0x1A, 0x05, 0x00, 0x85) && mk2Lan.Items[1].Wanted == 5 &&
              Same(mk2Lan.LevelCode!, 0x1A, 0x05, 0x00, 0x83) && nineLan.Items[1].Wanted == 5 &&
              IcomAudioMenu.ForNetwork(RadioProfile.Ic7300Original()) == null,
            "in rete: MK2 e IC-9700 vogliono DATA OFF MOD e DATA MOD = LAN; l'IC-7300 prima versione non ha la rete");
        using (var sim = new SimulatedRadio(RadioProfile.Ic7300()))
        using (var client = new CivClient(sim, RadioProfile.Ic7300().DefaultAddress))
        {
            client.Start();
            var data = mk2Lan.Items[1].Code;
            var voice = mk2Lan.Items[0].Code;
            sim.SetMenuValue(voice, 5);
            sim.SetMenuValue(data, 1);   // USB: in rete la radio trasmetterebbe senza potenza
            var read = await mk2Lan.CheckAsync(client, false, () => false, () => true);
            var summary = IcomAudioMenu.Summary(read, false, true);
            var untouched = sim.MenuValue(data)![0] == 1;
            var applied = await mk2Lan.CheckAsync(client, true, () => false, () => true);
            var set = sim.MenuValue(data)![0] == 5;
            mk2Lan.Restore(client);
            client.Flush(2000);
            Check(summary.Contains("per l'audio di rete: MOD Input > DATA MOD = USB", StringComparison.Ordinal) && untouched &&
                  applied.Changed.Count == 1 && set && sim.MenuValue(data)![0] == 1,
                "in rete avvisa se DATA MOD è USB; con «Menu audio auto» lo mette su LAN e poi lo rimette com'era");
            sim.SetMenuValue(voice, 0);
            sim.SetMenuValue(data, 5);
            mk2Lan.VoiceFromPc = false;
            var radioMic = await mk2Lan.CheckAsync(client, true, () => false, () => true);
            Check(radioMic.AllGood && sim.MenuValue(voice)![0] == 0, "con il microfono della radio «DATA OFF MOD» non si tocca");
        }

        // Alla chiusura il microfono della radio torna a funzionare, qualunque cosa ci fosse prima (anche LAN o USB lasciati).
        var micEverywhere = true;
        foreach (var profile in new[] { RadioProfile.Ic7300(), RadioProfile.Ic7300Original(), RadioProfile.Ic9700(), RadioProfile.Ic705(), RadioProfile.Ic7760() })
        {
            foreach (var menu in new[] { IcomAudioMenu.For(profile), IcomAudioMenu.ForNetwork(profile) })
            {
                if (menu == null) continue;
                var voice = menu.Items.First(i => i.Name.EndsWith("DATA OFF MOD", StringComparison.Ordinal));
                var data = menu.Items.First(i => i.Name.Contains("DATA", StringComparison.Ordinal) && !i.Name.EndsWith("DATA OFF MOD", StringComparison.Ordinal));
                using var sim = new SimulatedRadio(profile);
                using var client = new CivClient(sim, profile.DefaultAddress);
                client.Start();
                var leftover = (byte)(menu.IsNetwork ? voice.Wanted : 1);          // LAN (o WLAN) in rete, USB con il cavo
                sim.SetMenuValue(voice.Code, leftover);
                sim.SetMenuValue(data.Code, leftover);
                micEverywhere &= voice.Values[IcomAudioMenu.MicrophoneValue] == "MIC" && menu.RestoreRadioMicrophone(client);
                client.Flush(2000);
                micEverywhere &= sim.MenuValue(voice.Code)![0] == IcomAudioMenu.MicrophoneValue && sim.MenuValue(data.Code)![0] == leftover;
            }
        }
        Check(micEverywhere && IcomAudioMenu.MicrophoneValue == 0 && new RadioSettings().MicOnExit && new YaesuSettings().MicOnExit,
            "alla chiusura «DATA OFF MOD» torna a MIC su tutti i modelli (cavo USB e rete), anche se era LAN o USB; «DATA MOD» non si tocca; di base acceso");

        // Nella finestra: con il cavo USB o in rete e un modello noto; la scelta si salva.
        var app = new AppSettings { Devices = new() };
        using var cable = new RadioViewModel(RadioProfile.Ic9700(), new RadioSettings { Port = "COM9" }, app, dispatcher) { AudioEnabled = false };
        using var demo = new RadioViewModel(RadioProfile.Ic9700(), new RadioSettings { Port = "" }, app, dispatcher) { AudioEnabled = false };
        using var lan = new RadioViewModel(RadioProfile.Ic9700(), new RadioSettings { Port = RadioViewModel.LanPort }, app, dispatcher) { AudioEnabled = false };
        using var oldModel = new RadioViewModel(RadioProfile.Ic7300Original(), new RadioSettings { Port = "COM9" }, app, dispatcher) { AudioEnabled = false };
        cable.AutoMenuAudio = true;
        Check(cable.HasAudioMenu && !demo.HasAudioMenu && lan.HasAudioMenu && oldModel.HasAudioMenu && cable.AutoMenuAudio && !demo.AutoMenuAudio,
            "il pulsante «Menu audio auto» c'è con il cavo USB o in rete e un modello con i codici dal manuale; la scelta resta");
    }

    /// <summary>Audio del PC o della radio: la scelta c'è su Icom e FT-991A, di base è il PC e si salva.</summary>
    private static void TestRadioAudioChoice(Dispatcher dispatcher)
    {
        Report.AppendLine("Audio: PC o radio");
        var app = new AppSettings { Devices = new() };
        var icomSettings = new RadioSettings { Port = "COM9" };
        using var icom = new RadioViewModel(RadioProfile.Ic9700(), icomSettings, app, dispatcher) { AudioEnabled = false };
        var icomDefault = !icom.UseRadioAudio && !icomSettings.UseRadioAudio;
        icom.UseRadioAudio = true;
        var icomOn = icom.UseRadioAudio && icomSettings.UseRadioAudio && !icom.IsMicrophoneLive;
        icom.UseRadioAudio = false;
        var yaesuDevice = DeviceCatalog.Create(DeviceKind.Ft991a, app.Devices);
        using var yaesu = new YaesuViewModel(yaesuDevice, app, dispatcher) { AudioEnabled = false };
        var yaesuDefault = !yaesu.UseRadioAudio && !yaesuDevice.Yaesu!.UseRadioAudio;
        yaesu.UseRadioAudio = true;
        var yaesuOn = yaesu.UseRadioAudio && yaesuDevice.Yaesu!.UseRadioAudio;
        Check(icomDefault && icomOn && !icom.UseRadioAudio && yaesuDefault && yaesuOn && !new RadioSettings().UseRadioAudio && !new YaesuSettings().UseRadioAudio,
            "audio: di base altoparlante e microfono del PC; «Audio radio» passa a quelli della radio (Icom e FT-991A) e la scelta si salva");
    }

    /// <summary>Registrazione automatica dell'audio ricevuto: parte con il segnale, si ferma col silenzio.</summary>
    private static async Task TestRxRecorder(Dispatcher dispatcher)
    {
        Report.AppendLine("Registrazione automatica dell'audio");
        const int rate = 8000;
        static byte[] Block(double amplitude)
        {
            var pcm = new byte[320];   // 20 ms
            for (var i = 0; i < 160; i++)
            {
                var s = (short)(amplitude * 32767 * Math.Sin(2 * Math.PI * 700 * i / rate));
                pcm[2 * i] = (byte)s;
                pcm[2 * i + 1] = (byte)(s >> 8);
            }
            return pcm;
        }
        var tone = Block(0.3);
        var quiet = Block(0);
        var folder = Path.Combine(Path.GetTempPath(), "iu4qrw-registrazioni-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var recorder = new RxRecorder(() => folder);
            void Feed(byte[] block, double seconds, bool? squelch = null)
            {
                for (var i = 0; i < (int)Math.Round(seconds / 0.02); i++) recorder.Feed(block, rate, squelch, () => "IC/9700 145.500 FM");
            }
            // Chiusi i file diventano MP3 (e il WAV provvisorio se ne va).
            int Count(string pattern) => Directory.Exists(folder) ? Directory.GetFiles(folder, pattern).Length : 0;
            int Files()
            {
                recorder.Conversions.Wait(20_000);
                return Count("*.mp3") + (recorder.IsRecording ? Count("*.wav") : 0);
            }
            double Seconds(string path)
            {
                using var reader = new NAudio.Wave.MediaFoundationReader(path);
                return reader.TotalTime.TotalSeconds;
            }
            Feed(tone, 2);
            var offWritesNothing = Files() == 0;
            recorder.Enabled = true;
            Feed(quiet, 3);
            Feed(tone, 0.1);
            Feed(quiet, 1);
            Feed(tone, 2, squelch: false);
            Check(offWritesNothing && Files() == 0 && !recorder.IsRecording,
                "spenta non scrive; accesa ignora il silenzio, i colpi brevi e ciò che arriva a squelch chiuso");

            Feed(quiet, 2);
            Feed(tone, 2, squelch: true);
            var during = recorder.IsRecording;
            Feed(quiet, 2);
            var stillOpen = recorder.IsRecording;
            Feed(quiet, 1.5);
            var closed = !recorder.IsRecording;
            var one = Files() == 1 && Count("*.wav") == 0;
            var name = Path.GetFileName(recorder.LastFile);
            var length = name.EndsWith(".mp3", StringComparison.Ordinal) ? Seconds(recorder.LastFile) : 0;
            Check(during && stillOpen && closed && one && length is > 5.7 and < 6.5 && recorder.Warning == "" &&
                  name.Contains("IC_9700_145.500_FM", StringComparison.Ordinal),
                $"col segnale parte (tenendo il secondo prima), si ferma dopo 3 s di silenzio e resta un MP3 ({length:0.0} s, {name}) {recorder.Warning}");

            Feed(tone, 1);
            var again = recorder.IsRecording && Files() == 2;
            recorder.Enabled = false;
            var stopped = Files() == 2 && Count("*.wav") == 0 && recorder.LastFile.EndsWith(".mp3", StringComparison.Ordinal);
            Check(again && !recorder.IsRecording && stopped && Seconds(recorder.LastFile) > 0.9,
                "spegnendo la registrazione il file in corso si chiude ed è un MP3 leggibile");

            recorder.Enabled = true;
            recorder.Threshold = 100;
            Feed(tone, 2);
            Check(!recorder.IsRecording && Files() == 2 && RxRecorder.ThresholdDb(0) == -70 && RxRecorder.ThresholdDb(100) == -10,
                "con la soglia alta un segnale debole non fa partire la registrazione");

            // Più radio insieme, anche con lo stesso nome e nello stesso secondo: un file per ognuna.
            using var left = new RxRecorder(() => folder) { Enabled = true };
            using var right = new RxRecorder(() => folder) { Enabled = true };
            // 150 blocchi: 3 s a 8000 Hz e 0,5 s a 48000 Hz (più dei 0,3 s richiesti).
            for (var i = 0; i < 150; i++)
            {
                left.Feed(tone, rate, null, () => "Radio");
                right.Feed(tone, 48000, null, () => "Radio");
            }
            var apart = left.IsRecording && right.IsRecording && left.LastFile != right.LastFile;
            left.Stop();
            right.Stop();
            left.Conversions.Wait(20_000);
            right.Conversions.Wait(20_000);
            Check(apart && File.Exists(left.LastFile) && File.Exists(right.LastFile) && left.LastFile.EndsWith(".mp3", StringComparison.Ordinal) &&
                  right.LastFile.EndsWith(".mp3", StringComparison.Ordinal) && left.LastFile != right.LastFile &&
                  RxRecorder.FileRate(8000) == 32000 && RxRecorder.FileRate(48000) == 48000,
                "con più radio ognuna ha il suo file MP3, anche se partono insieme");
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        var app = new AppSettings { Devices = new() };
        var icomSettings = new RadioSettings();
        using var icom = new RadioViewModel(RadioProfile.Ic9700(), icomSettings, app, dispatcher) { AudioEnabled = false };
        var yaesuDevice = DeviceCatalog.Create(DeviceKind.Ft991a, app.Devices);
        using var yaesu = new YaesuViewModel(yaesuDevice, app, dispatcher) { AudioEnabled = false };
        var byDefault = !icom.Recording.IsEnabled && !yaesu.Recording.IsEnabled && icom.Recording.Threshold == 30;
        icom.Recording.IsEnabled = true;
        icom.Recording.Threshold = 45;
        yaesu.Recording.IsEnabled = true;
        var saved = icomSettings.RecordAuto && icomSettings.RecordThreshold == 45 && yaesuDevice.Yaesu!.RecordAuto &&
                    icom.Recording.Status.Contains("segnale", StringComparison.Ordinal);
        icom.Recording.IsEnabled = false;
        yaesu.Recording.IsEnabled = false;
        Check(byDefault && saved && RxRecorder.DefaultFolder.EndsWith("Registrazioni", StringComparison.Ordinal),
            "registrazione di base spenta; scelta e soglia si salvano per ogni radio; i file vanno in Documenti");

        // Con l'auto-muto e la scheda non aperta si registra lo stesso; in trasmissione si registra il microfono del PC.
        var radioFolder = Path.Combine(Path.GetTempPath(), "iu4qrw-registrazioni-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var radio = new RadioViewModel(RadioProfile.Ic9700(), new RadioSettings { Port = "" }, app, dispatcher) { AudioEnabled = false };
            radio.Recording.Folder = radioFolder;
            radio.AutoMuteUnselected = true;
            radio.IsTabSelected = false;
            radio.RxMuted = true;
            radio.Recording.IsEnabled = true;
            for (var i = 0; i < 40; i++) radio.RecordFromRadio(tone, rate);
            var mutedStillRecords = radio.Recording.IsRecording;
            radio.RecordMicrophone(tone, rate);
            radio.Recording.IsEnabled = false;
            await radio.Recording.Recorder.Conversions;

            radio.Connect();
            var online = await Until(() => radio.IsOnline, 8000);
            radio.SetTransmit(true);
            var onAir = await Until(() => radio.IsTransmitting, 4000);
            radio.Recording.IsEnabled = true;
            for (var i = 0; i < 40; i++) radio.RecordMicrophone(tone, rate);
            var transmitRecords = radio.Recording.IsRecording;
            radio.SetTransmit(false);
            radio.Recording.IsEnabled = false;
            await radio.Recording.Recorder.Conversions;
            radio.Disconnect();
            Check(mutedStillRecords && online && onAir && transmitRecords && Directory.GetFiles(radioFolder, "*.mp3").Length == 2,
                "con muto e auto-muto si registra lo stesso; la voce trasmessa dal microfono del PC finisce nella registrazione");
        }
        finally
        {
            if (Directory.Exists(radioFolder)) Directory.Delete(radioFolder, true);
        }
    }

    private static void TestInstallScope()
    {
        Report.AppendLine("Installazione solo per l'utente o per tutti");
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Check(Update.UpdateInstaller.ScopeOf(Path.Combine(programs, "IU4QRW Radio station Control") + "\\") == Update.InstallScope.AllUsers &&
              Update.UpdateInstaller.ScopeOf(Path.Combine(local, "Programs", "IU4QRW Radio station Control")) == Update.InstallScope.CurrentUser &&
              Update.UpdateInstaller.ScopeOf(@"D:\progetti\prova\bin") == Update.InstallScope.Unknown &&
              Update.UpdateInstaller.ScopeOf(programs + "Altro") == Update.InstallScope.Unknown &&
              Update.UpdateInstaller.ScopeOf(null) == Update.InstallScope.Unknown && Update.UpdateInstaller.ScopeOf("") == Update.InstallScope.Unknown,
            "dalla cartella si capisce se il programma è installato per tutti gli utenti, solo per l'utente, o altrove");
        using var program = new ProgramViewModel(new Preferences { UpdateRepository = TestRepository }) { Scope = Update.InstallScope.CurrentUser };
        var user = program.ScopeText.Contains("non chiede il consenso", StringComparison.Ordinal);
        program.Scope = Update.InstallScope.AllUsers;
        var all = program.ScopeText.Contains("Solo per me", StringComparison.Ordinal);
        program.Scope = Update.InstallScope.Unknown;
        Check(user && all && program.ScopeText == "", "«Programma» dice se l'aggiornamento chiede il consenso di Windows, secondo dove è installato");
    }

    private static void TestVersion115(Dispatcher dispatcher)
    {
        Report.AppendLine("Versione 1.15");

        // S-meter della FT-991A in punti S.
        Check(Scales.YaesuSMeterText(0) == "S0" && Scales.YaesuSMeterText(51) == "S4" && Scales.YaesuSMeterText(81) == "S6" &&
              Scales.YaesuSMeterText(130) == "S9" && Scales.YaesuSMeterText(157) == "S9+12 dB" && Scales.YaesuSMeterText(255) == "S9+60 dB" &&
              Scales.YaesuSMeterDb(0) == -54 && Scales.YaesuSMeterDb(130) == 0,
            "FT-991A: S-meter in punti S (S0, S4, S6, S9, S9+12 dB, S9+60 dB)");
        var settings = new AppSettings { Devices = new() };
        var yaesuDevice = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        using (var yaesu = new YaesuViewModel(yaesuDevice, settings, dispatcher) { AudioEnabled = false })
            Check(yaesu.SMeterText.StartsWith('S') && !yaesu.SMeterText.Contains('%', StringComparison.Ordinal) && yaesu.MainMeterText == "",
                "FT-991A: lo strumento principale non è più una percentuale");

        // Puntamento con il locatore, da Roma a Tokyo (percorso breve e lungo).
        var rotorSettings = new AppSettings { Devices = new() };
        var rotorDevice = DeviceCatalog.Create(DeviceKind.Rotator, rotorSettings.Devices);
        using var rotor = new RotatorViewModel(rotorDevice, rotorSettings, dispatcher);
        rotor.LocatorTargetText = "35.68, 139.69";
        var withoutAntenna = !rotor.TryLocatorBearing(out _, out _, out var noAntenna) && noAntenna.Contains("antenna", StringComparison.Ordinal);
        rotor.PositionText = "JN61fv";
        var shortOk = rotor.TryLocatorBearing(out var shortDegrees, out var shortKm, out _);
        rotor.LongPath = true;
        var longOk = rotor.TryLocatorBearing(out var longDegrees, out var longKm, out _);
        rotor.LongPath = false;
        rotor.LocatorTargetText = "JN61fv";
        var same = !rotor.TryLocatorBearing(out _, out _, out var samePoint) && samePoint.Contains("coincide", StringComparison.Ordinal);
        rotor.LocatorTargetText = "da qualche parte";
        var bad = !rotor.TryLocatorBearing(out _, out _, out var badText) && badText.Contains("locatore", StringComparison.Ordinal);
        rotor.LocatorTargetText = "";
        var empty = !rotor.TryLocatorBearing(out _, out _, out _);
        rotor.LocatorTargetText = "48.2, 16.4";  // Vienna
        var near = rotor.TryLocatorBearing(out var nearDegrees, out var nearKm, out _) && nearDegrees is > 5 and < 40 && nearKm is > 600 and < 900;
        Check(withoutAntenna && shortOk && shortDegrees is > 30 and < 45 && shortKm is > 9750 and < 9950 &&
              longOk && Math.Abs(longDegrees - (shortDegrees + 180) % 360) <= 1 && Math.Abs(longKm - (2 * Math.PI * Geodesy.EarthRadiusKm - shortKm)) < 1 &&
              same && bad && empty && near,
            $"rotore: «Punta» con il locatore (Roma → Tokyo {shortDegrees}° breve, {longDegrees}° lungo; Vienna {nearDegrees}°)");
        rotor.LocatorTargetText = "35.68, 139.69";
        var info = rotor.LocatorTargetInfo;
        rotor.LongPath = true;
        Check(info.Contains($"{shortDegrees}°", StringComparison.Ordinal) && rotor.LocatorTargetInfo.Contains($"{longDegrees}°", StringComparison.Ordinal),
            "rotore: sotto il campo si vede la direzione e cambia con «Percorso lungo»");

        // Auto-muto: solo la radio della scheda aperta suona.
        var audioSettings = new AppSettings { Devices = new() };
        audioSettings.Devices.Add(DeviceCatalog.Create(DeviceKind.Ic7300Mk2, audioSettings.Devices));
        audioSettings.Devices.Add(DeviceCatalog.Create(DeviceKind.Ft991a, audioSettings.Devices));
        using var main = new MainViewModel(audioSettings, dispatcher);
        var first = (IAutoMuteDevice)main.Devices[0];
        var second = (IAutoMuteDevice)main.Devices[1];
        var start = first.IsTabSelected && !second.IsTabSelected;
        main.SelectedTab = 1;
        var swapped = !first.IsTabSelected && second.IsTabSelected;
        var radio = (RadioViewModel)main.Devices[0];
        var yaesuTab = (YaesuViewModel)main.Devices[1];
        radio.AutoMuteUnselected = true;
        yaesuTab.AutoMuteUnselected = true;
        Check(start && swapped && audioSettings.Devices[0].Radio!.AutoMuteUnselected && audioSettings.Devices[1].Yaesu!.AutoMuteUnselected &&
              !new RadioSettings().AutoMuteUnselected && !new YaesuSettings().AutoMuteUnselected,
            "auto-muto: ogni radio sa se la sua scheda è quella aperta; la scelta si salva e di base è spenta");

        // Versione del programma della stazione remota, mostrata dalla base.
        var address = DeviceCatalog.Create(DeviceKind.Ft991a, new List<DeviceSettings>()).Yaesu!;
        var target = new StationTarget(address, DeviceKind.Ft991a);
        var hidden = target.VersionText == "" && !target.VersionDiffers && target.Hint.Contains("VPN", StringComparison.Ordinal);
        target.SetRemote(true, AppInfo.Version);
        var same2 = target.VersionText.Contains(AppInfo.Version, StringComparison.Ordinal) && !target.VersionDiffers;
        target.SetRemote(true, "0.9.0");
        var different = target.VersionText.Contains("0.9.0", StringComparison.Ordinal) && target.VersionText.Contains(AppInfo.Version, StringComparison.Ordinal) &&
                        target.VersionDiffers;
        target.SetRemote(true, "");
        var older = target.VersionText.Contains("non indicata", StringComparison.Ordinal) && target.VersionDiffers;
        target.SetRemote(false, "");
        Check(hidden && same2 && different && older && target.VersionText == "" && target.Hint.Contains("VPN", StringComparison.Ordinal),
            "la base mostra sempre la versione del programma della stazione remota da collegata, e segnala se è diversa o non indicata");

        // La manopola supportata è descritta con marca e modello; un nuovo modello si aggiunge all'elenco.
        var description = KnobModels.Describe();
        Check(KnobModels.Supported.Count >= 1 && description.Contains("Elecrow", StringComparison.Ordinal) &&
              description.Contains("CrowPanel 1.28", StringComparison.Ordinal) && description.Contains("EC3501", StringComparison.Ordinal) &&
              description.Contains("GC9A01", StringComparison.Ordinal) && description.Contains("Altre marche", StringComparison.Ordinal),
            "manopola: marca, modello e componenti descritti nella finestra");
        L.Use(L.English);
        var english = KnobModels.Describe();
        L.Use(L.Italian);
        Check(english.Contains("Brand: Elecrow", StringComparison.Ordinal) && english.Contains("Other brands or models", StringComparison.Ordinal),
            "manopola: descrizione anche in inglese");
    }
}
