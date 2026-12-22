using System.Globalization;
using System.Text.RegularExpressions;
using DualRigControl.Digital;
using DualRigControl.Remote;

namespace DualRigControl.Cat;

/// <summary>
/// La radio che Log4OM «vede» sulla porta CAT della scheda «Log4OM»: parla come una Yaesu FT-991 (testo che finisce
/// con «;»), ma frequenza, modo e stato di trasmissione sono quelli della radio selezionata, qualunque sia (Icom o Yaesu).
/// Si legge e si può cambiare frequenza e modo (per esempio con un clic su uno spot); mai il PTT.
/// </summary>
public static class FollowCat
{
    private static readonly Regex SetFrequency = new(@"^F([AB])(\d{9});$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SetMode = new(@"^MD0([1-9A-E]);$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Il modo con il nome TCI della radio → il codice di «MD0» della FT-991.</summary>
    public static char ModeCode(string tciMode) => tciMode switch
    {
        "lsb" => '1', "usb" => '2', "cw" => '3', "am" => '5', "nfm" or "fm" => '4', "digu" => 'C', "digl" => '8', _ => '2',
    };

    /// <summary>Il codice di «MD0» della FT-991 → il nome TCI (null se la radio non lo conosce).</summary>
    public static string? TciMode(char code) => code switch
    {
        '1' => "lsb", '2' => "usb", '3' or '7' => "cw", '4' or 'A' or 'B' => "nfm", '5' or 'D' => "am", 'C' or '9' => "digu", '8' or '6' => "digl",
        _ => null,
    };

    private static string Nine(long hz) => Math.Clamp(hz, 0, 999_999_999).ToString("D9", CultureInfo.InvariantCulture);

    /// <summary>
    /// La risposta a un comando (null = nessuna: o è una modifica, o la radio non c'è, come una radio spenta). Le modifiche di
    /// frequenza e modo vanno alla radio; PTT, menu, memorie e il resto non passano.
    /// </summary>
    public static string? Answer(string command, ITciRadio? radio)
    {
        if (radio is not { IsOnline: true }) return null;
        switch (command)
        {
            case "ID;": return $"ID{YaesuCat.Identity};";
            case "AI;": return "AI0;";
            case "AI0;" or "AI1;" or "AI2;" or "AI3;": return null;
            case "PS;": return "PS1;";
            case "VS;": return "VS0;";
            case "FA;": return $"FA{Nine(radio.Frequency)};";
            case "FB;": return $"FB{Nine(radio.OtherFrequency > 0 ? radio.OtherFrequency : radio.Frequency)};";
            case "MD0;": return $"MD0{ModeCode(radio.TciMode)};";
            case "FT;": return radio.Split ? "FT3;" : "FT2;";
            case "TX;": return radio.IsTransmitting ? "TX1;" : "TX0;";
            case "NA0;": return "NA00;";
            case "SH0;": return "SH017;";
            case "IF;":
                // Canale di memoria, frequenza, clarifier, modo, VFO, CTCSS, ripetitore: come risponde la FT-991.
                return $"IF000{Nine(radio.Frequency)}+000000{ModeCode(radio.TciMode)}00000;";
        }
        if (SetFrequency.Match(command) is { Success: true } frequency)
        {
            var hz = long.Parse(frequency.Groups[2].Value, CultureInfo.InvariantCulture);
            if (frequency.Groups[1].Value == "A") radio.TciSetFrequency(hz);
            else radio.TciSetOtherFrequency(hz);
            return null;
        }
        if (SetMode.Match(command) is { Success: true } mode)
        {
            if (TciMode(mode.Groups[1].Value[0]) is { } tci) radio.TciSetMode(tci);
            return null;
        }
        // PTT (TX1;), menu, memorie, spegnimento e tutto il resto: nessun effetto sulla radio.
        return "?;";
    }
}
