using System.Buffers.Binary;

namespace DualRigControl.Remote;

/// <summary>Audio inventato per la radio simulata: un fruscio e due toni, per vedere e sentire che l'audio passa.</summary>
public sealed class DemoAudio : IDisposable
{
    private const int BlockSamples = MuLaw.SampleRate / 50;
    private readonly Action<byte[]> _send;
    private readonly Random _random = new(14200);
    private readonly Timer _timer;
    private long _sample;
    private readonly long _start = Environment.TickCount64;
    private long _sentBlocks;
    private int _busy;

    public DemoAudio(Action<byte[]> send)
    {
        _send = send;
        _timer = new Timer(_ => Tick(), null, 20, 20);
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            // I timer di Windows non sono puntuali: si mandano i blocchi in base al tempo trascorso.
            var due = (Environment.TickCount64 - _start) / 20;
            if (due - _sentBlocks > 5) _sentBlocks = due - 5;
            for (; _sentBlocks < due; _sentBlocks++) _send(Block());
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private byte[] Block()
    {
        var pcm = new byte[BlockSamples * 2];
        for (var i = 0; i < BlockSamples; i++, _sample++)
        {
            var time = _sample / (double)MuLaw.SampleRate;
            var keyed = (long)(time * 6) % 7 < 4 ? 1.0 : 0.0;
            var value = (_random.NextDouble() - 0.5) * 900 +
                        Math.Sin(2 * Math.PI * 700 * time) * 1800 * keyed +
                        // Un tono che oscilla lentamente fra 1250 e 1750 Hz.
                        Math.Sin(2 * Math.PI * (1500 * time - 250 * Math.Cos(time))) * 500;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)value);
        }
        return pcm;
    }

    public void Dispose() => _timer.Dispose();
}
