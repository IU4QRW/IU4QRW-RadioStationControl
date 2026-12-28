using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>Ciò che la stazione sa dell'audio di trasmissione della radio.</summary>
/// <param name="Menu">Le voci del menu per il modo in uso ("" se non lette).</param>
/// <param name="Ptt">Come si va (o si è andati l'ultima volta) in trasmissione ("" se non si sa).</param>
/// <param name="Warning">Un problema da segnalare, o "".</param>
/// <param name="Group">Il gruppo di modi del menu: SSB, AM, DATA, FM ("" se non si sa).</param>
/// <param name="CanUseUsb">Il menu si può impostare per l'audio dalla USB.</param>
/// <param name="CanUseMic">Il menu si può rimettere sul microfono della radio.</param>
public sealed record TransmitPath(string Menu, string Ptt, string Warning, string Group = "", bool CanUseUsb = false,
    bool CanUseMic = false);

/// <summary>
/// I menu audio della radio e la scelta del PTT: se per il modo in uso la radio è impostata per l'audio dalla
/// USB con il PTT su RTS o DTR, si trasmette con quella linea sulla porta «Standard»; altrimenti con il comando
/// CAT. I menu cambiano solo quando l'operatore lo chiede e conferma: «MIC SELECT» e «PORT SELECT» del modo in
/// uso, nient'altro.
/// </summary>
public sealed partial class RadioController
{
    private int _audioChange;   // 1 = audio dalla USB, 2 = microfono della radio

    /// <summary>
    /// La base chiude: i menu SSB, AM e FM tornano al microfono della radio («MIC SELECT» = MIC), qualunque valore avessero.
    /// Vale anche dopo il ripristino di fine collegamento, così vince il microfono. I modi DATA non si toccano.
    /// </summary>
    public void RestoreMicrophones()
    {
        _micAtEnd = true;
        _autoSuspended = true;
        Volatile.Write(ref _audioChange, 3);
        _wake.Set();
    }

    private volatile bool _micAtEnd;

    /// <summary>Scrive MIC nelle voci «MIC SELECT» di SSB, AM e FM (a radio in ricezione), da una lettura appena fatta.</summary>
    private void ForceMicrophones()
    {
        if (Query("TX") is not "TX0") return;
        if (_olderNumbering is not { } older) return;
        var done = new List<string>();
        foreach (var mode in new[] { '2', '5', '4' })
        {
            if (YaesuAudioGroup.For(mode, older) is not { } group) continue;
            bool known;
            int mic;
            lock (_menuGate) known = _menu.TryGetValue(group.MicItem, out mic);
            if (!known) continue;
            if (mic != 0)
            {
                WriteMenu(group.MicItem, 0);
                done.Add(group.Name);
            }
            // Non c'è più nulla da rimettere com'era in automatico per questo gruppo.
            if (_saved.Remove(group.Name)) _savedCount = _saved.Count;
        }
        if (done.Count == 0) return;
        // Il menu mostrato alla base riparte da una lettura nuova.
        ForgetAudioMenus();
        ReadAudioMenus();
        Notice?.Invoke(L.F($"Microfono della radio rimesso nel menu ({string.Join(", ", done)})."));
    }

    /// <summary>Imposta il menu audio del modo in uso per l'audio dalla USB, o lo rimette sul microfono.</summary>
    public void SetUsbAudio(bool usb)
    {
        // Chi sceglie a mano il microfono non vuole che torni l'USB da sola fino al prossimo collegamento.
        _autoSuspended = !usb;
        Volatile.Write(ref _audioChange, usb ? 1 : 2);
        _wake.Set();
    }

    // ---------- Audio automatico mentre la base è collegata (niente da impostare a mano) ----------

    /// <summary>Cosa c'era nel menu prima del cambio automatico, per rimetterlo alla fine del collegamento.</summary>
    private sealed record SavedAudio(YaesuAudioGroup Group, int Mic, int Port);

    private readonly Dictionary<string, SavedAudio> _saved = new();
    private readonly HashSet<string> _refused = new();
    private volatile bool _autoSession, _autoSuspended;
    private long _autoCheckedAt;
    private volatile int _savedCount;

