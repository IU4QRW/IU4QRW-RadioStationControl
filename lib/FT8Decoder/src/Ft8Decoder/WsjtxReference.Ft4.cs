using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>Routine FT4 originali di WSJT-X 3.0.2 nella DLL nativa (riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    public const int Ft4Nmax = 21 * 3456;
    public const int Ft4Ndmax = Ft4Nmax / 18;

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_genft4")]
    private static partial void GenFt4Native(byte* msg, byte* msgsent, byte* msgbits, int* itone);

    /// <summary>genft4 originale: messaggio inviato (37 caratteri), 77 bit rimescolati e 103 toni.</summary>
    public static string GenFt4(string msg, Span<byte> msgbits, Span<int> itone)
    {
        var m = C(msg, 37);
        var sent = new byte[38];
        fixed (byte* pm = m, ps = sent, pb = msgbits)
        fixed (int* pt = itone)
            GenFt4Native(pm, ps, pb, pt);
        return Encoding.ASCII.GetString(sent, 0, 37);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_tones_from_bits")]
    private static partial void Ft4TonesNative(byte* msgbits, int* itone);

    /// <summary>get_ft4_tones_from_77bits originale.</summary>
    public static void Ft4TonesFromBits(ReadOnlySpan<byte> msgbits, Span<int> itone)
    {
        fixed (byte* pb = msgbits)
        fixed (int* pt = itone)
            Ft4TonesNative(pb, pt);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_gen_ft4wave")]
    private static partial void GenFt4WaveNative(int* itone, int nsym, int nsps, float fsample, float f0, int icmplx, float* cwave, float* wave, int nwave);

    /// <summary>gen_ft4wave originale complessa (solo nsps 576): cwave interleaved, 2*nwave float.</summary>
    public static void GenFt4Wave(ReadOnlySpan<int> itone, int nsym, int nsps, float fsample, float f0, Span<float> cwave, int nwave)
    {
        var wave = new float[nwave];
        fixed (int* pt = itone)
        fixed (float* pc = cwave, pw = wave)
            GenFt4WaveNative(pt, nsym, nsps, fsample, f0, 1, pc, pw, nwave);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_gen_ft4wave_tx")]
    private static partial void GenFt4WaveTxNative(int* itone, int nsym, int nsps, float fsample, float f0, float* wave, int nwave);

    /// <summary>gen_ft4wave reale (copia per la trasmissione, solo nsps 2304 a 48000 Hz).</summary>
    public static void GenFt4WaveReal(ReadOnlySpan<int> itone, int nsym, int nsps, float fsample, float f0, Span<float> wave, int nwave)
    {
        fixed (int* pt = itone)
        fixed (float* pw = wave)
            GenFt4WaveTxNative(pt, nsym, nsps, fsample, f0, pw, nwave);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_getcandidates4")]
    private static partial void GetCandidates4Native(float* dd, float fa, float fb, float syncmin, int nfqso, int maxcand,
        float* savg, float* candidate, out int ncand, float* sbase);

    /// <summary>getcandidates4 originale. candidate: 2*maxcand (f, s) per candidato.</summary>
    public static int GetCandidates4(ReadOnlySpan<float> dd, float fa, float fb, float syncmin, int nfqso, int maxcand,
        Span<float> savg, Span<float> candidate, Span<float> sbase)
    {
        int n;
        fixed (float* pd = dd, ps = savg, pc = candidate, pb = sbase)
            GetCandidates4Native(pd, fa, fb, syncmin, nfqso, maxcand, ps, pc, out n, pb);
        return n;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_downsample")]
    private static partial void Ft4DownsampleNative(float* dd, int newdata, float f0, float* c);

    /// <summary>ft4_downsample originale: c interleaved, 2*4032 float.</summary>
    public static void Ft4Downsample(ReadOnlySpan<float> dd, bool newdata, float f0, Span<float> c)
    {
        fixed (float* pd = dd, pc = c)
            Ft4DownsampleNative(pd, newdata ? 1 : 0, f0, pc);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_sync4d")]
    private static partial void Sync4dNative(float* cd0, int i0, float* ctwk, int itwk, out float sync);

    /// <summary>sync4d originale (cd0 2*4032, ctwk 2*64 float interleaved).</summary>
    public static float Sync4d(ReadOnlySpan<float> cd0, int i0, ReadOnlySpan<float> ctwk, int itwk)
    {
        float s;
        fixed (float* pc = cd0, pt = ctwk)
            Sync4dNative(pc, i0, pt, itwk, out s);
        return s;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_bitmetrics")]
    private static partial void Ft4BitmetricsNative(float* cd, float* bitmetrics, out int badsync);

    /// <summary>get_ft4_bitmetrics originale: cd 2*3296 float, bitmetrics 206x3 (per colonna).</summary>
    public static bool Ft4Bitmetrics(ReadOnlySpan<float> cd, Span<float> bitmetrics)
    {
        int bad;
        fixed (float* pc = cd, pb = bitmetrics)
            Ft4BitmetricsNative(pc, pb, out bad);
        return bad != 0;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_subtractft4")]
    private static partial void SubtractFt4Native(float* dd, int* itone, float f0, float dt);

    /// <summary>subtractft4 originale.</summary>
    public static void SubtractFt4(Span<float> dd, ReadOnlySpan<int> itone, float f0, float dt)
    {
        fixed (float* pd = dd)
        fixed (int* pt = itone)
            SubtractFt4Native(pd, pt, f0, dt);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Ft4Callback(nint user, int snr, float dt, float freq, float sync, int nap, float qual, byte* msg);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft4w_decode")]
    private static partial int Ft4DecodeNative(short* iwave, int nfqso, int nfa, int nfb, int ndepth, int nqsoprog, int lapcqonly,
        int ncontest, byte* mycall, byte* hiscall, nint cb, nint user);

    /// <summary>Decoder FT4 originale (ft4_decode) su 72576 campioni.</summary>
    public static List<Ft8Decode> Ft4Decode(ReadOnlySpan<short> iwave, int nfqso = 1500, int nfa = 200, int nfb = 4000, int ndepth = 3,
        int nqsoprog = 0, bool apCqOnly = false, int ncontest = 0, string myCall = "", string hisCall = "")
    {
        var list = new List<Ft8Decode>();
        Ft4Callback cb = (_, snr, dt, freq, sync, nap, qual, msg) =>
            list.Add(new Ft8Decode(snr, dt, freq, sync, nap, qual, Encoding.ASCII.GetString(msg, 37).TrimEnd()));
        var buf = new short[Ft4Nmax];
        iwave[..Math.Min(iwave.Length, Ft4Nmax)].CopyTo(buf);
        var mc = C(myCall, 12); var hc = C(hisCall, 12);
        nint fp = Marshal.GetFunctionPointerForDelegate(cb);
        fixed (short* pw = buf)
        fixed (byte* pm = mc, ph = hc)
            Ft4DecodeNative(pw, nfqso, nfa, nfb, ndepth, nqsoprog, apCqOnly ? 1 : 0, ncontest, pm, ph, fp, 0);
        GC.KeepAlive(cb);
        return list;
    }
}
