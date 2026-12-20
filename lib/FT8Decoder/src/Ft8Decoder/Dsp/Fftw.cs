using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ft8Decoder.Dsp;

/// <summary>
/// Binding minimi verso FFTW 3 in singola precisione (libfftw3f-3.dll, la stessa usata da
/// WSJT-X). Con lo stesso flag di pianificazione (FFTW_ESTIMATE_PATIENT, come four2a con
/// npatience=1), la stessa dimensione e lo stesso allineamento, FFTW sceglie lo stesso
/// algoritmo e il risultato e' identico al bit.
/// </summary>
internal static unsafe partial class Fftw
{
    public const string Lib = "libfftw3f-3";
    public const uint EstimatePatient = 128;   // FFTW_ESTIMATE_PATIENT
    public const uint Estimate = 64;           // FFTW_ESTIMATE (four2a con npatience = 0, come nella GUI)

    /// <summary>La pianificazione di FFTW non e' thread-safe.</summary>
    public static readonly Lock PlanLock = new();

    static Fftw() => RuntimeHelpers.RunClassConstructor(typeof(NativeMethods).TypeHandle);

    [LibraryImport(Lib, EntryPoint = "fftwf_plan_dft_r2c_1d")]
    public static partial IntPtr PlanDftR2C1d(int n, float* input, float* output, uint flags);

    [LibraryImport(Lib, EntryPoint = "fftwf_plan_dft_c2r_1d")]
    public static partial IntPtr PlanDftC2R1d(int n, float* input, float* output, uint flags);

    [LibraryImport(Lib, EntryPoint = "fftwf_plan_dft_1d")]
    public static partial IntPtr PlanDft1d(int n, float* input, float* output, int sign, uint flags);

    [LibraryImport(Lib, EntryPoint = "fftwf_execute")]
    public static partial void Execute(IntPtr plan);

    [LibraryImport(Lib, EntryPoint = "fftwf_destroy_plan")]
    public static partial void DestroyPlan(IntPtr plan);
}

/// <summary>
/// FFT reale -> complessa in place di lunghezza N (come four2a(x,N,1,-1,0)): il buffer ha
/// N+2 float; dopo <see cref="Execute"/> contiene N/2+1 complessi interleaved (re, im).
/// Il buffer e' allineato a 64 byte.
/// </summary>
internal sealed unsafe class FftwR2C : IDisposable
{
    public readonly int N;
    private void* _raw;
    private readonly float* _buf;
    private IntPtr _plan;

    public FftwR2C(int n)
    {
        N = n;
        _raw = NativeMemory.AlignedAlloc((nuint)((n + 2) * sizeof(float)), 64);
        _buf = (float*)_raw;
        new Span<float>(_buf, n + 2).Clear();
        lock (Fftw.PlanLock) _plan = Fftw.PlanDftR2C1d(n, _buf, _buf, Fftw.EstimatePatient);
        if (_plan == IntPtr.Zero) throw new InvalidOperationException("FFTW: pianificazione fallita");
    }

    /// <summary>N+2 float: ingresso reale nei primi N, uscita complessa interleaved.</summary>
    public Span<float> Data => new(_buf, N + 2);

    public void Execute() => Fftw.Execute(_plan);

    public void Dispose()
    {
        if (_plan != IntPtr.Zero) { lock (Fftw.PlanLock) Fftw.DestroyPlan(_plan); _plan = IntPtr.Zero; }
        if (_raw != null) { NativeMemory.AlignedFree(_raw); _raw = null; }
        GC.SuppressFinalize(this);
    }

    ~FftwR2C() => Dispose();
}

/// <summary>
/// Coppia di FFT in place sullo stesso buffer allineato a 64 byte: reale -> complessa di lunghezza N1
/// (four2a(x,N1,1,-1,0)) e complessa -> reale di lunghezza N2 (four2a(cx,N2,1,1,-1)), come wav11 e lpf1
/// che filtrano nel dominio della frequenza e ricampionano cambiando la lunghezza della trasformata inversa.
/// </summary>
internal sealed unsafe class FftwR2CC2R : IDisposable
{
    public readonly int N1, N2;
    private void* _raw;
    private readonly float* _buf;
    private IntPtr _p1, _p2;

    public FftwR2CC2R(int n1, int n2, uint flags = Fftw.EstimatePatient)
    {
        N1 = n1; N2 = n2;
        int len = Math.Max(n1, n2) + 2;
        _raw = NativeMemory.AlignedAlloc((nuint)(len * sizeof(float)), 64);
        _buf = (float*)_raw;
        new Span<float>(_buf, len).Clear();
        lock (Fftw.PlanLock)
        {
            _p1 = Fftw.PlanDftR2C1d(n1, _buf, _buf, flags);
            _p2 = Fftw.PlanDftC2R1d(n2, _buf, _buf, flags);
        }
        if (_p1 == IntPtr.Zero || _p2 == IntPtr.Zero) throw new InvalidOperationException("FFTW: pianificazione fallita");
        Length = len;
    }

    public int Length { get; }

    /// <summary>Il buffer (max(N1,N2)+2 float): reale in ingresso, poi complessi interleaved, poi reale.</summary>
    public Span<float> Data => new(_buf, Length);

    public void Forward() => Fftw.Execute(_p1);
    public void Inverse() => Fftw.Execute(_p2);

