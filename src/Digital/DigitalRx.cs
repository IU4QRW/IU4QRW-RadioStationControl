using DualRigControl.Audio;

namespace DualRigControl.Digital;

/// <summary>
/// L'audio che la radio manda al PC (16 bit mono, a una frequenza qualunque) portato a 12000 Hz per i decoder FT8 e FT4,
/// con l'ora UTC del primo campione di ogni blocco. L'ora non è quella di consegna del blocco (che ha un ritardo
/// variabile): si contano i campioni e l'origine si stima come il minimo del ritardo sugli ultimi 10 s, così le ore
/// sono stabili e seguono la deriva dell'orologio della scheda audio.
/// </summary>
public sealed class DigitalRx
{
    public const int SampleRate = 12000;
    private const double WindowSeconds = 5;
    /// <summary>Oltre questo scarto (s) il flusso si è fermato e ripartito: l'origine si ristima subito.</summary>
    private const double StallSeconds = 1.0;

    private readonly object _gate = new();
    private Resampler? _resampler;
    private int _rate;
    private long _count;
    private bool _started;
    private double _originSeconds, _bucketMin, _previousMin, _bucketStart;

    /// <summary>Campioni a 12000 Hz e ora UTC del primo.</summary>
    public event Action<short[], DateTime>? Samples;

    /// <summary>Il picco dell'ultimo blocco, da 0 a 100.</summary>
    public int Peak { get; private set; }

    /// <summary>Ricomincia da capo (cambio di radio o di modo).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _started = false;
            _count = 0;
            _resampler = null;
            Peak = 0;
        }
    }

    /// <summary>Un blocco di audio; <paramref name="nowUtc"/> è l'istante in cui è arrivato.</summary>
    public void Feed(byte[] pcm, int rate, DateTime nowUtc)
    {
        if (rate <= 0 || pcm.Length < 2) return;
        short[] block;
        DateTime first;
        lock (_gate)
        {
            if (_resampler == null || _rate != rate)
            {
                _resampler = new Resampler(rate, SampleRate);
                _rate = rate;
            }
            var mono = _resampler.Process(Resampler.FromPcm16(pcm));
            if (mono.Length == 0) return;
            block = new short[mono.Length];
            var peak = 0f;
            for (var i = 0; i < mono.Length; i++)
            {
                peak = Math.Max(peak, Math.Abs(mono[i]));
                block[i] = (short)Math.Clamp(MathF.Round(mono[i] * 32767f), short.MinValue, short.MaxValue);
            }
            Peak = (int)Math.Min(100, peak * 100);

            var now = (nowUtc - DateTime.UnixEpoch).TotalSeconds;
            var estimate = now - (_count + block.Length) / (double)SampleRate;
            if (!_started)
            {
                (_started, _originSeconds, _bucketMin, _previousMin, _bucketStart) = (true, estimate, estimate, estimate, now);
            }
            else
            {
                if (now - _bucketStart >= WindowSeconds)
                {
                    _previousMin = _bucketMin;
                    _bucketMin = estimate;
                    _bucketStart = now;
                }
                else _bucketMin = Math.Min(_bucketMin, estimate);
                // Un salto in avanti grande: il flusso si è fermato (campioni persi), si riparte dall'ora nuova.
                if (estimate - _originSeconds > StallSeconds) (_bucketMin, _previousMin) = (estimate, estimate);
                _originSeconds = Math.Min(_bucketMin, _previousMin);
            }
            first = DateTime.UnixEpoch.AddSeconds(_originSeconds + _count / (double)SampleRate);
            _count += block.Length;
        }
        Samples?.Invoke(block, first);
    }
}
