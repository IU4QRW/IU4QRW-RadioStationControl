namespace Ft8Decoder.Codec;

/// <summary>
/// Messaggi JT4/JT9/JT65 a 72 bit (12 simboli da 6 bit): port fedele di packjt.f90 (packmsg,
/// unpackmsg, packtext, getpfx1/2, unpackcall, unpackgrid...), fmtmsg.f90 e chkmsg.f90 di WSJT-X
/// 3.0.2. Le stringhe seguono la semantica Fortran a lunghezza fissa (character*22 ecc.).
/// </summary>
public static class Jt65Message
{
    private const int NBase = 37 * 36 * 10 * 27 * 27 * 27;   // 262177560
    private const int NgBase = 180 * 180;
    private const string C37 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ ";
    private const string C42 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ +-./?";

    /// <summary>common/pfxcom/addpfx: mai impostato in WSJT-X, quindi 8 caratteri NUL.</summary>
    private static readonly string AddPfx = new('\0', 8);

    private static readonly string[] Pfx =
    [
        "1A","1S","3A","3B6","3B8","3B9","3C","3C0","3D2","3D2C","3D2R","3DA","3V","3W","3X","3Y",
        "3YB","3YP","4J","4L","4S","4U1I","4U1U","4W","4X","5A","5B","5H","5N","5R","5T","5U",
        "5V","5W","5X","5Z","6W","6Y","7O","7P","7Q","7X","8P","8Q","8R","9A","9G","9H",
        "9J","9K","9L","9M2","9M6","9N","9Q","9U","9V","9X","9Y","A2","A3","A4","A5","A6",
        "A7","A9","AP","BS7","BV","BV9","BY","C2","C3","C5","C6","C9","CE","CE0X","CE0Y","CE0Z",
        "CE9","CM","CN","CP","CT","CT3","CU","CX","CY0","CY9","D2","D4","D6","DL","DU","E3",
        "E4","EA","EA6","EA8","EA9","EI","EK","EL","EP","ER","ES","ET","EU","EX","EY","EZ",
        "F","FG","FH","FJ","FK","FKC","FM","FO","FOA","FOC","FOM","FP","FR","FRG","FRJ","FRT",
        "FT5W","FT5X","FT5Z","FW","FY","M","MD","MI","MJ","MM","MU","MW","H4","H40","HA",
        "HB","HB0","HC","HC8","HH","HI","HK","HK0","HK0M","HL","HM","HP","HR","HS","HV","HZ",
        "I","IS","IS0","J2","J3","J5","J6","J7","J8","JA","JDM","JDO","JT","JW",
        "JX","JY","K","KG4","KH0","KH1","KH2","KH3","KH4","KH5","KH5K","KH6","KH7","KH8","KH9","KL",
        "KP1","KP2","KP4","KP5","LA","LU","LX","LY","LZ","OA","OD","OE","OH","OH0","OJ0","OK",
        "OM","ON","OX","OY","OZ","P2","P4","PA","PJ2","PJ7","PY","PY0F","PT0S","PY0T","PZ","R1F",
        "R1M","S0","S2","S5","S7","S9","SM","SP","ST","SU","SV","SVA","SV5","SV9","T2","T30",
        "T31","T32","T33","T5","T7","T8","T9","TA","TF","TG","TI","TI9","TJ","TK","TL",
        "TN","TR","TT","TU","TY","TZ","UA","UA2","UA9","UK","UN","UR","V2","V3","V4","V5",
        "V6","V7","V8","VE","VK","VK0H","VK0M","VK9C","VK9L","VK9M","VK9N","VK9W","VK9X","VP2E","VP2M","VP2V",
        "VP5","VP6","VP6D","VP8","VP8G","VP8H","VP8O","VP8S","VP9","VQ9","VR","VU","VU4","VU7","XE","XF4",
        "XT","XU","XW","XX9","XZ","YA","YB","YI","YJ","YK","YL","YN","YO","YS","YU","YV",
        "YV0","Z2","Z3","ZA","ZB","ZC4","ZD7","ZD8","ZD9","ZF","ZK1N","ZK1S","ZK2","ZK3","ZL","ZL7",
        "ZL8","ZL9","ZP","ZS","ZS8","KC4","E5",
    ];
    private const string Sfx = "P0123456789A";

