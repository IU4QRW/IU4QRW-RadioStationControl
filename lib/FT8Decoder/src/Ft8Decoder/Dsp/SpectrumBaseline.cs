using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>
/// Port di lib/ft8/get_spectrum_baseline.f90 e lib/ft8/baseline.f90 (con pctile, shell,
/// polyfit, determ, nuttal_window): stima della linea di base del rumore in dB, usata per
/// l'SNR delle decodifiche. Stesso ordine delle operazioni del Fortran.
/// </summary>
internal sealed class SpectrumBaseline : IDisposable
{
    private const int NSPS = 1920, NFFT1 = 3840, NH1 = 1920, NST = NFFT1 / 2, NF = 93, NMAX = 180000;

    private static readonly float[] Window = BuildWindow();
    private readonly FftwR2C _fft = new(NFFT1);
    private readonly float[] _savg = new float[NH1 + 1];          // 1-based
    private readonly double[] _x = new double[1001], _y = new double[1001];

    private static float[] BuildWindow()
    {
        // nuttal_window(window, NFFT1); window = window/sum(window)*NSPS*2/300.0
        var w = new float[NFFT1];
        float pi = 4.0f * MathF.Atan(1.0f);
        const float a0 = 0.3635819f, a1 = -0.4891775f, a2 = 0.1365995f, a3 = -0.0106411f;
        for (int i = 1; i <= NFFT1; i++)
        {
            float im1 = i - 1;
            w[i - 1] = a0 + a1 * MathF.Cos(2 * pi * im1 / NFFT1)
                          + a2 * MathF.Cos(4 * pi * im1 / NFFT1)
                          + a3 * MathF.Cos(6 * pi * im1 / NFFT1);
        }
        float sum = 0f;
        for (int i = 0; i < NFFT1; i++) sum += w[i];
        for (int i = 0; i < NFFT1; i++) w[i] = w[i] / sum * NSPS * 2 / 300.0f;
        return w;
    }

    /// <summary>
    /// get_spectrum_baseline(dd, nfa, nfb, sbase). <paramref name="sbase"/>[i-1] = sbase(i), 1920 valori.
    /// Come nel Fortran nfa e nfb possono essere corretti (limiti 100..4910 Hz).
    /// </summary>
    public void Compute(ReadOnlySpan<float> dd, ref int nfa, ref int nfb, Span<float> sbase)
    {
        var savg = _savg;
        Array.Clear(savg);
        var x = _fft.Data;
        for (int j = 1; j <= NF; j++)
        {
            int ia = (j - 1) * NST + 1;
            int ib = ia + NFFT1 - 1;
            if (ib > NMAX) break;
            var src = dd.Slice(ia - 1, NFFT1);
            for (int k = 0; k < NFFT1; k++) x[k] = src[k] * Window[k];
            _fft.Execute();
            for (int i = 1; i <= NH1; i++)
            {
                float a = Crt.CAbs(x[2 * i], x[2 * i + 1]);
                savg[i] = savg[i] + a * a;
            }
        }

        int nwin = nfb - nfa;
        if (nfa < 100)
        {
            nfa = 100;
            if (nwin < 100) nfb = nfa + nwin;
        }
        if (nfb > 4910)
        {
            nfb = 4910;
            if (nwin < 100) nfa = nfb - nwin;
        }
        Baseline(savg, nfa, nfb, sbase);
    }

    /// <summary>baseline(s, nfa, nfb, sbase): s 1-based (viene convertito in dB tra ia e ib).</summary>
    private void Baseline(float[] s, int nfa, int nfb, Span<float> sbase)
    {
        const int nseg = 10, npct = 10, nterms = 5;
        double df = 12000.0f / 3840.0f;
        int ia = Math.Max(1, F.NInt(nfa / df));
        int ib = F.NInt(nfb / df);
        for (int i = ia; i <= ib; i++) s[i] = 10.0f * MathF.Log10(s[i]);

        int nlen = (ib - ia + 1) / nseg;
        int i0 = (ib - ia + 1) / 2;
        int k = 0;
        var x = _x; var y = _y;
        for (int n = 1; n <= nseg; n++)
        {
            int ja = ia + (n - 1) * nlen;
            int jb = ja + nlen - 1;
            float bas = Pctile(s, ja, nlen, npct);
            for (int i = ja; i <= jb; i++)
            {
                if (s[i] <= bas)
                {
                    if (k < 1000) k++;
                    x[k] = i - i0;
                    y[k] = s[i];
                }
            }
        }
        Span<double> a = stackalloc double[nterms + 1];
        a.Clear();
        Polyfit(x, y, k, nterms, a);
        sbase[..NH1].Clear();
        for (int i = ia; i <= ib; i++)
        {
            double t = i - i0;
            sbase[i - 1] = (float)(a[1] + t * (a[2] + t * (a[3] + t * (a[4] + t * a[5]))) + (double)0.65f);
        }
    }

