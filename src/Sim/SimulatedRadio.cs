using System.Collections.Concurrent;
using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.Sim;

/// <summary>
/// Una radio finta che parla CI-V: serve per provare il programma senza radio collegate.
/// Passa dallo stesso percorso (messaggi, risposte, scope) di una radio vera.
/// </summary>
public sealed class SimulatedRadio : ICivTransport
{
    private sealed class Vfo
    {
        public long Frequency;
        public byte Mode;
        public byte Filter = 1;
        public byte Data;

        public Vfo Clone() => (Vfo)MemberwiseClone();
    }

    private sealed class Band
    {
        public required Vfo[] Vfos;
        public int Selected;
        public bool MemoryMode;
        public int MemoryGroup = 1;
        public int MemoryChannel = 1;
        public Vfo MemoryDisplay = new();
        public Vfo Current => MemoryMode ? MemoryDisplay : Vfos[Selected];
        public Vfo Other => Vfos[1 - Selected];
    }

    private readonly RadioProfile _profile;
    private readonly CivFrameParser _parser = new();
    private readonly BlockingCollection<byte[]> _outgoing = new();
    private readonly Dictionary<string, byte[]> _values = new();
    private readonly Dictionary<(int, int), MemoryRecord> _memories = new();
    private readonly object _gate = new();
    private readonly Random _random;
    private readonly Band[] _bands;

    private int _activeBand;
    private bool _transmitting;
    private bool _powered = true;
    private bool _scopeOn;
    private bool _scopeOutput;
    private int _split;
    private Thread? _pump;
    private Timer? _scopeTimer;
    private int _scopeTick;
    private int _scopeBusy;
    private volatile bool _disposed;

    private readonly int[] _scopeMode = { 0, 0 };
    private readonly long[] _scopeSpan = new long[2];
    private readonly int[] _scopeEdge = { 1, 1 };

    public SimulatedRadio(RadioProfile profile)
    {
        _profile = profile;
        _random = new Random(profile.DefaultAddress);
        Vfo V(long f, byte m, byte data = 0) => new() { Frequency = f, Mode = m, Data = data };
        _bands = profile.IsVhfUhf
            ? new[]
            {
                new Band { Vfos = new[] { V(144_300_000, 0x01), V(145_500_000, 0x05) } },
                new Band { Vfos = new[] { V(432_200_000, 0x01), V(433_500_000, 0x05) } },
            }
            : profile.HasDualReceiver
                // IC-7760: MAIN e SUB, ognuno con i suoi VFO A e B.
                ? new[]
                {
                    new Band { Vfos = new[] { V(14_074_000, 0x01, 1), V(7_100_000, 0x00) } },
                    new Band { Vfos = new[] { V(7_030_000, 0x03), V(3_573_000, 0x01) } },
                }
                : new[] { new Band { Vfos = new[] { V(14_074_000, 0x01, 1), V(7_100_000, 0x00) } } };
        // L'IC-705 parte dal gruppo di memorie 00.
        if (profile.FirstMemoryChannel == 0) (_bands[0].MemoryGroup, _bands[0].MemoryChannel) = (0, 0);
        _scopeSpan[0] = profile.IsVhfUhf ? 50_000 : 10_000;
        _scopeSpan[1] = 50_000;
        SeedValues();
        SeedMemories();
    }

    public string Description => L.T("Simulatore (demo)");

    /// <summary>Per le prove: il valore di una voce di menu (comando 1A 05 xx xx) o null se la radio non la conosce.</summary>
    public byte[]? MenuValue(params byte[] code)
    {
        lock (_gate) return _values.TryGetValue(CivBcd.Hex(code), out var value) ? value.ToArray() : null;
    }

    /// <summary>Per le prove: cambia il valore di una voce di menu come se lo avesse fatto la persona sulla radio.</summary>
    public void SetMenuValue(byte[] code, params byte[] value)
    {
        lock (_gate) _values[CivBcd.Hex(code)] = value;
    }

