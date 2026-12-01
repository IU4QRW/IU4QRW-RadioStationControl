using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Traduzioni;

/// <summary>I testi nei file XAML: gli attributi visibili diventano <c>{l:T '...'}</c>.</summary>
internal static class CodiceXaml
{
    private static readonly HashSet<string> Attributi = new()
    {
        "Text", "Content", "Header", "ToolTip", "Title", "Caption", "AutomationProperties.Name", "Label",
    };

    private static readonly Regex Parti = new(@"<!--.*?-->|<(?<tag>[A-Za-z_][\w:.\-]*)(?<attr>(?:\s+[\w:.\-]+\s*=\s*""[^""]*"")*)\s*/?>",
        RegexOptions.Singleline);
    private static readonly Regex Attributo = new(@"(?<nome>[\w:.\-]+)(?<uguale>\s*=\s*"")(?<valore>[^""]*)""");

    public static IEnumerable<string> File(string radice) =>
        Directory.EnumerateFiles(Path.Combine(radice, "src"), "*.xaml", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal);

    private static string Codifica(string testo)
    {
        var dentro = testo.Replace("\\", "\\\\").Replace("'", "\\'");
        var xml = dentro.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;")
            .Replace("\r", "").Replace("\n", "&#10;");
        return "{l:T '" + xml + "'}";
    }

    /// <summary>Converte i file; restituisce i testi convertiti e le cose da guardare a mano.</summary>
    public static (List<string> Convertiti, List<string> DaGuardare) Converti(string radice, bool scrivi, ISet<string> saltare)
    {
        var convertiti = new List<string>();
        var daGuardare = new List<string>();
        foreach (var file in File(radice))
        {
            var relativo = Path.GetRelativePath(radice, file).Replace('\\', '/');
            var byteOriginali = System.IO.File.ReadAllBytes(file);
            var bom = byteOriginali.Length >= 3 && byteOriginali[0] == 0xEF && byteOriginali[1] == 0xBB && byteOriginali[2] == 0xBF;
            var testo = System.IO.File.ReadAllText(file);
            var cambiati = 0;
            var nuovo = Parti.Replace(testo, parte =>
            {
                if (!parte.Groups["tag"].Success) return parte.Value;
                var tag = parte.Groups["tag"].Value;
                var attributi = Attributo.Matches(parte.Groups["attr"].Value)
                    .ToDictionary(m => m.Groups["nome"].Value, m => m.Groups["valore"].Value);
                return Attributo.Replace(parte.Value, m =>
                {
                    var nome = m.Groups["nome"].Value;
                    var grezzo = m.Groups["valore"].Value;
                    if (grezzo.Contains("StringFormat=")) daGuardare.Add($"{relativo}: StringFormat {grezzo}");
                    var traducibile = Attributi.Contains(nome);
                    if (tag == "Setter" && nome == "Value" && attributi.GetValueOrDefault("Property") is "Content" or "Text" or "ToolTip" or "Header")
                        traducibile = true;
                    else if (tag == "DataTrigger" && nome == "Value" && attributi.GetValueOrDefault("Binding", "").Contains("BadgeText"))
                        traducibile = true;
                    else if ((tag is "Setter" or "DataTrigger" or "Trigger") && nome == "Value" && !grezzo.StartsWith('{') && grezzo.Contains(' '))
                        daGuardare.Add($"{relativo}: {tag} {grezzo}");
                    if (!traducibile || grezzo.StartsWith('{')) return m.Value;
                    var valore = WebUtility.HtmlDecode(grezzo);
                    var esito = Testi.Valuta(valore, false);
                    if (esito == Testi.Esito.No) return m.Value;
                    if (saltare.Contains(valore))
                    {
                        daGuardare.Add($"{relativo}: saltato {Testi.Riga(valore)}");
                        return m.Value;
                    }
                    cambiati++;
                    convertiti.Add($"{relativo}\t{nome}\t{Testi.Riga(valore, 90)}");
                    return nome + m.Groups["uguale"].Value + Codifica(valore) + "\"";
                });
            });
            // Testo scritto fra l'apertura e la chiusura di un elemento.
            foreach (Match interno in Regex.Matches(Regex.Replace(testo, "<!--.*?-->", "", RegexOptions.Singleline), @">(?<t>[^<>]*\p{L}{2,}[^<>]*)</"))
                daGuardare.Add($"{relativo}: testo nell'elemento: {Testi.Riga(interno.Groups["t"].Value.Trim())}");
            if (!scrivi || cambiati == 0) continue;
            if (!nuovo.Contains("xmlns:l=\"clr-namespace:DualRigControl.Localization\""))
                nuovo = Regex.Replace(nuovo, @"(xmlns:x=""http://schemas\.microsoft\.com/winfx/2006/xaml"")",
                    "$1" + (nuovo.Contains("\r\n") ? "\r\n" : "\n") + "             xmlns:l=\"clr-namespace:DualRigControl.Localization\"");
            System.IO.File.WriteAllText(file, nuovo, new UTF8Encoding(bom));
        }
        return (convertiti, daGuardare);
    }

    private static readonly Regex Marcato = new(@"\{l:T\s+'(?<t>(?:\\.|[^'\\])*)'\s*\}");

    public static IEnumerable<(string Chiave, string Dove)> Chiavi(string radice)
    {
        foreach (var file in File(radice))
        {
            var relativo = Path.GetRelativePath(Path.Combine(radice, "src"), file).Replace('\\', '/');
            var testo = System.IO.File.ReadAllText(file);
            foreach (Match m in Marcato.Matches(testo))
            {
                var xml = WebUtility.HtmlDecode(m.Groups["t"].Value);
                yield return (Regex.Replace(xml, @"\\(.)", "$1"), relativo);
            }
        }
    }
}
