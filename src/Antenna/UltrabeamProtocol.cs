namespace DualRigControl.Antenna;

public enum AntennaDirection
{
    Normal = 0,
    Reverse = 1,
    Bidirectional = 2,
}

/// <summary>Lo stato inviato dalla centralina. Frequenza 0 = elementi ritirati.</summary>
public sealed record AntennaStatus(byte Sequence, int VersionMajor, int VersionMinor, int FrequencyKHz,
    AntennaDirection Direction, int Flags, bool Moving)
{
    public bool Retracted => FrequencyKHz == 0;
}

/// <summary>
/// Protocollo della centralina Ultrabeam RCU-06.
/// Messaggio: F5 · contenuto · controllo · FA. Contenuto: numero, comando, dati.
/// </summary>
public static class UltrabeamProtocol
{
    public const int BaudRate = 19200;
    public const byte Start = 0xF5, Escape = 0xF6, End = 0xFA;

    public const byte CommandStatus = 1;
    public const byte CommandRetract = 2;
    /// <summary>Con 2 byte: frequenza in kHz. Con 3 byte: frequenza e direzione.</summary>
    public const byte CommandMove = 3;

    /// <summary>I comandi che muovono l'antenna hanno il bit alto acceso nel numero del messaggio.</summary>
    public const byte ActionBit = 0x80;

    /// <summary>Le frequenze dei pulsanti di banda.</summary>
    public static readonly (string Name, int KHz)[] Bands =
    {
        ("40 m", 7050), ("30 m", 10125), ("20 m", 14200), ("17 m", 18100),
        ("15 m", 21200), ("12 m", 24950), ("10 m", 28500), ("6 m", 50100),
    };

    /// <summary>Passo dei due pulsanti di ritocco.</summary>
    public const int ManualStepKHz = 25;

    private static byte Checksum(byte current, byte value) => (byte)((current ^ value) + 1);

    public static byte[] Frame(ReadOnlySpan<byte> payload)
    {
        var frame = new List<byte> { Start };
        byte check = 0x55;
        void Put(byte value)
        {
            if (value is Start or Escape or End)
            {
                frame.Add(Escape);
                frame.Add((byte)(value & 0x7F));
            }
            else frame.Add(value);
        }
        foreach (var value in payload)
        {
            check = Checksum(check, value);
            Put(value);
        }
        Put(check);
        frame.Add(End);
        return frame.ToArray();
    }

    public static byte[] Message(byte sequence, byte command, ReadOnlySpan<byte> data = default)
    {
        var payload = new byte[2 + data.Length];
        payload[0] = sequence;
        payload[1] = command;
        data.CopyTo(payload.AsSpan(2));
        return Frame(payload);
    }

    public static byte[] FrequencyData(int kHz) => new[] { (byte)kHz, (byte)(kHz >> 8) };

    public static byte[] DirectionData(int kHz, AntennaDirection direction) =>
        new[] { (byte)kHz, (byte)(kHz >> 8), (byte)direction };

    /// <summary>Legge lo stato dal contenuto di una risposta (null se troppo corta o non plausibile).</summary>
    public static AntennaStatus? ParseStatus(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 12 || payload[8] > 2) return null;
        return new AntennaStatus(payload[0], payload[3], payload[2], payload[5] | payload[6] << 8,
            (AntennaDirection)payload[8], payload[9] | payload[10] << 8, payload[11] != 0);
    }

    /// <summary>Ricompone i messaggi dai byte ricevuti e scarta quelli con il controllo errato.</summary>
    public sealed class Decoder
    {
        private const int Longest = 512;
        private readonly List<byte> _buffer = new();
        private bool _inside, _escaped;

        public void Feed(ReadOnlySpan<byte> data, Action<byte[]> onPayload)
        {
            foreach (var value in data)
            {
                switch (value)
                {
                    case Start:
                        _buffer.Clear();
                        _inside = true;
                        _escaped = false;
                        break;
                    case Escape:
                        _escaped = true;
                        break;
                    case End:
                        if (_inside && Valid()) onPayload(_buffer.GetRange(0, _buffer.Count - 1).ToArray());
                        _inside = false;
                        break;
                    default:
                        if (!_inside) break;
                        _buffer.Add(_escaped ? (byte)(value | 0x80) : value);
                        _escaped = false;
                        if (_buffer.Count > Longest) _inside = false;
                        break;
                }
            }
        }

        // L'ultimo byte è il controllo: incluso nel calcolo, il risultato deve essere 1.
        private bool Valid()
        {
            byte check = 0x55;
            foreach (var value in _buffer) check = Checksum(check, value);
            return _buffer.Count > 1 && check == 1;
        }
    }
}
