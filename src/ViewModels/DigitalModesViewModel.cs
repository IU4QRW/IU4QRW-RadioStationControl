using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DualRigControl.Audio;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Digital;
using DualRigControl.Localization;
using DualRigControl.Storage;
using Ft8Decoder;

namespace DualRigControl.ViewModels;

/// <summary>Una radio fra cui la scheda «Modi digitali» può scegliere.</summary>
public sealed record DigitalRadio(string Id, string Name, ITciRadio Radio);

public sealed record DigitalRadioChoice(string Key, string Label);

/// <summary><c>Sent</c> = un messaggio trasmesso da noi (si vede nella «Frequenza di ricezione», in colore diverso).</summary>
public enum DecodeKind { Normal, Cq, ToMe, Sent }

/// <summary>Una riga della «Band Activity»: un messaggio decodificato.</summary>
public sealed class DecodeRow
{
    private static readonly Brush Normal = Frozen(Color.FromRgb(0xE8, 0xED, 0xF4));
    private static readonly Brush Cq = Frozen(Color.FromRgb(0x3D, 0xD6, 0x8C));
    private static readonly Brush ToMe = Frozen(Color.FromRgb(0xFF, 0x7A, 0x7F));
    private static readonly Brush Sent = Frozen(Color.FromRgb(0xFB, 0xBF, 0x24));

    private readonly bool _beacon;

    /// <param name="beacon">WSPR e FST4W: il messaggio è «nominativo locatore potenza», non un messaggio di QSO.</param>
    public DecodeRow(DateTime period, Ft8Decode decode, DecodeKind kind, bool beacon = false)
    {
        (Period, Decode, Kind, _beacon) = (period, decode, kind, beacon);
    }

    public DateTime Period { get; }
    public Ft8Decode Decode { get; }
    public DecodeKind Kind { get; }
    public string Time => Period.ToString("HHmmss", CultureInfo.InvariantCulture);
    public string Snr => Kind == DecodeKind.Sent ? "TX" : Decode.Snr.ToString("+0;-0;0", CultureInfo.InvariantCulture);
    public string Dt => Decode.Dt.ToString("0.0", CultureInfo.InvariantCulture);
    public int Hz => (int)Math.Round(Decode.FrequencyHz);
    public string Message => Decode.Message;
    private static readonly Brush CountryColour = Frozen(Color.FromRgb(0x8B, 0xB4, 0xE8));
    private string? _country;
    private bool _countryKnown;

    /// <summary>
    /// La nazione DXCC di chi manda il messaggio (di chi si chiama, per i nostri), se la si riconosce. Per i messaggi
    /// per me è quella del mittente.
    /// </summary>
    public string Country
    {
        get
        {
            if (!_countryKnown)
            {
                _countryKnown = true;
                if (_beacon) _country = Dxcc.Country(Message.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault());
                else
                {
                    var parsed = Ft8ParsedMessage.Parse(Message);
                    _country = Dxcc.Country(Kind == DecodeKind.Sent ? parsed.To : parsed.From);
                }
            }
            return _country ?? "";
        }
    }

    public Brush CountryBrush => CountryColour;

    public Brush Brush => Kind switch { DecodeKind.Cq => Cq, DecodeKind.ToMe => ToMe, DecodeKind.Sent => Sent, _ => Normal };

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>Un QSO registrato.</summary>
public sealed record QsoRow(string Time, string Call, string Grid, string Sent, string Received, string Band);

public sealed record RegionChoice(int Key, string Label);

/// <summary>Un passo della sequenza del QSO (Tx1…Tx6): il messaggio e se è quello in corso.</summary>
public sealed class StepRow : ObservableObject
{
    private string _message = "";
    private bool _isCurrent;

    public StepRow(string step, Ft8QsoState state) => (Step, State) = (step, state);

    public string Step { get; }
    public Ft8QsoState State { get; }
    public string Message { get => _message; set { if (Set(ref _message, value)) Raise(nameof(Text)); } }
    public bool IsCurrent { get => _isCurrent; set => Set(ref _isCurrent, value); }
    public string Text => Message.Length > 0 ? Message : "—";
}

/// <summary>
/// La scheda «Modi digitali»: decodifica e trasmette FT8 e FT4 come WSJT-X, con la libreria Ft8Decoder, usando una delle
/// radio configurate (la sua frequenza, il PTT e l'audio che la radio manda e riceve dal PC, gli stessi del server TCI).
/// </summary>
public sealed class DigitalModesViewModel : ObservableObject, IDeviceViewModel
{
    private const int MaxRows = 600;
    private readonly DigitalModesSettings _s;
    private readonly Dispatcher _dispatcher;
    private readonly Func<IReadOnlyList<DigitalRadio>> _radios;
    private readonly DispatcherTimer _timer;
    private readonly DigitalRx _rx = new();
    private DigitalRadio? _radio;
    private Ft8RealtimeDecoder? _decoder;
    private Ft8QsoSequencer? _sequencer;
    private (string Call, string Grid, string Mode) _sequencerKey;
    private Ft8TxRequest? _lastRequest;
    private CancellationTokenSource? _txCts;
    private volatile bool _transmitting;
    private bool _tuning;
    private bool _txEnabled;
    private DateTime _lastDecided = DateTime.MinValue;
    private DateTime _lastActivity = DateTime.UtcNow;
    private long _slowTick;
    private long _lastDial = -1;
    private string _status = "";
    private string _utcText = "";
    private double _periodProgress;
    private string _dxCall = "", _dxGrid = "";
    private int _lastPeak;
    private bool _disposed;

    public DigitalModesViewModel(DeviceSettings device, AppSettings app, Dispatcher dispatcher, Func<IReadOnlyList<DigitalRadio>> radios)
    {
        Device = device;
        _s = device.DigitalModes ??= new DigitalModesSettings();
        _dispatcher = dispatcher;
        _radios = radios;
        _rx.Samples += OnSamples;
        CqCommand = new RelayCommand(CallCq);
        HaltCommand = new RelayCommand(Halt);
        TuneCommand = new RelayCommand(ToggleTune);
        CallCommand = new RelayCommand(() => CallStation(_dxCall));
        BandCommand = new RelayCommand(p => { if (p is DigitalBand band) SetBand(band); });
        ClearCommand = new RelayCommand(() => { BandActivity.Clear(); RxFrequency.Clear(); });
        OpenLogCommand = new RelayCommand(OpenLog);
        EnableTxCommand = new RelayCommand(ToggleEnableTx);
        SelectStepCommand = new RelayCommand(p => { if (p is StepRow row) SelectStep(row); });
        foreach (var (step, state) in new[]
                 {
                     ("Tx1", Ft8QsoState.Replying), ("Tx2", Ft8QsoState.Report), ("Tx3", Ft8QsoState.RogerReport),
                     ("Tx4", Ft8QsoState.Rogers), ("Tx5", Ft8QsoState.SignOff), ("Tx6", Ft8QsoState.CallingCq),
                 })
            Steps.Add(new StepRow(step, state));
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Tick(), dispatcher);
        _timer.Start();
        AttachRadio();
        Tick();
        Status = L.T("Scegli la radio, scrivi nominativo e locatore e accendi «Ascolta».");
    }

    public DeviceSettings Device { get; }
    public string TabName => Device.Name;
    public void RaiseName() => Raise(nameof(TabName));

    // ---------- Dispositivo ----------

    public bool IsTransmitting => _transmitting;
    public IEnumerable<string> ComPorts => Array.Empty<string>();
    public void ToggleTransmit() { }
    public void TuneSteps(int steps) { }
    public void StopAll() => Halt();

    public void ConnectAtStartup()
    {
        if (_s.Monitor) StartDecoder();
    }

    // ---------- La radio ----------