    /// <summary>In rete la radio manda ogni passata dello scope in un solo messaggio.</summary>
    public bool SinglePacketScope { get; set; }
    public event Action<byte[]>? DataReceived;
    public event Action<string>? Failed { add { } remove { } }

    private Band Active => _bands[_activeBand];

    private void SeedValues()
    {
        void Level(byte sub, int v) => _values[CivBcd.Hex(new byte[] { 0x14, sub })] = CivBcd.EncodeLevel(v);
        void Value(string key, params byte[] v) => _values[key] = v;

        Level(0x01, 72); Level(0x02, 255); Level(0x03, 0); Level(0x06, 80); Level(0x07, 128); Level(0x08, 128);
        Level(0x09, 128); Level(0x0A, 128); Level(0x0B, 112); Level(0x0C, 94); Level(0x0D, 128); Level(0x0E, 77);
        Level(0x0F, 90); Level(0x12, 128); Level(0x15, 64); Level(0x16, 128); Level(0x17, 128);

        Value("11", 0x00);
        Value("16 02", (byte)(_profile.IsVhfUhf ? 0 : 1));
        Value("16 12", 0x02);
        foreach (var sub in new byte[] { 0x22, 0x41, 0x42, 0x43, 0x45, 0x46, 0x47, 0x48, 0x4B, 0x4F, 0x50, 0x56, 0x59, 0x5A, 0x5B })
            _values[$"16 {sub:X2}"] = new byte[] { 0 };
        // APF e AFC solo dove il modello li ha: gli altri rispondono NG, come la radio vera.
        if (_profile.HasAudioPeakFilter) Value("16 32", 0x00);
        if (!_profile.PortableSupply) Value("16 4A", 0x00);
        Value("16 40", 0x01);
        Value("16 44", 0x00);
        Value("16 57", 0x01);
        Value("16 58", 0x00);
        if (_profile.IpPlusCommand.Length > 0) Value(CivBcd.Hex(_profile.IpPlusCommand), 0x00);
        Value("1A 03", CivBcd.ToByte(31));
        Value("1A 04", CivBcd.ToByte(6));
        Value("1B 00", CivBcd.EncodeTone(88.5));
        Value("1B 01", CivBcd.EncodeTone(88.5));
        Value("1B 02", CivBcd.EncodeDtcs(23));
        Value("1C 01", 0x00);
        Value("21 00", CivBcd.EncodeRit(0));
        Value("21 01", 0x00);
        Value("21 02", 0x00);
        // Timer di trasmissione della radio (1 = 3 minuti).
        Value(CivBcd.Hex(_profile.TimeOutTimerCommand), 0x01);
        // Voci del menu audio USB di una radio non ancora impostata: ingresso MIC e uscita AF (codici dai manuali CI-V).
        if (IcomAudioMenu.For(_profile) is { } audioMenu)
        {
            foreach (var item in audioMenu.Items) Value(CivBcd.Hex(item.Code), 0x00);
            _values[CivBcd.Hex(audioMenu.LevelCode)] = CivBcd.EncodeLevel(128);
        }
        Value("0C", CivBcd.EncodeOffset(600_000));
        Value("duplex", 0x10);
        Value("27 17 00", 0x00);
        Value("27 17 01", 0x00);
        Value("27 19 00", CivBcd.EncodeReference(0));
        Value("27 19 01", CivBcd.EncodeReference(0));
        Value("27 1A 00", 0x01);
        Value("27 1A 01", 0x01);
        Value("27 12", 0x00);
        Value("27 13", 0x00);
    }

