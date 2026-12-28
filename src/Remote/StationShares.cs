using System.IO;
using System.Net.Sockets;
using DualRigControl.Civ;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>Il collegamento di una stazione base a un apparato condiviso.</summary>
public sealed class ShareSession
{
    public required TcpClient Client { get; init; }
    public required FrameSender Sender { get; init; }
    public required string BaseId { get; init; }
    public required string Address { get; init; }
    public string User { get; init; } = RemoteProtocol.DefaultUser;
    public bool FullAccess { get; init; } = true;
    public long LastHeard = Environment.TickCount64;
    /// <summary>L'ultimo avviso per questo collegamento (ognuno riceve i suoi).</summary>
    internal (string Text, int Number) Notice = ("", 0);
    internal StationRole? ToldRole;
    /// <summary>I comandi CI-V diversi rifiutati a questo collegamento (per le prove e per capire un rifiuto).</summary>
    internal readonly HashSet<string> Refused = new();
    // Radio Icom: l'indirizzo CI-V con cui la stazione presenta alla radio i comandi di questo collegamento.
    internal byte CivAlias;
    internal byte CivAddress = CivFrame.DefaultController;
    internal CivSegmenter? Segmenter;
    internal Antenna.UltrabeamProtocol.Decoder? AntennaDecoder;
}

/// <summary>
/// Un apparato condiviso dalla stazione remota, con le sue protezioni. Più collegamenti possono ascoltarlo;
/// uno solo alla volta lo comanda. La stazione chiama Join, Leave, Receive e Tick uno alla volta (tenendo il
/// blocco sull'apparato).
/// </summary>
public abstract class StationShare : IDisposable
{
    private int _noticeNumber;
    private (string Text, int Number) _notice = ("", 0);
    // Elenco immutabile: chi manda l'audio lo legge senza blocchi.
    private volatile ShareSession[] _sessions = Array.Empty<ShareSession>();
    private volatile ShareSession? _controller;

    protected StationShare(string id, DeviceKind kind, string name)
    {
        Id = id;
        Kind = kind;
        Name = name;
    }

    public string Id { get; }
    public DeviceKind Kind { get; }
    public string Name { get; }
    public virtual int CivAddress => 0;
    public SharedDeviceInfo Info => new(Id, Kind, Name, CivAddress);

    /// <summary>Tutti i collegamenti, nell'ordine in cui sono arrivati.</summary>
    public IReadOnlyList<ShareSession> Sessions => _sessions;
    /// <summary>Chi può comandare l'apparato ora: l'operatore, o chi in sola ricezione può sintonizzare. Null se nessuno.</summary>
    public ShareSession? InCommand => _controller;
    /// <summary>Il collegamento che comanda, altrimenti il primo; null se nessuno è collegato.</summary>
    public ShareSession? Session => _controller ?? _sessions.FirstOrDefault();

    /// <summary>Le radio si possono sintonizzare in sola ricezione; rotore e antenna no.</summary>
    protected virtual bool ReceiveOnlyCanTune => true;

    public StationRole RoleOf(ShareSession? session) => session == null || !ReferenceEquals(session, _controller)
        ? StationRole.Listener : session.FullAccess ? StationRole.Operator : StationRole.Tuner;

    public event Action<string>? Log;
    /// <summary>Audio da mandare alla radio (PCM 16 kHz), solo mentre trasmette per comando della base.</summary>
    public event Action<byte[]>? TransmitAudio;

    /// <summary>Un avviso a tutti i collegamenti (e nel registro della stazione).</summary>
    protected void Tell(string message)
    {
        _notice = (message, Interlocked.Increment(ref _noticeNumber));
        foreach (var session in _sessions) session.Notice = _notice;
        Log?.Invoke($"{Name}: {message}");
    }

    /// <summary>Un avviso a un solo collegamento.</summary>
    protected void TellOne(ShareSession session, string message) =>
        session.Notice = (message, Interlocked.Increment(ref _noticeNumber));

    /// <summary>Un collegamento nuovo.</summary>
    public virtual void Join(ShareSession session)
    {
        session.Notice = _notice;
        _sessions = _sessions.Append(session).ToArray();
        Elect();
    }

    /// <summary>Un collegamento se n'è andato: se comandava, si ferma ciò che aveva avviato.</summary>
    public void Leave(ShareSession session)
    {
        if (!_sessions.Contains(session)) return;
        LetGo(session);
        _sessions = _sessions.Where(s => !ReferenceEquals(s, session)).ToArray();
        Elect();
    }

    /// <summary>La base sta per chiudere: se comandava, si ferma subito ciò che aveva avviato.</summary>
    protected void LetGo(ShareSession session)
    {
        if (!ReferenceEquals(session, _controller)) return;
        Detach();
        _controller = null;
    }

    /// <summary>
    /// Sceglie chi comanda: chi lo ha già tiene il comando; un operatore ha la precedenza su chi sintonizza.
    /// </summary>
    private void Elect()
    {
        var current = _controller != null && _sessions.Contains(_controller) ? _controller : null;
        var next = current is { FullAccess: true } ? current
            : _sessions.FirstOrDefault(s => s.FullAccess) ?? current ?? (ReceiveOnlyCanTune ? _sessions.FirstOrDefault() : null);
        if (!ReferenceEquals(next, _controller))
        {
            // Chi sintonizzava lascia il posto all'operatore: ciò che aveva avviato si ferma.
            if (current != null) Detach();
            _controller = next;
            if (next is { FullAccess: true }) Attach();
        }
        foreach (var session in _sessions) AnnounceRole(session);
    }

