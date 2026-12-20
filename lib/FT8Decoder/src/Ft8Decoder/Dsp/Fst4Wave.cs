namespace Ft8Decoder.Dsp;

/// <summary>
/// Port di lib/fst4/gen_fst4wave.f90: forma d'onda FST4/FST4W GFSK (BT = 2, indice hmod) di
/// nsym*nsps campioni piu' la coda della rampa, con fase da tabella (ctab a 65536 punti) e rampe
/// a coseno di nsps/4 campioni all'inizio e alla fine. Il tono 0 e' a f0 - 1,5*hmod*baud.
/// </summary>
internal static class Fst4Wave
{
    private const int NTAB = 65536;
    private static readonly float TwoPi = 8.0f * MathF.Atan(1.0f);

    /// <summary>gen_fst4wave(itone, nsym, nsps, nwave, fsample, hmod, f0, icmplx, cwave, wave).</summary>
    /// <param name="cwave">Se non vuoto (icmplx=1): 2*nwave float interleaved; altrimenti si usa <paramref name="wave"/>.</param>
    public static void Generate(ReadOnlySpan<int> itone, int nsps, int nwave, float fsample, int hmod, float f0,
        Span<float> cwave, Span<float> wave)
    {
        bool cmplx = !cwave.IsEmpty;
        int nsym = itone.Length;
        var (ctRe, ctIm) = Ft8Wave.PhaseTable;
        float twopi = TwoPi;
        var pulse = Ft8Wave.Pulse(nsps, 2.0f);
        float dt = 1.0f / fsample;
        float tsym = nsps / fsample;

        int nd = (nsym + 2) * nsps;
        var dphi = new float[nd];
        float dphiPeak = twopi * hmod / nsps;
        int n3 = 3 * nsps;
        for (int j = 1; j <= nsym; j++)
        {
            int ib = (j - 1) * nsps;
            float tone = itone[j - 1];
            for (int m = 0; m < n3; m++) dphi[ib + m] = dphi[ib + m] + dphiPeak * pulse[m] * tone;
        }
        float shift = twopi * (f0 - 1.5f * hmod / tsym) * dt;
        for (int m = 0; m < nd; m++) dphi[m] = dphi[m] + shift;

        if (cmplx) cwave[..(2 * nwave)].Clear(); else wave[..nwave].Clear();
        float phi = 0.0f;
        int k = 0;
        for (int j = nsps; j <= (nsym + 1) * nsps - 1; j++)
        {
            k++;
            int i = (int)(phi * NTAB / twopi);
            i &= NTAB - 1;
            if (cmplx) { cwave[2 * (k - 1)] = ctRe[i]; cwave[2 * (k - 1) + 1] = ctIm[i]; }
            else wave[k - 1] = ctIm[i];
            phi = phi + dphi[j];
            if (phi > twopi) phi = phi - twopi;
        }

        int q = nsps / 4;
        float den = nsps / 2;
        int k1 = (nsym - 1) * nsps + 3 * nsps / 4 + 1;
        for (int i = 0; i <= q; i++)
        {
            float c = MathF.Cos(twopi * i / den);
            if (i < q)
            {
                float w = (1.0f - c) / 2.0f;
                if (cmplx) { cwave[2 * i] = cwave[2 * i] * w; cwave[2 * i + 1] = cwave[2 * i + 1] * w; }
                else wave[i] = wave[i] * w;
            }
            float w2 = (1.0f + c) / 2.0f;
            int p = k1 - 1 + i;
            if (cmplx) { cwave[2 * p] = cwave[2 * p] * w2; cwave[2 * p + 1] = cwave[2 * p + 1] * w2; }
            else wave[p] = wave[p] * w2;
        }
    }
}
