using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>Riga di mskrtd della DLL: campi della riga i6.6,i4,f5.1,i5,a4,a37 e la riga intera.</summary>
public readonly record struct Msk144RefDecode(int Utc, int Snr, string T, int Freq, string Sym, string Message, string Line);

/// <summary>Routine MSK144 originali di WSJT-X 3.0.2 nella DLL nativa (riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    /// <summary>mskrtd usa array grandi sullo stack (msk144sync: 440 kB): thread con stack ampio.</summary>
    private static void RunBig(Action a)
    {
        Exception? err = null;
        var t = new Thread(() => { try { a(); } catch (Exception e) { err = e; } }, 64 * 1024 * 1024);
        t.Start();
        t.Join();
        if (err != null) throw err;
    }

    private static Msk144RefDecode ParseMskLine(string line) => new(
        int.Parse(line[..6], CultureInfo.InvariantCulture), int.Parse(line[6..10], CultureInfo.InvariantCulture),
        line[10..15].Trim(), int.Parse(line[15..20], CultureInfo.InvariantCulture), line[20..24], line[24..61].TrimEnd(), line[..61]);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_rtd")]
    private static partial void MskRtdNative(short* id2, int nutc0, float tsec, int ntol, int nrxfreq, int ndepth, byte* mycall, byte* hiscall,
        int bshmsg, int bswl, byte* line);

    /// <summary>Una chiamata di mskrtd (7168 campioni); null se non c'e' riga.</summary>
    public static Msk144RefDecode? MskRtd(ReadOnlySpan<short> id2, int nutc0, float tsec, Dsp.Msk144Options o)
    {
        var w = id2[..7168].ToArray();
        var my = C(o.MyCall, 12); var his = C(o.HisCall, 12);
        var line = new byte[80];
        RunBig(() =>
        {
            fixed (short* pw = w)
            fixed (byte* pm = my, ph = his, pl = line)
                MskRtdNative(pw, nutc0, tsec, o.Ntol, o.RxFrequencyHz, o.Depth, pm, ph, o.ShortMessages ? 1 : 0, o.Swl ? 1 : 0, pl);
        });
        if (line[0] == 0) return null;
        return ParseMskLine(Encoding.Latin1.GetString(line));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MskCallback(nint user, byte* line);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_period")]
    private static partial void MskPeriodNative(short* id2, int npts, int nutc0, int ntrperiod, int ntol, int nrxfreq, int ndepth,
        byte* mycall, byte* hiscall, int bshmsg, int bswl, nint cb, nint user);

    /// <summary>Un periodo come la GUI: hspec a k = 3584*n, mskrtd sugli ultimi 7168 campioni.</summary>
    public static List<Msk144RefDecode> MskPeriod(ReadOnlySpan<short> samples, int nutc0, int trPeriod, Dsp.Msk144Options o)
    {
        var list = new List<Msk144RefDecode>();
        var w = samples.ToArray();
        var my = C(o.MyCall, 12); var his = C(o.HisCall, 12);
        RunBig(() =>
        {
            MskCallback cb = (_, line) => list.Add(ParseMskLine(Encoding.Latin1.GetString(line, 80)));
            nint fp = Marshal.GetFunctionPointerForDelegate(cb);
            fixed (short* pw = w)
            fixed (byte* pm = my, ph = his)
                MskPeriodNative(pw, w.Length, nutc0, trPeriod, o.Ntol, o.RxFrequencyHz, o.Depth, pm, ph,
                    o.ShortMessages ? 1 : 0, o.Swl ? 1 : 0, fp, 0);
            GC.KeepAlive(cb);
        });
        return list;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_reset")]
    private static partial void MskResetNative();

    /// <summary>mskrtd ripartira' dallo stato iniziale alla prossima chiamata; tabelle di packjt77 azzerate.</summary>
    public static void MskReset() => RunBig(MskResetNative);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_gen")]
    private static partial void MskGenNative(byte* msg, int ichk, byte* msgsent, int* itone, out int itype);

    /// <summary>genmsk_128_90 originale (stato di packjt77 della DLL).</summary>
    public static string MskGen(string msg, int ichk, Span<int> itone, out int itype)
    {
        var m = C(msg, 37);
        var sent = new byte[38];
        int it;
        fixed (byte* pm = m, ps = sent)
        fixed (int* pt = itone)
            MskGenNative(pm, ichk, ps, pt, out it);
        itype = it;
        return Encoding.Latin1.GetString(sent, 0, 37);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_bp128")]
    private static partial void MskBp128Native(float* llr, int maxit, byte* msg77, byte* cw, out int nharderror, out int iter);

    public static int MskBp128(ReadOnlySpan<float> llr, int maxit, Span<byte> msg77, Span<byte> cw, out int iter)
    {
        fixed (float* pl = llr)
        fixed (byte* pm = msg77, pc = cw)
        {
            MskBp128Native(pl, maxit, pm, pc, out int nh, out iter);
            return nh;
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_bp40")]
    private static partial void MskBp40Native(float* llr, int maxit, byte* decoded, out int niter);

    public static int MskBp40(ReadOnlySpan<float> llr, int maxit, Span<byte> decoded)
    {
        fixed (float* pl = llr)
        fixed (byte* pd = decoded)
        {
            MskBp40Native(pl, maxit, pd, out int n);
            return n;
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_enc128")]
    private static partial void MskEnc128Native(byte* msg77, byte* cw);

    public static void MskEnc128(ReadOnlySpan<byte> msg77, Span<byte> cw)
    {
        fixed (byte* pm = msg77, pc = cw) MskEnc128Native(pm, pc);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_enc40")]
    private static partial void MskEnc40Native(byte* msg16, byte* cw);

    public static void MskEnc40(ReadOnlySpan<byte> msg16, Span<byte> cw)
    {
        fixed (byte* pm = msg16, pc = cw) MskEnc40Native(pm, pc);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_analytic")]
    private static partial void MskAnalyticNative(float* d, int npts, int nfft, float* c);

    /// <summary>analytic(d, 7168, 8192): 8192 complessi interleaved.</summary>
    public static void MskAnalytic(ReadOnlySpan<float> d, float[] c)
    {
        var dd = d.ToArray();
        RunBig(() => { fixed (float* pd = dd, pc = c) MskAnalyticNative(pd, dd.Length, 8192, pc); });
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_spd144")]
    private static partial void MskSpd144Native(float* cbig, int n, int ntol, float fc, out int nsuccess, byte* msg, out float fret,
        out float tret, out int navg, float* ct, float* softbits);

    /// <summary>msk144spd su n complessi interleaved.</summary>
    public static int MskSpd144(float[] cbig, int n, int ntol, float fc, out string msg, out float fret, out float tret)
    {
        var m = new byte[37];
        var ct = new float[2 * 864]; var sb = new float[144];
        int ns = 0; float fr = 0, tr = 0;
        RunBig(() =>
        {
            fixed (float* pc = cbig, pct = ct, ps = sb)
            fixed (byte* pm = m)
                MskSpd144Native(pc, n, ntol, fc, out ns, pm, out fr, out tr, out _, pct, ps);
        });
        msg = Encoding.Latin1.GetString(m);
        fret = fr; tret = tr;
        return ns;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_sync144")]
    private static partial void MskSync144Native(float* cdat, int nframes, int ntol, float delf, int* navmask, int npeaks, float fc,
        out float fest, int* npklocs, out int nsuccess, out float xmax, float* c);

    public static int MskSync144(float[] cdat, int nframes, int ntol, float delf, int[] navmask, float fc, out float fest, int[] npk,
        out float xmax, float[] c)
    {
        int ns = 0; float fe = 0, xm = 0;
        RunBig(() =>
        {
            fixed (float* pd = cdat, pc = c)
            fixed (int* pn = navmask, pk = npk)
                MskSync144Native(pd, nframes, ntol, delf, pn, 2, fc, out fe, pk, out ns, out xm, pc);
        });
        fest = fe; xmax = xm;
        return ns;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "mskw_frame144")]
    private static partial void MskFrame144Native(float* c, float* softbits, byte* msg, out int nsuccess);

    public static int MskFrame144(float[] c, float[] softbits, out string msg)
    {
        var m = new byte[37];
        int ns;
        fixed (float* pc = c, ps = softbits)
        fixed (byte* pm = m)
            MskFrame144Native(pc, ps, pm, out ns);
        msg = Encoding.Latin1.GetString(m);
        return ns;
    }
}