    static Jt65Message()
    {
        if (Pfx.Length != 339) throw new InvalidOperationException("tabella prefissi JT65");
    }

    private static string Pfx5(int k) => F.Fix(Pfx[k - 1], 5);

    /// <summary>fmtmsg: maiuscole e spazi multipli ridotti a uno (lunghezza invariata).</summary>
    public static string FmtMsg(string msg)
    {
        int len = msg.Length;
        var a = msg.ToCharArray();
        int iz = len;
        for (int i = 1; i <= len; i++)
        {
            if (a[i - 1] >= 'a' && a[i - 1] <= 'z') a[i - 1] = (char)(a[i - 1] + 'A' - 'a');
            if (a[i - 1] != ' ') iz = i;
        }
        msg = new string(a);
        for (int iter = 1; iter <= 37; iter++)
        {
            int ib2 = F.Index(F.Sub(msg, 1, iz), "  ");
            if (ib2 < 1) break;
            msg = F.Fix(F.Sub(msg, 1, ib2) + (ib2 + 2 <= len ? msg[(ib2 + 1)..] : ""), len);
            iz--;
        }
        return msg;
    }

    /// <summary>chkmsg: riconosce " OOO" e i messaggi brevi RO/RRR/73 (message character*22 modificato).</summary>
    public static void ChkMsg(ref string message, out string cok, out int nspecial, out float flip)
    {
        nspecial = 0; flip = 1.0f; cok = "   ";
        int i;
        for (i = 22; i >= 1; i--) if (message[i - 1] != ' ') break;
        if (i < 1) i = 22;
        if (i >= 11)
        {
            if (F.Sub(message, i - 3, i) == " OOO" || F.Sub(message, 20, 22) == " OO")
            {
                cok = "OOO"; flip = -1.0f;
                message = F.Sub(message, 20, 22) == " OO" ? F.Fix(F.Sub(message, 1, 19), 22) : F.Fix(F.Sub(message, 1, i - 4), 22);
            }
        }
        if (message == F.Fix("RO", 22)) nspecial = 2;
        if (message == F.Fix("RRR", 22)) nspecial = 3;
        if (message == F.Fix("73", 22)) nspecial = 4;
    }

