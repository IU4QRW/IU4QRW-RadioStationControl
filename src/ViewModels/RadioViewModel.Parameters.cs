using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

public sealed partial class RadioViewModel
{
    private readonly List<RadioParam> _parameters = new();
    private ScopeSettings[] _scopeSets = Array.Empty<ScopeSettings>();

    // Ricezione
    public LevelParam AfGain { get; private set; } = null!;
    public LevelParam RfGain { get; private set; } = null!;
    public LevelParam Squelch { get; private set; } = null!;
    public ChoiceParam Preamp { get; private set; } = null!;
    public ChoiceParam Attenuator { get; private set; } = null!;
    public ChoiceParam Agc { get; private set; } = null!;
    public StepParam AgcTime { get; private set; } = null!;
    public StepParam FilterWidth { get; private set; } = null!;
    public ChoiceParam FilterShape { get; private set; } = null!;
    public LevelParam PbtInner { get; private set; } = null!;
    public LevelParam PbtOuter { get; private set; } = null!;
    public ToggleParam NoiseBlanker { get; private set; } = null!;
    public LevelParam NoiseBlankerLevel { get; private set; } = null!;
    public ToggleParam NoiseReduction { get; private set; } = null!;
    public LevelParam NoiseReductionLevel { get; private set; } = null!;
    public ToggleParam AutoNotch { get; private set; } = null!;
    public ToggleParam ManualNotch { get; private set; } = null!;
    public LevelParam NotchPosition { get; private set; } = null!;
    public ChoiceParam NotchWidth { get; private set; } = null!;
    public ToggleParam? IpPlus { get; private set; }
    public ToggleParam TwinPeakFilter { get; private set; } = null!;
    public ChoiceParam? AudioPeakFilter { get; private set; }
    public ChoiceParam RadioTimeOut { get; private set; } = null!;
    public ToggleParam? Afc { get; private set; }
    public ToggleParam DialLock { get; private set; } = null!;

    // Trasmissione
    public LevelParam RfPower { get; private set; } = null!;
    public LevelParam MicGain { get; private set; } = null!;
    public ToggleParam Compressor { get; private set; } = null!;
    public LevelParam CompressorLevel { get; private set; } = null!;
    public ChoiceParam SsbBandwidth { get; private set; } = null!;
    public ToggleParam Monitor { get; private set; } = null!;
    public LevelParam MonitorLevel { get; private set; } = null!;
    public ToggleParam Vox { get; private set; } = null!;
    public LevelParam VoxGain { get; private set; } = null!;
    public LevelParam AntiVox { get; private set; } = null!;
    public ToggleParam? Tuner { get; private set; }

    // CW
    public LevelParam KeySpeed { get; private set; } = null!;
    public LevelParam CwPitch { get; private set; } = null!;
    public ChoiceParam BreakIn { get; private set; } = null!;
    public LevelParam BreakInDelay { get; private set; } = null!;

    // FM / DV
    public ToggleParam RepeaterTone { get; private set; } = null!;
    public ToggleParam ToneSquelch { get; private set; } = null!;
    public ToneParam RepeaterToneFrequency { get; private set; } = null!;
    public ToneParam ToneSquelchFrequency { get; private set; } = null!;
    public ToggleParam? Dtcs { get; private set; }
    public DtcsParam? DtcsCode { get; private set; }
    public ChoiceParam? Duplex { get; private set; }
    public ChoiceParam? DigitalSquelch { get; private set; }

    // RIT, doppio ricevitore
    public ToggleParam Rit { get; private set; } = null!;
    public ToggleParam? DeltaTx { get; private set; }
    public RitParam RitOffset { get; private set; } = null!;
    public ToggleParam? Satellite { get; private set; }
    public ToggleParam? DualWatch { get; private set; }

    public ScopeSettings Scope => _scopeSets[ActiveReceiver];
    public bool HasTuner => Profile.HasTuner;
    public bool HasDeltaTx => Profile.HasDeltaTx;
    public bool HasDuplex => Profile.HasDuplex;
    public bool HasDtcs => Profile.HasDtcs;
    public bool HasDualReceiver => Profile.HasDualReceiver;

    /// <summary>Tutti i comandi con valore disponibili su questa radio (per prove e documentazione).</summary>
    public IReadOnlyList<RadioParam> AllParameters => _parameters;

