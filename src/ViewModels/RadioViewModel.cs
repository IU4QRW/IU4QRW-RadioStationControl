using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Sim;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

public enum LinkState { Off, Waiting, Online }

/// <summary>Tutto ciò che riguarda una radio: collegamento, stato, comandi.</summary>
public sealed partial class RadioViewModel : ObservableObject, IDeviceViewModel, IAntennaRadio, IHasCatPorts, IPcAudio, IAutoMuteDevice, IRotorAssociated
{
    private readonly Dispatcher _dispatcher;
    private readonly AppSettings _app;
    private CivClient? _client;
    private LinkState _linkState;
    private string _status = L.T("Non collegata");
    private bool _isDemo;
    private PortOption? _selectedPort;
    private int _baudRate;
    private string _addressText = "";
    private ScopeLine? _pendingLine;
    private int _lineQueued;

    public RadioViewModel(RadioProfile profile, RadioSettings settings, AppSettings app, Dispatcher dispatcher, DeviceSettings? device = null)
    {
        Profile = profile;
        Settings = settings;
        // Senza un dispositivo (nelle prove) valgono nome e file di dati del modello.
        Device = device ?? new DeviceSettings
        {
            Id = profile.Id, Name = profile.Name, DataKey = profile.Id, Radio = settings,
            Kind = profile.Id switch
            {
                "ic9700" => DeviceKind.Ic9700, "ic7300" => DeviceKind.Ic7300Mk2, "ic705" => DeviceKind.Ic705, "ic7760" => DeviceKind.Ic7760, _ => DeviceKind.Ic7300,
            },
        };
        Station = new StationTarget(settings, Device.Kind);
        if (!profile.HasLan && settings.Port == LanPort) settings.Port = "";
        _app = app;
        _dispatcher = dispatcher;
        Recording = new RecordingControl(() => settings.RecordAuto, v => settings.RecordAuto = v,
            () => settings.RecordThreshold, v => settings.RecordThreshold = v, dispatcher);
        if (settings.Model != profile.Name)
        {
            // Impostazioni salvate per un altro modello (es. il vecchio IC-7300): l'indirizzo cambia.
            settings.Model = profile.Name;
            settings.Address = profile.DefaultAddress;
        }
        if (settings.Address is <= 0 or > 0xDF) settings.Address = profile.DefaultAddress;
        _addressText = settings.Address.ToString("X2");
        _baudRate = settings.BaudRate;

        CreateParameters();
        CreateOperatingItems();
        CreateMemories();
        CreateCommands();
        CreateCat();
        CreateDigital();
        RefreshPorts();
        ResetToDefaults();
    }

    /// <summary>Registrazione automatica dell'audio ricevuto.</summary>
    public RecordingControl Recording { get; }
    /// <summary>Lo squelch della radio detto da lei (15 01): null finché non si sa.</summary>
    private bool? _squelchOpen;
    public bool? SquelchOpen => _squelchOpen;
    public RadioProfile Profile { get; }
    public RadioSettings Settings { get; }
    public DeviceSettings Device { get; }
    /// <summary>Il nome della scheda: con due radio uguali è ciò che le distingue.</summary>
    public string Name => Device.Name.Length > 0 ? Device.Name : Profile.Name;
    public string TabName => Name;
    public string Subtitle => Profile.Subtitle;
    public bool IsOnline => LinkState == LinkState.Online;

    /// <summary>Vero se la porta COM è assegnata a un altro dispositivo: «Rileva» non la prova.</summary>
    public Func<string, bool> PortUsedElsewhere { get; set; } = _ => false;

    public IEnumerable<string> ComPorts =>
        new[] { Settings.Port is LanPort or RemotePort ? "" : Settings.Port }
            .Concat(CatPorts.SelectMany(c => new[] { c.Settings.Port, c.Settings.ProgramPort }))
            .Where(p => p.Length > 0);

    public void RaiseName()
    {
        Raise(nameof(Name));
        Raise(nameof(TabName));
        Raise(nameof(HelpText));
        Raise(nameof(CatHelpText));
    }

    public void ConnectAtStartup()
    {
        Digital.Resume();
        if (Settings.AutoConnect) Connect();
    }

    public void ToggleTransmit() => SetTransmit(!IsTransmitting);

    /// <summary>STOP: ricezione, niente CW, voce, VOX acceso da qui o PTT dei programmi.</summary>
    public void StopAll()
    {
        SuspendCatPtt();
        StopRemoteVox();
        StopCwCommand.Execute(null);
        VoiceTxCommand.Execute("0");
        SetTransmit(false);
    }

    /// <summary>Riga dello scope pronta da disegnare (sul thread dell'interfaccia).</summary>
    public event Action<ScopeLine>? ScopeLineArrived;

