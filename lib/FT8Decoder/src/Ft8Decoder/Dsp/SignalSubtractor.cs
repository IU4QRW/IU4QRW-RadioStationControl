using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>
/// Port di lib/ft8/subtractft8.f90: ricostruisce un segnale FT8 decodificato (toni, frequenza,
/// DT) e lo sottrae dai campioni. L'ampiezza complessa e' stimata con un filtro passa-basso
/// (finestra cos^2 di 4000 campioni applicata in frequenza, FFT di 180000 punti) con correzione
/// ai bordi; con refineDt il DT viene affinato (+-90 campioni) minimizzando la potenza residua.
/// Non thread-safe: un'istanza per thread.
/// </summary>
public sealed class SignalSubtractor : IDisposable
{
    private const int NMAX = 15 * 12000, NFRAME = 1920 * 79, NFFT = NMAX, NFILT = 4000;

    // Filtro (cw, gia' trasformato e scalato) e correzione ai bordi: dipendono solo dalle costanti.
    private static readonly Lazy<(float[] cw, float[] endCorrection)> Filter = new(BuildFilter);

    /// <summary>Buffer di una valutazione di sqf: FFT complessa (avanti/indietro) e FFT reale.</summary>
    private sealed class Workspace : IDisposable
    {
        public readonly FftwC2C Cfilt = new(NFFT, -1, withOpposite: true);
        public readonly FftwR2C X = new(NFFT);
        public void Dispose() { Cfilt.Dispose(); X.Dispose(); }
    }

    private readonly Workspace[] _ws = [new(), null!, null!];
    private readonly float[] _cref = new float[2 * NFRAME];

    /// <summary>Esegue in parallelo le tre prove dell'affinamento del DT (risultato identico).</summary>
    public bool ParallelRefine { get; set; }

    /// <summary>Lunghezza (in float) del riferimento complesso cref.</summary>
    public const int ReferenceLength = 2 * NFRAME;

    /// <summary>
    /// Forma d'onda di riferimento cref (gen_ft8wave a 12000 Hz) per i toni e la frequenza
    /// dati: non dipende dai campioni, quindi si puo' preparare in anticipo e in parallelo.
    /// </summary>
    public static void GenerateReference(ReadOnlySpan<int> itone, float f0, Span<float> cref) =>
        Ft8Wave.Generate(itone, 79, 1920, 2.0f, 12000.0f, f0, cref, NFRAME);

    private static (float[], float[]) BuildFilter()
    {
        float pi = 4.0f * MathF.Atan(1.0f);
        float fac = 1.0f / NFFT;
        var window = new float[NFILT + 1];   // window(-NFILT/2 : NFILT/2)
        float sumw = 0.0f;
        for (int j = -NFILT / 2; j <= NFILT / 2; j++)
        {
            float c = MathF.Cos(pi * j / NFILT);
            window[j + NFILT / 2] = c * c;
            sumw = sumw + window[j + NFILT / 2];
        }
        var cw = new float[2 * NFFT];
        using (var fft = new FftwC2C(NFFT, -1))
        {
            var d = fft.Data;
            d.Clear();
            // cw(1:NFILT+1) = window/sumw ; cw = cshift(cw, NFILT/2+1)
            const int sh = NFILT / 2 + 1;
            for (int m = 0; m <= NFILT; m++)
            {
                int dst = ((m - sh) % NFFT + NFFT) % NFFT;
                d[2 * dst] = window[m] / sumw;
            }
            fft.Execute();
            for (int i = 0; i < 2 * NFFT; i++) cw[i] = d[i] * fac;
        }
        var endc = new float[NFILT / 2 + 1];
        for (int j = 1; j <= NFILT / 2 + 1; j++)
        {
            float s = 0.0f;
            for (int q = j - 1; q <= NFILT / 2; q++) s = s + window[q + NFILT / 2];
            endc[j - 1] = 1.0f / (1.0f - s / sumw);
        }
        return (cw, endc);
    }