    public DigitalRadioChoice[] RadioChoices =>
        _radios().Select(r => new DigitalRadioChoice(r.Id, r.Name)).Append(new DigitalRadioChoice("", L.T("Nessuna"))).ToArray();

    public string RadioKey
    {
        get => _radio?.Id ?? "";
        set
        {
            if (value == (_radio?.Id ?? "")) return;
            Halt();
            _s.Radio = value ?? "";
            AttachRadio();
            if (_s.Monitor) StartDecoder();
        }
    }

    public bool HasRadio => _radio != null;

    /// <summary>L'elenco delle radio è cambiato (aggiunte, tolte o rinominate).</summary>
    public void RadiosChanged()
    {
        if (_s.Radio.Length > 0 && _radios().All(r => r.Id != _s.Radio)) _s.Radio = "";
        AttachRadio();
        Raise(nameof(RadioChoices));
        Raise(nameof(RadioKey));
    }

    private void AttachRadio()
    {
        if (_radio != null) _radio.Radio.ProgramRxAudio -= OnRadioAudio;
        _radio = _radios().FirstOrDefault(r => r.Id == _s.Radio);
        if (_radio != null) _radio.Radio.ProgramRxAudio += OnRadioAudio;
        _rx.Reset();
        _lastDial = -1;
        Raise(nameof(Bands));
        Raise(nameof(DialText));
        Raise(nameof(DialStatus));
        Raise(nameof(HasRadio));
        Raise(nameof(RadioKey));
        Raise(nameof(RadioText));
        Raise(nameof(HeaderText));
        Raise(nameof(BadgeText));
    }

    private void OnRadioAudio(byte[] pcm, int rate)
    {
        // Mentre si trasmette l'audio ricevuto non serve: il flusso resta con un buco, che il decoder riempie di zeri.
        if (_transmitting || !_s.Monitor) return;
        _rx.Feed(pcm, rate, DateTime.UtcNow);
    }

    /// <summary>Il waterfall riceve l'audio a 12000 Hz.</summary>
    public event Action<short[]>? Spectrum;

    private void OnSamples(short[] samples, DateTime firstUtc)
    {
        Spectrum?.Invoke(samples);
        _decoder?.Write(samples, firstUtc);
    }

    /// <summary>Per le prove: campioni a 12000 Hz con la loro ora UTC, come se arrivassero dalla radio.</summary>
    public void InjectSamples(short[] samples, DateTime firstUtc) => OnSamples(samples, firstUtc);

    public string RadioText
    {
        get
        {
            if (_radio is not { } r) return L.T("Nessuna radio scelta");
            var audio = r.Radio.ProgramAudioRate > 0 ? "" : "  ·  " + L.T("la radio non manda audio al PC");
            return $"{r.Radio.TciMode.ToUpperInvariant()}  ·  {DialStatus}{audio}";
        }
    }

    // ---------- Modo, banda, nominativo ----------

    /// <summary>I modi che si possono scegliere: FT8, FT4, JT65, JT9, Q65, FST4, WSPR e FST4W.</summary>
    public string[] ModeChoices { get; } = DigitalModeCatalog.Keys;

    /// <summary>Il modo scelto, con il suo periodo e sottomodo.</summary>
    public DigitalModeInfo ModeInfo => DigitalModeCatalog.Find(_s.Mode);

    public string ModeName
    {
        get => ModeInfo.Key;
        set
        {
            var info = DigitalModeCatalog.Find(value);
            if (info.Key == ModeName) return;
            Halt();
            var oldDial = DialOf(Mode);
            _s.Mode = info.Key;
            // Il MSK144 occupa 1000–2000 Hz: il suo centro è 1500 Hz e la frequenza di trasmissione non conta.
            if (info.Mode == DigitalMode.Msk144) SetFrequencies(1500, true, true);
            // Se la radio è sulla frequenza di chiamata del modo di prima, va su quella del nuovo (se ne ha una).
            if (_s.SetRadio && _radio is { } r && oldDial != null && r.Radio.Frequency == oldDial &&
                DigitalBands.Of(r.Radio.Frequency) is { } band && band.DialHz(Mode) > 0)
                r.Radio.TciSetFrequency(band.DialHz(Mode));
            Raise();
            Raise(nameof(Bands));
            RaiseModeParameters();
            if (_s.Monitor) StartDecoder();
        }
    }

    private void RaiseModeParameters()
    {
        foreach (var name in new[]
                 {
                     nameof(HeaderText), nameof(PeriodText), nameof(PeriodSeconds), nameof(CanTransmit), nameof(FastGraph),
                     nameof(HasPeriods), nameof(PeriodChoices), nameof(PeriodChoice), nameof(HasSubModes), nameof(SubModeChoices),
                     nameof(SubModeName), nameof(HasFTol), nameof(FTolText), nameof(IsMsk144), nameof(HasMoveTx),
                 })
            Raise(name);
    }

    // ---------- Parametri del modo: periodo T/R, sottomodo, F Tol, rapporto ----------

    /// <summary>Il periodo T/R in uso (s): quello scelto per il modo, se ammesso, altrimenti quello di partenza.</summary>
    private int TrPeriod =>
        ModeInfo.AllowedPeriods.Length > 0 && _s.TrPeriods.TryGetValue(ModeInfo.Key, out var chosen) && ModeInfo.AllowedPeriods.Contains(chosen)
            ? chosen : ModeInfo.TrPeriod;

    /// <summary>Il sottomodo in uso (0 = A).</summary>
    private int SubMode =>
        ModeInfo.SubModeNames.Length > 0 && _s.SubModes.TryGetValue(ModeInfo.Key, out var chosen) && chosen >= 0 && chosen < ModeInfo.SubModeNames.Length
            ? chosen : ModeInfo.SubMode;

    /// <summary>La tolleranza in frequenza «F Tol» (Hz) in uso.</summary>
    public int FTol =>
        ModeInfo.DefaultFTol > 0 && _s.FTols.TryGetValue(ModeInfo.Key, out var chosen) && chosen is >= 1 and <= 1000 ? chosen : ModeInfo.DefaultFTol;

    public bool HasPeriods => ModeInfo.AllowedPeriods.Length > 0;
    public int[] PeriodChoices => ModeInfo.AllowedPeriods;

    /// <summary>Il periodo T/R scelto (secondi); cambiarlo ferma la trasmissione e riavvia la decodifica.</summary>
    public int PeriodChoice
    {
        get => TrPeriod;
        set
        {
            if (!ModeInfo.AllowedPeriods.Contains(value) || value == TrPeriod) return;
            Halt();
            _s.TrPeriods[ModeInfo.Key] = value;
            RaiseModeParameters();
            if (_s.Monitor) StartDecoder();
        }
    }

    public bool HasSubModes => ModeInfo.SubModeNames.Length > 0;
    public string[] SubModeChoices => ModeInfo.SubModeNames;

    /// <summary>Il sottomodo scelto («A», «B»…).</summary>
    public string SubModeName
    {
        get => HasSubModes ? ModeInfo.SubModeNames[SubMode] : "";
        set
        {
            var index = Array.IndexOf(ModeInfo.SubModeNames, value);
            if (index < 0 || index == SubMode) return;
            Halt();
            _s.SubModes[ModeInfo.Key] = index;
            RaiseModeParameters();
            if (_s.Monitor) StartDecoder();
        }
    }

    public bool HasFTol => ModeInfo.DefaultFTol > 0;

