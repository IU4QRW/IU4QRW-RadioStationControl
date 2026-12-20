using System.Text;

namespace Ft8Decoder.Codec;

/// <summary>
/// Tabella dei nominativi di wsprd (hashtab 32768x13 e loctab 32768x5 byte, come in wsprd.c), con
/// lettura e scrittura nel formato di hashtable.txt.
/// </summary>
public sealed class WsprHashTable
{
    public const int Size = 32768;
    internal readonly byte[] Calls = new byte[Size * 13];
    internal readonly byte[] Locs = new byte[Size * 5];

    public void Clear() { Array.Clear(Calls); Array.Clear(Locs); }

    /// <summary>Nominativo memorizzato all'indice dato (null se vuoto).</summary>
    public string? Call(int ihash) => Calls[ihash * 13] == 0 ? null : CStr.Get(Calls, ihash * 13);

    /// <summary>Locatore memorizzato all'indice dato (stringa vuota se assente).</summary>
    public string Grid(int ihash) => CStr.Get(Locs, ihash * 5);

    /// <summary>Aggiunge un nominativo (e opzionalmente il locatore) come farebbe una decodifica.</summary>
    public void Add(string call, string? grid = null)
    {
        var c = Encoding.ASCII.GetBytes(call);
        int ih = (int)(WsprCodec.NhashRaw(c) & 32767);
        CStr.Copy(Calls, ih * 13, c, 13);
        if (grid != null) CStr.Copy(Locs, ih * 5, Encoding.ASCII.GetBytes(grid), 5);
    }

    /// <summary>Legge hashtable.txt (righe "%5d %s %s").</summary>
    public void Load(string path)
    {
        if (!File.Exists(path)) return;
        foreach (var line in File.ReadAllLines(path))
        {
            var w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (w.Length < 2 || !int.TryParse(w[0], out int nh) || nh < 0 || nh >= Size) continue;
            CStr.Copy(Calls, nh * 13, Encoding.ASCII.GetBytes(w[1]), 13);
            if (w.Length > 2 && w[2].Length > 0) CStr.Copy(Locs, nh * 5, Encoding.ASCII.GetBytes(w[2]), 5);
        }
    }

    /// <summary>Scrive hashtable.txt come wsprd a fine esecuzione.</summary>
    public void Save(string path)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < Size; i++)
            if (Calls[i * 13] != 0)
                sb.Append(i.ToString().PadLeft(5)).Append(' ').Append(CStr.Get(Calls, i * 13)).Append(' ').Append(CStr.Get(Locs, i * 5)).Append('\n');
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
    }
}

/// <summary>Stringhe C terminate da NUL in buffer di byte, per replicare wsprd alla lettera.</summary>
internal static class CStr
{
    public static int Len(byte[] b, int off) { int n = 0; while (off + n < b.Length && b[off + n] != 0) n++; return n; }

    public static string Get(byte[] b, int off) => Encoding.ASCII.GetString(b, off, Len(b, off));

    /// <summary>strcpy limitato alla dimensione del campo di destinazione.</summary>
    public static void Copy(byte[] dst, int off, byte[] src, int max)
    {
        int n = 0;
        while (n < src.Length && src[n] != 0 && n < max - 1) { dst[off + n] = src[n]; n++; }
        dst[off + n] = 0;
    }

    /// <summary>strcpy da buffer a buffer.</summary>
    public static void Copy(byte[] dst, int doff, byte[] src, int soff, int max)
    {
        int n = 0;
        while (src[soff + n] != 0 && n < max - 1) { dst[doff + n] = src[soff + n]; n++; }
        dst[doff + n] = 0;
    }

    /// <summary>strncat(dst, src+soff, n).</summary>
    public static void Cat(byte[] dst, byte[] src, int soff, int n)
    {
        int d = Len(dst, 0);
        int k = 0;
        while (k < n && soff + k < src.Length && src[soff + k] != 0 && d < dst.Length - 1) { dst[d++] = src[soff + k]; k++; }
        dst[d] = 0;
    }

    public static void Cat(byte[] dst, string s) => Cat(dst, Encoding.ASCII.GetBytes(s), 0, s.Length);

    public static bool IsDigit(byte c) => c >= '0' && c <= '9';
    public static bool IsAlpha(byte c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    /// <summary>atoi.</summary>
    public static int Atoi(byte[] b, int off)
    {
        int i = off;
        while (i < b.Length && (b[i] == ' ' || (b[i] >= 9 && b[i] <= 13))) i++;
        bool neg = false;
        if (i < b.Length && (b[i] == '+' || b[i] == '-')) { neg = b[i] == '-'; i++; }
        long v = 0;
        while (i < b.Length && IsDigit(b[i])) { v = v * 10 + (b[i] - '0'); i++; if (v > int.MaxValue) break; }
        return (int)(neg ? -v : v);
    }

    /// <summary>strcspn(s, reject) per un solo carattere.</summary>
    public static int Cspn(byte[] b, int off, byte c) { int n = 0; while (b[off + n] != 0 && b[off + n] != c) n++; return n; }
}

/// <summary>Stato di strtok().</summary>
internal struct CTok
{
    private readonly byte[] _b;
    private int _next;