    /// <summary>packmsg: msg0 (22 caratteri) -> dat[12] simboli da 6 bit; itype 1..6.</summary>
    public static void PackMsg(string msg0, Span<int> dat, out int itype)
    {
        itype = 1;
        string msg = FmtMsg(F.Fix(msg0, 22));
        if (F.Sub(msg, 1, 3) == "CQ " && IsD(msg[3]) && msg[4] == ' ') msg = F.Fix("CQ 00" + msg[3..], 22);
        if (F.Sub(msg, 1, 6) == "CQ DX ") msg = F.Set(msg, 3, 3, "9");
        if (F.Sub(msg, 1, 3) == "CQ " && IsU(msg[3]) && IsU(msg[4]) && msg[5] == ' ') msg = F.Fix("E9" + msg[3..], 22);

        string c1 = F.Fix("", 12), c2 = F.Fix("", 12), c3 = "    ";
        int nc1 = 0, nc2 = 0, ng = 0, k1 = 0, k2 = 0, nv2a = 0, nv2b = 0;
        bool text1 = false, text2 = false, text3 = false;
        int i;
        if (F.Sub(msg, 1, 3) == "CQ ")
        {
            i = 3;
            if (IsD(msg[3]) && IsD(msg[4]) && IsD(msg[5])) i = 7;
        }
        else
        {
            for (i = 1; i <= 22; i++) if (msg[i - 1] == ' ') break;
            if (i > 22) goto Text;
        }
        int ia = i;
        c1 = F.Fix(F.Sub(msg, 1, ia - 1), 12);
        for (i = ia + 1; i <= 22; i++) if (msg[i - 1] == ' ') break;
        if (i > 22) goto Text;
        int ib = i;
        c2 = F.Fix(F.Sub(msg, ia + 1, ib - 1), 12);
        for (i = ib + 1; i <= 22; i++) if (msg[i - 1] == ' ') break;
        if (i > 22) goto Text;
        int ic = i;
        c3 = "    ";
        if (ic >= ib + 1) c3 = F.Fix(F.Sub(msg, ib + 1, ic), 4);
        if (c3 == "OOO ") c3 = "    ";
        GetPfx1(ref c1, out k1, out nv2a);
        if (nv2a >= 4) goto Text;
        PackCall12(ref c1, out nc1, out text1);
        if (text1) goto Text;
        GetPfx1(ref c2, out k2, out nv2b);
        PackCall12(ref c2, out nc2, out text2);
        if (text2) goto Text;
        if (nv2a == 2 || nv2a == 3 || nv2b == 2 || nv2b == 3)
        {
            if (k1 < 0 || k2 < 0 || k1 * k2 != 0) goto Text;
            if (k2 > 0) k2 += 450;
            int k = Math.Max(k1, k2);
            if (k > 0) c3 = K2Grid(k)[..4];
        }
        WsprMessage.PackGridF(ref c3, out ng, out text3);

        if (nv2a < 4 && nv2b < 4 && !text1 && !text2 && !text3) goto Encode;

        nc1 = 0;
        if (nv2b == 4)
        {
            if (F.Sub(c1, 1, 3) == "CQ " && !text3) nc1 = 262178563 + k2;
            if (F.Sub(c1, 1, 4) == "QRZ " && !text3) nc1 = 264002072 + k2;
            if (F.Sub(c1, 1, 3) == "DE " && !text3) nc1 = 265825581 + k2;
        }
        else if (nv2b == 5)
        {
            if (F.Sub(c1, 1, 3) == "CQ " && !text3) nc1 = 267649090 + k2;
            if (F.Sub(c1, 1, 4) == "QRZ " && !text3) nc1 = 267698375 + k2;
            if (F.Sub(c1, 1, 3) == "DE " && !text3) nc1 = 267747660 + k2;
        }
        if (nc1 != 0) goto Encode;

    Text:
        itype = 6;
        PackText(msg, out nc1, out nc2, out ng);
        ng += 32768;

    Encode:
        if (itype != 6) itype = Math.Max(nv2a, nv2b);
        dat[0] = (nc1 >> 22) & 63;
        dat[1] = (nc1 >> 16) & 63;
        dat[2] = (nc1 >> 10) & 63;
        dat[3] = (nc1 >> 4) & 63;
        dat[4] = 4 * (nc1 & 15) + ((nc2 >> 26) & 3);
        dat[5] = (nc2 >> 20) & 63;
        dat[6] = (nc2 >> 14) & 63;
        dat[7] = (nc2 >> 8) & 63;
        dat[8] = (nc2 >> 2) & 63;
        dat[9] = 16 * (nc2 & 3) + ((ng >> 12) & 15);
        dat[10] = (ng >> 6) & 63;
        dat[11] = ng & 63;
    }

    private static bool IsD(char c) => c >= '0' && c <= '9';
    private static bool IsU(char c) => c >= 'A' && c <= 'Z';

    /// <summary>packcall su c(1:6) di un character*12 (il dummy e' character*6, modificato in place).</summary>
    private static void PackCall12(ref string c12, out int ncall, out bool text)
    {
        string s6 = c12[..6];
        WsprMessage.PackCallF(ref s6, out ncall, out text);
        c12 = s6 + c12[6..];
    }

    private static void PackText(string msg, out int nc1, out int nc2, out int nc3)
    {
        static int Code(char ch) { int j = C42.IndexOf(ch); return j < 0 ? 36 : j; }
        nc1 = 0; nc2 = 0; nc3 = 0;
        for (int i = 1; i <= 5; i++) nc1 = 42 * nc1 + Code(msg[i - 1]);
        for (int i = 6; i <= 10; i++) nc2 = 42 * nc2 + Code(msg[i - 1]);
        for (int i = 11; i <= 13; i++) nc3 = 42 * nc3 + Code(msg[i - 1]);
        nc1 += nc1;
        if ((nc3 & 32768) != 0) nc1++;
        nc2 += nc2;
        if ((nc3 & 65536) != 0) nc2++;
        nc3 &= 32767;
    }

