using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Antenna;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

public sealed record AntennaRadioChoice(string Key, string Label);

/// <summary>
/// L'antenna dinamica Ultrabeam: la centralina riceve dall'app la frequenza (di una delle radio configurate
/// o scelta a mano) e regola la lunghezza degli elementi.
/// </summary>
public sealed class AntennaViewModel : ObservableObject, IDeviceViewModel
{
    public const string NotUsed = "no";
    public const string Simulator = "";
    /// <summary>La centralina è collegata a una stazione remota.</summary>
    public const string RemotePort = "STAZIONE";
    private const int RemoteReplyTimeoutMs = 700;
    /// <summary>Dopo 38 richieste di stato senza risposta il collegamento è perso.</summary>
    private const int LinkTimeoutMs = 38 * UltrabeamClient.PollIntervalMs;
    /// <summary>Un comando di movimento richiede uno stato recente.</summary>
    private const int FreshStatusMs = 2000;
    /// <summary>Dopo un comando i motori possono non risultare subito in movimento: la TX resta bloccata.</summary>
    private const int StartGraceMs = 1500;
    /// <summary>Oltre questo tempo senza conferma di arresto il blocco si toglie, con un avviso.</summary>
    private const int LongestMoveMs = 120_000;

    private readonly Dispatcher _dispatcher;
    private readonly Func<IReadOnlyList<AntennaRadio>> _radios;
    private readonly DispatcherTimer _timer;
    private UltrabeamClient? _client;
    private AntennaStatus? _status;
    private long _statusAt;
    private bool _linked;
    private bool _movePending;
    private long _commandAt;
    private bool _wasBusy;
    private bool _forcedReceive;
    private int _radioKHz;
    private long _radioStableSince;
    private int _lastFollowTarget;
    private bool _mayExtend;
    private string _message = L.T("Scegli la porta della centralina e premi «Collega».");
    private string _radioInfo = "";
    private PortOption? _selectedPort;

