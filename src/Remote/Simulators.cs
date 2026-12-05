using System.Globalization;
using System.Text;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>La porta «Standard» finta della radio simulata.</summary>
public sealed class SimulatedPttLine : IPttLine
{
    private readonly SimulatedFt991 _radio;

    public SimulatedPttLine(SimulatedFt991 radio) => _radio = radio;

    public string Name => L.T("COM simulata (Standard)");
    /// <summary>Per le prove: il problema da dare aprendo la porta, o null.</summary>
    public string? Problem { get; set; }
    /// <summary>Per le prove: le linee mosse, per esempio «Rts on».</summary>
    public List<string> Moves { get; } = new();

    public string? Set(PttKind kind, bool on)
    {
        if (Problem != null) return Problem;
        lock (Moves) Moves.Add($"{kind} {(on ? "on" : "off")}");
        _radio.SetLine(kind, on);
        return null;
    }

    public void Release()
    {
        if (!_radio.KeyedByLine) return;
        lock (Moves) Moves.Add("release");
        _radio.SetLine(PttKind.Rts, false);
    }

    public void Dispose() => Release();
}

/// <summary>Una FT-991A finta, per la dimostrazione e le prove: nessuna radio viene toccata.</summary>
public sealed class SimulatedFt991 : ITextLink
{
    /// <summary>Durata finta di una memoria CW o vocale.</summary>
    private const int MessageMs = 1500;

    private readonly StringBuilder _replies = new();
    private readonly Random _random = new(991);
    private readonly Dictionary<string, string> _values = new()
    {
        ["MD0"] = "2", ["PC"] = "050", ["AG0"] = "080", ["RG0"] = "255", ["SQ0"] = "000", ["GT0"] = "4",
        ["PA0"] = "1", ["RA0"] = "0", ["NB0"] = "0", ["NR0"] = "0", ["NA0"] = "0", ["SH0"] = "14", ["IS0"] = "+0000",
        ["NL0"] = "005", ["RL0"] = "08", ["BC0"] = "0", ["BP00"] = "000", ["BP01"] = "150", ["CO00"] = "0000",
        ["CO01"] = "0800", ["CO02"] = "0000", ["CO03"] = "0025", ["MG"] = "050", ["PR0"] = "0", ["PL"] = "050",
        ["ML0"] = "000", ["ML1"] = "030", ["VX"] = "0", ["VG"] = "050", ["VD"] = "0500", ["KR"] = "1", ["KS"] = "020",
        ["KP"] = "40", ["BI"] = "0", ["SD"] = "0200", ["CS"] = "0", ["AC"] = "000", ["LK"] = "0", ["FT"] = "0",
        ["CT0"] = "0", ["CN00"] = "008", ["CN01"] = "000", ["OS0"] = "0",
    };
    private readonly Dictionary<int, YaesuChannel> _memories = new()
    {
        [1] = new(1, 7_100_000, '1', 0, false, false, '0', '0', "SKED 40"),
        [2] = new(2, 14_200_000, '2', 0, false, false, '0', '0', "DX 20"),
        [3] = new(3, 145_500_000, '4', 0, false, false, '0', '0', "SIMPLEX V"),
        [4] = new(4, 430_900_000, '4', 0, false, false, '2', '2', "RIPETITORE"),
        [100] = new(100, 7_000_000, '3', 0, false, false, '0', '0', ""),
    };
    private readonly string[] _keyer = { "CQ CQ CQ DE TEST K", "UR 599 599", "TU 73", "", "" };
    private long _a = 14_200_000, _b = 7_100_000;
    private bool _memoryMode;
    private int _channel = 1, _clarifier;
    private bool _rit, _xit;
    private long _cwUntil, _voiceUntil;

    /// <summary>Tutti i comandi ricevuti che non sono letture, per le prove.</summary>
    public List<string> Received { get; } = new();
    /// <summary>Trasmissione comandata con «TX1».</summary>
    public bool Transmitting { get; private set; }

