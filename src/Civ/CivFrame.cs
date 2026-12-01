namespace DualRigControl.Civ;

/// <summary>Un messaggio CI-V: FE FE destinatario mittente corpo… FD.</summary>
public sealed record CivFrame(byte To, byte From, byte[] Body)
{
    public const byte Preamble = 0xFE;
    public const byte End = 0xFD;
    public const byte Ok = 0xFB;
    public const byte Ng = 0xFA;
    /// <summary>Segnale di collisione sul bus: il messaggio in corso va scartato.</summary>
    public const byte Collision = 0xFC;
    /// <summary>Indirizzo del computer (non E0, usato da molti altri programmi).</summary>
    public const byte DefaultController = 0xF4;

    public bool IsOk => Body.Length == 1 && Body[0] == Ok;
    public bool IsNg => Body.Length == 1 && Body[0] == Ng;

    public byte[] ToBytes() => Build(To, From, Body);

    public static byte[] Build(byte to, byte from, ReadOnlySpan<byte> body)
    {
        var bytes = new byte[body.Length + 5];
        bytes[0] = Preamble;
        bytes[1] = Preamble;
        bytes[2] = to;
        bytes[3] = from;
        body.CopyTo(bytes.AsSpan(4));
        bytes[^1] = End;
        return bytes;
    }

    public bool StartsWith(ReadOnlySpan<byte> prefix) => Body.AsSpan().StartsWith(prefix);
}

/// <summary>Ricompone i messaggi dal flusso di byte della porta seriale.</summary>
public sealed class CivFrameParser
{
    private const int MaxFrame = 2048;
    private readonly List<byte> _buffer = new(256);
    private int _preambles;
    private bool _inFrame;

    public void Feed(ReadOnlySpan<byte> data, Action<CivFrame> onFrame)
    {
        foreach (var b in data)
        {
            if (b == CivFrame.Collision)
            {
                _inFrame = false;
                _buffer.Clear();
                _preambles = 0;
                continue;
            }

            if (b == CivFrame.Preamble)
            {
                // Un FE nel mezzo di un messaggio indica un nuovo inizio (collisione sul bus).
                if (_inFrame) { _inFrame = false; _buffer.Clear(); _preambles = 0; }
                _preambles++;
                continue;
            }

            if (!_inFrame)
            {
                if (_preambles >= 2 && b != CivFrame.End)
                {
                    _inFrame = true;
                    _buffer.Clear();
                    _buffer.Add(b);
                }
                _preambles = 0;
                continue;
            }

            if (b == CivFrame.End)
            {
                if (_buffer.Count >= 3)
                {
                    var body = _buffer.GetRange(2, _buffer.Count - 2).ToArray();
                    onFrame(new CivFrame(_buffer[0], _buffer[1], body));
                }
                _inFrame = false;
                _buffer.Clear();
                continue;
            }

            _buffer.Add(b);
            if (_buffer.Count > MaxFrame) { _inFrame = false; _buffer.Clear(); }
        }
    }
}