    /// <summary>subtractft8(dd0, itone, f0, dt, lrefinedt): dd0 (180000 campioni) viene modificato.</summary>
    /// <param name="itone">79 toni del messaggio.</param>
    /// <param name="f0">Frequenza del tono 0 (Hz).</param>
    /// <param name="dt">Inizio del segnale in secondi dall'inizio del buffer (xdt + 0.5).</param>
    /// <param name="refineDt">Affina il DT prima di sottrarre.</param>
    public void Subtract(float[] dd0, ReadOnlySpan<int> itone, float f0, float dt, bool refineDt)
    {
        GenerateReference(itone, f0, _cref);
        Subtract(dd0, _cref, f0, dt, refineDt);
    }

    /// <summary>Come sopra, con il riferimento gia' calcolato da <see cref="GenerateReference"/>.</summary>
    public void Subtract(float[] dd0, float[] cref, float f0, float dt, bool refineDt)
    {
        if (dd0.Length < NMAX) throw new ArgumentException("dd0: servono 180000 campioni");
        if (refineDt)
        {
            float sqa, sqb, sq0;
            if (ParallelRefine)
            {
                _ws[1] ??= new Workspace();
                _ws[2] ??= new Workspace();
                float a = 0, b2 = 0, z = 0;
                Parallel.Invoke(
                    () => a = Sqf(_ws[0], cref, dd0, f0, dt, -90, true, false),
                    () => b2 = Sqf(_ws[1], cref, dd0, f0, dt, +90, true, false),
                    () => z = Sqf(_ws[2], cref, dd0, f0, dt, 0, true, false));
                sqa = a; sqb = b2; sq0 = z;
            }
            else
            {
                sqa = Sqf(_ws[0], cref, dd0, f0, dt, -90, true, false);
                sqb = Sqf(_ws[0], cref, dd0, f0, dt, +90, true, false);
                sq0 = Sqf(_ws[0], cref, dd0, f0, dt, 0, true, false);
            }
            // peakup(sqa, sq0, sqb, dx)
            float b = sqb - sqa;
            float c = sqb + sqa - 2.0f * sq0;
            float dx = -b / (2.0f * c);
            if (MathF.Abs(dx) > 1.0f) return;   // nessun minimo accettabile: non sottrarre
            // nint di gfortran (lroundf): NaN -> valore minimo, quindi nessuna sovrapposizione
            int i2 = float.IsNaN(dx) ? int.MinValue : F.NInt(90.0f * dx);
            Sqf(_ws[0], cref, dd0, f0, dt, i2, false, true);
        }
        else
        {
            Sqf(_ws[0], cref, dd0, f0, dt, 0, false, true);
        }
    }

