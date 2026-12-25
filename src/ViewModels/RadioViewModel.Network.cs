using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DualRigControl.Audio;
using DualRigControl.Civ;
using DualRigControl.Net;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Collegamento diretto via rete e audio sul PC.</summary>
public sealed partial class RadioViewModel
{
    public const string LanPort = "LAN";
    /// <summary>La radio è collegata via USB a una stazione remota.</summary>
    public const string RemotePort = "STAZIONE";

    private LanTransport? _lan;
    private LanTransport? _connectingLan;
    private RemoteStationTransport? _remote;
    private RemoteStationTransport? _connectingRemote;
    /// <summary>L'audio della radio quando viaggia in rete (LAN o stazione remota).</summary>
    private IRadioAudioTransport? _audioLink;
    private RadioAudio? _audio;
    private int _audioRate;
    private bool _audioRemote;
    private bool _isConnecting;
    private bool _appPtt;
    private bool _appVox;
    private volatile bool _sendMicrophone;
    private bool _microphoneTest;
    private double _microphoneLevel;
    private string _audioStatus = "";
    private AudioDevice? _audioOutput;
    private AudioDevice? _audioInput;

    /// <summary>Spento nelle prove automatiche: non apre altoparlanti né microfono.</summary>
    public bool AudioEnabled { get; set; } = true;

    public bool IsLanSelected => Settings.Port == LanPort;
    public bool IsRemoteSelected => Settings.Port == RemotePort;
    public bool IsSerialSelected => !IsLanSelected && !IsRemoteSelected;
    /// <summary>Con la rete o la stazione remota si ascolta e si parla con le schede audio di questo PC.</summary>
    public bool HasNetworkAudio => IsLanSelected || IsRemoteSelected;
    public bool IsLanConnected => _lan != null && _client != null;
    public bool IsRemoteConnected => _remote != null && _client != null;
    /// <summary>L'apparato scelto su una stazione remota.</summary>
    public StationTarget Station { get; private set; } = null!;
    /// <summary>Per le prove: il collegamento con la stazione remota.</summary>
    public RemoteStationTransport? RemoteLink => _remote;

