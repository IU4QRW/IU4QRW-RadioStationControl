using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>
/// Port di lib/ft8/ft8_downsample.f90: porta f0 in banda base e decima a 200 Hz
/// (32 campioni per simbolo, 3200 campioni complessi). La FFT lunga (192000 punti) si
/// ricalcola solo quando i dati cambiano (newdat). Non thread-safe.
/// </summary>
internal sealed class Ft8Downsampler : IDisposable
{
    public const int NMAX = 15 * 12000, NSPS = 1920, NFFT1 = 192000, NFFT2 = 3200;

    private static readonly float[] Taper = BuildTaper();
    private readonly FftwR2C _big = new(NFFT1);
    private readonly FftwC2C _c1 = new(NFFT2, +1);
    private readonly float[] _tmp = new float[2 * NFFT2];

    private static float[] BuildTaper()
    {
        var t = new float[101];
        float pi = 4.0f * MathF.Atan(1.0f);
        for (int i = 0; i <= 100; i++) t[i] = 0.5f * (1.0f + MathF.Cos(i * pi / 100));
        return t;
    }

    /// <summary>
    /// Se impostato, la FFT lunga viene letta da questa istanza (gia' calcolata con
    /// <see cref="ComputeSpectrum"/>) e newdat viene ignorato: serve a piu' thread che
    /// demodulano candidati diversi della stessa passata.
    /// </summary>
    internal Ft8Downsampler? Source { get; set; }

    /// <summary>Calcola la FFT lunga di dd (equivale a una chiamata con newdat = true).</summary>
    public void ComputeSpectrum(ReadOnlySpan<float> dd)
    {
        var cx = _big.Data;
        dd[..NMAX].CopyTo(cx);
        cx[NMAX..].Clear();
        _big.Execute();
    }

    /// <summary>Uscita dell'ultima chiamata: c1(0:3199) interleaved (re, im).</summary>
    public ReadOnlySpan<float> Output => _c1.Data;

    /// <summary>ft8_downsample(dd, newdat, f0, c1).</summary>
    public void Downsample(ReadOnlySpan<float> dd, ref bool newdat, float f0)
    {
        Span<float> cx;
        if (Source != null)
        {
            cx = Source._big.Data;
            newdat = false;
        }
        else
        {
            cx = _big.Data;
            if (newdat)
            {
                ComputeSpectrum(dd);
                newdat = false;
            }
        }
        float df = 12000.0f / NFFT1;
        float baud = 12000.0f / NSPS;
        int i0 = F.NInt(f0 / df);
        float ft = f0 + 8.5f * baud;
        int it = Math.Min(F.NInt(ft / df), NFFT1 / 2);
        float fb = f0 - 1.5f * baud;
        int ib = Math.Max(1, F.NInt(fb / df));

        var c1 = _tmp;
        Array.Clear(c1);
        int k = 0;
        for (int i = ib; i <= it; i++)
        {
            c1[2 * k] = cx[2 * i];
            c1[2 * k + 1] = cx[2 * i + 1];
            k++;
        }
        for (int j = 0; j <= 100; j++)
        {
            float t = Taper[100 - j];
            c1[2 * j] *= t; c1[2 * j + 1] *= t;
        }
        for (int j = 0; j <= 100; j++)
        {
            int q = k - 1 - 100 + j;
            float t = Taper[j];
            c1[2 * q] *= t; c1[2 * q + 1] *= t;
        }
        // c1 = cshift(c1, i0-ib)
        int sh = ((i0 - ib) % NFFT2 + NFFT2) % NFFT2;
        var o = _c1.Data;
        for (int j = 0; j < NFFT2; j++)
        {
            int src = j + sh; if (src >= NFFT2) src -= NFFT2;
            o[2 * j] = c1[2 * src];
            o[2 * j + 1] = c1[2 * src + 1];
        }
        _c1.Execute();
        float fac = 1.0f / MathF.Sqrt((float)NFFT1 * NFFT2);
        for (int j = 0; j < 2 * NFFT2; j++) o[j] = fac * o[j];
    }

    public void Dispose()
    {
        _big.Dispose();
        _c1.Dispose();
    }
}
