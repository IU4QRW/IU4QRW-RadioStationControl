using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>Routine FST4/FST4W originali di WSJT-X 3.0.2 nella DLL nativa (riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    private static bool _fst4DirSet;

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_set_dir")]
    private static partial void Fst4SetDirNative(byte* dir);

    /// <summary>Cartella (vuota) per fst4w_calls.txt: la lista FST4W e' letta solo alla prima decodifica.</summary>
    private static void EnsureFst4Dir()
    {
        if (_fst4DirSet) return;
        string dir = Path.Combine(Path.GetTempPath(), "ft8decoder-fst4ref-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        foreach (var f in new[] { "fst4w_calls.txt", "decdata", "fst4_decodes.dat" })
            File.Delete(Path.Combine(dir, f));
        var d = Encoding.ASCII.GetBytes(dir + "\0");
        fixed (byte* p = d) Fst4SetDirNative(p);
        _fst4DirSet = true;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "pk77w_reset")]
    private static partial void Pk77ResetNative();

    /// <summary>
    /// Riporta le tabelle dei nominativi di packjt77 nella DLL allo stato iniziale (da abbinare a un
    /// <see cref="Codec.MessagePacker77"/> nuovo sul lato C#).
    /// </summary>
    public static void ResetPackerTables() => Pk77ResetNative();

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_genfst4")]
    private static partial void GenFst4Native(byte* msg, int ichk, byte* msgsent, sbyte* msgbits, int* itone, ref int iwspr);

    /// <summary>genfst4 originale: messaggio inviato, 101 bit, 160 toni; iwspr in/out (1 = 50 bit + CRC24).</summary>
    public static string GenFst4(string msg, bool ichk, Span<sbyte> msgbits, Span<int> itone, ref int iwspr)
    {
        var m = C(msg, 37);
        var sent = new byte[38];
        fixed (byte* pm = m, ps = sent)
        fixed (sbyte* pb = msgbits)
        fixed (int* pt = itone)
            GenFst4Native(pm, ichk ? 1 : 0, ps, pb, pt, ref iwspr);
        return Encoding.ASCII.GetString(sent, 0, 37);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_tones_from_bits")]
    private static partial void Fst4TonesFromBitsNative(sbyte* msgbits, int* itone, int iwspr);

    public static void Fst4TonesFromBits(ReadOnlySpan<sbyte> msgbits, Span<int> itone, int iwspr)
    {
        var mb = new sbyte[101];
        msgbits[..Math.Min(101, msgbits.Length)].CopyTo(mb);
        fixed (sbyte* pb = mb)
        fixed (int* pt = itone)
            Fst4TonesFromBitsNative(pb, pt, iwspr);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_gen_wave")]
    private static partial void GenFst4WaveNative(int* itone, int nsym, int nsps, int nwave, float fsample, int hmod, float f0,
        int icmplx, float* cwave, float* wave);

    /// <summary>gen_fst4wave reale (icmplx=0): wave di nwave campioni.</summary>
    public static void GenFst4Wave(ReadOnlySpan<int> itone, int nsps, float fsample, int hmod, float f0, Span<float> wave)
    {
        var cw = new float[2 * wave.Length];
        fixed (int* pt = itone)
        fixed (float* pw = wave, pc = cw)
            GenFst4WaveNative(pt, itone.Length, nsps, wave.Length, fsample, hmod, f0, 0, pc, pw);
    }

    /// <summary>gen_fst4wave complessa (icmplx=1): cwave interleaved, 2*nwave float.</summary>
    public static void GenFst4WaveComplex(ReadOnlySpan<int> itone, int nsps, float fsample, int hmod, float f0, Span<float> cwave)
    {
        int nwave = cwave.Length / 2;
        var w = new float[nwave];
        fixed (int* pt = itone)
        fixed (float* pw = w, pc = cwave)
            GenFst4WaveNative(pt, itone.Length, nsps, nwave, fsample, hmod, f0, 1, pc, pw);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_crc24")]
    private static partial int Crc24Native(sbyte* mc, int n);

    public static int Crc24(ReadOnlySpan<sbyte> mc)
    {
        fixed (sbyte* p = mc) return Crc24Native(p, mc.Length);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_encode101")]
    private static partial void Encode240_101Native(sbyte* msg, sbyte* cw);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_encode74")]
    private static partial void Encode240_74Native(sbyte* msg, sbyte* cw);

    public static void Encode240(ReadOnlySpan<sbyte> msg, Span<sbyte> cw)
    {
        fixed (sbyte* pm = msg, pc = cw)
        {
            if (msg.Length == 101) Encode240_101Native(pm, pc);
            else if (msg.Length == 74) Encode240_74Native(pm, pc);
            else throw new ArgumentException("msg: 101 o 74 bit");
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_decode101")]
    private static partial void Decode240_101Native(float* llr, int keff, int maxosd, int norder, sbyte* apmask, sbyte* message,
        sbyte* cw, out int ntype, out int nharderror, out float dmin);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_decode74")]
    private static partial void Decode240_74Native(float* llr, int keff, int maxosd, int norder, sbyte* apmask, sbyte* message,
        sbyte* cw, out int ntype, out int nharderror, out float dmin);

    /// <summary>decode240_101 / decode240_74 (secondo la lunghezza di message: 101 o 74).</summary>
    public static void Decode240(ReadOnlySpan<float> llr, int keff, int maxosd, int norder, ReadOnlySpan<sbyte> apmask,
        Span<sbyte> message, Span<sbyte> cw, out int ntype, out int nharderror, out float dmin)
    {
        fixed (float* pl = llr)
        fixed (sbyte* pa = apmask, pm = message, pc = cw)
        {
            if (message.Length == 101) Decode240_101Native(pl, keff, maxosd, norder, pa, pm, pc, out ntype, out nharderror, out dmin);
            else Decode240_74Native(pl, keff, maxosd, norder, pa, pm, pc, out ntype, out nharderror, out dmin);
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_bitmetrics")]
    private static partial void Fst4BitMetricsNative(float* cd, int nss, float* bitmetrics, float* s4, out int nsyncQual, out int badsync);

    /// <summary>get_fst4_bitmetrics: cd interleaved 2*160*nss; bitmetrics(320,4) e s4(0:3,160) per colonne.</summary>
    public static bool Fst4BitMetrics(ReadOnlySpan<float> cd, int nss, Span<float> bitmetrics, Span<float> s4, out int nsyncQual)
    {
        int bad;
        fixed (float* pc = cd, pb = bitmetrics, ps = s4)
            Fst4BitMetricsNative(pc, nss, pb, ps, out nsyncQual, out bad);
        return bad != 0;
    }

    private static readonly Dictionary<(string, int), nint> _fst4Buf = [];

    /// <summary>Buffer nativo allineato a 64 byte (four2a pianifica sull'indirizzo, come per gli allocatable Fortran).</summary>
    private static float* AlignedBuf(string name, int floats)
    {
        if (!_fst4Buf.TryGetValue((name, floats), out nint b))
            _fst4Buf[(name, floats)] = b = (nint)NativeMemory.AlignedAlloc((nuint)(4 * floats), 64);
        return (float*)b;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_bigfft")]
    private static partial void Fst4BigFftNative(short* iwave, int nfft1, int ndropmax, int npct, float* cbig);

    /// <summary>blanker + four2a r2c: cbig interleaved, nfft1+2 float. iwave (nfft1 campioni) e' modificato come in WSJT-X.</summary>
    public static void Fst4BigFft(Span<short> iwave, int nfft1, int ndropmax, int npct, Span<float> cbig)
    {
        float* b = AlignedBuf("big", nfft1 + 2);
        fixed (short* pw = iwave) Fst4BigFftNative(pw, nfft1, ndropmax, npct, b);
        new ReadOnlySpan<float>(b, nfft1 + 2).CopyTo(cbig);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_candidates")]
    private static partial void Fst4CandidatesNative(float* cbig, int nfft1, int nsps, int hmod, float fs, float fa, float fb,
        int nfa, int nfb, float minsync, out int ncand, float* candidates);

    /// <summary>get_candidates_fst4: candidates(200,5) per colonne.</summary>
    public static int Fst4Candidates(ReadOnlySpan<float> cbig, int nfft1, int nsps, int hmod, float fs, float fa, float fb,
        int nfa, int nfb, float minsync, Span<float> candidates)
    {
        int n;
        fixed (float* pb = cbig, pc = candidates)
            Fst4CandidatesNative(pb, nfft1, nsps, hmod, fs, fa, fb, nfa, nfb, minsync, out n, pc);
        return n;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_downsample")]
    private static partial void Fst4DownsampleNative(float* cbig, int nfft1, int ndown, float f0, float sigbw, float* c1);

    /// <summary>fst4_downsample: c1 interleaved, 2*nfft1/ndown float.</summary>
    public static void Fst4Downsample(ReadOnlySpan<float> cbig, int nfft1, int ndown, float f0, float sigbw, Span<float> c1)
    {
        int n2 = 2 * (nfft1 / ndown);
        float* b = AlignedBuf("c2", n2);
        fixed (float* pb = cbig) Fst4DownsampleNative(pb, nfft1, ndown, f0, sigbw, b);
        new ReadOnlySpan<float>(b, n2).CopyTo(c1);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_sync_search")]
    private static partial void Fst4SyncSearchNative(float* c2, int nfft2, int hmod, float fs2, int nss, int ntrperiod, int nsyncoh,
        float emedelay, out float sbest, out float fcbest, ref int isbest);

    public static void Fst4SyncSearch(ReadOnlySpan<float> c2, int nfft2, int hmod, float fs2, int nss, int ntrperiod, int nsyncoh,
        float emedelay, out float sbest, out float fcbest, ref int isbest)
    {
        fixed (float* p = c2) Fst4SyncSearchNative(p, nfft2, hmod, fs2, nss, ntrperiod, nsyncoh, emedelay, out sbest, out fcbest, ref isbest);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_sync")]
    private static partial float Fst4SyncNative(float* cd0, int i0, float f0, int hmod, int ncoh, int np, int nss, int ntr, float fs);

    public static float Fst4Sync(ReadOnlySpan<float> cd0, int i0, float f0, int hmod, int ncoh, int nss, int ntr, float fs)
    {
        fixed (float* p = cd0) return Fst4SyncNative(p, i0, f0, hmod, ncoh, cd0.Length / 2, nss, ntr, fs);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_baseline")]
    private static partial void Fst4BaselineNative(float* s, int np, int ia, int ib, int npct, float* sbase);

    public static void Fst4Baseline(ReadOnlySpan<float> s, int ia, int ib, int npct, Span<float> sbase)
    {
        fixed (float* ps = s, pb = sbase) Fst4BaselineNative(ps, s.Length, ia, ib, npct, pb);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Fst4Callback(nint user, int nutc, int nsnr, float dt, float freq, int nap, float qual, byte* msg);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fst4w_decode")]
    private static partial int Fst4DecodeNative(short* iwave, int npts, int nutc, int nqsoprog, int nfa, int nfb, int nfqso, int ndepth,
        int ntrperiod, int nexpDecode, int ntol, float emedelay, int lapcqonly, byte* mycall, byte* hiscall, int iwspr, int lprinthash22,
        nint cb, nint user);

    /// <summary>Decoder FST4/FST4W originale (fst4_decode%decode come in decoder.f90).</summary>
    public static List<Fst4Decode> Fst4DecodeRef(ReadOnlySpan<short> iwave, Dsp.Fst4DecodeOptions o, int nutc)
    {
        EnsureFst4Dir();
        var list = new List<Fst4Decode>();
        Fst4Callback cb = (_, _, nsnr, dt, freq, nap, qual, msg) =>
            list.Add(new Fst4Decode(nsnr, dt, freq, nap, qual, Encoding.ASCII.GetString(msg, 37).TrimEnd()));
        var mc = C(o.MyCall, 12); var hc = C(o.HisCall, 12);
        nint fp = Marshal.GetFunctionPointerForDelegate(cb);
        fixed (short* pw = iwave)
        fixed (byte* pm = mc, ph = hc)
            Fst4DecodeNative(pw, iwave.Length, nutc, o.QsoProgress, o.Nfa, o.Nfb, o.NfQso, o.Depth & 3, o.TrPeriod, o.NExpDecode,
                o.Ntol, o.EmeDelay, o.ApCqOnly ? 1 : 0, pm, ph, o.Wspr ? 1 : 0, o.PrintHash22 ? 1 : 0, fp, 0);
        GC.KeepAlive(cb);
        return list;
    }
}