    /// <summary>Il collegamento di rete in corso (usato dalle prove automatiche).</summary>
    public IcomLanSession? LanSession => _lan?.Session;

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (!Set(ref _isConnecting, value)) return;
            RaiseConnectionState();
        }
    }

    private void RaiseConnectionState()
    {
        Raise(nameof(IsOpen));
        Raise(nameof(IsClosed));
        Raise(nameof(ConnectText));
        Raise(nameof(BadgeText));
        Raise(nameof(IsLanConnected));
        Raise(nameof(IsRemoteConnected));
    }

    public string NetHost
    {
        get => Settings.NetHost;
        set
        {
            Settings.NetHost = (value ?? "").Trim();
            Raise();
        }
    }

    public string NetPortText
    {
        get => Settings.NetPort.ToString();
        set
        {
            if (TryPort(value, out var port)) Settings.NetPort = port;
            Raise();
            Raise(nameof(NetCivPortText));
            Raise(nameof(NetAudioPortText));
        }
    }

    public string NetCivPortText
    {
        get => LanOptionsNow("").CivPort.ToString();
        set
        {
            Settings.NetCivPort = OtherPort(value, Settings.NetPort + 1, Settings.NetCivPort);
            Raise();
        }
    }

    public string NetAudioPortText
    {
        get => LanOptionsNow("").AudioPort.ToString();
        set
        {
            Settings.NetAudioPort = OtherPort(value, Settings.NetPort + 2, Settings.NetAudioPort);
            Raise();
        }
    }

    private static bool TryPort(string text, out int port) => int.TryParse(text, out port) && port is > 0 and <= 65535;

    /// <summary>Vuoto, oppure il valore consueto: si torna a seguire la porta di controllo.</summary>
    private static int OtherPort(string text, int usual, int current)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (!TryPort(text, out var port)) return current;
        return port == usual ? 0 : port;
    }

    private LanOptions LanOptionsNow(string password) =>
        new(Settings.NetHost, Settings.NetPort, Settings.NetUser, password, Settings.NetCivPort, Settings.NetAudioPort);

    // ---------- Registro del collegamento ----------

    private readonly object _networkLogGate = new();

    public string NetworkLogPath => Path.Combine(Store.Folder, $"rete-{Device.DataKey}.log");

    private void StartNetworkLog()
    {
        WriteNetworkLog(L.F($"IU4QRW Radio station Control - collegamento di rete con {Profile.Name}, {DateTime.Now:dd/MM/yyyy HH:mm:ss}") +
                        L.F($"{Environment.NewLine}(utente e password non vengono scritti){Environment.NewLine}"), false);
    }

    /// <summary>Chiamato anche dai thread di rete.</summary>
    private void NetworkNote(string line)
    {
        WriteNetworkLog(line + Environment.NewLine, true);
        _dispatcher.BeginInvoke(() =>
        {
            ConsoleLog.Add(L.T("RETE ") + line);
            while (ConsoleLog.Count > LogLimit) ConsoleLog.RemoveAt(0);
        });
    }

    private void WriteNetworkLog(string text, bool append)
    {
        if (Store.ReadOnly) return;
        lock (_networkLogGate)
        {
            try
            {
                Directory.CreateDirectory(Store.Folder);
                if (append) File.AppendAllText(NetworkLogPath, text);
                else File.WriteAllText(NetworkLogPath, text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Apre nel Blocco note il registro dell'ultimo tentativo di collegamento.</summary>
    public void OpenNetworkLog()
    {
        if (!File.Exists(NetworkLogPath))
        {
            Status = L.T("Il registro di rete è ancora vuoto: premi prima «Collega».");
            return;
        }
        try
        {
            Process.Start("notepad.exe", $"\"{NetworkLogPath}\"");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Status = L.T("Non riesco ad aprire il registro: ") + NetworkLogPath;
        }
    }

    public string NetUser
    {
        get => Settings.NetUser;
        set
        {
            Settings.NetUser = value ?? "";
            Raise();
        }
    }

    public void SetNetPassword(string password)
    {
        Settings.NetSecret = string.IsNullOrEmpty(password)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
    }

    public string GetNetPassword()
    {
        if (Settings.NetSecret.Length == 0) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Settings.NetSecret), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "";
        }
    }

    // ---------- Collegamento ----------

    private async Task ConnectLanAsync()
    {
        if (IsConnecting || _client != null) return;
        var host = Settings.NetHost;
        var password = GetNetPassword();
        if (host.Length == 0 || Settings.NetUser.Length == 0 || password.Length == 0)
        {
            Status = L.T("Per la rete servono indirizzo IP della radio, utente e password di rete.");
            return;
        }

        // Le impostazioni di rete si salvano subito, senza aspettare la chiusura del programma.
        Store.Save("impostazioni.json", _app);
        var transport = new LanTransport(LanOptionsNow(password));
        StartNetworkLog();
        transport.Session.Log += NetworkNote;
        var client = new CivClient(transport, (byte)Settings.Address);
        HookClient(client);
        _connectingLan = transport;
        IsConnecting = true;
        Status = L.F($"Collegamento in rete a {host}…");
        try
        {
            await Task.Run(client.Start);
        }
        catch (Exception ex) when (ex is IcomLanException or TimeoutException or SocketException or IOException or OperationCanceledException or ArgumentException)
        {
            await Task.Run(client.Dispose);
            _connectingLan = null;
            IsConnecting = false;
            Status = ex switch
            {
                OperationCanceledException => L.T("Collegamento annullato."),
                SocketException => L.F($"Rete non raggiungibile ({host}): {ex.Message}"),
                _ => ex.Message,
            };
            NetworkNote(L.F($"{DateTime.Now:HH:mm:ss.fff}  NON COLLEGATO: {Status}"));
            if (ex is not OperationCanceledException) Status += L.T(" (Dettagli: pulsante «Registro».)");
            return;
        }

        var cancelled = !ReferenceEquals(_connectingLan, transport);
        _connectingLan = null;
        IsConnecting = false;
        if (cancelled || _client != null)
        {
            await Task.Run(client.Dispose);
            return;
        }

        _lan = transport;
        client.NextPoll = null;
        AttachClient(client, transport.Description);
        StartAudio(transport);
        await FindCivAddressAsync(client, transport.Session.DeclaredCivAddress);
        if (!ReferenceEquals(client, _client)) return;
        client.NextPoll = NextPoll;
        if (client.IsAlive && LinkState != LinkState.Online) HandleLink(true);
    }

    /// <summary>Prova l'indirizzo scritto, quello dichiarato dalla radio e quelli previsti per il modello.</summary>
    private async Task FindCivAddressAsync(CivClient client, byte? declared)
    {
        var candidates = new List<byte> { (byte)Settings.Address };
        if (declared is { } address) candidates.Add(address);
        candidates.Add(Profile.DefaultAddress);
        candidates.AddRange(Profile.AlternateAddresses);
        foreach (var candidate in candidates.Distinct())
        {
            if (!ReferenceEquals(client, _client)) return;
            client.RadioAddress = candidate;
            if (await client.RequestAsync(new byte[] { 0x19, 0x00 }, 900) == null) continue;
            Settings.Address = candidate;
            _addressText = candidate.ToString("X2");
            Raise(nameof(AddressText));
            NetworkNote(L.F($"{DateTime.Now:HH:mm:ss.fff}  7. La radio risponde ai comandi CI-V all'indirizzo {candidate:X2}h."));
            return;
        }
        client.RadioAddress = (byte)Settings.Address;
        NetworkNote(L.F($"{DateTime.Now:HH:mm:ss.fff}  7. Nessuna risposta CI-V agli indirizzi {string.Join(", ", candidates.Distinct().Select(c => c.ToString("X2") + "h"))}."));
    }

    private void CancelConnecting()
    {
        var pending = _connectingLan;
        _connectingLan = null;
        pending?.CancelOpen();
        var remote = _connectingRemote;
        _connectingRemote = null;
        remote?.CancelOpen();
    }

    // ---------- Stazione remota ----------

    private async Task ConnectRemoteAsync()
    {
        if (IsConnecting || _client != null) return;
        if (Station.Problem() is { } missing)
        {
            Status = missing;
            return;
        }
        Store.Save("impostazioni.json", _app);
        var transport = new RemoteStationTransport(Settings.StationHost, Settings.StationPort, Station.GetPassword(),
            Settings.StationDevice, Device.Kind, _app.BaseId, Station.User);
        transport.Notice += note => _dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(transport, _remote)) Status = L.T("Stazione: ") + note;
        });
        // La versione del programma della stazione resta visibile finché si è collegati.
        transport.Version += version => _dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(transport, _remote) || ReferenceEquals(transport, _connectingRemote)) Station.SetRemote(true, version);
        });
        // Il giro attraverso la VPN è più lungo di quello sul cavo.
        var client = new CivClient(transport, (byte)Settings.Address) { PollTimeoutMs = 800 };
        HookClient(client);
        _connectingRemote = transport;
        IsConnecting = true;
        Status = L.F($"Collegamento alla stazione {Settings.StationHost}…");
        try
        {
            await Task.Run(client.Start);
        }
        catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
        {
            var cancelled = !ReferenceEquals(_connectingRemote, transport);
            await Task.Run(client.Dispose);
            if (cancelled) return;
            _connectingRemote = null;
            IsConnecting = false;
            Station.SetRemote(false, "");
            Status = StationErrors.Explain(ex, Settings.StationHost, Settings.StationPort);
            return;
        }
        if (!ReferenceEquals(_connectingRemote, transport) || _client != null)
        {
            IsConnecting = false;
            await Task.Run(client.Dispose);
            return;
        }
        _connectingRemote = null;
        IsConnecting = false;
        _remote = transport;
        if (transport.Device is { } device)
        {
            Station.Chosen(device.Id);
            if (device.CivAddress is > 0 and <= 0xDF)
            {
                Settings.Address = device.CivAddress;
                _addressText = device.CivAddress.ToString("X2");
                client.RadioAddress = (byte)device.CivAddress;
                Raise(nameof(AddressText));
            }
        }
        client.NextPoll = null;
        AttachClient(client, transport.Description);
        StartAudio(transport);
        client.NextPoll = NextPoll;
        client.Post(new byte[] { 0x19, 0x00 });
    }

    private string RemoteStatus() =>
        L.F($"Tramite la stazione {Settings.StationHost}: audio sugli altoparlanti e microfono di questo PC.");

    private string LanStatus()
    {
        var name = _lan?.Session.RadioName;
        return L.F($"In rete con {Settings.NetHost}{(string.IsNullOrEmpty(name) ? "" : $" ({name})")}: audio sugli altoparlanti e microfono di questo PC.");
    }

    // ---------- Audio ----------

    public ObservableCollection<AudioDevice> AudioOutputs { get; } = new();
    public ObservableCollection<AudioDevice> AudioInputs { get; } = new();

    public void RefreshAudioDevices()
    {
        var outputs = RadioAudio.Outputs();
        var inputs = RadioAudio.Inputs();
        AudioOutputs.Clear();
        foreach (var device in outputs) AudioOutputs.Add(device);
        AudioInputs.Clear();
        foreach (var device in inputs) AudioInputs.Add(device);
        _audioOutput = outputs.FirstOrDefault(d => d.Name == Settings.AudioOutput) ?? outputs[0];
        _audioInput = inputs.FirstOrDefault(d => d.Name == Settings.AudioInput) ?? inputs[0];
        Raise(nameof(SelectedAudioOutput));
        Raise(nameof(SelectedAudioInput));
    }

    public AudioDevice? SelectedAudioOutput
    {
        get => _audioOutput;
        set
        {
            if (value == null || !Set(ref _audioOutput, value)) return;
            Settings.AudioOutput = value.Number < 0 ? "" : value.Name;
            if (_audio != null) TryAudio(() => _audio.StartPlayback(value.Number), L.T("Altoparlante non disponibile"));
        }
    }

    public AudioDevice? SelectedAudioInput
    {
        get => _audioInput;
        set
        {
            if (value == null || !Set(ref _audioInput, value)) return;
            Settings.AudioInput = value.Number < 0 ? "" : value.Name;
            // Si riapre sul nuovo dispositivo, se serve.
            _audio?.SetMicrophone(false, -1);
            UpdateMicrophone();
        }
    }

    public double RxVolume
    {
        get => Settings.RxVolume;
        set
        {
            Settings.RxVolume = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (_audio != null) _audio.Volume = Settings.RxVolume / 100f;
            Raise();
        }
    }

    public double MicrophoneBoost
    {
        get => Settings.MicGain;
        set
        {
            Settings.MicGain = (int)Math.Clamp(Math.Round(value), 0, 200);
            if (_audio != null) _audio.MicrophoneGain = Settings.MicGain / 100f;
            Raise();
        }
    }

    public bool RxMuted
    {
        get => Settings.RxMuted;
        set
        {
            Settings.RxMuted = value;
            Raise();
        }
    }

    /// <summary>
    /// Altoparlante e microfono della radio invece di quelli del PC: l'audio ricevuto non esce dal PC e il microfono
    /// del PC non va alla radio (si parla nel microfono della radio). Il PTT del programma resta valido.
    /// </summary>
    public bool UseRadioAudio
    {
        get => Settings.UseRadioAudio;
        set
        {
            if (Settings.UseRadioAudio == value) return;
            Settings.UseRadioAudio = value;
            Raise();
            UpdateMicrophone();
            // In rete l'ingresso di modulazione cambia con la scelta del microfono: si rimette e si ricontrolla.
            if (IsLanSelected && LinkState == LinkState.Online)
            {
                RestoreAudioMenu();
                _ = CheckAudioMenuAsync();
            }
            if (IsOpen)
                Status = value ? L.T("Audio della radio: altoparlante e microfono della radio, non quelli del PC.")
                    : L.T("Audio del PC: altoparlante e microfono di questo PC.");
        }
    }

    private volatile bool _tabSelected = true;

    /// <summary>Silenzia da solo l'audio quando la scheda di questa radio non è quella aperta.</summary>
    public bool AutoMuteUnselected
    {
        get => Settings.AutoMuteUnselected;
        set
        {
            Settings.AutoMuteUnselected = value;
            Raise();
        }
    }

    public bool IsTabSelected
    {
        get => _tabSelected;
        set => _tabSelected = value;
    }

    /// <summary>I rotori associati a questa radio: sotto la barra di collegamento compare un widget per ognuno.</summary>
    public RotorAssociations Rotors { get; } = new();

    /// <summary>Vero se in questo momento l'audio ricevuto non va agli altoparlanti.</summary>
    private bool AudioSilenced => Settings.RxMuted || Settings.UseRadioAudio || (Settings.AutoMuteUnselected && !_tabSelected);

    /// <summary>Apre il microfono per vedere il livello, senza trasmettere nulla.</summary>
    public bool MicrophoneTest
    {
        get => _microphoneTest;
        set
        {
            if (!Set(ref _microphoneTest, value)) return;
            if (value && _audio == null && AudioEnabled) CreateAudio();
            UpdateMicrophone();
        }
    }

    public double MicrophoneLevel
    {
        get => _microphoneLevel;
        private set => Set(ref _microphoneLevel, value);
    }

    public string AudioStatus
    {
        get => _audioStatus;
        private set => Set(ref _audioStatus, value);
    }

    private void TryAudio(Action action, string failure)
    {
        try
        {
            action();
            AudioStatus = "";
        }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException)
        {
            AudioStatus = failure + ": " + ex.Message;
            Status = AudioStatus + L.T(". Controlla le autorizzazioni di Windows (Impostazioni → Privacy → Microfono).");
        }
    }

    private void CreateAudio(int sampleRate = IcomPackets.SampleRate, bool remoteStation = false)
    {
        if (AudioOutputs.Count == 0) RefreshAudioDevices();
        _audio?.Dispose();
        _audioRate = sampleRate;
        _audioRemote = remoteStation;
        // Solo l'ascolto di una stazione remota ha la scorta contro i ritardi irregolari della rete; LAN e USB restano come prima.
        _audio = new RadioAudio(sampleRate, reserve: remoteStation)
            { Volume = Settings.RxVolume / 100f, MicrophoneGain = Settings.MicGain / 100f, LogName = $"{TabName} ascolto stazione" };
        _audio.MicrophoneData += pcm =>
        {
            if (!_sendMicrophone) return;
            _audioLink?.SendRadioAudio(pcm);
            RecordMicrophone(pcm, sampleRate);
        };
        _audio.MicrophoneLevel += level => _dispatcher.BeginInvoke(() => MicrophoneLevel = level);
    }

    private void StartAudio(IRadioAudioTransport transport)
    {
        _audioLink = transport;
        if (!AudioEnabled) return;
        var remote = transport is RemoteStationTransport;
        if (_audio == null || _audioRate != transport.AudioSampleRate || _audioRemote != remote) CreateAudio(transport.AudioSampleRate, remote);
        var audio = _audio!;
        TryAudio(() => audio.StartPlayback(_audioOutput?.Number ?? -1), L.T("Altoparlante non disponibile"));
        var rate = transport.AudioSampleRate;
        transport.RadioAudioReceived += pcm =>
        {
            if (!AudioSilenced) audio.Play(pcm);
            if (!ReferenceEquals(_audioLink, transport)) return;
            RecordFromRadio(pcm, rate);
            ProgramRxAudio?.Invoke(pcm, rate);
        };
        UpdateMicrophone();
    }

    /// <summary>
    /// Registrazione dell'audio che arriva dalla radio: non dipende dal muto né dall'auto-muto. In trasmissione con il
    /// microfono del PC si registra quello (vedi <see cref="RecordMicrophone"/>); con il microfono della radio si
    /// registra ciò che la radio manda (c'è la voce solo se la radio la riporta, per esempio col monitor).
    /// </summary>
    public void RecordFromRadio(byte[] pcm, int sampleRate)
    {
        var transmitting = IsTransmitting;
        if (transmitting && (_sendMicrophone || _programAudio)) return;
        Recording.Recorder.Feed(pcm, sampleRate, transmitting ? null : _squelchOpen, RecordLabel);
    }

    /// <summary>La voce del microfono del PC mandata in aria va nella stessa registrazione della ricezione.</summary>
    public void RecordMicrophone(byte[] pcm, int sampleRate)
    {
        if (IsTransmitting) Recording.Recorder.Feed(pcm, sampleRate, null, RecordLabel);
    }

    /// <summary>Per il nome dei file registrati: scheda, frequenza e modo.</summary>
    private string RecordLabel() => $"{TabName} {FrequencyText} {ModeName}";

    private void StopAudio()
    {
        _sendMicrophone = false;
        _audioLink = null;
        Recording.Recorder.Stop();
        _squelchOpen = null;
        _usb?.Dispose();
        _usb = null;
        _appPtt = false;
        _appVox = false;
        _microphoneTest = false;
        Raise(nameof(MicrophoneTest));
        _audio?.Dispose();
        _audio = null;
        MicrophoneLevel = 0;
    }

    /// <summary>Vero mentre l'audio del microfono del PC viene mandato alla radio.</summary>
    public bool IsMicrophoneLive => _sendMicrophone;

    /// <summary>Arresto di emergenza: spegne il VOX acceso da qui, che altrimenti potrebbe ritrasmettere.</summary>
    public void StopRemoteVox()
    {
        if (_appVox) Vox.IsOn = false;
    }

    /// <summary>
    /// Il microfono va in rete solo se la trasmissione è stata chiesta da qui, oppure con il VOX acceso da qui:
    /// un PTT premuto alla radio, o un VOX lasciato acceso, non fanno mai partire il microfono del PC.
    /// </summary>
    private void UpdateMicrophone()
    {
        // Il VOX vale solo con la radio su questa rete o su questo PC (cavo USB): da una stazione remota non si può accendere.
        // Con l'audio di un programma TCI il microfono del PC resta chiuso.
        var send = !Settings.UseRadioAudio && !_programAudio && _audioLink != null && ((IsTransmitting && _appPtt) || ((_lan != null || _usb != null) && _appVox && Vox.IsOn));
        _sendMicrophone = send;
        if (_audio == null) return;
        var audio = _audio;
        TryAudio(() => audio.SetMicrophone(send || _microphoneTest, _audioInput?.Number ?? -1), L.T("Microfono non disponibile"));
    }
}
