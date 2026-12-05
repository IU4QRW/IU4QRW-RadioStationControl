using System.Globalization;
using DualRigControl.Localization;
using DualRigControl.Remote;

namespace DualRigControl.ViewModels;

/// <summary>
/// Le impostazioni della FT-991A salvate con una memoria sul PC, con la chiave del comando CAT. Restano fuori
/// volume, VOX, break-in, accordatore, split e blocco: non appartengono a una frequenza.
/// </summary>
public static class YaesuMemorySettings
{
    /// <summary>Il clarifier in Hz (gli altri sono comandi CAT, o «RT» e «XT» per accenderlo).</summary>
    public const string Clarifier = "CLAR";

    // Nell'ordine in cui si mandano: «Stretto» va prima della larghezza.
    private static readonly (string Key, string Label)[] Items =
    {
        ("SQ0", L.N("Squelch")), ("RG0", L.N("Guadagno RF")), ("PA0", L.N("Preamplificatore")), ("RA0", L.N("Attenuatore")),
        ("GT0", "AGC"), ("NA0", "NAR"), ("SH0", L.N("Larghezza filtro")), ("IS0", L.N("IF shift")),
        ("NB0", "NB"), ("NL0", L.N("Livello NB")), ("NR0", "NR"), ("RL0", L.N("Livello NR")), ("BC0", L.N("Auto notch")),
        ("BP00", L.N("Notch man.")), ("BP01", L.N("Posizione notch")), ("CO00", L.N("Contour")), ("CO01", L.N("Frequenza contour")),
        ("CO02", "APF (CW)"), ("CO03", L.N("Tono APF")), ("PC", L.N("Potenza RF")), ("MG", L.N("Guadagno microfono")),
        ("PR0", "COMP"), ("PL", L.N("Livello compressore")), ("KS", L.N("Velocità keyer")), ("KP", L.N("Nota CW")),
        ("CT0", L.N("Toni")), ("CN00", L.N("Tono CTCSS")), ("CN01", L.N("Codice DCS")), ("OS0", L.N("Ripetitore")),
        ("RT", "RIT"), ("XT", "XIT"), (Clarifier, "Clarifier"),
    };

    public static IEnumerable<string> Keys => Items.Select(i => i.Key);

    /// <summary>Vero se in quel modo l'impostazione ha un senso.</summary>
    public static bool Applies(string key, char mode) => key switch
    {
        "NA0" or "SH0" => YaesuCat.WidthTable(mode) != null,
        "IS0" or "CO00" or "CO01" => !YaesuCat.IsFm(mode),
        "CO02" or "CO03" or "KS" or "KP" => YaesuCat.IsCw(mode),
        "PR0" or "PL" => mode is '1' or '2',
        "MG" => mode is '1' or '2' or '4' or '5' or 'B' or 'D' or 'E',
        "CT0" or "CN00" or "CN01" or "OS0" => YaesuCat.IsFm(mode),
        _ => true,
    };

    /// <summary>Il valore da mandare: l'AGC automatico si legge in tre modi (4, 5, 6) ma si imposta con 4.</summary>
    public static int ForCommand(string key, int value) => key == "GT0" ? Math.Min(value, 4) : value;

    /// <summary>Le impostazioni scritte per esteso, una per riga (null se non ce ne sono).</summary>
    public static string? Describe(IReadOnlyDictionary<string, int>? settings, char mode)
    {
        if (settings == null) return null;
        var lines = Items.Where(i => settings.ContainsKey(i.Key))
            .Select(i => $"{L.T(i.Label)}: {Value(i.Key, settings[i.Key], mode)}").ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private static string Value(string key, int v, char mode)
    {
        string Pick(params string[] names) => v >= 0 && v < names.Length ? names[v] : v.ToString(CultureInfo.CurrentCulture);
        string Signed(int hz) => hz.ToString("+0;-0;0", CultureInfo.CurrentCulture) + " Hz";
        return key switch
        {
            "NA0" or "NB0" or "NR0" or "BC0" or "BP00" or "CO00" or "CO02" or "PR0" or "RA0" or "RT" or "XT" => v != 0 ? "ON" : "OFF",
            "RG0" => $"{Math.Round(v * 100 / 255.0)}%",
            "PA0" => Pick("IPO", "AMP 1", "AMP 2"),
            "GT0" => Pick("OFF", "FAST", "MID", "SLOW", "AUTO", "AUTO", "AUTO"),
            "SH0" => YaesuCat.WidthTable(mode) is { } table && v > 0 && v < table.Widths.Length ? $"{table.Widths[v]} Hz" : L.T("di serie"),
            "IS0" or Clarifier => Signed(v),
            "BP01" => $"{v * 10} Hz",
            "CO01" => $"{v} Hz",
            "CO03" => Signed(v * 10 - 250),
            "PC" => $"{v} W",
            "KS" => $"{v} wpm",
            "KP" => $"{300 + v * 10} Hz",
            "CT0" => Pick(L.T("Spenti"), "TSQL", "TONE", "DCS", L.T("DCS out")),
            "CN00" => v >= 0 && v < YaesuCat.CtcssTones.Length ? YaesuCat.CtcssTones[v].ToString("0.0", CultureInfo.CurrentCulture) + " Hz" : "?",
            "CN01" => v >= 0 && v < YaesuCat.DcsCodes.Length ? YaesuCat.DcsCodes[v].ToString("000", CultureInfo.InvariantCulture) : "?",
            "OS0" => Pick(L.T("Simplex"), "+", "−"),
            _ => v.ToString(CultureInfo.CurrentCulture),
        };
    }
}
