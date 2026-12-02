using System.Windows.Threading;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.Knob;

/// <summary>
/// La manopola CrowPanel nella stazione base: comanda la radio della scheda aperta (se la scheda aperta non è
/// una radio resta l'ultima), ne mostra frequenza e strumenti e fa da pulsante PTT a pressioni alternate.
/// La trasmissione avviata dalla manopola torna in ricezione se la manopola non si fa più sentire, se il cavo si
/// stacca, se cambia la radio comandata, se la manopola si riavvia o si spegne. Restano valide le protezioni
/// delle radio (tempo massimo, STOP TX, antenna in movimento).
/// </summary>
public sealed partial class KnobViewModel : ObservableObject, IDisposable
{
    /// <summary>La manopola manda un battito ogni 0,4 s: oltre questo silenzio la trasmissione si ferma.</summary>
    public const int SilenceMs = 1500;
    /// <summary>Distanza minima fra un avvio della trasmissione e il successivo (rimbalzi, doppie pressioni).</summary>
    public const int RestartGuardMs = 700;
    /// <summary>All'inizio del collegamento le pressioni si ignorano.</summary>
    public const int SettleMs = 800;
    /// <summary>Dopo una pressione il tocco (il dito che ha premuto) non cambia il passo.</summary>
    public const int TapAfterPressMs = 1000;
    private const int ShowRepeatMs = 500;
    private const int UnknownAfterMs = 4000;
    private const int RetryMs = 2000;
    private const int NoteMs = 2500;

    private readonly Dispatcher _dispatcher;
    private readonly KnobSettings _settings;
    private readonly Func<IKnobRadio?> _selected;
    private readonly Func<IReadOnlyList<IKnobRadio>> _radios;
    private readonly DispatcherTimer _timer;

    private IKnobTransport? _link;
    private IKnobRadio? _radio, _keyed;
    private long _openedAt, _heardAt, _helloAskedAt, _shownAt, _retryAt, _keyStartedAt = -10_000, _noteAt, _lastPressAt = -10_000;
    private string _lastShow = "", _note = "", _deviceVersion = "", _status = L.T("Manopola non attiva."), _openPort = "";
    private int _lastDirection, _fastTurns;
    private long _lastTurnAt;
    private bool _started, _busy, _disposed, _heard;

