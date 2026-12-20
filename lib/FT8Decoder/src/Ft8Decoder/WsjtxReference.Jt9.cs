using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>Decodifica JT9 come la passa jt9_decode al callback di decoder.f90.</summary>
public readonly record struct Jt9RefDecode(float Sync, int Snr, float Dt, float Freq, int Drift, string Message);

/// <summary>Routine JT9 originali di WSJT-X 3.0.2 nella DLL nativa (riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    public const int Jt9NsMax = 6827;

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt9w_gen9")]
    private static partial void Gen9Native(byte* msg, int ichk, byte* msgsent, int* itone, out int itype);

    /// <summary>gen9 originale: 85 toni, messaggio inviato (22 caratteri), itype.</summary>
    public static string Gen9(string msg, Span<int> itone, out int itype)
    {
        var m = C(msg, 22);
        var sent = new byte[23];
        fixed (byte* pm = m, ps = sent)
        fixed (int* pt = itone)
            Gen9Native(pm, 0, ps, pt, out itype);
        return Encoding.Latin1.GetString(sent, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt9w_interleave9")]
    private static partial void Interleave9Native(sbyte* ia, int ndir, sbyte* ib);

    public static void Interleave9(ReadOnlySpan<sbyte> ia, int ndir, Span<sbyte> ib)
    {
        fixed (sbyte* pa = ia, pb = ib) Interleave9Native(pa, ndir, pb);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt9w_fano")]
    private static partial void Jt9FanoNative(sbyte* soft, int limit, out int nlim, byte* msg);

    /// <summary>jt9fano originale su 207 simboli soft.</summary>
    public static string Jt9Fano(ReadOnlySpan<sbyte> soft, int limit, out int nlim)
    {
        var m = new byte[22];
        fixed (sbyte* ps = soft)
        fixed (byte* pm = m)
            Jt9FanoNative(ps, limit, out nlim, pm);
        return Encoding.Latin1.GetString(m);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt9w_symspec")]
    private static partial int Jt9SymspecNative(short* id2, int npts, int nhsym, int lowsl, float* ss, float* savg);

    /// <summary>symspec chiamato come la GUI per nhsym mezzi simboli: ss[j + 184*i] (j = mezzo simbolo, i = bin).</summary>
    public static void Jt9Symspec(ReadOnlySpan<short> id2, int nhsym, bool lowSidelobes, float[] ss, float[] savg)
    {
        fixed (short* pw = id2)
        fixed (float* ps = ss, pa = savg)
            Jt9SymspecNative(pw, id2.Length, nhsym, lowSidelobes ? 1 : 0, ps, pa);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt9w_sync9")]
    private static partial void Jt9Sync9Native(float* ss, int nzhsym, int lag1, int lag2, int ia, int ib, float* ccfred, float* red2, out int ipk);

    public static int Jt9Sync9(float[] ss, int nzhsym, int lag1, int lag2, int ia, int ib, float[] ccfred, float[] red2)
    {
        fixed (float* ps = ss, pc = ccfred, pr = red2)
        {
            Jt9Sync9Native(ps, nzhsym, lag1, lag2, ia, ib, pc, pr, out int ipk);
            return ipk;
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt9w_softsym")]
    private static partial void Jt9SoftsymNative(int npts8, int newdat, float fpk, out float syncpk, out float snrdb, out float xdt,
        out float freq, out float drift, out float a3, out float schk, sbyte* soft);

    /// <summary>softsym sull'audio caricato dall'ultima <see cref="Jt9Symspec"/> o <see cref="Jt9DecodeRef"/>.</summary>
    public static void Jt9Softsym(int npts8, bool newdat, float fpk, out float syncpk, out float snrdb, out float xdt, out float freq,
        out float drift, out float a3, out float schk, Span<sbyte> soft)
    {
        fixed (sbyte* p = soft)
            Jt9SoftsymNative(npts8, newdat ? 1 : 0, fpk, out syncpk, out snrdb, out xdt, out freq, out drift, out a3, out schk, p);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Jt9Callback(nint user, float sync, int nsnr, float dt, float freq, int ndrift, byte* msg);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt9w_decode")]
    private static partial int Jt9DecodeNative(short* id2, int npts, int nhsym, int lowsl, int nfqso, int nfa, int nfsplit, int nfb,
        int ntol, int nagain, int ndepth, int nsubmode, nint cb, nint user);

    /// <summary>
    /// Decoder JT9 originale come la GUI di WSJT-X: symspec per nhsym (173) mezzi simboli, poi
    /// jt9_decode%decode (nmode 9) con nzhsym = nhsym e npts8 = nhsym*6912/16. Thread con stack ampio.
    /// </summary>
    public static List<Jt9RefDecode> Jt9DecodeRef(ReadOnlySpan<short> id2, Dsp.Jt9Options o)
    {
        var list = new List<Jt9RefDecode>();
        var wave = id2.ToArray();
        var t = new Thread(() =>
        {
            Jt9Callback cb = (_, sync, nsnr, dt, freq, ndrift, msg) =>
                list.Add(new Jt9RefDecode(sync, nsnr, dt, freq, ndrift, Encoding.Latin1.GetString(msg, 22)));
            nint fp = Marshal.GetFunctionPointerForDelegate(cb);
            fixed (short* pw = wave)
                Jt9DecodeNative(pw, wave.Length, o.NHSym, o.LowSidelobes ? 1 : 0, o.NfQso, o.Nfa, o.Nfa, o.Nfb, o.Ntol,
                    o.Again ? 1 : 0, o.Depth, o.SubMode, fp, 0);
            GC.KeepAlive(cb);
        }, 64 * 1024 * 1024);
        t.Start();
        t.Join();
        return list;
    }
}