    private void AnnounceRole(ShareSession session)
    {
        var role = RoleOf(session);
        if (session.ToldRole == role) return;
        var before = session.ToldRole;
        session.ToldRole = role;
        // Un operatore da solo non ha bisogno di avvisi: è il caso di sempre.
        if (role == StationRole.Operator)
        {
            if (before != null) TellOne(session, L.F($"Ora hai il comando di «{Name}»."));
        }
        else if (role == StationRole.Tuner)
            TellOne(session, L.F($"«{Name}», sola ricezione: puoi sintonizzare finché non si collega un operatore."));
        else if (_controller is { } other && other.FullAccess)
            TellOne(session, L.F($"«{Name}», solo ascolto: ha il comando {other.User}."));
        else TellOne(session, L.F($"«{Name}», solo ascolto."));
    }

    /// <summary>Il motivo di un rifiuto a chi non comanda.</summary>
    protected string RefusalFor(ShareSession session) => !session.FullAccess
        ? L.T("Il tuo accesso è di sola ricezione: comando rifiutato dalla stazione.")
        : _controller is { } other ? L.F($"Ha il comando {other.User}: comando rifiutato dalla stazione.")
        : L.T("Non hai il comando di questo apparato: comando rifiutato dalla stazione.");

    protected void PlayTransmit(byte[] pcm) => TransmitAudio?.Invoke(pcm);
    /// <summary>Qualcuno (la scheda audio della radio) riceve l'audio da trasmettere.</summary>
    protected bool HasTransmitOutput => TransmitAudio != null;
    /// <summary>Il nome dell'uscita di Windows su cui va quell'audio ("" se non si sa).</summary>
    public string TransmitOutputName { get; set; } = "";
    /// <summary>Quanta voce è ancora in coda verso la radio, in millisecondi (null se non si sa).</summary>
    public Func<int>? TransmitBacklogMs { get; set; }
    /// <summary>Un operatore ha preso il comando di questo apparato.</summary>
    protected virtual void Attach() { }

    /// <summary>A tutti i collegamenti.</summary>
    protected void SendToAll(FrameType type, ReadOnlySpan<byte> body)
    {
        foreach (var session in _sessions) session.Sender.Send(type, body);
    }

    /// <summary>Audio ricevuto dalla radio (PCM 16 kHz): lo ascoltano tutti i collegati.</summary>
    public void SendAudio(byte[] pcm)
    {
        var sessions = _sessions;
        if (sessions.Length == 0) return;
        var data = MuLaw.Compress(pcm);
        foreach (var session in sessions) session.Sender.Send(FrameType.Audio, data);
    }

    public StationState State => Describe(new StationState
    {
        Notice = _notice.Text, NoticeNumber = _notice.Number, AppVersion = Common.AppInfo.Version,
    });

    /// <summary>Lo stato per un collegamento: con il suo ruolo e il suo ultimo avviso.</summary>
    public StationState StateFor(ShareSession session, StationState shared) => shared with
    {
        Notice = session.Notice.Text, NoticeNumber = session.Notice.Number,
        Role = RoleOf(session) switch { StationRole.Operator => "operator", StationRole.Tuner => "tune", _ => "listen" },
    };

    protected virtual StationState Describe(StationState state) => state;

    /// <summary>Apre l'apparato. Null se va bene; altrimenti il problema (poi si riprova da soli).</summary>
    public abstract string? Start();

    /// <summary>Un messaggio di un collegamento: STOP e commiato valgono qui, il resto secondo il ruolo.</summary>
    public void Receive(ShareSession from, FrameType type, byte[] body)
    {
        if (type == FrameType.Command && RemoteProtocol.FromJson<StationCommand>(body) is { } command)
        {
            if (command.Name == "release")
            {
                LetGo(from);
                return;
            }
            if (command.Name == "stop-all")
            {
                // STOP vale per chiunque abbia l'accesso completo, anche se il comando ce l'ha un altro.
                if (from.FullAccess) EmergencyStop();
                else TellOne(from, RefusalFor(from));
                return;
            }
        }
        Handle(from, RoleOf(from), type, body);
    }

    protected abstract void Handle(ShareSession from, StationRole role, FrameType type, byte[] body);
    /// <param name="silenceMs">Da quanto chi comanda non si fa sentire (enorme se non c'è nessuno).</param>
    public abstract void Tick(long silenceMs);
    /// <summary>Chi comandava se n'è andato: si ferma ciò che aveva avviato.</summary>
    protected abstract void Detach();
    /// <summary>STOP premuto sulla stazione.</summary>
    public abstract void EmergencyStop();
    /// <summary>Una riga per la finestra della stazione.</summary>
    public abstract string StatusText { get; }
    public virtual bool IsTransmitting => false;
    public abstract void Dispose();
}

// ---------- FT-991A ----------

/// <summary>Una FT-991A: la stazione legge lo stato e filtra i comandi.</summary>
public sealed class YaesuShare : StationShare
{
    /// <summary>Per quanto tempo una memoria CW o vocale avviata dalla base si considera ancora in corso.</summary>
    public const int KeyerWindowMs = 60_000;

    private enum Keyer { None, Cw, Voice }

    private readonly RadioController _radio;
    private readonly bool _allowTransmit;
    private readonly bool _allowVox;
    private readonly int _timeoutSeconds;
    private long _pttStarted;
    // Ciò che la base ha avviato e che trasmette senza PTT: si ferma se la base tace o se ne va.
    private Keyer _keyer;
    private long _keyerStarted, _transmittingSince;
    private bool _vox, _breakIn;

