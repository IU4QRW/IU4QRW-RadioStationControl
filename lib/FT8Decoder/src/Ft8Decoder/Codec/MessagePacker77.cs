using System.Text;

namespace Ft8Decoder.Codec;

/// <summary>
/// Codifica/decodifica dei messaggi a 77 bit di FT8/FT4: port di lib/77bit/packjt77.f90
/// (WSJT-X 3.0.2, parte non "var"). A differenza del Fortran lo stato (tabelle hash dei
/// nominativi, chiamate recenti, mycall/dxcall) vive nell'istanza, non in variabili
/// globali: un'istanza per decoder. Le istanze non sono thread-safe.
/// </summary>
public sealed class MessagePacker77
{
    public const int MaxHash = 1000, MaxRecent = 10;
    private const int NTokens = 2063592, Max22 = 4194304, MaxGrid4 = 32400;
    private const string C38 = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ/";
    private const string A1 = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string A2 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string A3 = "0123456789";
    private const string A4 = " ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string C42 = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ+-./?";

    // ---- stato del modulo packjt77
    private readonly string[] _calls10 = Enumerable.Repeat(B13, 1024).ToArray();
    private readonly string[] _calls12 = Enumerable.Repeat(B13, 4096).ToArray();
    private readonly string[] _calls22 = Enumerable.Repeat(B13, MaxHash + 1).ToArray();   // 1-based
    private readonly int[] _ihash22 = Enumerable.Repeat(-1, MaxHash + 1).ToArray();       // 1-based
    private readonly string[] _recentCalls = Enumerable.Repeat(B13, MaxRecent + 1).ToArray();
    private int _nzhash;
    private string _mycall13 = B13, _dxcall13 = B13, _dxbase = "      ";

    // ---- variabili SAVE di unpack77
    private int _hashmy10, _hashmy12, _hashmy22, _hashdx10, _hashdx12, _hashdx22;
    private bool _dxcall13Set, _mycall13Set;
    private string _mycall13_0 = B13, _dxcall13_0 = B13;

    private const string B13 = "             ";

    /// <summary>Il mio nominativo (mycall13): usato per risolvere gli hash in ricezione.</summary>
    public string MyCall { get => F.Trim(_mycall13); set => _mycall13 = F.Fix(value ?? "", 13); }
    /// <summary>Nominativo del corrispondente (dxcall13).</summary>
    public string DxCall { get => F.Trim(_dxcall13); set => _dxcall13 = F.Fix(value ?? "", 13); }
    /// <summary>Base per i messaggi "$DX" (modalita' DXpedition).</summary>
    public string DxBase { get => F.Trim(_dxbase); set => _dxbase = F.Fix(value ?? "", 6); }

    /// <summary>
    /// True se l'ultimo <see cref="Pack77"/> e' passato da un ramo in cui WSJT-X legge
    /// variabili non inizializzate (pack77_3: nserial; pack77_4: c11/n12): in quei casi
    /// l'uscita di WSJT-X dipende dallo stack e non e' riproducibile. Qui si usa 0/spazi.
    /// </summary>
    public bool LastPackUndefined { get; private set; }

    /// <summary>Copia tutto lo stato (tabelle hash, nominativi, variabili SAVE) da un altro packer.</summary>
    public void CopyFrom(MessagePacker77 o)
    {
        Array.Copy(o._calls10, _calls10, _calls10.Length);
        Array.Copy(o._calls12, _calls12, _calls12.Length);
        Array.Copy(o._calls22, _calls22, _calls22.Length);
        Array.Copy(o._ihash22, _ihash22, _ihash22.Length);
        Array.Copy(o._recentCalls, _recentCalls, _recentCalls.Length);
        _nzhash = o._nzhash;
        _mycall13 = o._mycall13; _dxcall13 = o._dxcall13; _dxbase = o._dxbase;
        _hashmy10 = o._hashmy10; _hashmy12 = o._hashmy12; _hashmy22 = o._hashmy22;
        _hashdx10 = o._hashdx10; _hashdx12 = o._hashdx12; _hashdx22 = o._hashdx22;
        _dxcall13Set = o._dxcall13Set; _mycall13Set = o._mycall13Set;
        _mycall13_0 = o._mycall13_0; _dxcall13_0 = o._dxcall13_0;
        LastPackUndefined = o.LastPackUndefined;
    }

    public IReadOnlyList<string> RecentCalls =>_recentCalls.Skip(1).Select(F.Trim).Where(s => s.Length > 0).ToList();

    /// <summary>recent_calls(i), 1-based, 13 caratteri (per MSK40).</summary>
    internal string RecentCall13(int i) => _recentCalls[i];

    /// <summary>recent_calls = ' ' (mskrtd all'avvio).</summary>
    internal void ClearRecentCalls() { for (int i = 1; i <= MaxRecent; i++) _recentCalls[i] = B13; }

    internal string MyCall13 => _mycall13;
    internal string DxCall13 => _dxcall13;

    // =====================================================================  hash

    private string Hash10(int n10)
    {
        string c13 = F.Fix("<...>", 13);
        if (n10 < 0 || n10 > 1023) return c13;
        if (F.LenTrim(_calls10[n10]) > 0) c13 = F.Fix("<" + F.Trim(_calls10[n10]) + ">", 13);
        return c13;
    }

    private string Hash12(int n12)
    {
        string c13 = F.Fix("<...>", 13);
        if (n12 < 0 || n12 > 4095) return c13;
        if (F.LenTrim(_calls12[n12]) > 0) c13 = F.Fix("<" + F.Trim(_calls12[n12]) + ">", 13);
        return c13;
    }

    private string Hash22(int n22)
    {
        for (int i = 1; i <= _nzhash; i++)
            if (_ihash22[i] == n22) return F.Fix("<" + F.Trim(_calls22[i]) + ">", 13);
        return F.Fix("<...>", 13);
    }

    /// <summary>Hash a m bit di un nominativo (ihashcall).</summary>
    public static int IHashCall(string c0, int m)
    {
        c0 = F.Fix(c0, 13);
        long n8 = 0;
        for (int i = 1; i <= 11; i++)
        {
            int j = F.Index(C38, F.Ch(c0, i).ToString()) - 1;
            n8 = 38L * n8 + j;
        }
        return IHashCallFromN8(n8, m);
    }

    private static int IHashCallFromN8(long n8, int m)
    {
        ReadOnlySpan<long> hashFactor = [2419, 62655, 10, 0];
        Span<long> b = stackalloc long[4], p = stackalloc long[4];
        long x = n8;
        for (int i = 0; i <= 3; i++) { b[i] = x % 65536; x /= 65536; }
        long carry = 0;
        for (int i = 0; i <= 3; i++)
        {
            long term = carry;
            for (int j = 0; j <= i; j++) term += hashFactor[j] * b[i - j];
            p[i] = term % 65536;
            carry = term / 65536;
        }
        if (m <= 16) return (int)(p[3] / (1L << (16 - m)));
        return (int)(p[3] * (1L << (m - 16)) + p[2] / (1L << (32 - m)));
    }

    internal void SaveHashCall(string c13, ref int n10, ref int n12, ref int n22)
    {
        string cw = F.Fix(c13, 13);
        if (F.Ch(cw, 1) == ' ' || F.Sub(cw, 1, 5) == "<...>") return;
        if (F.Ch(cw, 1) == '<') cw = F.Fix(F.Sub(cw, 2, 13), 13);
        int i = F.Index(cw, ">");
        if (i > 0) cw = F.Set(cw, i, 13, "");
        if (F.LenTrim(cw) < 3) return;

        n10 = IHashCall(cw, 10);
        if (n10 >= 0 && n10 <= 1023 && cw != _mycall13) _calls10[n10] = cw;
        n12 = IHashCall(cw, 12);
        if (n12 >= 0 && n12 <= 4095 && cw != _mycall13) _calls12[n12] = cw;
        n22 = IHashCall(cw, 22);
        bool exists = false;
        for (int k = 1; k <= MaxHash; k++) if (_ihash22[k] == n22) { exists = true; _calls22[k] = cw; }
        if (exists) return;
        for (int k = MaxHash; k >= 2; k--) { _ihash22[k] = _ihash22[k - 1]; _calls22[k] = _calls22[k - 1]; }
        _ihash22[1] = n22;
        _calls22[1] = cw;
        if (_nzhash < MaxHash) _nzhash++;
    }

