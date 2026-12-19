using System.Text;

namespace DualRigControl.Civ;

/// <summary>
/// Contenuto di un canale di memoria della radio (comando 1A 00).
/// Dati dopo l'indirizzo del canale:
///   IC-7300MK2 (45 byte): split | ricezione[14] | trasmissione[14] | nome[16]
///   IC-9700 (64 byte): split | freq[5] modo filtro dati duplex+tono dsql tono[3] tsql[3] dtcs[3]
///                      codice-DV offset[3] UR[8] R1[8] R2[8] | nome[16]
///   IC-705 (111 byte): come il 9700 ma con un secondo blocco di 47 byte per la trasmissione.
///   IC-7760 (25 byte): selezione | freq[5] modo filtro dati+tono tono[3] tsql[3] | nome[10], un solo blocco.
/// </summary>
public sealed record MemoryRecord
{
    public int Group { get; init; }
    public int Channel { get; init; }
    public bool Empty { get; init; }
    /// <summary>Vero se la lunghezza ricevuta è quella prevista: solo allora tutti i campi sono affidabili.</summary>
    public bool Complete { get; init; } = true;
    /// <summary>Primo byte: 0x10 = split attivo, la cifra bassa è la selezione per la scansione.</summary>
    public byte SplitSelect { get; init; }
    public bool Split => (SplitSelect & 0xF0) != 0;
    public long FrequencyHz { get; init; }
    public byte Mode { get; init; }
    public byte Filter { get; init; } = 1;
    /// <summary>Byte (o mezzo byte) del modo dati: 0 spento.</summary>
    public int DataValue { get; init; }
    public bool DataMode => DataValue != 0;
    /// <summary>0 nessuno, 1 TONE, 2 TSQL, 3 DTCS (solo IC-9700).</summary>
    public int ToneType { get; init; }
    public double RepeaterTone { get; init; } = 88.5;
    public double SquelchTone { get; init; } = 88.5;
    /// <summary>0 simplex, 1 DUP-, 2 DUP+.</summary>
    public int Duplex { get; init; }
    public long OffsetHz { get; init; }
    public byte DigitalSquelch { get; init; }
    public byte DtcsPolarity { get; init; }
    public int DtcsCode { get; init; } = 23;
    public byte DvCode { get; init; }
    public string UrCall { get; init; } = "CQCQCQ";
    public string R1Call { get; init; } = "";
    public string R2Call { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Blocco di trasmissione (IC-7300 e IC-705, usato con lo split); null = uguale alla ricezione.</summary>
    public byte[]? TransmitBlock { get; init; }

    private const int SideLength7300 = 14;
    private const int LongSideLength = 47;
    private const int CallLength = 8;

    /// <summary>64 byte per l'IC-9700, 45 per l'IC-7300MK2, 111 per l'IC-705.</summary>
    public static int DataLength(RadioProfile profile) =>
        profile.LongMemory
            ? 1 + LongSideLength * (profile.MemoryHasTransmitSide ? 2 : 1) + profile.MemoryNameLength
            : 1 + (profile.MemorySingleSide ? 1 : 2) * SideLength7300 + profile.MemoryNameLength;

    /// <summary>Indirizzo del canale: [gruppo di 1 o 2 byte] + numero canale in BCD.</summary>
    public static byte[] Address(RadioProfile profile, int group, int channel)
    {
        var number = CivBcd.EncodeLevel(channel);
        return profile.MemoryGroupBytes switch
        {
            1 => new[] { CivBcd.ToByte(group), number[0], number[1] },
            2 => CivBcd.EncodeLevel(group).Concat(number).ToArray(),
            _ => number,
        };
    }

    private static string Text(ReadOnlySpan<byte> raw)
    {
        var text = new StringBuilder(raw.Length);
        foreach (var b in raw) text.Append(b is >= 0x20 and < 0x7F ? (char)b : ' ');
        return text.ToString().Trim();
    }

    private static byte[] Fixed(string value, int length)
    {
        var clean = new string((value ?? "").Where(c => c is >= ' ' and < (char)0x7F).ToArray());
        return Encoding.ASCII.GetBytes(clean.Length > length ? clean[..length] : clean.PadRight(length));
    }

    public static MemoryRecord? Parse(RadioProfile profile, ReadOnlySpan<byte> body)
    {
        // body: 1A 00 [gruppo] canale(2) dati…
        var addressLength = 2 + profile.MemoryGroupBytes;
        if (body.Length < 2 + addressLength + 1 || body[0] != 0x1A || body[1] != 0x00) return null;
        var address = body.Slice(2, addressLength);
        var group = profile.MemoryGroupBytes switch
        {
            1 => CivBcd.FromByte(address[0]),
            2 => CivBcd.DecodeBigEndian(address[..2]),
            _ => 0,
        };
        var channel = CivBcd.DecodeBigEndian(address[^2..]);
        var data = body[(2 + addressLength)..];

        // Canale vuoto: subito dopo l'indirizzo c'è FF.
        if (data[0] == 0xFF) return new MemoryRecord { Group = group, Channel = channel, Empty = true };
        if (data.Length < 8) return null;

        var complete = data.Length == DataLength(profile);
        var record = new MemoryRecord
        {
            Group = group,
            Channel = channel,
            Complete = complete,
            SplitSelect = data[0],
            FrequencyHz = CivBcd.DecodeFrequency(data.Slice(1, 5)),
            Mode = data[6],
            Filter = data[7],
        };
        if (!complete) return record;

        var name = Text(data[^profile.MemoryNameLength..]);
        if (!profile.LongMemory)
        {
            return record with
            {
                DataValue = data[8] >> 4,
                ToneType = data[8] & 0x0F,
                RepeaterTone = CivBcd.DecodeTone(data.Slice(9, 3)),
                SquelchTone = CivBcd.DecodeTone(data.Slice(12, 3)),
                TransmitBlock = profile.MemorySingleSide ? null : data.Slice(1 + SideLength7300, SideLength7300).ToArray(),
                Name = name,
            };
        }

        return record with
        {
            DataValue = data[8],
            Duplex = data[9] >> 4,
            ToneType = data[9] & 0x0F,
            DigitalSquelch = data[10],
            RepeaterTone = CivBcd.DecodeTone(data.Slice(11, 3)),
            SquelchTone = CivBcd.DecodeTone(data.Slice(14, 3)),
            DtcsPolarity = data[17],
            DtcsCode = CivBcd.DecodeDtcs(data.Slice(17, 3)),
            DvCode = data[20],
            OffsetHz = CivBcd.DecodeOffset(data.Slice(21, 3)),
            UrCall = Text(data.Slice(24, CallLength)),
            R1Call = Text(data.Slice(32, CallLength)),
            R2Call = Text(data.Slice(40, CallLength)),
            TransmitBlock = profile.MemoryHasTransmitSide ? data.Slice(1 + LongSideLength, LongSideLength).ToArray() : null,
            Name = name,
        };
    }

    /// <summary>I dati del canale (senza indirizzo), lunghi esattamente <see cref="DataLength"/>.</summary>
    public byte[] Encode(RadioProfile profile)
    {
        var side = new List<byte>();
        side.AddRange(CivBcd.EncodeFrequency(FrequencyHz));
        side.Add(Mode);
        side.Add(Filter);
        if (!profile.LongMemory)
        {
            side.Add((byte)(((DataValue & 0x0F) << 4) | (ToneType & 0x0F)));
            side.AddRange(CivBcd.EncodeTone(RepeaterTone));
            side.AddRange(CivBcd.EncodeTone(SquelchTone));
        }
        else
        {
            side.Add((byte)DataValue);
            side.Add((byte)((Duplex << 4) | (ToneType & 0x0F)));
            side.Add(DigitalSquelch);
            side.AddRange(CivBcd.EncodeTone(RepeaterTone));
            side.AddRange(CivBcd.EncodeTone(SquelchTone));
            side.AddRange(CivBcd.EncodeDtcs(DtcsCode, DtcsPolarity));
            side.Add(DvCode);
            side.AddRange(CivBcd.EncodeOffset(OffsetHz));
            side.AddRange(Fixed(UrCall, CallLength));
            side.AddRange(Fixed(R1Call, CallLength));
            side.AddRange(Fixed(R2Call, CallLength));
        }

        var data = new List<byte> { SplitSelect };
        data.AddRange(side);
        // IC-7300 e IC-705 hanno un secondo blocco per la frequenza di trasmissione.
        if (profile.LongMemory ? profile.MemoryHasTransmitSide : !profile.MemorySingleSide)
            data.AddRange(TransmitBlock != null && TransmitBlock.Length == side.Count ? TransmitBlock : side);
        data.AddRange(Fixed(Name, profile.MemoryNameLength));
        return data.ToArray();
    }

    /// <summary>Messaggio completo di scrittura: 1A 00 indirizzo dati.</summary>
    public byte[] WriteCommand(RadioProfile profile) =>
        new byte[] { 0x1A, 0x00 }.Concat(Address(profile, Group, Channel)).Concat(Encode(profile)).ToArray();

    /// <summary>Messaggio di cancellazione: 1A 00 indirizzo FF.</summary>
    public static byte[] EraseCommand(RadioProfile profile, int group, int channel) =>
        new byte[] { 0x1A, 0x00 }.Concat(Address(profile, group, channel)).Append((byte)0xFF).ToArray();
}
