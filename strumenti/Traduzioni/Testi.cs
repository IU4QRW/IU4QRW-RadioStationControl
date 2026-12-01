using System.Text.RegularExpressions;

namespace Traduzioni;

/// <summary>Quali testi sono visibili alla persona (e quindi da tradurre).</summary>
internal static class Testi
{
    private static readonly HashSet<string> Tecniche = new(StringComparer.Ordinal)
    {
        "MHz", "kHz", "Hz", "COM", "USB", "LSB", "VFO", "CAT", "SPLIT", "RIT", "XIT", "VOX", "COMP", "ALC", "SWR", "CW", "SSB",
        "AM", "FM", "DATA", "RTTY", "DV", "DD", "AGC", "NB", "NR", "PTT", "TX", "RX", "LAN", "IP", "TCP", "UDP", "PC", "dB", "ms",
        "wpm", "WPM", "FIL", "CI", "Icom", "Yaesu", "Ultrabeam", "IU4QRW", "FT", "IC", "CH", "MK", "DTR", "RTS", "CTCSS", "DCS",
        "DTCS", "TONE", "TSQL", "DUP", "MAIN", "SUB", "MEM", "AF", "RF", "PBT", "APF", "AMP", "OFF", "ON", "ATT", "FAST", "MID",
        "SLOW", "SOFT", "SHARP", "AUTO", "DEMO", "STOP", "GS", "SET", "VD", "ID", "Vd", "Id", "PO", "MK2", "RS", "UI", "OK", "ok",
        "NAR", "WIDE", "SEMI", "FULL", "QMB", "XFC", "IPO", "DNF", "ANF", "MN", "QSY", "BK", "dBm", "kB", "MB", "ATU", "AFC",
        "TBW", "SCOPE", "HOLD", "CSV", "Windows", "GitHub", "RemoteQTH", "CrowPanel", "WSJT", "Log4OM", "OmniRig", "Hamlib",
        "BootLoader", "UTC", "RCU", "WebSocket", "VPN", "RIG", "ATT", "LOCK", "ZIN", "SPOT",
    };

    public enum Esito { No, Si, Dubbio }

    public static Esito Valuta(string testo, bool interpolato)
    {
        var pulito = interpolato ? Regex.Replace(testo.Replace("{{", "").Replace("}}", ""), @"\{[^{}]*\}", " ") : testo;
        var parole = Regex.Matches(pulito, @"\p{L}{2,}").Select(m => m.Value).ToList();
        if (parole.Count == 0) return Esito.No;
        if (parole.All(Tecniche.Contains)) return Esito.No;
        var t = pulito.Trim();
        if (t.Contains("://") || Regex.IsMatch(t, @"^\S*\.(json|log|txt|csv|exe|dll|bin|ico|png|gz|xaml|cmd|ps1|ino|md|zip)$", RegexOptions.IgnoreCase))
            return Esito.No;
        if (Regex.IsMatch(t, @"^[A-Z0-9+\-]{2,}[0-9;]*;$")) return Esito.No;
        if (t.Any(char.IsWhiteSpace)) return Esito.Si;
        if (t.Contains('«') || Regex.IsMatch(t, "[àèéìòù]")) return Esito.Si;
        if (Regex.IsMatch(t, @"[\\/_=|]") || Regex.IsMatch(t, @"\p{L}\.\p{L}") || Regex.IsMatch(t, @"\p{L}-\p{L}")) return Esito.No;
        var parola = Regex.Match(t, @"\p{L}{2,}").Value;
        if (Regex.IsMatch(t, @"^[A-Z0-9]+[;:]?$")) return parola.Length >= 3 && !t.Any(char.IsDigit) ? Esito.Si : Esito.No;
        if (Regex.IsMatch(parola, @"^\p{Lu}\p{Ll}+$") && parola.Length >= 3) return Esito.Si;
        if (Regex.IsMatch(t, @"^\p{Ll}+[…:.!?]?$")) return Esito.Dubbio;
        return t.EndsWith('…') || t.EndsWith(':') ? Esito.Si : Esito.No;
    }

    /// <summary>Il testo su una riga sola, per gli elenchi.</summary>
    public static string Riga(string testo, int massimo = 160)
    {
        var s = testo.Replace("\r", "").Replace("\n", "\\n").Replace("\t", "\\t");
        return s.Length > massimo ? s[..massimo] + "…" : s;
    }
}
