using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using DualRigControl.Cat;
using DualRigControl.Diagnostics;
using DualRigControl.Knob;
using DualRigControl.Storage;
using DualRigControl.ViewModels;
using DualRigControl.Views;
using DualRigControl.Localization;

namespace DualRigControl;

public partial class App : Application
{
    private MainViewModel? _model;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        string? Option(string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        // Copia avviata come amministratore solo per creare o eliminare porte virtuali: niente finestra né radio.
        var helper = Array.IndexOf(args, VirtualPorts.HelperOption);
        if (helper == 0)
        {
            Shutdown(VirtualPorts.RunHelper(args[1..]));
            return;
        }

        if (Option("--make-icon") is { } iconFolder)
        {
            IconMaker.Write(Path.GetFullPath(iconFolder));
            Shutdown();
            return;
        }

        // «--make-map mondo.geojson src\Assets\mondo-mappa.gz» prepara i confini della mappa del rotore (Natural Earth).
        if (Array.IndexOf(args, "--make-map") is var map and >= 0 && map + 2 < args.Length)
        {
            using (var output = System.IO.File.Create(Path.GetFullPath(args[map + 2])))
                Geo.WorldMap.Build(System.IO.File.ReadAllText(Path.GetFullPath(args[map + 1])), output);
            Shutdown();
            return;
        }

        if (Option("--selftest") is { } report)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunSelfTestAsync(Path.GetFullPath(report));
            return;
        }

        // Controllo del rotore in rete, in sola lettura: «--rotore-stato 192.168.1.20:88 risultato.txt».
        if (Array.IndexOf(args, "--rotore-stato") is var probe and >= 0 && probe + 2 < args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var address = args[probe + 1].Split(':');
            var port = address.Length > 1 && int.TryParse(address[1], out var number) ? number : Remote.RotorWeb.DefaultPort;
            string result;
            var code = 0;
            try { result = Remote.RotorWeb.Describe(address[0], port); }
            catch (IOException ex) { (result, code) = (L.T("ERRORE: ") + ex.Message, 1); }
            File.WriteAllText(Path.GetFullPath(args[probe + 2]), result);
            Shutdown(code);
            return;
        }

        // Controllo e caricamento del CrowPanel senza finestra: «--manopola info|installa rapporto.txt [--porta COMx]».
        // «info» legge soltanto. Si usano esclusivamente porte USB di Espressif.
        if (Array.IndexOf(args, "--manopola") is var knob and >= 0 && knob + 2 < args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(KnobTool.Run(args[knob + 1], Path.GetFullPath(args[knob + 2]), Option("--porta")));
            return;
        }

        var screenshot = Option("--screenshot");
        // In modalità controllo: solo radio simulate, nessun file dell'utente letto o scritto.
        Store.ReadOnly = screenshot != null;
        // Le istantanee finiscono anche nel manuale pubblico: si legge da una cartella che non esiste, così non
        // compaiono memorie o impostazioni di chi usa il PC.
        if (screenshot != null)
            Store.FolderOverride = Path.Combine(Path.GetTempPath(), "iu4qrw-istantanee-" + Guid.NewGuid().ToString("N"));
        _preferences = screenshot == null ? Preferences.Load() : new Preferences { Language = Localization.L.Language };
        // La scorta dell'ascolto di una stazione remota scelta nella finestra «Programma».
        Audio.RadioAudio.RemoteReserveMs = _preferences.RemoteAudioReserveMs;
        // L'installer di un aggiornamento aspetta che questo segno sparisca prima di sostituire i file.
        if (screenshot == null) _runningMutex = new Mutex(false, Update.UpdateInstaller.RunningMutex);

        // «--tab modo» fotografa la scelta iniziale.
        if (screenshot != null && Option("--tab") == "modo")
        {
            var choice = new ModeWindow();
            MainWindow = choice;
            ScreenshotRunner.Prepare(choice, Path.GetFullPath(screenshot));
            choice.Show();
            return;
        }