    private void SaveHashCall(string c13) { int a = 0, b = 0, c = 0; SaveHashCall(c13, ref a, ref b, ref c); }

    private void AddCallToRecentCalls(string callsign)
    {
        callsign = F.Fix(callsign, 13);
        bool ladd = true;
        for (int i = 1; i <= MaxRecent - 1; i++) if (_recentCalls[i] == callsign) ladd = false;
        if (!ladd) return;
        for (int i = MaxRecent; i >= 2; i--) _recentCalls[i] = _recentCalls[i - 1];
        _recentCalls[1] = callsign;
    }

    // =====================================================================  pack

    /// <summary>
    /// pack77: codifica <paramref name="msg"/> in 77 bit ('0'/'1'). i3/n3 in ingresso sono
    /// suggerimenti (usare -1), in uscita il tipo di messaggio.
    /// </summary>
    public string Pack77(string msg0, ref int i3, ref int n3)
    {
        var c77 = new StringBuilder(new string(' ', 77));
        LastPackUndefined = false;
        string msg = F.Fix(msg0, 37);
        if (F.Sub(msg, 1, 3) == "$DX")
        {
            int i1 = F.Index(msg, " ");
            msg = F.Fix(F.Trim(_dxbase) + " " + F.Sub(msg, i1 + 1, 37), 37);
        }
        int i3Hint = i3, n3Hint = n3;
        i3 = -1; n3 = -1;
        string[] w = NewWords();
        int nwords = 0;
        bool gotoTelemetry = i3Hint == 0 && n3Hint == 5;

        if (!gotoTelemetry)
        {
            nwords = Split77(ref msg, w);
            bool cq = F.Sub(msg, 1, 3) == "CQ " || F.Sub(msg, 1, 3) == "DE " || F.Sub(msg, 1, 4) == "QRZ ";
            if (!cq)
            {
                Pack77_01(nwords, w, ref i3, ref n3, c77);
                if (i3 >= 0 || n3 >= 1) return c77.ToString();
                Pack77_03(nwords, w, ref i3, ref n3, c77);
                if (i3 >= 0) return c77.ToString();
                if (nwords < 2) gotoTelemetry = true;
            }
        }
        bool hintPath = i3Hint == 0 && n3Hint == 5;

        if (gotoTelemetry)
        {
            // 0.5 telemetria
            int i0 = F.Index(msg, " ");
            string c18 = F.AdjustR(F.Fix(F.Sub(msg, 1, i0 - 1), 18));
            int[] ntel = [-99, -99, -99];
            bool err = false;
            for (int f = 0; f < 3 && !err; f++)
            {
                var field = c18.Substring(f * 6, 6).Replace(" ", "");
                if (field.Length == 0) ntel[f] = 0;
                else if (!int.TryParse(field, System.Globalization.NumberStyles.HexNumber, null, out ntel[f])) { ntel[f] = -99; err = true; }
            }
            if (!err && ntel[0] >= 1 << 23) return FreeText(msg, ref i3, ref n3, c77);
            if (ntel[0] >= 0 && ntel[1] >= 0 && ntel[2] >= 0)
            {
                i3 = 0; n3 = 5;
                Write(c77, 1, F.Bits(ntel[0], 23) + F.Bits(ntel[1], 24) + F.Bits(ntel[2], 24) + F.Bits(n3, 3) + F.Bits(i3, 3));
                return c77.ToString();
            }
            // In Fortran, dal percorso con suggerimento 0.5, w e nwords restano non
            // inizializzati: qui si normalizza il messaggio per proseguire in modo definito.
            if (hintPath) nwords = Split77(ref msg, w);
        }

        // 100
        Pack77_06(nwords, w, ref i3, ref n3, c77, i3Hint, n3Hint);
        if (i3 >= 0) return c77.ToString();
        Pack77_1(nwords, w, ref i3, ref n3, c77);
        if (i3 >= 0) return c77.ToString();
        Pack77_3(nwords, w, ref i3, ref n3, c77);
        if (i3 >= 0) return c77.ToString();
        Pack77_4(nwords, w, ref i3, ref n3, c77);
        if (i3 >= 0) return c77.ToString();
        Pack77_5(nwords, w, ref i3, ref n3, c77);
        if (i3 >= 0) return c77.ToString();
        return FreeText(msg, ref i3, ref n3, c77);
    }

    private static string FreeText(string msg, ref int i3, ref int n3, StringBuilder c77)
    {
        i3 = 0; n3 = 0;
        Write(c77, 1, PackText77(F.Sub(msg, 1, 13)));
        Write(c77, 72, F.Bits(n3, 3) + F.Bits(i3, 3));
        return c77.ToString();
    }

    private static void Write(StringBuilder c77, int pos, string bits)
    {
        for (int i = 0; i < bits.Length && pos - 1 + i < 77; i++) c77[pos - 1 + i] = bits[i];
    }

    private static string[] NewWords() => Enumerable.Repeat(B13, 20).ToArray();   // w(1..19)

    internal static int Split77(ref string msg, string[] w)
    {
        int iz = F.LenTrim(msg);
        int j = 0, k = 0, n = 0;
        char c0 = ' ';
        var m = msg.ToCharArray();
        for (int i = 1; i <= 19; i++) w[i] = B13;
        for (int i = 1; i <= iz; i++)
        {
            if (m[i - 1] == '\0') m[i - 1] = ' ';
            char c = m[i - 1];
            if (c == ' ' && c0 == ' ') continue;
            if (c != ' ' && c0 == ' ') { k++; n = 0; }
            j++; n++;
            if (c >= 'a' && c <= 'z') c = (char)(c - 32);
            m[j - 1] = c;
            if (n <= 13 && k <= 19) w[k] = F.Set(w[k], n, n, c.ToString());
            c0 = c;
        }
        iz = j;
        int nwords = k;
        if (nwords <= 0) { msg = new string(m); return nwords; }
        for (int i = iz + 1; i <= 37; i++) m[i - 1] = ' ';
        msg = new string(m);
        if (nwords < 3) return nwords;
        ChkCall(w[3], out _, out bool ok1);
        if (ok1 && F.Sub(w[1], 1, 3) == "CQ ")
        {
            w[1] = F.Fix("CQ_" + F.Sub(w[2], 1, 10), 13);
            for (int i = 2; i <= 12; i++) w[i] = w[i + 1];
            nwords--;
        }
        return nwords;
    }