    private static string UnpackText(int nc1a, int nc2a, int nc3a)
    {
        int nc1 = nc1a, nc2 = nc2a, nc3 = nc3a & 32767;
        if ((nc1 & 1) != 0) nc3 += 32768;
        nc1 /= 2;
        if ((nc2 & 1) != 0) nc3 += 65536;
        nc2 /= 2;
        var m = new char[22];
        for (int i = 5; i >= 1; i--) { m[i - 1] = C42Pad(nc1 % 42); nc1 /= 42; }
        for (int i = 10; i >= 6; i--) { m[i - 1] = C42Pad(nc2 % 42); nc2 /= 42; }
        for (int i = 13; i >= 11; i--) { m[i - 1] = C42Pad(nc3 % 42); nc3 /= 42; }
        for (int i = 14; i <= 22; i++) m[i - 1] = ' ';
        return new string(m);
    }

    /// <summary>c(j:j) con c character*44 (gli ultimi due sono spazi).</summary>
    private static char C42Pad(int j) => j >= 0 && j < 42 ? C42[j] : ' ';

    /// <summary>getpfx1: prefisso/suffisso aggiuntivo (callsign character*12 modificato in place).</summary>
    private static void GetPfx1(ref string callsign, out int k, out int nv2)
    {
        string callsign0 = callsign;
        nv2 = 1;
        int iz = F.Index(callsign, " ") - 1;
        if (iz < 0) iz = 12;
        int islash = F.Index(F.Sub(callsign, 1, iz), "/");
        k = 0;
        string c;
        if (islash > 0 && islash <= iz - 4)
        {
            c = F.Fix(F.Sub(callsign, 1, islash - 1), 8);
            callsign = F.Fix(F.Sub(callsign, islash + 1, iz), 12);
            for (int i = 1; i <= Pfx.Length; i++)
                if (F.Eq(F.Sub(Pfx5(i), 1, 4), c)) { k = i; nv2 = 2; goto L10; }
            if (AddPfx == c) { k = 449; nv2 = 2; goto L10; }
        }
        else if (islash == iz - 1)
        {
            c = F.Fix(F.Sub(callsign, islash + 1, iz), 8);
            callsign = F.Fix(F.Sub(callsign, 1, islash - 1), 12);
            for (int i = 1; i <= Sfx.Length; i++)
                if (Sfx[i - 1] == c[0]) { k = 400 + i; nv2 = 3; goto L10; }
        }
    L10:
        if (islash != 0 && k == 0)
        {
            string lof = F.Fix(F.Sub(callsign0, 1, islash - 1), 12);
            string rof = F.Fix(F.Sub(callsign0, islash + 1, 12), 12);
            int llof = F.LenTrim(lof), lrof = F.LenTrim(rof);
            bool ispfx = llof > 0 && llof <= 4;
            bool issfx = lrof > 0 && lrof <= 3;
            bool invalid = !(ispfx || issfx);
            if (ispfx && issfx)
            {
                if (llof < 3) issfx = false;
                if (lrof < 3) ispfx = false;
                if (ispfx && issfx)
                {
                    int ch = callsign0[islash - 2];
                    if (ch >= '0' && ch <= '9') issfx = false; else ispfx = false;
                }
            }
            if (invalid) k = -1;
            else
            {
                if (ispfx)
                {
                    string tpfx = F.Fix(lof, 4);
                    k = WsprMessage.NChar(tpfx[0]);
                    k = 37 * k + WsprMessage.NChar(tpfx[1]);
                    k = 37 * k + WsprMessage.NChar(tpfx[2]);
                    k = 37 * k + WsprMessage.NChar(tpfx[3]);
                    nv2 = 4;
                    int i = F.Index(callsign0, "/");
                    callsign = F.Fix(F.Sub(callsign0, i + 1, 12), 12);
                }
                if (issfx)
                {
                    string tsfx = F.Fix(rof, 3);
                    k = WsprMessage.NChar(tsfx[0]);
                    k = 37 * k + WsprMessage.NChar(tsfx[1]);
                    k = 37 * k + WsprMessage.NChar(tsfx[2]);
                    nv2 = 5;
                    int i = F.Index(callsign0, "/");
                    callsign = F.Fix(F.Sub(callsign0, 1, i - 1), 12);
                }
            }
        }
    }