    /// <param name="allowVox">Solo per la radio collegata al PC dell'operatore: da remoto il VOX non si accende.</param>
    /// <summary>Dopo il rilascio del PTT si aspetta al massimo questo tempo per la voce ancora in coda.</summary>
    public const int MaxUnkeyDelayMs = 1500;

    /// <param name="pttLine">La porta «Standard» della radio, per il PTT con RTS o DTR se la radio è impostata così.</param>
    /// <param name="autoUsbAudio">Mentre la base è collegata l'audio USB si imposta da solo, e poi torna com'era.</param>
    public YaesuShare(string id, string name, ITextLink link, bool allowTransmit = true, int transmitTimeoutSeconds = 180,
        bool allowVox = false, IPttLine? pttLine = null, bool autoUsbAudio = false)
        : base(id, DeviceKind.Ft991a, name)
    {
        _radio = new RadioController(link, pttLine) { AutoUsbAudio = autoUsbAudio && allowTransmit };
        _radio.Notice += Tell;
        _allowTransmit = allowTransmit;
        _allowVox = allowVox;
        _timeoutSeconds = transmitTimeoutSeconds;
    }

    public override string? Start() => _radio.Start();

    protected override StationState Describe(StationState state)
    {
        var path = _radio.TransmitPath;
        return _radio.Read() with
        {
            Notice = state.Notice, NoticeNumber = state.NoticeNumber, AppVersion = state.AppVersion,
            PowerControl = true, PoweringOn = _radio.IsPoweringOn,
            ReportsTransmitAudio = true, HasAudioToRadio = HasTransmitOutput, AudioToRadioPeak = AudioToRadioPeak,
            AudioToRadioDevice = TransmitOutputName,
            ReportsAudioMenu = true, RadioAudioMenu = path.Menu, PttMethod = path.Ptt, AudioWarning = path.Warning,
            AudioMenuControl = _allowTransmit, AudioGroup = path.Group, CanUseUsbAudio = path.CanUseUsb, CanUseRadioMic = path.CanUseMic,
            AutoUsbAudio = _radio.AutoUsbAudio,
        };
    }

    // Il picco dell'audio mandato alla radio, per capire dove si perde la modulazione.
    private const int AudioPeakWindowMs = 500;
    private readonly object _audioGate = new();
    private int _audioPeak, _previousPeak;
    private long _audioWindowAt, _audioAt = -10_000;

