using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace Ft8Decoder;

/// <summary>Lettura minima di WAV PCM 16 bit mono 12000 Hz (formato salvato da WSJT-X).</summary>
public static partial class WavFile
{
    public static short[] ReadPcm16Mono12k(string path)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 12 || data[0] != 'R' || data[1] != 'I' || data[8] != 'W')
            throw new InvalidDataException($"{path}: non e' un file RIFF/WAVE");

        int pos = 12, channels = 0, rate = 0, bits = 0;
        while (pos + 8 <= data.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(data, pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4));
            var body = data.AsSpan(pos + 8, Math.Min(size, data.Length - pos - 8));
            if (id == "fmt ")
            {
                int format = BinaryPrimitives.ReadInt16LittleEndian(body);
                channels = BinaryPrimitives.ReadInt16LittleEndian(body[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                bits = BinaryPrimitives.ReadInt16LittleEndian(body[14..]);
                if (format != 1) throw new InvalidDataException($"{path}: solo PCM (format={format})");
            }
            else if (id == "data")
            {
                if (channels != 1 || rate != 12000 || bits != 16)
                    throw new InvalidDataException($"{path}: richiesto mono 16 bit 12000 Hz (trovato {channels} ch, {rate} Hz, {bits} bit)");
                var samples = new short[body.Length / 2];
                for (int i = 0; i < samples.Length; i++)
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(body[(2 * i)..]);
                return samples;
            }
            pos += 8 + size + (size & 1);
        }
        throw new InvalidDataException($"{path}: chunk 'data' non trovato");
    }

    /// <summary>Scrive un WAV PCM 16 bit mono.</summary>
    public static void WritePcm16Mono(string path, ReadOnlySpan<short> samples, int sampleRate = 12000)
    {
        using var w = new BinaryWriter(File.Create(path));
        int bytes = samples.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(sampleRate); w.Write(2 * sampleRate); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(bytes);
        foreach (short s in samples) w.Write(s);
    }

    /// <summary>Ricava hhmmss dal nome file come fa jt9 (es. 231215_134500.wav -> 134500).</summary>
    public static int UtcFromFileName(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        var m = UtcRegex().Match(name);
        if (m.Success) return int.Parse(m.Groups[1].Value);
        // periodi da 60 s in su (Q65, JT65...): WSJT-X scrive aammgg_hhmm
        m = UtcHhmmRegex().Match(name);
        return m.Success ? 100 * int.Parse(m.Groups[1].Value) : 0;
    }

    [GeneratedRegex(@"(\d{6})$")]
    private static partial Regex UtcRegex();

    [GeneratedRegex(@"_(\d{4})$")]
    private static partial Regex UtcHhmmRegex();
}
