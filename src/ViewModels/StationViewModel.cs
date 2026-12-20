using System.Collections.ObjectModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Antenna;
using DualRigControl.Audio;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Sim;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Un apparato dell'elenco della stazione remota: le sue impostazioni e come sta andando.</summary>
public sealed class SharedDeviceViewModel : ObservableObject
{
    public const string Simulated = "sim";
    private readonly StationViewModel _station;
    private string _state = L.T("Fermo");
    private bool _isTransmitting;
    private bool _inUse;

    public SharedDeviceViewModel(StationViewModel station, SharedDeviceSettings settings)
    {
        _station = station;
        Settings = settings;
    }

    public SharedDeviceSettings Settings { get; }
    public string Title => DeviceCatalog.Info(Settings.Kind).Title;
    public bool IsRadio => DeviceCatalog.IsRadio(Settings.Kind);
    public bool IsIcom => DeviceCatalog.IsIcom(Settings.Kind);
    public bool IsYaesu => Settings.Kind == DeviceKind.Ft991a;

    public string Name
    {
        get => Settings.Name;
        set
        {
            var name = (value ?? "").Trim();
            if (name.Length > 0 && name.Length <= 24) Settings.Name = name;
            Raise();
        }
    }

    public string StateText { get => _state; set => Set(ref _state, value); }
    public bool IsTransmitting { get => _isTransmitting; set => Set(ref _isTransmitting, value); }
    /// <summary>La stazione base lo sta usando.</summary>
    public bool InUse { get => _inUse; set => Set(ref _inUse, value); }

    // ---------- Porta ----------

    public ObservableCollection<PortOption> Ports { get; } = new();

    public PortOption? SelectedPort
    {
        get => Ports.FirstOrDefault(o => o.Port == Settings.Port);
        set
        {
            if (value == null) return;
            var changed = Settings.Port != value.Port;
            Settings.Port = value.Port;
            Raise();
            // La porta «Standard» trovata da sola dipende da quella CAT.
            if (changed) RefreshPttPorts(_comPorts);
        }
    }

    public int[] Bauds => Settings.Kind switch
    {
        DeviceKind.Ft991a => new[] { 4800, 9600, 19200, 38400 },
        DeviceKind.Rotator => new[] { 1200, 2400, 4800, 9600, 115200 },
        DeviceKind.Ultrabeam => new[] { UltrabeamProtocol.BaudRate },
        _ => new[] { 115200, 57600, 38400, 19200, 9600, 4800 },
    };

    public int Baud
    {
        get => Settings.Baud;
        set { Settings.Baud = value; Raise(); }
    }

    public string PortHint => Settings.Kind switch
    {
        DeviceKind.Ft991a => L.T("Delle due porte della radio scegli la «Enhanced» (CAT). Menu radio: CAT RTS = DISABLE."),
        DeviceKind.Rotator => L.T("La porta USB del controller del rotore (protocollo GS-232)."),
        DeviceKind.Ultrabeam => L.T("La porta della centralina (19200 baud). Chiudi gli altri programmi che la usano."),
        _ => L.T("La porta CI-V della radio. Per il waterfall: 115200 baud e «Unlink from [REMOTE]»."),
    };