        // Stazione base o stazione remota (il PC a cui sono collegati gli apparati): stesso programma.
        var mode = screenshot != null
            ? args.Contains(StationOption) ? AppMode.Station : AppMode.Base
            : AppMode.Decide(args);
        if (mode == null)
        {
            // Primo avvio: si chiede. Chiusa la domanda senza scegliere, il programma esce.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var question = new ModeWindow();
            if (question.ShowDialog() != true)
            {
                Shutdown();
                return;
            }
            mode = question.Choice;
            AppMode.Remember(mode);
            ShutdownMode = ShutdownMode.OnMainWindowClose;
        }
        if (mode == AppMode.Station)
        {
            StartStation(screenshot, args.Contains("--ridotta"), args.Contains("--avvia"));
            return;
        }
        var settings = screenshot == null ? DeviceCatalog.LoadSettings("impostazioni.json")
            : ExampleStation(args.Contains("--netview"), args.Contains("--vuoto"), args.Contains("--remoteview"),
                // «--mappa 1200» sceglie lo zoom della mappa nelle immagini di controllo.
                double.TryParse(Option("--mappa"), CultureInfo.InvariantCulture, out var km) ? km : 0, Option("--tab"));

        DispatcherUnhandledException += OnUnhandled;
        // Nell'immagine di controllo le porte virtuali sono di esempio: non si legge l'elenco del computer.
        if (screenshot != null)
            VirtualPorts.Override = new[] { new VirtualPair("COM121", "COM21", 1), new VirtualPair("COM122", "COM22", 2) };
        _model = new MainViewModel(settings, Dispatcher);
        _model.Program = new ProgramViewModel(_preferences);
        if (screenshot != null)
        {
            foreach (var yaesu in _model.Devices.OfType<YaesuViewModel>()) yaesu.AudioEnabled = false;
            foreach (var radio in _model.Radios)
            {
                radio.AudioEnabled = false;
                radio.DriverInstalled = () => true;
            }
        }
        var window = new MainWindow(_model);
        MainWindow = window;
        window.SwitchToStationRequested += () =>
        {
            // Chiudendo la finestra le radio tornano in ricezione, i rotori si fermano e le porte si liberano.
            Restart(AppMode.Station, () => window.CloseWithoutExitActions());
        };
        window.RestartRequested += () => Restart(AppMode.Base, () => window.CloseWithoutExitActions());
        _model.Program.Relaunch = () => "--base";
        _model.Program.ExitRequested = () => window.CloseWithoutExitActions();