    /// <summary>«F Tol»: quanto lontano dalla frequenza di ricezione il decoder cerca (Hz).</summary>
    public string FTolText
    {
        get => FTol.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (!HasFTol) return;
            if (!int.TryParse(value, out var hz)) { Raise(); return; }
            _s.FTols[ModeInfo.Key] = Math.Clamp(hz, 1, 1000);
            Raise();
            if (_s.Monitor) StartDecoder();
        }
    }

    public bool IsMsk144 => Mode == DigitalMode.Msk144;

    /// <summary>MSK144 «Sh»: anche i messaggi brevi (MSK40).</summary>
    public bool ShortMessages
    {
        get => _s.ShortMessages;
        set { _s.ShortMessages = value; Raise(); if (_s.Monitor && IsMsk144) StartDecoder(); }
    }

    /// <summary>MSK144 «SWL»: anche i messaggi brevi fra altre stazioni.</summary>
    public bool Swl
    {
        get => _s.Swl;
        set { _s.Swl = value; Raise(); if (_s.Monitor && IsMsk144) StartDecoder(); }
    }

    /// <summary>
    /// «Rapporto»: il numero (da −50 a +49) che va nei messaggi Tx2 e Tx3 al posto di quello misurato; vuoto = quello misurato
    /// sul segnale del corrispondente.
    /// </summary>
    public string ReportText
    {
        get => _s.Report is { } r ? r.ToString("+00;-00;+00", CultureInfo.InvariantCulture) : "";
        set
        {
            var text = (value ?? "").Trim();
            if (text.Length == 0) _s.Report = null;
            else if (int.TryParse(text.Replace('−', '-'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var report))
                _s.Report = Math.Clamp(report, -50, 49);
            if (_sequencer != null) _sequencer.ReportOverride = _s.Report;
            Raise();
            RefreshSteps();
        }
    }

    private long? DialOf(DigitalMode mode) =>
        _radio != null && DigitalBands.Of(_radio.Radio.Frequency) is { } band && band.DialHz(mode) > 0 ? band.DialHz(mode) : null;

    public DigitalMode Mode => ModeInfo.Mode;

    /// <summary>In MSK144 il waterfall è il «Fast Graph» di WSJT-X (tempo in orizzontale, 30 s per pannello).</summary>
    public bool FastGraph => Mode == DigitalMode.Msk144;

    /// <summary>Si può anche trasmettere (non in WSPR e FST4W, che qui si ricevono soltanto).</summary>
    public bool CanTransmit => ModeInfo.CanTransmit;

    /// <summary>La durata del periodo (anche per la riga del waterfall che segna il cambio di periodo).</summary>
    public double PeriodSeconds => Ft8Period.PeriodSeconds(Mode, TrPeriod);

    /// <summary>La frequenza di chiamata del modo in una banda; senza una proposta si tiene quella della radio.</summary>
    private long DialFor(DigitalBand band) => band.DialHz(Mode) is var hz and > 0 ? hz : 0;

    /// <summary>Le bande della regione IARU scelta, con i loro limiti.</summary>
    public IReadOnlyList<DigitalBand> Bands
    {
        get
        {
            // Q65 e FST4 non hanno frequenze fisse: tutte le bande. Gli altri modi solo quelle in cui ne hanno una
            // (per esempio il MSK144 solo 6 m, 2 m e 70 cm).
            var fixedDial = Mode is not (DigitalMode.Q65 or DigitalMode.Fst4);
            return DigitalBands.For(_s.Region)
                .Where(b => !fixedDial || DialFor(b) > 0)
                .Where(b => _radio == null || _radio.Radio.CanReceive(DialFor(b) > 0 ? DialFor(b) : b.Ft8Hz)).ToArray();
        }
    }

    public RegionChoice[] RegionChoices { get; } =
    {
        new(1, DigitalBands.RegionName(1)), new(2, DigitalBands.RegionName(2)), new(3, DigitalBands.RegionName(3)),
    };

    public int Region
    {
        get => DigitalBands.ValidRegion(_s.Region);
        set
        {
            value = DigitalBands.ValidRegion(value);
            if (value == _s.Region) return;
            _s.Region = value;
            Raise();
            Raise(nameof(Bands));
            Raise(nameof(RadioText));
            Raise(nameof(DialStatus));
        }
    }

    public ICommand BandCommand { get; }

    /// <summary>La frequenza della radio in kHz (si può scrivere per cambiarla, dentro le bande della regione).</summary>
    public string DialText
    {
        get => _radio != null ? (_radio.Radio.Frequency / 1000.0).ToString("0.000", CultureInfo.InvariantCulture) : "";
        set
        {
            if (_radio is not { } r) return;
            var text = (value ?? "").Trim().Replace(',', '.');
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var kHz) || kHz <= 0)
            {
                Raise();
                return;
            }
            var hz = (long)Math.Round(kHz * 1000);
            if (DigitalBands.Of(hz, _s.Region) == null)
            {
                Status = L.F($"{Scales.FormatFrequency(hz)} è fuori dalle bande {DigitalBands.RegionName(_s.Region)}: non cambio la frequenza.");
                Raise();
                return;
            }
            r.Radio.TciSetFrequency(hz);
            if (_s.SetRadio)
            {
                r.Radio.TciSetMode("digu");
                r.Radio.TciSetDigitalBandwidth();
            }
            Raise();
        }
    }

    /// <summary>La banda della frequenza della radio nella regione scelta, o l'avviso che è fuori.</summary>
    public string DialStatus
    {
        get
        {
            if (_radio == null) return "";
            var hz = _radio.Radio.Frequency;
            return DigitalBands.Of(hz, _s.Region) is { } band ? $"{band.Label} · {band.RangeText}"
                : L.F($"fuori dalle bande {DigitalBands.RegionName(_s.Region)}");
        }
    }

    private void SetBand(DigitalBand band)
    {
        if (_radio is not { } r)
        {
            Status = L.T("Scegli prima la radio.");
            return;
        }
        var dial = DialFor(band);
        if (dial > 0) r.Radio.TciSetFrequency(dial);
        if (_s.SetRadio)
        {
            r.Radio.TciSetMode("digu");
            r.Radio.TciSetDigitalBandwidth();
        }
        Status = dial > 0
            ? L.F($"Radio su {Scales.FormatFrequency(dial)} ({ModeName}, {band.Label}).")
            : L.F($"{ModeName} non ha una frequenza di chiamata fissa in {band.Label}: sintonizza la radio sulla frequenza concordata.");
    }

    public bool SetRadio
    {
        get => _s.SetRadio;
        set { _s.SetRadio = value; Raise(); }
    }

    public string HeaderText
    {
        get
        {
            var band = _radio != null ? DigitalBands.Of(_radio.Radio.Frequency, _s.Region) : null;
            return band != null ? $"{ModeName} {band.Label}" : ModeName;
        }
    }

    public string MyCall
    {
        get => _s.MyCall;
        set
        {
            var call = (value ?? "").Trim().ToUpperInvariant();
            if (call == _s.MyCall) return;
            Halt();
            _s.MyCall = call;
            Raise();
        }
    }

    public string MyGrid
    {
        get => _s.MyGrid;
        set
        {
            var grid = (value ?? "").Trim().ToUpperInvariant();
            if (grid == _s.MyGrid) return;
            Halt();
            _s.MyGrid = grid;
            Raise();
        }
    }

    public string DxCall { get => _dxCall; set { _dxCall = (value ?? "").Trim().ToUpperInvariant(); Raise(); } }
    public string DxGrid { get => _dxGrid; set { _dxGrid = (value ?? "").Trim().ToUpperInvariant(); Raise(); } }

    public string RxHzText
    {
        get => _s.RxHz.ToString(CultureInfo.InvariantCulture);
        set { if (int.TryParse(value, out var hz)) SetFrequencies(hz, true, false); else Raise(); }
    }

    public string TxHzText
    {
        get => _s.TxHz.ToString(CultureInfo.InvariantCulture);
        set { if (int.TryParse(value, out var hz)) SetFrequencies(hz, false, true); else Raise(); }
    }

    public int RxHz => _s.RxHz;
    public int TxHz => _s.TxHz;

    public void SetFrequencies(int hz, bool rx, bool tx)
    {
        hz = Math.Clamp(hz, 0, DigitalWaterfallHz);
        if (rx) _s.RxHz = hz;
        if (tx) _s.TxHz = hz;
        if (_sequencer != null) _sequencer.TxFrequencyHz = _s.TxHz;
        foreach (var name in new[] { nameof(RxHz), nameof(TxHz), nameof(RxHzText), nameof(TxHzText) }) Raise(name);
    }

    private const int DigitalWaterfallHz = 3000;

    public bool TxEven
    {
        get => _s.TxEven;
        set { _s.TxEven = value; Raise(); Raise(nameof(PeriodText)); }
    }

    public int TxLevel
    {
        get => _s.TxLevel;
        set { _s.TxLevel = Math.Clamp(value, 1, 100); Raise(); }
    }

    public bool ContinueCq
    {
        get => _s.ContinueCq;
        set { _s.ContinueCq = value; if (_sequencer != null) _sequencer.ContinueCq = value; Raise(); }
    }

    public string PeriodText => L.F($"{ModeName} · periodi di {PeriodSeconds:0.#} s · CQ nel periodo {(_s.TxEven ? L.T("pari") : L.T("dispari"))}");

    // ---------- Ascolto e decodifica ----------

    public ObservableCollection<DecodeRow> BandActivity { get; } = new();
    public ObservableCollection<DecodeRow> RxFrequency { get; } = new();
    public ObservableCollection<QsoRow> Qsos { get; } = new();

    public bool Monitor
    {
        get => _s.Monitor;
        set
        {
            if (value == _s.Monitor) return;
            _s.Monitor = value;
            if (value) StartDecoder();
            else
            {
                Halt();
                StopDecoder();
            }
            Raise();
            Raise(nameof(BadgeText));
            Raise(nameof(IsListening));
        }
    }

    public bool IsListening => _s.Monitor && _radio != null;

    public string BadgeText => _transmitting ? "TX" : _radio == null ? L.T("NESSUNA RADIO") : _s.Monitor ? L.T("ASCOLTO") : L.T("FERMO");

    private Ft8DecodeOptions BuildOptions() => new()
    {
        RxFrequencyHz = _s.RxHz,
        MyCall = _s.MyCall,
        HisCall = _sequencer?.DxCall ?? "",
        HisGrid = _sequencer?.DxGrid ?? "",
        QsoProgress = _sequencer?.QsoProgress ?? 0,
        Depth = 3,
        // La decodifica «a priori» inventa volentieri messaggi per il mio nominativo dal solo rumore: serve soltanto
        // quando si sa chi si sta chiamando.
        EnableAp = !string.IsNullOrEmpty(_sequencer?.DxCall),
    };

    /// <summary>
    /// Decodifiche da ignorare perché quasi certamente sbagliate (rumore preso per un messaggio): quelle a priori con la
    /// qualità che WSJT-X segna con «?», e quelle che non sono un messaggio standard (testo libero, «R locatore»…).
    /// </summary>
    public static bool IsDoubtful(Ft8Decode decode, Ft8ParsedMessage parsed, DigitalMode mode = DigitalMode.Ft8)
    {
        // WSPR e FST4W non hanno messaggi di QSO ma «nominativo locatore potenza»: si tengono tutti.
        if (mode is DigitalMode.Wspr or DigitalMode.Fst4W) return false;
        if (parsed.Kind == Ft8MessageKind.Other) return true;
        // Il «?» di WSJT-X sulle decodifiche a priori di bassa qualità (negli altri modi la qualità vale altro).
        return mode is DigitalMode.Ft8 or DigitalMode.Ft4 or DigitalMode.Fst4 && decode.ApType != 0 && decode.Quality < 0.17f;
    }

    private void StartDecoder()
    {
        StopDecoder();
        var info = ModeInfo;
        var decoder = info.Mode switch
        {
            DigitalMode.Q65 => new Ft8RealtimeDecoder(BuildOptions(), mode: info.Mode,
                q65: new Ft8Decoder.Dsp.Q65DecodeOptions { TrPeriod = TrPeriod, SubMode = SubMode, Ntol = FTol }),
            DigitalMode.Fst4 or DigitalMode.Fst4W => new Ft8RealtimeDecoder(BuildOptions(), mode: info.Mode,
                fst4: new Ft8Decoder.Dsp.Fst4DecodeOptions { TrPeriod = TrPeriod, Ntol = FTol }),
            DigitalMode.Jt65 => new Ft8RealtimeDecoder(BuildOptions(), mode: info.Mode,
                jt65: new Ft8Decoder.Dsp.Jt65Options { SubMode = SubMode, Ntol = FTol }),
            DigitalMode.Jt9 => new Ft8RealtimeDecoder(BuildOptions(), mode: info.Mode, jt9: new Ft8Decoder.Dsp.Jt9Options { Ntol = FTol }),
            // Meteor scatter: «Sh» = anche i messaggi brevi (MSK40), «SWL» = anche quelli fra altre stazioni.
            DigitalMode.Msk144 => new Ft8RealtimeDecoder(BuildOptions(), mode: info.Mode, mskTrPeriod: TrPeriod,
                msk144: new Ft8Decoder.Dsp.Msk144Options { Ntol = FTol, ShortMessages = _s.ShortMessages, Swl = _s.Swl }),
            _ => new Ft8RealtimeDecoder(BuildOptions(), mode: info.Mode),
        };
        decoder.Decoded += d => _dispatcher.BeginInvoke(() => { if (ReferenceEquals(decoder, _decoder)) OnDecoded(d); });
        decoder.StageCompleted += done => _dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(decoder, _decoder) && done.Stage == decoder.FinalStage) Decide(done.PeriodStartUtc.AddSeconds(PeriodSeconds));
        });
        decoder.Error += ex => _dispatcher.BeginInvoke(() => Status = L.T("Errore del decoder: ") + ex.Message);
        _decoder = decoder;
        _rx.Reset();
        Raise(nameof(IsListening));
    }

    private void StopDecoder()
    {
        var decoder = _decoder;
        _decoder = null;
        decoder?.Dispose();
    }

    /// <summary>Per le prove: aspetta che il decoder abbia finito i passaggi in coda.</summary>
    public bool WaitDecoderIdle(TimeSpan timeout) => _decoder?.WaitIdle(timeout) ?? true;

    private void OnDecoded(Ft8RealtimeDecode d)
    {
        var message = d.Decode.Message;
        var beacon = !ModeInfo.Standard;
        var parsed = beacon ? default : Ft8ParsedMessage.Parse(message);
        if (IsDoubtful(d.Decode, parsed, Mode)) return;
        // Meteor scatter: la stessa decodifica può tornare nei passaggi successivi dello stesso periodo.
        if (Mode == DigitalMode.Msk144 && BandActivity.Any(r => r.Period == d.PeriodStartUtc && r.Message == message)) return;
        var mine = _s.MyCall.Length > 0 && (parsed.To == _s.MyCall || message.StartsWith(_s.MyCall + " ", StringComparison.Ordinal));
        var kind = mine ? DecodeKind.ToMe : parsed.Kind == Ft8MessageKind.Cq ? DecodeKind.Cq : DecodeKind.Normal;
        var row = new DecodeRow(d.PeriodStartUtc, d.Decode, kind, beacon);
        if (!beacon) _sequencer?.OnDecode(d.PeriodStartUtc, d.Decode);
        if (mine) _lastActivity = DateTime.UtcNow;
        BandActivity.Add(row);
        while (BandActivity.Count > MaxRows) BandActivity.RemoveAt(0);
        var dx = _sequencer?.DxCall;
        if (mine || Math.Abs(row.Hz - _s.RxHz) <= 30 || (dx != null && parsed.From == dx))
        {
            RxFrequency.Add(row);
            while (RxFrequency.Count > MaxRows) RxFrequency.RemoveAt(0);
        }
    }

    /// <summary>Un messaggio trasmesso da noi, in colore diverso, fra quelli della frequenza di ricezione.</summary>
    public void AddSentRow(DateTime period, int hz, string text)
    {
        RxFrequency.Add(new DecodeRow(period, new Ft8Decode(0, 0f, hz, 3, 0, 1f, text), DecodeKind.Sent));
        while (RxFrequency.Count > MaxRows) RxFrequency.RemoveAt(0);
    }

    /// <summary>Per le fotografie del programma: messaggi e un QSO di esempio, senza radio.</summary>
    public void ShowDemo()
    {
        var period = Ft8Period.StartOf(DateTime.UtcNow, Mode, TrPeriod).AddSeconds(-PeriodSeconds);
        void Add(int snr, float dt, float hz, string text)
        {
            var parsed = Ft8ParsedMessage.Parse(text);
            var mine = _s.MyCall.Length > 0 && text.StartsWith(_s.MyCall + " ", StringComparison.Ordinal);
            var row = new DecodeRow(period, new Ft8Decode(snr, dt, hz, 3, 0, 0.9f, text),
                mine ? DecodeKind.ToMe : parsed.Kind == Ft8MessageKind.Cq ? DecodeKind.Cq : DecodeKind.Normal);
            BandActivity.Add(row);
            if (mine || Math.Abs(hz - _s.RxHz) <= 30) RxFrequency.Add(row);
        }
        Add(-3, 0.2f, 612, "CQ DX JA1XYZ PM95");
        Add(-11, 0.1f, 1043, "CQ K1ABC FN42");
        Add(2, -0.1f, 1500, $"{_s.MyCall} OK2XYZ JN89");
        Add(-15, 0.3f, 1788, "DL1ABC SP9ZZZ R-08");
        Add(-7, 0.2f, 2105, "CQ EA3ABC JN11");
        Add(-19, 0.4f, 2490, "F5XYZ G4ABC 73");
        AddSentRow(period.AddSeconds(PeriodSeconds), _s.TxHz, $"OK2XYZ {_s.MyCall} -06");
        Qsos.Add(new QsoRow("11:45", "DL2ABC", "JO62", "-08", "-12", "20"));
        Qsos.Add(new QsoRow("11:52", "OK1XYZ", "JO70", "-15", "-10", "20"));
        Status = L.T("Esempio di messaggi: la radio qui non manda audio.");
        // Un QSO in corso, per mostrare i passi della sequenza.
        if (EnsureSequencer() is { } sequencer)
        {
            sequencer.Call("OK2XYZ", Ft8Slot.Odd, "JN89");
            sequencer.SetStep(Ft8QsoState.Report, Ft8Slot.Odd);
            RefreshSteps();
        }
        // Un po' di audio di esempio per il waterfall: segnali FT8 a frequenze diverse, in rumore.
        var random = new Random(7);
        var audio = new short[15 * DigitalRx.SampleRate];
        for (var i = 0; i < audio.Length; i++) audio[i] = (short)random.Next(-700, 700);
        var encoder = new Ft8Encoder(Mode, TrPeriod, SubMode) { MyCall = "IU4QRW" };
        foreach (var (text, hz, gain) in new[]
                 {
                     ("CQ DX JA1XYZ PM95", 612f, 5000f), ("CQ K1ABC FN42", 1043f, 3000f), ("IU4QRW OK2XYZ JN89", 1500f, 7000f),
                     ("DL1ABC SP9ZZZ R-08", 1788f, 2500f), ("CQ EA3ABC JN11", 2105f, 4000f), ("F5XYZ G4ABC 73", 2490f, 1600f),
                 })
        {
            var wave = Ft8Encoder.Synthesize(encoder.Encode(text), hz, DigitalRx.SampleRate);
            for (var i = 0; i < wave.Length && i < audio.Length; i++) audio[i] = (short)Math.Clamp(audio[i] + wave[i] * gain, short.MinValue, short.MaxValue);
        }
        var position = 0;
        var feeder = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) => { }, _dispatcher);
        feeder.Tick += (_, _) =>
        {
            var chunk = new short[DigitalRx.SampleRate / 2];
            Array.Copy(audio, position, chunk, 0, Math.Min(chunk.Length, audio.Length - position));
            position = (position + chunk.Length) % audio.Length;
            Spectrum?.Invoke(chunk);
        };
        feeder.Start();
    }

    // ---------- QSO ----------

    private bool ValidCall(string call) => call.Length is >= 3 and <= 13 && call.Any(char.IsDigit) && call.All(c => char.IsAsciiLetterOrDigit(c) || c == '/');

    private Ft8QsoSequencer? EnsureSequencer()
    {
        var key = (_s.MyCall, _s.MyGrid.Length >= 4 ? _s.MyGrid[..4] : "", $"{ModeInfo.Key}/{TrPeriod}/{SubMode}");
        if (_sequencer != null && _sequencerKey == key) return _sequencer;
        if (!ValidCall(_s.MyCall))
        {
            Status = L.T("Scrivi il tuo nominativo (e il locatore) in alto.");
            return null;
        }
        var sequencer = new Ft8QsoSequencer(_s.MyCall, _s.MyGrid)
            { Mode = Mode, TrPeriod = TrPeriod, ContinueCq = _s.ContinueCq, TxFrequencyHz = _s.TxHz, ReportOverride = _s.Report };
        sequencer.Info += text => _dispatcher.BeginInvoke(() => { if (ReferenceEquals(sequencer, _sequencer)) Status = text; });
        sequencer.QsoLogged += qso => _dispatcher.BeginInvoke(() => OnQso(sequencer, qso));
        _sequencer = sequencer;
        _sequencerKey = key;
        return sequencer;
    }

    private bool PrepareTx()
    {
        if (_radio == null)
        {
            Status = L.T("Scegli prima la radio.");
            return false;
        }
        if (!CanTransmit)
        {
            Status = L.F($"{ModeName} qui si riceve soltanto: non trasmetto.");
            return false;
        }
        if (EnsureSequencer() is not { } sequencer) return false;
        if (!_s.Monitor) Monitor = true;
        sequencer.TxFrequencyHz = _s.TxHz;
        sequencer.ContinueCq = _s.ContinueCq;
        sequencer.ReportOverride = _s.Report;
        return true;
    }

    public bool TxEnabled
    {
        get => _txEnabled;
        private set
        {
            if (!Set(ref _txEnabled, value)) return;
            _lastActivity = DateTime.UtcNow;
            if (!value) _lastRequest = null;
            Raise(nameof(NextText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string NextText => _txEnabled && _lastRequest != null ? $"{_lastRequest.Step}: {_lastRequest.Message}" : "";

    public ICommand CqCommand { get; }
    public ICommand HaltCommand { get; }
    public ICommand TuneCommand { get; }
    public ICommand CallCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand OpenLogCommand { get; }

    public void CallCq()
    {
        if (!PrepareTx()) return;
        _sequencer!.CallCq(_s.TxEven ? Ft8Slot.Even : Ft8Slot.Odd);
        _lastDecided = DateTime.MinValue;
        TxEnabled = true;
        Status = L.F($"CQ nel periodo {(_s.TxEven ? L.T("pari") : L.T("dispari"))}: trasmetto dal prossimo.");
    }

    public void CallStation(string call)
    {
        call = (call ?? "").Trim().ToUpperInvariant();
        if (call.Length == 0)
        {
            Status = L.T("Scrivi il nominativo da chiamare.");
            return;
        }
        if (!PrepareTx()) return;
        _sequencer!.Call(call, null, _dxGrid.Length >= 4 ? _dxGrid[..4] : null);
        _lastDecided = DateTime.MinValue;
        Chosen(call, L.F($"Aspetto di sentire {call} per chiamarlo nel periodo giusto."));
    }

    /// <summary>
    /// Un corrispondente è stato scelto: con «Trasmetti subito» si va in trasmissione, altrimenti si aspetta che sia
    /// l'operatore ad abilitarla con «Abilita TX».
    /// </summary>
    private void Chosen(string call, string started)
    {
        _dxCall = call;
        Raise(nameof(DxCall));
        if (_s.AutoTx)
        {
            TxEnabled = true;
            Status = started;
        }
        else
        {
            TxEnabled = false;
            Status = L.F($"Scelto {call}: premi «Abilita TX» quando vuoi trasmettere.");
        }
        RefreshSteps();
        SendLog4OmStatus(DateTime.UtcNow);
    }

    /// <summary>Il tasto «Tx sul corrispondente» c'è solo in FT8 e FT4.</summary>
    public bool HasMoveTx => Mode is DigitalMode.Ft8 or DigitalMode.Ft4;

    /// <summary>
    /// Acceso: con il doppio clic su un messaggio (FT8, FT4) anche la frequenza di trasmissione va su quella del corrispondente.
    /// Spento, di base: cambia solo la ricezione e si trasmette dove si è.
    /// </summary>
    public bool MoveTx
    {
        get => _s.MoveTx;
        set { _s.MoveTx = value; Raise(); }
    }

    public bool AutoTx
    {
        get => _s.AutoTx;
        set { _s.AutoTx = value; Raise(); }
    }

    public ICommand EnableTxCommand { get; }
    public ICommand SelectStepCommand { get; }

    /// <summary>«Abilita TX»: il programma trasmette dal prossimo periodo utile; premuto di nuovo, smette.</summary>
    public void ToggleEnableTx()
    {
        if (_txEnabled)
        {
            TxEnabled = false;
            _txCts?.Cancel();
            Status = L.T("Trasmissione disabilitata.");
            return;
        }
        if (_sequencer == null || _sequencer.State is Ft8QsoState.Idle)
        {
            Status = L.T("Prima scegli un messaggio (doppio clic), un passo Tx o «CQ».");
            return;
        }
        if (!PrepareTx()) return;
        _lastDecided = DateTime.MinValue;
        TxEnabled = true;
        Status = L.T("Trasmissione abilitata: parto dal prossimo periodo.");
    }

    // ---------- I passi della sequenza ----------

    public ObservableCollection<StepRow> Steps { get; } = new();

    private void RefreshSteps()
    {
        var preview = _sequencer?.Preview();
        var state = _sequencer?.State ?? Ft8QsoState.Idle;
        foreach (var row in Steps)
        {
            row.Message = preview?.FirstOrDefault(p => p.State == row.State).Message ?? "";
            // Mentre si aspetta di sentire il corrispondente il prossimo passo è Tx1.
            row.IsCurrent = state == row.State || (state == Ft8QsoState.Hunting && row.State == Ft8QsoState.Replying);
        }
    }

    /// <summary>L'operatore sceglie a mano il passo (Tx1…Tx6) da trasmettere; la sequenza poi prosegue da lì.</summary>
    public void SelectStep(StepRow row)
    {
        if (!PrepareTx()) return;
        var sequencer = _sequencer!;
        if (!sequencer.SetStep(row.State, _s.TxEven ? Ft8Slot.Even : Ft8Slot.Odd))
        {
            Status = L.T("Prima scegli il corrispondente: doppio clic su un suo messaggio, oppure scrivi il nominativo e premi «Chiama».");
            return;
        }
        _lastDecided = DateTime.MinValue;
        RefreshSteps();
        if (_s.AutoTx)
        {
            TxEnabled = true;
            Status = L.F($"Passo {row.Step}: {row.Message}");
        }
        else Status = L.F($"Passo {row.Step} scelto: premi «Abilita TX» per trasmetterlo.");
    }

    /// <summary>Doppio clic su un messaggio: risponde a quel corrispondente (come WSJT-X).</summary>
    public void Answer(DecodeRow? row)
    {
        if (row == null || row.Kind == DecodeKind.Sent) return;
        // In FT8 e FT4 si trasmette dove si è, salvo «Tx sul corrispondente»; negli altri modi la Tx segue la Rx.
        SetFrequencies(row.Hz, true, HasMoveTx ? _s.MoveTx : true);
        var parsed = Ft8ParsedMessage.Parse(row.Message);
        if (parsed.Kind == Ft8MessageKind.Other || parsed.From.Length == 0 || parsed.From == _s.MyCall) return;
        if (!PrepareTx()) return;
        var sequencer = _sequencer!;
        var slot = Ft8Period.SlotOf(row.Period, Mode, TrPeriod);
        var ours = slot == Ft8Slot.Even ? Ft8Slot.Odd : Ft8Slot.Even;
        sequencer.Call(parsed.From, ours, parsed.Grid);
        // Se ci stava chiamando o ci ha mandato un rapporto, la risposta riparte da lì.
        if (row.Kind == DecodeKind.ToMe) sequencer.OnDecode(row.Period, row.Decode);
        _lastDecided = DateTime.MinValue;
        Chosen(parsed.From, L.F($"Rispondo a {parsed.From}."));
    }

    public void Halt()
    {
        _sequencer?.Stop();
        TxEnabled = false;
        _txCts?.Cancel();
    }

    /// <summary>
    /// La domanda «Mettere a log il QSO?»: compare sempre, quando il QSO è finito (dopo RRR, RR73 o 73). Senza una
    /// finestra (per le prove) il QSO si registra.
    /// </summary>
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => true;

    private readonly Queue<Ft8QsoLog> _toConfirm = new();
    private bool _asking;

    private void OnQso(Ft8QsoSequencer sequencer, Ft8QsoLog qso)
    {
        if (!ReferenceEquals(sequencer, _sequencer)) return;
        _toConfirm.Enqueue(qso);
        // La domanda è una finestra che lascia girare il programma: un secondo QSO aspetta il suo turno.
        if (_asking) return;
        _asking = true;
        try
        {
            while (_toConfirm.TryDequeue(out var next)) AskAndLog(next);
        }
        finally { _asking = false; }
    }

    /// <summary>Chiede «Mettere a log il QSO?» e, se la risposta è sì, lo registra.</summary>
    public void AskAndLog(Ft8QsoLog qso)
    {
        var band = DigitalBands.Of((_radio?.Radio.Frequency ?? 0) + (long)qso.TxFrequencyHz)?.Label ?? "";
        var sent = qso.ReportSent.ToString("+00;-00", CultureInfo.InvariantCulture);
        var received = qso.ReportReceived?.ToString("+00;-00", CultureInfo.InvariantCulture) ?? "—";
        var details = string.Join(", ", new[] { qso.DxGrid, Dxcc.Country(qso.DxCall) }.Where(s => !string.IsNullOrEmpty(s)));
        var grid = details.Length == 0 ? "" : $" ({details})";
        var question = L.F($"QSO con {qso.DxCall}{grid} su {band} in {ModeName}: rapporto inviato {sent}, ricevuto {received}.") +
                       "\n\n" + L.T("Metterlo a log?");
        if (Confirm(L.T("Mettere a log il QSO?"), question)) LogQso(qso);
        else Status = L.F($"QSO con {qso.DxCall} non messo a log.");
    }

    // ---------- Registro: file ADIF e Log4OM ----------

    public bool Log4Om
    {
        get => _s.Log4Om;
        set { _s.Log4Om = value; Raise(); }
    }

    /// <summary>Dove mandare i QSO per Log4OM: «indirizzo:porta» (di base 127.0.0.1:2237, la porta di WSJT-X).</summary>
    public string Log4OmAddress
    {
        get => $"{_s.Log4OmHost}:{_s.Log4OmPort}";
        set
        {
            var text = (value ?? "").Trim();
            var colon = text.LastIndexOf(':');
            var host = colon >= 0 ? text[..colon].Trim() : text;
            var port = colon >= 0 && int.TryParse(text[(colon + 1)..], out var p) && p is > 0 and <= 65535 ? p : _s.Log4OmPort;
            if (host.Length > 0) (_s.Log4OmHost, _s.Log4OmPort) = (host, port);
            Raise();
        }
    }

    private string _statusDx = "", _statusGrid = "";
    private DateTime _statusAt;

    /// <summary>
    /// Con Log4OM acceso gli si dice (messaggio «Stato» di WSJT-X) chi si sta cercando di contattare: lui ne cerca i dati
    /// e il locatore e può dare il puntamento preciso dell'antenna. Si manda quando il corrispondente cambia o se ne trova
    /// il locatore, e una volta a periodo finché dura; finito il QSO (o fermata la sequenza) si manda il nominativo vuoto.
    /// </summary>
    private void SendLog4OmStatus(DateTime now, bool force = false)
    {
        if (!_s.Log4Om)
        {
            _statusDx = _statusGrid = "";
            return;
        }
        var dx = _sequencer?.DxCall ?? "";
        var grid = _sequencer?.DxGrid ?? "";
        if (grid.Length == 0 && dx.Length > 0 && _dxGrid.Length > 0 && dx == _dxCall) grid = _dxGrid;
        if (dx.Length == 0 && _statusDx.Length == 0) return;
        var changed = dx != _statusDx || grid != _statusGrid;
        if (!force && !changed && now - _statusAt < TimeSpan.FromSeconds(PeriodSeconds)) return;
        (_statusDx, _statusGrid, _statusAt) = (dx, grid, now);
        var packet = WsjtxUdp.Status("IU4QRW", (ulong)(_radio?.Radio.Frequency ?? 0), ModeInfo.Udp, dx, grid, _txEnabled, _transmitting,
            _s.Monitor, (uint)_s.RxHz, (uint)_s.TxHz, _s.MyCall, _s.MyGrid, (uint)Math.Round(PeriodSeconds));
        WsjtxUdp.Send(_s.Log4OmHost, _s.Log4OmPort, packet);
    }

    /// <summary>Registra un QSO: lo scrive nel file ADIF, lo aggiunge all'elenco e, se acceso, lo manda a Log4OM.</summary>
    public void LogQso(Ft8QsoLog qso)
    {
        var dial = _radio?.Radio.Frequency ?? 0;
        var line = AdifLog.Format(qso, Mode, dial, _s.MyCall, _s.MyGrid);
        var saved = AdifLog.Append(AdifLog.DefaultPath, line);
        var band = DigitalBands.Of(dial + (long)qso.TxFrequencyHz)?.Adif ?? "";
        var sent = qso.ReportSent.ToString("+00;-00", CultureInfo.InvariantCulture);
        var received = qso.ReportReceived?.ToString("+00;-00", CultureInfo.InvariantCulture) ?? "";
        Qsos.Add(new QsoRow(qso.StartUtc.ToString("HH:mm", CultureInfo.InvariantCulture), qso.DxCall, qso.DxGrid ?? "", sent, received, band));
        var forwarded = "";
        if (_s.Log4Om)
        {
            const string id = "IU4QRW";
            var packets = new[]
            {
                WsjtxUdp.QsoLogged(id, qso.EndUtc, qso.DxCall, qso.DxGrid ?? "", (ulong)(dial + (long)qso.TxFrequencyHz), ModeInfo.Udp,
                    sent, received, qso.StartUtc, _s.MyCall, _s.MyGrid),
                WsjtxUdp.LoggedAdif(id, line, "IU4QRW Radio station Control"),
            };
            forwarded = WsjtxUdp.Send(_s.Log4OmHost, _s.Log4OmPort, packets)
                ? L.F($" Mandato a Log4OM ({_s.Log4OmHost}:{_s.Log4OmPort}).")
                : L.T(" Non riesco a mandarlo a Log4OM: controlla l'indirizzo.");
        }
        Status = (saved ? L.F($"QSO con {qso.DxCall} registrato.") : L.F($"QSO con {qso.DxCall}: non riesco a scrivere il registro ADIF.")) + forwarded;
        _lastActivity = DateTime.UtcNow;
    }

    // ---------- Waterfall ----------

    public int WaterfallContrast
    {
        get => _s.WaterfallContrast;
        set { _s.WaterfallContrast = Math.Clamp(value, 0, 100); Raise(); }
    }

    public int WaterfallBrightness
    {
        get => _s.WaterfallBrightness;
        set { _s.WaterfallBrightness = Math.Clamp(value, 0, 100); Raise(); }
    }

    private void OpenLog()
    {
        var path = AdifLog.DefaultPath;
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else Status = L.T("Nessun QSO registrato finora.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Status = L.T("Non riesco ad aprire la cartella: ") + ex.Message;
        }
    }

    // ---------- Decisione e trasmissione ----------

    /// <summary>Decide che cosa trasmettere nel periodo che inizia a <paramref name="period"/>.</summary>
    public void Decide(DateTime period)
    {
        if (period <= _lastDecided) return;
        if (!_txEnabled || _sequencer == null || _transmitting) return;
        _lastDecided = period;
        var request = _sequencer.Next(period);
        RefreshSteps();
        if (request == null)
        {
            // Finito (senza ricominciare da CQ): la trasmissione si spegne.
            if (_sequencer.State == Ft8QsoState.Idle) TxEnabled = false;
            return;
        }
        _lastRequest = request;
        Raise(nameof(NextText));
        StartTransmit(request.Message, period);
    }

    private void StartTransmit(string text, DateTime period)
    {
        if (_radio is not { } radio) return;
        var encoder = new Ft8Encoder(Mode, TrPeriod, SubMode) { MyCall = _s.MyCall, DxCall = _sequencer?.DxCall ?? "" };
        var message = encoder.Encode(text);
        if (!message.IsValid)
        {
            Status = L.F($"Messaggio non trasmettibile: {text}");
            TxEnabled = false;
            return;
        }
        var (hz, level, lead, mode) = (_s.TxHz, _s.TxLevel / 100f, _s.TxDelayMs, Mode);
        BeginTransmission(radio.Radio, L.F($"Trasmetto: {message.Sent}"),
            (rate, token) => SendMessage(radio.Radio, message, period, hz, level, lead, mode, rate, token));
    }

    private void BeginTransmission(ITciRadio radio, string status, Func<int, CancellationToken, string?> body)
    {
        var cts = new CancellationTokenSource();
        _txCts = cts;
        _transmitting = true;
        Status = status;
        Raise(nameof(IsTransmitting));
        Raise(nameof(BadgeText));
        _ = Task.Factory.StartNew(() =>
        {
            string? failure;
            try { failure = body(radio.ProgramAudioRate, cts.Token); }
            catch (Exception ex) { failure = ex.Message; }
            _dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_txCts, cts)) _txCts = null;
                _transmitting = false;
                _tuning = false;
                Raise(nameof(IsTransmitting));
                Raise(nameof(BadgeText));
                Raise(nameof(IsTuning));
                if (failure != null)
                {
                    Status = failure;
                    // Arrivare tardi in un periodo non ferma la sequenza; un rifiuto del PTT o un errore sì.
                    if (failure != TooLate) TxEnabled = false;
                }
                else if (!cts.IsCancellationRequested) Status = L.T("Trasmissione finita, torno in ricezione.");
                else Status = L.T("Trasmissione interrotta.");
                cts.Dispose();
            });
        }, TaskCreationOptions.LongRunning);
    }

    private string? Key(ITciRadio radio, out bool keyed)
    {
        var ok = false;
        _dispatcher.Invoke(() => ok = radio.TciPtt(true, true));
        keyed = ok;
        return ok ? null : L.T("Trasmissione rifiutata: controlla «PTT dai programmi», STOP TX, l'antenna e che la radio sia collegata.");
    }

    private void Unkey(ITciRadio radio)
    {
        try { _dispatcher.Invoke(() => radio.TciPtt(false, false)); }
        catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException) { }
    }

    /// <summary>Aspetta l'ora UTC indicata; falso se nel frattempo si è annullato.</summary>
    private static bool WaitUntil(DateTime utc, CancellationToken token)
    {
        while (true)
        {
            if (token.IsCancellationRequested) return false;
            var remaining = (utc - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0) return true;
            if (remaining > 20) token.WaitHandle.WaitOne((int)(remaining - 15));
            else Thread.SpinWait(200);
        }
    }

    private static string TooLate => L.T("Troppo tardi per trasmettere in questo periodo: aspetto il prossimo.");

    private string? SendMessage(ITciRadio radio, Ft8TxMessage message, DateTime period, int hz, float level, int leadMs,
        DigitalMode mode, int rate, CancellationToken token)
    {
        if (rate <= 0) return L.T("La radio non manda e non riceve audio dal PC: scegli le schede audio nella sua scheda.");
        var wave = Ft8Encoder.Synthesize(message, hz);
        for (var i = 0; i < wave.Length; i++) wave[i] *= level;
        var radioWave = new Resampler(Ft8Encoder.TxSampleRate, rate).Process(wave);
        var audioStart = period.AddSeconds(Ft8Period.TxAudioDelaySeconds(mode, message.TrPeriod));
        var maxLate = mode == DigitalMode.Ft4 ? 1.0 : 2.0;
        if ((DateTime.UtcNow - audioStart).TotalSeconds > maxLate) return TooLate;
        var keyed = false;
        try
        {
            if (!WaitUntil(audioStart.AddMilliseconds(-leadMs), token)) return null;
            if (Key(radio, out keyed) is { } refused) return refused;
            if (!WaitUntil(audioStart, token)) return null;
            // Il messaggio che parte compare nell'elenco della frequenza di ricezione.
            _dispatcher.BeginInvoke(() => AddSentRow(period, hz, message.Sent));
            var skip = (int)Math.Max(0, (DateTime.UtcNow - audioStart).TotalSeconds * rate);
            if (!SendPaced(radio, radioWave, rate, audioStart, skip, token)) return null;
            // Il tempo che l'ultimo audio impiega ad arrivare alla radio.
            token.WaitHandle.WaitOne(300);
            return null;
        }
        finally
        {
            if (keyed) Unkey(radio);
        }
    }

    /// <summary>Manda l'audio alla radio a pezzi di 20 ms, ognuno all'ora in cui va riprodotto.</summary>
    private static bool SendPaced(ITciRadio radio, float[] wave, int rate, DateTime audioStart, int skip, CancellationToken token)
    {
        var chunk = Math.Max(1, rate / 50);
        for (var position = Math.Min(skip, wave.Length); position < wave.Length; position += chunk)
        {
            // Un po' in anticipo, per tenere pieno il buffer della radio.
            if (!WaitUntil(audioStart.AddSeconds(position / (double)rate - 0.04), token)) return false;
            var count = Math.Min(chunk, wave.Length - position);
            radio.SendProgramAudio(Resampler.ToPcm16(wave.AsSpan(position, count)));
        }
        return true;
    }

    public bool IsTuning => _tuning;

    /// <summary>«Tune»: un tono fisso alla frequenza di trasmissione, per regolare livello e ALC. Un secondo clic lo ferma.</summary>
    public void ToggleTune()
    {
        if (_tuning || _transmitting)
        {
            _txCts?.Cancel();
            return;
        }
        if (_radio is not { } radio)
        {
            Status = L.T("Scegli prima la radio.");
            return;
        }
        Halt();
        var (hz, level, lead) = (_s.TxHz, _s.TxLevel / 100f, _s.TxDelayMs);
        _tuning = true;
        Raise(nameof(IsTuning));
        BeginTransmission(radio.Radio, L.F($"Tune a {hz} Hz: premi di nuovo «Tune» per fermarlo."), (rate, token) =>
        {
            if (rate <= 0) return L.T("La radio non manda e non riceve audio dal PC: scegli le schede audio nella sua scheda.");
            var keyed = false;
            try
            {
                if (Key(radio.Radio, out keyed) is { } refused) return refused;
                if (!WaitUntil(DateTime.UtcNow.AddMilliseconds(lead), token)) return null;
                var start = DateTime.UtcNow;
                var chunk = Math.Max(1, rate / 50);
                var phase = 0.0;
                var step = 2 * Math.PI * hz / rate;
                const int limitSeconds = 20;
                for (var position = 0; position < limitSeconds * rate; position += chunk)
                {
                    if (!WaitUntil(start.AddSeconds(position / (double)rate - 0.04), token)) return null;
                    var block = new float[chunk];
                    for (var i = 0; i < chunk; i++, phase += step) block[i] = (float)(Math.Sin(phase) * level);
                    radio.Radio.SendProgramAudio(Resampler.ToPcm16(block));
                }
                return null;
            }
            finally
            {
                if (keyed) Unkey(radio.Radio);
            }
        });
    }

    // ---------- Orologio e controlli periodici ----------

    public string Status { get => _status; set => Set(ref _status, value); }
    public string UtcText { get => _utcText; private set => Set(ref _utcText, value); }
    public double PeriodProgress { get => _periodProgress; private set => Set(ref _periodProgress, value); }
    public int AudioPeak { get => _lastPeak; private set => Set(ref _lastPeak, value); }

    private void Tick()
    {
        if (_disposed) return;
        var now = DateTime.UtcNow;
        UtcText = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var period = Ft8Period.StartOf(now, Mode, TrPeriod);
        var into = (now - period).TotalSeconds;
        PeriodProgress = Math.Clamp(into / PeriodSeconds, 0, 1);
        AudioPeak = _rx.Peak;

        // Se il passaggio finale del periodo precedente non è arrivato in tempo, si decide comunque.
        if (_txEnabled && into >= 0.6 && period > _lastDecided) Decide(period);

        if (++_slowTick % 5 != 0) return;
        var dial = _radio?.Radio.Frequency ?? 0;
        if (dial != _lastDial)
        {
            _lastDial = dial;
            Raise(nameof(DialText));
            Raise(nameof(DialStatus));
        }
        Raise(nameof(RadioText));
        Raise(nameof(HeaderText));
        RefreshSteps();
        SendLog4OmStatus(now);
        if (_decoder != null)
        {
            _decoder.Options = BuildOptions();
            // WSPR: la frequenza della radio serve a scrivere la frequenza vera dei segnali decodificati.
            if (Mode == DigitalMode.Wspr) _decoder.WsprDialMHz = dial / 1e6;
        }
        // Il «Tx watchdog» di WSJT-X: senza risposte per un po' la trasmissione si ferma.
        if (_txEnabled && !_transmitting && _s.WatchdogMinutes > 0 && now - _lastActivity > TimeSpan.FromMinutes(_s.WatchdogMinutes))
        {
            Halt();
            Status = L.F($"Nessuna risposta da {_s.WatchdogMinutes} minuti: trasmissione fermata.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Halt();
        _disposed = true;
        _timer.Stop();
        StopDecoder();
        if (_radio != null) _radio.Radio.ProgramRxAudio -= OnRadioAudio;
    }
}
