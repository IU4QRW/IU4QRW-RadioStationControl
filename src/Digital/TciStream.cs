using System.Buffers.Binary;

namespace DualRigControl.Digital;

/// <summary>
/// I blocchi audio di TCI (specifica «TCI Protocol 2.1», struttura Stream): 16 parole da 32 bit e poi i campioni.
/// «length» è il numero di valori (per due canali, il doppio dei campioni di ognuno).
/// </summary>
public static class TciStream
{
    public const int HeaderBytes = 64;
    public const int RxAudio = 1, TxAudio = 2, TxChrono = 3;
    public const int Int16 = 0, Int24 = 1, Int32 = 2, Float32 = 3;

    public readonly record struct Header(int Receiver, int SampleRate, int Format, int Length, int Type, int Channels, int Count);

    public static int BytesPerValue(int format) => format switch { Int16 => 2, Int24 => 3, _ => 4 };

    public static byte[] Build(Header header, ReadOnlySpan<float> values)
    {
        var width = BytesPerValue(header.Format);
        var block = new byte[HeaderBytes + values.Length * width];
        var span = block.AsSpan();
        uint[] words =
        {
            (uint)header.Receiver, (uint)header.SampleRate, (uint)header.Format, 0, 0, (uint)header.Length,
            (uint)header.Type, (uint)header.Channels, (uint)header.Count,
        };
        for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4 * i, 4), words[i]);
        for (var i = 0; i < values.Length; i++)
        {
            var target = span.Slice(HeaderBytes + i * width, width);
            var v = Math.Clamp(values[i], -1f, 1f);
            switch (header.Format)
            {
                case Int16: BinaryPrimitives.WriteInt16LittleEndian(target, (short)(v * 32767)); break;
                case Int24:
                    var s = (int)(v * 8388607);
                    target[0] = (byte)s; target[1] = (byte)(s >> 8); target[2] = (byte)(s >> 16);
                    break;
                case Int32: BinaryPrimitives.WriteInt32LittleEndian(target, (int)(v * 2147483647d)); break;
                default: BinaryPrimitives.WriteSingleLittleEndian(target, v); break;
            }
        }
        return block;
    }

    public static Header? Parse(ReadOnlySpan<byte> block)
    {
        if (block.Length < HeaderBytes) return null;
        var words = new int[9];
        for (var i = 0; i < words.Length; i++) words[i] = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(4 * i, 4)));
        if (words[2] is < 0 or > Float32) return null;
        return new Header(words[0], words[1], words[2], words[5], words[6], words[7], words[8]);
    }

    /// <summary>I valori di un blocco ricevuto, ridotti a mono (media dei canali).</summary>
    public static float[] Mono(ReadOnlySpan<byte> block, Header header)
    {
        var width = BytesPerValue(header.Format);
        var available = (block.Length - HeaderBytes) / width;
        var values = Math.Max(0, Math.Min(header.Length, available));
        var channels = header.Channels == 2 ? 2 : 1;
        var result = new float[values / channels];
        for (var i = 0; i < result.Length; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var source = block.Slice(HeaderBytes + (i * channels + c) * width, width);
                var value = header.Format switch
                {
                    Int16 => BinaryPrimitives.ReadInt16LittleEndian(source) / 32768f,
                    Int24 => ((source[0] << 8 | source[1] << 16 | source[2] << 24) >> 8) / 8388608f,
                    Int32 => BinaryPrimitives.ReadInt32LittleEndian(source) / 2147483648f,
                    _ => BinaryPrimitives.ReadSingleLittleEndian(source),
                };
                sum += float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0;
            }
            result[i] = sum / channels;
        }
        return result;
    }
}