    public CTok(byte[] b) { _b = b; _next = -1; }

    /// <summary>strtok(first ? s : NULL, delim): offset del token, -1 se NULL.</summary>
    public int Next(string delim, bool first = false)
    {
        int p = first ? 0 : _next;
        if (p < 0) return -1;
        while (_b[p] != 0 && delim.IndexOf((char)_b[p]) >= 0) p++;
        if (_b[p] == 0) { _next = -1; return -1; }
        int start = p;
        while (_b[p] != 0 && delim.IndexOf((char)_b[p]) < 0) p++;
        if (_b[p] != 0) { _b[p] = 0; _next = p + 1; } else _next = -1;
        return start;
    }
}

/// <summary>Messaggi WSPR a 50 bit: spacchettamento e ricodifica di wsprd (C), codifica di genwspr (Fortran).</summary>
public static class WsprMessage
{
    private const string C37 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ ";

    // ============================================================ wsprd_utils.c

    internal static void Unpack50(ReadOnlySpan<sbyte> dat, out int n1, out int n2)
    {
        n1 = (dat[0] & 255) << 20;
        n1 += (dat[1] & 255) << 12;
        n1 += (dat[2] & 255) << 4;
        int i4 = dat[3] & 255;
        n1 += (i4 >> 4) & 15;
        n2 = (i4 & 15) << 18;
        n2 += (dat[4] & 255) << 10;
        n2 += (dat[5] & 255) << 2;
        n2 += ((dat[6] & 255) >> 6) & 3;
    }

    /// <summary>unpackcall: call e' un buffer di almeno 7 byte.</summary>
    internal static bool UnpackCall(int ncall, byte[] call)
    {
        int n = ncall;
        for (int q = 0; q < 6; q++) call[q] = (byte)'.';
        call[6] = 0;
        if (n >= 262177560) return false;
        Span<byte> tmp = stackalloc byte[7];
        int i = n % 27 + 10; tmp[5] = (byte)C37[i]; n /= 27;
        i = n % 27 + 10; tmp[4] = (byte)C37[i]; n /= 27;
        i = n % 27 + 10; tmp[3] = (byte)C37[i]; n /= 27;
        i = n % 10; tmp[2] = (byte)C37[i]; n /= 10;
        i = n % 36; tmp[1] = (byte)C37[i]; n /= 36;
        tmp[0] = (byte)C37[n];
        tmp[6] = 0;
        for (i = 0; i < 5; i++) if (tmp[i] != ' ') break;
        // sprintf(call,"%-6s",&tmp[i])
        int len = 6 - i, q2 = 0;
        for (; q2 < len; q2++) call[q2] = tmp[i + q2];
        for (; q2 < 6; q2++) call[q2] = (byte)' ';
        call[6] = 0;
        for (i = 0; i < 6; i++) if (call[i] == ' ') call[i] = 0;
        return true;
    }

    internal static bool UnpackGrid(int ngrid, byte[] grid)
    {
        ngrid >>= 7;
        if (ngrid < 32400)
        {
            int dlat = ngrid % 180 - 90;
            int dlong = ngrid / 180 * 2 - 180 + 2;
            if (dlong < -180) dlong += 360;
            if (dlong > 180) dlong += 360;
            int nlong = (int)(60.0 * (180.0 - dlong) / 5.0);
            int n1 = nlong / 240;
            int n2 = (nlong - 240 * n1) / 24;
            grid[0] = (byte)C37[10 + n1];
            grid[2] = (byte)C37[n2];
            int nlat = (int)(60.0 * (dlat + 90) / 2.5);
            n1 = nlat / 240;
            n2 = (nlat - 240 * n1) / 24;
            grid[1] = (byte)C37[10 + n1];
            grid[3] = (byte)C37[n2];
            return true;
        }
        grid[0] = grid[1] = grid[2] = grid[3] = (byte)'X'; grid[4] = 0;
        return false;
    }

