using DualRigControl.Civ;
using DualRigControl.Localization;
using DualRigControl.Net;
using DualRigControl.Remote;
using DualRigControl.Storage;

namespace IU4QRW.Remoto;

/// <summary>Una scelta fra più valori (modo, preamplificatore…): il testo e il valore da mandare.</summary>
public sealed record Choice(string Label, int Value);

/// <summary>Un comando con poche scelte, mostrato come pulsante che le scorre.</summary>
public sealed record RadioSwitch(string Title, Choice[] Choices, Func<int> Current, Action<int> Set);

/// <summary>Un livello 0…100 mostrato come cursore.</summary>
public sealed record RadioLevel(string Title, Func<int> Current, Action<int> Set);

/// <summary>Una radio remota vista dallo schermo del telefono.</summary>
public interface IRadioSession : IDisposable
{
    Task ConnectAsync();
    bool Online { get; }
    long Frequency { get; }
    int Mode { get; }
    Choice[] Modes { get; }
    (string Name, long Hz, int Mode)[] Bands { get; }
    bool Transmitting { get; }
    /// <summary>S-meter in ricezione, potenza in trasmissione (0…1).</summary>
    double Meter { get; }
    string MeterText { get; }
    string SwrText { get; }
    RadioSwitch[] Switches { get; }
    RadioLevel[] Levels { get; }
    /// <summary>Vuoto se si può trasmettere, altrimenti il perché.</summary>
    string TransmitBlock { get; }
    /// <summary>Un avviso da mostrare (dalla stazione o dalla radio), o "".</summary>
    string Notice { get; }
    int AudioRate { get; }
    event Action<byte[]>? Audio;
    event Action<string>? Lost;
    void SetFrequency(long hz);
    void SetMode(int mode);
    void SetBand((string Name, long Hz, int Mode) band);
    void SetTransmit(bool transmit);
    void SendAudio(byte[] pcm);
    bool HasTuner { get; }
    void Tune();
    /// <summary>La radio è accesa e si ha il comando.</summary>
    bool CanPowerOff { get; }
    /// <summary>La radio non risponde (forse è spenta) e si può provare ad accenderla.</summary>
    bool CanPowerOn { get; }
    void PowerOff();
    void PowerOn();
}

/// <summary>Radio Icom: via CI-V, direttamente in rete o tramite la stazione remota.</summary>
public sealed class IcomSession : IRadioSession
{
    private readonly SavedDevice _device;
    private readonly string _baseId, _password;
    private readonly RadioProfile _profile;
    private CivClient? _client;
    private LanTransport? _lan;
    private RemoteStationTransport? _remote;
    private IRadioAudioTransport? _audio;
    private volatile bool _closed;

    private long _frequency;
    private int _mode = 1;
    private bool _data;
    private int _filter = 1;
    private volatile bool _transmitting;
    private long _pttAt;
    private int _sRaw, _poRaw, _swrRaw, _power, _rfGain = 255, _squelch;
    private int _preamp, _attenuator, _blanker, _reduction;
    private string _notice = "";
    private int _poll;
    private long _readyAt;

    /// <summary>Quanti FE precedono l'accensione dal cavo USB (il numero per 115200 baud va bene anche più piano).</summary>
    private const int WakePreambles = 180;

    /// <summary>Il valore del modo in elenco: codice CI-V, con 0x100 per i modi dati.</summary>
    private const int DataFlag = 0x100;

    public IcomSession(SavedDevice device, string baseId, string password)
    {
        _device = device;
        _baseId = baseId;
        _password = password;
        _profile = RadioProfile.For(device.Kind);
        Modes = _profile.Modes.Select(m => new Choice(m.Name, m.Code))
            .Concat(new[] { new Choice("USB-D", 0x01 | DataFlag), new Choice("LSB-D", 0x00 | DataFlag) }).ToArray();
        Switches = new[]
        {
            new RadioSwitch("Preamp", new[] { new Choice("spento", 0), new Choice("1", 1), new Choice("2", 2) },
                () => _preamp, v => Command(0x16, 0x02, (byte)v)),
            new RadioSwitch("Attenuatore", new[] { new Choice("spento", 0), new Choice("acceso", 1) },
                () => _attenuator, v => Command(0x11, v == 0 ? (byte)0 : _profile.AttenuatorValue)),
            new RadioSwitch("NB", new[] { new Choice("spento", 0), new Choice("acceso", 1) }, () => _blanker, v => Command(0x16, 0x22, (byte)v)),
            new RadioSwitch("NR", new[] { new Choice("spento", 0), new Choice("acceso", 1) }, () => _reduction, v => Command(0x16, 0x40, (byte)v)),
        };
        Levels = new[]
        {
            new RadioLevel("Potenza", () => Percent(_power), v => Level(0x0A, v, ref _power)),
            new RadioLevel("Guadagno RF", () => Percent(_rfGain), v => Level(0x02, v, ref _rfGain)),
            new RadioLevel("Squelch", () => Percent(_squelch), v => Level(0x03, v, ref _squelch)),
        };
    }