    /// <summary>Si usa l'audio automatico (solo la stazione remota, se abilitato).</summary>
    public bool AutoUsbAudio { get; set; }
    /// <summary>Ci sono voci cambiate da rimettere com'erano.</summary>
    public bool HasAudioToRestore => _savedCount > 0;

    /// <summary>La stazione base si è collegata (true) o se n'è andata (false).</summary>
    public void SetRemoteSession(bool active)
    {
        _autoSession = active;
        _autoSuspended = false;
        if (active) _micAtEnd = false;
        _autoCheckedAt = 0;
        lock (_menuGate) _refused.Clear();
        _wake.Set();
    }

    /// <summary>
    /// Con la radio in ricezione: durante il collegamento imposta l'audio USB per il modo in uso (anche dopo un
    /// cambio di modo), e finito il collegamento rimette com'era tutto ciò che aveva cambiato.
    /// </summary>
    private void ApplyAutoAudio()
    {
        if (!_identified || !Online || PttWanted || _pttSent != 0) return;
        if (!_autoSession)
        {
            if (HasAudioToRestore) RestoreAudio();
            if (_micAtEnd)
            {
                // La base ha chiesto il microfono della radio: dopo il ripristino di prima vince lui.
                _micAtEnd = false;
                ForgetAudioMenus();
                ReadAudioMenus();
                ForceMicrophones();
            }
            return;
        }
        if (!AutoUsbAudio || _autoSuspended || Environment.TickCount64 - _autoCheckedAt < 400) return;
        _autoCheckedAt = Environment.TickCount64;
        if (Current() is not var (group, mic, _, port) || (mic == 1 && port == group.UsbValue)) return;
        lock (_menuGate)
            if (_refused.Contains(group.Name)) return;
        if (Query("TX") is not "TX0") return;
        // Si parte sempre da una lettura appena fatta.
        ForgetAudioMenus();
        ReadAudioMenus();
        if (Current() is not var (now, nowMic, _, nowPort) || now.Name != group.Name || (nowMic == 1 && nowPort == now.UsbValue))
            return;
        if (!_saved.ContainsKey(now.Name))
        {
            _saved[now.Name] = new SavedAudio(now, nowMic, nowPort);
            _savedCount = _saved.Count;
        }
        if (nowMic != 1) WriteMenu(now.MicItem, 1);
        if (nowPort != now.UsbValue) WriteMenu(now.PortItem, now.UsbValue);
        ForgetAudioMenus();
        ReadAudioMenus();
        if (Current() is var (after, afterMic, _, afterPort) && afterMic == 1 && afterPort == after.UsbValue)
            Notice?.Invoke(L.F($"Audio USB impostato per {after.Name}: tornerà com'era quando la base si scollega."));
        else
        {
            lock (_menuGate) _refused.Add(now.Name);
            Notice?.Invoke(L.F($"La radio non ha accettato l'audio USB per {now.Name}: impostalo dal menu della radio."));
        }
    }

    /// <summary>Rimette ingresso e porta com'erano prima del cambio automatico.</summary>
    private void RestoreAudio()
    {
        if (!HasAudioToRestore) return;
        if (Query("TX") is not "TX0") return;
        foreach (var saved in _saved.Values)
        {
            WriteMenu(saved.Group.MicItem, saved.Mic);
            WriteMenu(saved.Group.PortItem, saved.Port);
        }
        var names = string.Join(", ", _saved.Keys);
        ForgetAudioMenus();
        ReadAudioMenus();
        var restored = true;
        lock (_menuGate)
            foreach (var saved in _saved.Values)
                restored &= _menu.TryGetValue(saved.Group.MicItem, out var mic) && mic == saved.Mic;
        if (restored)
        {
            _saved.Clear();
            _savedCount = 0;
            Notice?.Invoke(L.F($"Menu audio della radio rimesso com'era ({names})."));
        }
    }