        if (screenshot != null)
        {
            if (Option("--tab") is { } tab) SelectTab(tab);
            if (Option("--size") is { } size && size.Split('x') is [var w, var h] &&
                double.TryParse(w, CultureInfo.InvariantCulture, out var width) &&
                double.TryParse(h, CultureInfo.InvariantCulture, out var height))
            {
                window.Width = width;
                window.Height = height;
            }
            // «--tab manopola» fotografa la finestra dell'accessorio, senza aprire porte.
            if (Option("--tab") == "manopola")
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                _model.Knob.FindPorts = () => new[] { "COM22" };
                var knobWindow = window.CreateKnobWindow();
                MainWindow = knobWindow;
                ScreenshotRunner.Prepare(knobWindow, Path.GetFullPath(screenshot));
                knobWindow.Show();
                return;
            }
            // «--tab programma» fotografa lingua, aggiornamenti e licenza, senza contattare GitHub.
            if (Option("--tab") == "programma")
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var program = window.CreateProgramWindow();
                MainWindow = program;
                ScreenshotRunner.Prepare(program, Path.GetFullPath(screenshot));
                program.Show();
                return;
            }
            // «--tab dispositivi» fotografa la finestra di configurazione.
            if (Option("--tab") == "dispositivi")
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var devices = window.CreateDevicesWindow();
                MainWindow = devices;
                ScreenshotRunner.Prepare(devices, Path.GetFullPath(screenshot));
                devices.Show();
                return;
            }
            ScreenshotRunner.Prepare(window, Path.GetFullPath(screenshot));
            window.Show();
            window.SelectViewTabs(
                int.TryParse(Option("--memtab"), out var memoryTab) ? memoryTab : null,
                int.TryParse(Option("--sidetab"), out var sideTab) ? sideTab : null);
        }
        else window.Show();

        _model.ConnectAtStartup();
        if (screenshot != null) return;
        window.ConfirmUpdatesHere();
        // Dopo i collegamenti, per non rallentarli. Da solo si installa soltanto nei primi minuti.
        _ = _model.Program.AutomaticAsync(giveUpAfter: TimeSpan.FromMinutes(10));
    }

    private Preferences _preferences = new();
    private Mutex? _runningMutex;

    /// <summary>La stazione delle immagini di controllo: solo apparati simulati, nessun dato dell'utente.</summary>
    private static AppSettings ExampleStation(bool networkFields, bool empty, bool remoteFields, double mapRange, string? tab)
    {
        var settings = new AppSettings { Devices = new() };
        if (empty) return settings;
        DeviceSettings Add(DeviceKind kind)
        {
            var device = DeviceCatalog.Create(kind, settings.Devices);
            settings.Devices.Add(device);
            return device;
        }
        var ic9700Device = Add(DeviceKind.Ic9700);
        var ic9700 = ic9700Device.Radio!;
        ic9700.CatPorts = new()
        {
            new() { Program = L.T("Registro di stazione"), ProgramPort = "COM21" },
            new() { Program = L.T("Modi digitali"), ProgramPort = "COM22", BaudRate = 115200 },
        };
        // «--netview» mostra i campi di rete del primo apparato, senza collegarlo.
        if (networkFields)
        {
            ic9700.Port = RadioViewModel.LanPort;
            ic9700.AutoConnect = false;
            ic9700.NetHost = "192.168.1.50";
            ic9700.NetUser = "operatore";
        }
        var mk2 = Add(DeviceKind.Ic7300Mk2);
        var yaesuDevice = Add(DeviceKind.Ft991a);
        var yaesu = yaesuDevice.Yaesu!;
        yaesu.Link = LinkKind.Demo;
        yaesu.AutoConnect = true;
        var rotor = Add(DeviceKind.Rotator).Rotor!;
        rotor.Link = LinkKind.Demo;
        rotor.AutoConnect = true;
        // Il rotore è associato alla IC-9700 e alla FT-991A: nelle loro schede compare il piccolo comando di puntamento.
        rotor.RadioIds = new() { ic9700Device.Id, yaesuDevice.Id };
        // Una posizione di esempio (Roma) per vedere la mappa.
        rotor.Position = "JN61fv";
        rotor.MapRangeKm = mapRange;
        if (networkFields) (rotor.Link, rotor.AutoConnect, rotor.NetHost) = (LinkKind.Network, false, "192.168.1.60");
        Add(DeviceKind.Ultrabeam).Antenna = new AntennaSettings { Port = AntennaViewModel.Simulator, Radio = mk2.Id };
        Add(DeviceKind.Ic7300).Name = "IC-7300";
        // Le schede IC-705 e IC-7760 si aggiungono solo quando si vuole fotografarle («--tab 705», «--tab 7760»).
        if (tab == "705") Add(DeviceKind.Ic705);
        if (tab == "7760") Add(DeviceKind.Ic7760);
        if (tab == "log4om") Add(DeviceKind.Log4OmFollow);
        if (tab is "digitali" or "digitali-msk")
        {
            var digital = Add(DeviceKind.DigitalModes).DigitalModes!;
            (digital.Radio, digital.MyCall, digital.MyGrid, digital.Monitor) = (mk2.Id, "IU4QRW", "JN54", true);
        }
        // «--remoteview» mostra la scelta della stazione remota nelle schede, senza collegare nulla.
        if (remoteFields)
        {
            ic9700.Port = RadioViewModel.RemotePort;
            ic9700.AutoConnect = false;
            ic9700.StationHost = "10.8.0.2";
            (yaesu.Link, yaesu.AutoConnect, yaesu.Host) = (LinkKind.Station, false, "10.8.0.2");
            (rotor.Link, rotor.AutoConnect, rotor.Host) = (LinkKind.Station, false, "10.8.0.2");
            var antenna = settings.Devices.First(d => d.Kind == DeviceKind.Ultrabeam).Antenna!;
            (antenna.Port, antenna.StationHost) = (AntennaViewModel.RemotePort, "10.8.0.2");
        }
        return settings;
    }

    private void SelectTab(string wanted)
    {
        DeviceKind? kind = wanted switch
        {
            "antenna" => DeviceKind.Ultrabeam, "rotore" => DeviceKind.Rotator, "ft991" => DeviceKind.Ft991a,
            "7300" => DeviceKind.Ic7300Mk2, "7300old" => DeviceKind.Ic7300, "9700" => DeviceKind.Ic9700, "705" => DeviceKind.Ic705, "7760" => DeviceKind.Ic7760, "digitali" or "digitali-msk" => DeviceKind.DigitalModes,
            "log4om" => DeviceKind.Log4OmFollow, _ => null,
        };
        if (kind == null) return;
        // «--tab digitali-msk» fotografa la scheda in MSK144, con il Fast Graph.
        if (wanted == "digitali-msk" && _model!.Devices.OfType<DigitalModesViewModel>().FirstOrDefault() is { } msk) msk.ModeName = "MSK144";
        var index = _model!.Devices.ToList().FindIndex(d => d.Device.Kind == kind);
        if (index >= 0) _model.SelectedTab = index;
        // Per la fotografia della scheda dei modi digitali: qualche messaggio di esempio.
        if (kind == DeviceKind.DigitalModes && _model.Devices.OfType<DigitalModesViewModel>().FirstOrDefault() is { } digital) digital.ShowDemo();
    }

    /// <summary>Salva la modalità, chiude tutto e riapre il programma.</summary>
    private void Restart(string mode, Action close, string? extra = null)
    {
        AppMode.Remember(mode);
        // La chiusura della finestra principale non deve spegnere il programma prima di averlo riavviato.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        close();
        _stationMutex?.Dispose();
        _stationMutex = null;
        try
        {
            var arguments = (mode == AppMode.Station ? StationOption : "--base") + (extra == null ? "" : " " + extra);
            if (Environment.ProcessPath is { } exe)
                Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(L.T("Riavvio non riuscito: apri di nuovo il programma.\n\n") + ex.Message, L.T("IU4QRW Radio station Control"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Shutdown();
    }

    public const string StationOption = "--stazione";
    private StationViewModel? _station;
    private Mutex? _stationMutex;

    private DispatcherTimer? _updateTimer;

    private void StartStation(string? screenshot, bool minimized, bool startNow)
    {
        if (screenshot == null)
        {
            _stationMutex = new Mutex(true, "IU4QRW-RadioStationControl-Stazione", out var first);
            if (!first)
            {
                MessageBox.Show(L.T("La stazione remota è già aperta: cercala vicino all'orologio di Windows."),
                    L.T("IU4QRW Radio station Control"), MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }
        DispatcherUnhandledException += OnUnhandled;
        var settings = screenshot == null ? StationViewModel.LoadSettings() : new StationSettings();
        _station = new StationViewModel(settings, Dispatcher);
        var program = _station.Program = new ProgramViewModel(_preferences);
        var window = new StationWindow(_station);
        MainWindow = window;
        window.SwitchRequested += () => Restart(AppMode.Base, window.CloseForRestart);
        window.RestartRequested += () => Restart(AppMode.Station, window.CloseForRestart, _station.IsRunning ? "--avvia" : null);
        // Dopo l'aggiornamento la stazione torna com'era: ripartita e, se era così, vicino all'orologio.
        program.Relaunch = () => StationOption + (_station.IsRunning ? " --avvia" : "") + (window.IsVisible ? "" : " --ridotta");
        program.ExitRequested = () =>
        {
            window.CloseForRestart();
            Shutdown();
        };
        // Allo spegnimento di Windows la stazione si chiude per bene: radio in ricezione e rotore fermo.
        SessionEnding += (_, _) => _station.Stop();

        if (screenshot != null)
        {
            _station.AudioEnabled = false;
            if (Environment.GetCommandLineArgs().Contains("--utenti"))
            {
                // Un secondo utente di esempio, in sola ricezione, per l'immagine del manuale.
                _station.AddUser().Name = "ascolto";
                _station.Users[0].SetPassword("password-di-esempio");
                _station.Users[1].SetPassword("password-di-esempio");
                _station.SelectedUser = _station.Users[1];
                window.ShowUsers();
            }
            _station.StartDemo();
            ScreenshotRunner.Prepare(window, Path.GetFullPath(screenshot));
            window.Show();
            return;
        }
        window.CreateTrayIcon();
        if (settings.AutoStart || startNow) _station.Start();
        // Avviata con Windows resta vicino all'orologio, ma solo se è davvero partita.
        if (!minimized || !_station.IsRunning) window.Show();

        var announced = "";
        program.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ProgramViewModel.Available) && e.PropertyName != nameof(ProgramViewModel.HasUpdate)) return;
            if (program.Available is not { } update || update.Version.ToString() == announced) return;
            announced = update.Version.ToString();
            window.Notify(L.T("Aggiornamento disponibile"), program.AvailableText);
        };
        program.ReadyToInstall += text => window.Notify(L.T("Aggiornamento scaricato"),
            text + " " + L.T("Per installarlo apri «Programma» nella stazione."));
        // Ogni controllo lascia una riga nel registro della stazione; un aggiornamento automatico che non parte
        // (di solito aspetta il consenso di Windows) si segnala anche vicino all'orologio.
        program.CheckFinished += text => _station.RecordEvent(L.T("Controllo aggiornamenti: ") + text);
        program.Attention += text =>
        {
            _station.RecordEvent(L.T("Aggiornamento automatico non partito: ") + text);
            window.Notify(L.T("Aggiornamento automatico non partito"), text);
        };
        _ = program.AutomaticAsync(giveUpAfter: null);
        // La stazione resta accesa per giorni: ricontrolla ogni tot ore, quelle scelte in «Programma» (di base 6;
        // 0 = solo all'avvio). Se la scelta cambia, il conteggio riparte subito.
        var timer = _updateTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        timer.Tick += (_, _) => _ = program.AutomaticAsync(giveUpAfter: null);
        void ScheduleChecks()
        {
            timer.Stop();
            if (program.CheckInterval is not { } every) return;
            timer.Interval = every;
            timer.Start();
        }
        program.IntervalChanged += ScheduleChecks;
        ScheduleChecks();
    }

    private async Task RunSelfTestAsync(string report)
    {
        var code = 1;
        try { code = await SelfTest.RunAsync(report, Dispatcher); }
        catch (Exception ex) { File.WriteAllText(report, L.T("ERRORE: ") + ex); }
        Shutdown(code);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Per prima cosa si torna in ricezione.
        try
        {
            _model?.StopAll();
            _station?.EmergencyStop();
        }
        catch (Exception) { /* la radio potrebbe essere già scollegata */ }

        try
        {
            Directory.CreateDirectory(Store.Folder);
            File.AppendAllText(Path.Combine(Store.Folder, "errori.log"), $"{DateTime.Now:s} {e.Exception}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        if (Store.ReadOnly)
        {
            Console.Error.WriteLine(e.Exception);
            Shutdown(1);
        }
        else
        {
            MessageBox.Show(L.T("Si è verificato un errore:\n\n") + e.Exception.Message, L.T("IU4QRW Radio station Control"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        e.Handled = true;
    }
}