    private void SeedMemories()
    {
        void Add(int group, int channel, long hz, byte mode, string name, bool data = false, int duplex = 0, long offset = 0, int tone = 0, double hzTone = 88.5) =>
            _memories[(group, channel)] = new MemoryRecord
            {
                Group = group, Channel = channel, FrequencyHz = hz, Mode = mode, Name = name, DataValue = data ? 1 : 0,
                Duplex = duplex, OffsetHz = offset, ToneType = tone, RepeaterTone = hzTone, SquelchTone = hzTone,
            };

        if (_profile.FirstMemoryChannel == 0)
        {
            Add(0, 0, 14_074_000, 0x01, "FT8 20m", true);
            Add(0, 1, 145_500_000, 0x05, "FM chiamata");
            Add(0, 2, 145_600_000, 0x05, "Ripetitore RV48", false, 1, 600_000, 1);
            Add(0, 3, 432_200_000, 0x01, "SSB 70cm");
            Add(1, 0, 7_030_000, 0x03, "CW QRP 40");
            Add(100, 0, 144_300_000, 0x01, "Chiamata 2m");
        }
        else if (!_profile.IsVhfUhf)
        {
            Add(0, 1, 14_074_000, 0x01, "FT8 20m", true);
            Add(0, 2, 7_074_000, 0x01, "FT8 40m", true);
            Add(0, 3, 3_573_000, 0x01, "FT8 80m", true);
            Add(0, 4, 14_200_000, 0x01, "SSB 20m");
            Add(0, 5, 7_100_000, 0x00, "SSB 40m");
            Add(0, 6, 7_030_000, 0x03, "CW QRP 40");
            Add(0, 7, 28_500_000, 0x01, "SSB 10m");
            Add(0, 8, 29_600_000, 0x05, "FM 10m");
            Add(0, 9, 50_150_000, 0x01, "SSB 6m");
            Add(0, 10, 10_000_000, 0x02, "Orario 10");
        }
        else
        {
            Add(1, 1, 144_300_000, 0x01, "SSB chiamata");
            Add(1, 2, 145_500_000, 0x05, "FM chiamata");
            Add(1, 3, 144_174_000, 0x01, "FT8 2m", true);
            Add(1, 4, 145_600_000, 0x05, "Ripetitore RV48", false, 1, 600_000, 1);
            Add(2, 1, 432_200_000, 0x01, "SSB 70cm");
            Add(2, 2, 433_500_000, 0x05, "FM 70cm");
            Add(2, 3, 438_800_000, 0x05, "Ripetitore RU", false, 1, 1_600_000, 1);
            Add(3, 1, 1_296_200_000, 0x01, "SSB 23cm");
        }
    }

    public void Open()
    {
        _pump = new Thread(Pump) { IsBackground = true, Name = L.T("Simulatore ") + _profile.Name };
        _pump.Start();
        _scopeTimer = new Timer(_ => ScopeTick(), null, 200, 80);
    }

    private void Pump()
    {
        try
        {
            foreach (var bytes in _outgoing.GetConsumingEnumerable()) DataReceived?.Invoke(bytes);
        }
        catch (ObjectDisposedException) { }
    }

    public void Write(byte[] data)
    {
        if (_disposed) return;
        lock (_gate)
            _parser.Feed(data, frame =>
            {
                if (frame.To == _profile.DefaultAddress) Handle(frame.From, frame.Body);
            });
    }

    private void Send(byte to, params byte[] body)
    {
        if (!_disposed && !_outgoing.IsAddingCompleted)
            _outgoing.Add(CivFrame.Build(to, _profile.DefaultAddress, body));
    }