    private static int Percent(int raw) => (int)Math.Round(raw * 100 / 255.0);

    private void Level(byte which, int percent, ref int stored)
    {
        stored = (int)Math.Round(percent * 255 / 100.0);
        var level = CivBcd.EncodeLevel(stored);
        _client?.Post(new byte[] { 0x14, which, level[0], level[1] }, "livello" + which);
    }

    private void Command(params byte[] body) => _client?.Post(body);

    public bool Online => _client?.IsAlive == true;
    public long Frequency => _frequency;
    public int Mode => _data && _mode <= 1 ? _mode | DataFlag : _mode;
    public Choice[] Modes { get; }
    public (string Name, long Hz, int Mode)[] Bands => _profile.Bands.Select(b => (b.Name, b.Default, (int)b.DefaultMode)).ToArray();
    public bool Transmitting => _transmitting;
    public double Meter => _transmitting ? Math.Clamp(_poRaw * _profile.PowerMeterFactor / 255.0, 0, 1) : Scales.SMeterPosition(_sRaw);
    public string MeterText => _transmitting
        ? $"Po {Math.Round(Scales.PowerPercent((int)Math.Round(_poRaw * _profile.PowerMeterFactor)))}%"
        : Scales.SMeterText(_sRaw);
    public string SwrText => _transmitting ? $"ROS {Scales.Swr(_swrRaw):0.0}" : "";
    public RadioSwitch[] Switches { get; }
    public RadioLevel[] Levels { get; }
    public string TransmitBlock => !Online ? "La radio non risponde."
        : _remote is { CanChangeMenus: false } ? "Non hai il comando di questa radio: sola ricezione."
        : "";
    public string Notice => _notice;
    public int AudioRate => _audio?.AudioSampleRate ?? 16000;
    public event Action<byte[]>? Audio;
    public event Action<string>? Lost;
    public bool HasTuner => _profile.HasTuner;

    public async Task ConnectAsync()
    {
        ICivTransport transport;
        if (_device.Via == Via.IcomLan)
        {
            _lan = new LanTransport(new LanOptions(_device.Host, _device.Port, _device.User, _password));
            transport = _lan;
        }
        else
        {
            _remote = new RemoteStationTransport(_device.Host, _device.Port, _password, _device.StationDevice, _device.Kind, _baseId, _device.User);
            _remote.Notice += note => _notice = note;
            transport = _remote;
        }
        _audio = (IRadioAudioTransport)transport;
        _audio.RadioAudioReceived += pcm => Audio?.Invoke(pcm);
        var client = new CivClient(transport, _profile.DefaultAddress);
        if (_remote != null) client.PollTimeoutMs = 800;
        client.FrameReceived += Frame;
        client.Failed += message =>
        {
            if (!_closed) Lost?.Invoke(message);
        };
        _client = client;
        await Task.Run(client.Start);
        if (_closed) return;

        // L'indirizzo CI-V: quello della stazione, o quello dichiarato dalla radio in rete, o quelli del modello.
        var candidates = new List<byte>();
        if (_remote?.Device is { CivAddress: > 0 and <= 0xDF } shared) candidates.Add((byte)shared.CivAddress);
        if (_lan?.Session.DeclaredCivAddress is { } declared) candidates.Add(declared);
        candidates.Add(_profile.DefaultAddress);
        candidates.AddRange(_profile.AlternateAddresses);
        var answered = false;
        foreach (var candidate in candidates.Distinct())
        {
            client.RadioAddress = candidate;
            answered = await client.RequestAsync(new byte[] { 0x19, 0x00 }, 900) != null;
            if (answered) break;
        }
        // Radio spenta: resta l'indirizzo più probabile, per poterla accendere.
        if (!answered) client.RadioAddress = candidates[0];
        client.NextPoll = NextPoll;
        _readyAt = Environment.TickCount64;
        if (_lan != null) await CheckAudioInputAsync(client);
    }

