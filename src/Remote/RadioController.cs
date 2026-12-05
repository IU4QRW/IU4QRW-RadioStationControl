using System.Collections.Concurrent;
using System.IO;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>Il dialogo con la FT-991A: legge lo stato a rotazione ed esegue i comandi, uno alla volta.</summary>
public sealed partial class RadioController : IDisposable
{
    private const int ReplyTimeoutMs = 400;
    /// <summary>I canali di memoria possono tardare più degli altri valori (meno dell'attesa della base, 2 s).</summary>
    private const int MemoryReplyTimeoutMs = 900;
    private const int SilenceLimitMs = 3000;

    private readonly ITextLink _link;
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly ConcurrentQueue<(string Command, bool ExpectsReply, Action<string?> Done)> _program = new();
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _worker;
    private volatile bool _closed;
    private int _pttWanted;
    private volatile int _pttSent;
    private long _retryReceiveAt;
    private bool _unconfirmedTold;
    private string? _wrongId;
    private long _lastReply = -SilenceLimitMs;
    private bool _identified;
    private int _fast, _slow;
    private StationState _state = new();
    // Accensione (1) o spegnimento (2) richiesti, e fino a quando si aspetta che la radio accesa risponda.
    private int _powerRequest;
    private long _powerOnDeadline;

    /// <summary>
    /// Fra i due «PS1;» dell'accensione: il primo sveglia la radio, il secondo deve arrivare dopo uno e prima di
    /// due secondi, senza altro in mezzo (sequenza usata da Hamlib per le Yaesu).
    /// </summary>
    public const int PowerOnGapMs = 1200;
    /// <summary>Entro quanto la radio accesa deve rispondere, altrimenti si avvisa.</summary>
    public const int PowerOnWaitMs = 15_000;

    /// <summary>Vero mentre si aspetta che la radio, appena accesa, risponda.</summary>
    public bool IsPoweringOn => Volatile.Read(ref _powerRequest) == 1 || Interlocked.Read(ref _powerOnDeadline) != 0;

    /// <summary>Accende o spegne la radio. Prima va fermato ciò che trasmette.</summary>
    public void SetPower(bool on)
    {
        SetPtt(false);
        Volatile.Write(ref _powerRequest, on ? 1 : 2);
        _wake.Set();
    }

    private void ApplyPower()
    {
        var request = Volatile.Read(ref _powerRequest);
        if (request == 0) return;
        if (request == 1)
        {
            if (_wrongId != null)
                Notice?.Invoke(L.T("Sulla porta risponde un altro apparato: accensione non inviata."));
            else if (Online)
                Notice?.Invoke(L.T("La radio è già accesa."));
            else if (!Write("PS1;"))
                Notice?.Invoke(L.T("Non riesco a scrivere sulla porta: accensione non inviata."));
            else
            {
                // Nient'altro finché non parte il secondo comando.
                Thread.Sleep(PowerOnGapMs);
                Write("PS1;");
                _identified = false;
                Interlocked.Exchange(ref _powerOnDeadline, Environment.TickCount64 + PowerOnWaitMs);
                Notice?.Invoke(L.T("Accensione inviata: aspetto che la radio risponda…"));
            }
        }
        else if (!_identified || !Online)
            Notice?.Invoke(L.T("La radio non risponde: forse è già spenta."));
        else
        {
            Write("TX0;");
            // Prima di spegnere il menu audio torna com'era.
            Thread.Sleep(100);
            RestoreAudio();
            Write("PS0;");
            // Spenta: non risponde più, e prima di altri comandi va riconosciuta di nuovo.
            _identified = false;
            _pttSent = 0;
            Interlocked.Exchange(ref _lastReply, Environment.TickCount64 - SilenceLimitMs);
            Update(s => s with { Transmitting = false, SMeter = 0, PowerMeter = 0, Swr = 0, Alc = 0, Comp = 0 });
            Notice?.Invoke(L.T("Spegnimento inviato alla radio."));
            Thread.Sleep(500);
        }
        Interlocked.CompareExchange(ref _powerRequest, 0, request);
    }

    private void CheckPowerOn()
    {
        var deadline = Interlocked.Read(ref _powerOnDeadline);
        if (deadline == 0) return;
        if (_identified && Online)
        {
            Interlocked.Exchange(ref _powerOnDeadline, 0);
            Notice?.Invoke(L.T("La radio è accesa e risponde."));
        }
        else if (Environment.TickCount64 > deadline)
        {
            Interlocked.Exchange(ref _powerOnDeadline, 0);
            Notice?.Invoke(L.T("La radio non si è accesa: controlla che sia alimentata e che la porta sia la «Enhanced»."));
        }
    }

    public RadioController(ITextLink link, IPttLine? pttLine = null)
    {
        _link = link;
        _pttLine = pttLine;
    }