    private void Ok(byte to) => Send(to, CivFrame.Ok);
    private void Ng(byte to) => Send(to, CivFrame.Ng);

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private void Handle(byte from, byte[] body)
    {
        var command = body[0];
        var data = body.AsSpan(1).ToArray();

        if (!_powered)
        {
            if (command == 0x18 && data.Length > 0 && data[0] == 0x01) { _powered = true; Ok(from); }
            return;
        }

        var band = Active;
        var vfo = band.Current;

        switch (command)
        {
            case 0x03: Send(from, Join(new byte[] { 0x03 }, CivBcd.EncodeFrequency(vfo.Frequency))); return;
            case 0x04: Send(from, 0x04, vfo.Mode, vfo.Filter); return;
            case 0x05 when data.Length >= 5:
            {
                var hz = CivBcd.DecodeFrequency(data.AsSpan(0, 5));
                if (!_profile.CanReceive(hz)) { Ng(from); return; }
                vfo.Frequency = hz; Ok(from); return;
            }
            case 0x06 when data.Length >= 1:
                vfo.Mode = data[0];
                vfo.Data = 0;
                if (data.Length > 1) vfo.Filter = data[1];
                Ok(from); return;
            case 0x07: HandleVfo(from, data); return;
            case 0x08:
                if (data.Length >= 2 && data[0] == 0xA0)
                {
                    if (data.Length != 1 + _profile.MemoryGroupBytes) { Ng(from); return; }
                    band.MemoryGroup = _profile.MemoryGroupBytes == 2 ? CivBcd.DecodeBigEndian(data.AsSpan(1, 2)) : CivBcd.FromByte(data[1]);
                    Ok(from); return;
                }
                if (data.Length >= 2) band.MemoryChannel = CivBcd.DecodeBigEndian(data.AsSpan(0, 2));
                band.MemoryMode = true;
                LoadMemoryDisplay(band);
                Ok(from); return;
            case 0x09:
            {
                var group = _profile.MemoryGroupBytes > 0 ? band.MemoryGroup : 0;
                var source = band.Current;
                _memories.TryGetValue((group, band.MemoryChannel), out var old);
                _memories[(group, band.MemoryChannel)] = new MemoryRecord
                {
                    Group = group, Channel = band.MemoryChannel, FrequencyHz = source.Frequency, Mode = source.Mode,
                    Filter = source.Filter, DataValue = source.Data != 0 ? 1 : 0, Name = old?.Name ?? "",
                    ToneType = _values["16 43"][0] != 0 ? 2 : _values["16 42"][0] != 0 ? 1 : 0,
                    RepeaterTone = CivBcd.DecodeTone(_values["1B 00"]), SquelchTone = CivBcd.DecodeTone(_values["1B 01"]),
                    Duplex = _profile.HasDuplex ? Math.Max(0, _values["duplex"][0] - 0x10) : 0,
                    OffsetHz = _profile.HasDuplex ? CivBcd.DecodeOffset(_values["0C"]) : 0,
                };
                Ok(from); return;
            }
            case 0x0A: band.Vfos[band.Selected] = band.MemoryDisplay.Clone(); Ok(from); return;
            case 0x0B: _memories.Remove((_profile.MemoryGroupBytes > 0 ? band.MemoryGroup : 0, band.MemoryChannel)); Ok(from); return;
            case 0x0C: Send(from, Join(new byte[] { 0x0C }, _values["0C"])); return;
            case 0x0D when data.Length >= 3: _values["0C"] = data[..3]; Ok(from); return;
            case 0x0E: Ok(from); return;
            case 0x0F:
                if (data.Length == 0) { Send(from, 0x0F, (byte)_split); return; }
                if (data[0] is 0x00 or 0x01) _split = data[0];
                else _values["duplex"] = new[] { data[0] };
                Ok(from); return;
            case 0x13: Ok(from); return;
            case 0x15 when data.Length >= 1 && data[0] == 0x07: Send(from, 0x15, 0x07, 0x00); return;
            case 0x15 when data.Length >= 1: Send(from, Join(new byte[] { 0x15, data[0] }, Meter(data[0]))); return;
            case 0x17: Ok(from); return;
            case 0x18:
                if (data.Length > 0 && data[0] == 0x00) { _powered = false; _transmitting = false; _scopeOutput = false; }
                Ok(from); return;
            case 0x19: Send(from, 0x19, 0x00, _profile.DefaultAddress); return;
            case 0x1A when data.Length >= 1 && data[0] == 0x00: HandleMemoryContent(from, data.AsSpan(1).ToArray()); return;
            case 0x1A when data.Length >= 1 && data[0] == 0x06:
                if (data.Length == 1) { Send(from, 0x1A, 0x06, vfo.Data, vfo.Data != 0 ? vfo.Filter : (byte)0); return; }
                vfo.Data = data[1];
                if (data.Length > 2 && data[2] != 0) vfo.Filter = data[2];
                Ok(from); return;
            case 0x1C when data.Length >= 1 && data[0] == 0x00:
                if (data.Length == 1) { Send(from, 0x1C, 0x00, (byte)(_transmitting ? 1 : 0)); return; }
                _transmitting = data[1] != 0; Ok(from); return;
            case 0x1C when data.Length >= 1 && data[0] == 0x03:
                Send(from, Join(new byte[] { 0x1C, 0x03 }, CivBcd.EncodeFrequency((_split == 1 ? band.Other : vfo).Frequency))); return;
            case 0x25 when data.Length >= 1:
            {
                var target = data[0] == 0 ? vfo : band.Other;
                if (data.Length == 1) { Send(from, Join(new byte[] { 0x25, data[0] }, CivBcd.EncodeFrequency(target.Frequency))); return; }
                target.Frequency = CivBcd.DecodeFrequency(data.AsSpan(1, 5)); Ok(from); return;
            }
            case 0x26 when data.Length >= 1:
            {
                var target = data[0] == 0 ? vfo : band.Other;
                if (data.Length == 1) { Send(from, 0x26, data[0], target.Mode, target.Data, target.Filter); return; }
                target.Mode = data[1];
                if (data.Length > 2) target.Data = data[2];
                if (data.Length > 3) target.Filter = data[3];
                Ok(from); return;
            }
            case 0x27: HandleScope(from, data); return;
            case 0x28: Ok(from); return;
        }

        HandleGeneric(from, body);
    }

