using System.Numerics;
using System.Runtime.InteropServices;
using Ft8Decoder.Codec;

namespace Ft8Decoder.Dsp;

/// <summary>Candidato FT8 trovato da <see cref="Sync8"/>.</summary>
/// <param name="FrequencyHz">Frequenza del tono 0 (Hz).</param>
/// <param name="Dt">Scostamento temporale rispetto a 0,5 s (s).</param>
/// <param name="Sync">Forza della correlazione Costas (normalizzata al 40Â° percentile).</param>
public readonly record struct Ft8Candidate(float FrequencyHz, float Dt, float Sync);

/// <summary>
/// Ricerca dei candidati FT8: spettri a 1/4 di simbolo, correlazione con i tre blocchi
/// Costas 7x7, picchi per frequenza, normalizzazione, eliminazione dei quasi-duplicati e
/// ordinamento. Port fedele di lib/ft8/sync8.f90 (WSJT-X 3.0.2), con la stessa FFTW e lo
/// stesso ordine delle operazioni: risultati identici al bit.
/// Le istanze non sono thread-safe.
/// </summary>
public sealed class Sync8 : IDisposable
{
    public const int NSPS = 1920, NFFT1 = 2 * NSPS, NH1 = NFFT1 / 2, NSTEP = NSPS / 4, NMAX = 15 * 12000;
    public const int NHSYM = NMAX / NSTEP - 3;   // 372
    public const int MaxPreCandidates = 1000;
    private const int JZ = 62, NLAG = 2 * JZ + 1;
    private static readonly int[] Icos7 = [3, 1, 4, 0, 6, 5, 2];

    private readonly FftwR2C _fft = new(NFFT1);
    private readonly SpectrumBaseline _baseline = new();
    private readonly float[] _s = new float[NH1 * NHSYM];             // s(i,j) -> [(j-1)*NH1 + i-1]
    private readonly float[] _sum7 = new float[NH1 * NHSYM];          // stesso layout di _s
    private const int SY = NH1 + 64;                                  // passo di sync2d (con margine per i vettori)
    private readonly float[] _sync2d = new float[NLAG * SY];          // sync2d(i,j) -> [(j+JZ)*SY + i]
    private readonly float[] _red = new float[NH1 + 1], _red2 = new float[NH1 + 1];
    private readonly int[] _jpeak = new int[NH1 + 1], _jpeak2 = new int[NH1 + 1];
    private readonly int[] _indx = new int[NH1 + 1], _indx2 = new int[NH1 + 1];
    private readonly float[] _tmp = new float[NH1 + 1];
    private readonly float[] _c0f = new float[MaxPreCandidates + 1], _c0t = new float[MaxPreCandidates + 1], _c0s = new float[MaxPreCandidates + 1];

    /// <summary>Numero massimo di thread (1 = sequenziale). Il risultato non cambia.</summary>
    public int MaxDegreeOfParallelism { get; set; } = 1;

    private readonly System.Collections.Concurrent.ConcurrentBag<FftwR2C> _fftPool = [];

    /// <summary>Spettri a 1/4 di simbolo dell'ultima chiamata: s(i,j), i = 1..1920 bin da 3,125 Hz, j = 1..372.</summary>
    public float S(int i, int j) => _s[(j - 1) * NH1 + i - 1];

