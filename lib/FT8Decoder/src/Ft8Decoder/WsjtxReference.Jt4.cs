using System.Runtime.InteropServices;
using System.Text;
using Ft8Decoder.Codec;

namespace Ft8Decoder;

/// <summary>Una riga del decoder JT4 della DLL (kind 0 = jt4_decoded, 1 = jt4_average) con i valori passati al callback.</summary>
public readonly record struct Jt4RefLine(int Kind, string Line, int Snr, float Dt, int Freq, float Qual, int Ich, int Ave);

/// <summary>Routine JT4 originali di WSJT-X 3.0.2 nella DLL nativa (riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Jt4Callback(nint user, int kind, byte* line, int snr, float dt, int freq, float qual, int ich, int ave);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_decode")]
    private static partial int Jt4DecodeNative(short* id2, int npts, int nutc, int nfqso, int ntol, int ndepth, int minsync, int minw,
        int nsubmode, int nclearave, byte* mycall, byte* hiscall, byte* hisgrid, byte* datadir, nint cb, nint user);

    /// <summary>
    /// Un periodo JT4 come decoder.f90 in jt9.exe (wav11 + jt4_decoder%decode). Lo stato SAVE della DLL resta
    /// fra le chiamate (come in jt9.exe); <paramref name="dataDir"/> e' la cartella di CALL3.TXT.
    /// </summary>
    public static List<Jt4RefLine> Jt4DecodeRef(ReadOnlySpan<short> id2, int nutc, Dsp.Jt4Options o)
    {
        var list = new List<Jt4RefLine>();
        var wave = id2.ToArray();
        var my = C(o.MyCall, 12); var his = C(o.HisCall, 12); var grid = C(o.HisGrid, 6);
        var dir = C(o.DataDir ?? EmptyDataDir(), 500);
        RunBig(() =>
        {
            Jt4Callback cb = (_, kind, line, snr, dt, freq, qual, ich, ave) =>
            {
                int n = 0;
                while (n < 80 && line[n] != 0) n++;
                list.Add(new Jt4RefLine(kind, Encoding.Latin1.GetString(line, n).TrimEnd(), snr, dt, freq, qual, ich, ave));
            };
            nint fp = Marshal.GetFunctionPointerForDelegate(cb);
            fixed (short* pw = wave)
            fixed (byte* pm = my, ph = his, pg = grid, pd = dir)
                Jt4DecodeNative(pw, wave.Length, nutc, o.NfQso, o.Ntol, o.Depth, o.MinSync, o.MinW, o.SubMode, o.ClearAverage ? 1 : 0,
                    pm, ph, pg, pd, fp, 0);
            GC.KeepAlive(cb);
        });
        return list;
    }

    // deep4 apre data_dir/CALL3.TXT con status='unknown' (lo crea se manca): senza cartella se ne usa una temporanea vuota
    private static string EmptyDataDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "ft8decoder-jt4-nocall3");
        Directory.CreateDirectory(d);
        return d;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_gen4")]
    private static partial void Gen4Native(byte* msg, int ichk, byte* msgsent, int* itone, out int itype);

    /// <summary>gen4 originale: 206 toni (0..3), messaggio inviato (22 caratteri), itype.</summary>
    public static string Gen4(string msg, Span<int> itone, out int itype, int ichk = 0)
    {
        var m = C(F.Fix(msg, 22), 22);
        var sent = new byte[23];
        fixed (byte* pm = m, ps = sent)
        fixed (int* pt = itone)
            Gen4Native(pm, ichk, ps, pt, out itype);
        return Encoding.Latin1.GetString(sent, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_encode4")]
    private static partial void Encode4Native(byte* msg, int* ncode);

    public static void Encode4(string msg, Span<int> ncode)
    {
        var m = C(F.Fix(msg, 22), 22);
        fixed (byte* pm = m)
        fixed (int* pc = ncode)
            Encode4Native(pm, pc);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_extract4")]
    private static partial void Extract4Native(float* sym0, out int ncount, byte* decoded);

    public static string Extract4(ReadOnlySpan<float> sym0, out int ncount)
    {
        var d = new byte[23];
        fixed (float* ps = sym0)
        fixed (byte* pd = d)
            Extract4Native(ps, out ncount, pd);
        return Encoding.Latin1.GetString(d, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_wav11")]
    private static partial int Wav11Native(short* id2, int npts, float* dd);

    /// <summary>wav11 su npts campioni: restituisce i campioni a 11025 Hz.</summary>
    public static float[] Jt4Wav11(ReadOnlySpan<short> id2, int npts)
    {
        var w = new short[Math.Max(npts, id2.Length)];
        id2.CopyTo(w);
        var dd = new float[npts];
        int n = 0;
        RunBig(() =>
        {
            fixed (short* pw = w)
            fixed (float* pd = dd)
                n = Wav11Native(pw, npts, pd);
        });
        return dd[..n];
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_lpf1")]
    private static partial int Lpf1Native(float* dd, int jz, float* dat);

    public static float[] Jt4Lpf1(float[] dd)
    {
        var dat = new float[dd.Length];
        int n = 0;
        RunBig(() =>
        {
            fixed (float* pd = dd, pt = dat)
                n = Lpf1Native(pd, dd.Length, pt);
        });
        return dat[..n];
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_sync4")]
    private static partial void Sync4Native(float* dat, int jz, int ntol, int nfqso, int mode4, int minwidth,
        out float dtx, out float dfx, out float snrx, out float snrsync, out float flip, out float width);

    public static void Jt4Sync4(float[] dat, int ntol, int nfqso, int mode4, int minwidth,
        out float dtx, out float dfx, out float snrx, out float snrsync, out float flip, out float width)
    {
        float a = 0, b = 0, c = 0, d = 0, e = 0, g = 0;
        RunBig(() =>
        {
            fixed (float* p = dat)
                Sync4Native(p, dat.Length, ntol, nfqso, mode4, minwidth, out a, out b, out c, out d, out e, out g);
        });
        dtx = a; dfx = b; snrx = c; snrsync = d; flip = e; width = g;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_decode4")]
    private static partial void Decode4Native(float* dat, int npts, float dtx, int nfreq, float flip, int mode4, int ndepth, int minw,
        byte* decoded, out int nfano, out int ich, float* rsym);

    /// <summary>decode4 senza ricerca profonda; rsym riceve rsymbol(207,7).</summary>
    public static string Jt4Decode4(float[] dat, float dtx, int nfreq, float flip, int mode4, int ndepth, int minw,
        out int nfano, out int ich, float[] rsym)
    {
        var d = new byte[23];
        int nf = 0, ic = 0;
        RunBig(() =>
        {
            fixed (float* p = dat, pr = rsym)
            fixed (byte* pd = d)
                Decode4Native(p, dat.Length, dtx, nfreq, flip, mode4, ndepth, minw, pd, out nf, out ic, pr);
        });
        nfano = nf; ich = ic;
        return Encoding.Latin1.GetString(d, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_getsnr")]
    private static partial void GetSnrNative(float* dat, int npts, int mode4, float dtx, byte* decoded, out int nsnr);

    public static int Jt4GetSnr(float[] dat, int mode4, float dtx, string decoded)
    {
        var m = C(F.Fix(decoded, 22), 22);
        int s = 0;
        RunBig(() =>
        {
            fixed (float* p = dat)
            fixed (byte* pm = m)
                GetSnrNative(p, dat.Length, mode4, dtx, pm, out s);
        });
        return s;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt4w_deep4")]
    private static partial void Deep4Native(float* sym0, int neme, float flip, byte* mycall, byte* hiscall, byte* hisgrid, byte* datadir,
        byte* decoded, out float qual);

    public static string Jt4Deep4(ReadOnlySpan<float> sym206, float flip, string mycall, string hiscall, string hisgrid, string? dataDir, out float qual)
    {
        var s = sym206[..206].ToArray();
        var my = C(mycall, 12); var his = C(hiscall, 12); var grid = C(hisgrid, 6);
        var dir = C(dataDir ?? EmptyDataDir(), 500);
        var d = new byte[23];
        float q = 0;
        RunBig(() =>
        {
            fixed (float* p = s)
            fixed (byte* pm = my, ph = his, pg = grid, pd = dir, pr = d)
                Deep4Native(p, 0, flip, pm, ph, pg, pd, pr, out q);
        });
        qual = q;
        return Encoding.Latin1.GetString(d, 0, 22);
    }
}
