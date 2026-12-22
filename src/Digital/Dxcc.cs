using System.IO;
using System.Text.RegularExpressions;

namespace DualRigControl.Digital;

/// <summary>
/// Da nominativo a nazione DXCC, con l'elenco dei prefissi «cty.dat» (country-files.com, di Jim Reisert AD1C, di libero
/// uso) incluso nel programma. Vince il prefisso più lungo; i nominativi scritti per intero (con «=») hanno la precedenza.
/// I nominativi portatili si leggono come fa WSJT-X: «PJ4/K1ABC» è di PJ4, «K1ABC/P» è di K1ABC.
/// </summary>
public static class Dxcc
{
    private static readonly Regex Modifiers = new(@"\([^)]*\)|\[[^\]]*\]|<[^>]*>|\{[^}]*\}|~[^~]*~", RegexOptions.Compiled);
    private static readonly Regex Suffix = new(@"^(P|M|MM|AM|QRP|QRPP|A|B|LH|\d)$", RegexOptions.Compiled);
    private static readonly object Gate = new();
    private static Dictionary<string, string>? _prefixes;
    private static Dictionary<string, string>? _exact;

    /// <summary>Quanti prefissi (e nominativi interi) sono noti.</summary>
    public static int Count
    {
        get
        {
            Load();
            return _prefixes!.Count + _exact!.Count;
        }
    }

    private static void Load()
    {
        if (_prefixes != null) return;
        lock (Gate)
        {
            if (_prefixes != null) return;
            var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
            var exact = new Dictionary<string, string>(StringComparer.Ordinal);
            using var stream = typeof(Dxcc).Assembly.GetManifestResourceStream("cty.dat");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                string? country = null;
                var list = new System.Text.StringBuilder();
                while (reader.ReadLine() is { } line)
                {
                    if (line.Length == 0) continue;
                    if (!char.IsWhiteSpace(line[0]))
                    {
                        // «Nome:  CQ:  ITU:  continente:  lat:  lon:  ora:  prefisso principale:»
                        var colon = line.IndexOf(':');
                        country = colon > 0 ? line[..colon].Trim() : null;
                        list.Clear();
                        continue;
                    }
                    if (country == null) continue;
                    list.Append(line.Trim());
                    if (!line.TrimEnd().EndsWith(';')) continue;
                    foreach (var raw in list.ToString().TrimEnd(';').Split(','))
                    {
                        var token = Modifiers.Replace(raw.Trim(), "").ToUpperInvariant();
                        if (token.Length == 0) continue;
                        if (token[0] == '=') exact[token[1..]] = country;
                        else prefixes[token] = country;
                    }
                    list.Clear();
                }
            }
            _exact = exact;
            _prefixes = prefixes;
        }
    }

    private static string? Find(string call)
    {
        if (call.Length == 0) return null;
        if (_exact!.TryGetValue(call, out var whole)) return whole;
        for (var length = Math.Min(call.Length, 6); length >= 1; length--)
            if (_prefixes!.TryGetValue(call[..length], out var country)) return country;
        return null;
    }

    /// <summary>La nazione del nominativo, o null se non si riconosce (o se è solo «CQ», «DX»…).</summary>
    public static string? Country(string? call)
    {
        if (string.IsNullOrWhiteSpace(call)) return null;
        Load();
        call = call.Trim().Trim('<', '>').ToUpperInvariant();
        var parts = call.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (parts.Length)
        {
            case 0:
                return null;
            case 1:
                return Find(parts[0]);
            default:
            {
                var (left, right) = (parts[0], parts[^1]);
                if (Suffix.IsMatch(right)) return Find(left);
                // Il pezzo più corto è il prefisso del paese in cui si è (PJ4/K1ABC, K1ABC/PJ4).
                var (shorter, longer) = left.Length <= right.Length ? (left, right) : (right, left);
                return Find(shorter) ?? Find(longer);
            }
        }
    }
}
