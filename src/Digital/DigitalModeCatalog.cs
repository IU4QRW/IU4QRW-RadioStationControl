using Ft8Decoder;

namespace DualRigControl.Digital;

/// <summary>
/// Un modo della scheda «Modi digitali»: il nome che si sceglie, il modo della libreria con il suo periodo e sottomodo
/// di partenza, se si può anche trasmettere e come lo chiamano WSJT-X (UDP) e il registro ADIF. Periodo, sottomodo e
/// F Tol si possono cambiare dalla scheda (vedi <see cref="AllowedPeriods"/>, <see cref="SubModeNames"/>, <see cref="DefaultFTol"/>).
/// </summary>
public sealed record DigitalModeInfo(string Key, DigitalMode Mode, int TrPeriod, int SubMode, bool CanTransmit, string Udp,
    string AdifMode, string AdifSubmode)
{
    /// <summary>Durata del periodo di partenza (s).</summary>
    public double PeriodSeconds => Ft8Period.PeriodSeconds(Mode, TrPeriod);

    /// <summary>Messaggi standard (nominativi, locatore, rapporti) che la sequenza del QSO sa seguire; WSPR e FST4W sono balise.</summary>
    public bool Standard => Mode is not (DigitalMode.Wspr or DigitalMode.Fst4W);

    /// <summary>I periodi T/R fra cui si sceglie (vuoto: il modo ne ha uno solo).</summary>
    public int[] AllowedPeriods => Mode switch
    {
        DigitalMode.Q65 => new[] { 15, 30, 60, 120, 300 },
        DigitalMode.Fst4 => new[] { 15, 30, 60, 120, 300, 900, 1800 },
        DigitalMode.Fst4W => new[] { 120, 300, 900, 1800 },
        DigitalMode.Msk144 => new[] { 5, 10, 15, 30 },
        _ => Array.Empty<int>(),
    };

    /// <summary>I sottomodi (A, B, C…) fra cui si sceglie (vuoto: uno solo).</summary>
    public string[] SubModeNames => Mode switch
    {
        DigitalMode.Q65 => new[] { "A", "B", "C", "D", "E" },
        DigitalMode.Jt65 => new[] { "A", "B", "C" },
        _ => Array.Empty<string>(),
    };

    /// <summary>La tolleranza in frequenza («F Tol», Hz) di partenza; 0 = il modo non la usa.</summary>
    public int DefaultFTol => Mode switch
    {
        DigitalMode.Jt65 or DigitalMode.Jt9 => 20,
        DigitalMode.Q65 => 50,
        DigitalMode.Fst4 or DigitalMode.Fst4W or DigitalMode.Msk144 => 100,
        _ => 0,
    };

    public override string ToString() => Key;
}

public static class DigitalModeCatalog
{
    public static readonly IReadOnlyList<DigitalModeInfo> All = new DigitalModeInfo[]
    {
        new("FT8", DigitalMode.Ft8, 0, 0, true, "FT8", "FT8", ""),
        new("FT4", DigitalMode.Ft4, 0, 0, true, "FT4", "MFSK", "FT4"),
        new("JT65", DigitalMode.Jt65, 0, 0, true, "JT65", "JT65", ""),
        new("JT9", DigitalMode.Jt9, 0, 0, true, "JT9", "JT9", ""),
        new("Q65", DigitalMode.Q65, 30, 0, true, "Q65", "MFSK", "Q65"),
        new("FST4", DigitalMode.Fst4, 60, 0, true, "FST4", "MFSK", "FST4"),
        new("MSK144", DigitalMode.Msk144, 15, 0, true, "MSK144", "MSK144", ""),
        new("WSPR", DigitalMode.Wspr, 0, 0, false, "WSPR", "WSPR", ""),
        new("FST4W", DigitalMode.Fst4W, 120, 0, false, "FST4W", "MFSK", "FST4W"),
    };

    public static DigitalModeInfo Default => All[0];

    public static string[] Keys => All.Select(m => m.Key).ToArray();

    /// <summary>Il modo con quel nome (il FT8 se il nome non è noto).</summary>
    public static DigitalModeInfo Find(string? key) =>
        All.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase)) ?? Default;

    /// <summary>I modi del tipo di libreria dato (il primo).</summary>
    public static DigitalModeInfo Of(DigitalMode mode) => All.FirstOrDefault(m => m.Mode == mode) ?? Default;
}