    /// <summary>getpfx2 (callsign character*12 modificato in place).</summary>
    private static string GetPfx2(int k0, string callsign)
    {
        int k = k0;
        if (k > 450) k -= 450;
        if (k >= 1 && k <= Pfx.Length)
        {
            string p = Pfx5(k);
            int iz = F.Index(p, " ") - 1;
            return F.Fix(F.Sub(p, 1, iz) + "/" + callsign, 12);
        }
        if (k >= 401 && k <= 400 + Sfx.Length)
        {
            int iz = F.Index(callsign, " ") - 1;
            return F.Fix(F.Sub(callsign, 1, iz) + "/" + Sfx[k - 401], 12);
        }
        if (k == 449)
        {
            int iz = F.Index(AddPfx, " ") - 1;
            if (iz < 1) iz = 8;
            return F.Fix(F.Sub(AddPfx, 1, iz) + "/" + callsign, 12);
        }
        return callsign;
    }

    private static int Grid2K(string grid6)
    {
        WsprMessage.Grid2Deg(F.Fix(grid6, 6), out float xlong, out float xlat);
        int nlong = F.NInt(xlong), nlat = F.NInt(xlat);
        int k = 0;
        if (nlat >= 85) k = 5 * (nlong + 179) / 2 + nlat - 84;
        return k;
    }

    private static string K2Grid(int k)
    {
        int nlong = 2 * ((k - 1) / 5 % 90) - 179;
        if (k > 450) nlong += 180;
        int nlat = (k - 1) % 5 + 85;
        return Deg2Grid(nlong, nlat);
    }

    /// <summary>deg2grid (aritmetica in REAL*4).</summary>
    internal static string Deg2Grid(float dlong0, float dlat)
    {
        float dlong = dlong0;
        if (dlong < -180.0f) dlong += 360.0f;
        if (dlong > 180.0f) dlong -= 360.0f;
        int nlong = (int)(60.0f * (180.0f - dlong) / 5.0f);
        int n1 = nlong / 240, n2 = (nlong - 240 * n1) / 24, n3 = nlong - 240 * n1 - 24 * n2;
        var g = new char[6];
        g[0] = (char)('A' + n1); g[2] = (char)('0' + n2); g[4] = (char)('a' + n3);
        int nlat = (int)(60.0f * (dlat + 90) / 2.5f);
        n1 = nlat / 240; n2 = (nlat - 240 * n1) / 24; n3 = nlat - 240 * n1 - 24 * n2;
        g[1] = (char)('A' + n1); g[3] = (char)('0' + n2); g[5] = (char)('a' + n3);
        return new string(g);
    }