    internal static bool UnpackPfx(int nprefix, byte[] call)
    {
        var tmpcall = new byte[16];
        CStr.Copy(tmpcall, 0, call, 0, 16);
        var pfx = new byte[4];
        if (nprefix < 60000)
        {
            int n = nprefix;
            for (int i = 2; i >= 0; i--)
            {
                int nc = (sbyte)(n % 37);
                if (nc >= 0 && nc <= 9) pfx[i] = (byte)(nc + 48);
                else if (nc >= 10 && nc <= 35) pfx[i] = (byte)(nc + 55);
                else pfx[i] = (byte)' ';
                n /= 37;
            }
            int last = -1;
            for (int i = 0; i < 3; i++) if (pfx[i] == ' ') last = i;
            CStr.Copy(call, 0, pfx, last >= 0 ? last + 1 : 0, call.Length);
            CStr.Cat(call, "/");
            CStr.Cat(call, tmpcall, 0, CStr.Len(tmpcall, 0));
        }
        else
        {
            int nc = (sbyte)(nprefix - 60000);
            if (nc >= 0 && nc <= 9) pfx[0] = (byte)(nc + 48);
            else if (nc >= 10 && nc <= 35) pfx[0] = (byte)(nc + 55);
            else if (nc >= 36 && nc <= 125) { pfx[0] = (byte)((nc - 26) / 10 + 48); pfx[1] = (byte)((nc - 26) % 10 + 48); }
            else return false;
            CStr.Copy(call, 0, tmpcall, 0, call.Length);
            CStr.Cat(call, "/");
            CStr.Cat(call, pfx, 0, nc >= 36 ? 2 : 1);
        }
        return true;
    }

    /// <summary>sprintf("%2d") troncato a 2 caratteri da strncat.</summary>
    private static string Dbm2(int v) => v.ToString().PadLeft(2);

    /// <summary>
    /// unpk_: spacchetta 11 byte, aggiorna la tabella dei nominativi e scrive "call grid dBm" in
    /// callLocPow (23 byte) e il nominativo in callsign (13 byte). Restituisce noprint.
    /// </summary>
    internal static int Unpk(ReadOnlySpan<sbyte> message, WsprHashTable ht, byte[] callLocPow, byte[] callsign)
    {
        int noprint = 0;
        var grid = new byte[5];
        Unpack50(message, out int n1, out int n2);
        if (!UnpackCall(n1, callsign)) return 1;
        if (!UnpackGrid(n2, grid)) return 1;
        int ntype = (n2 & 127) - 64;
        callsign[12] = 0;
        grid[4] = 0;

        if (ntype >= 0 && ntype <= 62)
        {
            int nu = ntype % 10;
            if (nu == 0 || nu == 3 || nu == 7)
            {
                int ndbm = ntype;
                Array.Clear(callLocPow, 0, 23);
                CStr.Cat(callLocPow, callsign, 0, CStr.Len(callsign, 0));
                CStr.Cat(callLocPow, " ");
                CStr.Cat(callLocPow, grid, 0, 4);
                CStr.Cat(callLocPow, " ");
                CStr.Cat(callLocPow, Encoding.ASCII.GetBytes(Dbm2(ndbm)), 0, 2);
                int ihash = HashOf(callsign);
                if (ihash >= 0)
                {
                    CStr.Copy(ht.Calls, ihash * 13, callsign, 0, 13);
                    CStr.Copy(ht.Locs, ihash * 5, grid, 0, 5);
                }
            }
            else
            {
                int nadd = nu;
                if (nu > 3) nadd = nu - 3;
                if (nu > 7) nadd = nu - 7;
                int n3 = n2 / 128 + 32768 * (nadd - 1);
                if (!UnpackPfx(n3, callsign)) return 1;
                int ndbm = ntype - nadd;
                Array.Clear(callLocPow, 0, 23);
                CStr.Cat(callLocPow, callsign, 0, CStr.Len(callsign, 0));
                CStr.Cat(callLocPow, " ");
                CStr.Cat(callLocPow, Encoding.ASCII.GetBytes(Dbm2(ndbm)), 0, 2);
                int nu2 = ndbm % 10;
                if (nu2 == 0 || nu2 == 3 || nu2 == 7 || nu2 == 10)
                {
                    int ihash = HashOf(callsign);
                    if (ihash >= 0) CStr.Copy(ht.Calls, ihash * 13, callsign, 0, 13);
                }
                else noprint = 1;
            }
        }
        else if (ntype < 0)
        {
            int ndbm = -(ntype + 1);
            var grid6 = new byte[7];
            CStr.Cat(grid6, callsign, 5, 1);
            CStr.Cat(grid6, callsign, 0, 5);
            int nu = ndbm % 10;
            if ((nu != 0 && nu != 3 && nu != 7 && nu != 10) ||
                !CStr.IsAlpha(grid6[0]) || !CStr.IsAlpha(grid6[1]) || !CStr.IsDigit(grid6[2]) || !CStr.IsDigit(grid6[3]))
                noprint = 1;
            int ihash = (n2 - ntype - 64) / 128;
            string cs = ht.Calls[ihash * 13] != 0 ? "<" + CStr.Get(ht.Calls, ihash * 13) + ">" : "<...>";
            var csb = Encoding.ASCII.GetBytes(cs);
            Array.Clear(callsign, 0, Math.Min(callsign.Length, csb.Length + 1));
            Array.Copy(csb, callsign, Math.Min(csb.Length, callsign.Length - 1));
            Array.Clear(callLocPow, 0, 23);
            CStr.Cat(callLocPow, callsign, 0, CStr.Len(callsign, 0));
            CStr.Cat(callLocPow, " ");
            CStr.Cat(callLocPow, grid6, 0, CStr.Len(grid6, 0));
            CStr.Cat(callLocPow, " ");
            CStr.Cat(callLocPow, Encoding.ASCII.GetBytes(Dbm2(ndbm)), 0, 2);
            if (ntype == -64) noprint = 1;
        }
        return noprint;
    }