    private T Add<T>(T parameter) where T : RadioParam
    {
        parameter.Sender = SendCommand;
        _parameters.Add(parameter);
        return parameter;
    }

    private LevelParam Level(string label, byte sub, int initial = 0, Func<int, string>? format = null) =>
        Add(new LevelParam(label, new byte[] { 0x14, sub }, initial, format));

    private ToggleParam Toggle(string label, params byte[] prefix) => Add(new ToggleParam(label, prefix));

    private ChoiceParam Choice(string label, byte[] prefix, params Option[] options) =>
        Add(new ChoiceParam(label, prefix, options));

    private static string Centered(int raw) => raw is >= 127 and <= 129 ? L.T("centro") : $"{(raw - 128) * 100 / 127:+0;-0}%";

    private void CreateParameters()
    {
        AfGain = Level(L.T("Volume (AF)"), 0x01, 72);
        RfGain = Level(L.T("Guadagno RF"), 0x02, 255);
        Squelch = Level(L.T("Squelch"), 0x03);

        Preamp = Profile.IsVhfUhf
            ? Choice(L.T("Preamplificatore"), new byte[] { 0x16, 0x02 }, new Option("OFF", 0), new Option("ON", 1))
            : Choice(L.T("Preamplificatore"), new byte[] { 0x16, 0x02 }, new Option("OFF", 0), new Option("AMP 1", 1), new Option("AMP 2", 2));
        Attenuator = Choice(L.T("Attenuatore"), new byte[] { 0x11 },
            new Option("OFF", 0), new Option(Profile.AttenuatorLabel ?? (Profile.IsVhfUhf ? "10 dB" : "20 dB"), Profile.AttenuatorValue));
        Agc = Choice("AGC", new byte[] { 0x16, 0x12 }, new Option("FAST", 1), new Option("MID", 2), new Option("SLOW", 3));
        Agc.SetDefault(2);
        AgcTime = Add(new StepParam(L.T("Costante AGC"), new byte[] { 0x1A, 0x04 }, 6, 13, i => Scales.AgcTime(i, ModeName)));
        FilterWidth = Add(new StepParam(L.T("Larghezza filtro"), new byte[] { 0x1A, 0x03 }, 31, 40,
            i => $"{Scales.FilterWidthHz(i, ModeName)} Hz"));
        FilterShape = Choice(L.T("Forma filtro"), new byte[] { 0x16, 0x56 }, new Option("SHARP", 0), new Option("SOFT", 1));
        PbtInner = Level(L.T("PBT interno"), 0x07, 128, Centered);
        PbtOuter = Level(L.T("PBT esterno"), 0x08, 128, Centered);

        NoiseBlanker = Toggle("NB", 0x16, 0x22);
        NoiseBlankerLevel = Level(L.T("Livello NB"), 0x12, 128);
        NoiseReduction = Toggle("NR", 0x16, 0x40);
        NoiseReductionLevel = Level(L.T("Livello NR"), 0x06, 80, raw => $"{Math.Round(raw * 15 / 255.0)}");
        AutoNotch = Toggle(L.T("Auto notch"), 0x16, 0x41);
        ManualNotch = Toggle(L.T("Notch man."), 0x16, 0x48);
        NotchPosition = Level(L.T("Posizione notch"), 0x0D, 128, Centered);
        NotchWidth = Choice(L.T("Larghezza notch"), new byte[] { 0x16, 0x57 }, new Option("WIDE", 0), new Option("MID", 1), new Option("NAR", 2));
        if (Profile.IpPlusCommand.Length > 0) IpPlus = Toggle("IP+", Profile.IpPlusCommand);
        TwinPeakFilter = Toggle(L.T("Twin peak (RTTY)"), 0x16, 0x4F);
        if (Profile.HasAudioPeakFilter)
            AudioPeakFilter = Choice("APF (CW)", new byte[] { 0x16, 0x32 },
                new Option("OFF", 0), new Option("WIDE", 1), new Option("MID", 2), new Option("NAR", 3));
        if (Profile.HasAfc) Afc = Toggle("AFC", 0x16, 0x4A);
        DialLock = Toggle(L.T("Blocco sintonia"), 0x16, 0x50);
        // Valori: 0 spento, poi 3, 5, 10, 20 e 30 minuti.
        RadioTimeOut = Choice(L.T("Timer TX della radio (minuti)"), Profile.TimeOutTimerCommand,
            new Option("OFF", 0), new Option("3", 1), new Option("5", 2), new Option("10", 3), new Option("20", 4), new Option("30", 5));

        RfPower = Level(L.T("Potenza RF"), 0x0A, 128,
            raw => $"{Math.Round(raw * 100 / 255.0)}%  ≈ {Math.Round(raw * Profile.MaxPowerWatts(Frequency) / 255.0)} W");
        MicGain = Level(L.T("Guadagno microfono"), 0x0B, 112);
        Compressor = Toggle("COMP", 0x16, 0x44);
        CompressorLevel = Level(L.T("Livello compressore"), 0x0E, 77, raw => $"{Math.Round(raw * 10 / 255.0)}");
        SsbBandwidth = Choice(L.T("Banda TX SSB"), new byte[] { 0x16, 0x58 }, new Option("WIDE", 0), new Option("MID", 1), new Option("NAR", 2));
        Monitor = Toggle(L.T("Monitor"), 0x16, 0x45);
        MonitorLevel = Level(L.T("Volume monitor"), 0x15, 64);
        Vox = Toggle("VOX", 0x16, 0x46);
        // In rete il microfono del PC resta aperto per il VOX solo se il VOX è stato acceso da qui.
        Vox.ChangedByUser += () =>
        {
            _appVox = Vox.IsOn;
            UpdateMicrophone();
        };
        Vox.PropertyChanged += (_, _) =>
        {
            if (!Vox.IsOn) _appVox = false;
            UpdateMicrophone();
            if (Vox.IsOn && !_appVox && (_lan != null || _usb != null))
                Status = L.T("Il VOX è acceso sulla radio, ma il microfono del PC no: spegni e riaccendi il VOX da qui per usarlo.");
        };
        VoxGain = Level(L.T("Sensibilità VOX"), 0x16, 128);
        AntiVox = Level("Anti-VOX", 0x17, 128);
        if (Profile.HasTuner) Tuner = Toggle(L.T("TUNER"), 0x1C, 0x01);

        KeySpeed = Level(L.T("Velocità keyer"), 0x0C, 94, raw => $"{Math.Round(Scales.KeySpeedWpm(raw))} WPM");
        CwPitch = Level(L.T("Nota CW"), 0x09, 128, raw => $"{Math.Round(Scales.CwPitchHz(raw) / 5) * 5} Hz");
        BreakIn = Choice("Break-in", new byte[] { 0x16, 0x47 }, new Option("OFF", 0), new Option("SEMI", 1), new Option("FULL", 2));
        BreakInDelay = Level(L.T("Ritardo break-in"), 0x0F, 90, raw => L.F($"{Scales.BreakInDots(raw):0.0} punti"));

        RepeaterTone = Toggle("TONE", 0x16, 0x42);
        ToneSquelch = Toggle("TSQL", 0x16, 0x43);
        RepeaterToneFrequency = Add(new ToneParam(L.T("Tono ripetitore"), 0x00));
        ToneSquelchFrequency = Add(new ToneParam(L.T("Tono squelch"), 0x01));
        if (Profile.HasDtcs)
        {
            Dtcs = Toggle("DTCS", 0x16, 0x4B);
            DtcsCode = Add(new DtcsParam());
        }
        if (Profile.HasDuplex)
        {
            Duplex = Add(new ChoiceParam(L.T("Duplex"), new byte[] { 0x0F },
                new Option("SIMPLEX", 0x10), new Option("DUP −", 0x11), new Option("DUP +", 0x12)) { Readable = false });
            DigitalSquelch = Choice(L.T("Squelch digitale (DV)"), new byte[] { 0x16, 0x5B },
                new Option("OFF", 0), new Option("DSQL", 1), new Option("CSQL", 2));
        }

        Rit = Toggle("RIT", 0x21, 0x01);
        if (Profile.HasDeltaTx) DeltaTx = Toggle("∂TX", 0x21, 0x02);
        RitOffset = Add(new RitParam());
        if (Profile.HasDualReceiver)
        {
            DualWatch = Toggle(L.T("Dualwatch"), 0x16, 0x59);
            Satellite = Toggle(L.T("Satellite"), 0x16, 0x5A);
        }

        _scopeSets = Enumerable.Range(0, Profile.HasDualReceiver ? 2 : 1).Select(i => CreateScope((byte)i)).ToArray();
    }

