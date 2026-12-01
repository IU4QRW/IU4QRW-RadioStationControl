using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DualRigControl.Civ;
using DualRigControl.Net;

namespace DualRigControl.Sim;

/// <summary>
/// Finta radio di rete su questo PC, usata solo dalle prove automatiche. Verifica che il programma
/// segua il protocollo come lo abbiamo ricostruito: NON dimostra che una radio vera lo accetti.
/// </summary>
public sealed class FakeLanRadio : IDisposable
{
    private sealed class Port
    {
        public required UdpClient Socket;
        public IPEndPoint? Client;
        public uint ClientId;
        public readonly uint Id = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
        public readonly HashSet<ushort> Seen = new();
        public ushort LastTracked;
    }

    private readonly Port[] _ports;
    private readonly SimulatedRadio _radio;
    private readonly RadioProfile _profile;
    private readonly string _user;
    private readonly string _password;
    private readonly byte[] _token = { 0x11, 0x22, 0x33, 0x44 };
    private readonly byte[] _radioId = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    private readonly object _sendGate = new();
    private byte[] _authId = new byte[6];
    private Timer? _audioTimer;
    private ushort _civSequence = 1;
    private ushort _audioSequence = 1;
    private bool _capabilitiesSent;
    private volatile bool _disposed;

    /// <param name="ownPorts">
    /// Vero: CI-V e audio NON sono le porte successive a quella di controllo e vengono comunicate con il
    /// messaggio di stato. Falso: porte consecutive, nessun messaggio di stato.
    /// </param>
    public FakeLanRadio(RadioProfile profile, string user, string password, bool ownPorts = false)
    {
        _profile = profile;
        _user = user;
        _password = password;
        _announcePorts = ownPorts;
        _ports = BindThree(ownPorts ? new[] { 0, 5, 3 } : new[] { 0, 1, 2 });
        ControlPort = ((IPEndPoint)_ports[0].Socket.Client.LocalEndPoint!).Port;

        _radio = new SimulatedRadio(profile) { SinglePacketScope = true };
        _radio.DataReceived += bytes =>
        {
            var port = _ports[1];
            if (CivOpen) SendTracked(port, IcomPackets.CivData(port.Id, port.ClientId, _civSequence++, bytes));
        };
        _radio.Open();

        foreach (var port in _ports)
            new Thread(() => Receive(port)) { IsBackground = true }.Start();
    }

    public int ControlPort { get; }
    public bool CivOpen { get; private set; }
    public bool Deauthorized { get; private set; }
    public int Disconnects;
    public int AudioBytesReceived;
    public int Repeated;
    public bool DeclaredPortsMatch { get; private set; } = true;

    private readonly bool _announcePorts;

    private int PortNumber(int index) => ((IPEndPoint)_ports[index].Socket.Client.LocalEndPoint!).Port;