    /// <summary>pctile(x(ja), npts, npct, xpct).</summary>
    internal static float Pctile(float[] s, int ja, int npts, int npct)
    {
        if (npts < 0 || npct < 0 || npct > 100) return 1.0f;
        if (npts == 0) return 0f;   // in Fortran: accesso fuori limiti; il valore non viene usato
        var tmp = new float[npts + 1];
        Array.Copy(s, ja, tmp, 1, npts);
        Shell(npts, tmp);
        int j = F.NInt(npts * 0.01f * npct);
        if (j < 1) j = 1;
        if (j > npts) j = npts;
        return tmp[j];
    }

    /// <summary>shell(n, a): Shell sort, a 1-based.</summary>
    internal static void Shell(int n, float[] a)
    {
        int inc = 1;
        do inc = 3 * inc + 1; while (inc <= n);
        do
        {
            inc /= 3;
            for (int i = inc + 1; i <= n; i++)
            {
                float v = a[i];
                int j = i;
                while (a[j - inc] > v)
                {
                    a[j] = a[j - inc];
                    j -= inc;
                    if (j <= inc) break;
                }
                a[j] = v;
            }
        } while (inc > 1);
    }

    /// <summary>polyfit(x, y, y, npts, nterms, mode=0, a, chisqr) senza chisqr. Array 1-based.</summary>
    internal static void Polyfit(double[] x, double[] y, int npts, int nterms, Span<double> a)
    {
        int nmax = 2 * nterms - 1;
        Span<double> sumx = stackalloc double[11];
        Span<double> sumy = stackalloc double[11];
        sumx.Clear(); sumy.Clear();
        for (int i = 1; i <= npts; i++)
        {
            double xi = x[i], yi = y[i];
            double weight = 1;
            double xterm = weight;
            for (int n = 1; n <= nmax; n++) { sumx[n] = sumx[n] + xterm; xterm = xterm * xi; }
            double yterm = weight * yi;
            for (int n = 1; n <= nterms; n++) { sumy[n] = sumy[n] + yterm; yterm = yterm * xi; }
        }

        var array = new double[11, 11];
        for (int j = 1; j <= nterms; j++)
            for (int k = 1; k <= nterms; k++) array[j, k] = sumx[j + k - 1];
        double delta = Determ(array, nterms);
        if (delta == 0)
        {
            a.Clear();
            return;
        }
        for (int l = 1; l <= nterms; l++)
        {
            for (int j = 1; j <= nterms; j++)
            {
                for (int k = 1; k <= nterms; k++) array[j, k] = sumx[j + k - 1];
                array[j, l] = sumy[j];
            }
            a[l] = Determ(array, nterms) / delta;
        }
    }

    /// <summary>determ(array, norder): modifica array come il Fortran.</summary>
    private static double Determ(double[,] array, int norder)
    {
        double determ = 1.0;
        for (int k = 1; k <= norder; k++)
        {
            if (array[k, k] == 0)
            {
                int j;
                for (j = k; j <= norder; j++) if (array[k, j] != 0) break;
                if (j > norder) return 0.0;
                for (int i = k; i <= norder; i++)
                {
                    double s8 = array[i, j];
                    array[i, j] = array[i, k];
                    array[i, k] = s8;
                }
                determ = -1.0 * determ;
            }
            determ *= array[k, k];
            if (k < norder)
            {
                for (int i = k + 1; i <= norder; i++)
                    for (int j = k + 1; j <= norder; j++)
                        array[i, j] = array[i, j] - array[i, k] * array[k, j] / array[k, k];
            }
        }
        return determ;
    }

    public void Dispose() => _fft.Dispose();
}
