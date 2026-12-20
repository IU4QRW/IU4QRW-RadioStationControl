using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>Routine WSPR originali di WSJT-X 3.0.2 nella DLL nativa (wsprd e genwspr; riferimento per le prove).</summary>
public static unsafe partial class WsjtxReference
{
    /// <summary>Decodifica catturata dalla riga di ALL_WSPR.TXT di wsprd (valori prima della formattazione).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WsprRecord
    {
        public fixed byte MessageBytes[24];
        public double Snr, Dt, Freq, Sync;
        public int Drift, Pass, BlockSize, Jitter, DecodeType, HardErrors;
        public uint Cycles81, Metric;

        public readonly string Message
        {
            get
            {
                fixed (byte* p = MessageBytes)
                {
                    int n = 0; while (n < 24 && p[n] != 0) n++;
                    return Encoding.ASCII.GetString(p, n);
                }
            }
        }
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "wsprw_run")]
    private static partial int WsprRunNative(int argc, byte** argv);

    [LibraryImport(NativeMethods.Lib, EntryPoint = "wsprw_results")]
    private static partial int WsprResultsNative(WsprRecord* outp, int max);

    /// <summary>
    /// Esegue wsprd con gli argomenti dati (argv[0] escluso) su un thread con stack ampio (wsprd usa
    /// un array di ~735 KB sullo stack) e restituisce le decodifiche nell'ordine di stampa.
    /// </summary>
    public static WsprRecord[] WsprdRun(IReadOnlyList<string> args, out int rc)
    {
        var all = new List<string> { "wsprd" };
        all.AddRange(args);
        WsprRecord[] result = [];
        int code = 0;
        var t = new Thread(() =>
        {
            var bufs = all.Select(a => Marshal.StringToHGlobalAnsi(a)).ToArray();
            try
            {
                var argv = (byte**)NativeMemory.Alloc((nuint)((bufs.Length + 1) * sizeof(byte*)));
                for (int i = 0; i < bufs.Length; i++) argv[i] = (byte*)bufs[i];
                argv[bufs.Length] = null;
                code = WsprRunNative(bufs.Length, argv);
                NativeMemory.Free(argv);
                var recs = new WsprRecord[64];
                int n;
                fixed (WsprRecord* p = recs) n = WsprResultsNative(p, recs.Length);
                result = recs[..Math.Min(n, recs.Length)];
            }
            finally
            {
                foreach (var b in bufs) Marshal.FreeHGlobal(b);
            }
        }, 64 * 1024 * 1024);
        t.Start();
        t.Join();
        rc = code;
        return result;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "wsprw_genwspr")]
    private static partial void WsprGenNative(byte* msg, int* itone);

    /// <summary>genwspr originale: 162 toni.</summary>
    public static void GenWspr(string msg, Span<int> itone)
    {
        var m = Encoding.ASCII.GetBytes((msg.Length > 22 ? msg[..22] : msg).PadRight(22));   // character*22 con spazi
        fixed (byte* pm = m)
        fixed (int* pt = itone)
            WsprGenNative(pm, pt);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "wsprw_mettab")]
    private static partial void WsprMettabNative(float bias, int* mettab);

    public static int[] WsprMetricTable(float bias)
    {
        var m = new int[512];
        fixed (int* p = m) WsprMettabNative(bias, p);
        return m;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "wsprw_osd")]
    private static partial void WsprOsdNative(float* ss, int ndeep, sbyte* cw, out int nhardmin, out float dmin);

    public static void WsprOsd(ReadOnlySpan<float> ss, int ndeep, Span<byte> cw, out int nhardmin, out float dmin)
    {
        var c = new sbyte[162];
        fixed (float* ps = ss)
        fixed (sbyte* pc = c)
            WsprOsdNative(ps, ndeep, pc, out nhardmin, out dmin);
        for (int i = 0; i < 162; i++) cw[i] = (byte)c[i];
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "nhash")]
    private static partial uint NhashNative(byte* key, nuint length, uint initval);

    public static uint WsprNhash(ReadOnlySpan<byte> key, uint initval = 146)
    {
        fixed (byte* p = key) return NhashNative(p, (nuint)key.Length, initval);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "encode")]
    private static partial int ConvEncodeNative(byte* symbols, byte* data, uint nbytes);

    public static void WsprConvEncode(Span<byte> symbols, ReadOnlySpan<byte> data)
    {
        fixed (byte* ps = symbols, pd = data) ConvEncodeNative(ps, pd, (uint)data.Length);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "fano")]
    private static partial int FanoNative(uint* metric, uint* cycles, uint* maxnp, byte* data, byte* symbols, uint nbits,
        int* mettab, int delta, uint maxcycles);

    public static int WsprFano(out uint metric, out uint cycles, out uint maxnp, Span<byte> data, ReadOnlySpan<byte> symbols,
        int nbits, int[] mettab, int delta, uint maxcycles)
    {
        uint m, c, n;
        int r;
        fixed (byte* pd = data, ps = symbols)
        fixed (int* pm = mettab)
            r = FanoNative(&m, &c, &n, pd, ps, (uint)nbits, pm, delta, maxcycles);
        metric = m; cycles = c; maxnp = n;
        return r;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "unpk_")]
    private static partial int UnpkNative(sbyte* message, byte* hashtab, byte* loctab, byte* callLocPow, byte* callsign);

    /// <summary>unpk_ sulle tabelle date (32768*13 e 32768*5 byte).</summary>
    public static int WsprUnpk(ReadOnlySpan<sbyte> message, byte[] hashtab, byte[] loctab, out string callLocPow, out string callsign)
    {
        var clp = new byte[64]; var cs = new byte[64];
        var msg = message.ToArray();
        int r;
        fixed (sbyte* pm = msg)
        fixed (byte* ph = hashtab, pl = loctab, pc = clp, pcs = cs)
            r = UnpkNative(pm, ph, pl, pc, pcs);
        callLocPow = Z(clp); callsign = Z(cs);
        return r;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "get_wspr_channel_symbols")]
    private static partial int WsprChannelSymbolsNative(byte* rawmessage, byte* hashtab, byte* loctab, byte* symbols);

    public static int WsprChannelSymbols(string message, byte[] hashtab, byte[] loctab, Span<byte> symbols)
    {
        var m = new byte[64];
        Encoding.ASCII.GetBytes(message).CopyTo(m, 0);
        var s = new byte[176];
        int r;
        fixed (byte* pm = m, ph = hashtab, pl = loctab, ps = s)
            r = WsprChannelSymbolsNative(pm, ph, pl, ps);
        s.AsSpan(0, 162).CopyTo(symbols);
        return r;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "readwavfile")]
    private static partial uint ReadWavNative(byte* file, int ntrmin, float* idat, float* qdat);

    /// <summary>readwavfile originale (WSPR-2): idat/qdat di 65536 float.</summary>
    public static uint WsprReadWav(string path, float[] idat, float[] qdat)
    {
        var f = Encoding.ASCII.GetBytes(path + "\0");
        fixed (byte* pf = f)
        fixed (float* pi = idat, pq = qdat)
            return ReadWavNative(pf, 2, pi, pq);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "sync_and_demodulate")]
    private static partial void SyncDemodNative(float* id, float* qd, int np, byte* symbols, float* f1, int ifmin, int ifmax, float fstep,
        int* shift1, int lagmin, int lagmax, int lagstep, float* drift1, int symfac, float* sync, int mode);

    public static void WsprSyncAndDemodulate(float[] id, float[] qd, int np, byte[] symbols, ref float f1, int ifmin, int ifmax, float fstep,
        ref int shift1, int lagmin, int lagmax, int lagstep, float drift1, int symfac, out float sync, int mode)
    {
        float f = f1, d = drift1, s;
        int sh = shift1;
        fixed (float* pi = id, pq = qd)
        fixed (byte* ps = symbols)
            SyncDemodNative(pi, pq, np, ps, &f, ifmin, ifmax, fstep, &sh, lagmin, lagmax, lagstep, &d, symfac, &s, mode);
        f1 = f; shift1 = sh; sync = s;
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "noncoherent_sequence_detection")]
    private static partial void NoncoherentNative(float* id, float* qd, int np, byte* symbols, float* f1, int* shift1, float* drift1,
        int symfac, int* nblocksize, int* bitmetric);

    public static void WsprNoncoherent(float[] id, float[] qd, int np, byte[] symbols, float f1, int shift1, float drift1, int symfac,
        int nblock, int bitmetric)
    {
        float f = f1, d = drift1;
        int sh = shift1, nb = nblock, bm = bitmetric;
        fixed (float* pi = id, pq = qd)
        fixed (byte* ps = symbols)
            NoncoherentNative(pi, pq, np, ps, &f, &sh, &d, symfac, &nb, &bm);
    }

    [LibraryImport(NativeMethods.Lib, EntryPoint = "subtract_signal2")]
    private static partial void Subtract2Native(float* id, float* qd, int np, float f0, int shift0, float drift0, byte* channelSymbols);

    public static void WsprSubtractSignal2(float[] id, float[] qd, int np, float f0, int shift0, float drift0, byte[] channelSymbols)
    {
        fixed (float* pi = id, pq = qd)
        fixed (byte* pc = channelSymbols)
            Subtract2Native(pi, pq, np, f0, shift0, drift0, pc);
    }

    private static string Z(byte[] b) { int n = Array.IndexOf(b, (byte)0); return Encoding.ASCII.GetString(b, 0, n < 0 ? b.Length : n); }
}