    /// <summary>La vista decide come chiedere conferma all'utente.</summary>
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;

    // ---------- Collegamento ----------

    public ObservableCollection<PortOption> Ports { get; } = new();
    public int[] BaudRates { get; } = { 115200, 57600, 38400, 19200, 9600, 4800 };

    public PortOption? SelectedPort
    {
        get => _selectedPort;
        set
        {
            if (value == null || !Set(ref _selectedPort, value)) return;
            Settings.Port = value.Port;
            RaisePortKind();
        }
    }

    public int BaudRate
    {
        get => _baudRate;
        set
        {
            if (Set(ref _baudRate, value)) Settings.BaudRate = value;
        }
    }

    public string AddressText
    {
        get => _addressText;
        set
        {
            var text = (value ?? "").Trim().TrimEnd('h', 'H');
            if (int.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var address) && address is > 0 and <= 0xDF)
            {
                Settings.Address = address;
                Set(ref _addressText, address.ToString("X2"));
            }
            else Raise();
        }
    }

    public LinkState LinkState
    {
        get => _linkState;
        private set
        {
            if (!Set(ref _linkState, value)) return;
            Raise(nameof(IsOpen));
            Raise(nameof(IsClosed));
            Raise(nameof(ConnectText));
            Raise(nameof(BadgeText));
        }
    }

    public bool IsOpen => _client != null;
    public bool IsClosed => _client == null && !IsConnecting;
    public string ConnectText => IsConnecting ? L.T("Annulla") : IsOpen ? L.T("Scollega") : L.T("Collega");

    private void RaisePortKind()
    {
        Raise(nameof(IsLanSelected));
        Raise(nameof(IsRemoteSelected));
        Raise(nameof(IsSerialSelected));
        Raise(nameof(HasNetworkAudio));
        Raise(nameof(IsComSelected));
        Raise(nameof(HasPcmAudio));
        Raise(nameof(HasAudioMenu));
        if (HasPcmAudio && AudioEnabled && AudioOutputs.Count == 0) RefreshAudioDevices();
        if (IsComSelected && AudioEnabled && RadioInputs.Count == 0) RefreshRadioAudio();
    }

    public bool IsDemo
    {
        get => _isDemo;
        private set
        {
            if (Set(ref _isDemo, value)) Raise(nameof(BadgeText));
        }
    }

    public string BadgeText => !IsOpen ? IsConnecting ? L.T("IN ATTESA") : L.T("SCOLLEGATA")
        : IsDemo ? "DEMO" : LinkState != LinkState.Online ? L.T("IN ATTESA") : _lan != null || _remote != null ? L.T("IN RETE") : L.T("ONLINE");

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public void RefreshPorts()
    {
        var wanted = Settings.Port;
        Ports.Clear();
        Ports.Add(new PortOption(L.T("Simulatore (demo)"), ""));
        // L'IC-705 non ha la presa di rete: va in Wi-Fi.
        if (Profile.HasLan) Ports.Add(new PortOption(Profile.PortableSupply ? L.T("Rete (Wi-Fi)") : L.T("Rete (cavo LAN)"), LanPort));
        Ports.Add(new PortOption(L.T("Stazione remota (VPN)"), RemotePort));
        foreach (var port in SerialTransport.AvailablePorts()) Ports.Add(new PortOption(port, port));
        if (wanted.Length > 0 && Ports.All(p => p.Port != wanted))
            Ports.Add(new PortOption(wanted + " (assente)", wanted));
        _selectedPort = Ports.First(p => p.Port == wanted);
        Raise(nameof(SelectedPort));
        RaisePortKind();
    }

    public void Connect()
    {
        if (IsOpen || IsConnecting) return;
        var port = Settings.Port;
        if (port == LanPort)
        {
            _ = ConnectLanAsync();
            return;
        }
        if (port == RemotePort)
        {
            _ = ConnectRemoteAsync();
            return;
        }
        ICivTransport? transport = null;
        CivClient? client = null;
        try
        {
            transport = port.Length == 0 ? new SimulatedRadio(Profile) : new SerialTransport(port, Settings.BaudRate);
            client = new CivClient(transport, (byte)Settings.Address);
            HookClient(client);
            client.Start();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            client?.Dispose();
            if (client == null) transport?.Dispose();
            Status = ex is UnauthorizedAccessException
                ? L.F($"{port} è già usata da un altro programma (o dall'altra scheda).")
                : L.F($"Impossibile aprire {port}: {ex.Message}");
            return;
        }

        IsDemo = port.Length == 0;
        AttachClient(client, transport.Description);
        client.NextPoll = NextPoll;
        client.Post(new byte[] { 0x19, 0x00 });
        // Con il cavo USB la radio ha la sua scheda audio: altoparlanti e microfono del PC come in rete.
        StartUsbAudio();
    }

    private void AttachClient(CivClient client, string description)
    {
        _client = client;
        LinkState = LinkState.Waiting;
        RaiseConnectionState();
        Status = L.F($"{description}: in attesa della radio (indirizzo {Settings.Address:X2}h)…");
    }

    private void HookClient(CivClient client)
    {
        client.FrameReceived += frame => OnUi(client, () => HandleFrame(frame));
        client.LinkChanged += alive => OnUi(client, () => HandleLink(alive));
        client.Failed += message => OnUi(client, () =>
        {
            Disconnect();
            Status = message;
        });
        client.Traffic += (sent, bytes) => LogTraffic(client, sent, bytes);
        client.ScopeReceived += line =>
        {
            _pendingLine = line;
            // Una sola richiesta di disegno in coda: se l'interfaccia è occupata si salta una riga.
            if (Interlocked.Exchange(ref _lineQueued, 1) == 1) return;
            _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                Interlocked.Exchange(ref _lineQueued, 0);
                var latest = _pendingLine;
                if (latest != null && ReferenceEquals(client, _client)) HandleScopeLine(latest);
            });
        };
    }

    private void OnUi(CivClient source, Action action) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(source, _client)) action();
        });

    private void HandleLink(bool alive)
    {
        if (alive)
        {
            LinkState = LinkState.Online;
            Status = IsDemo
                ? L.T("Modalità demo: radio simulata, nessun segnale viene trasmesso.")
                : _lan != null ? LanStatus()
                : _remote != null ? RemoteStatus()
                : L.F($"Collegata su {Settings.Port} a {Settings.BaudRate} baud.");
            Raise(nameof(BadgeText));
            InitialSync();
            CheckAudioMenuOnce();
        }
        else
        {
            LinkState = LinkState.Waiting;
            Status = L.T("La radio non risponde: è accesa? Controlla porta, baud e indirizzo CI-V.");
            SetTransmitState(false);
        }
    }

    private void InitialSync()
    {
        var client = _client;
        if (client == null) return;
        if (Profile.HasDualReceiver)
        {
            client.Post(new byte[] { 0x07, 0xD2 });
            client.Post(new byte[] { 0x27, 0x12, (byte)ActiveReceiver });
        }
        // Accende lo scope e chiede alla radio di inviarne i dati (serve 115200 baud via USB).
        if (ScopeEnabled)
        {
            client.Post(new byte[] { 0x27, 0x10, 0x01 });
            client.Post(new byte[] { 0x27, 0x11, 0x01 });
        }
        foreach (var body in new[]
                 {
                     new byte[] { 0x03 }, new byte[] { 0x04 }, new byte[] { 0x25, 0x01 }, new byte[] { 0x26, 0x01 },
                     new byte[] { 0x1A, 0x06 }, new byte[] { 0x0F }, new byte[] { 0x1C, 0x00 },
                 })
            client.Post(body);
        if (Profile.HasDuplex) client.Post(new byte[] { 0x0C });
        foreach (var parameter in ActiveParameters().Where(p => p.Readable))
            client.Post(parameter.Prefix);
    }

    public void Disconnect()
    {
        CancelConnecting();
        Station.SetRemote(false, "");
        var client = _client;
        if (client == null) return;
        CancelMemoryTask();
        if (IsTransmitting) client.Post(new byte[] { 0x1C, 0x00, 0x00 });
        if (LinkState == LinkState.Online)
        {
            client.Post(new byte[] { 0x27, 0x11, 0x00 });
            RestoreAudioMenu();
            RestoreRadioMicrophone();
        }
        client.Flush(600);
        _audioMenuChecked = false;
        AudioMenuStatus = "";
        _client = null;
        StopAudio();
        client.Dispose();
        _lan = null;
        _remote = null;
        SetTransmitState(false);
        IsDemo = false;
        LinkState = LinkState.Off;
        RaiseConnectionState();
        ClearMeters();
        Status = L.T("Non collegata");
    }

    /// <summary>Cerca la radio sulle porte libere chiedendo l'identificativo (19 00). Non trasmette.</summary>
    private async Task DetectAsync()
    {
        if (!IsSerialSelected)
        {
            Status = L.T("«Rileva» cerca solo le porte USB di questo PC. Per la rete o la stazione remota compila i campi, poi Collega.");
            return;
        }
        if (IsOpen) Disconnect();
        var ports = SerialTransport.AvailablePorts().Where(p => !PortUsedElsewhere(p)).ToArray();
        // Prima l'indirizzo scritto nella casella, poi quello previsto e gli eventuali alternativi.
        var addresses = new[] { (byte)Settings.Address, Profile.DefaultAddress }
            .Concat(Profile.AlternateAddresses).Distinct().ToArray();
        foreach (var port in ports)
        {
            foreach (var (baud, address) in new[] { Settings.BaudRate, 115200, 19200, 9600 }.Distinct()
                         .SelectMany(b => addresses.Select(a => (b, a))))
            {
                Status = L.F($"Cerco {Profile.Name} su {port} a {baud} baud (indirizzo {address:X2}h)…");
                var found = await Task.Run(async () =>
                {
                    try
                    {
                        using var client = new CivClient(new SerialTransport(port, baud), address);
                        client.Start();
                        var reply = await client.RequestAsync(new byte[] { 0x19, 0x00 }, 350);
                        return reply != null && !reply.IsNg;
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                    {
                        return false;
                    }
                });
                if (!found) continue;
                Settings.Port = port;
                BaudRate = baud;
                AddressText = address.ToString("X2");
                RefreshPorts();
                Connect();
                return;
            }
        }
        Status = ports.Length == 0
            ? L.T("Nessuna porta COM trovata: collega il cavo USB e installa il driver USB Icom.")
            : L.F($"{Profile.Name} non trovata. Controlla che sia accesa e le impostazioni CI-V (pulsante ?).");
    }

    /// <summary>
    /// Prima di 18 01 serve una lunga serie di FE. A 115200 se ne inviano 180 per queste radio;
    /// per le velocità più basse si usano i valori della guida Icom.
    /// </summary>
    public static byte[] PowerOnBytes(int baudRate, byte address)
    {
        var count = baudRate switch { 115200 => 180, 57600 => 75, 38400 => 50, 19200 => 25, 9600 => 13, _ => 7 };
        return Enumerable.Repeat(CivFrame.Preamble, count)
            .Concat(CivFrame.Build(address, CivFrame.DefaultController, new byte[] { 0x18, 0x01 }))
            .ToArray();
    }

    private void PowerOn()
    {
        if (_client == null) return;
        // In rete non serve la sequenza di risveglio della porta seriale.
        if (_lan != null) _client.Post(new byte[] { 0x18, 0x01 });
        else _client.WriteRaw(PowerOnBytes(Settings.BaudRate, (byte)Settings.Address));
        Status = L.T("Comando di accensione inviato…");
    }

    private void PowerOff()
    {
        if (_client == null || !Confirm(L.T("Spegnere la radio?"), L.F($"Verrà inviato il comando di spegnimento a {Profile.Name}."))) return;
        SetTransmit(false);
        _client.Post(new byte[] { 0x18, 0x00 });
        Status = L.T("Comando di spegnimento inviato.");
    }

    /// <summary>Chiudendo il programma la radio viene spenta (di base no).</summary>
    public bool PowerOffOnExit
    {
        get => Settings.PowerOffOnExit;
        set
        {
            Settings.PowerOffOnExit = value;
            Raise();
        }
    }

    /// <summary>
    /// Alla chiusura: spegne la radio senza chiedere (la persona ha scelto l'opzione) e aspetta che il comando sia partito.
    /// Falso se la radio non è collegata.
    /// </summary>
    public async Task<bool> PowerOffForExitAsync()
    {
        var client = _client;
        if (client == null || LinkState != LinkState.Online) return false;
        SetTransmit(false);
        // Prima il menu audio com'era, poi lo spegnimento: a radio spenta i comandi non arrivano.
        RestoreAudioMenu();
        RestoreRadioMicrophone();
        client.Post(new byte[] { 0x18, 0x00 });
        Status = L.T("Chiusura del programma: spegnimento della radio.");
        await Task.Run(() => client.Flush(1500));
        return true;
    }

    private void SendCommand(byte[] body, string? key = null) => _client?.Post(body, key);

    private void Send(params byte[] body) => _client?.Post(body);

    private void HandleScopeLine(ScopeLine line)
    {
        if (Profile.HasDualReceiver && line.Receiver != ActiveReceiver) return;
        UpdateScopeInfo(line);
        ScopeLineArrived?.Invoke(line);
    }

    public ICommand ConnectCommand { get; private set; } = null!;
    public ICommand RefreshPortsCommand { get; private set; } = null!;
    public ICommand DetectCommand { get; private set; } = null!;
    public ICommand PowerOnCommand { get; private set; } = null!;
    public ICommand PowerOffCommand { get; private set; } = null!;

    public void Dispose()
    {
        Digital.Dispose();
        Cat.StopAllCatPorts();
        Disconnect();
        Recording.Dispose();
        SaveMemories();
    }
}
