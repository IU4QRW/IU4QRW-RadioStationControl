using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Frequenza, modo, bande, trasmissione, misure e interpretazione delle risposte.</summary>
public sealed partial class RadioViewModel
{
    private long _frequency;
    private long _otherFrequency;
    private byte _mode = 0x01;
    private byte _otherMode = 0x01;
    private int _filter = 1;
    private bool _dataMode;
    private bool _split;
    private bool _memoryMode;
    private string _memoryLabel = "";
    private string _vfoLabel = "VFO A";
    private int _activeReceiver;
    private bool _isTransmitting;
    private long _txStartedAt;
    private DispatcherTimer? _txTimer;
    private long _userTunedAt = -10_000;
    private long _userModeAt = -10_000;
    private int _tuneStep;
    private bool _scopeEnabled = true;
    private string _directEntry = "";
    private string _offsetText = "600";
    private string _scopeInfo = L.T("In attesa dei dati dello scope…");
    private string _cwText = "";

    public ObservableCollection<SelectableItem> BandItems { get; } = new();
    public ObservableCollection<SelectableItem> ModeItems { get; } = new();
    public ObservableCollection<SelectableItem> FilterItems { get; } = new();
    public ObservableCollection<SelectableItem> StepItems { get; } = new();
    public List<CwMacro> CwMacros => Settings.CwMacros;

    private void CreateOperatingItems()
    {
        foreach (var band in Profile.Bands) BandItems.Add(new SelectableItem(band.Name, band));
        foreach (var mode in Profile.Modes) ModeItems.Add(new SelectableItem(mode.Name, mode));
        for (var i = 1; i <= 3; i++) FilterItems.Add(new SelectableItem($"FIL{i}", i));
        StepItems.Add(new SelectableItem(L.T("Auto"), AutoStep));
        foreach (var step in new[] { 1, 10, 100, 500, 1000, 5000, 6250, 12500, 25000 })
            StepItems.Add(new SelectableItem(step >= 1000 ? $"{step / 1000.0:0.##} kHz" : $"{step} Hz", step));
        _tuneStep = StepItems.Any(s => (int)s.Value == Settings.TuneStep) ? Settings.TuneStep : AutoStep;
        if (Settings.CwMacros.Count == 0)
        {
            Settings.CwMacros.AddRange(new[]
            {
                new CwMacro { Label = "CQ", Text = "CQ CQ CQ DE MYCALL K" },
                new CwMacro { Label = "RST", Text = "R UR 599 599 BK" },
                new CwMacro { Label = "73", Text = "TU 73 E E" },
                new CwMacro { Label = "QRZ?", Text = "QRZ? DE MYCALL" },
            });
        }
    }

    private void ResetToDefaults()
    {
        var band = Profile.IsVhfUhf ? Profile.Bands[0] : Profile.Bands.First(b => b.Name == "20");
        _frequency = Settings.LastFrequency.TryGetValue(band.Name, out var hz) ? hz : band.Default;
        _otherFrequency = Profile.IsVhfUhf ? 145_500_000 : 7_100_000;
        _mode = band.DefaultMode;
        _otherMode = Profile.IsVhfUhf ? (byte)0x05 : (byte)0x00;
        RefreshModeDependents();
        RefreshSelections();
        RebuildSlowPoll();
    }

    // ---------- Frequenza e modo ----------

    public long Frequency => _frequency;
    public string FrequencyText => Scales.FormatFrequency(_frequency);
    public string OtherFrequencyText => Scales.FormatFrequency(_otherFrequency);
    public string OtherModeText => Profile.ModeName(_otherMode);
    public byte ModeCode => _mode;
    public string ModeName => Profile.ModeName(_mode);
    public int Filter => _filter;
    public string ModeBadge => ModeName + (DataMode ? "-D" : "");
    public string FilterBadge => $"FIL{_filter}";
    // Sopra i 100 MHz le bande si chiamano per frequenza, sotto per lunghezza d'onda.
    public string BandText => Profile.BandFor(_frequency) is { } b ? L.F($"banda {b.Name}{(b.Low >= 100_000_000 ? " MHz" : " m")}") : L.T("fuori banda amatoriale");
    public bool IsOutOfBand => Profile.BandFor(_frequency) == null;
    public int PowerWattsMax => Profile.MaxPowerWatts(_frequency);