    public string CivAddressText
    {
        get => Settings.CivAddress.ToString("X2");
        set
        {
            var text = (value ?? "").Trim().TrimEnd('h', 'H');
            if (int.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var address) && address is > 0 and <= 0xDF)
                Settings.CivAddress = address;
            Raise();
        }
    }

    // ---------- FT-991A: porta «Standard» per il PTT ----------

    public ObservableCollection<PortOption> PttPorts { get; } = new();

    public PortOption? SelectedPttPort
    {
        get => PttPorts.FirstOrDefault(o => o.Port == Settings.PttPort);
        set
        {
            if (value == null) return;
            Settings.PttPort = value.Port;
            Raise();
        }
    }

    private void RefreshPttPorts(IReadOnlyList<string> comPorts)
    {
        if (!IsYaesu) return;
        var found = YaesuStandardPort.Find(Settings.Port, YaesuStandardPort.Present());
        var wanted = new List<PortOption>
        {
            new(found != null ? L.F($"Automatica ({found})") : L.T("Automatica (non trovata)"), ""), new(L.T("Nessuna: solo comando CAT"), "off"),
        };
        wanted.AddRange(comPorts.Where(p => p != Settings.Port).Select(p => new PortOption(p, p)));
        if (wanted.All(o => o.Port != Settings.PttPort))
            wanted.Add(new PortOption(Settings.PttPort + L.T(" (non presente)"), Settings.PttPort));
        PttPorts.Clear();
        foreach (var option in wanted) PttPorts.Add(option);
        Raise(nameof(SelectedPttPort));
    }

    private IReadOnlyList<string> _comPorts = Array.Empty<string>();

    public void RefreshPorts(IReadOnlyList<string> comPorts)
    {
        _comPorts = comPorts;
        RefreshPttPorts(comPorts);
        var wanted = new List<PortOption> { new(L.T("Scegli la porta…"), ""), new(L.T("Simulato (prova)"), Simulated) };
        wanted.AddRange(comPorts.Select(p => new PortOption(p, p)));
        // Una porta salvata ma ora assente resta in elenco, invece di sparire in silenzio.
        if (wanted.All(o => o.Port != Settings.Port)) wanted.Add(new PortOption(Settings.Port + L.T(" (non presente)"), Settings.Port));
        Ports.Clear();
        foreach (var option in wanted) Ports.Add(option);
        Raise(nameof(SelectedPort));
    }

    // ---------- Audio della radio ----------

    public ObservableCollection<AudioDevice> AudioInputs { get; } = new();
    public ObservableCollection<AudioDevice> AudioOutputs { get; } = new();
    private AudioDevice? _input, _output;

    public void RefreshAudio(List<AudioDevice> inputs, List<AudioDevice> outputs)
    {
        if (!IsRadio) return;
        AudioInputs.Clear();
        foreach (var device in inputs) AudioInputs.Add(device);
        AudioOutputs.Clear();
        foreach (var device in outputs) AudioOutputs.Add(device);
        _input = RadioCodec.Choose(inputs, Settings.AudioInput);
        _output = RadioCodec.Choose(outputs, Settings.AudioOutput);
        Raise(nameof(AudioInput));
        Raise(nameof(AudioOutput));
    }

    public AudioDevice? AudioInput
    {
        get => _input;
        set { if (value != null && Set(ref _input, value)) Settings.AudioInput = value.Name; }
    }

    public AudioDevice? AudioOutput
    {
        get => _output;
        set { if (value != null && Set(ref _output, value)) Settings.AudioOutput = value.Name; }
    }

    internal RadioCodec? Codec { get; set; }

    public double FromRadioLevel
    {
        get => Settings.FromRadioLevel;
        set
        {
            Settings.FromRadioLevel = (int)Math.Clamp(Math.Round(value), 0, 200);
            if (Codec != null) Codec.FromRadio = Settings.FromRadioLevel / 100f;
            Raise();
        }
    }

    public double ToRadioLevel
    {
        get => Settings.ToRadioLevel;
        set
        {
            Settings.ToRadioLevel = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (Codec != null) Codec.ToRadio = Settings.ToRadioLevel / 100f;
            Raise();
        }
    }
}

/// <summary>La modalità «Stazione remota»: gira sul PC a cui sono collegati gli apparati.</summary>
public sealed partial class StationViewModel : ObservableObject, IDisposable
{
    private const string SettingsFile = "stazione.json";
    private const int LogLimit = 300;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _refresh;
    private StationHost? _host;
    private readonly List<IDisposable> _extras = new();
    private string _message = "";
    private string _clientText = L.T("Stazione ferma");
    private SharedDeviceViewModel? _selected;
    private DeviceKindInfo _kindToAdd = DeviceCatalog.SharableKinds[0];

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private const uint Continuous = 0x80000000, SystemRequired = 0x00000001;

