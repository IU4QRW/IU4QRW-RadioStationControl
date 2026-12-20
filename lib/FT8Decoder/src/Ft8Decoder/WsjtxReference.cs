using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>
/// Accesso diretto alle routine originali di WSJT-X nella DLL nativa, per verificare
/// il port C# bit per bit. Stato globale nel processo: usare da un solo thread.
/// </summary>
public static unsafe partial class WsjtxReference
{
    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_set_calls")]
    private static partial void SetCallsNative(byte* mycall, byte* dxcall);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_pack77")]
    private static partial void Pack77Native(byte* msg, ref int i3, ref int n3, byte* c77);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_unpack77")]
    private static partial void Unpack77Native(byte* c77, int nrx, byte* msg, out int success);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_encode174_91")]
    private static partial void Encode174Native(byte* msg77, byte* codeword);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_decode174_91")]
    private static partial void Decode174Native(float* llr, int keff, int maxosd, int norder, byte* apmask,
        byte* message91, byte* cw, out int ntype, out int nharderror, out float dmin);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_sync8")]
    private static partial void Sync8Native(float* dd, ref int nfa, ref int nfb, float syncmin, int nfqso, int maxcand,
        float* candidate, out int ncand, float* sbase);

    /// <summary>sync8 originale: candidate[3*k+0..2] = freq, dt, sync; sbase 1920 valori.</summary>
    public static int Sync8(ReadOnlySpan<float> dd, ref int nfa, ref int nfb, float syncmin, int nfqso, int maxcand,
        Span<float> candidate, Span<float> sbase)
    {
        if (dd.Length < 180000 || candidate.Length < 3 * maxcand || sbase.Length < 1920) throw new ArgumentException("dimensioni");
        fixed (float* pd = dd, pc = candidate, ps = sbase)
        {
            Sync8Native(pd, ref nfa, ref nfb, syncmin, nfqso, maxcand, pc, out int n, ps);
            return n;
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_ft8apset")]
    private static partial void Ft8ApSetNative(byte* mycall, byte* hiscall, int ncontest, int* apsym, int* aph10);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_ft8b")]
    private static partial void Ft8bNative(float* dd0, ref int newdat, int nqsoprogress, int nfqso, int nftx, int ndepth,
        int nzhsym, int lapon, int lapcqonly, int napwid, int lsubtract, int nagain, int ncontest, int imetric,
        byte* mycall, byte* hiscall, ref float f1, ref float xdt, float xbase, int* apsym, int* aph10,
        out int iaptype, out int nharderrors, out float dmin, out int nbadcrc, out int ipass, byte* msg37,
        out float xsnr, int* itone);

    public static void Ft8ApSet(string myCall, string hisCall, int ncontest, Span<int> apsym, Span<int> aph10)
    {
        var a = C(myCall, 12); var b = C(hisCall, 12);
        fixed (byte* pa = a, pb = b)
        fixed (int* ps = apsym, ph = aph10)
            Ft8ApSetNative(pa, pb, ncontest, ps, ph);
    }

    /// <summary>Esito di ft8b originale.</summary>
    public readonly record struct Ft8bRef(int ApType, int HardErrors, float Dmin, int BadCrc, int Pass, string Message, float Snr);

    /// <summary>ft8b originale su un candidato (dd0 puo' essere modificato se lsubtract).</summary>
    public static Ft8bRef Ft8b(Span<float> dd0, ref bool newdat, Dsp.Ft8bOptions o, bool lsubtract,
        ref float f1, ref float xdt, float xbase, ReadOnlySpan<int> apsym, ReadOnlySpan<int> aph10, Span<int> itone)
    {
        if (dd0.Length < 180000 || itone.Length < 79) throw new ArgumentException("dimensioni");
        var my = C(o.MyCall, 12); var his = C(o.HisCall, 12);
        var msg = new byte[38];
        int nd = newdat ? 1 : 0;
        Ft8bRef res;
        fixed (float* pd = dd0)
        fixed (byte* pm = my, ph = his, pmsg = msg)
        fixed (int* pa = apsym, p10 = aph10, pt = itone)
        {
            Ft8bNative(pd, ref nd, o.QsoProgress, o.RxFrequencyHz, o.TxFrequencyHz, o.Depth, o.Nzhsym, o.ApOn ? 1 : 0,
                o.ApCqOnly ? 1 : 0, o.ApWidth, lsubtract ? 1 : 0, o.Nagain ? 1 : 0, o.Contest, o.Metric, pm, ph,
                ref f1, ref xdt, xbase, pa, p10, out int ap, out int nh, out float dmin, out int nb, out int ip, pmsg,
                out float xsnr, pt);
            res = new Ft8bRef(ap, nh, dmin, nb, ip, Encoding.ASCII.GetString(msg, 0, 37).TrimEnd(' ', '\0'), xsnr);
        }
        newdat = nd != 0;
        return res;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_subtractft8")]
    private static partial void SubtractFt8Native(float* dd0, int* itone, float f0, float dt, int lrefinedt);

    /// <summary>subtractft8 originale (modifica dd0).</summary>
    public static void SubtractFt8(Span<float> dd0, ReadOnlySpan<int> itone, float f0, float dt, bool refineDt)
    {
        if (dd0.Length < 180000 || itone.Length < 79) throw new ArgumentException("dimensioni");
        fixed (float* pd = dd0)
        fixed (int* pt = itone)
            SubtractFt8Native(pd, pt, f0, dt, refineDt ? 1 : 0);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_gen_ft8wave")]
    private static partial void GenFt8WaveNative(int* itone, int nsym, int nsps, float bt, float fsample, float f0, float* cwave, int nwave);

    /// <summary>gen_ft8wave originale (complessa): cwave 2*nwave float interleaved.</summary>
    public static void GenFt8Wave(ReadOnlySpan<int> itone, int nsym, int nsps, float bt, float fsample, float f0, Span<float> cwave, int nwave)
    {
        fixed (int* pt = itone)
        fixed (float* pc = cwave)
            GenFt8WaveNative(pt, nsym, nsps, bt, fsample, f0, pc, nwave);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_gen_ft8wave_real")]
    private static partial void GenFt8WaveRealNative(int* itone, int nsym, int nsps, float bt, float fsample, float f0, float* wave, int nwave);

    /// <summary>gen_ft8wave originale in modalita' reale (trasmissione di WSJT-X).</summary>
    public static void GenFt8WaveReal(ReadOnlySpan<int> itone, int nsym, int nsps, float bt, float fsample, float f0, Span<float> wave, int nwave)
    {
        fixed (int* pt = itone)
        fixed (float* pw = wave)
            GenFt8WaveRealNative(pt, nsym, nsps, bt, fsample, f0, pw, nwave);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_genft8")]
    private static partial void GenFt8Native(byte* msg, out int i3, out int n3, byte* msgsent, byte* msgbits, int* itone);

    /// <summary>genft8 originale: messaggio inviato (37 caratteri), 77 bit e 79 toni.</summary>
    public static (string MsgSent, int I3, int N3) GenFt8(string msg, Span<byte> msgbits, Span<int> itone)
    {
        var m = C(msg, 37);
        var sent = new byte[38];
        int i3, n3;
        fixed (byte* pm = m, ps = sent, pb = msgbits)
        fixed (int* pt = itone)
            GenFt8Native(pm, out i3, out n3, ps, pb, pt);
        return (Encoding.ASCII.GetString(sent, 0, 37), i3, n3);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_a7d")]
    private static partial void A7dNative(float* dd0, ref int newdat, byte* call1, byte* call2, byte* grid4,
        ref float xdt, ref float f1, float xbase, out int nharderrors, out float dmin, byte* msg37, out float xsnr);

    /// <summary>ft8_a7d originale.</summary>
    public static (int HardErrors, float Dmin, string Message, float Snr) A7d(ReadOnlySpan<float> dd0, ref bool newdat,
        string call1, string call2, string grid4, ref float xdt, ref float f1, float xbase)
    {
        var a = C(call1, 12); var b = C(call2, 12); var g = C(grid4, 4);
        var msg = new byte[38];
        int nd = newdat ? 1 : 0;
        int nh; float dmin, xsnr;
        fixed (float* pd = dd0)
        fixed (byte* pa = a, pb = b, pg = g, pm = msg)
            A7dNative(pd, ref nd, pa, pb, pg, ref xdt, ref f1, xbase, out nh, out dmin, pm, out xsnr);
        newdat = nd != 0;
        return (nh, dmin, Encoding.ASCII.GetString(msg, 0, 37).TrimEnd(' ', '\0'), xsnr);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "ft8w_a8d")]
    private static partial void A8dNative(float* dd, byte* mycall, byte* hiscall, byte* hisgrid, float f1a,
        out float xdt, out float fbest, out float xsnr, out float plog, byte* msg37);

    /// <summary>ft8_a8d originale.</summary>
    public static (float Xdt, float FBest, float Snr, float Plog, string Message) A8d(ReadOnlySpan<float> dd,
        string mycall, string hiscall, string hisgrid, float f1a)
    {
        var a = C(mycall, 12); var b = C(hiscall, 12); var g = C(hisgrid, 6);
        var msg = new byte[38];
        float xdt, fbest, xsnr, plog;
        fixed (float* pd = dd)
        fixed (byte* pa = a, pb = b, pg = g, pm = msg)
            A8dNative(pd, pa, pb, pg, f1a, out xdt, out fbest, out xsnr, out plog, pm);
        return (xdt, fbest, xsnr, plog, Encoding.ASCII.GetString(msg, 0, 37).TrimEnd(' ', '\0'));
    }

    static WsjtxReference() => System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(NativeMethods).TypeHandle);

    private static byte[] C(string s, int max)
    {
        var b = new byte[max + 1];
        Encoding.ASCII.GetBytes(s.Length > max ? s[..max] : s, b);
        return b;
    }

    public static void SetCalls(string myCall, string dxCall)
    {
        var a = C(myCall, 13); var b = C(dxCall, 13);
        fixed (byte* pa = a, pb = b) SetCallsNative(pa, pb);
    }

    public static string Pack77(string msg, ref int i3, ref int n3)
    {
        var m = C(msg, 37);
        var c = new byte[78];
        fixed (byte* pm = m, pc = c) Pack77Native(pm, ref i3, ref n3, pc);
        return Encoding.ASCII.GetString(c, 0, 77);
    }

    public static string Unpack77(string c77, int nrx, out bool success)
    {
        var c = Encoding.ASCII.GetBytes(c77);
        var m = new byte[38];
        int ok;
        fixed (byte* pc = c, pm = m) Unpack77Native(pc, nrx, pm, out ok);
        success = ok != 0;
        return Encoding.ASCII.GetString(m, 0, 37).TrimEnd(' ', '\0');
    }

    public static void Encode174_91(ReadOnlySpan<byte> msg77, Span<byte> codeword)
    {
        fixed (byte* pm = msg77, pc = codeword) Encode174Native(pm, pc);
    }

    public static (int Type, int HardErrors, float Dmin) Decode174_91(ReadOnlySpan<float> llr, int keff, int maxosd, int norder,
        ReadOnlySpan<byte> apmask, Span<byte> message91, Span<byte> cw)
    {
        fixed (float* pl = llr)
        fixed (byte* pa = apmask, pm = message91, pc = cw)
        {
            Decode174Native(pl, keff, maxosd, norder, pa, pm, pc, out int nt, out int nh, out float d);
            return (nt, nh, d);
        }
    }
}