    /// <summary>nhash(callsign, strlen) come indice della tabella; -1 per la chiave vuota (fuori tabella in wsprd).</summary>
    private static int HashOf(byte[] callsign)
    {
        int len = CStr.Len(callsign, 0);
        if (len == 0) return -1;
        return (int)WsprCodec.NhashRaw(callsign.AsSpan(0, len));
    }

    // ============================================================ wsprsim_utils.c

    private static sbyte LocatorCode(byte ch)
    {
        if (ch >= 48 && ch <= 57) return (sbyte)(ch - 48);
        if (ch == 32) return 36;
        if (ch >= 65 && ch <= 82) return (sbyte)(ch - 65);
        return -1;
    }

    private static sbyte CallsignCode(byte ch)
    {
        if (ch >= 48 && ch <= 57) return (sbyte)(ch - 48);
        if (ch == 32) return 36;
        if (ch >= 65 && ch <= 90) return (sbyte)(ch - 55);
        return -1;
    }

    /// <summary>pack_call (long unsigned a 32 bit su Windows).</summary>
    private static uint PackCall(byte[] b, int off)
    {
        Span<sbyte> call6 = stackalloc sbyte[7];
        for (int i = 0; i < 6; i++) call6[i] = (sbyte)' ';
        int len = CStr.Len(b, off);
        if (len > 6) return 0;
        if (CStr.IsDigit(b[off + 2]))
            for (int i = 0; i < len; i++) call6[i] = (sbyte)b[off + i];
        else if (CStr.IsDigit(b[off + 1]))
            for (int i = 1; i < len + 1 && i < 7; i++) call6[i] = (sbyte)b[off + i - 1];
        for (int i = 0; i < 6; i++) call6[i] = CallsignCode((byte)call6[i]);
        uint n = (uint)(int)call6[0];
        n = n * 36 + (uint)(int)call6[1];
        n = n * 10 + (uint)(int)call6[2];
        n = n * 27 + (uint)(int)call6[3] - 10;
        n = n * 27 + (uint)(int)call6[4] - 10;
        n = n * 27 + (uint)(int)call6[5] - 10;
        return n;
    }

    private static void PackPrefix(byte[] b, int off, out int n, out int m, out int nadd)
    {
        var call6 = new byte[16];
        int i1 = CStr.Cspn(b, off, (byte)'/');
        if (b[off + i1 + 2] == 0)
        {
            for (int i = 0; i < i1; i++) call6[i] = b[off + i];
            call6[i1] = 0;
            n = (int)PackCall(call6, 0);
            nadd = 1;
            int nc = (sbyte)b[off + i1 + 1];
            if (nc >= 48 && nc <= 57) m = nc - 48;
            else if (nc >= 65 && nc <= 90) m = nc - 65 + 10;
            else m = 38;
            m = 60000 - 32768 + m;
        }
        else if (b[off + i1 + 3] == 0)
        {
            for (int i = 0; i < i1; i++) call6[i] = b[off + i];
            n = (int)PackCall(call6, 0);
            nadd = 1;
            m = 10 * ((sbyte)b[off + i1 + 1] - 48) + ((sbyte)b[off + i1 + 2] - 48);
            m = 60000 + 26 + m;
        }
        else
        {
            // strtok(callsign,"/") sul buffer a partire da off: il token del prefisso inizia a off
            int pfx = NextTok(b, off, "/", out int after);
            int call = after >= 0 ? NextTok(b, after, " ", out _) : -1;
            n = call >= 0 ? (int)PackCall(b, call) : 0;
            int plen = pfx >= 0 ? CStr.Len(b, pfx) : 0;
            if (plen == 1) { m = 36; m = 37 * m + 36; }
            else if (plen == 2) m = 36;
            else m = 0;
            for (int i = 0; i < plen; i++)
            {
                int nc = (sbyte)b[off + i];
                if (nc >= 48 && nc <= 57) nc -= 48;
                else if (nc >= 65 && nc <= 90) nc = nc - 65 + 10;
                else nc = 36;
                m = 37 * m + nc;
            }
            nadd = 0;
            if (m > 32768) { m -= 32768; nadd = 1; }
        }
    }