    private ScopeSettings CreateScope(byte receiver)
    {
        T Hook<T>(T p) where T : RadioParam
        {
            p.Sender = SendCommand;
            return p;
        }

        var set = new ScopeSettings
        {
            Mode = Hook(new ChoiceParam(L.T("Modo scope"), new byte[] { 0x27, 0x14, receiver },
                new Option(L.T("CENTRO"), 0), new Option(L.T("FISSO"), 1), new Option("SCROLL-C", 2), new Option("SCROLL-F", 3))),
            Span = Hook(new SpanParam(receiver)),
            Edge = Hook(new ChoiceParam(L.T("Bordi"), new byte[] { 0x27, 0x16, receiver },
                new Option("1", 1), new Option("2", 2), new Option("3", 3), new Option("4", 4))),
            Reference = Hook(new ReferenceParam(receiver)),
            Speed = Hook(new ChoiceParam(L.T("Velocità"), new byte[] { 0x27, 0x1A, receiver },
                new Option("FAST", 0), new Option("MID", 1), new Option("SLOW", 2))),
            Hold = Hook(new ToggleParam("HOLD", new byte[] { 0x27, 0x17, receiver })),
        };
        set.Speed.SetDefault(1);
        // Nel simulatore lo span iniziale di una radio VHF è più largo.
        return set;
    }

