namespace DualRigControl.Audio;

/// <summary>Cambio di frequenza di campionamento per audio mono, con interpolazione lineare continua fra i blocchi.</summary>
public sealed class Resampler
{
    private readonly int _from, _to;
    private double _position = 1;
    private float _previous;

    public Resampler(int from, int to) => (_from, _to) = (from, to);

    public bool Matches(int from, int to) => _from == from && _to == to;

    public float[] Process(ReadOnlySpan<float> input)
    {
        if (_from == _to || input.Length == 0) return input.ToArray();
        var step = (double)_from / _to;
        var count = input.Length;
        var output = new List<float>((int)(count / step) + 2);
        // La posizione 0 è l'ultimo campione del blocco precedente, 1 il primo di questo.
        while (_position <= count)
        {
            var i = (int)_position;
            var part = (float)(_position - i);
            var a = i == 0 ? _previous : input[i - 1];
            output.Add(part <= 0 ? a : a * (1 - part) + input[i] * part);
            _position += step;
        }
        _previous = input[count - 1];
        _position -= count;
        return output.ToArray();
    }

    public static float[] FromPcm16(ReadOnlySpan<byte> pcm)
    {
        var result = new float[pcm.Length / 2];
        for (var i = 0; i < result.Length; i++) result[i] = (short)(pcm[2 * i] | pcm[2 * i + 1] << 8) / 32768f;
        return result;
    }

    public static byte[] ToPcm16(ReadOnlySpan<float> samples)
    {
        var result = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = (short)Math.Clamp(MathF.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
            result[2 * i] = (byte)value;
            result[2 * i + 1] = (byte)(value >> 8);
        }
        return result;
    }
}