    /// <summary>strtok su un buffer a partire da off: offset del token (-1 se nessuno) e posizione successiva.</summary>
    private static int NextTok(byte[] b, int off, string delim, out int next)
    {
        int p = off;
        while (b[p] != 0 && delim.IndexOf((char)b[p]) >= 0) p++;
        if (b[p] == 0) { next = -1; return -1; }
        int start = p;
        while (b[p] != 0 && delim.IndexOf((char)b[p]) < 0) p++;
        if (b[p] != 0) { b[p] = 0; next = p + 1; } else next = -1;
        return start;
    }

    private static readonly int[] Nu = [0, -1, 1, 0, -1, 2, 1, 0, -1, 1];

    /// <summary>
    /// get_wspr_channel_symbols di wsprsim_utils.c: ricodifica un messaggio decodificato nei 162 toni
    /// (0..3) per la sottrazione. Chiama unpk_ sul risultato, che aggiorna la tabella come in wsprd.
    /// </summary>
    internal static bool GetChannelSymbols(byte[] rawmessage, WsprHashTable ht, Span<byte> symbols)
    {
        var message = new byte[40];
        int k0 = 0;
        while (k0 < 23 && rawmessage[k0] != 0) { message[k0] = rawmessage[k0]; k0++; }
        int i1 = CStr.Cspn(message, 0, (byte)' ');
        int i2 = CStr.Cspn(message, 0, (byte)'/');
        int i3 = CStr.Cspn(message, 0, (byte)'<');
        int i4 = CStr.Cspn(message, 0, (byte)'>');
        int mlen = CStr.Len(message, 0);
        uint n;
        int m;
        var tok = new CTok(message);
        if (i1 >= 3 && i1 < 7 && i2 == mlen && i3 == mlen)
        {
            int callsign = tok.Next(" ", true);
            int grid = tok.Next(" ");
            int powstr = tok.Next(" ");
            if (callsign < 0 || grid < 0 || powstr < 0) return false;
            int power = CStr.Atoi(message, powstr);
            n = PackCall(message, callsign);
            Span<int> g4 = stackalloc int[4];
            for (int i = 0; i < 4; i++) g4[i] = LocatorCode(message[grid + i]);
            uint mm = (uint)((179 - 10 * g4[0] - g4[2]) * 180 + 10 * g4[1] + g4[3]);
            mm = mm * 128 + (uint)power + 64;
            m = (int)mm;
        }
        else if (i3 == 0 && i4 < mlen)
        {
            int callsign = tok.Next("<> ", true);
            int grid = tok.Next(" ");
            int powstr = tok.Next(" ");
            if (callsign < 0 || grid < 0 || powstr < 0) return false;
            int power = CStr.Atoi(message, powstr);
            if (power < 0) power = 0;
            if (power > 60) power = 60;
            power += Nu[power % 10];
            int ntype = -(power + 1);
            int clen = CStr.Len(message, callsign);
            int ihash = clen == 0 ? 0 : (int)WsprCodec.NhashRaw(message.AsSpan(callsign, clen));
            m = 128 * ihash + ntype + 64;
            var grid6 = new byte[16];
            int j = CStr.Len(message, grid);
            for (int i = 0; i < j - 1 && i < 6; i++) grid6[i] = message[grid + i + 1];
            grid6[5] = message[grid];
            n = PackCall(grid6, 0);
        }
        else if (i2 < mlen)
        {
            int callsign = tok.Next(" ", true);
            if (callsign < 0) return false;
            if (i2 == 0 || i2 > CStr.Len(message, callsign)) return false;
            int powstr = tok.Next(" ");
            if (powstr < 0) return false;
            int power = CStr.Atoi(message, powstr);
            if (power < 0) power = 0;
            if (power > 60) power = 60;
            power += Nu[power % 10];
            PackPrefix(message, callsign, out int pn1, out int ng, out int nadd);
            int ntype = power + 1 + nadd;
            m = 128 * ng + ntype + 64;
            n = (uint)pn1;
        }
        else return false;

        var data = new byte[11];
        data[0] = (byte)(n >> 20);
        data[1] = (byte)(n >> 12);
        data[2] = (byte)(n >> 4);
        data[3] = (byte)(((n & 0x0F) << 4) + (uint)((m >> 18) & 0x0F));
        data[4] = (byte)(m >> 10);
        data[5] = (byte)(m >> 2);
        data[6] = (byte)((m & 0x03) << 6);

        var check = new sbyte[11];
        for (int i = 0; i < 11; i++) check[i] = (sbyte)data[i];
        Unpk(check, ht, new byte[23], new byte[13]);

        Span<byte> channelbits = stackalloc byte[176];
        WsprCodec.ConvEncode(channelbits, data, 11);
        WsprCodec.Interleave(channelbits);
        var pr3 = WsprCodec.Pr3;
        for (int i = 0; i < 162; i++) symbols[i] = (byte)(2 * channelbits[i] + pr3[i]);
        return true;
    }