    /// <summary>unpackcall: word character*12, psfx character*4.</summary>
    private static string UnpackCall(int ncall, out int iv2, out string psfx)
    {
        var word = F.Fix("......", 12).ToCharArray();
        var p = "    ".ToCharArray();
        int n = ncall;
        iv2 = 0;
        string w;
        if (n >= 262177560) goto L20;
        int i = n % 27 + 11; word[5] = C37[i - 1]; n /= 27;
        i = n % 27 + 11; word[4] = C37[i - 1]; n /= 27;
        i = n % 27 + 11; word[3] = C37[i - 1]; n /= 27;
        i = n % 10 + 1; word[2] = C37[i - 1]; n /= 10;
        i = n % 36 + 1; word[1] = C37[i - 1]; n /= 36;
        i = n + 1; word[0] = C37[i - 1];
        w = new string(word);
        for (i = 1; i <= 4; i++) if (w[i - 1] != ' ') { w = F.Fix(w[(i - 1)..], 12); break; }
        goto L999;

    L20:
        w = new string(word);
        if (n >= 267796946) goto L999;
        if (n >= 262178563 && n <= 264002071) { iv2 = 1; Pfx4(n - 262178563, p); }
        else if (n >= 264002072 && n <= 265825580) { iv2 = 2; Pfx4(n - 264002072, p); }
        else if (n >= 265825581 && n <= 267649089) { iv2 = 3; Pfx4(n - 265825581, p); }
        else if (n >= 267649090 && n <= 267698374) { iv2 = 4; Sfx3(n - 267649090, p); }
        else if (n >= 267698375 && n <= 267747659) { iv2 = 5; Sfx3(n - 267698375, p); }
        else if (n >= 267747660 && n <= 267796944) { iv2 = 6; Sfx3(n - 267747660, p); }
        else if (n == 267796945) { iv2 = 7; p = "    ".ToCharArray(); }

    L999:
        if (F.Sub(w, 1, 3) == "3D0") w = F.Fix("3DA0" + w[3..], 12);
        if (w[0] == 'Q' && w[1] >= 'A' && w[1] <= 'Z') w = F.Fix("3X" + w[1..], 12);
        psfx = new string(p);
        return w;

        static void Pfx4(int n, char[] p)
        {
            p[3] = C37[n % 37]; n /= 37;
            p[2] = C37[n % 37]; n /= 37;
            p[1] = C37[n % 37]; n /= 37;
            p[0] = C37[n];
        }
        static void Sfx3(int n, char[] p)
        {
            p[2] = C37[n % 37]; n /= 37;
            p[1] = C37[n % 37]; n /= 37;
            p[0] = C37[n];
        }
    }

    private static string UnpackGrid(int ng)
    {
        string grid = "    ";
        if (ng >= 32400) goto L10;
        float dlat = ng % 180 - 90;
        float dlong = ng / 180 * 2 - 180 + 2;
        grid = Deg2Grid(dlong, dlat)[..4];
        if (grid[..2] == "KA")
        {
            int n = int.Parse(grid[2..4]) - 50;
            grid = F.Fix(F.FormatI(n, 3, 2), 4);
            if (grid[0] == ' ') grid = "+" + grid[1..];
        }
        else if (grid[..2] == "LA")
        {
            int n = int.Parse(grid[2..4]) - 50;
            grid = F.Fix("R" + F.FormatI(n, 3, 2), 4);
            if (grid[1] == ' ') grid = "R+" + grid[2..];
        }
        return grid;

    L10:
        {
            int n = ng - NgBase - 1;
            if (n >= 1 && n <= 30) grid = F.Fix(F.FormatI(-n, 3, 2), 4);
            else if (n >= 31 && n <= 60) grid = F.Fix("R" + F.FormatI(-(n - 30), 3, 2), 4);
            else if (n == 61) grid = "RO  ";
            else if (n == 62) grid = "RRR ";
            else if (n == 63) grid = "73  ";
        }
        return grid;
    }