    private void MeasureTransmitAudio(byte[] pcm)
    {
        var peak = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)(short)(pcm[i] | pcm[i + 1] << 8)));
        var percent = Math.Min(100, peak * 100 / 32767);
        lock (_audioGate)
        {
            var now = Environment.TickCount64;
            if (now - _audioWindowAt >= AudioPeakWindowMs)
            {
                _previousPeak = now - _audioWindowAt < 2 * AudioPeakWindowMs ? _audioPeak : 0;
                _audioPeak = 0;
                _audioWindowAt = now;
            }
            _audioPeak = Math.Max(_audioPeak, percent);
            _audioAt = now;
        }
    }

    public int AudioToRadioPeak
    {
        get
        {
            lock (_audioGate)
                return Environment.TickCount64 - _audioAt > AudioPeakWindowMs ? 0 : Math.Max(_audioPeak, _previousPeak);
        }
    }

    public override bool IsTransmitting => _radio.Read().Transmitting;

    public override string StatusText
    {
        get
        {
            var state = _radio.Read();
            var path = _radio.TransmitPath;
            return _radio.IsPoweringOn && !state.RadioOnline ? L.T("Accensione in corso…")
                : !state.RadioOnline ? L.T("La radio non risponde: se è spenta, accendila dalla stazione base (pulsante «Accendi»). " +
                                       "Altrimenti controlla porta e velocità CAT.")
                : $"{state.FrequencyA / 1e6:0.000000} MHz  {YaesuCat.ModeName(state.Mode)}{(state.Transmitting ? L.T("  ● IN TRASMISSIONE") : "")}" +
                  (path.Menu.Length > 0 ? L.F($"\nMenu radio {path.Menu}") : "") +
                  (path.Ptt.Length > 0 ? $"\nPTT: {path.Ptt}" : "") +
                  (path.Warning.Length > 0 ? L.F($"\nATTENZIONE: {path.Warning}") : "") +
                  (path.CanUseUsb && _radio.AutoUsbAudio && Session == null
                      ? L.T("\nL'audio USB si imposta da solo quando la base si collega.") : "") +
                  (!_radio.PttWanted ? "" : !HasTransmitOutput ? L.T("\nSENZA audio verso la radio: scegli l'uscita USB e riavvia la stazione.")
                      : L.F($"\nAudio dalla base verso la radio: {AudioToRadioPeak}%"));
        }
    }

    private bool StartTransmit()
    {
        if (!_allowTransmit)
        {
            Tell(L.T("La trasmissione da remoto è disattivata nella stazione."));
            return false;
        }
        if (_radio.CanTransmit) return true;
        Tell(L.T("La FT-991A non risponde: trasmissione non avviata."));
        return false;
    }

    protected override void Handle(ShareSession from, StationRole role, FrameType type, byte[] body)
    {
        switch (type)
        {
            case FrameType.Audio:
                // In aria va solo la voce di chi ha il comando.
                if (role == StationRole.Operator && _radio.PttWanted)
                {
                    var voice = MuLaw.Expand(body);
                    MeasureTransmitAudio(voice);
                    PlayTransmit(voice);
                }
                break;
            case FrameType.Command when RemoteProtocol.FromJson<StationCommand>(body) is { } command:
                if (role == StationRole.Operator) Execute(command);
                else if (role == StationRole.Tuner && command is { Name: "cat", Text: { } tuning } &&
                         StationAccessRules.IsFt991Tuning(tuning) && YaesuCat.IsAllowed(tuning)) _radio.Send(tuning);
                else TellOne(from, RefusalFor(from));
                break;
            case FrameType.CatRequest when RemoteProtocol.FromJson<CatMessageFrame>(body) is { Text: { } text } request:
                ProgramCat(from, role, request.Id, text);
                break;
        }
    }

    private void Execute(StationCommand command)
    {
        switch (command.Name)
        {
            case "cat":
                if (command.Text != null && YaesuCat.IsAllowed(command.Text)) _radio.Send(command.Text);
                else Tell(L.T("Comando radio non consentito da remoto."));
                break;
            case "ptt":
                if (command.Value == 0) Unkey();
                else if (_radio.ReleasePending && StartTransmit()) _radio.SetPtt(true);
                else if (!_radio.PttWanted && StartTransmit())
                {
                    _pttStarted = Environment.TickCount64;
                    _radio.SetPtt(true);
                }
                break;
            case "tune":
                if (StartTransmit()) _radio.Send(YaesuCat.StartTune);
                break;
            case "vox":
                if (command.Value == 0)
                {
                    _radio.Send("VX0;");
                    _vox = false;
                }
                else if (!_allowVox) Tell(L.T("Il VOX non si accende da remoto."));
                else if (StartTransmit())
                {
                    _radio.Send("VX1;");
                    _vox = true;
                }
                break;
            case "break-in":
                if (command.Value == 0)
                {
                    _radio.Send("BI0;");
                    _breakIn = false;
                }
                else if (StartTransmit())
                {
                    _radio.Send("BI1;");
                    _breakIn = true;
                }
                break;
            case "cw-play" when command.Value is >= 1 and <= YaesuCat.KeyerMemories:
                Play(Keyer.Cw, YaesuCat.PlayCw(command.Value));
                break;
            case "voice-play" when command.Value is >= 1 and <= YaesuCat.KeyerMemories:
                Play(Keyer.Voice, YaesuCat.PlayVoice(command.Value));
                break;
            case "keyer-stop":
                StopKeyer();
                break;
            case "km-write":
                if (command.Text != null && YaesuCat.IsCwMemoryWrite(command.Text)) _radio.Send(command.Text);
                else Tell(L.T("Testo CW non valido."));
                break;
            case "mem-write":
                if (command.Text == null || !YaesuChannel.IsWriteCommand(command.Text)) Tell(L.T("Memoria non valida: non scritta."));
                else if (_radio.PttWanted || _radio.Read().Transmitting) Tell(L.T("Memorie non scritte mentre la radio trasmette."));
                else _radio.Send(command.Text);
                break;
            case "audio-usb":
                // Solo le voci «MIC SELECT» e «PORT SELECT» del modo in uso, su richiesta confermata dall'operatore.
                if (!_allowTransmit) Tell(L.T("La trasmissione da remoto è disattivata nella stazione: menu non cambiato."));
                else if (HasStarted) Tell(L.T("Prima torna in ricezione: menu non cambiato."));
                else _radio.SetUsbAudio(command.Value != 0);
                break;
            case "audio-mic":
                // Alla chiusura della base: SSB, AM e FM tornano al microfono della radio (nient'altro, e mai in trasmissione).
                if (HasStarted) Tell(L.T("Prima torna in ricezione: menu non cambiato."));
                else _radio.RestoreMicrophones();
                break;
            case "power":
                // Prima di spegnere (o accendere) si ferma tutto ciò che la base ha avviato.
                StopTransmitting();
                _radio.SetPower(command.Value != 0);
                break;
        }
    }

    /// <summary>
    /// Il PTT rilasciato dall'operatore: se la sua voce è ancora in coda verso la radio, si torna in ricezione
    /// quando è uscita (STOP TX, tempo massimo e collegamento caduto tornano in ricezione subito).
    /// </summary>
    private void Unkey()
    {
        var backlog = _radio.PttWanted && AudioReceivedRecently ? Math.Min(TransmitBacklogMs?.Invoke() ?? 0, MaxUnkeyDelayMs) : 0;
        if (backlog > 0) _radio.ReleaseAfter(backlog);
        else _radio.SetPtt(false);
    }

    private bool AudioReceivedRecently
    {
        get
        {
            lock (_audioGate) return Environment.TickCount64 - _audioAt < 1000;
        }
    }

    protected override void Attach() => _radio.SetRemoteSession(true);

    private void Play(Keyer kind, string command)
    {
        if (!StartTransmit()) return;
        _radio.Send(command);
        _keyer = kind;
        _keyerStarted = Environment.TickCount64;
    }

    /// <summary>
    /// Ferma memorie CW e vocali: «PB00» ferma il messaggio vocale, spegnere il break-in ferma il CW,
    /// poi si chiede la ricezione.
    /// </summary>
    private void StopKeyer()
    {
        _radio.Send(YaesuCat.StopVoice);
        if (_keyer == Keyer.Cw || YaesuCat.IsCw(_radio.Read().Mode))
        {
            _radio.Send("BI0;");
            _breakIn = false;
        }
        _radio.Send("TX0;");
        _keyer = Keyer.None;
    }

    private bool HasStarted => _radio.PttWanted || _keyer != Keyer.None || _vox || _breakIn;

    /// <summary>Ferma tutto ciò che la base ha avviato e che può trasmettere.</summary>
    private void StopTransmitting()
    {
        _radio.SetPtt(false);
        if (_keyer != Keyer.None) StopKeyer();
        if (_vox) _radio.Send("VX0;");
        if (_breakIn) _radio.Send("BI0;");
        _vox = _breakIn = false;
    }

    /// <summary>Il comando di un programma: la stazione ricontrolla che sia consentito (il PTT non passa di qui).</summary>
    private void ProgramCat(ShareSession session, StationRole role, int id, string command)
    {
        void Reply(string? text) => session.Sender.Send(FrameType.CatReply, RemoteProtocol.Json(new CatMessageFrame(id, text)));
        var kind = YaesuCat.Classify(command);
        // Leggere possono tutti; modificare chi ha il comando (in sola ricezione, solo la sintonia).
        var allowed = kind == ProgramCommand.Read || kind == ProgramCommand.Write &&
            (role == StationRole.Operator || role == StationRole.Tuner && StationAccessRules.IsFt991Tuning(command));
        if (allowed) _radio.Exchange(command, kind == ProgramCommand.Read, Reply);
        else Reply("?;");
    }

    public override void Tick(long silenceMs)
    {
        var now = Environment.TickCount64;
        if (!_radio.Read().Transmitting) _transmittingSince = 0;
        else if (_transmittingSince == 0) _transmittingSince = now;
        if (_keyer != Keyer.None && now - _keyerStarted > KeyerWindowMs) _keyer = Keyer.None;
        if (!HasStarted) return;
        var limit = _timeoutSeconds * 1000L;
        if (silenceMs > StationHost.PttSilenceLimitMs)
        {
            StopTransmitting();
            Tell(L.T("Trasmissione fermata: dalla stazione base non arrivava più nulla."));
        }
        else if (limit > 0 && (_radio.PttWanted && now - _pttStarted > limit ||
                               (_keyer != Keyer.None || _vox) && _transmittingSince != 0 && now - _transmittingSince > limit))
        {
            StopTransmitting();
            Tell(L.F($"Trasmissione fermata dopo {_timeoutSeconds} secondi (tempo massimo)."));
        }
    }

    protected override void Detach()
    {
        if (HasStarted)
        {
            StopTransmitting();
            Tell(L.T("Trasmissione fermata: collegamento con la stazione base interrotto."));
        }
        _radio.SetRemoteSession(false);
    }

    public override void EmergencyStop() => StopTransmitting();

    public override void Dispose()
    {
        if (HasStarted) StopTransmitting();
        _radio.Dispose();
    }
}