    // ============================================================ genwspr.f90 / wqencode.f90

    /// <summary>
    /// genwspr: 162 toni (0..3) di un messaggio WSPR. Restituisce false se il messaggio non e' di uno
    /// dei tre tipi codificabili (in WSJT-X i dati sarebbero indefiniti).
    /// </summary>
    public static bool GenWspr(string message, Span<int> itone)
    {
        var data0 = new byte[11];
        if (!WqEncode(F.Fix(message, 22), out _, data0)) return false;
        Span<byte> symbol = stackalloc byte[176];
        WsprCodec.ConvEncode(symbol, data0, 11);
        WsprCodec.Interleave(symbol);
        var pr3 = WsprCodec.Pr3;
        for (int i = 0; i < 162; i++) itone[i] = pr3[i] + 2 * symbol[i];
        return true;
    }

    /// <summary>Tipo di un messaggio WSPR (1 standard, 2 nominativo composto, 3 hash con locatore a 6), 0 se non codificabile.</summary>
    public static int MessageType(string message)
    {
        var d = new byte[11];
        if (!WqEncode(F.Fix(message, 22), out int t, d)) return 0;
        return t;
    }

    /// <summary>wqencode: msg di 22 caratteri; data0 riceve gli 11 byte (pack50).</summary>
    internal static bool WqEncode(string msg, out int mtype, byte[] data0)
    {
        mtype = 0;
        int i1 = F.Index(msg, " ");
        int i2 = F.Index(msg, "/");
        int i3 = F.Index(msg, "<");
        string call1 = F.Fix(i1 >= 2 ? F.Sub(msg, 1, i1 - 1) : "", 12);
        if (!(i1 < 3 || i1 > 7 || i2 > 0 || i3 > 0))
        {
            string grid4 = F.Sub(msg, i1 + 1, i1 + 4);
            string c6 = F.Fix(call1, 6);
            PackCallF(ref c6, out int n1, out bool lbad1);
            call1 = c6 + call1[6..];        // packcall modifica i primi 6 caratteri di call1
            PackGridF(ref grid4, out int ng, out bool lbad2);
            if (!lbad1 && !lbad2)
            {
                if (!F.ListReadInt(F.Sub(msg, i1 + 5, 22), out int ndbm)) return false;
                if (ndbm < 0) ndbm = 0;
                if (ndbm > 60) ndbm = 60;
                ndbm += Nu[ndbm % 10];
                int n2 = 128 * ng + (ndbm + 64);
                Pack50(n1, n2, data0);
                mtype = 1;
                return true;
            }
        }
        if (i2 >= 2 && i3 < 1)
        {
            if (F.Index(call1, "/") == 0) return false;
            if (!PackPfxF(call1, out int n1, out int ng, out int nadd)) return false;
            if (!F.ListReadInt(F.Sub(msg, i1 + 1, 22), out int ndbm)) return false;
            if (ndbm < 0) ndbm = 0;
            if (ndbm > 60) ndbm = 60;
            ndbm += Nu[ndbm % 10];
            int ntype = ndbm + 1 + nadd;
            int n2 = 128 * ng + ntype + 64;
            Pack50(n1, n2, data0);
            mtype = 2;
            return true;
        }
        if (i3 == 1)
        {
            int i4 = F.Index(msg, ">");
            if (i4 < 3 || i4 - 2 > 12) return false;
            string c1 = F.Sub(msg, 2, i4 - 1);
            int ih = (int)(WsprCodec.NhashRaw(Encoding.ASCII.GetBytes(c1)) & 32767);
            int i5 = F.Index(F.Trim(F.Sub(msg, i1 + 1, 22)), " ");
            if (i5 < 2) return false;
            string call2 = F.Fix(F.Sub(msg, i1 + 2, i1 + i5 - 1) + F.Sub(msg, i1 + 1, i1 + 1) + "        ", 12);
            string c6 = F.Fix(call2, 6);
            PackCallF(ref c6, out int n1, out bool lbad1);
            if (lbad1) return false;
            if (!F.ListReadInt(F.Sub(msg, i1 + i5 + 1, 22), out int ndbm)) return false;
            if (ndbm < 0) ndbm = 0;
            if (ndbm > 60) ndbm = 60;
            ndbm += Nu[ndbm % 10];
            int ntype = -(ndbm + 1);
            int n2 = 128 * ih + ntype + 64;
            Pack50(n1, n2, data0);
            mtype = 3;
            return true;
        }
        return false;
    }

