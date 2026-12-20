using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>Routine Q65 originali di WSJT-X 3.0.2 nella DLL nativa (riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    private static bool _q65DirSet;

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_set_dir")]
    private static partial void Q65SetDirNative(byte* dir);

    private static void EnsureQ65Dir()
    {
        if (_q65DirSet) return;
        string dir = Path.Combine(Path.GetTempPath(), "ft8decoder-q65ref");
        Directory.CreateDirectory(dir);
        var d = Encoding.ASCII.GetBytes(dir + "\0");
        fixed (byte* p = d) Q65SetDirNative(p);
        _q65DirSet = true;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_genq65")]
    private static partial void GenQ65Native(byte* msg, byte* msgsent, int* itone, out int i3, out int n3);

    /// <summary>genq65 originale: messaggio inviato (37 caratteri) e 85 toni.</summary>
    public static string GenQ65(string msg, Span<int> itone, out int i3, out int n3)
    {
        var m = C(msg, 37);
        var sent = new byte[38];
        fixed (byte* pm = m, ps = sent)
        fixed (int* pt = itone)
            GenQ65Native(pm, ps, pt, out i3, out n3);
        return Encoding.ASCII.GetString(sent, 0, 37);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_genwave")]
    private static partial void GenWaveNative(int* itone, int nsym, int nsps, int nwave, float fsample, double tonespacing, float f0, float* wave);

    /// <summary>genwave originale (reale).</summary>
    public static void GenWave(ReadOnlySpan<int> itone, int nsym, int nsps, float fsample, double toneSpacing, float f0, Span<float> wave)
    {
        fixed (int* pt = itone)
        fixed (float* pw = wave)
            GenWaveNative(pt, nsym, nsps, wave.Length, fsample, toneSpacing, f0, pw);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_enc")]
    private static partial void Q65EncNative(int* dgen, int* codeword);

    public static void Q65Encode(ReadOnlySpan<int> dgen, Span<int> codeword)
    {
        fixed (int* pd = dgen, pc = codeword) Q65EncNative(pd, pc);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_intrinsics")]
    private static partial void Q65IntrinsicsNative(float* s3, int submode, float b90ts, int fading, float* s3prob);

    public static void Q65Intrinsics(ReadOnlySpan<float> s3, int submode, float b90ts, int fading, Span<float> s3prob)
    {
        fixed (float* ps = s3, pp = s3prob) Q65IntrinsicsNative(ps, submode, b90ts, fading, pp);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_dec")]
    private static partial void Q65DecNative(float* s3, float* s3prob, int* apmask, int* apsymbols, int maxiters,
        out float esnodb, int* xdec, out int irc);

    /// <summary>q65_dec (q65_subs.c): decodifica + Es/No. Restituisce irc.</summary>
    public static int Q65Dec(ReadOnlySpan<float> s3, ReadOnlySpan<float> s3prob, ReadOnlySpan<int> apmask, ReadOnlySpan<int> apsymbols,
        int maxiters, out float esnodb, Span<int> xdec)
    {
        int irc;
        fixed (float* ps = s3, pp = s3prob)
        fixed (int* pm = apmask, pa = apsymbols, px = xdec)
            Q65DecNative(ps, pp, pm, pa, maxiters, out esnodb, px, out irc);
        return irc;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_dec_fullaplist")]
    private static partial void Q65DecFullApListNative(float* s3, float* s3prob, int* codewords, int ncw,
        out float esnodb, int* xdec, out float plog, out int irc);

    public static int Q65DecFullApList(ReadOnlySpan<float> s3, ReadOnlySpan<float> s3prob, ReadOnlySpan<int> codewords, int ncw,
        out float esnodb, Span<int> xdec, out float plog)
    {
        int irc;
        fixed (float* ps = s3, pp = s3prob)
        fixed (int* pc = codewords, px = xdec)
            Q65DecFullApListNative(ps, pp, pc, ncw, out esnodb, px, out plog, out irc);
        return irc;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_set_list")]
    private static partial void Q65SetListNative(byte* mycall, byte* hiscall, byte* hisgrid, int* codewords, out int ncw);

    /// <summary>q65_set_list: codewords 63*206.</summary>
    public static int Q65SetList(string myCall, string hisCall, string hisGrid, Span<int> codewords)
    {
        int ncw;
        var m = C(myCall, 12); var h = C(hisCall, 12); var g = C(hisGrid, 6);
        fixed (byte* pm = m, ph = h, pg = g)
        fixed (int* pc = codewords)
            Q65SetListNative(pm, ph, pg, pc, out ncw);
        return ncw;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_ap")]
    private static partial void Q65ApNative(int nqsoprog, int ipass, int ncontest, int lapcqonly, int* apsym0, out int iaptype,
        int* apmask, int* apsymbols);

    public static int Q65Ap(int nqsoprog, int ipass, int ncontest, bool apCqOnly, ReadOnlySpan<int> apsym0, Span<int> apmask, Span<int> apsymbols)
    {
        int t;
        fixed (int* pa = apsym0, pm = apmask, ps = apsymbols)
            Q65ApNative(nqsoprog, ipass, ncontest, apCqOnly ? 1 : 0, pa, out t, pm, ps);
        return t;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_ana64")]
    private static partial void Ana64Native(short* iwave, int npts, float* c0);

    /// <summary>ana64: c0 interleaved, 2*npts float (la seconda meta' resta sporca come in WSJT-X).</summary>
    public static void Ana64(ReadOnlySpan<short> iwave, int npts, Span<float> c0)
    {
        // four2a pianifica sull'indirizzo del buffer: serve memoria allineata come gli allocatable Fortran
        // (un array .NET non allineato a 16 byte porterebbe FFTW a un piano senza SIMD).
        if (!_ana64Buf.TryGetValue(npts, out nint buf))
            _ana64Buf[npts] = buf = (nint)System.Runtime.InteropServices.NativeMemory.AlignedAlloc((nuint)(8 * npts), 64);
        fixed (short* pw = iwave)
            Ana64Native(pw, npts, (float*)buf);
        new ReadOnlySpan<float>((float*)buf, 2 * npts).CopyTo(c0);
    }

    private static readonly Dictionary<int, nint> _ana64Buf = [];

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_spec64")]
    private static partial void Spec64Native(float* c0, int npts, int nsps, int modeQ65, int jpk, float* s3, int ll);

    public static void Spec64(ReadOnlySpan<float> c0, int npts, int nsps, int modeQ65, int jpk, Span<float> s3, int ll)
    {
        fixed (float* pc = c0, ps = s3) Spec64Native(pc, npts, nsps, modeQ65, jpk, ps, ll);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_twkfreq")]
    private static partial void TwkFreqNative(float* c3, float* c4, int npts, float fsample, float* a);

    public static void TwkFreq(ReadOnlySpan<float> c3, Span<float> c4, int npts, float fsample, ReadOnlySpan<float> a)
    {
        fixed (float* p3 = c3, p4 = c4, pa = a) TwkFreqNative(p3, p4, npts, fsample, pa);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_symspec")]
    private static partial void SymSpecNative(short* iwave, int ntrperiod, int nsubmode, float* s1, int maxsize, out int iz, out int jz);

    /// <summary>q65_symspec (senza media): s1(iz,jz) per colonne.</summary>
    public static float[] Q65SymSpec(ReadOnlySpan<short> iwave, int ntrperiod, int nsubmode, out int iz, out int jz)
    {
        SymSpecNative(null, ntrperiod, nsubmode, null, 0, out iz, out jz);
        var s1 = new float[iz * jz];
        fixed (short* pw = iwave)
        fixed (float* ps = s1)
            SymSpecNative(pw, ntrperiod, nsubmode, ps, s1.Length, out iz, out jz);
        return s1;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_candidates")]
    private static partial void Q65CandidatesNative(out int ncand, float* cand);

    /// <summary>Candidati dell'ultima q65_ccf_22: cand(20,3) per colonne (snr, xdt, f).</summary>
    public static int Q65Candidates(Span<float> cand)
    {
        int n;
        fixed (float* pc = cand) Q65CandidatesNative(out n, pc);
        return n;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_navg")]
    private static partial void Q65NavgNative(int* n);

    public static (int Even, int Odd) Q65Navg()
    {
        int* n = stackalloc int[2];
        Q65NavgNative(n);
        return (n[0], n[1]);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Q65Callback(nint user, int nutc, float snr1, int nsnr, float dt, float freq, int idec, int nused, byte* msg);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "q65w_decode")]
    private static partial int Q65DecodeNative(short* iwave, int nutc, int ntrperiod, int nsubmode, int nfqso, int ntol, int ndepth,
        int nfa, int nfb, ref int lclearave, int singleDecode, int lagain, int maxDrift, int lnewdat, float emedelay,
        byte* mycall, byte* hiscall, byte* hisgrid, int nqsoprog, int ncontest, int lapcqonly, out int navg0, int* nqf, nint cb, nint user);

    /// <summary>Decoder Q65 originale (q65_decode%decode come in decoder.f90, nqd=1).</summary>
    public static List<Q65Decode> Q65DecodeRef(ReadOnlySpan<short> iwave, Dsp.Q65DecodeOptions o, int nutc, bool newData = true,
        bool clearAverage = false, bool singleDecode = false, bool again = false)
    {
        EnsureQ65Dir();
        var list = new List<Q65Decode>();
        Q65Callback cb = (_, _, snr1, nsnr, dt, freq, idec, nused, msg) =>
            list.Add(new Q65Decode(nsnr, snr1, dt, freq, idec, nused, Encoding.ASCII.GetString(msg, 37).TrimEnd()));
        int npts = o.TrPeriod * 12000;
        var buf = new short[npts];
        iwave[..Math.Min(iwave.Length, npts)].CopyTo(buf);
        var mc = C(o.MyCall, 12); var hc = C(o.HisCall, 12); var hg = C(o.HisGrid, 6);
        int clr = clearAverage ? 1 : 0;
        int* nqf = stackalloc int[20];
        nint fp = Marshal.GetFunctionPointerForDelegate(cb);
        fixed (short* pw = buf)
        fixed (byte* pm = mc, ph = hc, pg = hg)
            Q65DecodeNative(pw, nutc, o.TrPeriod, o.SubMode, o.NfQso, o.Ntol, o.Depth, o.Nfa, o.Nfb, ref clr,
                singleDecode ? 1 : 0, again ? 1 : 0, o.MaxDrift, newData ? 1 : 0, o.EmeDelay, pm, ph, pg,
                o.QsoProgress, o.Contest, o.ApCqOnly ? 1 : 0, out _, nqf, fp, 0);
        GC.KeepAlive(cb);
        return list;
    }
}
