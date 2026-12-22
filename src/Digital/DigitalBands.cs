using DualRigControl.Localization;
using Ft8Decoder;

namespace DualRigControl.Digital;

/// <summary>Una banda con le frequenze di chiamata dei modi digitali (le stesse proposte da WSJT-X).</summary>
public sealed record DigitalBand(string Name, long Ft8Hz, long Ft4Hz, long LowHz, long HighHz, string Unit = "m")
{
    /// <summary>
    /// La frequenza di chiamata abituale del modo in questa banda (come le propone WSJT-X). 0 = nessuna proposta (per
    /// esempio Q65 e FST4, che si usano su frequenze concordate: la radio si sintonizza a mano).
    /// </summary>
    public long DialHz(DigitalMode mode) => mode switch
    {
        DigitalMode.Ft8 => Ft8Hz,
        DigitalMode.Ft4 => Ft4Hz,
        DigitalMode.Jt65 or DigitalMode.Jt9 or DigitalMode.Wspr or DigitalMode.Fst4W or DigitalMode.Msk144 => DigitalBands.Preset(Name + Unit, mode),
        _ => 0,
    };

    /// <summary>La banda come si scrive in un file ADIF («20m», «70cm»).</summary>
    public string Adif => Name + Unit;

    /// <summary>«20 m», «70 cm».</summary>
    public string Label => $"{Name} {Unit}";

    /// <summary>Il testo del tasto: «20», «70cm».</summary>
    public string ButtonText => Unit == "cm" ? Name + "cm" : Name;

    /// <summary>«14.000 – 14.350 MHz», per i suggerimenti.</summary>
    public string RangeText => $"{LowHz / 1e6:0.000} – {HighHz / 1e6:0.000} MHz";
}

public static class DigitalBands
{
    /// <summary>Le bande con i limiti più larghi fra le tre regioni (per riconoscere una frequenza, per esempio nell'ADIF).</summary>
    public static readonly IReadOnlyList<DigitalBand> All = new DigitalBand[]
    {
        new("160", 1_840_000, 1_837_000, 1_800_000, 2_000_000),
        new("80", 3_573_000, 3_575_000, 3_500_000, 4_000_000),
        new("60", 5_357_000, 5_357_000, 5_250_000, 5_450_000),
        new("40", 7_074_000, 7_047_500, 7_000_000, 7_300_000),
        new("30", 10_136_000, 10_140_000, 10_100_000, 10_150_000),
        new("20", 14_074_000, 14_080_000, 14_000_000, 14_350_000),
        new("17", 18_100_000, 18_104_000, 18_068_000, 18_168_000),
        new("15", 21_074_000, 21_140_000, 21_000_000, 21_450_000),
        new("12", 24_915_000, 24_919_000, 24_890_000, 24_990_000),
        new("10", 28_074_000, 28_180_000, 28_000_000, 29_700_000),
        new("6", 50_313_000, 50_318_000, 50_000_000, 54_000_000),
        // VHF e UHF. Dove manca una frequenza FT4 di uso comune si propone quella FT8: controlla il piano di banda.
        new("4", 70_154_000, 70_154_000, 70_000_000, 70_500_000),
        new("2", 144_174_000, 144_170_000, 144_000_000, 148_000_000),
        new("70", 432_174_000, 432_174_000, 420_000_000, 450_000_000, "cm"),
        new("23", 1_296_174_000, 1_296_174_000, 1_240_000_000, 1_300_000_000, "cm"),
    };

