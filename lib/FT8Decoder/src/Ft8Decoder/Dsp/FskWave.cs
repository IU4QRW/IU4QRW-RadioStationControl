namespace Ft8Decoder.Dsp;

/// <summary>
/// lib/genwave.f90: FSK a fase continua senza sagomatura (Q65, e modi che usano il modulatore
/// "a spaziatura di tono" di WSJT-X). Fase in doppia precisione, sin della UCRT.
/// </summary>
internal static class FskWave
{
    /// <summary>genwave(itone, nsym, nsps, nwave, fsample, tonespacing, f0, icmplx=0, wave).</summary>
    public static void Generate(ReadOnlySpan<int> itone, int nsym, int nsps, float fsample, double toneSpacing, float f0, Span<float> wave)
    {
        double dt = 1.0 / fsample;
        double twopi = 2.0 * Math.PI;
        double phi = 0.0;
        wave.Clear();
        int k = 0;
        for (int j = 0; j < nsym; j++)
        {
            double freq = f0 + itone[j] * toneSpacing;
            double dphi = twopi * freq * dt;
            for (int i = 0; i < nsps; i++)
            {
                wave[k++] = (float)Crt.Sin(phi);
                phi = phi + dphi;
                if (phi > twopi) phi = phi - twopi;
            }
        }
    }
}
