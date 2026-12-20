using System.Globalization;
using System.Text;

namespace Ft8Decoder.Codec;

/// <summary>
/// Semantica delle stringhe Fortran a lunghezza fissa (indici 1-based, padding con
/// spazi, troncamento in assegnazione), per portare il codice WSJT-X senza deviazioni.
/// </summary>
internal static class F
{
    /// <summary>Assegnazione a character*n: tronca o completa con spazi.</summary>
    public static string Fix(string s, int n) => s.Length >= n ? s[..n] : s.PadRight(n);

    /// <summary>trim(): toglie gli spazi finali.</summary>
    public static string Trim(string s) => s.TrimEnd(' ');

    /// <summary>NINT di un REAL*4 (lroundf): arrotonda allontanandosi da zero.</summary>
    public static int NInt(float x) => (int)MathF.Round(x, MidpointRounding.AwayFromZero);

    /// <summary>NINT di un REAL*8 (lround).</summary>
    public static int NInt(double x) => (int)Math.Round(x, MidpointRounding.AwayFromZero);

    public static int LenTrim(string s) => Trim(s).Length;

    /// <summary>index(): posizione 1-based, 0 se assente.</summary>
    public static int Index(string s, string sub) => s.IndexOf(sub, StringComparison.Ordinal) + 1;

    /// <summary>s(i:j) 1-based inclusivo; oltre la fine completa con spazi.</summary>
    public static string Sub(string s, int i, int j)
    {
        if (j < i) return "";
        var sb = new StringBuilder(j - i + 1);
        for (int k = i; k <= j; k++) sb.Append(k - 1 < s.Length && k >= 1 ? s[k - 1] : ' ');
        return sb.ToString();
    }

    /// <summary>Carattere s(i:i), spazio oltre la fine.</summary>
    public static char Ch(string s, int i) => i >= 1 && i <= s.Length ? s[i - 1] : ' ';

    /// <summary>s(i:j)=v su stringa a lunghezza fissa.</summary>
    public static string Set(string s, int i, int j, string v)
    {
        var a = s.ToCharArray();
        v = Fix(v, j - i + 1);
        for (int k = i; k <= j && k <= a.Length; k++) a[k - 1] = v[k - i];
        return new string(a);
    }

    public static string AdjustL(string s) { int n = s.Length; return s.TrimStart(' ').PadRight(n); }
    public static string AdjustR(string s) { int n = s.Length; return s.TrimEnd(' ').PadLeft(n); }

    /// <summary>Uguaglianza Fortran: la piu' corta viene completata con spazi.</summary>
    public static bool Eq(string a, string b)
    {
        int n = Math.Max(a.Length, b.Length);
        return Fix(a, n) == Fix(b, n);
    }

    /// <summary>Formato Bw.w: binario zero-padded; '*' se il valore non entra.</summary>
    public static string Bits(long v, int w)
    {
        if (v < 0 || (w < 63 && v >= 1L << w)) return new string('*', w);
        var c = new char[w];
        for (int i = w - 1; i >= 0; i--) { c[i] = (char)('0' + (v & 1)); v >>= 1; }
        return new string(c);
    }

    /// <summary>Lettura Bw di un campo di c77 (posizione 1-based).</summary>
    public static long ReadBits(string c, int pos, int w)
    {
        long v = 0;
        for (int i = 0; i < w; i++) v = (v << 1) | (long)(c[pos - 1 + i] - '0');
        return v;
    }

    /// <summary>Formato Iw.m.</summary>
    public static string FormatI(long v, int w, int m = 1)
    {
        string digits = Math.Abs(v).ToString(CultureInfo.InvariantCulture).PadLeft(m, '0');
        string s = (v < 0 ? "-" : "") + digits;
        return s.Length > w ? new string('*', w) : s.PadLeft(w);
    }

    /// <summary>
    /// read(s,*) intero (list-directed): primo valore delimitato da spazio, virgola o '/'.
    /// Restituisce false nei casi in cui gfortran segnala errore (err=).
    /// </summary>
    public static bool ListReadInt(string s, out int value)
    {
        value = 0;
        var t = s.TrimStart(' ');
        int end = 0;
        while (end < t.Length && t[end] != ' ' && t[end] != ',' && t[end] != '/') end++;
        var tok = t[..end];
        if (tok.Length == 0) return false;
        int p = 0;
        if (tok[0] is '+' or '-') p = 1;
        if (p == tok.Length) return false;
        for (int i = p; i < tok.Length; i++) if (tok[i] < '0' || tok[i] > '9') return false;
        return int.TryParse(tok, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }
}