    /// <summary>JT65, JT9 e WSPR: le frequenze di chiamata (dial) abituali per banda, come le elenca WSJT-X. FST4W usa quelle del WSPR.</summary>
    private static readonly Dictionary<string, (long Jt65, long Jt9, long Wspr, long Msk144)> Presets = new()
    {
        ["160m"] = (1_838_000, 1_839_000, 1_836_600, 0),
        ["80m"] = (3_570_000, 3_572_000, 3_568_600, 0),
        ["60m"] = (5_357_000, 5_357_000, 5_287_200, 0),
        ["40m"] = (7_076_000, 7_078_000, 7_038_600, 0),
        ["30m"] = (10_138_000, 10_140_000, 10_138_700, 0),
        ["20m"] = (14_076_000, 14_078_000, 14_095_600, 0),
        ["17m"] = (18_102_000, 18_104_000, 18_104_600, 0),
        ["15m"] = (21_076_000, 21_078_000, 21_094_600, 0),
        ["12m"] = (24_917_000, 24_919_000, 24_924_600, 0),
        ["10m"] = (28_076_000, 28_078_000, 28_124_600, 0),
        ["6m"] = (50_276_000, 50_312_000, 50_293_000, 50_260_000),
        ["4m"] = (0, 0, 70_091_000, 0),
        ["2m"] = (144_120_000, 0, 144_489_000, 144_360_000),
        ["70cm"] = (0, 0, 432_300_000, 432_350_000),
        ["23cm"] = (0, 0, 1_296_500_000, 0),
    };

    /// <summary>La frequenza di chiamata di JT65, JT9, WSPR o FST4W in una banda («20m»), 0 se non ce n'è una.</summary>
    public static long Preset(string band, DigitalMode mode) =>
        Presets.TryGetValue(band, out var p) ? mode switch
        {
            DigitalMode.Jt65 => p.Jt65,
            DigitalMode.Jt9 => p.Jt9,
            DigitalMode.Wspr or DigitalMode.Fst4W => p.Wspr,
            DigitalMode.Msk144 => p.Msk144,
            _ => 0,
        } : 0;

    /// <summary>La banda dei 4 m (70 MHz) c'è solo nella regione IARU 1 e in alcuni Paesi.</summary>
    private static bool InRegion(string band, int region) => band != "4" || ValidRegion(region) == 1;

    /// <summary>La regione IARU: 1 Europa, Africa e Medio Oriente; 2 Americhe; 3 Asia e Pacifico.</summary>
    public static int ValidRegion(int region) => region is 1 or 2 or 3 ? region : 1;

    public static string RegionName(int region) => ValidRegion(region) switch
    {
        2 => L.T("IARU 2 (Americhe)"),
        3 => L.T("IARU 3 (Asia, Pacifico)"),
        _ => L.T("IARU 1 (Europa, Africa)"),
    };

    /// <summary>
    /// I limiti della banda nella regione, dai piani di banda IARU. Sono limiti generali: ogni Paese e ogni licenza
    /// può averne di più stretti (per esempio il 6 m in Italia arriva a 52 MHz).
    /// </summary>
    private static (long Low, long High) Edges(string band, int region) => (band, ValidRegion(region)) switch
    {
        ("160", 1) => (1_810_000, 2_000_000),
        ("80", 1) => (3_500_000, 3_800_000),
        ("80", 3) => (3_500_000, 3_900_000),
        ("60", 1) => (5_351_500, 5_366_500),
        ("60", 2) => (5_330_500, 5_403_500),
        ("60", 3) => (5_351_500, 5_366_500),
        ("40", 1) => (7_000_000, 7_200_000),
        ("40", 3) => (7_000_000, 7_200_000),
        ("6", 1) => (50_000_000, 52_000_000),
        ("2", 1) => (144_000_000, 146_000_000),
        ("70", 1) => (430_000_000, 440_000_000),
        ("70", 3) => (430_000_000, 440_000_000),
        _ => default,
    };

    /// <summary>Le bande della regione, con i suoi limiti.</summary>
    public static IReadOnlyList<DigitalBand> For(int region) => All.Where(b => InRegion(b.Name, region)).Select(b =>
    {
        var (low, high) = Edges(b.Name, region);
        return high == 0 ? b : b with { LowHz = low, HighHz = high };
    }).ToArray();

    /// <summary>La banda che contiene la frequenza (limiti più larghi), o null.</summary>
    public static DigitalBand? Of(long hz) => All.FirstOrDefault(b => hz >= b.LowHz && hz <= b.HighHz);

    /// <summary>La banda della regione che contiene la frequenza, o null se è fuori dai limiti della regione.</summary>
    public static DigitalBand? Of(long hz, int region) => For(region).FirstOrDefault(b => hz >= b.LowHz && hz <= b.HighHz);
}
