using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.Net;

public sealed record LanOptions(string Host, int ControlPort, string User, string Password,
    int CivPortSetting = 0, int AudioPortSetting = 0)
{
    // Le porte CI-V e audio: quelle scritte nel programma, altrimenti le due successive a quella di controllo.
    // Se la radio comunica le proprie porte, valgono quelle.
    public int CivPort => CivPortSetting > 0 ? CivPortSetting : ControlPort + 1;
    public int AudioPort => AudioPortSetting > 0 ? AudioPortSetting : ControlPort + 2;
}

public sealed class IcomLanException : Exception
{
    public IcomLanException(string message) : base(message) { }
}

/// <summary>Collegamento di rete diretto con la radio: accesso, flusso CI-V e flusso audio.</summary>
public sealed class IcomLanSession : IDisposable
{
    private const int StepTimeoutMs = 5000;
    private const int SilenceLimitMs = 6000;
    private const int TokenRenewalMs = 60_000;
    private const int TransmitBufferMs = 150;

    private readonly LanOptions _options;
    private readonly object _gate = new();
    private IcomUdpStream? _control;
    private IcomUdpStream? _civ;
    private IcomUdpStream? _audio;
    private Timer? _watchdog;
    private byte[] _authId = new byte[6];
    private byte[] _radioId = new byte[16];
    private ushort _inner = 1;
    private ushort _civSequence = 1;
    private ushort _audioSequence = 1;
    private long _lastRenewal;
    private volatile bool _open;
    private volatile bool _disposed;
    private int _failureReported;

    private readonly Waiter _login = new();
    private readonly Waiter _capabilities = new();
    private readonly Waiter _streams = new();
    private readonly ManualResetEventSlim _portsKnown = new(false);
    private volatile bool _streamsRequested;
    private int _reportedCivPort;
    private int _reportedAudioPort;
    private string? _inUseBy;

    private sealed class Waiter
    {
        public readonly ManualResetEventSlim Event = new(false);
        public byte[] Packet = Array.Empty<byte>();

        public void Complete(byte[] packet)
        {
            Packet = packet;
            Event.Set();
        }
    }

    public IcomLanSession(LanOptions options) => _options = options;

    public string RadioName { get; private set; } = "";
    /// <summary>Indirizzo CI-V dichiarato dalla radio all'accesso (null se non plausibile).</summary>
    public byte? DeclaredCivAddress { get; private set; }

    public event Action<byte[]>? CivReceived;
    public event Action<byte[]>? AudioReceived;
    public event Action<string>? Failed;
    /// <summary>Un passaggio del collegamento, per il registro di rete (mai utente o password).</summary>
    public event Action<string>? Log;

    private void Note(string text) => Log?.Invoke($"{DateTime.Now:HH:mm:ss.fff}  {text}");

    private static string Text(byte[] packet, int offset, int length) =>
        offset + length <= packet.Length
            ? new string(Encoding.ASCII.GetString(packet, offset, length).Split('\0')[0].Where(c => !char.IsControl(c)).ToArray()).Trim()
            : "";

    private ushort NextInner() => _inner++;