    /// <summary>chkcall: w puo' essere un nominativo standard o composto? Restituisce il base call.</summary>
    internal static void ChkCall(string w, out string bc, out bool cok)
    {
        w = F.Fix(w, 13);
        string b = F.Sub(w, 1, 6);
        int n1 = F.LenTrim(w);
        cok = !Bad(ref b);
        bc = b;

        bool Bad(ref string bc)
        {
            if (n1 > 11) return true;
            if (F.Index(w, ".") >= 1 || F.Index(w, "+") >= 1 || F.Index(w, "-") >= 1 || F.Index(w, "?") >= 1) return true;
            if (n1 > 6 && F.Index(w, "/") <= 0) return true;
            int i0 = F.Index(w, "/");
            if (Math.Max(i0 - 1, n1 - i0) > 6) return true;
            if (i0 >= 2 && i0 <= n1 - 1)
            {
                if (i0 - 1 <= n1 - i0) bc = F.Fix(F.Sub(w, i0 + 1, n1) + "   ", 6);
                if (i0 - 1 > n1 - i0) bc = F.Fix(F.Sub(w, 1, i0 - 1) + "   ", 6);
            }
            int nbc = F.LenTrim(bc);
            if (nbc > 6) return true;
            if (!IsLetter(F.Ch(bc, 1)) && !IsLetter(F.Ch(bc, 2))) return true;
            if (F.Ch(bc, 1) == 'Q' && F.Sub(bc, 1, 5) != "QU1RK") return true;
            int i1 = 0;
            if (IsDigit(F.Ch(bc, 2))) i1 = 2;
            if (IsDigit(F.Ch(bc, 3))) i1 = 3;
            if (i1 == 0) return true;
            if (i1 == nbc) return true;
            int n = 0;
            for (int i = i1 + 1; i <= nbc; i++)
            {
                char c = F.Ch(bc, i);
                if (c < 'A' || c > 'Z') return true;
                n++;
            }
            return !(n >= 1 && n <= 3);
        }
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';
    private static bool IsLetter(char c) => c >= 'A' && c <= 'Z';

    private static bool IsGrid4(string g)
    {
        g = F.Fix(g, 4);
        return F.LenTrim(g) == 4 && g[0] >= 'A' && g[0] <= 'R' && g[1] >= 'A' && g[1] <= 'R' && IsDigit(g[2]) && IsDigit(g[3]);
    }

    /// <summary>pack28: token speciale, hash a 22 bit o nominativo standard.</summary>
    private int Pack28(string c13)
    {
        c13 = F.Fix(c13, 13);
        long n28 = -1;
        string callsign = "      ";
        if (F.Sub(c13, 1, 4) == "3DA0") callsign = F.Fix("3D0" + F.Sub(c13, 5, 7), 6);
        if (F.Sub(c13, 1, 2) == "3X" && F.Ch(c13, 3) >= 'A' && F.Ch(c13, 3) <= 'Z') callsign = F.Fix("Q" + F.Sub(c13, 3, 6), 6);

        if (F.Sub(c13, 1, 3) == "DE ") n28 = 0;
        else if (F.Sub(c13, 1, 4) == "QRZ ") n28 = 1;
        else if (F.Sub(c13, 1, 3) == "CQ ") n28 = 2;
        else
        {
            if (F.Sub(c13, 1, 3) == "CQ_")
            {
                int n = F.LenTrim(c13);
                if (n >= 4 && n <= 7)
                {
                    int nlet = 0, nnum = 0;
                    for (int i = 4; i <= n; i++)
                    {
                        char c = F.Ch(c13, i);
                        if (c >= 'A' && c <= 'Z') nlet++;
                        if (c >= '0' && c <= '9') nnum++;
                    }
                    if (nnum == 3 && nlet == 0 && F.ListReadInt(F.Sub(c13, 4, 3 + nnum), out int nqsy))
                        return Mask(3 + nqsy);
                    if (nlet >= 1 && nlet <= 4 && nnum == 0)
                    {
                        string c4 = F.AdjustR(F.Fix(F.Sub(c13, 4, n), 4));
                        int mm = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            int j = 0;
                            char c = c4[i];
                            if (c >= 'A' && c <= 'Z') j = c - 'A' + 1;
                            mm = 27 * mm + j;
                        }
                        return Mask(3 + 1000 + mm);
                    }
                }
            }

            if (F.Ch(c13, 1) == '<')
            {
                SaveHashCall(c13);
                int i2 = F.Index(c13, ">");
                string inner = F.Fix(F.Sub(c13, 2, i2 - 1), 13);
                return Mask(NTokens + IHashCall(inner, 22));
            }

            int nn = F.LenTrim(c13);
            int ia;
            for (ia = nn; ia >= 2; ia--) if (IsDigit(F.Ch(c13, ia))) break;
            int iarea = ia;
            int npdig = 0, nplet = 0, nslet = 0;
            for (int i = 1; i <= iarea - 1; i++)
            {
                if (IsDigit(F.Ch(c13, i))) npdig++;
                if (IsLetter(F.Ch(c13, i))) nplet++;
            }
            for (int i = iarea + 1; i <= nn; i++) if (IsLetter(F.Ch(c13, i))) nslet++;
            if (iarea < 2 || iarea > 3 || nplet == 0 || npdig >= iarea - 1 || nslet > 3)
            {
                SaveHashCall(c13);
                return Mask(NTokens + IHashCall(c13, 22));
            }

            SaveHashCall(c13);
            if (iarea == 2) callsign = F.Fix(" " + F.Sub(c13, 1, 5), 6);
            if (iarea == 3) callsign = F.Sub(c13, 1, 6);
            int i1 = F.Index(A1, callsign[0].ToString()) - 1;
            int j2 = F.Index(A2, callsign[1].ToString()) - 1;
            int j3 = F.Index(A3, callsign[2].ToString()) - 1;
            int j4 = F.Index(A4, callsign[3].ToString()) - 1;
            int j5 = F.Index(A4, callsign[4].ToString()) - 1;
            int j6 = F.Index(A4, callsign[5].ToString()) - 1;
            n28 = 36L * 10 * 27 * 27 * 27 * i1 + 10L * 27 * 27 * 27 * j2 + 27 * 27 * 27 * j3 + 27 * 27 * j4 + 27 * j5 + j6;
            n28 = (int)n28 + NTokens + Max22;   // aritmetica intera a 32 bit come in Fortran
        }
        return Mask(n28);

        static int Mask(long v) => (int)((int)v & ((1 << 28) - 1));
    }

    private void Pack77_01(int nwords, string[] w, ref int i3, ref int n3, StringBuilder c77)
    {
        if (nwords != 5) return;
        if (F.Trim(w[2]) != "RR73;") return;
        if (F.Ch(w[4], 1) != '<') return;
        if (F.Index(w[4], ">") < 1) return;
        if (!F.ListReadInt(w[5], out int n)) n = -99;
        if (n == -99) return;
        int n5 = (n + 30) / 2;
        if (n5 < 0) n5 = 0;
        if (n5 > 31) n5 = 31;
        ChkCall(w[1], out _, out bool ok1);
        if (!ok1) return;
        ChkCall(w[3], out _, out bool ok2);
        if (!ok2) return;
        i3 = 0; n3 = 1;
        int n28a = Pack28(w[1]);
        int n28b = Pack28(w[3]);
        SaveHashCall(w[4]);
        int i2 = F.Index(w[4], ">");
        int n10 = IHashCall(F.Fix(F.Sub(w[4], 2, i2 - 1), 13), 10);
        Write(c77, 1, F.Bits(n28a, 28) + F.Bits(n28b, 28) + F.Bits(n10, 10) + F.Bits(n5, 5) + F.Bits(n3, 3) + F.Bits(i3, 3));
    }

    private static readonly string[] Csec =
    [
        "AB ","AK ","AL ","AR ","AZ ","BC ","CO ","CT ","DE ","EB ",
        "EMA","ENY","EPA","EWA","GA ","GH ","IA ","ID ","IL ","IN ",
        "KS ","KY ","LA ","LAX","NS ","MB ","MDC","ME ","MI ","MN ",
        "MO ","MS ","MT ","NC ","ND ","NE ","NFL","NH ","NL ","NLI",
        "NM ","NNJ","NNY","TER","NTX","NV ","OH ","OK ","ONE","ONN",
        "ONS","OR ","ORG","PAC","PR ","QC ","RI ","SB ","SC ","SCV",
        "SD ","SDG","SF ","SFL","SJV","SK ","SNJ","STX","SV ","TN ",
        "UT ","VA ","VI ","VT ","WCF","WI ","WMA","WNY","WPA","WTX",
        "WV ","WWA","WY ","DX ","PE ","NB ",
    ];

    private static readonly string[] Cmult = BuildCmult();
    private static string[] BuildCmult()
    {
        var l = new List<string>
        {
            "AL ","AK ","AZ ","AR ","CA ","CO ","CT ","DE ","FL ","GA ",
            "HI ","ID ","IL ","IN ","IA ","KS ","KY ","LA ","ME ","MD ",
            "MA ","MI ","MN ","MS ","MO ","MT ","NE ","NV ","NH ","NJ ",
            "NM ","NY ","NC ","ND ","OH ","OK ","OR ","PA ","RI ","SC ",
            "SD ","TN ","TX ","UT ","VT ","VA ","WA ","WV ","WI ","WY ",
            "NB ","NS ","QC ","ON ","MB ","SK ","AB ","BC ","NWT","NF ",
            "LB ","NU ","YT ","PEI","DC ","DR ","FR ","GD ","GR ","OV ",
            "ZH ","ZL ",
        };
        for (int i = 1; i <= 99; i++) l.Add($"X{i:00}");
        return l.ToArray();   // 171 elementi
    }

