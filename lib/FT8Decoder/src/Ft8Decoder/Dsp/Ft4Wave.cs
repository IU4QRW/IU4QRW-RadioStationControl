namespace Ft8Decoder.Dsp;

/// <summary>
/// Port di lib/ft4/gen_ft4wave.f90: forma d'onda FT4 GFSK (BT = 1, indice 1) di (nsym+2)*nsps
/// campioni, con un simbolo di rampa all'inizio e uno alla fine. Complessa (cos, sin) per la
/// sottrazione a 12000 Hz, reale sin(phi) per la trasmissione a 48000 Hz.
/// </summary>
internal static class Ft4Wave
{
    private static readonly float TwoPi = 8.0f * MathF.Atan(1.0f);

    /// <summary>gen_ft4wave(..., icmplx=1): cwave interleaved (re, im), 2*nwave float.</summary>
    public static void Generate(ReadOnlySpan<int> itone, int nsym, int nsps, float fsample, float f0, Span<float> cwave, int nwave)
    {
        float[] dphi = PhaseSteps(itone, nsym, nsps, fsample, f0);
        float twopi = TwoPi;
        cwave[..(2 * nwave)].Clear();
        float phi = 0.0f;
        int n = (nsym + 2) * nsps;
        for (int j = 0; j < n; j++)
        {
            cwave[2 * j] = MathF.Cos(phi);
            cwave[2 * j + 1] = MathF.Sin(phi);
            phi = (phi + dphi[j]) % twopi;
        }
        float den = 2.0f * nsps;
        int k1 = (nsym + 1) * nsps;
        for (int i = 0; i < nsps; i++)
        {
            float w = (1.0f - MathF.Cos(twopi * i / den)) / 2.0f;
            cwave[2 * i] = cwave[2 * i] * w;
            cwave[2 * i + 1] = cwave[2 * i + 1] * w;
            float w2 = (1.0f + MathF.Cos(twopi * i / den)) / 2.0f;
            cwave[2 * (k1 + i)] = cwave[2 * (k1 + i)] * w2;
            cwave[2 * (k1 + i) + 1] = cwave[2 * (k1 + i) + 1] * w2;
        }
    }

    /// <summary>gen_ft4wave(..., icmplx=0): forma d'onda reale trasmessa da WSJT-X (48000 Hz, nsps 2304).</summary>
    public static void GenerateReal(ReadOnlySpan<int> itone, int nsym, int nsps, float fsample, float f0, Span<float> wave, int nwave)
    {
        float[] dphi = PhaseSteps(itone, nsym, nsps, fsample, f0);
        float twopi = TwoPi;
        wave[..nwave].Clear();
        float phi = 0.0f;
        int n = (nsym + 2) * nsps;
        for (int j = 0; j < n; j++)
        {
            wave[j] = MathF.Sin(phi);
            phi = (phi + dphi[j]) % twopi;
        }
        float den = 2.0f * nsps;
        int k1 = (nsym + 1) * nsps;
        for (int i = 0; i < nsps; i++)
        {
            wave[i] = wave[i] * ((1.0f - MathF.Cos(twopi * i / den)) / 2.0f);
            wave[k1 + i] = wave[k1 + i] * ((1.0f + MathF.Cos(twopi * i / den)) / 2.0f);
        }
    }

    private static float[] PhaseSteps(ReadOnlySpan<int> itone, int nsym, int nsps, float fsample, float f0)
    {
        var pulse = Ft8Wave.Pulse(nsps, 1.0f);
        float twopi = TwoPi;
        float dt = 1.0f / fsample;
        const float hmod = 1.0f;
        float dphiPeak = twopi * hmod / nsps;
        int nd = (nsym + 2) * nsps;
        var dphi = new float[nd];
        int n3 = 3 * nsps;
        for (int j = 1; j <= nsym; j++)
        {
            int ib = (j - 1) * nsps;
            float tone = itone[j - 1];
            for (int m = 0; m < n3 && ib + m < nd; m++) dphi[ib + m] = dphi[ib + m] + dphiPeak * pulse[m] * tone;
        }
        float shift = twopi * f0 * dt;
        for (int m = 0; m < nd; m++) dphi[m] = dphi[m] + shift;
        return dphi;
    }
}