    private static Port[] BindThree(int[] offsets)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var first = Random.Shared.Next(41000, 60000);
            var sockets = new List<UdpClient>();
            try
            {
                foreach (var offset in offsets) sockets.Add(new UdpClient(new IPEndPoint(IPAddress.Loopback, first + offset)));
                return sockets.Select(s => new Port { Socket = s }).ToArray();
            }
            catch (SocketException)
            {
                foreach (var socket in sockets) socket.Dispose();
            }
        }
        throw new InvalidOperationException("Nessuna terna di porte libera.");
    }

    private void Send(Port port, byte[] packet)
    {
        if (_disposed || port.Client == null) return;
        try { port.Socket.Send(packet, packet.Length, port.Client); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    private ushort _tracked = 1;

    private void SendTracked(Port port, byte[] packet)
    {
        lock (_sendGate)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), _tracked++);
            Send(port, packet);
        }
    }

    /// <summary>Chiede al programma di rimandare l'ultimo pacchetto numerato del flusso di controllo.</summary>
    public void AskRetransmission()
    {
        var port = _ports[0];
        Send(port, IcomPackets.Header(16, IcomPackets.TypeRetransmit, port.Id, port.ClientId, port.LastTracked));
    }

    private void Receive(Port port)
    {
        while (!_disposed)
        {
            byte[] packet;
            IPEndPoint? from = null;
            try { packet = port.Socket.Receive(ref from); }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            if (!IcomPackets.IsValid(packet)) continue;
            try { Handle(port, packet, from!); }
            catch (ObjectDisposedException) { return; }
        }
    }

    private void Handle(Port port, byte[] packet, IPEndPoint from)
    {
        var index = Array.IndexOf(_ports, port);
        switch (IcomPackets.Type(packet))
        {
            case IcomPackets.TypeAreYouThere:
                port.Client = from;
                port.ClientId = IcomPackets.Sender(packet);
                Send(port, IcomPackets.Header(16, IcomPackets.TypeIAmHere, port.Id, port.ClientId));
                return;
            case IcomPackets.TypeReady:
                Send(port, IcomPackets.Header(16, IcomPackets.TypeReady, port.Id, port.ClientId, 1));
                if (index == 2) _audioTimer ??= new Timer(_ => SendTone(), null, 100, 20);
                return;
            case IcomPackets.TypePing when packet.Length == IcomPackets.PingLength && packet[0x10] == 0:
                var reply = IcomPackets.Header(IcomPackets.PingLength, IcomPackets.TypePing, port.Id, port.ClientId, IcomPackets.Sequence(packet));
                reply[0x10] = 1;
                Array.Copy(packet, 0x11, reply, 0x11, 4);
                Send(port, reply);
                return;
            case IcomPackets.TypeDisconnect:
                Interlocked.Increment(ref Disconnects);
                return;
            case IcomPackets.TypeData:
                var sequence = IcomPackets.Sequence(packet);
                lock (port.Seen)
                {
                    if (!port.Seen.Add(sequence)) Interlocked.Increment(ref Repeated);
                }
                port.LastTracked = sequence;
                if (packet.Length == 16) return;
                if (index == 0) Control(port, packet);
                else if (index == 1) Civ(packet, from);
                else if (IcomPackets.AudioPayload(packet) is { } pcm) Interlocked.Add(ref AudioBytesReceived, pcm.Length);
                return;
        }
    }

    private int _declaredCivPort;

    private void Control(Port port, byte[] packet)
    {
        switch (packet.Length)
        {
            case IcomPackets.LoginLength:
            {
                var accepted = packet.AsSpan(0x40, 16).SequenceEqual(IcomPackets.Passcode(_user)) &&
                               packet.AsSpan(0x50, 16).SequenceEqual(IcomPackets.Passcode(_password));
                var answer = IcomPackets.Header(IcomPackets.LoginReplyLength, IcomPackets.TypeData, port.Id, port.ClientId);
                Array.Copy(packet, 0x1A, answer, 0x1A, 2);
                _token.CopyTo(answer, 0x1C);
                _authId = answer.AsSpan(0x1A, 6).ToArray();
                _capabilitiesSent = false;
                if (!accepted) new byte[] { 0xFF, 0xFF, 0xFF, 0xFE }.CopyTo(answer, 0x30);
                SendTracked(port, answer);
                return;
            }
            case IcomPackets.TokenLength:
            {
                if (!packet.AsSpan(0x1A, 6).SequenceEqual(_authId)) return;
                if (packet[0x15] == 0x01)
                {
                    Deauthorized = true;
                    return;
                }
                var answer = IcomPackets.Header(IcomPackets.TokenLength, IcomPackets.TypeData, port.Id, port.ClientId);
                answer[0x15] = packet[0x15];
                SendTracked(port, answer);
                if (packet[0x15] != 0x05 || _capabilitiesSent) return;
                _capabilitiesSent = true;
                var capabilities = IcomPackets.Header(IcomPackets.CapabilitiesLength, IcomPackets.TypeData, port.Id, port.ClientId);
                _radioId.CopyTo(capabilities, 0x42);
                Encoding.ASCII.GetBytes(_profile.Name).CopyTo(capabilities, 0x52);
                capabilities[0x94] = _profile.DefaultAddress;
                SendTracked(port, capabilities);
                // Come le radio vere: subito dopo annuncia spontaneamente il proprio stato («libera»).
                SendTracked(port, IcomPackets.Header(IcomPackets.StreamLength, IcomPackets.TypeData, port.Id, port.ClientId));
                return;
            }
            case IcomPackets.StreamLength:
            {
                var valid = packet.AsSpan(0x1A, 6).SequenceEqual(_authId) && packet.AsSpan(0x20, 16).SequenceEqual(_radioId) &&
                            Encoding.ASCII.GetString(packet, 0x40, 32).TrimEnd('\0') == _profile.Name;
                _declaredCivPort = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(0x7C));
                if (_announcePorts && valid)
                {
                    var status = IcomPackets.Header(IcomPackets.StatusLength, IcomPackets.TypeData, port.Id, port.ClientId);
                    BinaryPrimitives.WriteUInt16BigEndian(status.AsSpan(0x42), (ushort)PortNumber(1));
                    BinaryPrimitives.WriteUInt16BigEndian(status.AsSpan(0x46), (ushort)PortNumber(2));
                    SendTracked(port, status);
                }
                var answer = IcomPackets.Header(IcomPackets.StreamLength, IcomPackets.TypeData, port.Id, port.ClientId);
                answer[0x60] = (byte)(valid ? 1 : 0);
                SendTracked(port, answer);
                return;
            }
        }
    }

    private void Civ(byte[] packet, IPEndPoint from)
    {
        if (from.Port != _declaredCivPort) DeclaredPortsMatch = false;
        if (packet.Length == 0x16 && packet[0x10] == 0xC0)
        {
            CivOpen = packet[0x15] == 0x05;
            return;
        }
        if (IcomPackets.CivPayload(packet) is { } data) _radio.Write(data);
    }

    private int _tonePhase;

    private void SendTone()
    {
        if (_disposed || !CivOpen) return;
        var pcm = new byte[IcomPackets.AudioFrameBytes];
        for (var i = 0; i < pcm.Length; i += 2)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i), (short)(3000 * Math.Sin(2 * Math.PI * 700 * _tonePhase++ / IcomPackets.SampleRate)));
        var port = _ports[2];
        for (var offset = 0; offset < pcm.Length; offset += IcomPackets.AudioChunkBytes)
        {
            var chunk = pcm.AsSpan(offset, Math.Min(IcomPackets.AudioChunkBytes, pcm.Length - offset));
            SendTracked(port, IcomPackets.Audio(port.Id, port.ClientId, _audioSequence++, chunk));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _audioTimer?.Dispose();
        _radio.Dispose();
        foreach (var port in _ports) port.Socket.Dispose();
    }
}