    private IEnumerable<RadioParam> ActiveParameters() => _parameters.Concat(Scope.All);

    // ---------- Letture periodiche ----------

    private int _pollTick;
    private int _mediumIndex;
    private int _slowIndex;
    private int _meterIndex;
    private volatile bool _pollTransmitting;
    private volatile byte[][] _slowPoll = Array.Empty<byte[]>();

    private static readonly byte[][] TxMeters =
    {
        new byte[] { 0x15, 0x11 }, new byte[] { 0x15, 0x12 }, new byte[] { 0x15, 0x11 }, new byte[] { 0x15, 0x13 },
        new byte[] { 0x15, 0x11 }, new byte[] { 0x15, 0x14 }, new byte[] { 0x15, 0x16 }, new byte[] { 0x15, 0x15 },
    };

    private static readonly byte[] SMeterRead = { 0x15, 0x02 };
    private static readonly byte[] SquelchRead = { 0x15, 0x01 };

    private static readonly byte[][] MediumPoll =
    {
        new byte[] { 0x03 }, new byte[] { 0x1C, 0x00 }, new byte[] { 0x04 }, new byte[] { 0x25, 0x01 },
        new byte[] { 0x1A, 0x06 }, new byte[] { 0x1C, 0x00 }, new byte[] { 0x26, 0x01 }, new byte[] { 0x0F },
        new byte[] { 0x15, 0x07 },
    };

    private void RebuildSlowPoll()
    {
        var list = ActiveParameters().Where(p => p.Readable).Select(p => p.Prefix).ToList();
        list.Add(new byte[] { 0x15, 0x15 });
        list.Add(new byte[] { 0x15, 0x16 });
        if (Profile.HasDuplex) list.Add(new byte[] { 0x0C });
        if (Profile.HasDualReceiver) list.Add(new byte[] { 0x07, 0xD2 });
        _slowPoll = list.ToArray();
    }

    /// <summary>Chiamata dal thread di comunicazione: alterna misure, stato e impostazioni.</summary>
    private byte[]? NextPoll()
    {
        if (_client == null) return new byte[] { 0x19, 0x00 };
        if (_linkState != LinkState.Online) return new byte[] { 0x19, 0x00 };
        var tick = _pollTick++;
        switch (tick % 4)
        {
            case 1:
                return MediumPoll[_mediumIndex++ % MediumPoll.Length];
            case 3:
                var slow = _slowPoll;
                return slow.Length == 0 ? SMeterRead : slow[_slowIndex++ % slow.Length];
            default:
                // Registrando si chiede anche lo stato dello squelch, per fermarsi quando la radio chiude.
                if (!_pollTransmitting && Recording.Recorder.Enabled && tick % 8 == 2) return SquelchRead;
                return _pollTransmitting ? TxMeters[_meterIndex++ % TxMeters.Length] : SMeterRead;
        }
    }
}