    /// <summary>unpackmsg: dat[12] -> messaggio character*22.</summary>
    public static string UnpackMsg(ReadOnlySpan<int> dat)
    {
        bool cqnnn = false;
        int nc1 = (dat[0] << 22) + (dat[1] << 16) + (dat[2] << 10) + (dat[3] << 4) + ((dat[4] >> 2) & 15);
        int nc2 = ((dat[4] & 3) << 26) + (dat[5] << 20) + (dat[6] << 14) + (dat[7] << 8) + (dat[8] << 2) + ((dat[9] >> 4) & 3);
        int ng = ((dat[9] & 15) << 12) + (dat[10] << 6) + dat[11];
        string msg;
        if (ng >= 32768) { msg = UnpackText(nc1, nc2, ng); goto L100; }

        string c1 = UnpackCall(nc1, out int iv2, out string psfx);
        if (iv2 == 0)
        {
            if (nc1 == NBase + 1) c1 = F.Fix("CQ", 12);
            if (nc1 == NBase + 2) c1 = F.Fix("QRZ", 12);
            int nfreq = nc1 - NBase - 3;
            if (nfreq >= 0 && nfreq <= 999) { c1 = F.Fix("CQ " + nfreq.ToString("000"), 12); cqnnn = true; }
        }
        string c2 = UnpackCall(nc2, out _, out _);
        string grid = UnpackGrid(ng);

        if (iv2 > 0)
        {
            var pa = psfx.ToCharArray();
            for (int i = 0; i < 4; i++) if (pa[i] == '\0') pa[i] = ' ';
            psfx = new string(pa);
            int n1 = F.LenTrim(psfx), n2 = F.LenTrim(c2);
            string ps = psfx[..n1], cc2 = c2[..n2];
            msg = F.Fix("", 22);
            if (iv2 == 1) msg = F.Fix("CQ " + ps + "/" + cc2 + " " + grid, 22);
            if (iv2 == 2) msg = F.Fix("QRZ " + ps + "/" + cc2 + " " + grid, 22);
            if (iv2 == 3) msg = F.Fix("DE " + ps + "/" + cc2 + " " + grid, 22);
            if (iv2 == 4) msg = F.Fix("CQ " + cc2 + "/" + ps + " " + grid, 22);
            if (iv2 == 5) msg = F.Fix("QRZ " + cc2 + "/" + ps + " " + grid, 22);
            if (iv2 == 6) msg = F.Fix("DE " + cc2 + "/" + ps + " " + grid, 22);
            if (iv2 == 7)
            {
                int k7 = Grid2K(grid + "ma");
                if (k7 >= 451 && k7 <= 900)
                {
                    c2 = GetPfx2(k7, c2);
                    n2 = F.LenTrim(c2);
                    msg = F.Fix("DE " + c2[..n2], 22);
                }
                else msg = F.Fix("DE " + cc2 + " " + grid, 22);
            }
            goto L100;
        }

        int k = Grid2K(grid + "ma");
        if (k >= 1 && k <= 450) c1 = GetPfx2(k, c1);
        if (k >= 451 && k <= 900) c2 = GetPfx2(k, c2);

        int iz = F.Index(c1, "\0");
        if (iz >= 3) c1 = F.Fix(c1[..(iz - 1)], 12);
        iz = F.Index(c2, "\0");
        if (iz >= 3) c2 = F.Fix(c2[..(iz - 1)], 12);

        var m = F.Fix("", 22).ToCharArray();
        int j = 0;
        if (cqnnn)
        {
            var t = F.Fix(c1, 22);
            for (int q = 0; q < 22; q++) m[q] = t[q];
            j = 7;
            goto L10;
        }
        for (int i = 1; i <= 12; i++)
        {
            j++;
            m[j - 1] = c1[i - 1];
            if (c1[i - 1] == ' ') goto L10;
        }
        j++;
        m[j - 1] = ' ';
    L10:
        for (int i = 1; i <= 12; i++)
        {
            if (j <= 21) j++;
            m[j - 1] = c2[i - 1];
            if (c2[i - 1] == ' ') goto L20;
        }
        if (j <= 21) j++;
        m[j - 1] = ' ';
    L20:
        if (k == 0)
        {
            for (int i = 1; i <= 4; i++)
            {
                if (j <= 21) j++;
                m[j - 1] = grid[i - 1];
            }
            if (j <= 21) j++;
            m[j - 1] = ' ';
        }
        msg = new string(m);

    L100:
        if (F.Sub(msg, 1, 6) == "CQ9DX ") msg = F.Set(msg, 3, 3, " ");
        if (F.Sub(msg, 1, 2) == "E9" && IsU(msg[2]) && IsU(msg[3]) && msg[4] == ' ') msg = F.Fix("CQ " + msg[2..], 22);
        if (F.Sub(msg, 1, 5) == "CQ 00" && IsD(msg[5])) msg = F.Fix("CQ " + msg[5..], 22);
        return msg;
    }
}