    /// <summary>Comandi "semplici": il valore scritto viene riletto così com'è.</summary>
    private void HandleGeneric(byte from, byte[] body)
    {
        for (var prefixLength = Math.Min(4, body.Length); prefixLength >= 1; prefixLength--)
        {
            var key = CivBcd.Hex(body.AsSpan(0, prefixLength));
            if (!_values.TryGetValue(key, out var value)) continue;
            if (body.Length == prefixLength) Send(from, Join(body, value));
            else { _values[key] = body[prefixLength..]; Ok(from); }
            return;
        }
        Ng(from);
    }

    private void HandleVfo(byte from, byte[] data)
    {
        var band = Active;
        if (data.Length == 0) { band.MemoryMode = false; Ok(from); return; }
        switch (data[0])
        {
            case 0x00: band.MemoryMode = false; band.Selected = 0; break;
            case 0x01: band.MemoryMode = false; band.Selected = 1; break;
            case 0xA0: band.Vfos[1 - band.Selected] = band.Vfos[band.Selected].Clone(); break;
            case 0xB0:
                if (_profile.HasDualReceiver) (_bands[0], _bands[1]) = (_bands[1], _bands[0]);
                else (band.Vfos[0], band.Vfos[1]) = (band.Vfos[1], band.Vfos[0]);
                break;
            case 0xD0 when _profile.HasDualReceiver: _activeBand = 0; break;
            case 0xD1 when _profile.HasDualReceiver: _activeBand = 1; break;
            case 0xD2 when _profile.HasDualReceiver: Send(from, 0x07, 0xD2, (byte)_activeBand); return;
            default: Ng(from); return;
        }
        Ok(from);
    }

    private void LoadMemoryDisplay(Band band)
    {
        var group = _profile.MemoryGroupBytes > 0 ? band.MemoryGroup : 0;
        band.MemoryDisplay = _memories.TryGetValue((group, band.MemoryChannel), out var m)
            ? new Vfo { Frequency = m.FrequencyHz, Mode = m.Mode, Filter = m.Filter, Data = (byte)(m.DataMode ? 1 : 0) }
            : band.Vfos[band.Selected].Clone();
    }