    // Menu audio («EXnnn»): numerazione recente, salvo OlderNumbering. All'inizio MIC e PTT DAKY, come di fabbrica.
    private readonly Dictionary<string, string> _menu = new()
    {
        ["045"] = "0", ["047"] = "0", ["048"] = "0", ["070"] = "1", ["071"] = "0", ["072"] = "2", ["074"] = "0",
        ["076"] = "0", ["077"] = "1", ["106"] = "0", ["107"] = "050", ["108"] = "0", ["109"] = "0",
    };
    /// <summary>Per le prove: firmware con le voci SSB numerate 108, 110, 111 (106 è un filtro a due cifre).</summary>
    public bool OlderNumbering { get; set; }

    /// <summary>Per le prove: imposta le tre voci SSB (MIC SELECT, PTT SELECT, PORT SELECT), come dal menu della radio.</summary>
    public void SetSsbAudio(int mic, int ptt, int port)
    {
        lock (_replies)
        {
            if (OlderNumbering)
                (_menu["106"], _menu["108"], _menu["110"], _menu["111"]) = ("60", $"{mic}", $"{ptt}", $"{port}");
            else (_menu["106"], _menu["108"], _menu["109"]) = ($"{mic}", $"{ptt}", $"{port}");
        }
    }

    private volatile string _line = "";
    /// <summary>La linea della porta «Standard» che ora comanda la trasmissione ("" = nessuna).</summary>
    public bool KeyedByLine => _line.Length > 0;

    /// <summary>La linea fa trasmettere solo se è quella scelta nel menu per il modo SSB.</summary>
    public void SetLine(PttKind kind, bool on)
    {
        lock (_replies)
        {
            var selected = _menu[OlderNumbering ? "110" : "108"];
            var matches = selected == (kind == PttKind.Rts ? "1" : "2");
            _line = on && matches && !PoweredOff ? kind.ToString() : "";
        }
    }
    /// <summary>La radio trasmette una memoria CW o vocale (nella radio vera la ferma «PB00» o il break-in).</summary>
    public bool SendingMessage => Environment.TickCount64 < Math.Max(_cwUntil, _voiceUntil);
    public bool Silent { get; set; }
    /// <summary>Per le prove: la radio rifiuta l'accordatura («?»).</summary>
    public bool RefuseTune { get; set; }
    /// <summary>Durata finta dell'accordatura; la radio risulta in trasmissione.</summary>
    private const int TuneMs = 2000;
    private long _tuneUntil;
    public bool Tuning => Environment.TickCount64 < _tuneUntil;
    /// <summary>Per le prove: una radio che dopo «AC002» lascia l'accordatore spento.</summary>
    public bool DropsTuner { get; set; }
    /// <summary>Per le prove: quante letture sono arrivate.</summary>
    public int ReadCount { get; private set; }
    /// <summary>Per le prove: l'apparato dichiara di essere un altro modello.</summary>
    public string Identity { get; set; } = YaesuCat.Identity;
    /// <summary>Per le prove: una radio che rifiuta «MT» (memorie con il nome) e risponde solo a «MR».</summary>
    public bool NoMemoryNames { get; set; }
    /// <summary>Per le prove: i canali ai quali la radio non risponde affatto.</summary>
    public Func<int, bool>? SilentChannels { get; set; }
    /// <summary>Come la radio vera: nella risposta di un canale scrive «001» al posto del numero chiesto.</summary>
    public bool AnswersAsChannelOne { get; set; } = true;

    public string Value(string key)
    {
        lock (_replies) return _values[key];
    }

    public YaesuChannel? Memory(int channel)
    {
        lock (_replies) return _memories.GetValueOrDefault(channel);
    }

    public string CwMemory(int number)
    {
        lock (_replies) return _keyer[number - 1];
    }

