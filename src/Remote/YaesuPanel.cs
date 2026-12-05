using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DualRigControl.Remote;

/// <summary>
/// Un'impostazione della FT-991A che la stazione legge a rotazione e la scheda mostra. La richiesta è
/// <paramref name="Key"/> + «;», la risposta è la chiave seguita dal valore di <paramref name="Digits"/> cifre
/// (con il segno davanti se <paramref name="Signed"/>).
/// </summary>
public sealed record YaesuSetting(string Key, int Digits, bool Signed = false)
{
    public bool TryRead(string reply, out int value)
    {
        value = 0;
        if (!reply.StartsWith(Key, StringComparison.Ordinal)) return false;
        var text = reply.AsSpan(Key.Length);
        var sign = 1;
        if (Signed)
        {
            if (text.Length == 0 || text[0] is not ('+' or '-')) return false;
            if (text[0] == '-') sign = -1;
            text = text[1..];
        }
        if (text.Length < Digits || !int.TryParse(text[..Digits], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return false;
        value = sign * number;
        return true;
    }

    /// <summary>Il comando che imposta il valore.</summary>
    public string Command(int value)
    {
        // «FT» si legge 0 (trasmette il VFO A) o 1 (VFO B), ma si imposta con 2 e 3.
        if (Key == "FT") value += 2;
        var sign = Signed ? value < 0 ? "-" : "+" : "";
        return Key + sign + Math.Abs(value).ToString("D" + Digits, CultureInfo.InvariantCulture) + ";";
    }
}

/// <summary>La risposta al comando «IF»: ciò che la radio sta mostrando (disposizione letta da Hamlib).</summary>
public sealed record YaesuInfo(int MemoryChannel, long FrequencyHz, int ClarifierHz, bool RxClarifier, bool TxClarifier,
    char Mode, char VfoState)
{
    public static YaesuInfo? Parse(string reply)
    {
        var text = reply.TrimEnd(';');
        if (text.Length < 27 || !text.StartsWith("IF", StringComparison.Ordinal) ||
            !int.TryParse(text.AsSpan(2, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var channel) ||
            !long.TryParse(text.AsSpan(5, 9), NumberStyles.None, CultureInfo.InvariantCulture, out var hz) ||
            !int.TryParse(text.AsSpan(14, 5), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var clarifier))
            return null;
        return new YaesuInfo(channel, hz, clarifier, text[19] == '1', text[20] == '1', text[21], text[22]);
    }
}

/// <summary>
/// Un canale di memoria della FT-991A (comando «MT»: memoria con nome). Il formato è quello che Hamlib legge;
/// la scrittura segue la stessa disposizione. Non è ancora stato provato con la radio vera.
/// </summary>
public sealed record YaesuChannel(int Number, long FrequencyHz, char Mode, int ClarifierHz, bool RxClarifier, bool TxClarifier,
    char ToneMode, char Shift, string Tag)
{
    public const int First = 1, Last = 117, TagLength = 12;

    /// <summary>1–99 memorie normali; 100–117 sono i limiti di scansione P1L…P9U.</summary>
    public static string Label(int number) => number <= 99 ? number.ToString("000", CultureInfo.InvariantCulture)
        : $"P{(number - 100) / 2 + 1}{((number - 100) % 2 == 0 ? 'L' : 'U')}";

    /// <summary>
    /// Legge la risposta «MTnnn…» (con il nome) o «MRnnn…» (la stessa disposizione, senza nome), con o senza
    /// il «;». Null se non ha quel formato.
    /// </summary>
    public static YaesuChannel? Parse(string reply)
    {
        var text = reply.TrimEnd(';');
        var named = text.StartsWith("MT", StringComparison.Ordinal);
        if (!named && !text.StartsWith("MR", StringComparison.Ordinal) || text.Length < (named ? 28 : 27) ||
            !int.TryParse(text.AsSpan(2, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            !long.TryParse(text.AsSpan(5, 9), NumberStyles.None, CultureInfo.InvariantCulture, out var hz) ||
            !int.TryParse(text.AsSpan(14, 5), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var clarifier))
            return null;
        // Dopo la frequenza: clarifier, RX, TX, modo, VFO/memoria, tono, «00», ripetitore, «0», nome.
        return new YaesuChannel(number, hz, text[21], clarifier, text[19] == '1', text[20] == '1', text[23], text[26],
            // Il nome può arrivare riempito di spazi o di caratteri di controllo: restano solo quelli visibili.
            named && text.Length > 28 ? new string(text[28..].Where(c => !char.IsControl(c)).ToArray()).TrimEnd() : "");
    }

    public string Command() => string.Create(CultureInfo.InvariantCulture,
        $"MT{Number:000}{FrequencyHz:D9}{(ClarifierHz < 0 ? '-' : '+')}{Math.Abs(ClarifierHz):0000}{(RxClarifier ? '1' : '0')}{(TxClarifier ? '1' : '0')}{Mode}0{ToneMode}00{Shift}0{CleanTag(Tag),-TagLength};");

    /// <summary>Solo caratteri che la radio sa mostrare, senza «;», al massimo 12.</summary>
    public static string CleanTag(string? tag)
    {
        var result = new StringBuilder();
        foreach (var c in (tag ?? "").Normalize(NormalizationForm.FormD))
            if (c is >= ' ' and <= '~' && c != ';' && result.Length < TagLength) result.Append(c);
        return result.ToString().TrimEnd();
    }

    private static readonly Regex Writable = new(
        @"^MT(00[1-9]|0[1-9]\d|10\d|11[0-7])\d{9}[+-]\d{4}[01]{2}[1-9A-E]0[0-4]00[0-2]0[ -:<-~]{12};$",
        RegexOptions.CultureInvariant);

    /// <summary>La stazione scrive solo comandi di memoria ben formati.</summary>
    public static bool IsWriteCommand(string command) => Writable.IsMatch(command);
}

public static partial class YaesuCat
{
    /// <summary>Tutte le impostazioni lette a rotazione.</summary>
    public static readonly YaesuSetting[] Settings =
    {
        new("PC", 3), new("AG0", 3), new("RG0", 3), new("SQ0", 3), new("GT0", 1), new("PA0", 1), new("RA0", 1),
        new("NB0", 1), new("NR0", 1), new("NA0", 1), new("SH0", 2), new("IS0", 4, true), new("NL0", 3), new("RL0", 2),
        new("BC0", 1), new("BP00", 3), new("BP01", 3), new("CO00", 4), new("CO01", 4), new("CO02", 4), new("CO03", 4),
        new("MG", 3), new("PR0", 1), new("PL", 3), new("ML0", 3), new("ML1", 3), new("VX", 1), new("VG", 3), new("VD", 4),
        new("KR", 1), new("KS", 3), new("KP", 2), new("BI", 1), new("SD", 4), new("CS", 1),
        new("AC", 3), new("LK", 1), new("FT", 1), new("CT0", 1), new("CN00", 3), new("CN01", 3), new("OS0", 1),
    };

    public static YaesuSetting Setting(string key) => Settings.First(s => s.Key == key);

    /// <summary>Larghezze del filtro SSB per gli indici «SH0» 1…21 (0 = quella di serie). Da Hamlib.</summary>
    public static readonly int[] SsbWidths =
    {
        0, 200, 400, 600, 850, 1100, 1350, 1500, 1650, 1800, 1950, 2100, 2200, 2300, 2400, 2500, 2600, 2700, 2800, 2900, 3000, 3200,
    };

    /// <summary>Larghezze per CW, RTTY e DATA, indici 1…17. Da Hamlib.</summary>
    public static readonly int[] NarrowWidths =
    {
        0, 50, 100, 150, 200, 250, 300, 350, 400, 450, 500, 800, 1200, 1400, 1700, 2000, 2400, 3000,
    };

    /// <summary>La tabella delle larghezze del modo, e fino a quale larghezza serve «Stretto». Null: larghezza fissa.</summary>
    public static (int[] Widths, int NarrowMaximum)? WidthTable(char mode) => mode switch
    {
        '1' or '2' => (SsbWidths, 1800),
        '3' or '7' or '6' or '9' or '8' or 'C' => (NarrowWidths, 500),
        _ => null,
    };

    public static bool IsCw(char mode) => mode is '3' or '7';
    public static bool IsFm(char mode) => mode is '4' or 'B' or 'A' or 'E';

    /// <summary>Toni CTCSS nell'ordine dell'elenco «CN00» (Hz).</summary>
    public static readonly double[] CtcssTones =
    {
        67.0, 69.3, 71.9, 74.4, 77.0, 79.7, 82.5, 85.4, 88.5, 91.5, 94.8, 97.4, 100.0, 103.5, 107.2, 110.9, 114.8, 118.8,
        123.0, 127.3, 131.8, 136.5, 141.3, 146.2, 151.4, 156.7, 159.8, 162.2, 165.5, 167.9, 171.3, 173.8, 177.3, 179.9,
        183.5, 186.2, 189.9, 192.8, 196.6, 199.5, 203.5, 206.5, 210.7, 218.1, 225.7, 229.1, 233.6, 241.8, 250.3, 254.1,
    };

    /// <summary>Codici DCS nell'ordine dell'elenco «CN01».</summary>
    public static readonly int[] DcsCodes =
    {
        23, 25, 26, 31, 32, 36, 43, 47, 51, 53, 54, 65, 71, 72, 73, 74, 114, 115, 116, 122, 125, 131, 132, 134, 143, 145,
        152, 155, 156, 162, 165, 172, 174, 205, 212, 223, 225, 226, 243, 244, 245, 246, 251, 252, 255, 261, 263, 265,
        266, 271, 274, 306, 311, 315, 325, 331, 332, 343, 346, 351, 356, 364, 365, 371, 411, 412, 413, 423, 431, 432,
        445, 446, 452, 454, 455, 462, 464, 465, 466, 503, 506, 516, 523, 526, 532, 546, 565, 606, 612, 624, 627, 631,
        632, 654, 662, 664, 703, 712, 723, 731, 732, 734, 743, 754,
    };

    // ---------- Manipolatore CW e messaggi vocali (trasmettono: comandi a parte, protetti) ----------

    public const int KeyerMemories = 5, KeyerTextLength = 50;

    /// <summary>Riproduce la memoria CW 1…5: sulla FT-991A sono «KY6»…«KYA» (da Hamlib).</summary>
    public static string PlayCw(int memory) => $"KY{"6789A"[Math.Clamp(memory, 1, KeyerMemories) - 1]};";
    public static string PlayVoice(int memory) => $"PB0{Math.Clamp(memory, 1, KeyerMemories)};";
    public const string StopVoice = "PB00;";

    /// <summary>Testo CW accettato: lettere maiuscole, cifre, spazio e la punteggiatura usata in telegrafia.</summary>
    public static string CleanCwText(string? text)
    {
        var result = new StringBuilder();
        foreach (var c in (text ?? "").ToUpperInvariant())
            if ((c is >= 'A' and <= 'Z' or >= '0' and <= '9' || " ?/.,=+-".Contains(c)) && result.Length < KeyerTextLength)
                result.Append(c);
        return result.ToString().Trim();
    }

    public static string WriteCwMemory(int memory, string text) => $"KM{Math.Clamp(memory, 1, KeyerMemories)}{CleanCwText(text)};";

    private static readonly Regex CwMemoryWrite = new(@"^KM[1-5][A-Z0-9 ?/.,=+\-]{0,50};$", RegexOptions.CultureInvariant);
    public static bool IsCwMemoryWrite(string command) => CwMemoryWrite.IsMatch(command);

    /// <summary>Il testo di una risposta «KMn…».</summary>
    public static string? ReadCwMemory(string reply, int memory)
    {
        var text = reply.TrimEnd(';');
        return text.StartsWith($"KM{memory}", StringComparison.Ordinal) ? text[3..].TrimEnd('}', ' ') : null;
    }
}
