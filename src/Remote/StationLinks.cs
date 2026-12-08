using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using DualRigControl.Audio;
using DualRigControl.Civ;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>Il collegamento di una scheda con la stazione che ha l'apparato (remota, o interna a questo PC).</summary>
public interface IStationLink : IDisposable
{
    /// <summary>Termina quando il collegamento è pronto; con un errore se non riesce.</summary>
    Task Ready { get; }
    event Action<StationState>? StateReceived;
    event Action<byte[]>? AudioReceived;
    event Action<string>? Failed;
    void Send(string name, string? text = null, int value = 0);
    void SendAudio(byte[] pcm);
    /// <summary>Il comando CAT di un programma; null se la radio non risponde.</summary>
    Task<string?> CatRequestAsync(string command);
}

/// <summary>Spiega in parole semplici perché un collegamento con una stazione non è riuscito.</summary>
public static class StationErrors
{
    public static string Explain(Exception problem, string host, int port) => problem switch
    {
        InvalidDataException => problem.Message,
        OperationCanceledException => L.T("La stazione non risponde. Controlla che la VPN sia attiva, la stazione avviata e il firewall del PC remoto."),
        SocketException => L.F($"Stazione non raggiungibile ({host}:{port}): {problem.Message}"),
        EndOfStreamException => L.T("La stazione ha chiuso il collegamento: si accettano solo indirizzi di reti private o VPN."),
        _ => L.T("Collegamento non riuscito: ") + problem.Message,
    };

    public static bool IsConnectionProblem(Exception ex) =>
        ex is IOException or InvalidDataException or SocketException or OperationCanceledException or ArgumentException
            or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException;

    /// <summary>
    /// L'identificativo dell'apparato sulla stazione: quello scelto, oppure l'unico del tipo giusto.
    /// </summary>
    public static async Task<string> ResolveDeviceAsync(string host, int port, string password, string chosen, DeviceKind kind,
        string user = RemoteProtocol.DefaultUser)
    {
        if (chosen.Length > 0) return chosen;
        var matching = (await StationClient.ListAsync(host, port, password, user)).Where(d => d.Kind == kind).ToList();
        return matching.Count switch
        {
            1 => matching[0].Id,
            0 => throw new InvalidDataException(L.F($"La stazione non condivide nessun {DeviceCatalog.Info(kind).Title}.")),
            _ => throw new InvalidDataException(L.T("La stazione ne condivide più d'uno: premi «Leggi elenco» e scegli quale.")),
        };
    }
}

/// <summary>Il collegamento con un apparato di una stazione remota.</summary>
public sealed class RemoteStationLink : IStationLink
{
    private readonly StationClient _client = new();

    private RemoteStationLink()
    {
        _client.StateReceived += state => StateReceived?.Invoke(state);
        _client.AudioReceived += pcm => AudioReceived?.Invoke(pcm);
        _client.Failed += message => Failed?.Invoke(message);
    }

    public Task Ready { get; private set; } = Task.CompletedTask;
    public event Action<StationState>? StateReceived;
    public event Action<byte[]>? AudioReceived;
    public event Action<string>? Failed;

    public static RemoteStationLink Open(string host, int port, string password, string deviceId, DeviceKind kind, string baseId,
        Action<string>? chosen = null, string user = RemoteProtocol.DefaultUser)
    {
        var link = new RemoteStationLink();
        link.Ready = link.ConnectAsync(host, port, password, deviceId, kind, baseId, chosen, user);
        return link;
    }

    private async Task ConnectAsync(string host, int port, string password, string deviceId, DeviceKind kind, string baseId,
        Action<string>? chosen, string user)
    {
        var id = await StationErrors.ResolveDeviceAsync(host, port, password, deviceId, kind, user);
        await _client.ConnectAsync(host, port, password, id, baseId, user);
        if (_client.Device?.Kind != kind)
            throw new InvalidDataException(L.F($"Sulla stazione quell'apparato non è un {DeviceCatalog.Info(kind).Title}: rileggi l'elenco."));
        chosen?.Invoke(id);
    }

