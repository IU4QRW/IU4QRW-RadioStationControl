using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.Antenna;

/// <summary>
/// Una centralina finta: serve per la dimostrazione e le prove, senza muovere nulla.
/// La durata dei movimenti è inventata.
/// </summary>
public sealed class SimulatedUltrabeam : ICivTransport
{
    private readonly UltrabeamProtocol.Decoder _decoder = new();
    private readonly object _gate = new();
    private long _movingUntil;
    private volatile bool _closed;

    public int FrequencyKHz { get; set; } = 14200;
    public AntennaDirection Direction { get; private set; }
    public int MoveMilliseconds { get; set; } = 3000;
    /// <summary>Se vero la centralina non risponde (cavo staccato).</summary>
    public bool Silent { get; set; }
    /// <summary>I comandi di movimento ricevuti (comando seguito dai dati), per le prove.</summary>
    public List<byte[]> Commands { get; } = new();

    public string Description => L.T("Antenna simulata");
    public bool IsMoving => Environment.TickCount64 < Interlocked.Read(ref _movingUntil);

    public event Action<byte[]>? DataReceived;
    public event Action<string>? Failed { add { } remove { } }

    public void Open() { }

    public void Write(byte[] data)
    {
        if (_closed || Silent) return;
        var replies = new List<byte[]>();
        lock (_gate) _decoder.Feed(data, payload => replies.Add(Answer(payload)));
        foreach (var reply in replies)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (!_closed) DataReceived?.Invoke(reply);
            });
    }

    private byte[] Answer(byte[] payload)
    {
        var command = payload.Length > 1 ? payload[1] : (byte)0;
        if (command != UltrabeamProtocol.CommandStatus)
        {
            // Una ripetizione dello stesso messaggio non conta due volte.
            lock (Commands)
                if (payload[0] != _lastAction) Commands.Add(payload[1..]);
            _lastAction = payload[0];
            if (command == UltrabeamProtocol.CommandRetract) Move(0, Direction);
            else if (command == UltrabeamProtocol.CommandMove && payload.Length >= 4)
                Move(payload[2] | payload[3] << 8, payload.Length > 4 ? (AntennaDirection)payload[4] : Direction);
            return UltrabeamProtocol.Frame(new byte[] { payload[0], 0 });
        }
        var status = new byte[12];
        status[0] = payload[0];
        status[2] = 2;
        status[3] = 1;
        status[5] = (byte)FrequencyKHz;
        status[6] = (byte)(FrequencyKHz >> 8);
        status[8] = (byte)Direction;
        status[11] = (byte)(IsMoving ? 1 : 0);
        return UltrabeamProtocol.Frame(status);
    }

    private int _lastAction = -1;

    private void Move(int kHz, AntennaDirection direction)
    {
        if (kHz == FrequencyKHz && direction == Direction) return;
        FrequencyKHz = kHz;
        Direction = direction;
        Interlocked.Exchange(ref _movingUntil, Environment.TickCount64 + MoveMilliseconds);
    }

    public void Dispose() => _closed = true;
}