    public StationViewModel(StationSettings settings, Dispatcher dispatcher)
    {
        DeviceCatalog.MigrateStation(settings);
        Settings = settings;
        _dispatcher = dispatcher;
        foreach (var device in settings.Devices!) Devices.Add(new SharedDeviceViewModel(this, device));
        _selected = Devices.FirstOrDefault();
        LoadUsers();
        RefreshPorts();
        RefreshAudio();
        StartStopCommand = new RelayCommand(() =>
        {
            if (IsRunning) Stop();
            else Start();
        });
        EmergencyCommand = new RelayCommand(EmergencyStop);
        AddCommand = new RelayCommand(_ => Add(KindToAdd.Kind), _ => !IsRunning);
        RemoveCommand = new RelayCommand(_ => RemoveSelected(), _ => !IsRunning && Selected != null);
        _refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Refresh(), dispatcher);
        // Nelle immagini di controllo si mostra un indirizzo di esempio, non quelli del computer.
        Addresses = Store.ReadOnly ? L.T("10.8.0.2  (VPN di esempio)") : FindAddresses();
    }

    public static StationSettings LoadSettings() => Store.Load<StationSettings>(SettingsFile) ?? new StationSettings();

    private ProgramViewModel? _program;

    /// <summary>Lingua, aggiornamenti e licenza.</summary>
    public ProgramViewModel Program
    {
        get => _program ??= new ProgramViewModel(new Preferences());
        set
        {
            _program = value;
            value.IsStation = true;
            // Mai interrompere chi sta usando la stazione.
            value.Blocked = () => _host?.ClientAddress != null ? L.T("Qualcuno è collegato alla stazione: l'aggiornamento aspetta.")
                : _host?.Shares.Any(s => s.IsTransmitting) == true ? L.T("Una radio sta trasmettendo: l'aggiornamento aspetta.") : null;
            Raise();
        }
    }

    public StationSettings Settings { get; }
    public ICommand StartStopCommand { get; }
    public ICommand EmergencyCommand { get; }
    public ICommand AddCommand { get; }
    public ICommand RemoveCommand { get; }
    public ObservableCollection<string> Events { get; } = new();
    public ObservableCollection<SharedDeviceViewModel> Devices { get; } = new();
    /// <summary>Spento nelle prove automatiche e nelle immagini di controllo: non apre schede audio.</summary>
    public bool AudioEnabled { get; set; } = true;
    /// <summary>La vista decide come chiedere conferma.</summary>
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;
    public StationHost? Host => _host;
    public string Addresses { get; }
    public IReadOnlyList<DeviceKindInfo> Kinds => DeviceCatalog.SharableKinds;

    public DeviceKindInfo KindToAdd { get => _kindToAdd; set { if (value != null) Set(ref _kindToAdd, value); } }

    public SharedDeviceViewModel? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) { Raise(nameof(HasSelection)); CommandManager.InvalidateRequerySuggested(); } }
    }

    public bool HasSelection => _selected != null;
    public bool HasNoDevices => Devices.Count == 0;
    public bool IsRunning => _host != null;
    public bool IsStopped => _host == null;
    public string StartStopText => IsRunning ? L.T("Ferma la stazione") : L.T("Avvia la stazione");

    public string Message { get => _message; private set => Set(ref _message, value); }
    public string ClientText { get => _clientText; private set => Set(ref _clientText, value); }

    // ---------- Elenco degli apparati ----------

    public SharedDeviceViewModel Add(DeviceKind kind)
    {
        var settings = DeviceCatalog.CreateShared(kind, Settings.Devices!);
        Settings.Devices!.Add(settings);
        var device = new SharedDeviceViewModel(this, settings);
        Devices.Add(device);
        RefreshPorts();
        RefreshAudio();
        Selected = device;
        Raise(nameof(HasNoDevices));
        Save();
        return device;
    }

    public void RemoveSelected()
    {
        if (IsRunning || Selected is not { } device) return;
        if (!Confirm(L.T("Togliere l'apparato?"), L.F($"«{device.Name}» non sarà più condiviso."))) return;
        var index = Devices.IndexOf(device);
        Devices.Remove(device);
        Settings.Devices!.Remove(device.Settings);
        Selected = Devices.Count == 0 ? null : Devices[Math.Min(index, Devices.Count - 1)];
        Raise(nameof(HasNoDevices));
        Save();
    }

    public void RefreshPorts()
    {
        string[] names = SerialTransport.AvailablePorts();
        if (Store.ReadOnly) names = Array.Empty<string>();
        foreach (var device in Devices) device.RefreshPorts(names);
    }

    public void RefreshAudio()
    {
        if (!AudioEnabled || Store.ReadOnly) return;
        var inputs = RadioAudio.Inputs();
        var outputs = RadioAudio.Outputs();
        foreach (var device in Devices) device.RefreshAudio(inputs, outputs);
    }

    public string TcpPortText
    {
        get => Settings.TcpPort.ToString();
        set
        {
            if (int.TryParse(value, out var port) && port is > 0 and <= 65535) Settings.TcpPort = port;
            Raise();
        }
    }

    public int[] TimeoutChoices { get; } = { 30, 60, 120, 180, 300, 600 };

    private static string FindAddresses()
    {
        try
        {
            var found = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && RemoteProtocol.IsPrivate(a.Address) &&
                                !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    .Select(a => $"{a.Address}  ({n.Name})"))
                .ToList();
            return found.Count == 0 ? L.T("nessun indirizzo di rete trovato") : string.Join(Environment.NewLine, found);
        }
        catch (NetworkInformationException) { return L.T("non disponibile"); }
    }

    // ---------- Avvio e arresto ----------

    /// <summary>Il primo problema nelle impostazioni, o null.</summary>
    private string? Problem()
    {
        if (UserProblem() is { } userProblem) return userProblem;
        if (Devices.Count == 0) return L.T("Aggiungi almeno un apparato da condividere.");
        foreach (var device in Devices)
            if (device.Settings.Port.Length == 0)
                return L.F($"«{device.Name}»: scegli la porta COM (oppure «Simulato»).");
        var twice = Devices.Where(d => d.Settings.Port != SharedDeviceViewModel.Simulated)
            .GroupBy(d => d.Settings.Port, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (twice != null) return L.F($"{twice.Key} è assegnata a «{string.Join("» e «", twice.Select(d => d.Name))}»: ogni apparato ha la sua porta.");
        foreach (var radio in Devices.Where(d => d.IsYaesu && d.Settings.PttPort is not ("" or "off")))
            if (Devices.FirstOrDefault(d => d.Settings.Port.Equals(radio.Settings.PttPort, StringComparison.OrdinalIgnoreCase)) is { } other)
                return L.F($"La porta {radio.Settings.PttPort} del PTT di «{radio.Name}» è già assegnata a «{other.Name}».");
        if (AudioEnabled)
        {
            var radios = Devices.Where(d => d.IsRadio && d.Settings.Port != SharedDeviceViewModel.Simulated).ToList();
            foreach (var pick in new Func<SharedDeviceViewModel, AudioDevice?>[] { d => d.AudioInput, d => d.AudioOutput })
            {
                var shared = radios.Where(d => pick(d) != null).GroupBy(d => pick(d)!.Name).FirstOrDefault(g => g.Count() > 1);
                if (shared != null) return L.F($"La stessa scheda audio è assegnata a «{string.Join("» e «", shared.Select(d => d.Name))}».");
            }
        }
        return null;
    }

    private StationShare CreateShare(SharedDeviceViewModel device)
    {
        var settings = device.Settings;
        var simulated = settings.Port == SharedDeviceViewModel.Simulated;
        var timeout = Settings.TxTimeoutSeconds;
        switch (settings.Kind)
        {
            case DeviceKind.Ft991a:
                var fake = simulated ? new SimulatedFt991() : null;
                return new YaesuShare(settings.Id, settings.Name,
                    (ITextLink?)fake ?? new SerialLine(settings.Port, settings.Baud, System.IO.Ports.StopBits.Two, settings.Rts),
                    settings.AllowTransmit, timeout,
                    pttLine: fake != null ? new SimulatedPttLine(fake) : YaesuStandardPort.LineFor(settings.PttPort, settings.Port),
                    autoUsbAudio: settings.AutoUsbAudio);
            case DeviceKind.Rotator:
                return new RotorShare(settings.Id, settings.Name,
                    simulated ? new SimulatedRotator() : new SerialLine(settings.Port, settings.Baud, System.IO.Ports.StopBits.One, false));
            case DeviceKind.Ultrabeam:
                return new AntennaShare(settings.Id, settings.Name, simulated
                    ? () => new SimulatedUltrabeam()
                    : () => new SerialTransport(settings.Port, UltrabeamProtocol.BaudRate, raiseLines: true));
            default:
                var profile = RadioProfile.For(settings.Kind);
                return new IcomShare(settings.Id, settings.Kind, settings.Name, (byte)settings.CivAddress, simulated
                    ? () => new SimulatedRadio(profile)
                    : () => new SerialTransport(settings.Port, settings.Baud), settings.AllowTransmit, timeout);
        }
    }

    public void Start()
    {
        if (_host != null) return;
        if (Problem() is { } problem)
        {
            Message = problem;
            return;
        }
        var shares = Devices.Select(d => (Device: d, Share: CreateShare(d))).ToList();
        StationHost host;
        IReadOnlyList<string> closed;
        try
        {
            host = new StationHost(new StationOptions
            {
                Shares = shares.Select(s => s.Share).ToList(), Users = Accounts(), Port = Settings.TcpPort,
            });
            host.Log += line => _dispatcher.BeginInvoke(() => AddEvent(line));
            closed = host.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or SocketException)
        {
            foreach (var (_, share) in shares) share.Dispose();
            Message = ex is SocketException
                ? L.F($"La porta di rete {Settings.TcpPort} è già usata (un'altra stazione aperta?). {ex.Message}")
                : L.T("Avvio non riuscito: ") + ex.Message;
            AddEvent(Message);
            return;
        }
        _host = host;

        var silent = new List<string>();
        foreach (var (device, share) in shares)
        {
            var simulated = device.Settings.Port == SharedDeviceViewModel.Simulated;
            if (!device.IsRadio) continue;
            if (simulated)
            {
                _extras.Add(new DemoAudio(share.SendAudio));
                continue;
            }
            if (!AudioEnabled) continue;
            var codec = RadioCodec.Start(share, device.AudioInput, device.AudioOutput, device.Settings.FromRadioLevel,
                device.Settings.ToRadioLevel, out var reason);
            if (codec != null)
            {
                device.Codec = codec;
                _extras.Add(codec);
            }
            else
            {
                silent.Add(device.Name);
                AddEvent(L.F($"{device.Name}: senza audio ({reason})"));
            }
        }

        // Il PC non va in sospensione finché la stazione è attiva (vale solo per questo programma).
        SetThreadExecutionState(Continuous | SystemRequired);
        var warnings = new List<string>();
        if (closed.Count > 0) warnings.Add(L.T("Non si apre: ") + string.Join("; ", closed) + L.T(" Si riprova da soli."));
        if (silent.Count > 0) warnings.Add(L.F($"Senza audio: {string.Join(", ", silent)}. Scegli le schede audio, poi ferma e riavvia."));
        Message = warnings.Count > 0 ? L.T("Stazione attiva. ") + string.Join(" ", warnings)
            : L.T("Stazione attiva. Nella stazione base aggiungi gli apparati con l'indirizzo VPN di questo PC, un utente e la sua password.");
        Save();
        RaiseRunning();
        Refresh();
    }

    public void Stop()
    {
        if (_host == null) return;
        var host = _host;
        _host = null;
        // Prima radio in ricezione e rotori fermi, poi si chiude tutto.
        host.Dispose();
        foreach (var extra in _extras) extra.Dispose();
        _extras.Clear();
        foreach (var device in Devices) device.Codec = null;
        SetThreadExecutionState(Continuous);
        Message = L.T("Stazione ferma.");
        AddEvent(L.T("Stazione fermata."));
        RaiseRunning();
        Refresh();
    }

    public void EmergencyStop()
    {
        _host?.EmergencyStop();
        if (_host != null) AddEvent(L.T("STOP premuto sul PC della stazione."));
    }

    private void RaiseRunning()
    {
        Raise(nameof(IsRunning));
        Raise(nameof(IsStopped));
        Raise(nameof(StartStopText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void Refresh()
    {
        var shares = _host?.Shares.ToDictionary(s => s.Id);
        foreach (var device in Devices)
        {
            if (shares == null || !shares.TryGetValue(device.Settings.Id, out var share))
            {
                device.StateText = L.T("Fermo");
                device.IsTransmitting = device.InUse = false;
                continue;
            }
            device.StateText = share.StatusText;
            device.IsTransmitting = share.IsTransmitting;
            device.InUse = share.Sessions.Count > 0;
        }
        var connected = _host?.Connected;
        ClientText = _host == null ? L.T("Stazione ferma")
            : connected is { Count: > 0 }
                ? L.F($"Collegati: {ConnectedText(connected)} · apparati in uso: {Devices.Count(d => d.InUse)} di {Devices.Count}")
                : L.F($"In attesa sulla porta {_host.Port}");
    }

    /// <summary>Una riga nel registro della stazione scritta da fuori (per esempio l'esito dei controlli degli aggiornamenti).</summary>
    public void RecordEvent(string line) => AddEvent(line);

    private void AddEvent(string line)
    {
        var text = $"{DateTime.Now:HH:mm:ss}  {line}";
        Events.Insert(0, text);
        while (Events.Count > LogLimit) Events.RemoveAt(Events.Count - 1);
        if (Store.ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Store.Folder);
            var path = Path.Combine(Store.Folder, "stazione.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, path + ".vecchio", true);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd} {text}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Per le immagini di controllo: una stazione tutta simulata su una porta libera.</summary>
    public void StartDemo()
    {
        foreach (var kind in new[] { DeviceKind.Ft991a, DeviceKind.Ic7300, DeviceKind.Ultrabeam, DeviceKind.Rotator })
            Add(kind).Settings.Port = SharedDeviceViewModel.Simulated;
        RefreshPorts();
        Selected = Devices[0];
        Settings.TcpPort = 0;
        SetPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(12)));
        Start();
        Settings.TcpPort = RemoteProtocol.DefaultPort;
        Raise(nameof(TcpPortText));
    }

    public void Save() => Store.Save(SettingsFile, Settings);

    public void Dispose()
    {
        _refresh.Stop();
        _program?.Dispose();
        Stop();
        Save();
    }
}
