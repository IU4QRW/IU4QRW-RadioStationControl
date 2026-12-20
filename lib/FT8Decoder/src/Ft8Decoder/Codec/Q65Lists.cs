namespace Ft8Decoder.Codec;

/// <summary>Un corrispondente ricordato in modalita' contest NA VHF (type q3list di types.f90).</summary>
public sealed record Q65Caller(string Call, string Grid, long NSec, int NFreq);

/// <summary>
/// Liste di parole di codice per la decodifica Q65 "a lista" (lib/qra/q65/q65_set_list.f90 e
/// q65_set_list2.f90): i messaggi plausibili con il corrispondente, codificati in anticipo.
/// </summary>
public static class Q65Lists
{
    public const int MaxNcw = 206, MaxCallers = 40;

    /// <summary>stdcall: nominativo standard (prefisso con lettere, cifra d'area, suffisso fino a 3 lettere).</summary>
    public static bool StdCall(string callsign)
    {
        string c = F.Fix(callsign, 12);
        int n = c.TrimEnd(' ').Length;
        int i;
        for (i = n; i >= 2; i--) if (char.IsAsciiDigit(c[i - 1])) break;
        if (n < 2) i = n < 1 ? 0 : 1;
        int iarea = i, npdig = 0, nplet = 0, nslet = 0;
        for (i = 1; i <= iarea - 1; i++)
        {
            if (char.IsAsciiDigit(c[i - 1])) npdig++;
            if (c[i - 1] >= 'A' && c[i - 1] <= 'Z') nplet++;
        }
        for (i = iarea + 1; i <= n; i++) if (c[i - 1] >= 'A' && c[i - 1] <= 'Z') nslet++;
        return !(iarea < 2 || iarea > 3 || nplet == 0 || npdig >= iarea - 1 || nslet > 3);
    }

    /// <summary>q65_set_list: 206 parole (63 simboli ciascuna) per mycall/hiscall. Restituisce ncw (0 se manca hiscall).</summary>
    public static int SetList(MessagePacker77 packer, Q65Codec codec, string myCall, string hisCall, string hisGrid, Span<int> codewords)
    {
        string my = F.Fix(myCall, 12).TrimEnd(), his = F.Fix(hisCall, 12).TrimEnd();
        string grid4 = F.Fix(hisGrid, 6)[..4];
        if (F.Fix(hisCall, 12)[0] == ' ') return 0;
        bool myStd = StdCall(myCall), hisStd = StdCall(hisCall);
        Span<int> itone = stackalloc int[85];
        for (int i = 1; i <= MaxNcw; i++)
        {
            string msg = my + " " + his;
            if (!myStd)
            {
                if (i == 1 || i >= 6) msg = "<" + my + "> " + his;
                if (i >= 2 && i <= 4) msg = my + " <" + his + ">";
            }
            else if (!hisStd)
            {
                if (i <= 4 || i == 6) msg = "<" + my + "> " + his;
                if (i >= 7) msg = my + " <" + his + ">";
            }
            string head = msg.TrimEnd() + " ";
            if (i == 2) msg = head + "RRR";
            if (i == 3) msg = head + "RR73";
            if (i == 4) msg = head + "73";
            if (i == 5) msg = hisStd ? "CQ " + his + " " + grid4 : "CQ " + his;
            if (i == 6 && hisStd) msg = head + grid4;
            if (i >= 7)
            {
                int isnr = -50 + (i - 7) / 2;
                string r = isnr < 0 ? "-" + (-isnr).ToString("00") : "+" + isnr.ToString("00");
                msg = head + ((i & 1) == 1 ? r : "R" + r);
            }
            Q65Tones.GenQ65(packer, codec, msg, itone, out _, out _);
            Q65Tones.ToCodeword(itone, codewords.Slice((i - 1) * 63, 63));
        }
        return MaxNcw;
    }

    /// <summary>q65_set_list2 (contest NA VHF): parola nulla + 5 messaggi per ogni corrispondente ricordato.</summary>
    public static int SetList2(MessagePacker77 packer, Q65Codec codec, string myCall, string hisCall, string hisGrid,
        IReadOnlyList<Q65Caller> callers, Span<int> codewords)
    {
        string my = F.Fix(myCall, 12).TrimEnd();
        string his6 = F.Fix(hisCall, 12)[..6], grid4h = F.Fix(hisGrid, 6)[..4];
        int nhist2 = callers.Count;
        int jmax = nhist2;
        if (StdCall(hisCall) && IsGrid(grid4h))
        {
            jmax = Math.Min(MaxCallers, nhist2 + 1);
            for (int j = 0; j < nhist2; j++)
                if (F.Fix(callers[j].Call, 6) == his6) { jmax = nhist2; break; }
        }
        codewords[..63].Clear();
        Span<int> itone = stackalloc int[85];
        int i = 1;
        for (int j = 1; j <= jmax; j++)
        {
            string c6, g4;
            if (j == nhist2 + 1) { c6 = his6; g4 = grid4h; }
            else { c6 = F.Fix(callers[j - 1].Call, 6); g4 = F.Fix(callers[j - 1].Grid, 4); }
            for (int k = 1; k <= 5; k++)
            {
                i++;
                string b = my + " " + c6.TrimEnd();
                string msg = k switch
                {
                    1 => b + " " + g4,
                    2 => b + " R " + g4,
                    3 => b + " RRR",
                    4 => b + " RR73",
                    _ => b + " 73",
                };
                Q65Tones.GenQ65(packer, codec, msg, itone, out _, out _);
                Q65Tones.ToCodeword(itone, codewords.Slice((i - 1) * 63, 63));
            }
        }
        return i;
    }

    /// <summary>isgrid di q65_set_list2/q65_hist: quattro caratteri di locatore, non "RR73".</summary>
    internal static bool IsGrid(string g4)
    {
        g4 = F.Fix(g4, 4);
        return g4[0] >= 'A' && g4[0] <= 'R' && g4[1] >= 'A' && g4[1] <= 'R' &&
               g4[2] >= '0' && g4[2] <= '9' && g4[3] >= '0' && g4[3] <= '9' && g4 != "RR73";
    }
}
