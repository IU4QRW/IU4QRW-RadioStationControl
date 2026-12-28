using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Ports;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Audio;
using DualRigControl.Cat;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Una memoria della FT-991A salvata su questo PC.</summary>
public sealed class YaesuMemory : ObservableObject
{
    private string _name = "";
    private string _group = "";
    private string _notes = "";

    public string Name
    {
        get => _name;
        set { if (Set(ref _name, value ?? "")) Edited?.Invoke(); }
    }

    public string Group
    {
        get => _group;
        set { if (Set(ref _group, value ?? "")) Edited?.Invoke(); }
    }

    public string Notes
    {
        get => _notes;
        set { if (Set(ref _notes, value ?? "")) Edited?.Invoke(); }
    }

    public long FrequencyHz { get; set; }
    public char Mode { get; set; } = '2';

    /// <summary>Squelch, filtri, shift e le altre impostazioni (vedi <see cref="YaesuMemorySettings"/>); null nelle memorie vecchie.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? Settings { get; set; }

    /// <summary>«Aggiorna»: nuova sintonia con le sue impostazioni.</summary>
    public void Retune(long hz, char mode, Dictionary<string, int>? settings)
    {
        FrequencyHz = hz;
        Mode = mode;
        Settings = settings;
        Raise(string.Empty);
        Edited?.Invoke();
    }

    /// <summary>Le impostazioni salvate, da mostrare passando sul nome.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Details => YaesuMemorySettings.Describe(Settings, Mode);

    [System.Text.Json.Serialization.JsonIgnore]
    public string FrequencyText => (FrequencyHz / 1e6).ToString("0.000000", CultureInfo.CurrentCulture);
    [System.Text.Json.Serialization.JsonIgnore]
    public string ModeText => YaesuCat.ModeName(Mode);

    public event Action? Edited;
}

/// <summary>La scheda di una FT-991A: collegata a questo PC o a una stazione remota.</summary>
public sealed partial class YaesuViewModel : LinkedDeviceViewModel, IAntennaRadio, ICatRadio, IHasCatPorts, IPcAudio, IAutoMuteDevice, IRotorAssociated
{
    /// <summary>Dopo un comando dato da qui, per un momento non si rilegge quel valore dalla stazione.</summary>
    private const int HoldOffMs = 1200;

    private readonly YaesuSettings _yaesu;
    private readonly DispatcherTimer _flush;
    private readonly Dictionary<string, string> _pending = new();
    private readonly Dictionary<string, long> _touched = new();
    private readonly string _memoryFile;

    private RadioAudio? _audio;
    private bool _pttRequested;
    private bool _pttSeen;
    private long _pttAskedAt;
    private volatile bool _sendMicrophone;
    private bool _microphoneTest;
    private double _microphoneLevel;
    private long _frequency = 14_200_000;
    private int _power = 50, _afGain, _rfGain = 255, _squelch;
    private string _entryText = "";

    public YaesuViewModel(DeviceSettings device, AppSettings app, Dispatcher dispatcher)
        : base(device, device.Yaesu!, app, dispatcher)
    {
        _yaesu = device.Yaesu!;
        Recording = new RecordingControl(() => _yaesu.RecordAuto, v => _yaesu.RecordAuto = v,
            () => _yaesu.RecordThreshold, v => _yaesu.RecordThreshold = v, dispatcher);
        Cat =new CatPortManager(this, _yaesu.CatPorts, () => _yaesu.CatAllowPtt, value => _yaesu.CatAllowPtt = value)
        {
            Confirm = (title, message) => Confirm(title, message),
        };
        _memoryFile = $"memorie-{device.DataKey}.json";
        CreateDigital();
        // I cursori e la sintonia mandano al massimo un comando ogni 60 ms: l'ultimo valore vince.
        _flush = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(60) };
        _flush.Tick += (_, _) => Flush();

        Modes = YaesuCat.Modes.Where(m => m.Code != 'D').Select(m => new SelectableItem(m.Name, m.Code)).ToList();
        Bands = YaesuCat.Bands.Select(b => new SelectableItem(b.Name, b.Hz)).ToList();
        // «OFF» è ciò che la radio chiama IPO.
        PreampChoices = new[] { "OFF", "AMP 1", "AMP 2" }.Select((n, i) => new SelectableItem(n, i)).ToList();
        AgcChoices = new[] { "OFF", "FAST", "MID", "SLOW", "AUTO" }.Select((n, i) => new SelectableItem(n, i)).ToList();