    public KnobViewModel(KnobSettings settings, Dispatcher dispatcher, Func<IKnobRadio?> selected,
        Func<IReadOnlyList<IKnobRadio>> radios)
    {
        _settings = settings;
        _dispatcher = dispatcher;
        _selected = selected;
        _radios = radios;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => Tick(), dispatcher);
        _timer.Stop();
        Package = () => FirmwarePackage.For(Model);
        CreateFirmwareCommands();
        CreateRecordingCommands();
    }

    /// <summary>Girando in fretta ogni scatto vale più passi.</summary>
    public bool Acceleration
    {
        get => _settings.Acceleration;
        set
        {
            if (value == _settings.Acceleration) return;
            _settings.Acceleration = value;
            Raise();
        }
    }

    /// <summary>Le porte USB di Espressif presenti (sostituibile nelle prove).</summary>
    public Func<IReadOnlyList<string>> FindPorts { get; set; } = EspPorts.Present;
    /// <summary>Apre il collegamento (sostituibile nelle prove).</summary>
    public Func<string, IKnobTransport> OpenTransport { get; set; } = port => new SerialKnobTransport(port);
    /// <summary>Orologio in millisecondi (sostituibile nelle prove).</summary>
    public Func<long> Clock { get; set; } = () => Environment.TickCount64;

    public bool Enabled
    {
        get => _settings.Enabled;
        set
        {
            if (value == _settings.Enabled) return;
            _settings.Enabled = value;
            Raise();
            if (value) Start();
            else Stop(L.T("Manopola non attiva."));
        }
    }

    /// <summary>"" = la prima porta USB di Espressif trovata.</summary>
    public string Port
    {
        get => _settings.Port;
        set
        {
            value ??= "";
            if (value == _settings.Port) return;
            _settings.Port = value;
            Raise();
            if (_started && !_busy) Close(L.T("Cambio porta…"));
        }
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public bool IsConnected => _link != null && _heard && _deviceVersion.Length > 0;
    public string DeviceVersion => _deviceVersion;
    public string ConnectedPort => _openPort;
    public IKnobRadio? Radio => _radio;
    public string RadioText => _radio == null ? L.T("Nessuna radio configurata.") : L.T("Radio comandata: ") + _radio.Name;
    public bool KeyedByKnob => _keyed != null;

    /// <summary>Colore dell'indicatore nell'intestazione: spento, in attesa, collegata.</summary>
    public string Indicator => !Enabled ? "off" : IsConnected ? "on" : "wait";

    /// <summary>Attiva il collegamento, se la manopola è abilitata nelle impostazioni.</summary>
    public void Start()
    {
        if (_disposed || !_settings.Enabled) return;
        _started = true;
        _retryAt = 0;
        Status = L.T("Cerco la manopola…");
        _timer.Start();
        Raise(nameof(Indicator));
    }

    private void Stop(string status)
    {
        _started = false;
        _timer.Stop();
        Close(status);
        Status = status;
        Raise(nameof(Indicator));
    }

    /// <summary>Chiude il collegamento; se la manopola aveva avviato la trasmissione, torna in ricezione.</summary>
    private void Close(string reason)
    {
        Release(L.T("Manopola scollegata: ricezione."));
        FinishRecording(complete: false);
        var link = _link;
        _link = null;
        _heard = false;
        _deviceVersion = "";
        _openPort = "";
        _lastShow = "";
        if (link != null)
        {
            link.Line -= OnLine;
            link.Failed -= OnFailed;
            link.Dispose();
        }
        _retryAt = Clock() + RetryMs;
        Status = reason;
        RaiseLink();
    }

    private void RaiseLink()
    {
        Raise(nameof(IsConnected));
        Raise(nameof(DeviceVersion));
        Raise(nameof(ConnectedPort));
        Raise(nameof(Indicator));
        RaiseFirmware();
    }

    private void TryOpen()
    {
        if (Clock() < _retryAt) return;
        _retryAt = Clock() + RetryMs;
        var ports = FindPorts();
        var port = Port.Length > 0 ? ports.FirstOrDefault(p => string.Equals(p, Port, StringComparison.OrdinalIgnoreCase))
            : ports.FirstOrDefault();
        if (port == null)
        {
            Status = Port.Length > 0 ? L.F($"La porta {Port} della manopola non c'è: collega il cavo USB.")
                : L.T("Manopola non trovata: collega il cavo USB.");
            return;
        }
        IKnobTransport link;
        try
        {
            link = OpenTransport(port);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Status = L.F($"Non riesco ad aprire {port}: forse la sta usando un altro programma.");
            return;
        }
        _link = link;
        _openPort = port;
        _openedAt = _heardAt = Clock();
        _helloAskedAt = 0;
        _heard = false;
        _deviceVersion = "";
        _lastShow = "";
        link.Line += OnLine;
        link.Failed += OnFailed;
        link.Start();
        Status = L.F($"Porta {port} aperta: aspetto la manopola…");
        RaiseLink();
    }

    private void OnLine(string line)
    {
        var received = KnobProtocol.Parse(line);
        if (received == null) return;
        var from = _link;
        _dispatcher.BeginInvoke(() =>
        {
            if (from != null && ReferenceEquals(from, _link)) Handle(received);
        });
    }

    private void OnFailed()
    {
        var from = _link;
        _dispatcher.BeginInvoke(() =>
        {
            if (from != null && ReferenceEquals(from, _link)) Close(L.T("Manopola scollegata: collega il cavo USB."));
        });
    }

    /// <summary>Un messaggio della manopola, sul thread dell'interfaccia.</summary>
    public void Handle(KnobEvent received)
    {
        if (_link == null) return;
        var now = Clock();
        _heardAt = now;
        Retarget();
        if (received.Kind == KnobEventKind.Hello)
        {
            // Una manopola che si presenta di nuovo si è riavviata: la sua trasmissione si ferma.
            if (_heard && now - _helloAskedAt > 1000) Release(L.T("La manopola si è riavviata: ricezione."));
            _heard = true;
            if (_deviceVersion != received.Version)
            {
                _deviceVersion = received.Version;
                _openedAt = now;
                Status = L.F($"Collegata su {_openPort} (firmware {_deviceVersion}).");
                RaiseLink();
            }
            _lastShow = "";
            // La lingua scelta nel programma vale anche per i testi che disegna la manopola.
            if (Version.TryParse(_deviceVersion, out var hello) && hello >= KnobProtocol.LanguageFirmware)
                _link.Send(KnobProtocol.Language(L.Language));
            return;
        }
        _heard = true;
        if (received.Kind == KnobEventKind.Board)
        {
            // La manopola dice che modello è: il firmware da proporre è quello giusto.
            if (KnobModels.Find(received.Text) is { } board) Model = board;
            return;
        }
        if (received.Kind == KnobEventKind.Record)
        {
            RecordLine(received.Text);
            return;
        }
        if (_deviceVersion.Length == 0)
        {
            // Si sente la manopola ma non si sa la versione: la si chiede.
            AskHello();
            return;
        }
        // Appena collegata può consegnare messaggi vecchi rimasti in coda: rotazioni e tocchi si ignorano
        // (la pressione che ferma una trasmissione vale sempre).
        var settling = now - _openedAt < SettleMs;
        switch (received.Kind)
        {
            case KnobEventKind.Press: Press(now); break;
            case KnobEventKind.Turn when !settling: Turn(received, now); break;
            case KnobEventKind.Tap when !settling: Tap(received.Steps); break;
        }
    }

    private void Press(long now)
    {
        _lastPressAt = now;
        if (_radio == null) return;
        // Se la radio sta trasmettendo, per qualunque motivo, la pressione la riporta in ricezione.
        if (_radio.IsTransmitting)
        {
            _radio.SetTransmit(false);
            _keyed = null;
            Raise(nameof(KeyedByKnob));
        }
        else
        {
            if (now - _openedAt < SettleMs || now - _keyStartedAt < RestartGuardMs) return;
            _keyStartedAt = now;
            _radio.SetTransmit(true);
            if (_radio.IsTransmitting)
            {
                _keyed = _radio;
                Raise(nameof(KeyedByKnob));
            }
            else Note(L.T("TX non possibile"));
        }
        SendShow(force: true);
    }

    private void Turn(KnobEvent turn, long now)
    {
        if (_radio == null || !_radio.IsOnline)
        {
            Note(L.T("Radio non collegata"));
            return;
        }
        if (_radio.IsTransmitting)
        {
            // In trasmissione la frequenza non si cambia dalla manopola.
            Note(L.T("In TX non si sintonizza"));
            return;
        }
        var direction = Math.Sign(turn.Steps);
        // L'accelerazione vale solo continuando a girare in fretta nello stesso verso, da almeno due messaggi.
        var continuing = direction == _lastDirection && now - _lastTurnAt < 300;
        _fastTurns = turn.MillisPerStep < KnobProtocol.FastMillis ? continuing ? _fastTurns + 1 : 1 : 0;
        _lastDirection = direction;
        _lastTurnAt = now;
        var factor = Acceleration && _fastTurns >= 2 ? KnobProtocol.Acceleration(turn.MillisPerStep) : 1;
        _radio.KnobTune(turn.Steps * factor);
        RecordTurn(turn, factor, _radio.KnobState().FrequencyHz);
        SendShow(force: false);
    }

    private void Tap(int direction)
    {
        // Premendo, il dito tocca lo schermo: in trasmissione e subito dopo una pressione il passo non cambia.
        if (_radio == null || _radio.IsTransmitting || Clock() - _lastPressAt < TapAfterPressMs) return;
        _radio.KnobChangeStep(direction);
        SendShow(force: true);
    }

    private void Note(string text)
    {
        _note = text;
        _noteAt = Clock();
        SendShow(force: false);
    }

    /// <summary>Sceglie la radio da comandare. Se cambia mentre trasmette per la manopola, torna in ricezione.</summary>
    public void Retarget()
    {
        var radios = _radios();
        var wanted = _selected() ?? (_radio != null && radios.Contains(_radio) ? _radio : radios.FirstOrDefault());
        if (ReferenceEquals(wanted, _radio)) return;
        Release(L.T("Cambiata la radio della manopola: ricezione."));
        _radio = wanted;
        _lastShow = "";
        Raise(nameof(Radio));
        Raise(nameof(RadioText));
    }

    /// <summary>Se la trasmissione è stata avviata dalla manopola ed è ancora in corso, torna in ricezione.</summary>
    private void Release(string reason)
    {
        var keyed = _keyed;
        if (keyed == null) return;
        _keyed = null;
        if (keyed.IsTransmitting)
        {
            keyed.SetTransmit(false);
            keyed.Status = reason;
        }
        Raise(nameof(KeyedByKnob));
    }

    private void AskHello()
    {
        var now = Clock();
        if (_link == null || (_helloAskedAt != 0 && now - _helloAskedAt < 1000)) return;
        _helloAskedAt = now;
        _link.Send(KnobProtocol.HelloRequest);
    }

    /// <summary>Un giro del controllo periodico (ogni 0,1 s).</summary>
    public void Tick()
    {
        if (!_started || _busy) return;
        Retarget();
        // Fermata da altro (STOP TX, tempo massimo, un altro comando): la manopola non la considera più sua.
        if (_keyed is { IsTransmitting: false })
        {
            _keyed = null;
            Raise(nameof(KeyedByKnob));
        }
        if (_link == null)
        {
            TryOpen();
            return;
        }
        var now = Clock();
        CheckRecording(now);
        if (_keyed != null && now - _heardAt > SilenceMs) Release(L.T("La manopola non risponde: ricezione."));
        if (_deviceVersion.Length == 0)
        {
            AskHello();
            if (now - _openedAt > UnknownAfterMs)
                Status = L.F($"Su {_openPort} c'è un dispositivo che non risponde come la manopola: se ha ancora il ") +
                         L.T("firmware di fabbrica, premi «Installa il firmware».");
            return;
        }
        if (now - _heardAt > 5000)
        {
            Close(L.T("La manopola non risponde più: ricollego…"));
            return;
        }
        SendShow(force: false);
    }

    private void SendShow(bool force)
    {
        if (_link == null || _deviceVersion.Length == 0) return;
        var now = Clock();
        var note = now - _noteAt < NoteMs ? _note : IsRecording ? L.T("REGISTRO: gira") : "";
        var state = _radio?.KnobState() ??
                    new KnobRadioState(false, false, L.T("Nessuna radio"), 0, "", "", 0, "", 0, "", 0, "", false);
        var line = KnobProtocol.Show(state, note);
        if (!force && line == _lastShow && now - _shownAt < ShowRepeatMs) return;
        _lastShow = line;
        _shownAt = now;
        _link.Send(line);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop(L.T("Manopola chiusa."));
        _disposed = true;
    }
}