    public event Action<string>? Notice;

    /// <summary>Vero quando risponde proprio una FT-991A: solo allora si può trasmettere.</summary>
    public bool CanTransmit => _identified && Online;
    public bool Online => Environment.TickCount64 - Interlocked.Read(ref _lastReply) < SilenceLimitMs;
    public bool PttWanted => Volatile.Read(ref _pttWanted) == 1;

    public StationState Read()
    {
        lock (_gate) return _state with { RadioOnline = Online, RemotePtt = PttWanted };
    }

    private void Update(Func<StationState, StationState> change)
    {
        lock (_gate) _state = change(_state);
    }

    /// <summary>Null se la porta si è aperta; altrimenti il problema (si riprova da soli).</summary>
    public string? Start()
    {
        string? problem = null;
        try { _link.Open(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            problem = SerialLine.Explain(ex);
        }
        _worker = new Thread(Run) { IsBackground = true, Name = "FT-991A" };
        _worker.Start();
        return problem;
    }

    /// <summary>
    /// Un comando di un programma, passato alla radio così com'è. <paramref name="done"/> riceve la risposta
    /// («?;» se la radio rifiuta), "" per i comandi senza risposta, null se la radio non risponde.
    /// </summary>
    public void Exchange(string command, bool expectsReply, Action<string?> done)
    {
        _program.Enqueue((command, expectsReply, done));
        _wake.Set();
    }

    private void RunProgramCommand(string command, bool expectsReply, Action<string?> done)
    {
        if (!_identified)
        {
            done(null);
            return;
        }
        if (!expectsReply)
        {
            var sent = Write(command);
            Thread.Sleep(15);
            RefreshAfter(command);
            done(sent ? "" : null);
            return;
        }
        var reply = Query(command.TrimEnd(';'), out var refused);
        done(reply != null ? reply + ";" : refused ? "?;" : null);
    }

    public void Send(string command)
    {
        _commands.Enqueue(command);
        _wake.Set();
    }

    public void SetPtt(bool transmit)
    {
        Interlocked.Exchange(ref _releaseAt, 0);
        Volatile.Write(ref _pttWanted, transmit ? 1 : 0);
        _wake.Set();
    }

    private long _releaseAt;
    /// <summary>Si è chiesta la ricezione, ma si aspetta che la voce in coda sia uscita.</summary>
    public bool ReleasePending => Interlocked.Read(ref _releaseAt) != 0;

    /// <summary>Torna in ricezione fra un momento (per non tagliare la fine della voce ancora in coda).</summary>
    public void ReleaseAfter(int milliseconds)
    {
        Interlocked.Exchange(ref _releaseAt, Environment.TickCount64 + Math.Max(1, milliseconds));
        _wake.Set();
    }

    private void CheckRelease()
    {
        var at = Interlocked.Read(ref _releaseAt);
        if (at != 0 && Environment.TickCount64 >= at) SetPtt(false);
    }

    private bool Write(string text)
    {
        try
        {
            _link.Write(text);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Chiede un valore e aspetta la risposta che inizia nello stesso modo.</summary>
    private string? Query(string request) => Query(request, out _);

    private string? Query(string request, out bool refused)
    {
        refused = false;
        var channel = request.Length == 5 && Starts(request, "MT", "MR");
        // Una risposta di memoria con un altro numero si passa comunque a chi legge, che la annota.
        string? other = null;
        try
        {
            _link.Discard();
            if (!Write(request + ";")) return null;
            var until = Environment.TickCount64 + (channel ? MemoryReplyTimeoutMs : ReplyTimeoutMs);
            while (Environment.TickCount64 < until && !_closed)
            {
                // L'attesa più lunga non deve ritardare un PTT.
                if (channel && PttWanted && _pttSent != 1) break;
                var reply = _link.Read(';', 100);
                if (reply == null)
                {
                    Thread.Sleep(5);
                    continue;
                }
                // «?» = comando rifiutato: la radio è comunque viva.
                if (reply is "?")
                {
                    Interlocked.Exchange(ref _lastReply, Environment.TickCount64);
                    refused = true;
                    return null;
                }
                if (!reply.StartsWith(request, StringComparison.Ordinal))
                {
                    if (channel && reply.StartsWith(request[..2], StringComparison.Ordinal)) other = reply;
                    continue;
                }
                Interlocked.Exchange(ref _lastReply, Environment.TickCount64);
                return reply;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        return other;
    }

    private int? Number(string request, int digits) =>
        Query(request) is { } reply && YaesuCat.TryValue(reply, request, digits, out var value) ? (int)value : null;

    private void ApplyPtt()
    {
        var wanted = Volatile.Read(ref _pttWanted);
        if (wanted == _pttSent) return;
        if (wanted == 0 && _pttSent == -1 && Environment.TickCount64 < _retryReceiveAt) return;
        if (wanted == 1)
        {
            _pttSent = 1;
            KeyTransmitter();
            Update(s => s with { Transmitting = true });
            return;
        }
        // Il ritorno in ricezione si controlla e, se serve, si ripete. Se si trasmetteva con la linea RTS o DTR,
        // prima la si abbassa, e la ricezione è confermata solo da «TX0».
        _pttLine?.Release();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Write("TX0;");
            Thread.Sleep(30);
            var reply = Query("TX");
            if (reply == "TX0" || (reply == "TX2" && !_keyedByLine))
            {
                _pttSent = 0;
                _keyedByLine = false;
                _unconfirmedTold = false;
                Update(s => s with { Transmitting = reply == "TX2" });
                return;
            }
            _pttLine?.Release();
        }
        // Si riprova ogni secondo finché la radio non conferma.
        _pttSent = -1;
        _retryReceiveAt = Environment.TickCount64 + 1000;
        if (_unconfirmedTold) return;
        _unconfirmedTold = true;
        Notice?.Invoke(L.T("ATTENZIONE: la radio non conferma il ritorno in ricezione. Controllala."));
    }

    private void Run()
    {
        // Se un'esecuzione precedente si fosse interrotta in trasmissione, si torna subito in ricezione.
        Write("TX0;");
        Write("AI0;");
        var nextPoll = 0L;
        while (!_closed)
        {
            CheckRelease();
            ApplyPtt();
            if (_commands.TryDequeue(out var command))
            {
                // A un apparato che non è una FT-991A non si manda nulla.
                if (!_identified) continue;
                if (command == YaesuCat.StartTune)
                {
                    Tune();
                    continue;
                }
                Write(command);
                Thread.Sleep(15);
                RefreshAfter(command);
                continue;
            }
            // Appena avviata l'accordatura la radio non viene interrogata: passano solo PTT e comandi propri.
            if (_tuneUntil != 0 && Environment.TickCount64 < _quietUntil)
            {
                _wake.WaitOne(10);
                continue;
            }
            if (_program.TryDequeue(out var request))
            {
                RunProgramCommand(request.Command, request.ExpectsReply, request.Done);
                continue;
            }
            // Dopo i comandi in coda (per esempio quelli che fermano CW e messaggi prima di spegnere).
            if (Volatile.Read(ref _powerRequest) != 0)
            {
                ApplyPower();
                continue;
            }
            // Mentre accorda si leggono solo trasmissione e strumenti (vedi RadioController.Tune.cs).
            if (_tuneUntil != 0)
            {
                TuneStep();
                continue;
            }
            if (Volatile.Read(ref _audioChange) != 0)
            {
                ApplyAudioChange();
                continue;
            }
            ApplyAutoAudio();
            if (Environment.TickCount64 < nextPoll)
            {
                _wake.WaitOne(10);
                continue;
            }
            nextPoll = Environment.TickCount64 + 40;
            Poll();
            CheckPowerOn();
        }
        // Chiusura: sempre in ricezione.
        _pttLine?.Release();
        Write("TX0;");
    }

    private static bool Starts(string command, params string[] prefixes) =>
        prefixes.Any(p => command.StartsWith(p, StringComparison.Ordinal));

    /// <summary>Dopo un comando si rilegge subito ciò che può aver cambiato.</summary>
    private void RefreshAfter(string command)
    {
        // VFO/memoria, scelta del canale, bande e scambi di VFO: cambia quasi tutto ciò che si vede.
        if (command is "VM;" or "QR;" or "SV;" or "AB;" or "BA;" || Starts(command, "MC", "CH", "BS"))
        {
            Thread.Sleep(150);
            ReadFrequencies();
            ReadMode();
            ReadInfo();
        }
        else if (Starts(command, "FA", "FB")) ReadFrequencies();
        else if (Starts(command, "MD"))
        {
            ReadMode();
            ReadSetting(YaesuCat.Setting("SH0"));
        }
        else if (Starts(command, "RT", "XT", "RC", "RU", "RD")) ReadInfo();
        else if (command == "ZI;")
        {
            Thread.Sleep(300);
            ReadFrequencies();
        }
        else if (YaesuCat.Settings.FirstOrDefault(s => Starts(command, s.Key)) is { } setting) ReadSetting(setting);
    }

    /// <summary>Le impostazioni cambiano di rado: a turno se ne leggono due, e subito quella appena cambiata.</summary>
    private void ReadSetting(YaesuSetting setting)
    {
        if (Query(setting.Key) is { } reply && setting.TryRead(reply, out var value)) Update(s => Apply(s, setting.Key, value));
    }

    private static StationState Apply(StationState state, string key, int value)
    {
        if (state.Values != null && state.Values.TryGetValue(key, out var old) && old == value) return state;
        // Lo stato mandato in rete non deve cambiare sotto: ogni volta un elenco nuovo.
        var values = state.Values == null ? new Dictionary<string, int>() : new Dictionary<string, int>(state.Values);
        values[key] = value;
        state = state with { Values = values };
        return key switch
        {
            "PC" => state with { Power = value },
            "AG0" => state with { AfGain = value },
            "RG0" => state with { RfGain = value },
            "SQ0" => state with { Squelch = value },
            "GT0" => state with { Agc = value },
            "PA0" => state with { Preamp = value },
            "RA0" => state with { Attenuator = value != 0 },
            "NB0" => state with { NoiseBlanker = value != 0 },
            "NR0" => state with { NoiseReduction = value != 0 },
            "NA0" => state with { Narrow = value != 0 },
            _ => state,
        };
    }

    /// <summary>«IF»: canale di memoria, VFO o memoria, frequenza e modo mostrati, clarifier.</summary>
    private void ReadInfo()
    {
        if (Query("IF") is { } reply && YaesuInfo.Parse(reply) is { } info)
            Update(s => s with
            {
                MemoryChannel = info.MemoryChannel, ShownFrequency = info.FrequencyHz, ShownMode = info.Mode,
                ClarifierHz = info.ClarifierHz, RxClarifier = info.RxClarifier, TxClarifier = info.TxClarifier,
                VfoMemory = info.VfoState,
            });
    }

    private void ReadFrequencies()
    {
        if (Query("FA") is { } a && YaesuCat.TryValue(a, "FA", 9, out var hzA)) Update(s => s with { FrequencyA = hzA });
        if (Query("FB") is { } b && YaesuCat.TryValue(b, "FB", 9, out var hzB)) Update(s => s with { FrequencyB = hzB });
    }

    private void ReadMode()
    {
        if (Query("MD0") is { Length: >= 4 } reply) Update(s => s with { Mode = reply[3] });
    }

    private void Poll()
    {
        if (!_identified || !Online)
        {
            var id = Query("ID");
            if (id == null)
            {
                _identified = false;
                Thread.Sleep(300);
                return;
            }
            _identified = id == "ID" + YaesuCat.Identity;
            if (!_identified)
            {
                if (_wrongId != id)
                    Notice?.Invoke(L.F($"Risponde un apparato con identificativo {id[2..]}, non una FT-991A: comandi disabilitati."));
                _wrongId = id;
                Thread.Sleep(500);
                return;
            }
            _wrongId = null;
            Write("AI0;");
            ForgetAudioMenus();
        }

        // Giro veloce: strumenti e stato di trasmissione; a turno, un valore lento.
        var tx = Query("TX");
        var transmitting = tx is "TX1" or "TX2";
        if (tx != null) Update(s => s with { Transmitting = transmitting });
        if (transmitting)
        {
            // RM5 potenza, RM6 ROS, RM4 ALC (0…255).
            if (Number("RM5", 3) is { } po) Update(s => s with { PowerMeter = po });
            if (Number("RM6", 3) is { } swr) Update(s => s with { Swr = swr });
            if (Number("RM4", 3) is { } alc) Update(s => s with { Alc = alc });
            // Il compressore ha uno strumento suo, solo con il processore acceso.
            if (Read().Values?.GetValueOrDefault("PR0") == 1 && Number("RM3", 3) is { } comp) Update(s => s with { Comp = comp });
        }
        else if (Number("SM0", 3) is { } signal) Update(s => s with { SMeter = signal, PowerMeter = 0, Swr = 0, Alc = 0, Comp = 0 });

        // I menu audio si leggono dopo il primo giro e poi di rado, solo in ricezione.
        if (!transmitting && !PttWanted && _fast >= 2) RefreshAudioMenusIfOld();

        if (++_fast % 2 == 0)
        {
            ReadFrequencies();
            ReadMode();
            if (_fast % 4 == 0) ReadInfo();
            return;
        }
        for (var i = 0; i < 2; i++) ReadSetting(YaesuCat.Settings[_slow++ % YaesuCat.Settings.Length]);
    }

    public void Dispose()
    {
        if (_closed) return;
        SetPtt(false);
        // La stazione si chiude: anche il menu audio torna com'era.
        SetRemoteSession(false);
        // Prima di chiudere partono i comandi in coda (per esempio quelli che fermano CW e messaggi vocali).
        var until = Environment.TickCount64 + 1000;
        while ((_pttSent == 1 || !_commands.IsEmpty) && Environment.TickCount64 < until) Thread.Sleep(20);
        var restoreUntil = Environment.TickCount64 + 2000;
        while (HasAudioToRestore && _identified && Online && Environment.TickCount64 < restoreUntil) Thread.Sleep(20);
        _closed = true;
        _wake.Set();
        _worker?.Join(1500);
        _pttLine?.Dispose();
        _link.Dispose();
    }
}