// ---------- Rotore ----------

/// <summary>Un rotore GS-232: si ferma se la base lascia il pulsante, tace o se ne va.</summary>
public sealed class RotorShare : StationShare
{
    private long _lastHold;

    public RotorShare(string id, string name, ITextLink link) : base(id, DeviceKind.Rotator, name)
    {
        Controller = new RotatorController(link);
        Controller.Notice += Tell;
    }

    public RotatorController Controller { get; }

    public override string? Start() => Controller.Start();

    protected override StationState Describe(StationState state) => state with
    {
        RotatorEnabled = true,
        RotatorOnline = Controller.Online,
        Azimuth = Controller.Azimuth,
        RotatorMoving = Controller.Motion != RotatorMotion.None || Controller.DeviceMoving,
        RotatorTarget = Controller.Target,
    };

    public override string StatusText => !Controller.Online ? L.T("Il rotore non risponde (porta, velocità, acceso?)")
        : $"{Controller.Azimuth}°{(Controller.Motion != RotatorMotion.None ? L.T("  in movimento") : "")}";

    protected override bool ReceiveOnlyCanTune => false;

    protected override void Handle(ShareSession from, StationRole role, FrameType type, byte[] body)
    {
        if (type != FrameType.Command || RemoteProtocol.FromJson<StationCommand>(body) is not { } command) return;
        if (role != StationRole.Operator)
        {
            if (command.Name == "rot-hold") return;
            if (command.Name != "rot-stop" || !from.FullAccess)
            {
                TellOne(from, RefusalFor(from));
                return;
            }
        }
        switch (command.Name)
        {
            case "rot-goto":
                if (!Controller.GoTo(command.Value)) Tell(L.T("Il rotore non risponde: comando non inviato."));
                break;
            case "rot-cw":
            case "rot-ccw":
                _lastHold = Environment.TickCount64;
                if (!Controller.Rotate(command.Name == "rot-cw")) Tell(L.T("Il rotore non risponde: comando non inviato."));
                break;
            case "rot-hold":
                _lastHold = Environment.TickCount64;
                break;
            case "rot-stop":
                Controller.Stop();
                break;
        }
    }

    public override void Tick(long silenceMs)
    {
        var motion = Controller.Motion;
        if (motion is RotatorMotion.Clockwise or RotatorMotion.CounterClockwise &&
            Environment.TickCount64 - _lastHold > StationHost.HoldLimitMs)
            Controller.Stop();
        else if (motion == RotatorMotion.GoTo && silenceMs > StationHost.GoToSilenceLimitMs)
        {
            Controller.Stop();
            Tell(L.T("Rotore fermato: dalla stazione base non arrivava più nulla."));
        }
    }

