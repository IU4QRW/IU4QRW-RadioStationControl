using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>Decodifica JT65 come la passa jt65_decode al callback di decoder.f90.</summary>
public readonly record struct Jt65RefDecode(float Sync, int Snr, float Dt, int Freq, int Drift, int Flip, float Width,
    string Message, int Ft, int Qual, int Smo, int Sum, int MinSync);

/// <summary>Routine JT65 originali di WSJT-X 3.0.2 nella DLL nativa (riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    private static bool _jt65DirSet;

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_set_dir")]
    private static partial void Jt65SetDirNative(byte* dir);

    /// <summary>Cartella per CALL3.TXT (hint65) e avemsg.txt (avg65).</summary>
    public static string Jt65Dir
    {
        get
        {
            string dir = Path.Combine(Path.GetTempPath(), "ft8decoder-jt65ref-" + Environment.ProcessId);
            if (!_jt65DirSet)
            {
                Directory.CreateDirectory(dir);
                var d = Encoding.ASCII.GetBytes(dir + "\0");
                fixed (byte* p = d) Jt65SetDirNative(p);
                _jt65DirSet = true;
            }
            return dir;
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_gen65")]
    private static partial void Gen65Native(byte* msg, int ichk, byte* msgsent, int* itone, out int itype);

    /// <summary>gen65 originale: 126 toni, messaggio inviato (22 caratteri), itype.</summary>
    public static string Gen65(string msg, Span<int> itone, out int itype)
    {
        var m = C(msg, 22);
        var sent = new byte[23];
        fixed (byte* pm = m, ps = sent)
        fixed (int* pt = itone)
            Gen65Native(pm, 0, ps, pt, out itype);
        return Encoding.ASCII.GetString(sent, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_packmsg")]
    private static partial void PackMsgNative(byte* msg, int* dat, out int itype);

    public static void PackMsg(string msg, Span<int> dat, out int itype)
    {
        var m = C(msg, 22);
        fixed (byte* pm = m)
        fixed (int* pd = dat)
            PackMsgNative(pm, pd, out itype);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_unpackmsg")]
    private static partial void UnpackMsgNative(int* dat, byte* msg);

    public static string UnpackMsg(ReadOnlySpan<int> dat)
    {
        var m = new byte[23];
        fixed (int* pd = dat)
        fixed (byte* pm = m)
            UnpackMsgNative(pd, pm);
        return Encoding.Latin1.GetString(m, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_rs_encode")]
    private static partial void RsEncodeNative(int* dgen, int* sent);

    public static void RsEncode(ReadOnlySpan<int> dgen, Span<int> sent)
    {
        fixed (int* pd = dgen, ps = sent) RsEncodeNative(pd, ps);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_symspec")]
    private static partial void Jt65SymspecNative(float* dd, int npts, out int nqsym, float* savg, float* ss);

    /// <summary>symspec65 + flat65: ss(552,3413) colonna per colonna (ss[j + 552*i]), savg[3413].</summary>
    public static int Jt65Symspec(ReadOnlySpan<float> dd, Span<float> savg, Span<float> ss)
    {
        int nq;
        fixed (float* pd = dd, pa = savg, ps = ss) Jt65SymspecNative(pd, dd.Length, out nq, pa, ps);
        return nq;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_sync65")]
    private static partial void Jt65Sync65Native(int nfa, int nfb, int ntol, int nqsym, int nrobust, int bvhf, float thresh,
        out int ncand, float* ca);

    /// <summary>sync65 sullo spettro dell'ultima <see cref="Jt65Symspec"/>; ca[4*i]: freq, dt, sync, flip.</summary>
    public static int Jt65Sync65(int nfa, int nfb, int ntol, int nqsym, bool robust, bool vhf, float thresh, Span<float> ca)
    {
        int nc;
        fixed (float* p = ca) Jt65Sync65Native(nfa, nfb, ntol, nqsym, robust ? 1 : 0, vhf ? 1 : 0, thresh, out nc, p);
        return nc;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_decode65a")]
    private static partial void Jt65Decode65aNative(float* dd, int npts, int newdat, float f0, ref int nflip, int mode65, int ntrials,
        int naggressive, int ndepth, int ntol, out float sync2, float* a, ref float dt, out int nft, out int nspecial, out float qual,
        out int nhist, out int nsmo, byte* decoded);

    public static string Jt65Decode65a(ReadOnlySpan<float> dd720k, int npts, bool newdat, float f0, ref int nflip, int mode65,
        int ntrials, int naggressive, int ndepth, int ntol, out float sync2, Span<float> a, ref float dt, out int nft,
        out int nspecial, out float qual, out int nhist, out int nsmo)
    {
        var dec = new byte[23];
        fixed (float* pd = dd720k, pa = a)
        fixed (byte* pm = dec)
            Jt65Decode65aNative(pd, npts, newdat ? 1 : 0, f0, ref nflip, mode65, ntrials, naggressive, ndepth, ntol, out sync2, pa,
                ref dt, out nft, out nspecial, out qual, out nhist, out nsmo, pm);
        return Encoding.ASCII.GetString(dec, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_ftrsdap")]
    private static partial void FtrsdapNative(int* mrsym, int* mrprob, int* mr2sym, int* mr2prob, int* ap, int ntrials,
        int* correct, int* param, out int ntry);

    public static int Ftrsdap(ReadOnlySpan<int> mrsym, ReadOnlySpan<int> mrprob, ReadOnlySpan<int> mr2sym, ReadOnlySpan<int> mr2prob,
        ReadOnlySpan<int> ap, int ntrials, Span<int> correct, Span<int> param)
    {
        int ntry;
        fixed (int* a = mrsym, b = mrprob, c = mr2sym, d = mr2prob, e = ap, f = correct, g = param)
            FtrsdapNative(a, b, c, d, e, ntrials, f, g, out ntry);
        return ntry;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_demod64a")]
    private static partial void Demod64aNative(float* s3, int nadd, float afac1, int* mrsym, int* mrprob, int* mr2sym, int* mr2prob,
        out int ntest, out int nlow);

    public static void Demod64a(ReadOnlySpan<float> s3, int nadd, float afac1, Span<int> mrsym, Span<int> mrprob, Span<int> mr2sym,
        Span<int> mr2prob, out int ntest, out int nlow)
    {
        fixed (float* ps = s3)
        fixed (int* a = mrsym, b = mrprob, c = mr2sym, d = mr2prob)
            Demod64aNative(ps, nadd, afac1, a, b, c, d, out ntest, out nlow);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_extract")]
    private static partial void ExtractNative(float* s3, int nadd, int mode65, int ntrials, int naggressive, int ndepth, int nflip,
        out int ncount, out int nhist, byte* decoded, out int ltext, out int nft, out float qual);

    public static string Jt65Extract(ReadOnlySpan<float> s3, int nadd, int mode65, int ntrials, int naggressive, int ndepth, int nflip,
        out int ncount, out int nhist, out bool ltext, out int nft, out float qual)
    {
        var dec = new byte[23];
        int lt;
        fixed (float* ps = s3)
        fixed (byte* pm = dec)
            ExtractNative(ps, nadd, mode65, ntrials, naggressive, ndepth, nflip, out ncount, out nhist, pm, out lt, out nft, out qual);
        ltext = lt != 0;
        return Encoding.ASCII.GetString(dec, 0, 22);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_subtract65")]
    private static partial void Subtract65Native(float* dd, int npts, float f0, float dt, int* correct);

    /// <summary>subtract65 con i simboli corretti dati; dd di 720000 campioni modificato in place.</summary>
    public static void Jt65Subtract65(Span<float> dd720k, int npts, float f0, float dt, ReadOnlySpan<int> correct)
    {
        fixed (float* pd = dd720k)
        fixed (int* pc = correct)
            Subtract65Native(pd, npts, f0, dt, pc);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_param")]
    private static partial void Jt65ParamNative(int* param, float* s1, int* correct);

    /// <summary>Stato del modulo jt65_mod: param(0:9), s1(-255:256,126), common/chansyms65/correct.</summary>
    public static void Jt65State(Span<int> param, Span<float> s1, Span<int> correct)
    {
        fixed (int* pp = param, pc = correct)
        fixed (float* ps = s1)
            Jt65ParamNative(pp, ps, pc);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Jt65Callback(nint user, float sync, int nsnr, float dt, int nfreq, int ndrift, int nflip, float width,
        byte* msg, int nft, int nqual, int nsmo, int nsum, int minsync);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "jt65w_decode")]
    private static partial int Jt65DecodeNative(short* iwave, int npts, int newdat, int nutc, int nf1, int nf2, int nfqso, int ntol,
        int nsubmode, int minsync, int nagain, int n2pass, int nrobust, int ntrials, int naggressive, int ndepth, float emedelay,
        int nclearave, byte* mycall, byte* hiscall, byte* hisgrid, int nexpDecode, int nqsoprogress, int ljt65apon, nint cb, nint user);

    /// <summary>
    /// Decoder JT65 originale (jt65_decode%decode come in decoder.f90, nmode 65). Gira su un thread con
    /// stack ampio. newdat=false riusa i dati della chiamata precedente.
    /// </summary>
    public static List<Jt65RefDecode> Jt65DecodeRef(ReadOnlySpan<short> iwave, Dsp.Jt65Options o, int nutc, bool newdat = true)
    {
        _ = Jt65Dir;
        var list = new List<Jt65RefDecode>();
        var wave = iwave.ToArray();
        var t = new Thread(() =>
        {
            Jt65Callback cb = (_, sync, nsnr, dt, nfreq, ndrift, nflip, width, msg, nft, nqual, nsmo, nsum, minsync) =>
                list.Add(new Jt65RefDecode(sync, nsnr, dt, nfreq, ndrift, nflip, width, Encoding.Latin1.GetString(msg, 22), nft, nqual,
                    nsmo, nsum, minsync));
            var mc = C(o.MyCall, 12); var hc = C(o.HisCall, 12); var hg = C(o.HisGrid, 6);
            nint fp = Marshal.GetFunctionPointerForDelegate(cb);
            fixed (short* pw = wave)
            fixed (byte* pm = mc, ph = hc, pg = hg)
                Jt65DecodeNative(pw, wave.Length, newdat ? 1 : 0, nutc, o.Nfa, o.Nfb, o.NfQso, o.Ntol, o.SubMode, o.MinSync,
                    o.Again ? 1 : 0, o.TwoPass ? 2 : 1, 0, o.NTrials, o.Aggressive, o.Depth, o.EmeDelay, o.ClearAverage ? 1 : 0,
                    pm, ph, pg, o.NExpDecode, o.QsoProgress, o.ApEnabled ? 1 : 0, fp, 0);
            GC.KeepAlive(cb);
        }, 64 * 1024 * 1024);
        t.Start();
        t.Join();
        return list;
    }
}