    private void Pack77_03(int nwords, string[] w, ref int i3, ref int n3, StringBuilder c77)
    {
        if (nwords < 4 || nwords > 5) return;
        ChkCall(w[1], out _, out bool ok1);
        ChkCall(w[2], out _, out bool ok2);
        if (!ok1 || !ok2) return;
        int isec = -1;
        for (int i = 1; i <= Csec.Length; i++) if (Csec[i - 1] == F.Sub(w[nwords], 1, 3)) { isec = i; break; }
        if (isec == -1) return;
        if (nwords == 5 && F.Trim(w[3]) != "R") return;
        int j = F.LenTrim(w[nwords - 1]) - 1;
        if (!F.ListReadInt(F.Sub(w[nwords - 1], 1, j), out int ntx)) ntx = -1;
        if (ntx < 1 || ntx > 32) return;
        int nclass = F.Ch(w[nwords - 1], j + 1) - 'A';
        int m = F.LenTrim(w[nwords]);
        if (m < 2 || m > 3) return;
        i3 = 0; n3 = 3;
        int intx = ntx - 1;
        if (intx >= 16) { n3 = 4; intx = ntx - 17; }
        int n28a = Pack28(w[1]);
        int n28b = Pack28(w[2]);
        int ir = F.Sub(w[3], 1, 2) == "R " ? 1 : 0;
        Write(c77, 1, F.Bits(n28a, 28) + F.Bits(n28b, 28) + F.Bits(ir, 1) + F.Bits(intx, 4) + F.Bits(nclass, 3) + F.Bits(isec, 7) + F.Bits(n3, 3) + F.Bits(i3, 3));
    }

    private void Pack77_06(int nwords, string[] w, ref int i3, ref int n3, StringBuilder c77, int i3Hint, int n3Hint)
    {
        const int nzzz = 46656;
        int m1 = F.LenTrim(w[1]), m2 = F.LenTrim(w[2]), m3 = F.LenTrim(w[3]);
        if (nwords == 3 && m1 >= 3 && m1 <= 6 && m2 == 4 && m3 <= 2)
        {
            // WSPR tipo 1
            if (!IsGrid4(F.Sub(w[2], 1, 4))) return;
            if (!IsDigit(F.Ch(w[3], 1))) return;
            if (m3 == 2 && !IsDigit(F.Ch(w[3], 2))) return;
            i3 = 0; n3 = 6;
            int n28 = Pack28(w[1]);
            string g = F.Sub(w[2], 1, 4);
            int igrid4 = (g[0] - 'A') * 18 * 10 * 10 + (g[1] - 'A') * 10 * 10 + (g[2] - '0') * 10 + (g[3] - '0');
            F.ListReadInt(w[3], out int idbm);
            if (idbm < 0) idbm = 0;
            if (idbm > 60) idbm = 60;
            idbm = (int)MathF.Round(0.3f * idbm, MidpointRounding.AwayFromZero);
            Write(c77, 1, F.Bits(n28, 28) + F.Bits(igrid4, 15) + F.Bits(idbm, 5) + "0" + "0" + F.Bits(0, 21) + F.Bits(n3, 3) + F.Bits(i3, 3));
            return;
        }
        if (nwords == 2 && m1 >= 5 && m1 <= 10 && m2 <= 2)
        {
            // WSPR tipo 2
            int i1 = F.Index(w[1], "/");
            if (i1 < 2 || i1 == m1) return;
            if (!IsDigit(F.Ch(w[2], 1))) return;
            if (i1 == m1 - 3 && !IsDigit(F.Ch(w[1], m1))) return;
            if (m2 == 2 && !IsDigit(F.Ch(w[2], 2))) return;
            ChkCall(w[1], out string bcall, out bool ok);
            if (!ok) return;
            int npfx = 0;
            int Ix(int pos) => F.Index(A2, F.Ch(w[1], pos).ToString()) - 1;
            if (i1 <= 4)
            {
                npfx = Ix(1);
                if (i1 >= 3) npfx = 36 * npfx + Ix(2);
                if (i1 == 4) npfx = 36 * npfx + Ix(3);
            }
            else
            {
                if (m1 - i1 == 1) npfx = Ix(i1 + 1);
                if (m1 - i1 == 2) npfx = 36 * Ix(i1 + 1) + Ix(i1 + 2);
                if (m1 - i1 == 3)
                {
                    if (!IsDigit(F.Ch(w[1], i1 + 3))) return;
                    npfx = 36 * 10 * Ix(i1 + 1) + 10 * Ix(i1 + 2) + Ix(i1 + 3);
                }
                npfx += nzzz;
            }
            i3 = 0; n3 = 6;
            int n28 = Pack28(bcall + "       ");
            F.ListReadInt(w[2], out int idbm);
            if (idbm < 0) idbm = 0;
            if (idbm > 60) idbm = 60;
            idbm = (int)MathF.Round(0.3f * idbm, MidpointRounding.AwayFromZero);
            Write(c77, 1, F.Bits(n28, 28) + F.Bits(npfx, 16) + F.Bits(idbm, 5) + "1" + F.Bits(0, 21) + F.Bits(n3, 3) + F.Bits(i3, 3));
            return;
        }
        if (i3Hint == 0 && n3Hint == 6 && nwords == 2 && m1 >= 5 && m1 <= 12 && m2 <= 6)
        {
            // WSPR tipo 3
            if (F.Index(w[1], "<") < 1 || F.Index(w[1], ">") < 1) return;
            string grid6 = F.Sub(w[2], 1, 6);
            int lt = F.LenTrim(grid6);
            bool isGrid6 = (lt == 6 || lt == 4) && grid6[0] >= 'A' && grid6[0] <= 'R' && grid6[1] >= 'A' && grid6[1] <= 'R'
                && IsDigit(grid6[2]) && IsDigit(grid6[3])
                && (lt == 4 || (grid6[4] >= 'A' && grid6[4] <= 'X' && grid6[5] >= 'A' && grid6[5] <= 'X'));
            if (!isGrid6) return;
            i3 = 0; n3 = 6;
            int n28 = Pack28(w[1]);
            int n22 = n28 - 2063592;
            int k1 = (grid6[0] - 'A') * 18 * 10 * 10 * 25 * 25, k2 = (grid6[1] - 'A') * 10 * 10 * 25 * 25;
            int k3 = (grid6[2] - '0') * 10 * 25 * 25, k4 = (grid6[3] - '0') * 25 * 25;
            int igrid6 = F.Sub(grid6, 5, 6) == "  " ? k1 + k2 + k3 + k4 + 24 * 25 + 24
                : k1 + k2 + k3 + k4 + (grid6[4] - 'A') * 25 + (grid6[5] - 'A');
            Write(c77, 1, F.Bits(n22, 22) + F.Bits(igrid6, 25) + F.Bits(2, 3) + F.Bits(0, 21) + F.Bits(n3, 3) + F.Bits(i3, 3));
        }
    }

    private void Pack77_1(int nwords, string[] w, ref int i3, ref int n3, StringBuilder c77)
    {
        if (nwords < 2 || nwords > 4) return;
        ChkCall(w[1], out string bcall1, out bool ok1);
        ChkCall(w[2], out string bcall2, out bool ok2);
        if (F.Sub(w[1], 1, 3) == "DE " || F.Sub(w[1], 1, 3) == "CQ_" || F.Sub(w[1], 1, 3) == "CQ " || F.Sub(w[1], 1, 4) == "QRZ ") ok1 = true;
        if (F.Ch(w[1], 1) == '<' && F.Index(w[1], ">") >= 5) ok1 = true;
        if (F.Ch(w[2], 1) == '<' && F.Index(w[2], ">") >= 5) ok2 = true;
        if (!ok1 || !ok2) return;
        if (F.Ch(w[1], 1) == '<' && F.Index(w[2], "/") > 0) return;
        if (F.Ch(w[2], 1) == '<' && F.Index(w[1], "/") > 0) return;
        if (nwords == 2 && (!ok2 || F.Index(w[2], "/") >= 2)) return;

        int ir = 0, irpt = 0;
        if (nwords != 2)
        {
            string last = w[nwords];
            char c1 = F.Ch(last, 1);
            string c2 = F.Sub(last, 1, 2);
            string tl = F.Trim(last);
            if (!IsGrid4(F.Sub(last, 1, 4)) && c1 != '+' && c1 != '-' && c2 != "R+" && c2 != "R-" && tl != "RRR" && tl != "RR73" && tl != "73") return;
            if (c1 == '+' || c1 == '-')
            {
                ir = 0;
                if (!F.ListReadInt(last, out irpt)) return;
                if (irpt >= -50 && irpt <= -31) irpt += 101;
                irpt += 35;
            }
            else if (c2 == "R+" || c2 == "R-")
            {
                ir = 1;
                if (!F.ListReadInt(F.Sub(last, 2, 13), out irpt)) return;
                if (irpt >= -50 && irpt <= -31) irpt += 101;
                irpt += 35;
            }
            else if (tl == "RRR") { ir = 0; irpt = 2; }
            else if (tl == "RR73") { ir = 0; irpt = 3; }
            else if (tl == "73") { ir = 0; irpt = 4; }
        }

        // 10
        int i1psuffix = F.Index(w[1] + " ", "/P ");
        int i2psuffix = F.Index(w[2] + " ", "/P ");
        int i3loc = i3;
        if (nwords == 2 || nwords == 3 || (nwords == 4 && F.Sub(w[3], 1, 2) == "R "))
        {
            n3 = 0;
            i3loc = 1;
            if (i1psuffix >= 4 || i2psuffix >= 4) i3loc = 2;
        }
        string c13 = F.Fix(bcall1, 13);
        if (F.Sub(c13, 1, 3) == "CQ_" || F.Ch(w[1], 1) == '<') c13 = w[1];
        int n28a = Pack28(c13);
        c13 = F.Fix(bcall2, 13);
        if (F.Ch(w[2], 1) == '<') c13 = w[2];
        int n28b = Pack28(c13);
        int ipa = 0, ipb = 0;
        if (i1psuffix >= 4 || F.Index(w[1] + " ", "/R ") >= 4) ipa = 1;
        if (i2psuffix >= 4 || F.Index(w[2] + " ", "/R ") >= 4) ipb = 1;

        string grid4 = F.Sub(w[nwords], 1, 4);
        int igrid4;
        if (IsGrid4(grid4))
        {
            ir = F.Eq(w[3], "R ") ? 1 : 0;
            igrid4 = (grid4[0] - 'A') * 18 * 10 * 10 + (grid4[1] - 'A') * 10 * 10 + (grid4[2] - '0') * 10 + (grid4[3] - '0');
        }
        else igrid4 = MaxGrid4 + irpt;
        if (nwords == 2) { ir = 0; irpt = 1; igrid4 = MaxGrid4 + irpt; }
        i3 = i3loc;
        Write(c77, 1, F.Bits(n28a, 28) + F.Bits(ipa, 1) + F.Bits(n28b, 28) + F.Bits(ipb, 1) + F.Bits(ir, 1) + F.Bits(igrid4, 15) + F.Bits(i3, 3));
    }