    protected override void Detach()
    {
        if (Controller.Motion == RotatorMotion.None) return;
        Controller.Stop();
        Tell(L.T("Rotore fermato: collegamento con la stazione base interrotto."));
    }

    public override void EmergencyStop() => Controller.Stop();

    public override void Dispose() => Controller.Dispose();
}

// ---------- Porte seriali inoltrate (Icom e antenna) ----------

/// <summary>Una porta seriale inoltrata alla stazione base. Se la porta cade, si riapre da sola.</summary>
public abstract class SerialShare : StationShare
{
    private const int ReopenEveryMs = 3000;
    private readonly Func<ICivTransport> _factory;
    private readonly object _portGate = new();
    private ICivTransport? _port;
    private long _lastAttempt;
    private volatile bool _disposed;
    private long _lastData = -10_000;

    protected SerialShare(string id, DeviceKind kind, string name, Func<ICivTransport> factory) : base(id, kind, name) =>
        _factory = factory;

    public bool IsOpen => _port != null;
    /// <summary>L'apparato ha mandato qualcosa da poco.</summary>
    protected bool HeardRecently => Environment.TickCount64 - Interlocked.Read(ref _lastData) < 5000;

    public override string? Start() => Open();

    private string? Open()
    {
        _lastAttempt = Environment.TickCount64;
        ICivTransport? port = null;
        try
        {
            port = _factory();
            port.DataReceived += OnData;
            var opened = port;
            port.Failed += message => Lost(opened, message);
            port.Open();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            port?.Dispose();
            return SerialLine.Explain(ex);
        }
        lock (_portGate)
        {
            if (_disposed) port.Dispose();
            else _port = port;
        }
        OnOpened();
        return null;
    }

    private void OnData(byte[] data)
    {
        Interlocked.Exchange(ref _lastData, Environment.TickCount64);
        FromDevice(data);
    }

    protected virtual void OnOpened() { }
    protected abstract void FromDevice(byte[] data);

    private void Lost(ICivTransport port, string message)
    {
        lock (_portGate)
        {
            if (!ReferenceEquals(_port, port)) return;
            _port = null;
        }
        Tell(message);
        // La chiusura non va fatta dal thread di lettura della porta stessa.
        _ = Task.Run(port.Dispose);
    }

    protected bool ToDevice(byte[] data)
    {
        var port = _port;
        if (port == null) return false;
        try
        {
            port.Write(data);
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Lost(port, L.T("Porta seriale interrotta: ") + ex.Message);
            return false;
        }
    }

    public override void Tick(long silenceMs)
    {
        if (_port == null && !_disposed && Environment.TickCount64 - _lastAttempt > ReopenEveryMs && Open() == null)
            Tell(L.T("Porta seriale riaperta."));
    }

    public override void Dispose()
    {
        ICivTransport? port;
        lock (_portGate)
        {
            _disposed = true;
            port = _port;
            _port = null;
        }
        port?.Dispose();
    }
}

/// <summary>La centralina Ultrabeam: i byte passano così come sono.</summary>
public sealed class AntennaShare : SerialShare
{
    public AntennaShare(string id, string name, Func<ICivTransport> factory) : base(id, DeviceKind.Ultrabeam, name, factory) { }

    protected override void FromDevice(byte[] data) => SendToAll(FrameType.Serial, data);

    protected override bool ReceiveOnlyCanTune => false;

    protected override void Handle(ShareSession from, StationRole role, FrameType type, byte[] body)
    {
        if (type != FrameType.Serial) return;
        if (role == StationRole.Operator)
        {
            ToDevice(body);
            return;
        }
        // Chi non comanda può solo chiedere lo stato: ogni altro messaggio muoverebbe l'antenna.
        var refused = false;
        (from.AntennaDecoder ??= new Antenna.UltrabeamProtocol.Decoder()).Feed(body, payload =>
        {
            if (payload.Length == 2 && payload[1] == Antenna.UltrabeamProtocol.CommandStatus)
                ToDevice(Antenna.UltrabeamProtocol.Frame(payload));
            else refused = true;
        });
        if (refused) TellOne(from, RefusalFor(from));
    }

    public override string StatusText => !IsOpen ? L.T("Porta non aperta: si riprova") : HeardRecently ? L.T("La centralina risponde") : L.T("Porta aperta");
    protected override void Detach() { }
    /// <summary>La centralina non ha un comando di arresto.</summary>
    public override void EmergencyStop() { }
}

/// <summary>Ricompone i messaggi CI-V mantenendo il numero di FE iniziali (l'accensione ne manda tanti).</summary>
public sealed class CivSegmenter
{
    private const int Limit = 2048;
    private readonly List<byte> _body = new();
    private int _preambles;

    /// <summary>Ogni messaggio completo, con i suoi byte; i byte fuori da un messaggio si perdono.</summary>
    public void Feed(ReadOnlySpan<byte> data, Action<CivFrame, byte[]> onFrame)
    {
        foreach (var b in data)
        {
            if (b == CivFrame.Preamble)
            {
                if (_body.Count > 0)
                {
                    _body.Clear();
                    _preambles = 0;
                }
                if (_preambles < 400) _preambles++;
                continue;
            }
            if (b == CivFrame.Collision || _preambles < 2)
            {
                _body.Clear();
                _preambles = 0;
                continue;
            }
            if (b != CivFrame.End)
            {
                _body.Add(b);
                if (_body.Count <= Limit) continue;
                _body.Clear();
                _preambles = 0;
                continue;
            }
            if (_body.Count >= 3)
            {
                var frame = new CivFrame(_body[0], _body[1], _body.GetRange(2, _body.Count - 2).ToArray());
                var raw = new byte[_preambles + _body.Count + 1];
                raw.AsSpan(0, _preambles).Fill(CivFrame.Preamble);
                _body.CopyTo(raw, _preambles);
                raw[^1] = CivFrame.End;
                onFrame(frame, raw);
            }
            _body.Clear();
            _preambles = 0;
        }
    }
}