    /// <summary>Spenta: non risponde, e si riaccende solo con la sequenza giusta.</summary>
    public bool PoweredOff { get; set; }
    /// <summary>Quanto impiega a rispondere dopo l'accensione.</summary>
    public int BootMs { get; set; } = 1500;
    private long _lastWriteWhileOff = -100_000, _readyAt;

    public void Open() { }

    public void Write(string text)
    {
        lock (_replies)
        {
            if (Silent) return;
            var now = Environment.TickCount64;
            if (PoweredOff)
            {
                // Come descritto per le Yaesu: un primo invio la sveglia; «PS1;» fra 1 e 2 secondi dopo,
                // senza altro in mezzo, la accende.
                var gap = now - _lastWriteWhileOff;
                _lastWriteWhileOff = now;
                lock (Received) Received.Add(text);
                if (text == "PS1;" && gap is >= 1000 and <= 2000)
                {
                    PoweredOff = false;
                    _readyAt = now + BootMs;
                }
                return;
            }
            if (now < _readyAt) return;
            foreach (var command in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (command == "PS0")
                {
                    lock (Received) Received.Add("PS0;");
                    PoweredOff = true;
                    Transmitting = false;
                    _cwUntil = _voiceUntil = 0;
                    _lastWriteWhileOff = now;
                    return;
                }
                if (command == "PS") Reply("PS1");
                else if (!Read(command)) Change(command);
                else ReadCount++;
            }
        }
    }

    private void Reply(string text) => _replies.Append(text).Append(';');

    private static string Nine(long hz) => hz.ToString("D9", CultureInfo.InvariantCulture);

    private bool Read(string command)
    {
        if (_values.TryGetValue(command, out var value))
        {
            Reply(command + value);
            return true;
        }
        switch (command)
        {
            case "ID": Reply("ID" + Identity); return true;
            case "FA": Reply("FA" + Nine(_a)); return true;
            case "FB": Reply("FB" + Nine(_b)); return true;
            case "TX": Reply("TX" + (Transmitting ? "1" : SendingMessage || KeyedByLine || Tuning ? "2" : "0")); return true;
            case "SM0": Reply("SM0" + (90 + _random.Next(30)).ToString("D3")); return true;
            case "IF":
            {
                var memory = _memoryMode ? _memories.GetValueOrDefault(_channel) : null;
                Reply(string.Create(CultureInfo.InvariantCulture,
                    $"IF{_channel:000}{Nine(memory?.FrequencyHz ?? _a)}{(_clarifier < 0 ? '-' : '+')}{Math.Abs(_clarifier):0000}{(_rit ? 1 : 0)}{(_xit ? 1 : 0)}{memory?.Mode.ToString() ?? _values["MD0"]}{(_memoryMode ? 1 : 0)}{_values["CT0"]}00{_values["OS0"]}"));
                return true;
            }
        }
        if (command.Length == 3 && command.StartsWith("RM", StringComparison.Ordinal))
        {
            var transmitting = Transmitting || SendingMessage || KeyedByLine || Tuning;
            Reply(command + (transmitting ? command[2] == '6' ? "030" : "140" : "000"));
            return true;
        }
        if (command.Length == 5 && command.StartsWith("EX", StringComparison.Ordinal))
        {
            Reply(_menu.TryGetValue(command[2..], out var item) ? command + item : "?");
            return true;
        }
        if (command.Length == 5 && (command.StartsWith("MT", StringComparison.Ordinal) || command.StartsWith("MR", StringComparison.Ordinal)) &&
            int.TryParse(command.AsSpan(2), out var channel))
        {
            if (SilentChannels?.Invoke(channel) == true) return true;
            // Un canale vuoto è rifiutato, come fa la radio. «MR» è lo stesso contenuto senza il nome.
            var named = command[1] == 'T';
            if (_memories.TryGetValue(channel, out var stored) && !(named && NoMemoryNames))
            {
                var answered = AnswersAsChannelOne ? stored with { Number = 1 } : stored;
                Reply(named ? answered.Command().TrimEnd(';') : "MR" + answered.Command().Substring(2, 25));
            }
            else Reply("?");
            return true;
        }
        if (command.Length == 3 && command.StartsWith("KM", StringComparison.Ordinal) && command[2] is >= '1' and <= '5')
        {
            Reply(command + _keyer[command[2] - '1']);
            return true;
        }
        return false;
    }

