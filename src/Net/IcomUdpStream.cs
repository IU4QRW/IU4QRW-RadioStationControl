using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DualRigControl.Localization;

namespace DualRigControl.Net;

/// <summary>
/// Uno dei tre flussi UDP verso la radio: presentazione, segnali di vita, ritrasmissione dei
/// pacchetti persi e chiusura. I pacchetti con dati passano al livello superiore.
/// </summary>
public sealed class IcomUdpStream : IDisposable
{
    private const int History = 600;
    private const int IdleIntervalMs = 100;
    private const int PingIntervalMs = 500;

    private readonly Socket _socket;
    private readonly object _sendGate = new();
    private readonly Dictionary<ushort, byte[]> _sent = new();
    private readonly Queue<ushort> _order = new();
    private readonly ManualResetEventSlim _here = new(false);
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _receiver;
    private Timer? _timer;
    private ushort _sequence = 1;
    private ushort _pingSequence;
    private long _lastTracked;
    private long _lastPing;
    private int _ticking;
    private volatile bool _closed;

    public IcomUdpStream(string name)
    {
        Name = name;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            ReceiveBufferSize = 1 << 20,
        };
        // Porta locale libera, scelta da Windows: due radio non si pestano i piedi.
        _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        LocalId = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
    }

    public string Name { get; }
    public uint LocalId { get; }
    public uint RemoteId { get; private set; }
    public int LocalPort => ((IPEndPoint)_socket.LocalEndPoint!).Port;
    public long LastReceived { get; private set; } = Environment.TickCount64;

    public event Action<byte[]>? Received;
    public event Action? ClosedByRadio;

    /// <summary>Presentazione con la radio: «ci sei?» → «eccomi» → «pronto» → «pronto».</summary>
    public void Open(IPEndPoint radio, int timeoutMs, CancellationToken cancel)
    {
        // Connect fa accettare solo i pacchetti della radio.
        _socket.Connect(radio);
        _receiver = new Thread(ReceiveLoop) { IsBackground = true, Name = L.T("Rete ") + Name };
        _receiver.Start();

        Repeat(() => Send(IcomPackets.Header(16, IcomPackets.TypeAreYouThere, LocalId, 0)), _here, timeoutMs, radio, cancel);
        Repeat(() => Send(IcomPackets.Header(16, IcomPackets.TypeReady, LocalId, RemoteId, 1)), _ready, timeoutMs, radio, cancel);

        _timer = new Timer(_ => Tick(), null, IdleIntervalMs, IdleIntervalMs / 2);
    }

    private void Repeat(Action send, ManualResetEventSlim answer, int timeoutMs, IPEndPoint radio, CancellationToken cancel)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            send();
            if (answer.Wait(300, cancel)) return;
        }
        throw new TimeoutException(
            L.F($"La radio non risponde sulla porta {radio.Port} ({Name}). Controlla IP e porte nel menu Network della radio."));
    }

    private void Tick()
    {
        if (_closed || Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var now = Environment.TickCount64;
            if (now - _lastTracked >= IdleIntervalMs)
                SendTracked(IcomPackets.Header(16, IcomPackets.TypeData, LocalId, RemoteId));
            if (now - _lastPing >= PingIntervalMs)
            {
                _lastPing = now;
                var ping = IcomPackets.Header(IcomPackets.PingLength, IcomPackets.TypePing, LocalId, RemoteId, _pingSequence++);
                BinaryPrimitives.WriteUInt32LittleEndian(ping.AsSpan(0x11), (uint)now);
                Send(ping);
            }
        }
        finally { Interlocked.Exchange(ref _ticking, 0); }
    }

    public void Send(byte[] packet)
    {
        if (_closed) return;
        try { _socket.Send(packet); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    /// <summary>Invia un pacchetto numerato, conservato per un'eventuale ritrasmissione.</summary>
    public void SendTracked(byte[] packet)
    {
        lock (_sendGate)
        {
            var sequence = _sequence++;
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), sequence);
            _sent[sequence] = packet;
            _order.Enqueue(sequence);
            while (_order.Count > History) _sent.Remove(_order.Dequeue());
            _lastTracked = Environment.TickCount64;
            Send(packet);
        }
    }

    private void Resend(ushort sequence)
    {
        lock (_sendGate)
        {
            // Se non è più in memoria si manda un pacchetto vuoto con quel numero.
            Send(_sent.TryGetValue(sequence, out var packet)
                ? packet
                : IcomPackets.Header(16, IcomPackets.TypeData, LocalId, RemoteId, sequence));
        }
    }

    private void ReceiveLoop()
    {
        var buffer = new byte[4096];
        while (!_closed)
        {
            int length;
            try { length = _socket.Receive(buffer); }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.TimedOut or SocketError.MessageSize)
            {
                // «Connection reset» in UDP: la porta della radio non è (ancora) aperta.
                Thread.Sleep(20);
                continue;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }

            var packet = buffer.AsSpan(0, length).ToArray();
            if (!IcomPackets.IsValid(packet)) continue;
            LastReceived = Environment.TickCount64;
            Handle(packet);
        }
    }

    private void Handle(byte[] packet)
    {
        switch (IcomPackets.Type(packet))
        {
            case IcomPackets.TypeIAmHere when packet.Length == 16:
                RemoteId = IcomPackets.Sender(packet);
                _here.Set();
                return;
            case IcomPackets.TypeReady when packet.Length == 16:
                _ready.Set();
                return;
            case IcomPackets.TypePing when packet.Length == IcomPackets.PingLength:
                if (packet[0x10] == 0x00)
                {
                    // La radio ci controlla: si risponde con lo stesso numero e gli stessi dati.
                    var reply = IcomPackets.Header(IcomPackets.PingLength, IcomPackets.TypePing, LocalId, RemoteId, IcomPackets.Sequence(packet));
                    reply[0x10] = 0x01;
                    Array.Copy(packet, 0x11, reply, 0x11, 4);
                    Send(reply);
                }
                return;
            case IcomPackets.TypeRetransmit:
                if (packet.Length == 16) Resend(IcomPackets.Sequence(packet));
                else
                    for (var i = 16; i + 3 < packet.Length; i += 4)
                    {
                        var first = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(i));
                        var last = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(i + 2));
                        for (var s = (int)first; s <= last && s - first < 50; s++) Resend((ushort)s);
                    }
                return;
            case IcomPackets.TypeDisconnect:
                ClosedByRadio?.Invoke();
                return;
            case IcomPackets.TypeData when packet.Length > 16:
                Received?.Invoke(packet);
                return;
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _timer?.Dispose();
        if (RemoteId != 0)
        {
            var bye = IcomPackets.Header(16, IcomPackets.TypeDisconnect, LocalId, RemoteId);
            Send(bye);
            Send(bye);
        }
        _closed = true;
        _socket.Dispose();
        _receiver?.Join(500);
    }
}
