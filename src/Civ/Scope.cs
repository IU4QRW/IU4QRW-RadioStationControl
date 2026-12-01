namespace DualRigControl.Civ;

/// <summary>Una riga completa dello spettroscopio.</summary>
public sealed record ScopeLine(int Receiver, int Mode, long StartHz, long EndHz, bool OutOfRange, byte[] Points);

/// <summary>
/// Ricompone i dati dello scope (comando 27 00). Via USB arrivano in 11 parti:
/// la prima con modo e frequenze, le altre con i punti (475 in totale, valori 0…160).
/// </summary>
public sealed class ScopeAssembler
{
    public const int PointCount = 475;
    public const int MaxAmplitude = 160;

    private sealed class Partial
    {
        public int Mode;
        public long Start;
        public long End;
        public int NextDivision;
        public readonly List<byte> Points = new(PointCount);
    }

    private readonly Partial?[] _partial = new Partial?[2];

    public ScopeLine? Feed(ReadOnlySpan<byte> body)
    {
        // 27 00 | principale/secondario | parte | parti totali | dati
        if (body.Length < 5) return null;
        var receiver = body[2] == 0x01 ? 1 : 0;
        var division = CivBcd.FromByte(body[3]);
        var total = CivBcd.FromByte(body[4]);
        var data = body[5..];

        if (division == 1)
        {
            if (data.Length < 12) return null;
            var mode = data[0];
            var first = CivBcd.DecodeFrequency(data.Slice(1, 5));
            var second = CivBcd.DecodeFrequency(data.Slice(6, 5));
            var outOfRange = data[11] != 0;
            // Modi 0 e 2: frequenza centrale e semi-ampiezza. Modi 1 e 3: estremi inferiore e superiore.
            var centered = mode is 0 or 2;
            var partial = new Partial
            {
                Mode = mode,
                Start = centered ? first - second : first,
                End = centered ? first + second : second,
                NextDivision = 2,
            };
            if (data.Length > 12) partial.Points.AddRange(data[12..].ToArray());
            _partial[receiver] = partial;

            if (outOfRange)
            {
                _partial[receiver] = null;
                return new ScopeLine(receiver, mode, partial.Start, partial.End, true, Array.Empty<byte>());
            }
            return total == 1 ? Complete(receiver) : null;
        }

        var current = _partial[receiver];
        if (current == null || division != current.NextDivision || current.Points.Count + data.Length > PointCount)
        {
            _partial[receiver] = null;
            return null;
        }
        current.Points.AddRange(data.ToArray());
        current.NextDivision++;
        return division == total ? Complete(receiver) : null;
    }

    private ScopeLine? Complete(int receiver)
    {
        var p = _partial[receiver];
        _partial[receiver] = null;
        if (p == null || p.Points.Count == 0 || p.End <= p.Start) return null;
        return new ScopeLine(receiver, p.Mode, p.Start, p.End, false, p.Points.ToArray());
    }
}