    public bool DataMode
    {
        get => _dataMode;
        set
        {
            if (!Set(ref _dataMode, value)) return;
            _userModeAt = Environment.TickCount64;
            Send(0x1A, 0x06, (byte)(value ? 1 : 0), (byte)(value ? _filter : 0));
            Raise(nameof(ModeBadge));
        }
    }

    /// <summary>Sintonizza il VFO selezionato.</summary>
    public bool Tune(long hz)
    {
        if (_radioSequence) return false;
        if (!Profile.CanReceive(hz))
        {
            Status = L.F($"{Scales.FormatFrequency(Math.Max(0, hz))} MHz è fuori dalla copertura di {Profile.Name}.");
            return false;
        }
        if (hz == _frequency) return true;
        _userTunedAt = Environment.TickCount64;
        SetFrequency(hz);
        SendCommand(new byte[] { 0x05 }.Concat(CivBcd.EncodeFrequency(hz)).ToArray(), L.T("frequenza"));
        return true;
    }

    // Regole di sintonia: passo «Auto» secondo il modo.
    public const int AutoStep = 0;
    public const int VoiceStepHz = 100;
    public const int DigitalStepHz = 10;
    public const int VoiceClickSnapHz = 1000;
    public const int DigitalClickSnapHz = 100;

    /// <summary>Fonia (SSB, AM, FM, DV senza modo dati); tutto il resto è «digitale».</summary>
    public bool IsVoiceMode => !DataMode && ModeName is "LSB" or "USB" or "AM" or "FM" or "DV";

    /// <summary>Sposta la frequenza di uno o più passi (rotella, frecce, pulsanti).</summary>
    public void TuneSteps(int steps)
    {
        if (TuneStep == AutoStep)
        {
            // Si somma il passo senza allineare la frequenza.
            Tune(_frequency + (long)steps * (IsVoiceMode ? VoiceStepHz : DigitalStepHz));
            return;
        }
        var step = TuneStep;
        var snapped = _frequency / step * step;
        // Se non si è allineati, il primo passo verso il basso porta al multiplo inferiore.
        if (steps < 0 && snapped != _frequency) steps++;
        Tune(snapped + (long)steps * step);
    }

    /// <summary>Clic sullo spettro: arrotonda al valore più vicino (1 kHz in fonia, 100 Hz nei digitali, o il passo scelto).</summary>
    public void TuneFromClick(long hz)
    {
        var snap = TuneStep != AutoStep ? TuneStep : IsVoiceMode ? VoiceClickSnapHz : DigitalClickSnapHz;
        Tune((hz + snap / 2) / snap * snap);
    }

    private void SetFrequency(long hz)
    {
        if (hz <= 0 || hz == _frequency) return;
        _frequency = hz;
        if (Profile.BandFor(hz) is { } band)
        {
            Settings.LastFrequency[band.Name] = hz;
            Settings.LastMode[band.Name] = _mode;
        }
        Raise(nameof(Frequency));
        Raise(nameof(FrequencyText));
        Raise(nameof(BandText));
        Raise(nameof(IsOutOfBand));
        Raise(nameof(PowerWattsMax));
        RfPower.Refresh();
        RefreshBandSelection();
        Raise(nameof(PassbandLow));
        Raise(nameof(PassbandHigh));
    }

    private void ApplyRadioFrequency(long hz)
    {
        if (_radioSequence || Environment.TickCount64 - _userTunedAt < 500) return;
        SetFrequency(hz);
    }

    public int TuneStep
    {
        get => _tuneStep;
        set
        {
            if (!Set(ref _tuneStep, value)) return;
            Settings.TuneStep = value;
            Raise(nameof(SelectedStep));
            foreach (var item in StepItems) item.Refresh((int)item.Value == value);
        }
    }

    public SelectableItem SelectedStep
    {
        get => StepItems.First(s => (int)s.Value == _tuneStep);
        set
        {
            if (value != null) TuneStep = (int)value.Value;
        }
    }

    public string DirectEntry
    {
        get => _directEntry;
        set => Set(ref _directEntry, value);
    }