    /// <summary>Per le prove: una radio che non accetta le scritture nel menu.</summary>
    public bool LockedMenu { get; set; }

    /// <summary>Il valore di una voce del menu, per le prove.</summary>
    public string MenuItem(int item)
    {
        lock (_replies) return _menu[item.ToString("D3")];
    }

    private void Change(string command)
    {
        lock (Received) Received.Add(command + ";");
        if (command.Length == 6 && command.StartsWith("EX", StringComparison.Ordinal) && _menu.ContainsKey(command.Substring(2, 3)))
        {
            if (!LockedMenu) _menu[command.Substring(2, 3)] = command[5..];
            return;
        }
        switch (command)
        {
            case "TX1": Transmitting = true; return;
            case "TX0": Transmitting = false; return;
            case "SV": (_a, _b) = (_b, _a); return;
            case "AB": _b = _a; return;
            case "BA": _a = _b; return;
            case "VM": _memoryMode = !_memoryMode; return;
            case "FT2": _values["FT"] = "0"; return;
            case "FT3": _values["FT"] = "1"; return;
            case "RC": _clarifier = 0; return;
            case "RT0" or "RT1": _rit = command[2] == '1'; return;
            case "XT0" or "XT1": _xit = command[2] == '1'; return;
            // «Tuning Start / Tuning Stop»: un secondo invio mentre accorda ferma.
            case "AC002":
                if (RefuseTune) Reply("?");
                else if (Tuning) _tuneUntil = 0;
                else
                {
                    _tuneUntil = Environment.TickCount64 + TuneMs;
                    _values["AC"] = DropsTuner ? "000" : "001";
                }
                return;
            case "PB00": _voiceUntil = 0; return;
            case "QI" or "QR" or "QS" or "ZI" or "SC0" or "SC1" or "SC2" or "AI0": return;
        }
        if (command.Length == 6 && (command.StartsWith("RU", StringComparison.Ordinal) || command.StartsWith("RD", StringComparison.Ordinal)) &&
            int.TryParse(command.AsSpan(2), out var offset))
        {
            _clarifier = Math.Clamp(_clarifier + (command[1] == 'U' ? offset : -offset), -9999, 9999);
            return;
        }
        if (command.StartsWith("CH", StringComparison.Ordinal) && command.Length == 3)
        {
            var channels = _memories.Keys.Order().ToList();
            var index = channels.IndexOf(_channel);
            _channel = channels[(index + (command[2] == '0' ? 1 : channels.Count - 1)) % channels.Count];
            return;
        }
        if (command.StartsWith("MC", StringComparison.Ordinal) && command.Length == 5 && int.TryParse(command.AsSpan(2), out var chosen))
        {
            if (!_memories.ContainsKey(chosen)) Reply("?");
            else (_channel, _memoryMode) = (chosen, true);
            return;
        }
        if (command.StartsWith("MT", StringComparison.Ordinal) && !NoMemoryNames && YaesuChannel.Parse(command) is { } memory)
        {
            _memories[memory.Number] = memory;
            return;
        }
        if (command.StartsWith("KM", StringComparison.Ordinal) && command.Length >= 3 && command[2] is >= '1' and <= '5')
        {
            _keyer[command[2] - '1'] = command[3..];
            return;
        }
        if (command.StartsWith("KY", StringComparison.Ordinal))
        {
            // Senza break-in la radio fa solo sentire la nota.
            if (_values["BI"] == "1") _cwUntil = Environment.TickCount64 + MessageMs;
            return;
        }
        if (command.StartsWith("PB0", StringComparison.Ordinal))
        {
            _voiceUntil = Environment.TickCount64 + MessageMs;
            return;
        }
        if (command == "BI0") _cwUntil = 0;
        if (command.StartsWith("FA", StringComparison.Ordinal) && long.TryParse(command.AsSpan(2), out var a)) { _a = a; return; }
        if (command.StartsWith("FB", StringComparison.Ordinal) && long.TryParse(command.AsSpan(2), out var b)) { _b = b; return; }
        if (command.StartsWith("BS", StringComparison.Ordinal)) return;
        foreach (var key in _values.Keys.ToList())
            if (command.StartsWith(key, StringComparison.Ordinal) && command.Length > key.Length)
            {
                _values[key] = command[key.Length..];
                return;
            }
        Reply("?");
    }