    public AntennaViewModel(AntennaSettings settings, Dispatcher dispatcher, Func<IReadOnlyList<AntennaRadio>> radios,
        DeviceSettings? device = null)
    {
        Settings = settings;
        _dispatcher = dispatcher;
        _radios = radios;
        Device = device ?? new DeviceSettings { Id = "antenna", Kind = DeviceKind.Ultrabeam, Name = L.T("Antenna"), Antenna = settings };
        Station = new StationTarget(settings, DeviceKind.Ultrabeam);
        TransportFactory = port => port switch
        {
            Simulator => new SimulatedUltrabeam(),
            RemotePort => new Remote.RemoteStationTransport(Settings.StationHost, Settings.StationPort, Station.GetPassword(),
                Settings.StationDevice, DeviceKind.Ultrabeam, BaseId(), Station.User),
            _ => new SerialTransport(port, UltrabeamProtocol.BaudRate, raiseLines: true),
        };

        foreach (var (name, kHz) in UltrabeamProtocol.Bands) BandItems.Add(new SelectableItem(name, kHz));
        DirectionItems.Add(new SelectableItem(L.T("Normale"), AntennaDirection.Normal));
        DirectionItems.Add(new SelectableItem("180°", AntennaDirection.Reverse));
        DirectionItems.Add(new SelectableItem(L.T("Bidirezionale"), AntennaDirection.Bidirectional));

        ConnectCommand = new RelayCommand(() =>
        {
            if (IsOpen || _pending != null) Disconnect();
            else Connect();
        });
        // Il clic accende da solo il pulsante: lo si riallinea subito allo stato vero dell'antenna.
        BandCommand = new RelayCommand(p => { RefreshSelections(); _ = SelectBandAsync((int)((SelectableItem)p!).Value); });
        StepUpCommand = new RelayCommand(() => _ = StepAsync(UltrabeamProtocol.ManualStepKHz));
        StepDownCommand = new RelayCommand(() => _ = StepAsync(-UltrabeamProtocol.ManualStepKHz));
        DirectionCommand = new RelayCommand(p => { RefreshSelections(); _ = SetDirectionAsync((AntennaDirection)((SelectableItem)p!).Value); });
        RetractCommand = new RelayCommand(() => _ = RetractAsync());
        GoToRadioCommand = new RelayCommand(() => _ = GoToRadioAsync());

        RefreshPorts();
        RefreshSelections();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Tick(), dispatcher);
        _timer.Start();
    }

    public AntennaSettings Settings { get; }

    /// <summary>Vero se la porta è già usata da una radio o da una porta CAT.</summary>
    public Func<string, bool> IsPortInUse { get; set; } = _ => false;
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;
    /// <summary>Come si apre la porta; le prove automatiche usano una centralina finta.</summary>
    public Func<string, ICivTransport> TransportFactory { get; set; }
    /// <summary>L'identificativo di questa stazione base.</summary>
    public Func<string> BaseId { get; set; } = () => "";
    public StationTarget Station { get; }
    public bool IsRemoteSelected => Settings.Port == RemotePort;
    /// <summary>Quanto la frequenza della radio deve restare ferma prima di muovere l'antenna.</summary>
    public int SettleMilliseconds { get; set; } = 1500;

    public ObservableCollection<PortOption> Ports { get; } = new();
    public ObservableCollection<SelectableItem> BandItems { get; } = new();
    public ObservableCollection<SelectableItem> DirectionItems { get; } = new();
    public ObservableCollection<string> Events { get; } = new();

    public AntennaRadioChoice[] RadioChoices =>
        _radios().Select(r => new AntennaRadioChoice(r.Id, r.Radio.Name)).Append(new("", L.T("Nessuna (solo a mano)"))).ToArray();

    // ---------- Come dispositivo ----------

    public DeviceSettings Device { get; }
    public string TabName => Device.Name;
    /// <summary>L'antenna non trasmette.</summary>
    public bool IsTransmitting => false;
    /// <summary>Nei motori non esiste un comando di arresto: STOP non muove né ferma l'antenna.</summary>
    public void StopAll() { }
    public void ToggleTransmit() { }
    public void TuneSteps(int steps) { }
    public IEnumerable<string> ComPorts =>
        Settings.Port is NotUsed or Simulator or RemotePort ? Array.Empty<string>() : new[] { Settings.Port };
    public void RaiseName() => Raise(nameof(TabName));

    /// <summary>L'elenco delle radio è cambiato (aggiunte, tolte o rinominate).</summary>
    public void RadiosChanged()
    {
        if (Settings.Radio.Length > 0 && Radio == null)
        {
            Follow = false;
            Settings.Radio = "";
        }
        Raise(nameof(RadioChoices));
        Raise(nameof(RadioKey));
    }

    public int[] StepChoices { get; } = { 1, 5, 10, 25, 50, 100 };

    public ICommand ConnectCommand { get; }
    public ICommand BandCommand { get; }
    public ICommand StepUpCommand { get; }
    public ICommand StepDownCommand { get; }
    public ICommand DirectionCommand { get; }
    public ICommand RetractCommand { get; }
    public ICommand GoToRadioCommand { get; }

    // ---------- Impostazioni ----------

    public PortOption? SelectedPort
    {
        get => _selectedPort;
        set
        {
            if (value == null || !Set(ref _selectedPort, value)) return;
            if (value.Port == Settings.Port) return;
            Disconnect();
            Settings.Port = value.Port;
            Raise(nameof(IsRemoteSelected));
        }
    }

    public void RefreshPorts()
    {
        var wanted = Settings.Port;
        Ports.Clear();
        Ports.Add(new PortOption(L.T("Non usata"), NotUsed));
        Ports.Add(new PortOption(L.T("Simulata (demo)"), Simulator));
        Ports.Add(new PortOption(L.T("Stazione remota (VPN)"), RemotePort));
        foreach (var port in SerialTransport.AvailablePorts()) Ports.Add(new PortOption(port, port));
        if (Ports.All(p => p.Port != wanted)) Ports.Add(new PortOption(wanted + " (assente)", wanted));
        _selectedPort = Ports.First(p => p.Port == wanted);
        Raise(nameof(SelectedPort));
    }

    /// <summary>La radio il cui cavo d'antenna è l'Ultrabeam (null: solo comandi a mano).</summary>
    public IAntennaRadio? Radio => _radios().FirstOrDefault(r => r.Id == Settings.Radio)?.Radio;

    public string RadioKey
    {
        get => Settings.Radio;
        set
        {
            if (value == null || value == Settings.Radio) return;
            // Cambiando radio non si muove nulla da soli: «Segui» va riacceso.
            Follow = false;
            Settings.Radio = value;
            Raise();
        }
    }

    public bool Follow
    {
        get => Settings.Follow;
        set
        {
            if (value && Radio == null)
            {
                Message = L.T("Scegli prima la radio collegata all'antenna.");
                Raise();
                return;
            }
            if (value == Settings.Follow) return;
            Settings.Follow = value;
            // Acceso a mano: è consentito anche estendere un'antenna ritirata.
            _mayExtend = value;
            _lastFollowTarget = 0;
            _radioKHz = 0;
            Raise();
            Log(value ? L.F($"Segue la frequenza di {Radio!.Name}.") : L.T("Non segue più la radio."));
        }
    }

    public int StepKHz
    {
        get => Settings.StepKHz;
        set
        {
            Settings.StepKHz = Math.Max(1, value);
            Raise();
        }
    }

    /// <summary>Chiudendo il programma gli elementi si ritirano (e il programma aspetta che finiscano).</summary>
    public bool RetractOnExit
    {
        get => Settings.RetractOnExit;
        set
        {
            Settings.RetractOnExit = value;
            Raise();
        }
    }

    /// <summary>
    /// Alla chiusura: ritira gli elementi senza chiedere (la persona ha scelto l'opzione) e dice se sono ritirati.
    /// Falso se non si è potuto (centralina non collegata, una radio trasmette) o se non è andata a buon fine.
    /// </summary>
    public async Task<bool> RetractForExitAsync()
    {
        if (!IsLinked) return false;
        if (Status is { Retracted: true, Moving: false }) return true;
        Follow = false;
        return await MoveAsync(UltrabeamProtocol.CommandRetract, Array.Empty<byte>(), L.T("Chiusura del programma: ritiro degli elementi."));
    }

    /// <summary>Vero se gli elementi sono ritirati e fermi.</summary>
    public bool IsRetractedAndStill => IsLinked && !IsBusy && Status is { Retracted: true };

    public bool BlockTransmit
    {
        get => Settings.BlockTransmit;
        set
        {
            Settings.BlockTransmit = value;
            Raise();
        }
    }

    public string MinMHzText
    {
        get => Mhz(Settings.MinKHz);
        set
        {
            if (TryMhz(value, out var kHz) && kHz < Settings.MaxKHz) Settings.MinKHz = kHz;
            Raise();
        }
    }

    public string MaxMHzText
    {
        get => Mhz(Settings.MaxKHz);
        set
        {
            if (TryMhz(value, out var kHz) && kHz > Settings.MinKHz) Settings.MaxKHz = kHz;
            Raise();
        }
    }

    private static string Mhz(int kHz) => (kHz / 1000.0).ToString("0.000", CultureInfo.CurrentCulture);

    private static bool TryMhz(string text, out int kHz)
    {
        var ok = double.TryParse((text ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) &&
                 mhz is > 0 and <= 65;
        kHz = ok ? (int)Math.Round(mhz * 1000) : 0;
        return ok;
    }

    // ---------- Stato ----------

    public bool IsOpen => _client != null;
    public string ConnectText => IsOpen ? L.T("Scollega") : _pending != null ? L.T("Annulla") : L.T("Collega");
    public bool IsLinked => _client != null && _linked;
    public AntennaStatus? Status => IsLinked ? _status : null;

    /// <summary>Gli elementi si muovono, o è appena partito un comando di cui non si conosce ancora l'esito.</summary>
    public bool IsBusy => _client != null && (_movePending || Status?.Moving == true);

    public string FrequencyText => Status is not { } s ? "— — —" : s.Retracted ? L.T("RITIRATA") : Mhz(s.FrequencyKHz) + " MHz";

    public string StateText => !IsOpen ? L.T("Non collegata")
        : !IsLinked ? L.T("In connessione…")
        : IsBusy ? L.T("ELEMENTI IN MOVIMENTO")
        : _status!.Retracted ? L.T("Elementi ritirati") : L.T("Pronta");

    public string BadgeText => !IsOpen ? L.T("SCOLLEGATA") : !IsLinked ? L.T("IN ATTESA") : IsBusy ? L.T("IN MOVIMENTO")
        : _status!.Retracted ? L.T("RITIRATA") : Settings.Port == Simulator ? "DEMO" : L.T("PRONTA");

    public string HeaderText => Status is { Retracted: false } s ? Mhz(s.FrequencyKHz) : "—";

    public string DirectionText => Status?.Direction switch
    {
        AntennaDirection.Reverse => L.T("Direzione: 180° (invertita)"),
        AntennaDirection.Bidirectional => L.T("Direzione: bidirezionale"),
        AntennaDirection.Normal => L.T("Direzione: normale"),
        _ => L.T("Direzione: —"),
    };

    public string VersionText => Status is { } s ? L.F($"Centralina versione {s.VersionMajor}.{s.VersionMinor}{((s.Flags & 0x100) != 0 ? " (personalizzata)" : "")}") : "";

    public string Message
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    public string RadioInfo
    {
        get => _radioInfo;
        private set => Set(ref _radioInfo, value);
    }

    /// <summary>Motivo per cui questa radio ora non deve trasmettere (null se può).</summary>
    public string? TransmitBlockReason(IAntennaRadio radio) =>
        Settings.BlockTransmit && ReferenceEquals(radio, Radio) && IsBusy
            ? L.T("Antenna Ultrabeam in movimento: trasmissione bloccata finché gli elementi non sono fermi.")
            : null;

    private void Log(string text)
    {
        Events.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        while (Events.Count > 100) Events.RemoveAt(Events.Count - 1);
    }

    private void Report(string text)
    {
        Message = text;
        Log(text);
    }

    private void RaiseState()
    {
        foreach (var name in new[]
                 {
                     nameof(IsOpen), nameof(ConnectText), nameof(IsLinked), nameof(IsBusy), nameof(FrequencyText), nameof(StateText),
                     nameof(BadgeText), nameof(HeaderText), nameof(DirectionText), nameof(VersionText),
                 })
            Raise(name);
        RefreshSelections();
    }

    private void RefreshSelections()
    {
        var status = Status;
        foreach (var item in DirectionItems) item.Refresh(status != null && (AntennaDirection)item.Value == status.Direction);
        // Si illumina la banda in cui si trova ora l'antenna.
        var nearest = status is { Retracted: false }
            ? UltrabeamProtocol.Bands.MinBy(b => Math.Abs(b.KHz - status.FrequencyKHz))
            : default;
        foreach (var item in BandItems)
            item.Refresh(nearest.KHz != 0 && (int)item.Value == nearest.KHz && Math.Abs(status!.FrequencyKHz - nearest.KHz) <= 600);
    }

    // ---------- Collegamento ----------

    public void Connect()
    {
        if (IsOpen) return;
        var port = Settings.Port;
        if (port == NotUsed)
        {
            Message = L.T("Scegli la porta della centralina (o «Simulata») e premi «Collega».");
            return;
        }
        if (port == RemotePort)
        {
            _ = ConnectRemoteAsync();
            return;
        }
        if (port != Simulator && IsPortInUse(port))
        {
            Report(L.F($"{port} è già usata da una radio o da una porta CAT: scegli quella della centralina."));
            return;
        }
        UltrabeamClient? client = null;
        try
        {
            client = NewClient(TransportFactory(port), UltrabeamClient.ReplyTimeoutMs);
            client.Open();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            client?.Dispose();
            Report(ex is UnauthorizedAccessException
                ? L.F($"{port} è occupata: chiudi gli altri programmi che la usano (per esempio quello dell'antenna) e riprova.")
                : L.F($"Impossibile aprire {port}: {ex.Message}"));
            return;
        }
        Adopt(client, port == Simulator ? L.T("Centralina simulata: nessuna antenna viene mossa.") : L.F($"{port} aperta: attendo la centralina…"));
    }

    private UltrabeamClient NewClient(ICivTransport transport, int replyTimeoutMs)
    {
        var client = new UltrabeamClient(transport, replyTimeoutMs);
        client.StatusReceived += status => _dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(client, _client)) OnStatus(status);
        });
        client.Failed += message => _dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(client, _client)) return;
            Disconnect();
            Report(message);
        });
        return client;
    }

    private UltrabeamClient? _pending;
    private Remote.RemoteStationTransport? _remoteTransport;

    private void ForgetRemote()
    {
        _remoteTransport = null;
        Station.SetRemote(false, "");
    }

    private async Task ConnectRemoteAsync()
    {
        if (_pending != null || IsOpen) return;
        if (Station.Problem() is { } missing)
        {
            Report(missing);
            return;
        }
        ICivTransport transport = TransportFactory(RemotePort);
        if (transport is Remote.RemoteStationTransport remote)
        {
            remote.Notice += note => _dispatcher.BeginInvoke(() => Report(L.T("Stazione: ") + note));
            // La versione del programma della stazione resta visibile finché si è collegati.
            _remoteTransport = remote;
            remote.Version += version => _dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_remoteTransport, remote)) Station.SetRemote(true, version);
            });
        }
        var client = NewClient(transport, RemoteReplyTimeoutMs);
        _pending = client;
        Report(L.F($"Collegamento alla stazione {Settings.StationHost}…"));
        RaiseState();
        try
        {
            await Task.Run(client.Open);
        }
        catch (Exception ex) when (Remote.StationErrors.IsConnectionProblem(ex))
        {
            client.Dispose();
            if (!ReferenceEquals(_pending, client)) return;
            _pending = null;
            ForgetRemote();
            Report(Remote.StationErrors.Explain(ex, Settings.StationHost, Settings.StationPort));
            RaiseState();
            return;
        }
        if (!ReferenceEquals(_pending, client))
        {
            client.Dispose();
            return;
        }
        _pending = null;
        Adopt(client, L.T("Collegata alla stazione: attendo la centralina…"));
    }

    private void Adopt(UltrabeamClient client, string message)
    {
        _client = client;
        _linked = false;
        _status = null;
        _movePending = false;
        _lastFollowTarget = 0;
        _radioKHz = 0;
        Report(message);
        RaiseState();
    }

    public void Disconnect()
    {
        ForgetRemote();
        if (_pending is { } waiting)
        {
            _pending = null;
            _ = Task.Run(waiting.Dispose);
            Report(L.T("Collegamento annullato."));
            RaiseState();
        }
        var client = _client;
        if (client == null) return;
        if (IsBusy) Log(L.T("Scollegata mentre gli elementi erano in movimento."));
        _client = null;
        client.Dispose();
        _linked = false;
        _status = null;
        _movePending = false;
        _mayExtend = false;
        Report(L.T("Antenna scollegata."));
        RaiseState();
    }

    private void OnStatus(AntennaStatus status)
    {
        var first = !_linked;
        var changed = first || _status == null || status with { Sequence = 0 } != _status with { Sequence = 0 };
        _status = status;
        _statusAt = Environment.TickCount64;
        _linked = true;
        if (first) Report(L.F($"Centralina collegata, versione {status.VersionMajor}.{status.VersionMinor}."));
        // Il blocco dopo un comando finisce con uno stato «ferma», passato il tempo di avvio dei motori.
        if (_movePending && !status.Moving && Environment.TickCount64 - _commandAt >= StartGraceMs)
        {
            _movePending = false;
            changed = true;
        }
        if (changed) RaiseState();
    }

    // ---------- Ciclo: collegamento, protezioni, inseguimento ----------

    private void Tick()
    {
        if (_client == null) return;
        var now = Environment.TickCount64;
        if (_linked && now - _statusAt > LinkTimeoutMs)
        {
            _linked = false;
            Report(L.T("La centralina non risponde: controlla cavo, alimentazione e porta."));
            RaiseState();
        }
        if (_movePending && now - _commandAt > LongestMoveMs)
        {
            _movePending = false;
            Report(L.T("Attenzione: non ho la conferma che gli elementi si siano fermati. Controlla l'antenna prima di trasmettere."));
            RaiseState();
        }

        var busy = IsBusy;
        if (busy != _wasBusy)
        {
            if (_wasBusy && IsLinked) Report(_status!.Retracted ? L.T("Elementi ritirati.") : L.F($"Antenna pronta su {Mhz(_status.FrequencyKHz)} MHz."));
            _wasBusy = busy;
            _forcedReceive = false;
        }
        GuardTransmission(busy);
        FollowRadio(now);
    }

    /// <summary>Se la radio risulta in trasmissione mentre gli elementi si muovono (PTT o VOX alla radio).</summary>
    private void GuardTransmission(bool busy)
    {
        var radio = Radio;
        if (!busy || radio is not { IsTransmitting: true } || _forcedReceive || !Settings.BlockTransmit) return;
        _forcedReceive = true;
        radio.SetTransmit(false);
        Report(L.F($"ATTENZIONE: {radio.Name} trasmetteva con l'antenna in movimento. Rilascia il PTT."));
        radio.Status = Message;
    }

    private void FollowRadio(long now)
    {
        var radio = Radio;
        if (radio == null)
        {
            RadioInfo = L.T("Solo comandi a mano.");
            return;
        }
        if (!radio.IsOnline)
        {
            RadioInfo = L.F($"{radio.Name} non collegata.");
            _radioKHz = 0;
            return;
        }
        // kHz interi, scartando le centinaia di hertz.
        var kHz = (int)(radio.Frequency / 1000);
        var inRange = kHz >= Settings.MinKHz && kHz <= Settings.MaxKHz;
        RadioInfo = $"{radio.Name}: {Mhz(kHz)} MHz" + (inRange ? "" : L.T(" (fuori dal campo dell'antenna)"));
        if (kHz != _radioKHz)
        {
            _radioKHz = kHz;
            _radioStableSince = now;
        }
        if (!Settings.Follow || !IsLinked || IsBusy || !inRange || radio.IsTransmitting) return;
        // Si aspetta che la sintonia si fermi: girando la manopola l'antenna non rincorre ogni passo.
        if (now - _radioStableSince < SettleMilliseconds || now - _statusAt > FreshStatusMs) return;
        var status = _status!;
        if (status.Retracted && !_mayExtend)
        {
            Message = L.T("Antenna ritirata: non la estendo da solo. Spegni e riaccendi «Segui la radio», o premi «Vai alla radio».");
            return;
        }
        if (!status.Retracted && (Math.Abs(kHz - status.FrequencyKHz) < Settings.StepKHz || kHz == _lastFollowTarget)) return;
        _lastFollowTarget = kHz;
        _mayExtend = false;
        _ = MoveAsync(UltrabeamProtocol.CommandMove, UltrabeamProtocol.FrequencyData(kHz), L.F($"Segue {radio.Name}: {Mhz(kHz)} MHz."));
    }

    // ---------- Comandi ----------

    /// <summary>Vero se ora è lecito mandare un comando che muove l'antenna.</summary>
    private bool CanMove(out string reason)
    {
        // Senza una radio assegnata, l'antenna non si muove mentre ne trasmette una qualsiasi.
        var radios = Radio is { } one ? new[] { one } : _radios().Select(r => r.Radio).ToArray();
        if (!IsLinked || Environment.TickCount64 - _statusAt > FreshStatusMs) reason = L.T("La centralina non è collegata.");
        else if (radios.FirstOrDefault(r => r.IsTransmitting) is { } transmitting)
            reason = L.F($"Non muovo l'antenna mentre {transmitting.Name} trasmette.");
        else reason = "";
        return reason.Length == 0;
    }

    private async Task<bool> MoveAsync(byte command, byte[] data, string description)
    {
        if (!CanMove(out var reason))
        {
            Report(reason);
            return false;
        }
        var client = _client!;
        _movePending = true;
        _commandAt = Environment.TickCount64;
        Report(description);
        RaiseState();
        var confirmed = await client.SendAsync(command, data);
        if (!confirmed && ReferenceEquals(client, _client))
            Report(L.T("La centralina non ha confermato il comando: controlla l'antenna."));
        return confirmed;
    }

    private bool InRange(int kHz)
    {
        if (kHz >= Settings.MinKHz && kHz <= Settings.MaxKHz) return true;
        Report(L.F($"{Mhz(kHz)} MHz è fuori dal campo impostato ({MinMHzText}–{MaxMHzText} MHz)."));
        return false;
    }

    public async Task SelectBandAsync(int kHz)
    {
        if (!InRange(kHz)) return;
        Follow = false;
        await MoveAsync(UltrabeamProtocol.CommandMove, UltrabeamProtocol.FrequencyData(kHz), L.F($"Banda scelta a mano: {Mhz(kHz)} MHz."));
    }

    public async Task StepAsync(int deltaKHz)
    {
        if (Status is not { Retracted: false } status)
        {
            Message = L.T("Prima porta l'antenna su una banda.");
            return;
        }
        var kHz = status.FrequencyKHz + deltaKHz;
        if (!InRange(kHz)) return;
        Follow = false;
        await MoveAsync(UltrabeamProtocol.CommandMove, UltrabeamProtocol.FrequencyData(kHz), L.F($"Ritocco: {Mhz(kHz)} MHz."));
    }

    public async Task SetDirectionAsync(AntennaDirection direction)
    {
        if (Status is not { Retracted: false } status)
        {
            Message = L.T("Prima porta l'antenna su una banda.");
            return;
        }
        if (status.Direction == direction) return;
        var name = DirectionItems.First(i => (AntennaDirection)i.Value == direction).Label;
        await MoveAsync(UltrabeamProtocol.CommandMove, UltrabeamProtocol.DirectionData(status.FrequencyKHz, direction), L.F($"Direzione: {name}."));
    }

    public async Task RetractAsync()
    {
        if (!CanMove(out var reason))
        {
            Report(reason);
            return;
        }
        if (!Confirm(L.T("Ritirare gli elementi?"), L.T("L'antenna ritirerà tutti gli elementi. Per usarla di nuovo andrà estesa su una banda."))) return;
        Follow = false;
        await MoveAsync(UltrabeamProtocol.CommandRetract, Array.Empty<byte>(), L.T("Ritiro degli elementi."));
    }

    public async Task GoToRadioAsync()
    {
        if (Radio is not { IsOnline: true } radio)
        {
            Message = L.T("La radio dell'antenna non è collegata.");
            return;
        }
        var kHz = (int)(radio.Frequency / 1000);
        if (!InRange(kHz)) return;
        await MoveAsync(UltrabeamProtocol.CommandMove, UltrabeamProtocol.FrequencyData(kHz), L.F($"Vai alla frequenza di {radio.Name}: {Mhz(kHz)} MHz."));
    }

    /// <summary>Collega la centralina da sola all'avvio (pulsante «Auto»).</summary>
    public bool AutoConnect
    {
        get => Settings.AutoConnect;
        set
        {
            Settings.AutoConnect = value;
            Raise();
        }
    }

    public void ConnectAtStartup()
    {
        if (Settings.Port != NotUsed && Settings.AutoConnect) Connect();
    }

    public void Dispose()
    {
        _timer.Stop();
        _pending?.Dispose();
        _pending = null;
        var client = _client;
        _client = null;
        client?.Dispose();
    }
}