        ModeCommand = new RelayCommand(p => { if (p is SelectableItem item) SetMode((char)item.Value); });
        BandCommand = new RelayCommand(p => { if (p is SelectableItem item) { SetFrequency((long)item.Value); RaiseState(); } });
        AttenuatorChoices = new[] { "OFF", "ON" }.Select((n, i) => new SelectableItem(n, i)).ToList();
        AttenuatorCommand = new RelayCommand(p => { if (p is SelectableItem item) { Attenuator = (int)item.Value == 1; RaiseState(); } });
        PreampCommand = new RelayCommand(p => { if (p is SelectableItem item) { SendCat(YaesuCat.Number("PA0", (int)item.Value, 1)); RaiseState(); } });
        AgcCommand = new RelayCommand(p => { if (p is SelectableItem item) { SendCat(YaesuCat.Number("GT0", (int)item.Value, 1)); RaiseState(); } });
        SwapCommand = new RelayCommand(() => SendCat("SV;"));
        CopyCommand = new RelayCommand(() => SendCat("AB;"));
        TuneCommand = new RelayCommand(StartTune);
        StepDownCommand = new RelayCommand(() => TuneSteps(-1));
        StepUpCommand = new RelayCommand(() => TuneSteps(1));
        EnterFrequencyCommand = new RelayCommand(EnterFrequency);