    public void Send(string name, string? text = null, int value = 0) => _client.Send(name, text, value);
    public void SendAudio(byte[] pcm) => _client.SendAudio(pcm);
    public Task<string?> CatRequestAsync(string command) => _client.CatRequestAsync(command);
    public void Dispose() => _client.Dispose();
}

/// <summary>Audio di una radio che viaggia in rete: il collegamento LAN Icom o una stazione remota.</summary>
public interface IRadioAudioTransport
{
    int AudioSampleRate { get; }
    event Action<byte[]>? RadioAudioReceived;
    void SendRadioAudio(byte[] pcm);
}

/// <summary>
/// La porta seriale di un apparato di una stazione remota (radio Icom o antenna Ultrabeam), vista come se
/// fosse collegata a questo PC. <see cref="Open"/> blocca: va chiamato fuori dall'interfaccia.
/// </summary>
public sealed class RemoteStationTransport : ICivTransport, IRadioAudioTransport
{
    private readonly string _host, _password, _deviceId, _baseId, _user;
    private readonly int _port;
    private readonly DeviceKind _kind;
    private readonly StationClient _client = new();
    private long _noticeNumber;
    private string? _version;

    public RemoteStationTransport(string host, int port, string password, string deviceId, DeviceKind kind, string baseId,
        string user = RemoteProtocol.DefaultUser)
    {
        _user = user;
        _host = host;
        _port = port;
        _password = password;
        _deviceId = deviceId;
        _kind = kind;
        _baseId = baseId;
        _client.SerialReceived += data => DataReceived?.Invoke(data);
        _client.AudioReceived += pcm => RadioAudioReceived?.Invoke(pcm);
        _client.Failed += message => Failed?.Invoke(message);
        _client.StateReceived += state =>
        {
            Role = state.Role;
            if (_version != state.AppVersion)
            {
                _version = state.AppVersion;
                Version?.Invoke(_version);
            }
            if (state.NoticeNumber == _noticeNumber) return;
            _noticeNumber = state.NoticeNumber;
            if (state.Notice.Length > 0) Notice?.Invoke(state.Notice);
        };
    }

    public string Description => L.F($"Stazione {_host}");
    public event Action<byte[]>? DataReceived;
    public event Action<string>? Failed;
    /// <summary>Un avviso della stazione (per esempio perché ha fermato la trasmissione).</summary>
    public event Action<string>? Notice;
    /// <summary>La versione del programma della stazione (vuota se è una versione che non la dice): arriva con il primo stato.</summary>
    public event Action<string>? Version;
    public int AudioSampleRate => MuLaw.SampleRate;
    public event Action<byte[]>? RadioAudioReceived;

    /// <summary>L'apparato aperto sulla stazione.</summary>
    public SharedDeviceInfo? Device => _client.Device;
    /// <summary>«operator», «tune» o «listen»; vuoto con le stazioni che non lo dicono.</summary>
    public string Role { get; private set; } = "";
    /// <summary>Si ha il comando completo: si possono cambiare anche i menu della radio.</summary>
    public bool CanChangeMenus => Role is not ("tune" or "listen");
    /// <summary>Per le prove: la rete cade di colpo.</summary>
    public void Mute() => _client.Muted = true;

    public void Open()
    {
        async Task Connect()
        {
            var id = await StationErrors.ResolveDeviceAsync(_host, _port, _password, _deviceId, _kind, _user);
            await _client.ConnectAsync(_host, _port, _password, id, _baseId, _user);
            if (_client.Device?.Kind != _kind)
                throw new InvalidDataException(L.F($"Sulla stazione quell'apparato non è un {DeviceCatalog.Info(_kind).Title}: rileggi l'elenco."));
        }
        Connect().GetAwaiter().GetResult();
    }

    public void Write(byte[] data) => _client.SendSerial(data);
    public void SendRadioAudio(byte[] pcm) => _client.SendAudio(pcm);
    public void CancelOpen() => _client.Dispose();
    public void Dispose() => _client.Dispose();
}