    private void Pack77_3(int nwords, string[] w, ref int i3, ref int n3, StringBuilder c77)
    {
        if (F.Ch(w[1], 1) == '<' && F.Ch(w[2], 1) == '<') return;
        if (nwords < 4 || nwords > 6) return;
        int i1 = F.Trim(w[1]) == "TU;" ? 2 : 1;
        ChkCall(w[i1], out _, out bool ok1);
        ChkCall(w[i1 + 1], out _, out bool ok2);
        if (!ok1 || !ok2) return;
        string crpt = F.Sub(w[nwords - 1], 1, 3);
        if (F.Index(crpt, "-") >= 1 || F.Index(crpt, "+") >= 1) return;
        int nserial = 0;   // in Fortran non inizializzata se crpt non e' 5x9
        bool nserialSet = false;
        if (crpt[0] == '5' && crpt[1] >= '2' && crpt[1] <= '9' && crpt[2] == '9')
        {
            nserial = 0;
            nserialSet = true;
            if (F.ListReadInt(w[nwords], out int ns)) nserial = ns;
        }
        string mult = "   ";
        int imult = -1;
        for (int i = 1; i <= Cmult.Length; i++)
            if (F.Eq(Cmult[i - 1], w[nwords])) { imult = i; mult = Cmult[i - 1]; break; }
        if (!nserialSet && imult <= 0) LastPackUndefined = true;
        int nexch = 0;
        if (nserial > 0) nexch = nserial;
        if (imult > 0) nexch = 8000 + imult;
        if (mult != "   " || nserial > 0)
        {
            i3 = 3; n3 = 0;
            int itu = F.Trim(w[1]) == "TU;" ? 1 : 0;
            int n28a = Pack28(w[1 + itu]);
            int n28b = Pack28(w[2 + itu]);
            int ir = F.Sub(w[3 + itu], 1, 2) == "R " ? 1 : 0;
            if (!F.ListReadInt(w[3 + itu + ir], out int irpt)) return;
            irpt = (irpt - 509) / 10 - 2;
            if (irpt < 0) irpt = 0;
            if (irpt > 7) irpt = 7;
            Write(c77, 1, F.Bits(itu, 1) + F.Bits(n28a, 28) + F.Bits(n28b, 28) + F.Bits(ir, 1) + F.Bits(irpt, 3) + F.Bits(nexch, 13) + F.Bits(i3, 3));
        }
    }

    private void Pack77_4(int nwords, string[] w, ref int i3, ref int n3, StringBuilder c77)
    {
        int iflip = 0;
        i3 = -1;
        if (nwords != 2 && nwords != 3) return;
        string call1 = w[1];
        if (F.Ch(call1, 1) == '<') call1 = F.Fix(F.Sub(w[1], 2, F.LenTrim(w[1]) - 1), 13);
        string call2 = w[2];
        if (F.Ch(call2, 1) == '<') call2 = F.Fix(F.Sub(w[2], 2, F.LenTrim(w[2]) - 1), 13);
        ChkCall(call1, out string bcall1, out bool ok1);
        ChkCall(call2, out string bcall2, out bool ok2);
        if (F.Eq(call1, bcall1) && F.Eq(call2, bcall2) && ok1 && ok2) return;
        int icq = 0;
        if (F.Trim(w[1]) == "CQ" || (ok1 && ok2))
        {
            if (F.Trim(w[1]) == "CQ" && F.LenTrim(w[2]) <= 4) return;
            i3 = 4; n3 = 0;
            if (F.Trim(w[1]) == "CQ") icq = 1;
        }
        int n10 = 0, n12 = int.MinValue, n22 = 0;
        string c11 = new(' ', 11);
        bool c11Set = true;
        if (icq == 1)
        {
            iflip = 0; n12 = 0;
            c11 = F.AdjustR(F.Sub(call2, 1, 11));
            SaveHashCall(w[2], ref n10, ref n12, ref n22);
        }
        else if (F.Ch(w[1], 1) == '<')
        {
            iflip = 0; i3 = 4;
            SaveHashCall(w[1], ref n10, ref n12, ref n22);
            c11 = F.AdjustR(F.Sub(call2, 1, 11));
        }
        else if (F.Ch(w[2], 1) == '<')
        {
            iflip = 1; i3 = 4;
            SaveHashCall(w[2], ref n10, ref n12, ref n22);
            c11 = F.AdjustR(F.Sub(call1, 1, 11));
        }
        else c11Set = false;
        if (i3 >= 0 && (!c11Set || n12 == int.MinValue)) LastPackUndefined = true;
        if (n12 == int.MinValue) n12 = 0;
        long n58 = 0;
        for (int i = 0; i < 11; i++) n58 = n58 * 38 + F.Index(C38, c11[i].ToString()) - 1;
        int nrpt = 0;
        string t3 = F.Trim(w[3]);
        if (t3 == "RRR") nrpt = 1;
        if (t3 == "RR73") nrpt = 2;
        if (t3 == "73") nrpt = 3;
        if (icq == 1) { iflip = 0; nrpt = 0; }
        var bits = F.Bits(n12, 12) + F.Bits(n58, 58) + F.Bits(iflip, 1) + F.Bits(nrpt, 2) + F.Bits(icq, 1) + F.Bits(i3, 3);
        Write(c77, 1, bits.Replace('*', '0'));
        for (int i = 0; i < 77; i++) if (c77[i] == '*') c77[i] = '0';
    }

    private void Pack77_5(int nwords, string[] w, ref int i3, ref int n3, StringBuilder c77)
    {
        if (nwords < 4 || nwords > 5) return;
        if (F.Ch(w[1], 1) != '<' || F.Ch(w[2], 1) != '<') return;
        if (!F.ListReadInt(w[nwords - 1], out int nx)) nx = -1;
        if (nx < 520001 || nx > 594095) return;
        string g = F.Sub(w[nwords], 1, 6);
        bool isGrid6 = F.LenTrim(g) == 6 && g[0] >= 'A' && g[0] <= 'R' && g[1] >= 'A' && g[1] <= 'R' && IsDigit(g[2]) && IsDigit(g[3])
                       && g[4] >= 'A' && g[4] <= 'X' && g[5] >= 'A' && g[5] <= 'X';
        if (!isGrid6) return;
        i3 = 5; n3 = 0;
        SaveHashCall(w[1]);
        int i2 = F.Index(w[1], ">");
        int n12 = IHashCall(F.Fix(F.Sub(w[1], 2, i2 - 1), 13), 12);
        SaveHashCall(w[2]);
        i2 = F.Index(w[2], ">");
        int n22 = IHashCall(F.Fix(F.Sub(w[2], 2, i2 - 1), 13), 22);
        int ir = F.Sub(w[3], 1, 2) == "R " ? 1 : 0;
        int irpt = nx / 10000 - 52;
        int iserial = nx % 10000;
        if (iserial > 2047) iserial = 2047;
        int igrid6 = (g[0] - 'A') * 18 * 10 * 10 * 24 * 24 + (g[1] - 'A') * 10 * 10 * 24 * 24 + (g[2] - '0') * 10 * 24 * 24
                     + (g[3] - '0') * 24 * 24 + (g[4] - 'A') * 24 + (g[5] - 'A');
        Write(c77, 1, F.Bits(n12, 12) + F.Bits(n22, 22) + F.Bits(ir, 1) + F.Bits(irpt, 3) + F.Bits(iserial, 11) + F.Bits(igrid6, 25) + F.Bits(i3, 3));
    }