    private void ApplyAudioChange()
    {
        var change = Interlocked.Exchange(ref _audioChange, 0);
        if (change == 0) return;
        if (!_identified || !Online)
        {
            Notice?.Invoke(L.T("La radio non risponde: menu non cambiato."));
            return;
        }
        if (PttWanted || _pttSent != 0 || Query("TX") is not "TX0")
        {
            Notice?.Invoke(L.T("La radio sta trasmettendo: menu non cambiato."));
            return;
        }
        // Si scrive solo partendo da una lettura appena fatta, che dice anche la numerazione del firmware.
        ForgetAudioMenus();
        ReadAudioMenus();
        if (change == 3)
        {
            ForceMicrophones();
            return;
        }
        if (Current() is not { } now)
        {
            Notice?.Invoke(L.T("Non riesco a leggere il menu audio della radio per questo modo: non cambio nulla."));
            return;
        }
        var (group, mic, _, port) = now;
        if (change == 1)
        {
            if (mic != 1) WriteMenu(group.MicItem, 1);
            if (port != group.UsbValue) WriteMenu(group.PortItem, group.UsbValue);
        }
        else if (group.Name == "DATA")
        {
            Notice?.Invoke(L.T("Nei modi DATA l'ingresso resta quello posteriore: menu non cambiato."));
            return;
        }
        else if (mic != 0) WriteMenu(group.MicItem, 0);
        // Scelto a mano: non c'è più nulla da rimettere in automatico per questo gruppo.
        if (_saved.Remove(group.Name)) _savedCount = _saved.Count;
        ForgetAudioMenus();
        ReadAudioMenus();
        _pttUsed = "";
        _pttProblem = "";
        var done = Current() is { } after && (change == 1
            ? after.Mic == 1 && after.Port == after.Group.UsbValue
            : after.Mic == 0);
        var text = Current() is { } read ? read.Group.Describe(read.Mic, read.Ptt, read.Port) : L.T("non letto");
        Notice?.Invoke(done ? L.F($"Menu della radio cambiato: {text}.")
            : L.F($"La radio non ha accettato il cambio (ora: {text}): impostalo dal menu della radio."));
    }

    private void WriteMenu(int item, int value)
    {
        Write($"EX{item:000}{value};");
        Thread.Sleep(150);
    }

    /// <summary>Le voci lette per il modo in uso, o null.</summary>
    private (YaesuAudioGroup Group, int Mic, int Ptt, int Port)? Current()
    {
        var mode = Read().Mode;
        lock (_menuGate)
            return _olderNumbering is { } older && YaesuAudioGroup.For(mode, older) is { } group &&
                   _menu.TryGetValue(group.MicItem, out var mic) && _menu.TryGetValue(group.PttItem, out var ptt) &&
                   _menu.TryGetValue(group.PortItem, out var port)
                ? (group, mic, ptt, port)
                : null;
    }

    private const int MenuRefreshMs = 20_000;
    /// <summary>Voci uguali in tutte le versioni del firmware (AM, DATA, FM).</summary>
    private static readonly int[] CommonItems = { 45, 47, 48, 70, 71, 72, 74, 76, 77 };

    private readonly IPttLine? _pttLine;
    private readonly Dictionary<int, int> _menu = new();
    private readonly object _menuGate = new();
    private bool? _olderNumbering;
    private long _menuReadAt = -MenuRefreshMs;
    private volatile bool _keyedByLine;
    private string _pttUsed = "", _pttProblem = "";

    /// <summary>Si trasmette (o si è trasmesso) con la linea RTS o DTR.</summary>
    public bool KeyedByLine => _keyedByLine;

    public TransmitPath TransmitPath
    {
        get
        {
            if (Current() is not var (group, mic, ptt, port)) return new TransmitPath("", _pttUsed, _pttProblem);
            var kind = group.Choose(mic, ptt, port);
            var planned = kind == PttKind.Cat ? L.T("comando CAT")
                : _pttLine == null ? L.T("comando CAT (porta «Standard» non trovata)")
                : L.F($"linea {kind.ToString().ToUpperInvariant()} sulla porta {_pttLine.Name}");
            var fix = L.T(" Dalla stazione base: «Usa l'audio USB nella radio» (scheda TX).");
            // Con l'audio automatico e la base non collegata, l'ingresso su MIC è normale: non è un problema.
            var laterByItself = AutoUsbAudio && !_autoSession;
            var warning = mic != 1 && !laterByItself
                ? L.F($"nel menu della radio, per {group.Name}, l'ingresso è MIC: la radio non usa l'audio USB.{fix}")
                : port != group.UsbValue && !laterByItself
                    ? L.F($"nel menu della radio, per {group.Name}, la porta audio è DATA e non USB.{fix}")
                    : kind != PttKind.Cat && _pttLine == null
                        ? L.T("la radio aspetta il PTT sulla porta «Standard»: scegliela nella stazione.")
                        : "";
            return new TransmitPath(group.Describe(mic, ptt, port),
                PttWanted && _pttUsed.Length > 0 ? _pttUsed : planned, _pttProblem.Length > 0 ? _pttProblem : warning,
                group.Name, mic != 1 || port != group.UsbValue, mic == 1 && group.Name != "DATA");
        }
    }