    private void HandleMemoryContent(byte from, byte[] data)
    {
        var addressLength = 2 + _profile.MemoryGroupBytes;
        if (data.Length < addressLength) { Ng(from); return; }
        var address = data[..addressLength];
        var group = _profile.MemoryGroupBytes switch
        {
            1 => CivBcd.FromByte(address[0]),
            2 => CivBcd.DecodeBigEndian(address.AsSpan(0, 2)),
            _ => 0,
        };
        var channel = CivBcd.DecodeBigEndian(address.AsSpan(addressLength - 2, 2));

        if (data.Length == addressLength)
        {
            var content = _memories.TryGetValue((group, channel), out var record)
                ? record.Encode(_profile)
                : new byte[] { 0xFF };
            Send(from, Join(new byte[] { 0x1A, 0x00 }, address, content));
            return;
        }
        if (data.Length == addressLength + 1 && data[addressLength] == 0xFF)
        {
            _memories.Remove((group, channel));
            Ok(from);
            return;
        }
        // Come una radio vera, rifiuta un canale di lunghezza sbagliata.
        if (data.Length - addressLength != MemoryRecord.DataLength(_profile) ||
            MemoryRecord.Parse(_profile, Join(new byte[] { 0x1A, 0x00 }, data)) is not { } written)
        {
            Ng(from);
            return;
        }
        _memories[(group, channel)] = written;
        Ok(from);
    }

    private void HandleScope(byte from, byte[] data)
    {
        if (data.Length == 0) { Ng(from); return; }
        switch (data[0])
        {
            case 0x10:
                if (data.Length == 1) { Send(from, 0x27, 0x10, (byte)(_scopeOn ? 1 : 0)); return; }
                _scopeOn = data[1] != 0; Ok(from); return;
            case 0x11:
                if (data.Length == 1) { Send(from, 0x27, 0x11, (byte)(_scopeOutput ? 1 : 0)); return; }
                _scopeOutput = data[1] != 0; Ok(from); return;
            case 0x14 when data.Length >= 2:
            {
                var rx = data[1] & 1;
                if (data.Length == 2) { Send(from, 0x27, 0x14, (byte)rx, (byte)_scopeMode[rx]); return; }
                _scopeMode[rx] = data[2]; Ok(from); return;
            }
            case 0x15 when data.Length >= 2:
            {
                var rx = data[1] & 1;
                if (data.Length == 2) { Send(from, Join(new byte[] { 0x27, 0x15, (byte)rx }, CivBcd.EncodeFrequency(_scopeSpan[rx]))); return; }
                _scopeSpan[rx] = CivBcd.DecodeFrequency(data.AsSpan(2, 5)); Ok(from); return;
            }
            case 0x16 when data.Length >= 2:
            {
                var rx = data[1] & 1;
                if (data.Length == 2) { Send(from, 0x27, 0x16, (byte)rx, (byte)_scopeEdge[rx]); return; }
                _scopeEdge[rx] = data[2]; Ok(from); return;
            }
            default:
                HandleGeneric(from, Join(new byte[] { 0x27 }, data));
                return;
        }
    }

    // ---------- Segnali finti ----------

    private static double Hash(long n, int salt)
    {
        unchecked
        {
            var x = (ulong)(n * 2654435761L + salt * 97531L);
            x ^= x >> 13; x *= 0x9E3779B97F4A7C15UL; x ^= x >> 29;
            return (x & 0xFFFFFF) / (double)0xFFFFFF;
        }
    }

    private static readonly (long Low, int Width, double Strength)[] DemoStations =
    {
        (144_300_300, 2400, 112), (144_281_000, 2400, 84), (144_268_500, 150, 70), (144_319_000, 150, 96),
        (144_334_000, 2400, 66), (432_200_400, 2400, 90), (432_182_000, 150, 72), (432_231_000, 2400, 78),
        (1_296_200_500, 2400, 68), (1_296_172_000, 150, 60),
    };

