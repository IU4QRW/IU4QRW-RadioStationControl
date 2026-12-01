using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>Il collegamento della stazione base a un apparato di una stazione.</summary>
public sealed class StationClient : IDisposable
{
    private const int ConnectTimeoutMs = 10_000;
    private const int AliveEveryMs = 300;
    private const int SilenceLimitMs = 5000;
    private const int CatTimeoutMs = 2000;
    private const int SerialChunk = 4096;

    private readonly CancellationTokenSource _cancel = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string?>> _catPending = new();
    private TcpClient? _tcp;
    private FrameSender? _sender;
    private Timer? _alive;
    private long _heard;
    private volatile bool _closed;
    private int _failed;
    private int _catId;

    public event Action<StationState>? StateReceived;
    /// <summary>Audio della radio (PCM 16 kHz).</summary>
    public event Action<byte[]>? AudioReceived;
    /// <summary>Byte della porta seriale dell'apparato.</summary>
    public event Action<byte[]>? SerialReceived;
    public event Action<string>? Failed;

    /// <summary>L'apparato aperto.</summary>
    public SharedDeviceInfo? Device { get; private set; }

    /// <summary>Per le prove: smette di inviare segnali di vita, come una rete caduta.</summary>
    public bool Muted { get; set; }

    private async Task<(Stream Stream, OpenReply Reply)> OpenAsync(string host, int port, string password, OpenRequest request,
        string user, CancellationToken cancel)
    {
        _tcp = new TcpClient { NoDelay = true };
        await _tcp.ConnectAsync(host, port, cancel);
        var stream = _tcp.GetStream();
        await RemoteProtocol.LoginAsync(stream, user, password, cancel);
        await stream.WriteAsync(RemoteProtocol.Frame(FrameType.Open, RemoteProtocol.Json(request)), cancel);
        var (type, body) = await RemoteProtocol.ReadFrameAsync(stream, cancel);
        var reply = type == FrameType.Opened ? RemoteProtocol.FromJson<OpenReply>(body) : null;
        if (reply == null) throw new InvalidDataException(L.T("La stazione ha risposto in modo inatteso."));
        if (!reply.Ok) throw new InvalidDataException(reply.Error);
        return (stream, reply);
    }

    /// <summary>L'elenco degli apparati condivisi da una stazione.</summary>
    public static async Task<List<SharedDeviceInfo>> ListAsync(string host, int port, string password,
        string user = RemoteProtocol.DefaultUser)
    {
        using var client = new StationClient();
        using var limit = new CancellationTokenSource(ConnectTimeoutMs);
        var (_, reply) = await client.OpenAsync(host, port, password, new OpenRequest("", ""), user, limit.Token);
        return reply.Devices ?? new();
    }

    public async Task ConnectAsync(string host, int port, string password, string deviceId, string baseId = "",
        string user = RemoteProtocol.DefaultUser)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        limit.CancelAfter(ConnectTimeoutMs);
        var (stream, reply) = await OpenAsync(host, port, password, new OpenRequest(deviceId, baseId), user, limit.Token);
        if (_closed) throw new OperationCanceledException();
        Device = reply.Device;
        _sender = new FrameSender(stream, () => Fail(L.T("Collegamento con la stazione interrotto.")));
        _heard = Environment.TickCount64;
        _alive = new Timer(_ =>
        {
            if (_closed) return;
            if (!Muted) _sender.Send(FrameType.Alive, ReadOnlySpan<byte>.Empty);
            if (Environment.TickCount64 - Interlocked.Read(ref _heard) > SilenceLimitMs)
                Fail(L.T("La stazione remota non risponde più (rete o VPN)."));
        }, null, AliveEveryMs, AliveEveryMs);
        _ = ReceiveAsync(stream);
    }

    private async Task ReceiveAsync(Stream stream)
    {
        try
        {
            while (!_cancel.IsCancellationRequested)
            {
                var (type, body) = await RemoteProtocol.ReadFrameAsync(stream, _cancel.Token);
                Interlocked.Exchange(ref _heard, Environment.TickCount64);
                switch (type)
                {
                    case FrameType.State when RemoteProtocol.FromJson<StationState>(body) is { } state:
                        StateReceived?.Invoke(state);
                        break;
                    case FrameType.Audio:
                        AudioReceived?.Invoke(MuLaw.Expand(body));
                        break;
                    case FrameType.Serial:
                        SerialReceived?.Invoke(body);
                        break;
                    case FrameType.CatReply when RemoteProtocol.FromJson<CatMessageFrame>(body) is { } reply:
                        if (_catPending.TryRemove(reply.Id, out var waiting)) waiting.TrySetResult(reply.Text);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException
                                       or InvalidDataException or System.Text.Json.JsonException)
        {
            Fail(L.T("Collegamento con la stazione interrotto."));
        }
    }

    private void Fail(string message)
    {
        if (!_closed && Interlocked.Exchange(ref _failed, 1) == 0) Failed?.Invoke(message);
    }

    private bool CanSend => !_closed && !Muted;

    public void Send(string name, string? text = null, int value = 0)
    {
        if (CanSend) _sender?.Send(FrameType.Command, RemoteProtocol.Json(new StationCommand(name, text, value)));
    }

    public void SendAudio(byte[] pcm)
    {
        if (CanSend) _sender?.Send(FrameType.Audio, MuLaw.Compress(pcm));
    }

    public void SendSerial(byte[] data)
    {
        if (!CanSend || _sender == null) return;
        for (var offset = 0; offset < data.Length; offset += SerialChunk)
            _sender.Send(FrameType.Serial, data.AsSpan(offset, Math.Min(SerialChunk, data.Length - offset)));
    }

    /// <summary>Passa un comando di un programma alla radio della stazione. Null se non arriva risposta.</summary>
    public async Task<string?> CatRequestAsync(string command)
    {
        if (!CanSend || _sender == null) return null;
        var id = Interlocked.Increment(ref _catId);
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _catPending[id] = done;
        _sender.Send(FrameType.CatRequest, RemoteProtocol.Json(new CatMessageFrame(id, command)));
        var finished = await Task.WhenAny(done.Task, Task.Delay(CatTimeoutMs));
        _catPending.TryRemove(id, out _);
        return finished == done.Task ? done.Task.Result : null;
    }

    public void Dispose()
    {
        if (_closed) return;
        // Prima di chiudere: si ferma ciò che questo collegamento aveva avviato, senza fermare il lavoro di un altro
        // (la stazione lo fa comunque se il collegamento cade).
        Send("release");
        _sender?.Flush(300);
        _closed = true;
        _alive?.Dispose();
        _cancel.Cancel();
        _sender?.Dispose();
        _tcp?.Close();
        foreach (var waiting in _catPending.Values) waiting.TrySetResult(null);
    }
}