    /// <summary>Legge i menu audio. La lunghezza della risposta della voce 106 dice quale numerazione usa il firmware.</summary>
    private void ReadAudioMenus()
    {
        _menuReadAt = Environment.TickCount64;
        if (MenuValue(106) is not { } probe) return;
        // Voce 106 con una cifra: «SSB MIC SELECT» (recente); con due: «SSB HCUT FREQ» (precedente).
        bool? older = probe.Length == 1 ? false : probe.Length == 2 ? true : null;
        if (older is not { } numbering) return;
        var ssb = YaesuAudioGroup.For('2', numbering)!;
        var values = new Dictionary<int, int>();
        foreach (var item in CommonItems.Concat(new[] { ssb.MicItem, ssb.PttItem, ssb.PortItem }))
            if (MenuValue(item) is { Length: 1 } text && int.TryParse(text, out var value)) values[item] = value;
        lock (_menuGate)
        {
            _olderNumbering = numbering;
            _menu.Clear();
            foreach (var (item, value) in values) _menu[item] = value;
        }
    }

    private string? MenuValue(int item)
    {
        var request = $"EX{item:000}";
        return Query(request) is { } reply && reply.Length > request.Length ? reply[request.Length..] : null;
    }

    private void RefreshAudioMenusIfOld()
    {
        if (Environment.TickCount64 - _menuReadAt >= MenuRefreshMs) ReadAudioMenus();
    }

    private void ForgetAudioMenus()
    {
        lock (_menuGate)
        {
            _olderNumbering = null;
            _menu.Clear();
        }
        _menuReadAt = -MenuRefreshMs;
    }

    private void KeyTransmitter()
    {
        _pttProblem = "";
        // Il menu può essere stato appena cambiato sulla radio: se è vecchio di qualche secondo si rilegge.
        if (Environment.TickCount64 - _menuReadAt > 3000) ReadAudioMenus();
        var kind = Current() is var (group, mic, ptt, port) ? group.Choose(mic, ptt, port) : PttKind.Cat;
        // Nel frattempo si può essere chiesto di tornare in ricezione.
        if (!PttWanted) return;
        if (kind != PttKind.Cat && _pttLine != null)
        {
            var line = kind.ToString().ToUpperInvariant();
            var failure = _pttLine.Set(kind, true);
            if (failure == null)
            {
                _keyedByLine = true;
                // La radio deve dire che è passata in trasmissione.
                var until = Environment.TickCount64 + 600;
                while (Environment.TickCount64 < until && PttWanted)
                {
                    if (Query("TX") is "TX1" or "TX2")
                    {
                        _pttUsed = L.F($"linea {line} sulla porta {_pttLine.Name}");
                        return;
                    }
                    Thread.Sleep(40);
                }
                _pttLine.Release();
                _keyedByLine = false;
                if (!PttWanted) return;
                failure = L.T("la radio non è passata in trasmissione");
            }
            _pttProblem = L.F($"con la linea {line} sulla porta {_pttLine.Name} {failure.TrimEnd('.')}: uso il comando CAT ") +
                          L.T("(l'audio USB potrebbe non passare). Controlla nella stazione la porta «Standard».");
            Notice?.Invoke("PTT: " + _pttProblem);
        }
        else if (kind != PttKind.Cat)
        {
            _pttProblem = L.T("la radio aspetta il PTT sulla porta «Standard», che non è stata trovata: uso il comando CAT " +
                          "(l'audio USB potrebbe non passare). Scegli la porta nella stazione.");
            Notice?.Invoke("PTT: " + _pttProblem);
        }
        Write("TX1;");
        _pttUsed = L.T("comando CAT");
    }
}