/// <summary>
/// Una radio Icom collegata via USB alla stazione: il dialogo CI-V passa alla base, ma la trasmissione è
/// sorvegliata qui. Se la base tace o se ne va, la stazione riporta la radio in ricezione e lo controlla.
/// </summary>
public sealed class IcomShare : SerialShare
{
    /// <summary>L'indirizzo con cui la stazione manda i suoi comandi: le risposte non vanno alla base.</summary>
    public const byte GuardAddress = 0xE1;
    /// <summary>Per quanto tempo un messaggio CW o vocale può ancora essere in aria.</summary>
    private const int KeyerWindowMs = 60_000;

    /// <summary>Gli indirizzi (D0…D7) con cui la stazione presenta alla radio i vari collegamenti.</summary>
    private const byte FirstAlias = 0xD0;
    private const int AliasCount = 8;

    private readonly bool _allowTransmit;
    private readonly int _timeoutSeconds;
    private readonly CivSegmenter _fromRadio = new();
    private readonly object _txGate = new();
    private readonly byte _configuredAddress;
    private byte _radioAddress;
    private bool _keyed;
    private long _keyedAt;
    private long _keyerAt = -KeyerWindowMs;
    private bool _releasing;
    private int _releaseAttempts;
    private long _releaseSentAt;

    public IcomShare(string id, DeviceKind kind, string name, byte civAddress, Func<ICivTransport> factory,
        bool allowTransmit = true, int transmitTimeoutSeconds = 180) : base(id, kind, name, factory)
    {
        _configuredAddress = _radioAddress = civAddress;
        _allowTransmit = allowTransmit;
        _timeoutSeconds = transmitTimeoutSeconds;
    }

    public override int CivAddress => _configuredAddress;
    public override bool IsTransmitting => _keyed;

    public override string StatusText => !IsOpen ? L.T("Porta non aperta: si riprova")
        : _releasing ? L.T("Ritorno in ricezione da confermare")
        : _keyed ? L.T("● IN TRASMISSIONE")
        : HeardRecently ? L.T("La radio risponde") : L.T("Porta aperta");

    protected override StationState Describe(StationState state) =>
        state with { RadioOnline = IsOpen && HeardRecently, Transmitting = _keyed, RemotePtt = _keyed };

    // Se un'esecuzione precedente si fosse interrotta in trasmissione, si torna subito in ricezione.
    protected override void OnOpened() => Guard(0x1C, 0x00, 0x00);

    private void Guard(params byte[] body) => ToDevice(CivFrame.Build(_radioAddress, GuardAddress, body));

    protected override void FromDevice(byte[] data)
    {
        lock (_fromRadio)
            _fromRadio.Feed(data, (frame, raw) =>
            {
                // I messaggi della guardia (e la loro eco) restano nella stazione.
                if (frame.From == GuardAddress) return;
                if (frame.To == GuardAddress)
                {
                    if (frame.Body is [0x1C, 0x00, 0x00]) ReleaseConfirmed();
                    return;
                }
                Route(frame, raw);
            });
    }

    /// <summary>
    /// Ogni risposta (ed eco) torna al collegamento che aveva chiesto, con il suo indirizzo; i dati dello scope e
    /// i messaggi spontanei della radio vanno a tutti.
    /// </summary>
    private void Route(CivFrame frame, byte[] raw)
    {
        static bool IsAlias(byte address) => address >= FirstAlias && address < FirstAlias + AliasCount;
        var fromAt = raw.Length - 2 - frame.Body.Length;
        if (IsAlias(frame.From))
        {
            if (Sessions.FirstOrDefault(s => s.CivAlias == frame.From) is not { } sender) return;
            var copy = (byte[])raw.Clone();
            copy[fromAt] = sender.CivAddress;
            sender.Sender.Send(FrameType.Serial, copy);
        }
        else if (IsAlias(frame.To))
        {
            var scope = frame.Body is [0x27, 0x00, ..];
            foreach (var session in Sessions)
            {
                if (!scope && session.CivAlias != frame.To) continue;
                var copy = (byte[])raw.Clone();
                copy[fromAt - 1] = session.CivAddress;
                session.Sender.Send(FrameType.Serial, copy);
            }
        }
        else SendToAll(FrameType.Serial, raw);
    }

    public override void Join(ShareSession session)
    {
        session.CivAlias = (byte)Enumerable.Range(FirstAlias, AliasCount).First(a => Sessions.All(s => s.CivAlias != a));
        session.Segmenter = new CivSegmenter();
        base.Join(session);
    }

    protected override void Handle(ShareSession from, StationRole role, FrameType type, byte[] body)
    {
        switch (type)
        {
            case FrameType.Audio:
                if (role == StationRole.Operator && _keyed) PlayTransmit(MuLaw.Expand(body));
                break;
            case FrameType.Serial:
                from.Segmenter?.Feed(body, (frame, raw) => FromBase(from, role, frame, raw));
                break;
        }
    }