    private static void Pack50(int n1, int n2, byte[] dat)
    {
        dat[0] = (byte)((n1 >> 20) & 255);
        dat[1] = (byte)((n1 >> 12) & 255);
        dat[2] = (byte)((n1 >> 4) & 255);
        dat[3] = (byte)(16 * (n1 & 15) + ((n2 >> 18) & 15));
        dat[4] = (byte)((n2 >> 10) & 255);
        dat[5] = (byte)((n2 >> 2) & 255);
        dat[6] = (byte)(64 * (n2 & 3));
        dat[7] = dat[8] = dat[9] = dat[10] = 0;
    }

    internal static int NChar(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'A' && c <= 'Z') return c - 'A' + 10;
        if (c >= 'a' && c <= 'z') return c - 'a' + 10;
        if (c >= ' ') return 36;
        throw new ArgumentException("Carattere non valido nel nominativo");
    }

    /// <summary>packcall di packjt.f90 (callsign character*6, modificato in place).</summary>
    internal static void PackCallF(ref string callsign, out int ncall, out bool text)
    {
        const int NBase = 37 * 36 * 10 * 27 * 27 * 27;
        text = false;
        ncall = 0;
        if (F.Sub(callsign, 1, 4) == "3DA0") callsign = F.Fix("3D0" + F.Sub(callsign, 5, 6), 6);
        if (F.Sub(callsign, 1, 2) == "3X" && F.Ch(callsign, 3) >= 'A' && F.Ch(callsign, 3) <= 'Z')
            callsign = F.Fix("Q" + F.Sub(callsign, 3, 6), 6);
        if (F.Sub(callsign, 1, 3) == "CQ ")
        {
            ncall = NBase + 1;
            if (char.IsAsciiDigit(F.Ch(callsign, 4)) && char.IsAsciiDigit(F.Ch(callsign, 5)) && char.IsAsciiDigit(F.Ch(callsign, 6)))
            {
                F.ListReadInt(F.Sub(callsign, 4, 6), out int nfreq);
                ncall = NBase + 3 + nfreq;
            }
            return;
        }
        if (F.Sub(callsign, 1, 4) == "QRZ ") { ncall = NBase + 2; return; }
        if (F.Sub(callsign, 1, 3) == "DE ") { ncall = 267796945; return; }

        string tmp;
        if (char.IsAsciiDigit(F.Ch(callsign, 3))) tmp = callsign;
        else if (char.IsAsciiDigit(F.Ch(callsign, 2)))
        {
            if (F.Ch(callsign, 6) != ' ') { text = true; return; }
            tmp = F.Fix(" " + F.Sub(callsign, 1, 5), 6);
        }
        else { text = true; return; }

        var t = tmp.ToCharArray();
        for (int i = 0; i < 6; i++) if (t[i] >= 'a' && t[i] <= 'z') t[i] = (char)(t[i] - 'a' + 'A');
        static bool Up(char c) => c >= 'A' && c <= 'Z';
        static bool Dg(char c) => c >= '0' && c <= '9';
        int ok = 0;
        if (Up(t[0]) || t[0] == ' ' || Dg(t[0])) ok++;
        if (Up(t[1]) || Dg(t[1])) ok++;
        if (Dg(t[2])) ok++;
        if (Up(t[3]) || t[3] == ' ') ok++;
        if (Up(t[4]) || t[4] == ' ') ok++;
        if (Up(t[5]) || t[5] == ' ') ok++;
        if (ok != 6) { text = true; return; }
        ncall = NChar(t[0]);
        ncall = 36 * ncall + NChar(t[1]);
        ncall = 10 * ncall + NChar(t[2]);
        ncall = 27 * ncall + NChar(t[3]) - 10;
        ncall = 27 * ncall + NChar(t[4]) - 10;
        ncall = 27 * ncall + NChar(t[5]) - 10;
    }

