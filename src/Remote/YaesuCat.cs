using System.Globalization;
using System.Text.RegularExpressions;

namespace DualRigControl.Remote;

public sealed record YaesuMode(char Code, string Name);

/// <summary>Che cosa fa un comando CAT mandato da un programma.</summary>
public enum ProgramCommand { Read, Write, Transmit, Receive, Tune, SetAutoInfo, ReadAutoInfo, Blocked }

/// <summary>
/// Comandi CAT della Yaesu FT-991A (testo che termina con «;»). I formati sono stati controllati sul
/// codice pubblico di Hamlib (rigs/yaesu); NON sono ancora stati provati con la radio vera.
/// </summary>
public static partial class YaesuCat
{
    public const string Identity = "0670";
    public const int DefaultBaudRate = 38400;
    public const long MinimumHz = 30_000, MaximumHz = 470_000_000;

    public static readonly YaesuMode[] Modes =
    {
        new('1', "LSB"), new('2', "USB"), new('3', "CW-U"), new('7', "CW-L"), new('5', "AM"), new('4', "FM"),
        new('B', "FM-N"), new('C', "DATA-U"), new('8', "DATA-L"), new('A', "DATA-FM"), new('6', "RTTY-L"),
        new('9', "RTTY-U"), new('E', "C4FM"), new('D', "AM-N"),
    };

    public static string ModeName(char code) => Modes.FirstOrDefault(m => m.Code == code)?.Name ?? "—";

    /// <summary>Bande con la frequenza di partenza proposta (Regione 1).</summary>
    public static readonly (string Name, long Hz, long Low, long High)[] Bands =
    {
        ("160", 1_840_000, 1_810_000, 2_000_000), ("80", 3_650_000, 3_500_000, 3_800_000),
        ("60", 5_354_000, 5_351_500, 5_366_500), ("40", 7_100_000, 7_000_000, 7_200_000),
        ("30", 10_120_000, 10_100_000, 10_150_000), ("20", 14_200_000, 14_000_000, 14_350_000),
        ("17", 18_120_000, 18_068_000, 18_168_000), ("15", 21_200_000, 21_000_000, 21_450_000),
        ("12", 24_940_000, 24_890_000, 24_990_000), ("10", 28_500_000, 28_000_000, 29_700_000),
        ("6", 50_150_000, 50_000_000, 52_000_000), ("144", 144_300_000, 144_000_000, 146_000_000),
        ("430", 432_200_000, 430_000_000, 440_000_000),
    };

    public static string Frequency(long hz, char vfo = 'A') =>
        $"F{vfo}{Math.Clamp(hz, MinimumHz, MaximumHz).ToString("D9", CultureInfo.InvariantCulture)};";

    public static string Mode(char code) => $"MD0{code};";

    public static string Number(string prefix, int value, int digits = 3) =>
        prefix + value.ToString("D" + digits, CultureInfo.InvariantCulture) + ";";

    /// <summary>
    /// I comandi che la scheda manda con «cat» e che la stazione remota accetta dalla rete. Niente spegnimento
    /// (PS), menu (EX) o PTT (TX). Ciò che può trasmettere (VOX, break-in, CW, messaggi vocali, accordatura) e
    /// ciò che scrive nelle memorie della radio non passa di qui: ha comandi propri, con le protezioni.
    /// </summary>
    private static readonly Regex Allowed = new(
        "^(" + string.Join('|',
            // Frequenza, modo, bande, VFO, memorie (solo scelta e richiamo), scansione.
            @"F[AB]\d{9}", "MD0[1-9A-E]", @"BS(0\d|1[0-6])", "SV", "AB", "BA", "QS", "QI", "QR", "FT[23]",
            "VM", "CH[01]", @"MC(00[1-9]|0[1-9]\d|10\d|11[0-7])", "SC[0-2]",
            // Ricezione.
            @"AG0(0\d\d|1\d\d|2[0-4]\d|25[0-5])", @"RG0(0\d\d|1\d\d|2[0-4]\d|25[0-5])", @"SQ0(0\d\d|100)",
            "GT0[0-4]", "PA0[0-2]", "RA0[01]", "LK[01]",
            // Filtri e disturbi.
            "NA0[01]", @"SH0(0\d|1\d|2[01])", @"IS0[+-](0\d{3}|1[01]\d\d|1200)", "NB0[01]", @"NL0(00\d|010)",
            "NR0[01]", @"RL0(0[1-9]|1[0-5])", "BC0[01]", "BP0000[01]", @"BP01(00[1-9]|0[1-9]\d|[12]\d\d|3[01]\d|320)",
            "CO00000[01]", @"CO01(00[1-9]\d|0[1-9]\d\d|[12]\d{3}|3[01]\d\d|3200)", "CO02000[01]", @"CO0300([0-4]\d|50)",
            // Trasmissione (impostazioni: nessuna di queste manda la radio in aria).
            "PC(00[5-9]|0[1-9]\\d|100)", @"MG(0\d\d|100)", "PR0[01]", @"PL(0\d\d|100)", "ML000[01]", @"ML1(0\d\d|100)",
            @"VG(0\d\d|100)", @"VD(00[3-9]\d|0[1-9]\d\d|[12]\d{3}|3000)", "AC00[01]",
            // CW (il break-in e la riproduzione delle memorie hanno comandi a parte).
            "KR[01]", @"KS(00[4-9]|0[1-5]\d|060)", @"KP([0-6]\d|7[0-5])", @"SD(00[3-9]\d|0[1-9]\d\d|[12]\d{3}|3000)",
            "CS[01]", "ZI",
            // FM e ripetitori.
            "CT0[0-4]", @"CN000([0-4]\d)", @"CN01(0\d\d|10[0-3])", "OS0[0-2]",
            // Clarifier.
            "RT[01]", "XT[01]", "RC", @"RU\d{4}", @"RD\d{4}") +
        ");$",
        RegexOptions.CultureInvariant);