    private static string PackText77(string c13)
    {
        string w = F.AdjustR(F.Fix(c13, 13));
        UInt128 qa = 0;
        UInt128 mod72 = UInt128.One << 72;
        for (int i = 0; i < 13; i++)
        {
            int j = F.Index(C42, w[i].ToString()) - 1;
            if (j < 0) j = 0;
            qa = (qa * 42 + (uint)j) % mod72;
        }
        // b7.7 sul primo byte, 8 x b8.8 sugli altri: 71 bit
        var sb = new StringBuilder(71);
        int b0 = (int)(qa >> 64);
        sb.Append(F.Bits(b0, 7));
        for (int k = 7; k >= 0; k--) sb.Append(F.Bits((long)((qa >> (8 * k)) & 0xFF), 8));
        return sb.ToString();
    }

    private static string UnpackText77(string c71)
    {
        UInt128 qa = 0;
        foreach (char ch in c71) qa = (qa << 1) | (uint)(ch - '0');
        var c = new char[13];
        for (int i = 12; i >= 0; i--)
        {
            int ir = (int)(qa % 42);
            c[i] = C42[ir];
            qa /= 42;
        }
        return new string(c);
    }

    // =====================================================================  unpack

    /// <summary>
    /// unpack77: decodifica 77 bit ('0'/'1'). nrx=1 per messaggi ricevuti, 0 per quelli
    /// da trasmettere. Restituisce il messaggio (37 caratteri, spazi finali rimossi).
    /// </summary>
    public string Unpack77(string c77, int nrx, out bool success)
    {
        string msg = Unpack77Raw(c77, nrx, out success);
        return F.Trim(msg);
    }