    /// <summary>In rete la radio deve prendere l'audio dalla rete, altrimenti trasmette senza potenza.</summary>
    private async Task CheckAudioInputAsync(CivClient client)
    {
        if (IcomAudioMenu.ForNetwork(_profile) is not { } menu) return;
        var result = await menu.CheckAsync(client, false, () => _transmitting, () => !_closed);
        var summary = IcomAudioMenu.Summary(result, true, true);
        if (result.Wrong.Count > 0 || result.LevelZero) _notice = summary;
    }

    private static readonly byte[][] SlowPoll =
    {
        new byte[] { 0x03 }, new byte[] { 0x1C, 0x00 }, new byte[] { 0x04 }, new byte[] { 0x1A, 0x06 }, new byte[] { 0x14, 0x0A },
        new byte[] { 0x1C, 0x00 }, new byte[] { 0x14, 0x02 }, new byte[] { 0x14, 0x03 }, new byte[] { 0x16, 0x02 },
        new byte[] { 0x11 }, new byte[] { 0x16, 0x22 }, new byte[] { 0x16, 0x40 },
    };

    private byte[]? NextPoll()
    {
        var tick = _poll++;
        if (tick % 2 == 0) return SlowPoll[tick / 2 % SlowPoll.Length];
        if (!_transmitting) return new byte[] { 0x15, 0x02 };
        return tick % 4 == 1 ? new byte[] { 0x15, 0x11 } : new byte[] { 0x15, 0x12 };
    }

    private void Frame(CivFrame frame)
    {
        var b = frame.Body;
        if (b.Length < 2) return;
        switch (b[0])
        {
            case 0x00 or 0x03 when b.Length >= 6: _frequency = CivBcd.DecodeFrequency(b.AsSpan(1, 5)); break;
            case 0x01 or 0x04:
                _mode = b[1];
                if (b.Length > 2) _filter = b[2];
                break;
            case 0x1A when b[1] == 0x06 && b.Length >= 3: _data = b[2] != 0; break;
            case 0x1C when b[1] == 0x00 && b.Length >= 3:
                // Appena dopo il nostro PTT la risposta può essere ancora quella vecchia.
                if (Environment.TickCount64 - _pttAt > 600) _transmitting = b[2] != 0;
                break;
            case 0x15 when b.Length >= 4:
                var raw = CivBcd.DecodeBigEndian(b.AsSpan(2, 2));
                if (b[1] == 0x02) _sRaw = raw;
                else if (b[1] == 0x11) _poRaw = raw;
                else if (b[1] == 0x12) _swrRaw = raw;
                break;
            case 0x14 when b.Length >= 4:
                var level = CivBcd.DecodeBigEndian(b.AsSpan(2, 2));
                if (b[1] == 0x0A) _power = level;
                else if (b[1] == 0x02) _rfGain = level;
                else if (b[1] == 0x03) _squelch = level;
                break;
            case 0x16 when b.Length >= 3:
                if (b[1] == 0x02) _preamp = b[2];
                else if (b[1] == 0x22) _blanker = b[2];
                else if (b[1] == 0x40) _reduction = b[2];
                break;
            case 0x11: _attenuator = b[1] == 0 ? 0 : 1; break;
        }
    }

    public void SetFrequency(long hz)
    {
        if (_client == null || !_profile.CanReceive(hz)) return;
        _frequency = hz;
        _client.Post(new byte[] { 0x05 }.Concat(CivBcd.EncodeFrequency(hz)).ToArray(), "frequenza");
    }

    public void SetMode(int mode)
    {
        if (_client == null) return;
        var code = (byte)(mode & 0xFF);
        var data = (mode & DataFlag) != 0;
        var filter = (byte)Math.Clamp(_filter, 1, 3);
        _mode = code;
        _data = data;
        _client.Post(new byte[] { 0x06, code, filter });
        _client.Post(new byte[] { 0x1A, 0x06, (byte)(data ? 1 : 0), data ? filter : (byte)0 });
    }

    public void SetBand((string Name, long Hz, int Mode) band)
    {
        SetFrequency(band.Hz);
        SetMode(band.Mode);
    }