    /// <summary>Accetta MHz con virgola o punto ("14,074" oppure "14.074.000").</summary>
    public static long? ParseFrequency(string text)
    {
        var t = (text ?? "").Trim().Replace(',', '.');
        if (t.Length == 0) return null;
        var parts = t.Split('.');
        if (parts.Length > 2)
        {
            // Gruppi MHz.kHz.Hz oppure GHz.MHz.kHz.Hz
            if (parts.Skip(1).Any(p => p.Length != 3) || !long.TryParse(string.Concat(parts), out var grouped)) return null;
            return grouped;
        }
        if (!decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz)) return null;
        if (mhz <= 0 || mhz > 10_000) return null;
        return (long)Math.Round(mhz * 1_000_000m);
    }

    private void EnterFrequency()
    {
        var hz = ParseFrequency(DirectEntry);
        if (hz == null) Status = L.T("Scrivi la frequenza in MHz, per esempio 14,074.");
        else if (Tune(hz.Value)) DirectEntry = "";
    }

    public void SetMode(byte mode, int? filter = null)
    {
        if (_radioSequence) return;
        _userModeAt = Environment.TickCount64;
        var chosen = filter ?? _filter;
        var changed = mode != _mode;
        _mode = mode;
        _filter = chosen;
        if (changed) _dataMode = false;
        SendCommand(new byte[] { 0x06, mode, (byte)chosen }, L.T("modo"));
        if (_dataMode) Send(0x1A, 0x06, 0x01, (byte)chosen);
        RefreshModeDependents();
        if (Profile.BandFor(_frequency) is { } band) Settings.LastMode[band.Name] = mode;
        // La radio ricorda larghezza filtro e AGC per ogni modo: si rileggono.
        Send(0x1A, 0x03);
        Send(0x1A, 0x04);
    }

    private void ApplyRadioMode(byte mode, int? filter, bool? data)
    {
        if (_radioSequence || Environment.TickCount64 - _userModeAt < 600) return;
        var f = filter is >= 1 and <= 3 ? filter.Value : _filter;
        var d = data ?? _dataMode;
        if (mode == _mode && f == _filter && d == _dataMode) return;
        _mode = mode;
        _filter = f;
        _dataMode = d;
        RefreshModeDependents();
    }

    private void RefreshModeDependents()
    {
        FilterWidth.Configure(Scales.FilterWidthMaximum(ModeName), i => $"{Scales.FilterWidthHz(i, ModeName)} Hz");
        AgcTime.Configure(13, i => Scales.AgcTime(i, ModeName));
        Raise(nameof(ModeCode));
        Raise(nameof(ModeName));
        Raise(nameof(ModeBadge));
        Raise(nameof(Filter));
        Raise(nameof(FilterBadge));
        Raise(nameof(DataMode));
        Raise(nameof(IsCw));
        Raise(nameof(HasFilterWidth));
        Raise(nameof(PassbandLow));
        Raise(nameof(PassbandHigh));
        foreach (var item in ModeItems) item.Refresh(((ModeDef)item.Value).Code == _mode);
        foreach (var item in FilterItems) item.Refresh((int)item.Value == _filter);
    }

    private void RefreshBandSelection()
    {
        var band = Profile.BandFor(_frequency);
        foreach (var item in BandItems) item.Refresh(ReferenceEquals(item.Value, band));
    }

    private void RefreshSelections()
    {
        RefreshBandSelection();
        foreach (var item in StepItems) item.Refresh((int)item.Value == _tuneStep);
    }

    public bool IsCw => ModeName is "CW" or "CW-R";
    public bool HasFilterWidth => ModeName is not ("FM" or "DV" or "DD");

    private int PassbandWidth => HasFilterWidth && LinkState == LinkState.Online
        ? Scales.FilterWidthHz(FilterWidth.Index, ModeName)
        : Scales.DefaultFilterHz(ModeName, _filter);

    /// <summary>Estremi della banda passante rispetto alla portante, per il disegno sullo spettro.</summary>
    public double PassbandLow => ModeName switch
    {
        "USB" => 100,
        "LSB" => -(100 + PassbandWidth),
        _ => -PassbandWidth / 2.0,
    };

    public double PassbandHigh => ModeName switch
    {
        "USB" => 100 + PassbandWidth,
        "LSB" => -100,
        _ => PassbandWidth / 2.0,
    };

    private void SelectBand(BandDef band)
    {
        var hz = Settings.LastFrequency.TryGetValue(band.Name, out var last) && last >= band.Low && last <= band.High
            ? last
            : band.Default;
        var mode = Settings.LastMode.TryGetValue(band.Name, out var m) && Profile.Mode((byte)m) != null
            ? (byte)m
            : band.DefaultMode;
        if (MemoryMode) BackToVfo();
        Tune(hz);
        SetMode(mode);
        RefreshBandSelection();
    }

    // ---------- VFO, split, doppio ricevitore ----------

    public string VfoLabel
    {
        get => _vfoLabel;
        private set => Set(ref _vfoLabel, value);
    }

    public bool MemoryMode
    {
        get => _memoryMode;
        private set => Set(ref _memoryMode, value);
    }

    public string MemoryLabel
    {
        get => _memoryLabel;
        private set => Set(ref _memoryLabel, value);
    }

    public bool Split
    {
        get => _split;
        set
        {
            if (!Set(ref _split, value)) return;
            Send(0x0F, (byte)(value ? 1 : 0));
        }
    }

    public int ActiveReceiver
    {
        get => _activeReceiver;
        private set
        {
            if (!Set(ref _activeReceiver, value)) return;
            Raise(nameof(IsMainSelected));
            Raise(nameof(IsSubSelected));
            Raise(nameof(Scope));
            RebuildSlowPoll();
            _scopeInfo = L.T("In attesa dei dati dello scope…");
            Raise(nameof(ScopeInfo));
        }
    }

    public bool IsMainSelected => _activeReceiver == 0;
    public bool IsSubSelected => _activeReceiver == 1;

    private void SelectReceiver(int receiver)
    {
        if (!Profile.HasDualReceiver) return;
        if (receiver != ActiveReceiver)
        {
            SetTransmit(false);
            Send(0x07, (byte)(0xD0 + receiver));
            Send(0x27, 0x12, (byte)receiver);
            ActiveReceiver = receiver;
            _userTunedAt = _userModeAt = -10_000;
            RereadOperatingState();
        }
        Raise(nameof(IsMainSelected));
        Raise(nameof(IsSubSelected));
    }

    private void RereadOperatingState()
    {
        Send(0x03);
        Send(0x04);
        Send(0x25, 0x01);
        Send(0x26, 0x01);
        Send(0x1A, 0x06);
        foreach (var parameter in ActiveParameters().Where(p => p.Readable))
            _client?.Post(parameter.Prefix);
    }

    private void SelectVfo(int vfo)
    {
        MemoryMode = false;
        var target = vfo == 0 ? "VFO A" : "VFO B";
        VfoLabel = target;
        Send(0x07, (byte)vfo);
        _userTunedAt = _userModeAt = -10_000;
        RereadOperatingState();
    }

    private void EqualizeVfos()
    {
        Send(0x07, 0xA0);
        Send(0x25, 0x01);
        Send(0x26, 0x01);
    }

    private void ExchangeVfos()
    {
        SetTransmit(false);
        Send(0x07, 0xB0);
        _userTunedAt = _userModeAt = -10_000;
        RereadOperatingState();
    }

    public string ExchangeText => Profile.HasDualReceiver ? "MAIN ⇄ SUB" : "A ⇄ B";

    public string OffsetText
    {
        get => _offsetText;
        set => Set(ref _offsetText, value);
    }

    private void ApplyOffset()
    {
        if (!decimal.TryParse((OffsetText ?? "").Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var khz)
            || khz < 0 || khz > 99_999)
        {
            Status = L.T("Offset duplex non valido: indica i kHz, per esempio 600 o 1600.");
            return;
        }
        SendCommand(new byte[] { 0x0D }.Concat(CivBcd.EncodeOffset((long)(khz * 1000))).ToArray(), L.T("offset"));
    }

    // ---------- Trasmissione ----------

    public bool IsTransmitting
    {
        get => _isTransmitting;
        private set => Set(ref _isTransmitting, value);
    }

    private string _txClock = "";

    public string TxClock
    {
        get => _txClock;
        private set => Set(ref _txClock, value);
    }

    public void SetTransmit(bool transmit)
    {
        if (transmit && _radioSequence)
        {
            Status = L.T("Attendi: è in corso un'operazione sulle memorie.");
            Raise(nameof(IsTransmitting));
            return;
        }
        if (transmit && LinkState != LinkState.Online)
        {
            Status = L.T("La radio non è collegata: impossibile trasmettere.");
            Raise(nameof(IsTransmitting));
            return;
        }
        if (transmit && !MayTransmit())
        {
            Raise(nameof(IsTransmitting));
            return;
        }
        if (!transmit && !IsTransmitting) return;
        _userPttAt = Environment.TickCount64;
        _appPtt = transmit;
        SendCommand(new byte[] { 0x1C, 0x00, (byte)(transmit ? 1 : 0) }, null);
        SetTransmitState(transmit);
    }

    private long _userPttAt = -10_000;

    /// <summary>Motivo esterno per non trasmettere (l'antenna in movimento); null se si può.</summary>
    public Func<string?> TransmitBlock { get; set; } = () => null;

    /// <summary>Controlla il blocco e, se c'è, lo scrive nello stato.</summary>
    private bool MayTransmit()
    {
        var reason = TransmitBlock();
        if (reason == null) return true;
        Status = reason;
        return false;
    }

    private void SetTransmitState(bool transmit)
    {
        if (IsTransmitting == transmit) return;
        IsTransmitting = transmit;
        _pollTransmitting = transmit;
        if (transmit)
        {
            _poPeak = _alcPeak = _programPeak = 0;
            _txStartedAt = Environment.TickCount64;
            _txTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => TxTick(), _dispatcher);
            TxClock = "0:00";
            _txTimer.Start();
        }
        else
        {
            _txTimer?.Stop();
            TxClock = "";
            _appPtt = false;
            _programAudio = false;
            Cat.PttOwner = null;
            if (_txFromProgram) NoteProgramTransmission();
            ClearTxMeters();
        }
        UpdateMicrophone();
        Raise(nameof(MainMeterCaption));
        UpdateMainMeter();
    }

    private void TxTick()
    {
        if (!IsTransmitting) return;
        var seconds = (Environment.TickCount64 - _txStartedAt) / 1000;
        TxClock = $"{seconds / 60}:{seconds % 60:00}";
        if (_app.TxTimeoutSeconds > 0 && seconds >= _app.TxTimeoutSeconds)
        {
            SetTransmit(false);
            Status = L.F($"Trasmissione interrotta per sicurezza dopo {_app.TxTimeoutSeconds} secondi.");
        }
    }

    private void StartTune()
    {
        if (!Profile.HasTuner || LinkState != LinkState.Online || !MayTransmit()) return;
        Send(0x1C, 0x01, 0x02);
        Status = L.T("Accordatura in corso (la radio trasmette per pochi secondi).");
    }

    // ---------- Scope ----------

    public bool ScopeEnabled
    {
        get => _scopeEnabled;
        set
        {
            if (!Set(ref _scopeEnabled, value)) return;
            if (value) Send(0x27, 0x10, 0x01);
            Send(0x27, 0x11, (byte)(value ? 1 : 0));
        }
    }

    public string ScopeInfo => _scopeInfo;

    private void UpdateScopeInfo(ScopeLine line)
    {
        var info = line.OutOfRange
            ? L.T("Fuori dall'intervallo dello scope")
            : $"{Scales.FormatFrequency(line.StartHz)}  –  {Scales.FormatFrequency(line.EndHz)}";
        if (info == _scopeInfo) return;
        _scopeInfo = info;
        Raise(nameof(ScopeInfo));
    }

    // ---------- Misure ----------

    private int _sRaw, _poRaw, _swrRaw, _alcRaw, _compRaw, _vdRaw, _idRaw;

    public string MainMeterCaption => IsTransmitting ? "Po" : "S";
    // La lettura di potenza va corretta secondo il modello (0,87 sull'IC-7300MK2).
    private int CorrectedPower => (int)Math.Round(_poRaw * Profile.PowerMeterFactor);

    public double MainMeterValue => IsTransmitting ? Math.Clamp(CorrectedPower / 255.0, 0, 1) : Scales.SMeterPosition(_sRaw);
    public string MainMeterText => IsTransmitting
        ? $"{Math.Round(Scales.PowerPercent(CorrectedPower))}%"
        : Scales.SMeterText(_sRaw);
    public double SwrValue => Math.Clamp(_swrRaw / 140.0, 0, 1);
    /// <summary>Soglia di allarme sulla lettura grezza del ROS.</summary>
    public const int SwrAlarmRaw = 80;

    public bool IsSwrHigh => IsTransmitting && _swrRaw > SwrAlarmRaw;
    public string SwrText => IsTransmitting ? $"{Scales.Swr(_swrRaw):0.0}{(IsSwrHigh ? " !" : "")}" : "—";

    private bool _isOverload;

    /// <summary>Sovraccarico del convertitore (15 07), la spia «OVF» della radio.</summary>
    public bool IsOverload
    {
        get => _isOverload;
        private set => Set(ref _isOverload, value);
    }
    public double AlcValue => Math.Clamp(_alcRaw / 160.0, 0, 1);
    public string AlcText => IsTransmitting ? $"{Math.Round(Scales.AlcPercent(_alcRaw))}%" : "—";
    public double CompValue => Math.Clamp(_compRaw / 241.0, 0, 1);
    public string CompText => IsTransmitting ? $"{Math.Round(Scales.CompDb(_compRaw))} dB" : "—";
    public string VoltageText => _vdRaw == 0 ? "— V" : $"{(Profile.PortableSupply ? Scales.PortableVolts(_vdRaw) : Profile.DeckSupply ? Scales.DeckVolts(_vdRaw) : Scales.Volts(_vdRaw)):0.0} V";
    public string CurrentText => _idRaw == 0 ? "— A" : $"{(Profile.PortableSupply ? Scales.PortableAmps(_idRaw) : Profile.DeckSupply ? Scales.DeckAmps(_idRaw) : Scales.Amps(_idRaw)):0.0} A";

    private void UpdateMainMeter()
    {
        Raise(nameof(MainMeterValue));
        Raise(nameof(MainMeterText));
        Raise(nameof(SwrText));
        Raise(nameof(AlcText));
        Raise(nameof(CompText));
    }

    private void ClearTxMeters()
    {
        _poRaw = _swrRaw = _alcRaw = _compRaw = 0;
        Raise(nameof(SwrValue));
        Raise(nameof(AlcValue));
        Raise(nameof(CompValue));
    }

    private void ClearMeters()
    {
        _sRaw = _vdRaw = _idRaw = 0;
        IsOverload = false;
        ClearTxMeters();
        UpdateMainMeter();
        Raise(nameof(VoltageText));
        Raise(nameof(CurrentText));
    }

    private void ApplyMeter(byte meter, int raw)
    {
        switch (meter)
        {
            case 0x02: _sRaw = raw; if (!IsTransmitting) UpdateMainMeter(); break;
            case 0x11:
                _poRaw = raw;
                if (IsTransmitting)
                {
                    _poPeak = Math.Max(_poPeak, raw);
                    UpdateMainMeter();
                }
                break;
            case 0x12:
                var wasHigh = IsSwrHigh;
                _swrRaw = raw;
                Raise(nameof(SwrValue));
                Raise(nameof(SwrText));
                Raise(nameof(IsSwrHigh));
                if (IsSwrHigh && !wasHigh) Status = L.T("Attenzione: ROS (SWR) alto. Controlla l'antenna.");
                break;
            case 0x13:
                _alcRaw = raw;
                if (IsTransmitting) _alcPeak = Math.Max(_alcPeak, raw);
                Raise(nameof(AlcValue));
                Raise(nameof(AlcText));
                break;
            case 0x14: _compRaw = raw; Raise(nameof(CompValue)); Raise(nameof(CompText)); break;
            case 0x15: _vdRaw = raw; Raise(nameof(VoltageText)); break;
            case 0x16: _idRaw = raw; Raise(nameof(CurrentText)); break;
        }
    }

    // ---------- Risposte della radio ----------

    private void HandleFrame(CivFrame frame)
    {
        var b = frame.Body;
        if (b.Length == 1)
        {
            if (frame.IsNg) NoteRejected();
            return;
        }

        switch (b[0])
        {
            case 0x00 or 0x03 when b.Length >= 6:
                ApplyRadioFrequency(CivBcd.DecodeFrequency(b.AsSpan(1, 5)));
                return;
            case 0x01 or 0x04 when b.Length >= 2:
                ApplyRadioMode(b[1], b.Length > 2 ? b[2] : null, null);
                return;
            case 0x25 when b.Length >= 7:
                var hz = CivBcd.DecodeFrequency(b.AsSpan(2, 5));
                if (b[1] == 0) ApplyRadioFrequency(hz);
                else if (hz != _otherFrequency)
                {
                    _otherFrequency = hz;
                    Raise(nameof(OtherFrequencyText));
                }
                return;
            case 0x26 when b.Length >= 5:
                if (b[1] == 0) ApplyRadioMode(b[2], b[4], b[3] != 0);
                else if (b[2] != _otherMode)
                {
                    _otherMode = b[2];
                    Raise(nameof(OtherModeText));
                }
                return;
            case 0x1A when b[1] == 0x06 && b.Length >= 3:
                ApplyRadioMode(_mode, b.Length > 3 && b[2] != 0 ? b[3] : null, b[2] != 0);
                return;
            case 0x15 when b[1] == 0x01 && b.Length == 3:
                // Stato dello squelch: 0 chiuso, 1 aperto.
                _squelchOpen = b[2] != 0;
                return;
            case 0x15 when b[1] == 0x07 && b.Length >= 3:
                IsOverload = b[2] != 0;
                return;
            case 0x15 when b.Length >= 4:
                ApplyMeter(b[1], CivBcd.DecodeBigEndian(b.AsSpan(2, 2)));
                return;
            case 0x1C when b[1] == 0x00 && b.Length >= 3:
                if (Environment.TickCount64 - _userPttAt > 600) SetTransmitState(b[2] != 0);
                return;
            case 0x0F:
                if (b[1] <= 0x01) Set(ref _split, b[1] == 1, nameof(Split));
                else if (Duplex != null)
                {
                    Duplex.SetDefault(b[1]);
                    // La notifica passa da qui perché la lettura non deve reinviare il comando.
                    Raise(nameof(Duplex));
                }
                return;
            case 0x0C when b.Length >= 4:
                var offset = (CivBcd.DecodeOffset(b.AsSpan(1, 3)) / 1000.0).ToString("0.###", CultureInfo.CurrentCulture);
                if (offset != _lastRadioOffset)
                {
                    _lastRadioOffset = offset;
                    OffsetText = offset;
                }
                return;
            case 0x07 when b[1] == 0xD2 && b.Length >= 3:
                var receiver = b[2] == 1 ? 1 : 0;
                if (receiver != ActiveReceiver)
                {
                    // MAIN/SUB cambiato dal pannello della radio: lo scope e i comandi lo seguono.
                    ActiveReceiver = receiver;
                    Send(0x27, 0x12, (byte)receiver);
                    RereadOperatingState();
                }
                return;
            case 0x19 when b.Length >= 3:
                if (b[2] != Settings.Address && !IsDemo)
                    Status = L.F($"Attenzione: risponde una radio con ID {b[2]:X2}h, diverso da quello atteso.");
                return;
        }

        // 1C 01 = 02 significa "accordatura in corso": l'accordatore è inserito.
        foreach (var parameter in ActiveParameters())
        {
            if (!parameter.Readable || !parameter.TryApply(b)) continue;
            if (ReferenceEquals(parameter, FilterWidth))
            {
                Raise(nameof(PassbandLow));
                Raise(nameof(PassbandHigh));
            }
            return;
        }
    }

    private string _lastRadioOffset = "";

    private void NoteRejected()
    {
        // Diverse letture non valgono in tutti i modi: il rifiuto non è un errore da segnalare.
    }

    // ---------- CW, voce, scansione ----------

    public string CwText
    {
        get => _cwText;
        set => Set(ref _cwText, value);
    }

    /// <summary>Tiene solo i caratteri che il keyer accetta, al massimo 30.</summary>
    public static string CleanCw(string text)
    {
        const string allowed = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 /?.-,:'()=+\"@^";
        var clean = new string((text ?? "").ToUpperInvariant().Where(allowed.Contains).ToArray());
        return clean.Length > 30 ? clean[..30] : clean;
    }

    private void SendCw(string text)
    {
        var clean = CleanCw(text);
        if (clean.Length == 0 || _client == null || !MayTransmit()) return;
        _client.Post(new byte[] { 0x17 }.Concat(System.Text.Encoding.ASCII.GetBytes(clean)).ToArray());
        Status = L.F($"CW inviato: {clean}") + ((text ?? "").Length > 30 ? L.T(" (tagliato a 30 caratteri)") : "");
    }

    // ---------- Comandi ----------

    public ICommand BandCommand { get; private set; } = null!;
    public ICommand ModeCommand { get; private set; } = null!;
    public ICommand FilterCommand { get; private set; } = null!;
    public ICommand EnterFrequencyCommand { get; private set; } = null!;
    public ICommand TuneUpCommand { get; private set; } = null!;
    public ICommand TuneDownCommand { get; private set; } = null!;
    public ICommand SelectVfoCommand { get; private set; } = null!;
    public ICommand EqualizeCommand { get; private set; } = null!;
    public ICommand ExchangeCommand { get; private set; } = null!;
    public ICommand ReceiverCommand { get; private set; } = null!;
    public ICommand PttCommand { get; private set; } = null!;
    public ICommand TuneCommand { get; private set; } = null!;
    public ICommand RitClearCommand { get; private set; } = null!;
    public ICommand PbtClearCommand { get; private set; } = null!;
    public ICommand ApplyOffsetCommand { get; private set; } = null!;
    public ICommand ScanCommand { get; private set; } = null!;
    public ICommand SpeakCommand { get; private set; } = null!;
    public ICommand SendCwCommand { get; private set; } = null!;
    public ICommand SendMacroCommand { get; private set; } = null!;
    public ICommand StopCwCommand { get; private set; } = null!;
    public ICommand VoiceTxCommand { get; private set; } = null!;
    public ICommand ReferenceCommand { get; private set; } = null!;

    private static byte HexByte(object? text) => Convert.ToByte((string)text!, 16);

    private void CreateCommands()
    {
        ConnectCommand = new RelayCommand(() =>
        {
            if (IsConnecting) CancelConnecting();
            else if (IsOpen) Disconnect();
            else Connect();
        });
        RefreshPortsCommand = new RelayCommand(RefreshPorts);
        DetectCommand = new RelayCommand(async () =>
        {
            if (_detecting) return;
            _detecting = true;
            try { await DetectAsync(); }
            finally { _detecting = false; }
        });
        PowerOnCommand = new RelayCommand(_ => PowerOn(), _ => IsOpen);
        PowerOffCommand = new RelayCommand(_ => PowerOff(), _ => IsOpen);

        BandCommand = new RelayCommand(p => SelectBand((BandDef)((SelectableItem)p!).Value));
        ModeCommand = new RelayCommand(p => SetMode(((ModeDef)((SelectableItem)p!).Value).Code));
        FilterCommand = new RelayCommand(p => SetMode(_mode, (int)((SelectableItem)p!).Value));
        EnterFrequencyCommand = new RelayCommand(EnterFrequency);
        TuneUpCommand = new RelayCommand(() => TuneSteps(1));
        TuneDownCommand = new RelayCommand(() => TuneSteps(-1));
        SelectVfoCommand = new RelayCommand(p => SelectVfo(int.Parse((string)p!)));
        EqualizeCommand = new RelayCommand(EqualizeVfos);
        ExchangeCommand = new RelayCommand(ExchangeVfos);
        ReceiverCommand = new RelayCommand(p => SelectReceiver(int.Parse((string)p!)));
        PttCommand = new RelayCommand(() => SetTransmit(!IsTransmitting));
        TuneCommand = new RelayCommand(StartTune);
        RitClearCommand = new RelayCommand(() => RitOffset.Value = 0);
        PbtClearCommand = new RelayCommand(() =>
        {
            PbtInner.Value = 128;
            PbtOuter.Value = 128;
        });
        ApplyOffsetCommand = new RelayCommand(ApplyOffset);
        ScanCommand = new RelayCommand(p => Send(0x0E, HexByte(p)));
        SpeakCommand = new RelayCommand(p => Send(0x13, HexByte(p)));
        SendCwCommand = new RelayCommand(() => SendCw(CwText));
        SendMacroCommand = new RelayCommand(p => SendCw(((CwMacro)p!).Text));
        StopCwCommand = new RelayCommand(() => Send(0x17, 0xFF));
        VoiceTxCommand = new RelayCommand(p =>
        {
            // Lo 0 ferma il messaggio: è sempre consentito.
            var message = byte.Parse((string)p!);
            if (message == 0 || MayTransmit()) Send(0x28, 0x00, message);
        });
        ReferenceCommand = new RelayCommand(p => Scope.Reference.Value += double.Parse((string)p!, CultureInfo.InvariantCulture));

        CreateMemoryCommands();
        CreateConsoleCommands();
    }

    private bool _detecting;
}