    private string Unpack77Raw(string c77, int nrx, out bool success)
    {
        if (_mycall13 != _mycall13_0)
        {
            if (F.LenTrim(_mycall13) > 2)
            {
                _mycall13Set = true;
                _mycall13_0 = _mycall13;
                SaveHashCall(_mycall13, ref _hashmy10, ref _hashmy12, ref _hashmy22);
            }
            else _mycall13Set = false;
        }
        if (_dxcall13 != _dxcall13_0 && F.LenTrim(_dxcall13) > 2)
        {
            _dxcall13Set = true;
            _dxcall13_0 = _dxcall13;
            _hashdx10 = IHashCall(_dxcall13, 10);
            _hashdx12 = IHashCall(_dxcall13, 12);
            _hashdx22 = IHashCall(_dxcall13, 22);
        }
        success = true;
        if (c77.Length != 77 || c77.Any(ch => ch != '0' && ch != '1'))
        {
            success = false;
            return F.Fix("failed unpack", 37);
        }

        int n3 = (int)F.ReadBits(c77, 72, 3), i3 = (int)F.ReadBits(c77, 75, 3);
        string msg = new(' ', 37);
        string M(string s) => F.Fix(s, 37);
        string T(string s) => F.Trim(s);

        if (i3 == 0 && n3 == 0)
        {
            msg = M(UnpackText77(c77[..71]));
            msg = F.AdjustL(msg);
            if (msg[0] == ' ') { success = false; return msg; }
        }
        else if (i3 == 0 && n3 == 1)
        {
            int n28a = (int)F.ReadBits(c77, 1, 28), n28b = (int)F.ReadBits(c77, 29, 28);
            int n10 = (int)F.ReadBits(c77, 57, 10), n5 = (int)F.ReadBits(c77, 67, 5);
            int irpt = 2 * n5 - 30;
            string crpt = F.FormatI(irpt, 3, 2);
            if (irpt >= 0) crpt = "+" + crpt[1..];
            string call1 = Unpack28(n28a, out bool ok);
            if (!ok || n28a <= 2) success = false;
            string call2 = Unpack28(n28b, out ok);
            if (!ok || n28b <= 2) success = false;
            string call3 = Hash10(n10);
            if (nrx == 1 && _dxcall13Set && F.LenTrim(_dxcall13) >= 3 && _hashdx10 == n10) call3 = F.Fix("<" + T(_dxcall13) + ">", 13);
            if (nrx == 0 && _mycall13Set && n10 == _hashmy10) call3 = F.Fix("<" + T(_mycall13) + ">", 13);
            msg = M(T(call1) + " RR73; " + T(call2) + " " + T(call3) + " " + crpt);
        }
        else if (i3 == 0 && n3 == 2)
        {
            success = false;
        }
        else if (i3 == 0 && (n3 == 3 || n3 == 4))
        {
            int n28a = (int)F.ReadBits(c77, 1, 28), n28b = (int)F.ReadBits(c77, 29, 28);
            int ir = (int)F.ReadBits(c77, 57, 1), intx = (int)F.ReadBits(c77, 58, 4);
            int nclass = (int)F.ReadBits(c77, 62, 3), isec = (int)F.ReadBits(c77, 65, 7);
            if (isec > Csec.Length || isec < 1) { success = false; isec = 1; }
            string call1 = Unpack28(n28a, out bool ok);
            if (!ok || n28a <= 2) success = false;
            string call2 = Unpack28(n28b, out ok);
            if (!ok || n28b <= 2) success = false;
            int ntx = intx + 1;
            if (n3 == 4) ntx += 16;
            string cntx = F.FormatI(ntx, 2) + (char)('A' + nclass);
            string sec = Csec[isec - 1];
            if (ir == 0 && ntx < 10) msg = M(T(call1) + " " + T(call2) + cntx + " " + sec);
            if (ir == 1 && ntx < 10) msg = M(T(call1) + " " + T(call2) + " R" + cntx + " " + sec);
            if (ir == 0 && ntx >= 10) msg = M(T(call1) + " " + T(call2) + " " + cntx + " " + sec);
            if (ir == 1 && ntx >= 10) msg = M(T(call1) + " " + T(call2) + " R " + cntx + " " + sec);
        }
        else if (i3 == 0 && n3 == 5)
        {
            long t1 = F.ReadBits(c77, 1, 23), t2 = F.ReadBits(c77, 24, 24), t3 = F.ReadBits(c77, 48, 24);
            var m = $"{t1:X6}{t2:X6}{t3:X6}".ToCharArray();
            for (int i = 0; i < 18; i++) { if (m[i] != '0') break; m[i] = ' '; }
            msg = F.AdjustL(M(new string(m)));
        }
        else if (i3 == 0 && n3 == 6)
        {
            int j48 = c77[47] - '0', j49 = c77[48] - '0', j50 = c77[49] - '0';
            int itype;
            if (j50 == 1) itype = 2;
            else if (j49 == 0) itype = 1;
            else if (j48 == 0) itype = 3;
            else { itype = -1; success = false; }

            if (itype == 1)
            {
                int n28 = (int)F.ReadBits(c77, 1, 28);
                int igrid4 = (int)F.ReadBits(c77, 29, 15);
                int idbm = (int)F.ReadBits(c77, 44, 5);
                idbm = (int)MathF.Round(idbm * 10.0f / 3.0f, MidpointRounding.AwayFromZero);
                if (idbm < 0 || idbm > 60) success = false;
                string call1 = Unpack28(n28, out bool ok);
                if (!ok) success = false;
                string grid4 = ToGrid4(igrid4, out bool okg);
                if (!okg) success = false;
                msg = M(T(call1) + " " + grid4 + " " + F.FormatI(idbm, 3).Trim());
                if (success) SaveHashCall(call1);
            }
            else if (itype == 2)
            {
                const int nzzz = 46656;
                int n28 = (int)F.ReadBits(c77, 1, 28);
                int npfx = (int)F.ReadBits(c77, 29, 16);
                int idbm = (int)F.ReadBits(c77, 45, 5);
                idbm = (int)MathF.Round(idbm * 10.0f / 3.0f, MidpointRounding.AwayFromZero);
                if (idbm < 0 || idbm > 60) success = false;
                string call1 = Unpack28(n28, out bool ok);
                if (!ok) success = false;
                string crpt = F.FormatI(idbm, 3).Trim();
                var cpfx = "   ".ToCharArray();
                if (npfx < nzzz)
                {
                    for (int i = 3; i >= 1; i--)
                    {
                        cpfx[i - 1] = A2[npfx % 36];
                        npfx /= 36;
                        if (npfx == 0) break;
                    }
                    string p = new string(cpfx).Trim();
                    msg = M(p + "/" + T(call1) + " " + crpt);
                    SaveHashCall(F.Fix(p + "/" + T(call1), 13));
                }
                else
                {
                    npfx -= nzzz;
                    if (npfx <= 35) cpfx[0] = A2[npfx];
                    else if (npfx > 35 && npfx <= 1295) { cpfx[0] = A2[npfx / 36]; cpfx[1] = A2[npfx % 36]; }
                    else if (npfx > 1295 && npfx <= 12959) { cpfx[0] = A2[npfx / 360]; cpfx[1] = A2[npfx / 10 % 36]; cpfx[2] = A2[npfx % 10]; }
                    else { success = false; return msg; }
                    string p = new string(cpfx).Trim();
                    msg = M(T(call1) + "/" + p + " " + crpt);
                    SaveHashCall(F.Fix(T(call1) + "/" + p, 13));
                }
            }
            else if (itype == 3)
            {
                int n22 = (int)F.ReadBits(c77, 1, 22);
                int igrid6 = (int)F.ReadBits(c77, 23, 25);
                string call1 = Unpack28(n22 + 2063592, out bool ok);
                if (!ok) success = false;
                string grid6 = ToGrid(igrid6, out bool okg);
                if (!okg) success = false;
                msg = M(T(call1) + " " + grid6);
            }
        }
        else if (i3 == 0 && n3 > 6)
        {
            success = false;
        }
        else if (i3 == 1 || i3 == 2)
        {
            int n28a = (int)F.ReadBits(c77, 1, 28), ipa = (int)F.ReadBits(c77, 29, 1);
            int n28b = (int)F.ReadBits(c77, 30, 28), ipb = (int)F.ReadBits(c77, 58, 1);
            int ir = (int)F.ReadBits(c77, 59, 1), igrid4 = (int)F.ReadBits(c77, 60, 15);
            string call1 = Unpack28(n28a, out bool ok);
            if (nrx == 1 && _mycall13Set && _hashmy22 == n28a - 2063592) { call1 = F.Fix("<" + T(_mycall13) + ">", 13); ok = true; }
            if (!ok) success = false;
            string call2 = Unpack28(n28b, out ok);
            if (!ok) success = false;
            if (F.Sub(call1, 1, 3) == "CQ_") call1 = F.Set(call1, 3, 3, " ");
            if (F.Index(call1, "<") <= 0)
            {
                int i = F.Index(call1, " ");
                if (i >= 4 && ipa == 1 && i3 == 1) call1 = F.Set(call1, i, i + 1, "/R");
                if (i >= 4 && ipa == 1 && i3 == 2) call1 = F.Set(call1, i, i + 1, "/P");
                if (i >= 4) AddCallToRecentCalls(call1);
            }
            if (F.Index(call2, "<") <= 0)
            {
                int i = F.Index(call2, " ");
                if (i >= 4 && ipb == 1 && i3 == 1) call2 = F.Set(call2, i, i + 1, "/R");
                if (i >= 4 && ipb == 1 && i3 == 2) call2 = F.Set(call2, i, i + 1, "/P");
                if (i >= 4)
                {
                    AddCallToRecentCalls(call2);
                    SaveHashCall(call2);
                }
            }
            if (igrid4 <= MaxGrid4)
            {
                string grid4 = ToGrid4(igrid4, out bool okg);
                if (!okg) success = false;
                if (ir == 0) msg = M(T(call1) + " " + T(call2) + " " + grid4);
                if (ir == 1) msg = M(T(call1) + " " + T(call2) + " R " + grid4);
                if (F.Sub(msg, 1, 3) == "CQ " && ir == 1) success = false;
            }
            else
            {
                int irpt = igrid4 - MaxGrid4;
                if (irpt == 1) msg = M(T(call1) + " " + T(call2));
                if (irpt == 2) msg = M(T(call1) + " " + T(call2) + " RRR");
                if (irpt == 3) msg = M(T(call1) + " " + T(call2) + " RR73");
                if (irpt == 4) msg = M(T(call1) + " " + T(call2) + " 73");
                if (irpt >= 5)
                {
                    int isnr = irpt - 35;
                    if (isnr > 50) isnr -= 101;
                    string crpt = F.FormatI(isnr, 3, 2);
                    if (crpt[0] == ' ') crpt = "+" + crpt[1..];
                    if (ir == 0) msg = M(T(call1) + " " + T(call2) + " " + crpt);
                    if (ir == 1) msg = M(T(call1) + " " + T(call2) + " R" + crpt);
                }
                if (F.Sub(msg, 1, 3) == "CQ " && irpt >= 2) success = false;
            }
        }
        else if (i3 == 3)
        {
            int itu = (int)F.ReadBits(c77, 1, 1);
            int n28a = (int)F.ReadBits(c77, 2, 28), n28b = (int)F.ReadBits(c77, 30, 28);
            int ir = (int)F.ReadBits(c77, 58, 1), irpt = (int)F.ReadBits(c77, 59, 3), nexch = (int)F.ReadBits(c77, 62, 13);
            string crpt = "5" + F.FormatI(irpt + 2, 1) + "9";
            string call1 = Unpack28(n28a, out bool ok);
            if (!ok) success = false;
            string call2 = Unpack28(n28b, out ok);
            if (!ok) success = false;
            int imult = 0, nserial = 0;
            if (nexch > 8000) imult = nexch - 8000;
            if (nexch < 8000) nserial = nexch;
            string tu = itu == 1 ? "TU; " : "";
            if (imult >= 1 && imult <= Cmult.Length)
            {
                string mult = Cmult[imult - 1];
                msg = M(tu + T(call1) + " " + T(call2) + (ir == 1 ? " R " : " ") + crpt + " " + mult);
            }
            else if (nserial >= 1 && nserial <= 7999)
            {
                msg = M(tu + T(call1) + " " + T(call2) + (ir == 1 ? " R " : " ") + crpt + " " + nserial.ToString("0000"));
            }
        }
        else if (i3 == 4)
        {
            int n12 = (int)F.ReadBits(c77, 1, 12);
            long n58 = F.ReadBits(c77, 13, 58);
            int iflip = (int)F.ReadBits(c77, 71, 1), nrpt = (int)F.ReadBits(c77, 72, 2), icq = (int)F.ReadBits(c77, 74, 1);
            var c11 = new char[11];
            for (int i = 10; i >= 0; i--) { c11[i] = C38[(int)(n58 % 38)]; n58 /= 38; }
            string call3 = Hash12(n12);
            string call1, call2;
            if (iflip == 0)
            {
                call1 = call3;
                call2 = F.Fix(F.AdjustL(new string(c11)) + "  ", 13);
                AddCallToRecentCalls(call2);
                SaveHashCall(call2);
                if (nrx == 1 && _dxcall13Set && _mycall13Set && call2 == _dxcall13 && n12 == _hashmy12) call1 = F.Fix("<" + T(_mycall13) + ">", 13);
                if (nrx == 1 && _mycall13Set && F.Index(call1, "<...>") > 0 && n12 == _hashmy12) call1 = F.Fix("<" + T(_mycall13) + ">", 13);
            }
            else
            {
                call1 = F.Fix(F.AdjustL(new string(c11)), 13);
                call2 = call3;
                AddCallToRecentCalls(call1);
                if (nrx == 0 && _mycall13Set && n12 == _hashmy12) call2 = F.Fix("<" + T(_mycall13) + ">", 13);
            }
            if (icq == 0)
            {
                if (nrpt == 0) msg = M(T(call1) + " " + T(call2));
                if (nrpt == 1) msg = M(T(call1) + " " + T(call2) + " RRR");
                if (nrpt == 2) msg = M(T(call1) + " " + T(call2) + " RR73");
                if (nrpt == 3) msg = M(T(call1) + " " + T(call2) + " 73");
            }
            else msg = M("CQ " + T(call2));
        }
        else if (i3 == 5)
        {
            int n12 = (int)F.ReadBits(c77, 1, 12), n22 = (int)F.ReadBits(c77, 13, 22);
            int ir = (int)F.ReadBits(c77, 35, 1), irpt = (int)F.ReadBits(c77, 36, 3);
            int iserial = (int)F.ReadBits(c77, 39, 11), igrid6 = (int)F.ReadBits(c77, 50, 25);
            if (igrid6 < 0 || igrid6 > 18662399) { success = false; return msg; }
            string call1 = Hash12(n12);
            if (n12 == _hashmy12) call1 = F.Fix("<" + T(_mycall13) + ">", 13);
            string call2 = Hash22(n22);
            int nrs = 52 + irpt;
            string cexch = F.FormatI(nrs, 2) + iserial.ToString("0000");
            string grid6 = ToGrid6(igrid6, out success);
            if (ir == 0) msg = M(T(call1) + " " + T(call2) + " " + cexch + " " + grid6);
            if (ir == 1) msg = M(T(call1) + " " + T(call2) + " R " + cexch + " " + grid6);
        }
        else if (i3 >= 6)
        {
            success = false;
        }
        if (F.Sub(msg, 1, 4) == "CQ <") success = false;
        return msg;
    }