    /// <summary>Livello (0…160) del segnale finto a una data frequenza.</summary>
    private double SignalAt(long hz, double resolutionHz, int tick)
    {
        var best = 0.0;
        var vhf = hz > 100_000_000;
        var slot = vhf ? 12_500L : 3_500L;
        var first = hz / slot - 1;
        for (var n = first; n <= first + 2; n++)
        {
            var presence = Hash(n, 1);
            if (presence < (vhf ? 0.80 : 0.62)) continue;
            var center = n * slot + (long)(Hash(n, 2) * slot * 0.6);
            var kind = (int)(Hash(n, 3) * 3);
            var strength = 35 + Hash(n, 4) * 85;
            double width = kind switch { 0 => 120, 1 => 2400, _ => vhf ? 9000 : 2400 };
            var low = kind == 1 ? center : center - width / 2;
            var distance = hz < low ? low - hz : hz > low + width ? hz - (low + width) : 0;
            var shape = Math.Exp(-distance / Math.Max(60, resolutionHz * 0.7));
            if (shape < 0.02) continue;

            double level = kind switch
            {
                // telegrafia: si accende e si spegne
                0 => Hash(n * 31 + tick / 3, 5) > 0.35 ? strength : 6,
                // voce: forma irregolare che cambia
                1 => (Hash(n * 7 + tick / 14, 6) > 0.25 ? 1.0 : 0.15) * strength *
                     (0.45 + 0.55 * Hash((long)((hz - low) / 160) + tick * 13L, 7)) *
                     (1.0 - 0.45 * Math.Clamp((hz - low) / width, 0, 1)),
                _ => strength * (0.82 + 0.18 * Hash((long)(hz / 400) + tick, 8)),
            };
            best = Math.Max(best, level * shape);
        }

        // Alcune stazioni fisse vicino alle frequenze di chiamata, così la demo VHF/UHF non è vuota.
        foreach (var station in DemoStations)
        {
            var distance = hz < station.Low ? station.Low - hz : hz > station.Low + station.Width ? hz - (station.Low + station.Width) : 0;
            var shape = Math.Exp(-distance / Math.Max(60, resolutionHz * 0.7));
            if (shape < 0.02) continue;
            var level = station.Width < 1000
                ? Hash(station.Low + tick / 3, 12) > 0.3 ? station.Strength : 8
                : (Hash(station.Low + tick / 18, 13) > 0.18 ? 1.0 : 0.2) * station.Strength *
                  (0.5 + 0.5 * Hash((long)((hz - station.Low) / 170) + tick * 17L, 14));
            best = Math.Max(best, level * shape);
        }

        // Finestra FT8: tanti segnali stretti a cicli di 15 secondi.
        long[] ft8 = { 3_573_000, 7_074_000, 14_074_000, 21_074_000, 28_074_000, 50_313_000, 144_174_000 };
        foreach (var start in ft8)
        {
            if (hz < start || hz > start + 2900) continue;
            var n = (hz - start) / 62;
            if (Hash(n + start, 9) > 0.55)
                best = Math.Max(best, 45 + 75 * Hash(n + start, 10) * (0.8 + 0.2 * Hash(n + tick, 11)));
        }
        return best;
    }

    private byte[] Meter(byte sub)
    {
        var vfo = Active.Current;
        var power = CivBcd.DecodeBigEndian(_values["14 0A"]);
        var wave = 0.55 + 0.45 * Math.Abs(Math.Sin(Environment.TickCount64 / 260.0)) * (0.7 + 0.3 * _random.NextDouble());
        var cw = vfo.Mode is 0x05 or 0x04;
        int raw = sub switch
        {
            0x02 => _transmitting ? 0 : SMeterNow(),
            0x11 => _transmitting ? (int)(power / 255.0 * 213 * (cw ? 1.0 : wave)) : 0,
            0x12 => _transmitting ? 18 + _random.Next(6) : 0,
            0x13 => _transmitting ? (int)(80 * wave) : 0,
            0x14 => _transmitting && _values["16 44"][0] != 0 ? (int)(120 * wave) : 0,
            0x15 => (_profile.PortableSupply ? 205 : _profile.DeckSupply ? 151 : 163) + _random.Next(3),
            0x16 => _transmitting ? (int)(30 + power / 255.0 * (_profile.PortableSupply ? 80 : _profile.DeckSupply ? 130 : 160) * wave) : 14,
            _ => 0,
        };
        return CivBcd.EncodeLevel(Math.Clamp(raw, 0, 255));
    }