    public void SetTransmit(bool transmit)
    {
        if (_client == null || (transmit && TransmitBlock.Length > 0)) return;
        _pttAt = Environment.TickCount64;
        _transmitting = transmit;
        _client.Post(new byte[] { 0x1C, 0x00, (byte)(transmit ? 1 : 0) });
    }

    public void SendAudio(byte[] pcm)
    {
        if (_transmitting) _audio?.SendRadioAudio(pcm);
    }

    public void Tune() => Command(0x1C, 0x01, 0x02);

    private bool HasControl => _remote?.CanChangeMenus ?? true;
    public bool CanPowerOff => Online && HasControl;
    public bool CanPowerOn => !Online && HasControl && _client != null && _readyAt > 0 && Environment.TickCount64 - _readyAt > 2500;

    public void PowerOff()
    {
        if (!CanPowerOff) return;
        SetTransmit(false);
        Command(0x18, 0x00);
    }

    public void PowerOn()
    {
        if (_client is not { } client) return;
        // In rete basta il comando; dal cavo USB della stazione serve prima la «sveglia» di FE.
        if (_lan != null) client.Post(new byte[] { 0x18, 0x01 });
        else
            client.WriteRaw(Enumerable.Repeat(CivFrame.Preamble, WakePreambles)
                .Concat(CivFrame.Build(client.RadioAddress, client.ControllerAddress, new byte[] { 0x18, 0x01 })).ToArray());
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        var client = _client;
        _client = null;
        if (client == null) return;
        // Si lascia sempre la radio in ricezione.
        if (_transmitting) client.Post(new byte[] { 0x1C, 0x00, 0x00 });
        _transmitting = false;
        _lan?.CancelOpen();
        Task.Run(() =>
        {
            client.Flush(600);
            client.Dispose();
        });
    }
}

/// <summary>Yaesu FT-991A: sempre tramite la stazione remota, con i suoi comandi e le sue protezioni.</summary>
public sealed class YaesuSession : IRadioSession
{
    private readonly SavedDevice _device;
    private readonly string _baseId, _password;
    private RemoteStationLink? _link;
    private volatile StationState? _state;
    private long _frequency, _frequencyAt;
    private volatile bool _ptt;
    private long _pttAt;
    private string _notice = "";
    private int _noticeNumber;
    private volatile bool _closed;

    public YaesuSession(SavedDevice device, string baseId, string password)
    {
        _device = device;
        _baseId = baseId;
        _password = password;
        Choice[] OnOff() => new[] { new Choice("spento", 0), new Choice("acceso", 1) };
        Switches = new[]
        {
            new RadioSwitch("Preamp", new[] { new Choice("IPO", 0), new Choice("Amp 1", 1), new Choice("Amp 2", 2) },
                () => State.Preamp, v => Cat($"PA0{v};")),
            new RadioSwitch("Attenuatore", OnOff(), () => State.Attenuator ? 1 : 0, v => Cat($"RA0{v};")),
            new RadioSwitch("NB", OnOff(), () => State.NoiseBlanker ? 1 : 0, v => Cat($"NB0{v};")),
            new RadioSwitch("NR", OnOff(), () => State.NoiseReduction ? 1 : 0, v => Cat($"NR0{v};")),
        };
        Levels = new[]
        {
            new RadioLevel("Potenza (W)", () => State.Power, v => Cat(YaesuCat.Number("PC", Math.Clamp(v, 5, 100)))),
            new RadioLevel("Guadagno RF", () => (int)Math.Round(State.RfGain * 100 / 255.0), v => Cat(YaesuCat.Number("RG0", v * 255 / 100))),
            new RadioLevel("Squelch", () => State.Squelch, v => Cat(YaesuCat.Number("SQ0", v))),
        };
    }

    private StationState State => _state ?? new StationState();

    private void Cat(string command) => _link?.Send("cat", command);

