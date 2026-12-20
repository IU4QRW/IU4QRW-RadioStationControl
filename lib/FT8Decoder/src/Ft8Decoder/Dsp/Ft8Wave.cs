using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>
/// Port di lib/ft8/gen_ft8wave.f90 (modalita' complessa) e lib/gfsk_pulse.f90: forma d'onda FT8
/// GFSK di riferimento, usata dalla sottrazione dei segnali (12000 Hz, 1920 campioni/simbolo) e
/// dalla decodifica a8 (200 Hz, 32 campioni/simbolo). Le tabelle (impulso gaussiano, ctab)
/// sono calcolate con le stesse operazioni in singola precisione del Fortran.
/// </summary>
internal static class Ft8Wave
{
    private const int NTAB = 65536;
    private static readonly float TwoPi = 8.0f * MathF.Atan(1.0f);
    private static readonly ConcurrentDictionary<(int nsps, float bt), float[]> Pulses = new();
    private static readonly Lazy<(float[] re, float[] im)> CTab = new(BuildCTab);

    /// <summary>ctab(0:NTAB-1) = cmplx(cos(phi), sin(phi)), phi = i*twopi/NTAB (comune a gen_ft8wave e gen_fst4wave).</summary>
    internal static (float[] Re, float[] Im) PhaseTable => CTab.Value;

    private static (float[], float[]) BuildCTab()
    {
        var re = new float[NTAB];
        var im = new float[NTAB];
        for (int i = 0; i < NTAB; i++)
        {
            float phi = i * TwoPi / NTAB;
            re[i] = MathF.Cos(phi);
            im[i] = MathF.Sin(phi);
        }
        return (re, im);
    }

    /// <summary>gfsk_pulse(b, t).</summary>
    internal static float GfskPulse(float b, float t)
    {
        float pi = 4.0f * MathF.Atan(1.0f);
        float c = pi * MathF.Sqrt(2.0f / MathF.Log(2.0f));
        return 0.5f * (Crt.Erf(c * b * (t + 0.5f)) - Crt.Erf(c * b * (t - 0.5f)));
    }

    internal static float[] Pulse(int nsps, float bt) => Pulses.GetOrAdd((nsps, bt), k =>
    {
        var p = new float[3 * k.nsps];
        for (int i = 1; i <= 3 * k.nsps; i++)
        {
            float tt = (i - 1.5f * k.nsps) / k.nsps;
            p[i - 1] = GfskPulse(k.bt, tt);
        }
        return p;
    });

    /// <summary>
    /// gen_ft8wave(itone, nsym, nsps, bt, fsample, f0, cwave, wave, icmplx=1, nwave).
    /// </summary>
    /// <param name="cwave">2*nwave float interleaved (re, im).</param>
    public static void Generate(ReadOnlySpan<int> itone, int nsym, int nsps, float bt, float fsample, float f0,
        Span<float> cwave, int nwave)
    {
        var (ctRe, ctIm) = CTab.Value;
        float twopi = TwoPi;
        float[] dphi = PhaseSteps(itone, nsym, nsps, bt, fsample, f0);

        cwave[..(2 * nwave)].Clear();
        float phi = 0.0f;
        int k = 0;
        for (int j = nsps; j <= nsps + nwave - 1; j++)
        {
            int i = (int)(phi * (float)NTAB / twopi);
            cwave[2 * k] = ctRe[i];
            cwave[2 * k + 1] = ctIm[i];
            k++;
            phi = (phi + dphi[j]) % twopi;
        }

        // Rampe di inviluppo sul primo e sull'ultimo simbolo
        int nramp = F.NInt(nsps / 8.0f);
        float den = 2.0f * nramp;
        for (int i = 0; i < nramp; i++)
        {
            float w = (1.0f - MathF.Cos(twopi * i / den)) / 2.0f;
            cwave[2 * i] = cwave[2 * i] * w;
            cwave[2 * i + 1] = cwave[2 * i + 1] * w;
        }
        int k1 = nsym * nsps - nramp;   // 0-based
        for (int i = 0; i < nramp; i++)
        {
            float w = (1.0f + MathF.Cos(twopi * i / den)) / 2.0f;
            cwave[2 * (k1 + i)] = cwave[2 * (k1 + i)] * w;
            cwave[2 * (k1 + i) + 1] = cwave[2 * (k1 + i) + 1] * w;
        }
    }

    /// <summary>
    /// gen_ft8wave(..., icmplx=0, ...): forma d'onda reale sin(phi), quella che WSJT-X trasmette
    /// (fsample 48000, nsps 7680).
    /// </summary>
    public static void GenerateReal(ReadOnlySpan<int> itone, int nsym, int nsps, float bt, float fsample, float f0,
        Span<float> wave, int nwave)
    {
        float twopi = TwoPi;
        float[] dphi = PhaseSteps(itone, nsym, nsps, bt, fsample, f0);

        wave[..nwave].Clear();
        float phi = 0.0f;
        int k = 0;
        for (int j = nsps; j <= nsps + nwave - 1; j++)
        {
            wave[k] = MathF.Sin(phi);
            k++;
            phi = (phi + dphi[j]) % twopi;
        }

        int nramp = F.NInt(nsps / 8.0f);
        float den = 2.0f * nramp;
        for (int i = 0; i < nramp; i++) wave[i] = wave[i] * ((1.0f - MathF.Cos(twopi * i / den)) / 2.0f);
        int k1 = nsym * nsps - nramp;   // 0-based
        for (int i = 0; i < nramp; i++) wave[k1 + i] = wave[k1 + i] * ((1.0f + MathF.Cos(twopi * i / den)) / 2.0f);
    }

    /// <summary>Incrementi di fase dphi((nsym+2)*nsps) con i simboli fittizi e lo spostamento f0.</summary>
    private static float[] PhaseSteps(ReadOnlySpan<int> itone, int nsym, int nsps, float bt, float fsample, float f0)
    {
        var pulse = Pulse(nsps, bt);
        float twopi = TwoPi;
        float dt = 1.0f / fsample;
        const float hmod = 1.0f;

        float dphiPeak = twopi * hmod / nsps;
        int nd = (nsym + 2) * nsps;
        float[] dphi = new float[nd];
        int n3 = 3 * nsps;
        for (int j = 1; j <= nsym; j++)
        {
            int ib = (j - 1) * nsps;
            float tone = itone[j - 1];
            for (int m = 0; m < n3; m++) dphi[ib + m] = dphi[ib + m] + dphiPeak * pulse[m] * tone;
        }
        // simboli fittizi all'inizio e alla fine con i toni del primo e dell'ultimo simbolo
        float a1 = dphiPeak * itone[0];
        for (int m = 0; m < 2 * nsps; m++) dphi[m] = dphi[m] + a1 * pulse[nsps + m];
        float az = dphiPeak * itone[nsym - 1];
        for (int m = 0; m < 2 * nsps; m++) dphi[nsym * nsps + m] = dphi[nsym * nsps + m] + az * pulse[m];

        float shift = twopi * f0 * dt;
        for (int m = 0; m < nd; m++) dphi[m] = dphi[m] + shift;
        return dphi;
    }
}
internal static partial class Crt
{
    /// <summary>erff della UCRT (usata da gfortran per ERF in singola precisione).</summary>
    [LibraryImport("ucrtbase", EntryPoint = "erff")]
    [SuppressGCTransition]
    public static partial float Erf(float x);
}