    private int SMeterNow()
    {
        var vfo = Active.Current;
        var peak = 0.0;
        var tick = _scopeTick;
        for (var offset = -1200; offset <= 2400; offset += 200)
        {
            var hz = vfo.Frequency + (vfo.Mode == 0x00 ? -offset : offset);
            peak = Math.Max(peak, SignalAt(hz, 200, tick));
        }
        return Math.Clamp((int)(peak * 1.45) + _random.Next(10), 8, 230);
    }

    private (long Start, long End, int Mode, long First, long Second) ScopeRange(int rx)
    {
        var vfo = _profile.HasDualReceiver ? _bands[rx].Current : Active.Current;
        var mode = _scopeMode[rx];
        if (mode is 0 or 2)
        {
            var span = _scopeSpan[rx];
            return (vfo.Frequency - span, vfo.Frequency + span, mode, vfo.Frequency, span);
        }
        var width = new long[] { 50_000, 100_000, 200_000, 500_000 }[Math.Clamp(_scopeEdge[rx] - 1, 0, 3)];
        var start = vfo.Frequency / width * width;
        return (start, start + width, mode, start, start + width);
    }

    private void ScopeTick()
    {
        if (Interlocked.Exchange(ref _scopeBusy, 1) == 1) return;
        try
        {
            List<byte[]>? frames = null;
            lock (_gate)
            {
                _scopeTick++;
                if (_disposed || !_powered || !_scopeOn || !_scopeOutput) return;
                if (_outgoing.Count > 40) return;
                var rx = _profile.HasDualReceiver ? _values["27 12"][0] & 1 : 0;
                frames = ScopeFrames(rx);
            }
            foreach (var body in frames) Send(CivFrame.DefaultController, body);
        }
        finally { Interlocked.Exchange(ref _scopeBusy, 0); }
    }

    private List<byte[]> ScopeFrames(int rx)
    {
        var (start, end, mode, first, second) = ScopeRange(rx);
        var points = new byte[ScopeAssembler.PointCount];
        var step = (end - start) / (double)(points.Length - 1);
        for (var i = 0; i < points.Length; i++)
        {
            var hz = (long)(start + step * i);
            var noise = 14 + _random.NextDouble() * 12;
            var signal = _transmitting ? 0 : SignalAt(hz, step, _scopeTick);
            if (_transmitting)
            {
                var vfo = Active.Current;
                var delta = hz - vfo.Frequency;
                if (vfo.Mode == 0x00) delta = -delta;
                if (delta > 100 && delta < 2800) signal = 90 + _random.NextDouble() * 50;
            }
            points[i] = (byte)Math.Clamp(Math.Max(noise, signal + _random.NextDouble() * 6), 0, ScopeAssembler.MaxAmplitude);
        }

        if (SinglePacketScope)
            return new List<byte[]>
            {
                Join(new byte[] { 0x27, 0x00, (byte)rx, 0x01, 0x01, (byte)mode },
                    CivBcd.EncodeFrequency(first), CivBcd.EncodeFrequency(second), new byte[] { 0x00 }, points),
            };

        var frames = new List<byte[]>(11)
        {
            Join(new byte[] { 0x27, 0x00, (byte)rx, 0x01, 0x11, (byte)mode },
                CivBcd.EncodeFrequency(first), CivBcd.EncodeFrequency(second), new byte[] { 0x00 }),
        };
        for (var division = 2; division <= 11; division++)
        {
            var offset = (division - 2) * 50;
            var length = Math.Min(50, points.Length - offset);
            frames.Add(Join(new byte[] { 0x27, 0x00, (byte)rx, CivBcd.ToByte(division), 0x11 }, points.AsSpan(offset, length).ToArray()));
        }
        return frames;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scopeTimer?.Dispose();
        _outgoing.CompleteAdding();
        _pump?.Join(300);
    }
}