    private bool KeyerRecent => Environment.TickCount64 - _keyerAt < KeyerWindowMs;

    private void Reply(ShareSession to, CivFrame frame, byte result) =>
        to.Sender.Send(FrameType.Serial, CivFrame.Build(frame.From, frame.To, new[] { result }));

    private void Refuse(ShareSession from, CivFrame frame, string reason)
    {
        lock (from.Refused)
            if (from.Refused.Count < 64) from.Refused.Add(Convert.ToHexString(frame.Body));
        Reply(from, frame, CivFrame.Ng);
        TellOne(from, reason);
    }

    private void FromBase(ShareSession from, StationRole role, CivFrame frame, byte[] raw)
    {
        if (frame.From == GuardAddress || frame.To == GuardAddress) return;
        from.CivAddress = frame.From;
        var body = frame.Body;
        if (role != StationRole.Operator && !StationAccessRules.IsCivRead(body) &&
            !(role == StationRole.Tuner && StationAccessRules.IsCivTuning(body)))
        {
            // Lo scope lo accende chi comanda: agli altri si risponde «va bene» senza toccare la radio.
            if (StationAccessRules.IsScopeSwitch(body)) Reply(from, frame, CivFrame.Ok);
            else Refuse(from, frame, RefusalFor(from));
            return;
        }
        // La radio vede l'indirizzo del collegamento, così le risposte tornano a chi ha chiesto.
        var presented = (byte[])raw.Clone();
        presented[raw.Length - 2 - body.Length] = from.CivAlias;
        if (role != StationRole.Operator)
        {
            ToDevice(presented);
            return;
        }
        var ptt = body is [0x1C, 0x00, _];
        var keys = body is [0x1C, 0x00, not 0x00];
        var keyer = body is [0x17, not 0xFF, ..] or [0x28, 0x00, not 0x00];
        var tune = body is [0x1C, 0x01, 0x02];
        // Il VOX farebbe trasmettere senza che la stazione possa saperlo.
        if (body is [0x16, 0x46, not 0x00])
        {
            Refuse(from, frame, L.T("Il VOX non si può accendere da remoto."));
            return;
        }
        if ((keys || keyer || tune) && !_allowTransmit)
        {
            Refuse(from, frame, L.T("La trasmissione da remoto è disattivata nella stazione."));
            return;
        }
        lock (_txGate)
        {
            if (ptt || keyer || tune) _radioAddress = frame.To;
            if (keys)
            {
                if (!_keyed) _keyedAt = Environment.TickCount64;
                _keyed = true;
                _releasing = false;
            }
            else if (ptt) _keyed = false;
            if (keyer) _keyerAt = Environment.TickCount64;
            if (body is [0x17, 0xFF] or [0x28, 0x00, 0x00]) _keyerAt = Environment.TickCount64 - KeyerWindowMs;
        }
        ToDevice(presented);
    }

    /// <summary>Riporta in ricezione, ferma CW e voce, e continua finché la radio non conferma.</summary>
    private void Release(string? reason)
    {
        lock (_txGate)
        {
            var wasKeyed = _keyed;
            _keyed = false;
            if (KeyerRecent)
            {
                Guard(0x17, 0xFF);
                Guard(0x28, 0x00, 0x00);
                _keyerAt = Environment.TickCount64 - KeyerWindowMs;
            }
            _releasing = true;
            _releaseAttempts = 0;
            SendRelease();
            // La base deve sapere che la radio non trasmette più.
            if (wasKeyed)
                foreach (var session in Sessions)
                    session.Sender.Send(FrameType.Serial, CivFrame.Build(session.CivAddress, _radioAddress, new byte[] { 0x1C, 0x00, 0x00 }));
        }
        if (reason != null) Tell(reason);
    }

    private void SendRelease()
    {
        _releaseSentAt = Environment.TickCount64;
        _releaseAttempts++;
        Guard(0x1C, 0x00, 0x00);
        Guard(0x1C, 0x00);
    }

    private void ReleaseConfirmed()
    {
        lock (_txGate) _releasing = false;
    }

    public override void Tick(long silenceMs)
    {
        base.Tick(silenceMs);
        if (_keyed && silenceMs > StationHost.PttSilenceLimitMs)
            Release(L.T("Trasmissione fermata: dalla stazione base non arrivava più nulla."));
        else if (_keyed && _timeoutSeconds > 0 && Environment.TickCount64 - _keyedAt > _timeoutSeconds * 1000L)
            Release(L.F($"Trasmissione fermata dopo {_timeoutSeconds} secondi (tempo massimo)."));
        if (!_releasing) return;
        var wait = _releaseAttempts < 4 ? 300 : 1000;
        if (Environment.TickCount64 - _releaseSentAt < wait) return;
        if (_releaseAttempts == 4) Tell(L.T("ATTENZIONE: la radio non conferma il ritorno in ricezione. Controllala."));
        lock (_txGate) SendRelease();
    }

    protected override void Detach()
    {
        if (_keyed) Release(L.T("Trasmissione fermata: collegamento con la stazione base interrotto."));
        else if (KeyerRecent) Release(null);
    }

    public override void EmergencyStop()
    {
        _keyerAt = Environment.TickCount64;
        Release(null);
    }

    public override void Dispose()
    {
        // Chiudendo la stazione la radio torna in ricezione.
        if (_keyed || KeyerRecent) Release(null);
        else Guard(0x1C, 0x00, 0x00);
        Thread.Sleep(60);
        base.Dispose();
    }
}