    public void Dispose()
    {
        lock (Fftw.PlanLock)
        {
            if (_p1 != IntPtr.Zero) { Fftw.DestroyPlan(_p1); _p1 = IntPtr.Zero; }
            if (_p2 != IntPtr.Zero) { Fftw.DestroyPlan(_p2); _p2 = IntPtr.Zero; }
        }
        if (_raw != null) { NativeMemory.AlignedFree(_raw); _raw = null; }
        GC.SuppressFinalize(this);
    }

    ~FftwR2CC2R() => Dispose();
}

/// <summary>
/// FFT complessa in place di lunghezza N (come four2a(c,N,1,isign,1)): il buffer ha 2N float
/// interleaved (re, im). <c>sign</c> = -1 diretta (isign=-1), +1 inversa (isign=+1), senza
/// normalizzazione. Il buffer e' allineato a 64 byte.
/// </summary>
internal sealed unsafe class FftwC2C : IDisposable
{
    public readonly int N;
    private void* _raw;
    private readonly float* _buf;
    private IntPtr _plan, _plan2;

    /// <param name="withOpposite">Crea anche il piano nella direzione opposta sullo stesso buffer
    /// (come four2a chiamata con i due segni sullo stesso array).</param>
    public FftwC2C(int n, int sign, bool withOpposite = false, uint flags = Fftw.EstimatePatient)
    {
        N = n;
        _raw = NativeMemory.AlignedAlloc((nuint)(2 * n * sizeof(float)), 64);
        _buf = (float*)_raw;
        new Span<float>(_buf, 2 * n).Clear();
        lock (Fftw.PlanLock)
        {
            _plan = Fftw.PlanDft1d(n, _buf, _buf, sign, flags);
            if (withOpposite) _plan2 = Fftw.PlanDft1d(n, _buf, _buf, -sign, flags);
        }
        if (_plan == IntPtr.Zero || (withOpposite && _plan2 == IntPtr.Zero)) throw new InvalidOperationException("FFTW: pianificazione fallita");
    }

    /// <summary>2N float interleaved.</summary>
    public Span<float> Data => new(_buf, 2 * N);

    public float* Pointer => _buf;

    public void Execute() => Fftw.Execute(_plan);

    /// <summary>Trasformata nella direzione opposta (richiede withOpposite).</summary>
    public void ExecuteOpposite() => Fftw.Execute(_plan2);

    public void Dispose()
    {
        if (_plan != IntPtr.Zero) { lock (Fftw.PlanLock) Fftw.DestroyPlan(_plan); _plan = IntPtr.Zero; }
        if (_plan2 != IntPtr.Zero) { lock (Fftw.PlanLock) Fftw.DestroyPlan(_plan2); _plan2 = IntPtr.Zero; }
        if (_raw != null) { NativeMemory.AlignedFree(_raw); _raw = null; }
        GC.SuppressFinalize(this);
    }

    ~FftwC2C() => Dispose();
}

/// <summary>
/// FFT fuori posto con FFTW_ESTIMATE (come wsprd): ingresso e uscita in buffer separati allineati a
/// 64 byte. r2c: N reali -> N/2+1 complessi; c2c: N complessi -> N complessi.
/// </summary>
internal sealed unsafe class FftwOutOfPlace : IDisposable
{
    public const uint Estimate = 64;   // FFTW_ESTIMATE
    public readonly int N;
    private readonly bool _real;
    private void* _in, _out;
    private IntPtr _plan;

    public FftwOutOfPlace(int n, bool real, int sign = -1, uint flags = Estimate)
    {
        N = n; _real = real;
        int nin = real ? n : 2 * n, nout = real ? 2 * (n / 2 + 1) : 2 * n;
        _in = NativeMemory.AlignedAlloc((nuint)(nin * sizeof(float)), 64);
        _out = NativeMemory.AlignedAlloc((nuint)(nout * sizeof(float)), 64);
        new Span<float>(_in, nin).Clear();
        new Span<float>(_out, nout).Clear();
        lock (Fftw.PlanLock)
            _plan = real ? Fftw.PlanDftR2C1d(n, (float*)_in, (float*)_out, flags)
                         : Fftw.PlanDft1d(n, (float*)_in, (float*)_out, sign, flags);
        if (_plan == IntPtr.Zero) throw new InvalidOperationException("FFTW: pianificazione fallita");
    }

    public Span<float> In => new(_in, _real ? N : 2 * N);
    public Span<float> Out => new(_out, _real ? 2 * (N / 2 + 1) : 2 * N);

    public void Execute() => Fftw.Execute(_plan);

    public void Dispose()
    {
        if (_plan != IntPtr.Zero) { lock (Fftw.PlanLock) Fftw.DestroyPlan(_plan); _plan = IntPtr.Zero; }
        if (_in != null) { NativeMemory.AlignedFree(_in); _in = null; }
        if (_out != null) { NativeMemory.AlignedFree(_out); _out = null; }
        GC.SuppressFinalize(this);
    }

    ~FftwOutOfPlace() => Dispose();
}

/// <summary>Funzioni della UCRT usate da gfortran/mingw dove .NET non ha un equivalente identico.</summary>
internal static partial class Crt
{
    [LibraryImport("ucrtbase", EntryPoint = "log10")]
    [SuppressGCTransition]
    public static partial double Log10(double x);

    /// <summary>_hypot in doppia precisione: mingw implementa hypotf/cabsf come (float)_hypot(x,y).</summary>
    [LibraryImport("ucrtbase", EntryPoint = "_hypot")]
    [SuppressGCTransition]
    public static partial double Hypot(double x, double y);

    /// <summary>|z| per un complesso a singola precisione, come ABS(complex) di gfortran.</summary>
    public static float CAbs(float re, float im) => (float)Hypot(re, im);
}