        CreatePcMemories();
        CreatePanel();
        Status = L.T("Scegli il collegamento e premi «Collega».");
    }

    /// <summary>Spento nelle prove automatiche e nelle immagini di controllo.</summary>
    public bool AudioEnabled { get; set; } = true;
    /// <summary>La radio finta della dimostrazione (le prove la osservano).</summary>
    public Func<SimulatedFt991> DemoRadio { get; set; } = () => new SimulatedFt991();
    /// <summary>Motivo per cui ora non si deve trasmettere (per esempio l'antenna in movimento).</summary>
    public Func<string?> TransmitBlock { get; set; } = () => null;

    /// <summary>Audio ricevuto dalla radio (PCM 16 kHz), per il waterfall audio. Arriva da un thread di rete.</summary>
    public event Action<byte[]>? ReceiveAudio;

    public string BadgeText => !IsOpen ? L.T("SCOLLEGATA")
        : Link == null || !HasState ? L.T("IN ATTESA")
        : !State.RadioOnline ? L.T("RADIO ASSENTE")
        : IsDemo ? "DEMO" : IsStationLink ? L.T("IN RETE") : L.T("ONLINE");

    public bool IsOnline => Link != null && HasState && State.RadioOnline;

    // ---------- Collegamento a questo PC ----------

    public override int[] Bauds { get; } = { 4800, 9600, 19200, 38400 };

    public bool ComRts
    {
        get => _yaesu.ComRts;
        set { _yaesu.ComRts = value; Raise(); }
    }

    /// <summary>
    /// Con la radio su questo PC: al collegamento il programma imposta da solo l'audio USB nel menu della radio e
    /// alla fine rimette com'erano le voci cambiate. Vale dal prossimo collegamento.
    /// </summary>
    public bool AutoUsbAudio
    {
        get => _yaesu.AutoUsbAudio;
        set { _yaesu.AutoUsbAudio = value; Raise(); }
    }

    protected override LocalStationLink OpenLocal(bool demo)
    {
        var fake = demo ? DemoRadio() : null;
        var radio = (ITextLink?)fake ?? new SerialLine(_yaesu.ComPort, _yaesu.ComBaud, StopBits.Two, _yaesu.ComRts);
        // La radio è qui: il VOX si può usare (da una stazione remota no).
        var share = new YaesuShare("locale", Name, radio, transmitTimeoutSeconds: App.TxTimeoutSeconds, allowVox: true,
            pttLine: fake != null ? new SimulatedPttLine(fake) : YaesuStandardPort.LineFor("", _yaesu.ComPort),
            autoUsbAudio: _yaesu.AutoUsbAudio);
        var local = LocalStationLink.Open(share, demoAudio: demo);
        if (!demo && AudioEnabled)
        {
            if (RadioInputs.Count == 0) RefreshRadioAudio();
            var codec = RadioCodec.Start(share, _radioInput, _radioOutput, _yaesu.FromRadioLevel, _yaesu.ToRadioLevel, out var problem);
            if (codec != null) local.AttachCodec(codec);
            else _codecProblem = L.T("Senza audio della radio: ") + problem;
        }
        return local;
    }

    private string _codecProblem = "";

    // La scheda audio USB della radio, quando è collegata a questo PC.
    public ObservableCollection<AudioDevice> RadioInputs { get; } = new();
    public ObservableCollection<AudioDevice> RadioOutputs { get; } = new();
    private AudioDevice? _radioInput, _radioOutput;

    public void RefreshRadioAudio()
    {
        var inputs = RadioAudio.Inputs();
        var outputs = RadioAudio.Outputs();
        RadioInputs.Clear();
        foreach (var device in inputs) RadioInputs.Add(device);
        RadioOutputs.Clear();
        foreach (var device in outputs) RadioOutputs.Add(device);
        _radioInput = RadioCodec.Choose(inputs, _yaesu.RadioInput);
        _radioOutput = RadioCodec.Choose(outputs, _yaesu.RadioOutput);
        Raise(nameof(RadioInput));
        Raise(nameof(RadioOutput));
    }

    public AudioDevice? RadioInput
    {
        get => _radioInput;
        set { if (value != null && Set(ref _radioInput, value)) _yaesu.RadioInput = value.Name; }
    }

    public AudioDevice? RadioOutput
    {
        get => _radioOutput;
        set { if (value != null && Set(ref _radioOutput, value)) _yaesu.RadioOutput = value.Name; }
    }

    public double FromRadioLevel
    {
        get => _yaesu.FromRadioLevel;
        set
        {
            _yaesu.FromRadioLevel = (int)Math.Clamp(Math.Round(value), 0, 200);
            if ((Link as LocalStationLink)?.Codec is { } codec) codec.FromRadio = _yaesu.FromRadioLevel / 100f;
            Raise();
        }
    }

    public double ToRadioLevel
    {
        get => _yaesu.ToRadioLevel;
        set
        {
            _yaesu.ToRadioLevel = (int)Math.Clamp(Math.Round(value), 0, 100);
            if ((Link as LocalStationLink)?.Codec is { } codec) codec.ToRadio = _yaesu.ToRadioLevel / 100f;
            Raise();
        }
    }

    protected override void OnConnected()
    {
        _flush.Start();
        StartAudio();
        if (_codecProblem.Length > 0) Status = _codecProblem;
        _codecProblem = "";
    }

    protected override void OnDisconnecting()
    {
        SetTransmit(false);
        // Chiudendo (o scollegandosi) il microfono della radio torna a funzionare in SSB, AM e FM, qualunque cosa ci fosse prima.
        // Una stazione più vecchia non conosce il comando e lo ignora.
        if (_yaesu.MicOnExit && IsOnline) Link?.Send("audio-mic");
    }

    /// <summary>«Mic radio alla chiusura»: chiudendo il programma il menu della radio torna al microfono della radio.</summary>
    public bool MicOnExit
    {
        get => _yaesu.MicOnExit;
        set
        {
            if (_yaesu.MicOnExit == value) return;
            _yaesu.MicOnExit = value;
            Raise();
        }
    }

    protected override void OnDisconnected()
    {
        _flush.Stop();
        _pending.Clear();
        _pttRequested = false;
        _programAudio = false;
        Cat.PttOwner = null;
        _sendMicrophone = false;
        StopToneTest();
        ForgetTransmitAudio();
        _microphoneTest = false;
        Raise(nameof(MicrophoneTest));
        _audio?.Dispose();
        _audio = null;
        Recording.Recorder.Stop();
        MicrophoneLevel = 0;
        ForgetPanel();
    }

    // ---------- Stato dalla stazione ----------

    private bool Free(string key) => !_touched.TryGetValue(key, out var at) || Environment.TickCount64 - at > HoldOffMs;

    protected override void OnState(StationState state)
    {
        ReadPanel(state);
        if (state.RadioOnline)
        {
            // In memoria la radio mostra la frequenza del canale, non quella del VFO.
            var shown = _memoryMode && state.ShownFrequency > 0 ? state.ShownFrequency : state.FrequencyA;
            if (Free("FA") && shown > 0) _frequency = shown;
            if (Free("PC")) _power = state.Power;
            if (Free("AG0")) _afGain = state.AfGain;
            if (Free("RG0")) _rfGain = state.RfGain;
            if (Free("SQ0")) _squelch = state.Squelch;
        }
        if (_txAudioStartedAt >= 0)
        {
            SampleTransmitAudio();
            RaiseTransmitAudio();
        }
        // Se la stazione ha fermato la trasmissione (o non l'ha avviata), qui il PTT si spegne.
        if (_pttRequested)
        {
            if (state.RemotePtt) _pttSeen = true;
            else if (_pttSeen || Environment.TickCount64 - _pttAskedAt > 1500) SetTransmit(false);
        }
    }

    protected override void RaiseState()
    {
        foreach (var name in new[]
                 {
                     nameof(Frequency), nameof(FrequencyText), nameof(FrequencyBText), nameof(ModeBadge), nameof(IsTransmitting),
                     nameof(IsPttOn), nameof(BadgeText), nameof(MainMeterCaption), nameof(MainMeterValue), nameof(MainMeterText),
                     nameof(SMeter), nameof(SMeterText), nameof(PowerMeter), nameof(PowerMeterText), nameof(Swr), nameof(SwrText),
                     nameof(Alc), nameof(AlcText), nameof(Power), nameof(PowerText), nameof(AfGain), nameof(RfGain), nameof(Squelch),
                     nameof(Attenuator), nameof(CanPowerOn), nameof(CanPowerOff), nameof(PowerHint), nameof(OtherFrequencyText),
                     nameof(AfGainText), nameof(RfGainText), nameof(SquelchText), nameof(TxClock), nameof(IsOnline), nameof(TxPathText),
                     nameof(CanUseUsbAudio), nameof(CanUseRadioMic),
                 })
            Raise(name);
        RaisePanel();
        foreach (var mode in Modes) mode.Refresh(HasState && (char)mode.Value == DisplayedMode);
        foreach (var (item, band) in Bands.Zip(YaesuCat.Bands))
            item.Refresh(HasState && _frequency >= band.Low && _frequency <= band.High);
        foreach (var item in PreampChoices) item.Refresh(HasState && (int)item.Value == State.Preamp);
        foreach (var item in AgcChoices) item.Refresh(HasState && (int)item.Value == Math.Min(State.Agc, 4));
        foreach (var item in AttenuatorChoices) item.Refresh(HasState && ((int)item.Value == 1) == State.Attenuator);
        foreach (var item in StepItems) item.Refresh((int)item.Value == TuneStep);
    }

    // ---------- Radio ----------

    public long Frequency => _frequency;
    public string FrequencyText => HasState ? Grouped(_frequency) : "—";
    public string FrequencyBText => HasState ? "VFO B  " + Grouped(State.FrequencyB) : "VFO B  —";

    /// <summary>14200000 → «14.200.000».</summary>
    private static string Grouped(long hz) => $"{hz / 1_000_000}.{hz / 1000 % 1000:000}.{hz % 1000:000}";

    public string ModeBadge => HasState ? YaesuCat.ModeName(DisplayedMode) : "";
    public override bool IsTransmitting => _pttRequested || (HasState && State.Transmitting);

    public List<SelectableItem> Modes { get; }
    public List<SelectableItem> Bands { get; }
    public List<SelectableItem> PreampChoices { get; }
    public List<SelectableItem> AgcChoices { get; }
    public List<SelectableItem> AttenuatorChoices { get; }
    public ICommand AttenuatorCommand { get; }
    public ICommand ModeCommand { get; }
    public ICommand BandCommand { get; }
    public ICommand PreampCommand { get; }
    public ICommand AgcCommand { get; }
    public ICommand SwapCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand TuneCommand { get; }
    public ICommand StepDownCommand { get; }
    public ICommand StepUpCommand { get; }
    public ICommand EnterFrequencyCommand { get; }

    private static readonly int[] Steps = { 10, 100, 500, 1000, 5000, 10_000, 12_500, 25_000 };

    private List<SelectableItem>? _stepItems;
    public List<SelectableItem> StepItems => _stepItems ??= Steps.Select(s =>
        new SelectableItem(s < 1000 ? $"{s} Hz" : $"{(s / 1000.0).ToString("0.#", CultureInfo.CurrentCulture)} k", s)
        { IsSelected = s == _yaesu.TuneStep }).ToList();

    public int TuneStep => _yaesu.TuneStep;
    private ICommand? _stepCommand;
    public ICommand StepCommand => _stepCommand ??= new RelayCommand(p =>
    {
        if (p is not SelectableItem item) return;
        _yaesu.TuneStep = (int)item.Value;
        foreach (var other in StepItems) other.Refresh(ReferenceEquals(other, item));
        Raise(nameof(TuneStep));
        Raise(nameof(SelectedStep));
    });

    /// <summary>Il passo nell'elenco in alto, come nelle schede Icom.</summary>
    public SelectableItem? SelectedStep
    {
        get => StepItems.FirstOrDefault(s => (int)s.Value == TuneStep);
        set
        {
            if (value != null && (int)value.Value != TuneStep) StepCommand.Execute(value);
        }
    }

    public string OtherFrequencyText => HasState ? Grouped(State.FrequencyB) : "—";
    public string AfGainText => HasState ? $"{_afGain * 100 / 255}%" : "—";
    public string RfGainText => HasState ? $"{_rfGain * 100 / 255}%" : "—";
    public string SquelchText => HasState ? $"{_squelch}%" : "—";

    private ICommand? _pttCommand;
    /// <summary>Il pulsante «TRASMETTI», come quello delle Icom.</summary>
    public ICommand PttCommand => _pttCommand ??= new RelayCommand(ToggleTransmit);

    /// <summary>Da quanto si trasmette («0:07»), come nelle Icom.</summary>
    public string TxClock => _txAudioStartedAt < 0 ? ""
        : $"{(Environment.TickCount64 - _txAudioStartedAt) / 60000}:{(Environment.TickCount64 - _txAudioStartedAt) / 1000 % 60:00}";

    public string HelpText =>
        L.F($"FT-991A — cosa impostare sulla radio:\n\n") +
        L.T("• CAT RATE = 38400, CAT RTS = DISABLE; porta COM «Enhanced».\n") +
        L.T("• Per la voce del PC in trasmissione, per ogni modo la sorgente audio posteriore USB:\n") +
        $"  SSB: {RadioAudioMenu('2').Replace(L.T("imposta "), "")}\n" +
        $"  FM: {RadioAudioMenu('4').Replace(L.T("imposta "), "")}\n" +
        L.T("  AM: AM MIC SELECT = REAR e AM PORT SELECT = USB\n") +
        L.T("  DATA: DATA IN SELECT = REAR e DATA PORT SELECT = USB\n") +
        L.T("• PTT: se nel menu il «PTT SELECT» del modo è RTS o DTR, il programma trasmette con quella linea sulla porta ") +
        L.T("«Standard» della radio (nella stazione: «Porta Standard per il PTT»); altrimenti con il comando CAT.\n") +
        L.T("• In remoto la stazione imposta da sola l'audio USB («Audio del PC automatico»); si può anche cambiare da ") +
        L.T("qui, con conferma: «Usa l'audio USB nella radio» e «Torna al microfono della radio» (scheda TX).\n") +
        L.T("• Attiva il tempo massimo di trasmissione della radio (TOT).\n\n") +
        L.T("In fondo alla scheda TX, sotto «AUDIO DAL PC», vedi come è impostata la radio e c'è «Prova modulazione»; ") +
        L.T("mentre trasmetti, sopra il waterfall compare il controllo della modulazione.");

    private void SendCat(string command)
    {
        if (Link != null && YaesuCat.IsAllowed(command)) Link.Send("cat", command);
    }

    private void Later(string key, string command)
    {
        _touched[key] = Environment.TickCount64;
        if (Link != null) _pending[key] = command;
    }

    private void Flush()
    {
        if (Link == null || _pending.Count == 0) return;
        foreach (var command in _pending.Values) SendCat(command);
        _pending.Clear();
    }

    public void SetFrequency(long hz)
    {
        if (Link == null) return;
        LeaveMemory();
        _frequency = Math.Clamp(hz, YaesuCat.MinimumHz, YaesuCat.MaximumHz);
        Later("FA", YaesuCat.Frequency(_frequency));
        Raise(nameof(Frequency));
        Raise(nameof(FrequencyText));
    }

    public void StepFrequency(long delta) => SetFrequency(_frequency + delta);

    public override void TuneSteps(int steps)
    {
        var step = Math.Max(1, TuneStep);
        // Il primo scatto porta sul multiplo del passo.
        var target = steps > 0 ? _frequency / step * step + (long)step * steps
            : (_frequency + step - 1) / step * step + (long)step * steps;
        SetFrequency(target);
    }

    private void SetMode(char code)
    {
        LeaveMemory();
        SendCat(YaesuCat.Mode(code));
        RaiseState();
    }

    public string EntryText { get => _entryText; set => Set(ref _entryText, value); }

    /// <summary>Frequenza scritta in MHz («14,200» o «7.100»).</summary>
    private void EnterFrequency()
    {
        var text = EntryText.Trim().Replace(',', '.');
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz) ||
            mhz * 1e6 < YaesuCat.MinimumHz || mhz * 1e6 > YaesuCat.MaximumHz)
        {
            Status = L.T("Scrivi la frequenza in MHz, per esempio 14,200.");
            return;
        }
        SetFrequency((long)Math.Round(mhz * 1e6));
        EntryText = "";
    }

    public int SMeter => State.SMeter;
    public string SMeterText => Scales.YaesuSMeterText(State.SMeter);
    public double PowerMeter => State.PowerMeter / 255.0;
    public string PowerMeterText => Percent(State.PowerMeter);
    public double Swr => State.Swr / 255.0;
    public string SwrText => Percent(State.Swr);
    public double Alc => State.Alc / 255.0;
    public string AlcText => Percent(State.Alc);
    private static string Percent(int raw) => $"{raw * 100 / 255}%";

    // L'S-meter è in punti S (taratura approssimata); gli altri strumenti non sono tarati: scala grezza (0…100 %).
    public string MainMeterCaption => IsTransmitting ? "PO" : "S";
    public double MainMeterValue => (IsTransmitting ? State.PowerMeter : State.SMeter) / 255.0;
    public string MainMeterText => !HasState ? "" : IsTransmitting ? Percent(State.PowerMeter) : SMeterText;

    public double Power
    {
        get => _power;
        set
        {
            var watts = (int)Math.Clamp(Math.Round(value), 5, 100);
            if (watts == _power) return;
            _power = watts;
            Later("PC", YaesuCat.Number("PC", watts));
            Raise();
            Raise(nameof(PowerText));
        }
    }

    public string PowerText => HasState ? $"{_power} W" : "—";

    public double AfGain { get => _afGain; set => Level(ref _afGain, value, 255, "AG0"); }
    public double RfGain { get => _rfGain; set => Level(ref _rfGain, value, 255, "RG0"); }
    public double Squelch { get => _squelch; set => Level(ref _squelch, value, 100, "SQ0"); }

    private void Level(ref int field, double value, int maximum, string prefix, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        var rounded = (int)Math.Clamp(Math.Round(value), 0, maximum);
        if (rounded == field) return;
        field = rounded;
        Later(prefix, YaesuCat.Number(prefix, rounded));
        Raise(name);
        Raise(name + "Text");
    }

    public bool Attenuator { get => State.Attenuator; set => SendCat(value ? "RA01;" : "RA00;"); }

    // ---------- Trasmissione ----------

    public bool IsPttOn
    {
        get => _pttRequested;
        set => SetTransmit(value);
    }

    private void StartTune()
    {
        if (!IsOnline)
        {
            Status = L.T("Non posso accordare: la scheda non è collegata o la radio non risponde.");
            return;
        }
        if (TransmitBlock() is { } reason)
        {
            Status = reason;
            return;
        }
        Status = L.T("Accordatura avviata: la radio trasmette per pochi secondi.");
        Link?.Send("tune");
    }

    public void SetTransmit(bool transmit)
    {
        if (transmit && !IsOnline)
        {
            Status = L.T("Non posso trasmettere: la scheda non è collegata o la radio non risponde.");
            Raise(nameof(IsPttOn));
            return;
        }
        if (transmit && TransmitBlock() is { } reason)
        {
            Status = reason;
            Raise(nameof(IsPttOn));
            return;
        }
        // «Ricezione» vale per tutto ciò che è partito da qui, anche memorie CW e messaggi vocali.
        if (!transmit && KeyerRecent) StopKeyer();
        if (transmit == _pttRequested)
        {
            // «Ricezione» si manda sempre, anche se qui risulta già spenta.
            if (!transmit) Link?.Send("ptt", value: 0);
            return;
        }
        _pttRequested = transmit;
        if (!transmit)
        {
            Cat.PttOwner = null;
            _programAudio = false;
        }
        _pttSeen = false;
        _pttAskedAt = Environment.TickCount64;
        Link?.Send("ptt", value: transmit ? 1 : 0);
        UpdateMicrophone();
        RaiseState();
    }

    public override void ToggleTransmit() => SetTransmit(!_pttRequested);

    public override void StopAll()
    {
        if (Cat.Suspend()) Status = L.T("PTT dei programmi esterni sospeso da STOP TX: riattivalo nelle porte CAT.");
        SetTransmit(false);
        // La stazione ferma anche VOX e break-in accesi da qui.
        Link?.Send("stop-all");
        if (_voxFromHere) _touched.Remove("VX");
        _touched.Remove("BI");
        _voxFromHere = false;
    }

    // ---------- Porte CAT per altri programmi (Log4OM, WSJT-X…) ----------

    public CatPortManager Cat { get; }
    /// <summary>La vista decide come chiedere conferma.</summary>
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;

    public string CatHelpText =>
        L.F($"Porte CAT di {Name}: un programma per Yaesu la comanda come se fosse collegata alla sua porta COM.\n\n") +
        L.T("1. Scegli per la riga il numero COM che userà il programma e premi «Attiva» (o «Crea e attiva tutte»).\n") +
        L.T("2. Nel programma scegli la radio «Yaesu FT-991», quella COM, la velocità della riga, PTT tramite CAT.\n") +
        L.T("3. Per i modi digitali usa due cavi audio virtuali: uno come altoparlante di questa scheda (ingresso\n") +
        L.T("   del programma), l'altro come microfono di questa scheda (uscita del programma).\n\n") +
        L.T("La scheda dev'essere collegata (anche tramite stazione remota). Spegnimento, menu, memorie, CW da\n") +
        L.T("tastiera, messaggi vocali e VOX non passano. STOP TX ferma anche il PTT dei programmi.\n") +
        L.T("Per creare le porte serve il driver gratuito com0com.");

    public int FirstSuggestedCom => 41;
    public bool ShowCatEcho => false;

    ICatBridge ICatRadio.CreateCatBridge(CatPortViewModel port, ICivTransport transport) =>
        new YaesuCatBridge(transport, command => Dispatcher.InvokeAsync(() => HandleCatAsync(port, command)).Task.Unwrap());

    void ICatRadio.ReleaseExternalPtt(CatPortViewModel? port) => ExternalPtt(port, false);

    private bool ExternalPtt(CatPortViewModel? port, bool transmit)
    {
        if (!transmit)
        {
            Cat.PttOwner = null;
            SetTransmit(false);
            return true;
        }
        if (!Cat.MayKey || !IsOnline) return false;
        Cat.NoteKeyed();
        if (!_pttRequested)
        {
            SetTransmit(true);
            if (_pttRequested) Cat.PttOwner = port;
        }
        return _pttRequested;
    }

    /// <summary>La risposta a un comando di un programma: null = nessuna risposta, come la radio vera.</summary>
    private async Task<string?> HandleCatAsync(CatPortViewModel port, string command)
    {
        // Radio non collegata: nessuna risposta, come una radio spenta.
        if (port.Bridge == null || Link is not { } link || !IsOnline) return null;
        const string refused = "?;";
        switch (YaesuCat.Classify(command))
        {
            // PTT: passa dall'app, così valgono STOP TX, antenna in movimento, tempo massimo e audio.
            case ProgramCommand.Transmit:
                return ExternalPtt(port, true) ? null : refused;
            case ProgramCommand.Receive:
                ExternalPtt(port, false);
                return null;
            case ProgramCommand.Tune:
                if (!Cat.MayKey || TransmitBlock() != null) return refused;
                Cat.NoteKeyed();
                StartTune();
                return null;
            case ProgramCommand.SetAutoInfo:
                return null;
            case ProgramCommand.ReadAutoInfo:
                return "AI0;";
            case ProgramCommand.Read:
                return await link.CatRequestAsync(command);
            case ProgramCommand.Write:
                // Ciò che il programma cambia va riletto subito dall'app.
                _touched.Clear();
                // Modo dati, o una banda diversa: dopo, il filtro va riallargato.
                var widen = command is "MD0C;" or "MD08;" || command.StartsWith("BS", StringComparison.Ordinal) ||
                            command.StartsWith("FA", StringComparison.Ordinal) &&
                            long.TryParse(command.AsSpan(2).TrimEnd(';'), out var asked) && BandOf(asked) != BandOf(Frequency);
                var reply = await link.CatRequestAsync(command);
                if (widen) _ = WidenDataFilterAsync();
                return reply is "" or null ? null : reply;
            default:
                return refused;
        }
    }

    public override IEnumerable<string> ComPorts =>
        base.ComPorts.Concat(Cat.CatPorts.SelectMany(c => new[] { c.Settings.Port, c.Settings.ProgramPort }).Where(p => p.Length > 0));

    public override void ConnectAtStartup()
    {
        Digital.Resume();
        base.ConnectAtStartup();
    }

    public override void Dispose()
    {
        Digital.Dispose();
        Cat.StopAllCatPorts();
        base.Dispose();
    }

    // ---------- Altoparlanti e microfono dell'operatore ----------

    public ObservableCollection<AudioDevice> AudioOutputs { get; } = new();
    public ObservableCollection<AudioDevice> AudioInputs { get; } = new();
    private AudioDevice? _audioOutput, _audioInput;

    public void RefreshAudioDevices()
    {
        var outputs = RadioAudio.Outputs();
        var inputs = RadioAudio.Inputs();
        AudioOutputs.Clear();
        foreach (var device in outputs) AudioOutputs.Add(device);
        AudioInputs.Clear();
        foreach (var device in inputs) AudioInputs.Add(device);
        _audioOutput = outputs.FirstOrDefault(d => d.Name == _yaesu.AudioOutput) ?? outputs[0];
        _audioInput = inputs.FirstOrDefault(d => d.Name == _yaesu.AudioInput) ?? inputs[0];
        Raise(nameof(SelectedAudioOutput));
        Raise(nameof(SelectedAudioInput));
    }

    public AudioDevice? SelectedAudioOutput
    {
        get => _audioOutput;
        set
        {
            if (value == null || !Set(ref _audioOutput, value)) return;
            _yaesu.AudioOutput = value.Number < 0 ? "" : value.Name;
            if (_audio != null) TryAudio(() => _audio.StartPlayback(value.Number), L.T("Altoparlante non disponibile"));
        }
    }

    public AudioDevice? SelectedAudioInput
    {
        get => _audioInput;
        set
        {
            if (value == null || !Set(ref _audioInput, value)) return;
            _yaesu.AudioInput = value.Number < 0 ? "" : value.Name;
            _audio?.SetMicrophone(false, -1);
            UpdateMicrophone();
        }
    }

    public double RxVolume
    {
        get => _yaesu.RxVolume;
        set
        {
            _yaesu.RxVolume = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (_audio != null) _audio.Volume = _yaesu.RxVolume / 100f;
            Raise();
        }
    }

    public double MicrophoneBoost
    {
        get => _yaesu.MicGain;
        set
        {
            _yaesu.MicGain = (int)Math.Clamp(Math.Round(value), 0, 200);
            if (_audio != null) _audio.MicrophoneGain = _yaesu.MicGain / 100f;
            Raise();
        }
    }

    public bool RxMuted
    {
        get => _yaesu.RxMuted;
        set { _yaesu.RxMuted = value; Raise(); }
    }

    /// <summary>
    /// Altoparlante e microfono della radio invece di quelli del PC: l'audio ricevuto non esce dal PC e il microfono
    /// del PC non va alla radio (si parla nel microfono della radio). Il PTT del programma resta valido.
    /// </summary>
    public bool UseRadioAudio
    {
        get => _yaesu.UseRadioAudio;
        set
        {
            if (_yaesu.UseRadioAudio == value) return;
            _yaesu.UseRadioAudio = value;
            Raise();
            UpdateMicrophone();
            if (IsOpen)
                Status = value ? L.T("Audio della radio: altoparlante e microfono della radio, non quelli del PC.")
                    : L.T("Audio del PC: altoparlante e microfono di questo PC.");
        }
    }

    private volatile bool _tabSelected = true;

    /// <summary>Silenzia da solo l'audio quando la scheda di questa radio non è quella aperta.</summary>
    public bool AutoMuteUnselected
    {
        get => _yaesu.AutoMuteUnselected;
        set { _yaesu.AutoMuteUnselected = value; Raise(); }
    }

    public bool IsTabSelected
    {
        get => _tabSelected;
        set => _tabSelected = value;
    }

    /// <summary>Registrazione automatica dell'audio ricevuto.</summary>
    public RecordingControl Recording { get; }

    /// <summary>I rotori associati a questa radio: sotto la barra di collegamento compare un widget per ognuno.</summary>
    public RotorAssociations Rotors { get; } = new();

    /// <summary>Apre il microfono per vedere il livello, senza trasmettere nulla.</summary>
    public bool MicrophoneTest
    {
        get => _microphoneTest;
        set
        {
            if (!Set(ref _microphoneTest, value)) return;
            if (value && _audio == null && AudioEnabled) CreateAudio();
            UpdateMicrophone();
        }
    }

    public double MicrophoneLevel
    {
        get => _microphoneLevel;
        private set
        {
            if (Set(ref _microphoneLevel, value)) SampleTransmitAudio();
        }
    }

    private void TryAudio(Action action, string failure)
    {
        try { action(); }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException)
        {
            Status = failure + ": " + ex.Message + L.T(". Controlla le autorizzazioni di Windows (Privacy → Microfono).");
        }
    }

    private void CreateAudio()
    {
        if (AudioOutputs.Count == 0) RefreshAudioDevices();
        // Solo l'ascolto di una stazione remota ha la scorta contro i ritardi irregolari della rete (vedi JitterQueue);
        // con la radio su questo PC l'audio resta senza ritardo aggiunto.
        var audio = new RadioAudio(MuLaw.SampleRate, reserve: IsStationLink)
            { Volume = _yaesu.RxVolume / 100f, MicrophoneGain = _yaesu.MicGain / 100f, LogName = $"{TabName} ascolto stazione" };
        // Il microfono dell'operatore va alla radio solo mentre il PTT è stato premuto qui.
        audio.MicrophoneData += pcm =>
        {
            // Durante la «Prova modulazione» al posto della voce va il tono.
            if (_sendMicrophone && !_toneActive)
            {
                Link?.SendAudio(pcm);
                // La voce mandata in aria va nella stessa registrazione della ricezione.
                if (IsTransmitting) Recording.Recorder.Feed(pcm, MuLaw.SampleRate, null, () => $"{TabName} {FrequencyText}");
            }
        };
        audio.MicrophoneLevel += level => Dispatcher.BeginInvoke(() => MicrophoneLevel = level);
        _audio = audio;
    }

    private void StartAudio()
    {
        if (!AudioEnabled) return;
        if (_audio == null) CreateAudio();
        var audio = _audio!;
        TryAudio(() => audio.StartPlayback(_audioOutput?.Number ?? -1), L.T("Altoparlante non disponibile"));
    }

    protected override void OnAudio(byte[] pcm)
    {
        if (!_yaesu.RxMuted && !_yaesu.UseRadioAudio && !(_yaesu.AutoMuteUnselected && !_tabSelected)) _audio?.Play(pcm);
        // Registrazione automatica: non dipende dal muto né dall'auto-muto. In trasmissione con il microfono del PC si
        // registra quello; con il microfono della radio si registra ciò che la radio manda.
        if (!(IsTransmitting && (_sendMicrophone || _programAudio))) Recording.Recorder.Feed(pcm, MuLaw.SampleRate, null, () => $"{TabName} {FrequencyText}");
        ReceiveAudio?.Invoke(pcm);
        ProgramRxAudio?.Invoke(pcm, MuLaw.SampleRate);
    }

    private void UpdateMicrophone()
    {
        // Con l'audio di un programma TCI il microfono del PC resta chiuso.
        var send = !_yaesu.UseRadioAudio && !_programAudio && Link != null && _pttRequested;
        _sendMicrophone = send;
        if (!send) StopToneTest();
        // Il controllo della modulazione vale anche per l'audio che viene da un programma.
        TrackTransmitAudio(send || (_programAudio && Link != null && _pttRequested), _programAudio);
        if (_audio is not { } audio) return;
        TryAudio(() => audio.SetMicrophone(send || _microphoneTest, _audioInput?.Number ?? -1), L.T("Microfono non disponibile"));
    }
}