    private static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork) return address;
        return Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
               ?? throw new IcomLanException(L.F($"Nome «{host}» non trovato nella rete."));
    }

    public void Connect(CancellationToken cancel = default)
    {
        var address = Resolve(_options.Host);
        Note(L.F($"Radio {address}: porta di controllo {_options.ControlPort}, CI-V {_options.CivPort}, audio {_options.AudioPort}."));

        _control = new IcomUdpStream(L.T("controllo"));
        _control.Received += OnControl;
        _control.ClosedByRadio += () =>
        {
            Note(L.T("La radio ha chiuso il flusso di controllo."));
            Fail(L.T("La radio ha chiuso il collegamento di rete."));
        };
        Note(L.T("1. Saluto sulla porta di controllo…"));
        _control.Open(new IPEndPoint(address, _options.ControlPort), StepTimeoutMs, cancel);
        Note(L.T("   la radio risponde."));

        // Le porte locali per CI-V e audio vanno comunicate alla radio nella richiesta.
        _civ = new IcomUdpStream("CI-V");
        _audio = new IcomUdpStream("audio");

        Note(L.T("2. Richiesta di accesso con utente e password…"));
        _control.SendTracked(IcomPackets.Login(_control.LocalId, _control.RemoteId, NextInner(),
            (ushort)Random.Shared.Next(1, ushort.MaxValue), _options.User, _options.Password, "IU4QRW"));
        var login = Wait(_login, cancel, L.T("La radio non risponde alla richiesta di accesso."));
        Note(L.F($"   risposta all'accesso, codice {Convert.ToHexString(login, 0x30, 4)}."));
        if (login[0x30] == 0xFF && login[0x31] == 0xFF && login[0x32] == 0xFF)
            throw new IcomLanException(L.T("Utente o password di rete errati (devono essere uguali a quelli di «Network User» nella radio, maiuscole comprese)."));
        _authId = login.AsSpan(0x1A, 6).ToArray();

        _control.SendTracked(IcomPackets.Token(_control.LocalId, _control.RemoteId, NextInner(), 0x02, _authId));
        _control.SendTracked(IcomPackets.Token(_control.LocalId, _control.RemoteId, NextInner(), 0x05, _authId));
        _lastRenewal = Environment.TickCount64;

        var capabilities = Wait(_capabilities, cancel, L.T("La radio non ha inviato le proprie caratteristiche."));
        _radioId = capabilities.AsSpan(0x42, 16).ToArray();
        var rawName = capabilities.AsSpan(0x52, 32).ToArray();
        RadioName = Text(capabilities, 0x52, 32);
        var declared = capabilities[0x94];
        DeclaredCivAddress = declared is > 0 and <= 0xDF ? declared : null;
        Note(L.F($"3. Radio «{RadioName}», indirizzo CI-V dichiarato {declared:X2}h."));

        Note(L.T("4. Richiesta dei flussi CI-V e audio…"));
        _streamsRequested = true;
        _control.SendTracked(IcomPackets.StreamRequest(_control.LocalId, _control.RemoteId, NextInner(), _authId, _radioId,
            rawName, _options.User, _civ.LocalPort, _audio.LocalPort, TransmitBufferMs));
        var busy = "";
        if (!_streams.Event.Wait(StepTimeoutMs, cancel))
        {
            busy = _inUseBy is { Length: > 0 } ? L.F($" Risulta in uso da «{_inUseBy}».") : "";
            throw new TimeoutException(L.T("La radio ha accettato l'accesso ma non apre CI-V e audio.") + busy);
        }
        var streams = _streams.Packet;
        if (streams.Length == IcomPackets.StatusLength && streams[0x30] == 0xFF)
        {
            busy = _inUseBy is { Length: > 0 } ? L.F($" Risulta in uso da «{_inUseBy}».") : "";
            throw new IcomLanException(L.T("La radio ha rifiutato CI-V e audio: chiudi gli altri programmi collegati " +
                                       "(RS-BA1, wfview…), attendi 30 secondi e riprova.") + busy);
        }
        // Le porte comunicate dalla radio possono arrivare subito dopo la conferma.
        _portsKnown.Wait(500, cancel);
        var civPort = _reportedCivPort > 0 ? _reportedCivPort : _options.CivPort;
        var audioPort = _reportedAudioPort > 0 ? _reportedAudioPort : _options.AudioPort;

        _civ.Received += packet =>
        {
            if (IcomPackets.CivPayload(packet) is { } data) CivReceived?.Invoke(data);
        };
        Note(L.F($"5. Apertura del flusso CI-V sulla porta {civPort}…"));
        _civ.Open(new IPEndPoint(address, civPort), StepTimeoutMs, cancel);
        _civ.SendTracked(IcomPackets.CivOpenClose(_civ.LocalId, _civ.RemoteId, _civSequence++, true));
        Note(L.F($"6. Apertura del flusso audio sulla porta {audioPort}…"));

        _audio.Received += packet =>
        {
            if (IcomPackets.AudioPayload(packet) is { } pcm) AudioReceived?.Invoke(pcm);
        };
        _audio.Open(new IPEndPoint(address, audioPort), StepTimeoutMs, cancel);
        Note(L.T("Collegamento di rete aperto. Ora si attendono le risposte CI-V."));

        _open = true;
        _watchdog = new Timer(_ => Watch(), null, 1000, 1000);
    }

    private static byte[] Wait(Waiter waiter, CancellationToken cancel, string message)
    {
        if (!waiter.Event.Wait(StepTimeoutMs, cancel)) throw new TimeoutException(message);
        return waiter.Packet;
    }

    /// <summary>Le caratteristiche contengono un blocco di 0x66 byte per ogni apparato dichiarato.</summary>
    private static bool IsCapabilities(int length) =>
        length >= IcomPackets.CapabilitiesLength && (length - 0x42) % 0x66 == 0;

    private void OnControl(byte[] packet)
    {
        switch (packet.Length)
        {
            case IcomPackets.LoginReplyLength:
                _login.Complete(packet);
                break;
            case IcomPackets.StreamLength:
                OnStreamState(packet);
                break;
            case IcomPackets.StatusLength:
                OnStatus(packet);
                break;
            case IcomPackets.TokenLength:
                if (!_open) Note(L.F($"   conferma dell'accesso (tipo {packet[0x15]:X2}, codice {Convert.ToHexString(packet, 0x30, 4)})."));
                if (_open && packet[0x15] == 0x05 && packet[0x30] == 0xFF && packet[0x31] == 0xFF)
                    Fail(L.T("La radio non ha rinnovato l'accesso: ricollegati."));
                break;
            default:
                if (IsCapabilities(packet.Length)) _capabilities.Complete(packet);
                else if (!_open)
                    // Solo l'inizio (tipo di messaggio): più avanti ci sono i codici di accesso.
                    Note(L.F($"   messaggio non previsto di {packet.Length} byte: {Convert.ToHexString(packet, 0x10, Math.Min(8, packet.Length - 0x10))}…"));
                break;
        }
    }

    /// <summary>
    /// La radio invia questo messaggio anche di propria iniziativa, per annunciare se è libera o in uso:
    /// conta come conferma solo dopo la nostra richiesta e solo se dice che i flussi sono assegnati.
    /// </summary>
    private void OnStreamState(byte[] packet)
    {
        var assigned = packet[0x60] == 1;
        var computer = Text(packet, 0x64, 16);
        Note(L.F($"   stato dei flussi: {(assigned ? L.T("assegnati") : L.T("liberi"))}{(computer.Length > 0 ? $" («{computer}»)" : "")}") +
             $"{(_streamsRequested ? "" : " [annuncio]")}.");
        if (_open) return;
        if (_streamsRequested && assigned) _streams.Complete(packet);
        else if (assigned) _inUseBy = computer;
    }

    private void OnStatus(byte[] packet)
    {
        var error = packet[0x30] == 0xFF && packet[0x31] == 0xFF;
        var civPort = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(0x42));
        var audioPort = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(0x46));
        Note(L.F($"   stato: codice {Convert.ToHexString(packet, 0x30, 4)}, chiusura {packet[0x40]}, porte CI-V {civPort} audio {audioPort}."));
        if (error)
        {
            if (_open) Fail(L.T("La radio ha interrotto il collegamento di rete."));
            else if (_streamsRequested) _streams.Complete(packet);
            return;
        }
        if (packet[0x40] == 0x01 && civPort == 0)
        {
            if (_open) Fail(L.T("La radio ha chiuso il collegamento di rete."));
            return;
        }
        if (civPort == 0) return;
        _reportedCivPort = civPort;
        _reportedAudioPort = audioPort;
        _portsKnown.Set();
        if (!_open && _streamsRequested) _streams.Complete(packet);
    }

    private void Watch()
    {
        if (_disposed || _control == null) return;
        var now = Environment.TickCount64;
        if (now - _control.LastReceived > SilenceLimitMs)
        {
            Fail(L.T("Collegamento di rete perso: la radio non risponde più. Controlla la radio se stavi trasmettendo."));
            return;
        }
        if (now - _lastRenewal >= TokenRenewalMs)
        {
            _lastRenewal = now;
            _control.SendTracked(IcomPackets.Token(_control.LocalId, _control.RemoteId, NextInner(), 0x05, _authId));
        }
    }

    private void Fail(string message)
    {
        if (_disposed || Interlocked.Exchange(ref _failureReported, 1) != 0) return;
        Note(L.T("Interrotto: ") + message);
        Failed?.Invoke(message);
    }

    public void SendCiv(byte[] frame)
    {
        lock (_gate)
        {
            if (!_open || _civ == null) return;
            _civ.SendTracked(IcomPackets.CivData(_civ.LocalId, _civ.RemoteId, _civSequence++, frame));
        }
    }

    /// <summary>Audio del microfono: PCM 48 kHz, 16 bit, mono.</summary>
    public void SendAudio(ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            if (!_open || _audio == null) return;
            for (var offset = 0; offset < pcm.Length; offset += IcomPackets.AudioChunkBytes)
            {
                var chunk = pcm.Slice(offset, Math.Min(IcomPackets.AudioChunkBytes, pcm.Length - offset));
                _audio.SendTracked(IcomPackets.Audio(_audio.LocalId, _audio.RemoteId, _audioSequence++, chunk));
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watchdog?.Dispose();
        lock (_gate)
        {
            if (_open && _civ != null) _civ.SendTracked(IcomPackets.CivOpenClose(_civ.LocalId, _civ.RemoteId, _civSequence++, false));
            _open = false;
        }
        // Chiusura ordinata: la radio libera subito l'accesso per il prossimo collegamento.
        if (_control != null && _authId.Any(b => b != 0))
        {
            _control.SendTracked(IcomPackets.Token(_control.LocalId, _control.RemoteId, NextInner(), 0x01, _authId));
            Thread.Sleep(60);
        }
        _audio?.Dispose();
        _civ?.Dispose();
        _control?.Dispose();
    }
}

/// <summary>Il collegamento di rete visto dal motore CI-V, come una porta seriale.</summary>
public sealed class LanTransport : ICivTransport, Remote.IRadioAudioTransport
{
    public int AudioSampleRate => IcomPackets.SampleRate;
    public event Action<byte[]>? RadioAudioReceived;
    public void SendRadioAudio(byte[] pcm) => Session.SendAudio(pcm);

    private readonly CancellationTokenSource _cancel = new();

    public LanTransport(LanOptions options)
    {
        Description = L.F($"Rete {options.Host}:{options.ControlPort}");
        Session = new IcomLanSession(options);
        Session.CivReceived += data => DataReceived?.Invoke(data);
        Session.Failed += message => Failed?.Invoke(message);
        Session.AudioReceived += pcm => RadioAudioReceived?.Invoke(pcm);
    }

    public IcomLanSession Session { get; }
    public string Description { get; }
    public event Action<byte[]>? DataReceived;
    public event Action<string>? Failed;

    public void Open() => Session.Connect(_cancel.Token);

    public void CancelOpen() => _cancel.Cancel();

    public void Write(byte[] data) => Session.SendCiv(data);

    public void Dispose() => Session.Dispose();
}