    public string? Read(char terminator, int timeoutMs)
    {
        lock (_replies)
        {
            var text = _replies.ToString();
            var end = text.IndexOf(terminator);
            if (end < 0) return null;
            _replies.Remove(0, end + 1);
            return text[..end];
        }
    }

    public void Discard()
    {
        lock (_replies) _replies.Clear();
    }

    public void Dispose() { }
}

/// <summary>Un rotore finto che risponde come il controller RemoteQTH. La velocità è inventata.</summary>
public sealed class SimulatedRotator : ITextLink
{
    private readonly StringBuilder _replies = new();
    private double _azimuth = 45;
    private int _direction;
    private int? _target;
    private long _last = Environment.TickCount64;

    public double DegreesPerSecond { get; set; } = 6;
    public int Maximum { get; set; } = 405;
    /// <summary>Per le prove: il motore è bloccato.</summary>
    public bool Stuck { get; set; }
    public List<string> Received { get; } = new();
    public bool IsMoving
    {
        get
        {
            lock (_replies)
            {
                Advance();
                return _direction != 0;
            }
        }
    }

    public void Open() { }

    private void Advance()
    {
        var now = Environment.TickCount64;
        var step = (now - _last) / 1000.0 * DegreesPerSecond;
        _last = now;
        if (_direction == 0 || Stuck) return;
        _azimuth += _direction * step;
        if (_target is { } t && (_direction > 0 ? _azimuth >= t : _azimuth <= t))
        {
            _azimuth = t;
            _direction = 0;
            _target = null;
        }
        if (_azimuth <= 0 || _azimuth >= Maximum)
        {
            _azimuth = Math.Clamp(_azimuth, 0, Maximum);
            _direction = 0;
            _target = null;
        }
    }

    public void Write(string text)
    {
        lock (_replies)
        {
            Advance();
            foreach (var command in text.Split('\r', StringSplitOptions.RemoveEmptyEntries))
            {
                if (command != "C")
                    lock (Received) Received.Add(command);
                if (command == "C") _replies.Append("+0").Append(((int)Math.Round(_azimuth)).ToString("D3")).Append('\n');
                else if (command == "R") { _direction = 1; _target = null; }
                else if (command == "L") { _direction = -1; _target = null; }
                else if (command is "S" or "A") { _direction = 0; _target = null; }
                else if (command.StartsWith('M') && int.TryParse(command.AsSpan(1), out var degrees))
                {
                    _target = degrees;
                    _direction = degrees > _azimuth ? 1 : degrees < _azimuth ? -1 : 0;
                }
            }
        }
    }

    public string? Read(char terminator, int timeoutMs)
    {
        lock (_replies)
        {
            var text = _replies.ToString();
            var end = text.IndexOf(terminator);
            if (end < 0) return null;
            _replies.Remove(0, end + 1);
            return text[..end];
        }
    }

    public void Discard()
    {
        lock (_replies) _replies.Clear();
    }

    public void Dispose() { }
}