    /// <summary>
    /// sync8(dd, NMAX, nfa, nfb, syncmin, nfqso, maxcand, candidate, ncand, sbase).
    /// </summary>
    /// <param name="dd">180000 campioni a 12 kHz (scala dei campioni int16).</param>
    /// <param name="nfa">Limite inferiore (Hz); puo' essere corretto come nel Fortran.</param>
    /// <param name="nfb">Limite superiore (Hz); puo' essere corretto come nel Fortran.</param>
    /// <param name="candidates">Uscita, al massimo maxcand = candidates.Length elementi.</param>
    /// <param name="sbase">Uscita: linea di base in dB, 1920 valori (sbase[i-1] = sbase(i)).</param>
    /// <returns>Numero di candidati.</returns>
    public int Run(ReadOnlySpan<float> dd, ref int nfa, ref int nfb, float syncmin, int nfqso,
        Span<Ft8Candidate> candidates, Span<float> sbase)
    {
        if (dd.Length < NMAX) throw new ArgumentException("dd: 180000 campioni", nameof(dd));
        if (sbase.Length < NH1) throw new ArgumentException("sbase: 1920 valori", nameof(sbase));
        int maxcand = candidates.Length;
        var s = _s;

        // Spettri dei simboli a passi di NSTEP
        float tstep = NSTEP / 12000.0f;
        float df = 12000.0f / NFFT1;
        float fac = 1.0f / 300.0f;
        int dop = MaxDegreeOfParallelism;
        if (dop <= 1)
        {
            for (int j = 1; j <= NHSYM; j++) SymbolSpectrum(_fft, s, dd, j, fac);
            _baseline.Compute(dd, ref nfa, ref nfb, sbase);
        }
        else
        {
            // Spettri dei simboli (indipendenti) in parallelo, e intanto la linea di base
            var ddArr = dd[..NMAX].ToArray();
            var sb = new float[NH1];
            int fa = nfa, fb = nfb;
            var baseTask = Task.Run(() => _baseline.Compute(ddArr, ref fa, ref fb, sb));
            Parallel.For(1, NHSYM + 1, new ParallelOptions { MaxDegreeOfParallelism = dop },
                () => _fftPool.TryTake(out var f) ? f : new FftwR2C(NFFT1),
                (j, _, f) => { SymbolSpectrum(f, s, ddArr, j, fac); return f; },
                f => _fftPool.Add(f));
            baseTask.Wait();
            nfa = fa; nfb = fb;
            sb.CopyTo(sbase);
        }

        int ia = Math.Max(1, F.NInt(nfa / df));
        int ib = F.NInt(nfb / df);
        int jstrt = (int)(0.5f / tstep);
        var sync2d = _sync2d;

        // sum(s(i:i+nfos*6:nfos, m)) per ogni (i, m): stesso valore che il Fortran ricalcola per
        // ogni ritardo. Si calcola anche oltre ib, fino alla fine dell'ultimo vettore.
        int W = Vector<float>.Count;
        int ibv = ia + ((ib - ia) / W + 1) * W - 1;   // ultimo indice coperto dai vettori
        var s7 = _sum7;
        var popt = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, dop) };
        if (dop <= 1) for (int m = 1; m <= NHSYM; m++) Sum7(s, s7, m, ia, ibv);
        else Parallel.For(1, NHSYM + 1, popt, m => Sum7(s, s7, m, ia, ibv));

        // Correlazione Costas, W frequenze per volta: ogni corsia esegue le stesse
        // operazioni nello stesso ordine del codice scalare del Fortran.
        int nblk = (ibv - ia + 1) / W;
        if (dop <= 1) for (int bk = 0; bk < nblk; bk++) Costas(s, s7, sync2d, ia + bk * W, jstrt);
        else Parallel.For(0, nblk, popt, bk => Costas(s, s7, sync2d, ia + bk * W, jstrt));

        var red = _red; var red2 = _red2; var jpeak = _jpeak; var jpeak2 = _jpeak2;
        Array.Clear(red); Array.Clear(red2);
        const int mlag = 13, mlag2 = JZ;
        for (int i = ia; i <= ib; i++)
        {
            jpeak[i] = MaxLoc(sync2d, i, -mlag, mlag);
            red[i] = sync2d[(jpeak[i] + JZ) * SY + i];
            jpeak2[i] = MaxLoc(sync2d, i, -mlag2, mlag2);
            red2[i] = sync2d[(jpeak2[i] + JZ) * SY + i];
        }
        return Finish(ia, ib, df, tstep, syncmin, nfqso, maxcand, candidates);
    }

    /// <summary>Spettro di potenza del passo j (1-based) con la FFT data.</summary>
    private static void SymbolSpectrum(FftwR2C fft, float[] s, ReadOnlySpan<float> dd, int j, float fac)
    {
        var x = fft.Data;
        var src = dd.Slice((j - 1) * NSTEP, NSPS);
        for (int q = 0; q < NSPS; q++) x[q] = fac * src[q];
        x[NSPS..].Clear();
        fft.Execute();
        int o = (j - 1) * NH1;
        for (int i = 1; i <= NH1; i++)
        {
            float re = x[2 * i], im = x[2 * i + 1];
            s[o + i - 1] = re * re + im * im;
        }
    }

    /// <summary>sum(s(i:i+12:2, m)) per i = ia..ibv a vettori.</summary>
    private static void Sum7(float[] s, float[] s7, int m, int ia, int ibv)
    {
        int W = Vector<float>.Count;
        ref float s0 = ref MemoryMarshal.GetArrayDataReference(s);
        ref float s70 = ref MemoryMarshal.GetArrayDataReference(s7);
        int o = (m - 1) * NH1;
        for (int i = ia; i <= ibv; i += W)
        {
            var r = Vector<float>.Zero;
            for (int q = 0; q <= 12; q += 2) r += Vector.LoadUnsafe(ref s0, (nuint)(o + i - 1 + q));
            r.StoreUnsafe(ref s70, (nuint)(o + i - 1));
        }
    }

    /// <summary>Correlazione Costas per le W frequenze a partire da i, tutti i ritardi.</summary>
    private static void Costas(float[] s, float[] s7, float[] sync2d, int i, int jstrt)
    {
        const int nssy = NSPS / NSTEP, nfos = NFFT1 / NSPS;
        ref float s0 = ref MemoryMarshal.GetArrayDataReference(s);
        ref float s70 = ref MemoryMarshal.GetArrayDataReference(s7);
        ref float sy0 = ref MemoryMarshal.GetArrayDataReference(sync2d);
        var six = new Vector<float>(6.0f);
        {
            for (int j = -JZ; j <= JZ; j++)
            {
                Vector<float> ta = default, tb = default, tc = default, t0a = default, t0b = default, t0c = default;
                for (int n = 0; n <= 6; n++)
                {
                    int m = j + jstrt + nssy * n;
                    int fi = i + nfos * Icos7[n];
                    if (m >= 1 && m <= NHSYM)
                    {
                        ta += Vector.LoadUnsafe(ref s0, (nuint)((m - 1) * NH1 + fi - 1));
                        t0a += Vector.LoadUnsafe(ref s70, (nuint)((m - 1) * NH1 + i - 1));
                    }
                    int mb = m + nssy * 36;
                    tb += Vector.LoadUnsafe(ref s0, (nuint)((mb - 1) * NH1 + fi - 1));
                    t0b += Vector.LoadUnsafe(ref s70, (nuint)((mb - 1) * NH1 + i - 1));
                    int mc = m + nssy * 72;
                    if (mc <= NHSYM)
                    {
                        tc += Vector.LoadUnsafe(ref s0, (nuint)((mc - 1) * NH1 + fi - 1));
                        t0c += Vector.LoadUnsafe(ref s70, (nuint)((mc - 1) * NH1 + i - 1));
                    }
                }
                var t = ta + tb + tc;
                var t0 = t0a + t0b + t0c;
                t0 = (t0 - t) / six;
                var syncAbc = t / t0;
                t = tb + tc;
                t0 = t0b + t0c;
                t0 = (t0 - t) / six;
                var syncBc = t / t0;
                FMax(syncAbc, syncBc).StoreUnsafe(ref sy0, (nuint)((j + JZ) * SY + i));
            }
        }
    }

    /// <summary>Normalizzazione, lista dei candidati, quasi-duplicati e ordinamento.</summary>
    private int Finish(int ia, int ib, float df, float tstep, float syncmin, int nfqso, int maxcand, Span<Ft8Candidate> candidates)
    {
        var red = _red; var red2 = _red2; var jpeak = _jpeak; var jpeak2 = _jpeak2;
        int iz = ib - ia + 1;
        var tmp = _tmp;
        Array.Copy(red, ia, tmp, 1, Math.Max(iz, 0));
        Ldpc174_91Decoder.Indexx(tmp, iz, _indx);
        int npctile = F.NInt(0.40f * iz);
        if (npctile < 1) return 0;   // qualcosa non va: rinuncia
        int ibase = Math.Clamp(_indx[npctile] - 1 + ia, 1, NH1);
        float bas = red[ibase];
        for (int i = 1; i <= NH1; i++) red[i] = red[i] / bas;
        Array.Copy(red2, ia, tmp, 1, iz);
        Ldpc174_91Decoder.Indexx(tmp, iz, _indx2);
        int ibase2 = Math.Clamp(_indx2[npctile] - 1 + ia, 1, NH1);
        float base2 = red2[ibase2];
        for (int i = 1; i <= NH1; i++) red2[i] = red2[i] / base2;

        var cf = _c0f; var ct = _c0t; var cs = _c0s;
        int kc = 0;
        for (int i = 1; i <= Math.Min(MaxPreCandidates, iz); i++)
        {
            int n = ia + _indx[iz + 1 - i] - 1;
            if (kc >= MaxPreCandidates) break;
            if (red[n] >= syncmin && !float.IsNaN(red[n]))
            {
                kc++;
                cf[kc] = n * df;
                ct[kc] = (jpeak[n] - 0.5f) * tstep;
                cs[kc] = red[n];
            }
            if (Math.Abs(jpeak2[n] - jpeak[n]) == 0) continue;
            if (kc >= MaxPreCandidates) break;
            if (red2[n] >= syncmin && !float.IsNaN(red2[n]))
            {
                kc++;
                cf[kc] = n * df;
                ct[kc] = (jpeak2[n] - 0.5f) * tstep;
                cs[kc] = red2[n];
            }
        }
        int ncand = kc;

        // Tiene solo il migliore tra frequenze quasi uguali
        for (int i = 2; i <= ncand; i++)
            for (int j = 1; j <= i - 1; j++)
            {
                float fdiff = MathF.Abs(cf[i]) - MathF.Abs(cf[j]);
                float tdiff = MathF.Abs(ct[i] - ct[j]);
                if (MathF.Abs(fdiff) < 4.0f && tdiff < 0.04f)
                {
                    if (cs[i] >= cs[j]) cs[j] = 0f;
                    if (cs[i] < cs[j]) cs[i] = 0f;
                }
            }

        // Ordina per sync; i candidati entro 10 Hz da nfqso vanno in testa
        Array.Copy(cs, 1, tmp, 1, ncand);
        Ldpc174_91Decoder.Indexx(tmp, ncand, _indx);
        int k = 1;
        for (int i = 1; i <= ncand; i++)
        {
            if (MathF.Abs(cf[i] - nfqso) <= 10.0f && cs[i] >= syncmin)
            {
                candidates[k - 1] = new Ft8Candidate(cf[i], ct[i], cs[i]);
                cs[i] = 0f;
                k++;
            }
        }
        for (int i = ncand; i >= 1; i--)
        {
            int j = _indx[i];
            if (cs[j] >= syncmin)
            {
                if (k > maxcand) break;
                candidates[k - 1] = new Ft8Candidate(MathF.Abs(cf[j]), ct[j], cs[j]);
                k++;
                if (k > maxcand) break;
            }
        }
        return k - 1;
    }

    /// <summary>MAX di gfortran per REAL, per corsia: se uno degli argomenti e' NaN restituisce l'altro.</summary>
    private static Vector<float> FMax(Vector<float> a, Vector<float> b)
    {
        var r = Vector.ConditionalSelect(Vector.GreaterThan(b, a), b, a);        // b NaN -> a
        return Vector.ConditionalSelect(Vector.Equals(a, a), r, b);              // a NaN -> b
    }

    /// <summary>
    /// maxloc(sync2d(i, lo:hi)) - 1 + lo: primo massimo, ignorando i NaN (tutti NaN: primo elemento).
    /// </summary>
    private static int MaxLoc(float[] a, int i, int lo, int hi)
    {
        int j = lo;
        for (; j <= hi; j++) if (!float.IsNaN(a[(j + JZ) * SY + i])) break;
        if (j > hi) return lo;
        float best = a[(j + JZ) * SY + i];
        int pos = j;
        for (j++; j <= hi; j++)
        {
            float v = a[(j + JZ) * SY + i];
            if (v > best) { best = v; pos = j; }
        }
        return pos;
    }

    public void Dispose()
    {
        _fft.Dispose();
        _baseline.Dispose();
        while (_fftPool.TryTake(out var f)) f.Dispose();
    }
}