    /// <summary>
    /// Funzione interna sqf(idt): sottrae con lo scostamento idt. Se <paramref name="apply"/> i
    /// campioni di dd0 vengono modificati (dd0 = dd nel Fortran), altrimenti si calcola solo la
    /// potenza residua nella banda del segnale (se <paramref name="ldt"/>).
    /// </summary>
    private static float Sqf(Workspace ws, float[] cref, float[] dd0, float f0, float dt, int idt, bool ldt, bool apply)
    {
        var (cw, endc) = Filter.Value;
        int nstart = (int)(dt * 12000.0f + 1.0f + idt);
        var cf = ws.Cfilt.Data;
        // indici i (1-based) del frame per cui j = nstart-1+i cade in 1..NMAX
        long lo = Math.Min(Math.Max(1L, 1L - (nstart - 1L)), NFRAME + 1L), hi = Math.Min((long)NFRAME, NMAX - (nstart - 1L));
        int i1 = (int)lo, i2 = (int)Math.Max(hi, lo - 1);

        // camp(i) = dd(j)*conjg(cref(i)); cfilt(1:nframe) = camp, resto 0
        cf[..(2 * (i1 - 1))].Clear();
        for (int i = i1; i <= i2; i++)
        {
            float d = dd0[nstart - 2 + i];
            cf[2 * (i - 1)] = d * cref[2 * (i - 1)];
            cf[2 * (i - 1) + 1] = d * -cref[2 * (i - 1) + 1];
        }
        cf[(2 * i2)..].Clear();
        ws.Cfilt.Execute();
        ComplexMultiply(cf, cw);
        ws.Cfilt.ExecuteOpposite();
        for (int k = 0; k <= NFILT / 2; k++)
        {
            float e = endc[k];
            cf[2 * k] = cf[2 * k] * e;
            cf[2 * k + 1] = cf[2 * k + 1] * e;
            int q = NFRAME - 1 - k;
            cf[2 * q] = cf[2 * q] * e;
            cf[2 * q + 1] = cf[2 * q + 1] * e;
        }

        var x = ws.X.Data;
        if (ldt)
        {
            x.Clear();
            for (int i = i1; i <= i2; i++)
            {
                float zr = cf[2 * (i - 1)] * cref[2 * (i - 1)] - cf[2 * (i - 1) + 1] * cref[2 * (i - 1) + 1];
                x[i - 1] = dd0[nstart - 2 + i] - 2.0f * zr;
            }
        }
        if (apply)
        {
            for (int i = i1; i <= i2; i++)
            {
                float zr = cf[2 * (i - 1)] * cref[2 * (i - 1)] - cf[2 * (i - 1) + 1] * cref[2 * (i - 1) + 1];
                dd0[nstart - 2 + i] = dd0[nstart - 2 + i] - 2.0f * zr;
            }
        }
        float sqq = 0.0f;
        if (ldt)
        {
            ws.X.Execute();
            float df = 12000.0f / NFFT;
            int ia = (int)((f0 - 1.5f * 6.25f) / df);
            int ib = (int)((f0 + 8.5f * 6.25f) / df);
            for (int i = ia; i <= ib; i++)
            {
                float re = x[2 * i], im = x[2 * i + 1];
                sqq = sqq + re * re + im * im;
            }
        }
        return sqq;
    }

    /// <summary>
    /// a(i) = a(i)*b(i) su complessi interleaved: (ar*br - ai*bi, ar*bi + ai*br), senza FMA.
    /// Con AVX: addsub(a*dup(br), swap(a)*dup(bi)) da' gli stessi valori (somma commutativa).
    /// </summary>
    internal static unsafe void ComplexMultiply(Span<float> a, ReadOnlySpan<float> b)
    {
        int n = Math.Min(a.Length, b.Length) & ~1;
        int k = 0;
        fixed (float* pa = a, pb = b)
        {
            if (System.Runtime.Intrinsics.X86.Avx.IsSupported)
            {
                for (; k + 8 <= n; k += 8)
                {
                    var va = System.Runtime.Intrinsics.X86.Avx.LoadVector256(pa + k);
                    var vb = System.Runtime.Intrinsics.X86.Avx.LoadVector256(pb + k);
                    var bre = System.Runtime.Intrinsics.X86.Avx.Shuffle(vb, vb, 0b10_10_00_00);
                    var bim = System.Runtime.Intrinsics.X86.Avx.Shuffle(vb, vb, 0b11_11_01_01);
                    var asw = System.Runtime.Intrinsics.X86.Avx.Shuffle(va, va, 0b10_11_00_01);
                    var t1 = System.Runtime.Intrinsics.X86.Avx.Multiply(va, bre);
                    var t2 = System.Runtime.Intrinsics.X86.Avx.Multiply(asw, bim);
                    System.Runtime.Intrinsics.X86.Avx.Store(pa + k, System.Runtime.Intrinsics.X86.Avx.AddSubtract(t1, t2));
                }
            }
            for (; k < n; k += 2)
            {
                float ar = pa[k], ai = pa[k + 1], br = pb[k], bi = pb[k + 1];
                pa[k] = ar * br - ai * bi;
                pa[k + 1] = ar * bi + ai * br;
            }
        }
    }

    public void Dispose()
    {
        foreach (var w in _ws) w?.Dispose();
    }
}