    public static bool IsAllowed(string command) => command.Length <= 16 && Allowed.IsMatch(command);

    // ---------- Comandi dei programmi (porte CAT: Log4OM, WSJT-X…) ----------

    /// <summary>Letture: la radio risponde.</summary>
    private static readonly Regex ProgramReads = new(
        @"^(ID|IF|OI|FA|FB|MD0|TX|PS|VS|FT|ST|SH0|NA0|SM0|RM[0-9]|PC|AG0|RG0|SQ0|GT0|PA0|RA0|NB0|NR0|RL0|NL0|BC0|" +
        @"BP0[01]|CO0[0-3]|IS0|KS|MG|VX|BI|XT|RT|RI0|RIA|MS|AC|MC|MR\d{3}|MT\d{3}|KM[1-5]|CT0|CN0[01]|OS0|SF|LK|FS|" +
        @"PR[01]|PL|ML[01]|VG|VD|SD|KP|KR|CS|SH|BY|EX\d{3});$", RegexOptions.CultureInvariant);

    /// <summary>Modifiche senza risposta: niente spegnimento, menu, memorie, CW da tastiera, VOX o trasmissione.</summary>
    private static readonly Regex ProgramWrites = new(
        @"^(SH0\d{2,3}|CO0\d{5}|BP0\d{4}|IS0[+-]\d{4}|NL0\d{3}|RL0\d{2}|KS\d{3}|BC0[01]|VS[01]|ST[0-2]|FT[23]|RT[01]|" +
        @"XT[01]|RC|RU\d{4}|RD\d{4}|UP|DN|MS\d|CT0\d|CN0\d{4}|OS0[0-2]|BU0|BD0|ZI0|BS(0\d|1[0-6]));$", RegexOptions.CultureInvariant);

    public static ProgramCommand Classify(string command)
    {
        if (command.Length > 24) return ProgramCommand.Blocked;
        if (command is "TX1;" or "MX1;") return ProgramCommand.Transmit;
        if (command is "TX0;" or "MX0;") return ProgramCommand.Receive;
        if (command is "AC002;") return ProgramCommand.Tune;
        // Le notifiche automatiche confonderebbero il dialogo con la radio: restano spente.
        if (command is "AI0;" or "AI1;" or "AI2;" or "AI3;") return ProgramCommand.SetAutoInfo;
        if (command is "AI;") return ProgramCommand.ReadAutoInfo;
        if (ProgramReads.IsMatch(command)) return ProgramCommand.Read;
        return ProgramWrites.IsMatch(command) || IsAllowed(command) ? ProgramCommand.Write : ProgramCommand.Blocked;
    }

    /// <summary>Accordatura automatica: la radio trasmette per qualche secondo.</summary>
    public const string StartTune = "AC002;";

    /// <summary>Estrae il valore numerico che segue il prefisso della risposta, se ha quel formato.</summary>
    public static bool TryValue(string reply, string prefix, int digits, out long value)
    {
        value = 0;
        return reply.StartsWith(prefix, StringComparison.Ordinal) && reply.Length >= prefix.Length + digits &&
               long.TryParse(reply.AsSpan(prefix.Length, digits), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