    /// <summary>packgrid di packjt.f90 (grid character*4, modificato in place per i rapporti).</summary>
    internal static void PackGridF(ref string grid, out int ng, out bool text)
    {
        const int NgBase = 180 * 180;
        text = false;
        ng = 0;
        if (grid == "    ") { ng = NgBase + 1; return; }
        if (grid[0] == '-')
        {
            if (!F.ListReadInt(F.Sub(grid, 2, 3), out int n)) { text = true; return; }
            if (n >= 1 && n <= 30) { ng = NgBase + 1 + n; return; }
        }
        else if (F.Sub(grid, 1, 2) == "R-")
        {
            if (!F.ListReadInt(F.Sub(grid, 3, 4), out int n)) { text = true; return; }
            if (n >= 1 && n <= 30) { ng = NgBase + 31 + n; return; }
        }
        else if (grid == "RO  ") { ng = NgBase + 62; return; }
        else if (grid == "RRR ") { ng = NgBase + 63; return; }
        else if (grid == "73  ") { ng = NgBase + 64; return; }
        else goto check10;

        check10:
        {
            int n = 99;
            char c1 = grid[0];
            if (!ReadIntOrKeep(grid, ref n)) ReadIntOrKeep(F.Sub(grid, 2, 4), ref n);
            if (n >= -50 && n <= 49)
            {
                grid = (c1 == 'R' ? "LA" : "KA") + (n + 50).ToString("00");
            }
            else
            {
                if (grid[0] < 'A' || grid[0] > 'R') text = true;
                if (grid[1] < 'A' || grid[1] > 'R') text = true;
                if (grid[2] < '0' || grid[2] > '9') text = true;
                if (grid[3] < '0' || grid[3] > '9') text = true;
                if (text) return;
            }
        }
        // 40: grid2deg(grid//'mm55')
        Grid2Deg(grid + "mm", out float dlong, out float dlat);
        int lng = (int)dlong;
        int lat = (int)(dlat + 90.0f);
        ng = (lng + 180) / 2 * 180 + lat;
    }

    /// <summary>read(s,*,err=,end=) n: true se letto; in caso di errore o fine n resta invariato.</summary>
    private static bool ReadIntOrKeep(string s, ref int n)
    {
        if (F.ListReadInt(s, out int v)) { n = v; return true; }
        return false;
    }

    internal static void Grid2Deg(string grid0, out float dlong, out float dlat)
    {
        var g = F.Fix(grid0, 6).ToCharArray();
        int i = g[4];
        if (g[4] == ' ' || i <= 64 || i >= 128) { g[4] = 'm'; g[5] = 'm'; }
        if (g[0] >= 'a' && g[0] <= 'z') g[0] = (char)(g[0] + 'A' - 'a');
        if (g[1] >= 'a' && g[1] <= 'z') g[1] = (char)(g[1] + 'A' - 'a');
        if (g[4] >= 'A' && g[4] <= 'Z') g[4] = (char)(g[4] - 'A' + 'a');
        if (g[5] >= 'A' && g[5] <= 'Z') g[5] = (char)(g[5] - 'A' + 'a');
        int nlong = 180 - 20 * (g[0] - 'A');
        int n20d = 2 * (g[2] - '0');
        float xminlong = 5 * (g[4] - 'a' + 0.5f);
        dlong = nlong - n20d - xminlong / 60.0f;
        int nlat = -90 + 10 * (g[1] - 'A') + g[3] - '0';
        float xminlat = 2.5f * (g[5] - 'a' + 0.5f);
        dlat = nlat + xminlat / 60.0f;
    }

    /// <summary>packpfx di packjt.f90 (call1 character*12).</summary>
    private static bool PackPfxF(string call1, out int n1, out int ng, out int nadd)
    {
        int i1 = F.Index(call1, "/");
        bool text;
        n1 = 0; ng = 0; nadd = 0;
        if (F.Ch(call1, i1 + 2) == ' ')
        {
            string c0 = F.Fix(F.Sub(call1, 1, i1 - 1), 6);
            PackCallF(ref c0, out n1, out text);
            int nc = F.Ch(call1, i1 + 1);
            int n = nc >= 48 && nc <= 57 ? nc - 48 : nc >= 65 && nc <= 90 ? nc - 65 + 10 : 38;
            nadd = 1;
            ng = 60000 - 32768 + n;
        }
        else if (F.Ch(call1, i1 + 3) == ' ')
        {
            string c0 = F.Fix(F.Sub(call1, 1, i1 - 1), 6);
            PackCallF(ref c0, out n1, out text);
            int n = 10 * (F.Ch(call1, i1 + 1) - 48) + F.Ch(call1, i1 + 2) - 48;
            nadd = 1;
            ng = 60000 + 26 + n;
        }
        else
        {
            string pfx = F.Fix(F.Sub(call1, 1, i1 - 1), 3);
            if (pfx[2] == ' ') pfx = F.Fix(" " + pfx[..2], 3);
            if (pfx[2] == ' ') pfx = F.Fix(" " + pfx[..2], 3);
            string c0 = F.Fix(F.Sub(call1, i1 + 1, 12), 6);
            PackCallF(ref c0, out n1, out text);
            ng = 0;
            for (int i = 0; i < 3; i++)
            {
                int nc = pfx[i];
                int n = nc >= 48 && nc <= 57 ? nc - 48 : nc >= 65 && nc <= 90 ? nc - 65 + 10 : 36;
                ng = 37 * ng + n;
            }
            nadd = 0;
            if (ng >= 32768) { ng -= 32768; nadd = 1; }
        }
        return !text;
    }
}