    private string Unpack28(int n28_0, out bool success)
    {
        success = true;
        int n28 = n28_0;
        string c13 = B13;
        bool done = false;
        if (n28 < NTokens)
        {
            if (n28 == 0) c13 = F.Fix("DE", 13);
            if (n28 == 1) c13 = F.Fix("QRZ", 13);
            if (n28 == 2) c13 = F.Fix("CQ", 13);
            if (n28 <= 2) done = true;
            else if (n28 <= 1002) { c13 = F.Fix("CQ_" + F.FormatI(n28 - 3, 3, 3), 13); done = true; }
            else if (n28 <= 532443)
            {
                int n = n28 - 1003;
                int i1 = n / (27 * 27 * 27); n -= 27 * 27 * 27 * i1;
                int i2 = n / (27 * 27); n -= 27 * 27 * i2;
                int i3 = n / 27;
                int i4 = n - 27 * i3;
                string s = F.AdjustL(F.Fix("" + A4[i1] + A4[i2] + A4[i3] + A4[i4], 13));
                c13 = F.Fix("CQ_" + F.Sub(s, 1, 10), 13);
                done = true;
            }
        }
        if (!done)
        {
            n28 -= NTokens;
            if (n28 < Max22)
            {
                c13 = Hash22(n28);
            }
            else
            {
                int n = n28 - Max22;
                int i1 = n / (36 * 10 * 27 * 27 * 27); n -= 36 * 10 * 27 * 27 * 27 * i1;
                int i2 = n / (10 * 27 * 27 * 27); n -= 10 * 27 * 27 * 27 * i2;
                int i3 = n / (27 * 27 * 27); n -= 27 * 27 * 27 * i3;
                int i4 = n / (27 * 27); n -= 27 * 27 * i4;
                int i5 = n / 27;
                int i6 = n - 27 * i5;
                c13 = F.AdjustL(F.Fix("" + A1[i1] + A2[i2] + A3[i3] + A4[i4] + A4[i5] + A4[i6], 13));
                if (!CallOk(F.Trim(c13))) { c13 = F.Fix("QU1RK", 13); success = false; }
            }
        }
        int i0 = F.Index(c13, " ");
        if (i0 != 0 && i0 < F.LenTrim(c13)) { c13 = F.Fix("QU1RK", 13); success = false; }
        return c13;
    }

    private static bool CallOk(string w)
    {
        static bool IsLet(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        int n = F.LenTrim(w);
        if (n < 3) return false;
        if (w[0] == 'Q') return false;
        int i;
        for (i = n; i >= 1; i--) if (IsDigit(w[i - 1])) break;
        int i0 = i;
        if (i0 != 2 && i0 != 3) return false;
        string pfx = F.Fix(F.Sub(w, 1, i0 - 1), 2);
        string sfx = F.Fix(i0 + 1 <= w.Length ? w[i0..] : "", 3);
        int nlp = 0;
        for (int k = 1; k <= F.LenTrim(pfx); k++) if (IsLet(pfx[k - 1])) nlp++;
        if (nlp == 0) return false;
        int nls = 0, ns = F.LenTrim(sfx);
        for (int k = 1; k <= ns; k++) if (IsLet(sfx[k - 1])) nls++;
        return nls >= ns;
    }

    private static string ToGrid4(int n, out bool ok)
    {
        ok = false;
        int j1 = n / (18 * 10 * 10); if (j1 < 0 || j1 > 17) return "    ";
        n -= j1 * 18 * 10 * 10;
        int j2 = n / (10 * 10); if (j2 < 0 || j2 > 17) return "    ";
        n -= j2 * 10 * 10;
        int j3 = n / 10; if (j3 < 0 || j3 > 9) return "    ";
        int j4 = n - j3 * 10; if (j4 < 0 || j4 > 9) return "    ";
        ok = true;
        return $"{(char)('A' + j1)}{(char)('A' + j2)}{(char)('0' + j3)}{(char)('0' + j4)}";
    }

    private static string ToGrid6(int n, out bool ok)
    {
        ok = false;
        const string blank = "      ";
        int j1 = n / (18 * 10 * 10 * 24 * 24); if (j1 < 0 || j1 > 17) return blank;
        n -= j1 * 18 * 10 * 10 * 24 * 24;
        int j2 = n / (10 * 10 * 24 * 24); if (j2 < 0 || j2 > 17) return blank;
        n -= j2 * 10 * 10 * 24 * 24;
        int j3 = n / (10 * 24 * 24); if (j3 < 0 || j3 > 9) return blank;
        n -= j3 * 10 * 24 * 24;
        int j4 = n / (24 * 24); if (j4 < 0 || j4 > 9) return blank;
        n -= j4 * 24 * 24;
        int j5 = n / 24; if (j5 < 0 || j5 > 23) return blank;
        int j6 = n - j5 * 24; if (j6 < 0 || j6 > 23) return blank;
        ok = true;
        return $"{(char)('A' + j1)}{(char)('A' + j2)}{(char)('0' + j3)}{(char)('0' + j4)}{(char)('A' + j5)}{(char)('A' + j6)}";
    }

    private static string ToGrid(int n, out bool ok)
    {
        ok = false;
        const string blank = "      ";   // in Fortran grid6 resterebbe indefinito
        int j1 = n / (18 * 10 * 10 * 25 * 25); if (j1 < 0 || j1 > 17) return blank;
        n -= j1 * 18 * 10 * 10 * 25 * 25;
        int j2 = n / (10 * 10 * 25 * 25); if (j2 < 0 || j2 > 17) return blank;
        n -= j2 * 10 * 10 * 25 * 25;
        int j3 = n / (10 * 25 * 25); if (j3 < 0 || j3 > 9) return blank;
        n -= j3 * 10 * 25 * 25;
        int j4 = n / (25 * 25); if (j4 < 0 || j4 > 9) return blank;
        n -= j4 * 25 * 25;
        int j5 = n / 25; if (j5 < 0 || j5 > 24) return blank;
        int j6 = n - j5 * 25; if (j6 < 0 || j6 > 24) return blank;
        ok = true;
        var g = $"{(char)('A' + j1)}{(char)('A' + j2)}{(char)('0' + j3)}{(char)('0' + j4)}";
        if (j5 != 24 || j6 != 24) g += $"{(char)('A' + j5)}{(char)('A' + j6)}";
        return g.PadRight(6);
    }

    /// <summary>Converte la stringa di 77 bit in un array di bit.</summary>
    public static byte[] ToBits(string c77) => c77.Select(c => (byte)(c == '1' ? 1 : 0)).ToArray();
    /// <summary>Converte bit in stringa '0'/'1'.</summary>
    public static string FromBits(ReadOnlySpan<byte> bits)
    {
        var sb = new StringBuilder(bits.Length);
        foreach (var b in bits) sb.Append(b != 0 ? '1' : '0');
        return sb.ToString();
    }
}