    public bool Online => _state?.RadioOnline == true;
    public long Frequency => Environment.TickCount64 - _frequencyAt < 1500 ? _frequency
        : State.VfoMemory != '0' && State.ShownFrequency > 0 ? State.ShownFrequency : State.FrequencyA;
    public int Mode => State.VfoMemory != '0' ? State.ShownMode : State.Mode;
    public Choice[] Modes { get; } = YaesuCat.Modes.Where(m => "12345C8B".Contains(m.Code)).Select(m => new Choice(m.Name, m.Code)).ToArray();
    public (string Name, long Hz, int Mode)[] Bands => YaesuCat.Bands
        .Select(b => (b.Name, b.Hz, (int)(b.Hz < 10_000_000 ? '1' : '2'))).ToArray();
    public bool Transmitting => _ptt || State.Transmitting;
    public double Meter => (Transmitting ? State.PowerMeter : State.SMeter) / 255.0;
    public string MeterText => Transmitting ? $"Po {Math.Round(State.PowerMeter * 100 / 255.0)}%" : Scales.YaesuSMeterText(State.SMeter);
    public string SwrText => Transmitting ? $"ROS {Scales.Swr(State.Swr):0.0}" : "";
    public RadioSwitch[] Switches { get; }
    public RadioLevel[] Levels { get; }
    public string TransmitBlock => !Online ? "La radio non risponde."
        : State.Role is "tune" or "listen" ? "Non hai il comando di questa radio: sola ricezione."
        : "";
    public string Notice => State.AudioWarning.Length > 0 ? State.AudioWarning : _notice;
    /// <summary>La stazione può mettere l'audio USB nel menu della radio.</summary>
    public bool CanUseUsbAudio => Online && State is { AudioMenuControl: true, CanUseUsbAudio: true } && State.Role is not ("tune" or "listen");
    public void UseUsbAudio() => _link?.Send("audio-usb", value: 1);
    public bool CanPowerOn => _state is { PowerControl: true, RadioOnline: false, PoweringOn: false } && State.Role is not ("tune" or "listen");
    public bool CanPowerOff => _state is { PowerControl: true, RadioOnline: true, PoweringOn: false } && State.Role is not ("tune" or "listen");
    public bool PoweringOn => _state?.PoweringOn == true;
    public void PowerOn() => _link?.Send("power", value: 1);

    public void PowerOff()
    {
        // Prima in ricezione: la stazione ferma comunque tutto ciò che era partito da qui.
        SetTransmit(false);
        _link?.Send("power", value: 0);
    }
    public int AudioRate => MuLaw.SampleRate;
    public event Action<byte[]>? Audio;
    public event Action<string>? Lost;
    public bool HasTuner => true;

    public async Task ConnectAsync()
    {
        var link = RemoteStationLink.Open(_device.Host, _device.Port, _password, _device.StationDevice, DeviceKind.Ft991a, _baseId, user: _device.User);
        link.StateReceived += state =>
        {
            _state = state;
            if (state.NoticeNumber != _noticeNumber)
            {
                _noticeNumber = state.NoticeNumber;
                _notice = state.Notice;
            }
            // La stazione ha fermato la trasmissione (o non l'ha avviata): qui il PTT si spegne.
            if (_ptt && !state.RemotePtt && Environment.TickCount64 - _pttAt > 1500) _ptt = false;
        };
        link.AudioReceived += pcm => Audio?.Invoke(pcm);
        link.Failed += message =>
        {
            if (!_closed) Lost?.Invoke(message);
        };
        _link = link;
        await link.Ready;
    }

    public void SetFrequency(long hz)
    {
        hz = Math.Clamp(hz, YaesuCat.MinimumHz, YaesuCat.MaximumHz);
        _frequency = hz;
        _frequencyAt = Environment.TickCount64;
        Cat(YaesuCat.Frequency(hz));
    }

    public void SetMode(int mode) => Cat(YaesuCat.Mode((char)mode));

    public void SetBand((string Name, long Hz, int Mode) band)
    {
        SetFrequency(band.Hz);
        SetMode(band.Mode);
    }

    public void SetTransmit(bool transmit)
    {
        if (transmit && TransmitBlock.Length > 0) return;
        _ptt = transmit;
        _pttAt = Environment.TickCount64;
        _link?.Send("ptt", value: transmit ? 1 : 0);
    }

    public void SendAudio(byte[] pcm)
    {
        if (_ptt) _link?.SendAudio(pcm);
    }

    public void Tune() => _link?.Send("tune");

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        var link = _link;
        _link = null;
        if (link == null) return;
        if (_ptt) link.Send("ptt", value: 0);
        _ptt = false;
        // La chiusura dice alla stazione di fermare ciò che era partito da qui.
        Task.Run(link.Dispose);
    }
}
