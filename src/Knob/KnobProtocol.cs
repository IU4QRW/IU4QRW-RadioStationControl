using System.Globalization;
using System.Text;

namespace DualRigControl.Knob;

/// <summary>Ciò che una radio mostra sulla manopola. I valori degli strumenti vanno da 0 a 1.</summary>
public sealed record KnobRadioState(
    bool Online, bool Transmitting, string Name, long FrequencyHz, string Mode, string Step,
    double SMeter, string SMeterText, double Power, string PowerText, double Swr, string SwrText, bool SwrHigh);

/// <summary>Una radio che la manopola può comandare.</summary>
public interface IKnobRadio
{
    string Name { get; }
    bool IsTransmitting { get; }
    bool IsOnline { get; }
    void SetTransmit(bool transmit);
    string Status { set; }
    KnobRadioState KnobState();
    /// <summary>Sposta la frequenza di tanti passi (con il segno).</summary>
    void KnobTune(int steps);
    /// <summary>Passa al passo di sintonia più fine (-1) o più grande (+1).</summary>
    void KnobChangeStep(int direction);
}

public enum KnobEventKind { Hello, Turn, Press, Tap, Beat, Record, Board }

/// <summary>Un messaggio della manopola. <c>Text</c> è la riga di una registrazione dell'encoder.</summary>
public sealed record KnobEvent(KnobEventKind Kind, int Steps = 0, int MillisPerStep = 0, string Version = "", string Text = "");

/// <summary>
/// Le righe scambiate con il firmware (firmware/CrowPanelKnob). Righe ASCII che iniziano con «K1 »; le altre,
/// per esempio i messaggi di avvio del microprocessore, si ignorano.
/// </summary>
public static class KnobProtocol
{
    public const string HelloRequest = "K1 HELLO?";
    public const string RecordRequest = "K1 RECORD";
    /// <summary>Dal firmware 1.3.0 la manopola sa registrare i contatti dell'encoder.</summary>
    public static readonly Version RecordingFirmware = new(1, 3, 0);
    /// <summary>Dal firmware 1.5.0 i testi disegnati dalla manopola cambiano con la lingua del programma («K1 LANG IT|EN»).</summary>
    public static readonly Version LanguageFirmware = new(1, 5, 0);
    public const int ShowFields = 14;

    /// <summary>La riga con la lingua del programma: «K1 LANG IT» o «K1 LANG EN».</summary>
    public static string Language(string language) => language == Localization.L.English ? "K1 LANG EN" : "K1 LANG IT";

    public static KnobEvent? Parse(string line)
    {
        line = (line ?? "").Trim();
        if (!line.StartsWith("K1 ", StringComparison.Ordinal) || line.Length > 120) return null;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (parts.Length > 1 ? parts[1] : "")
        {
            case "HELLO" when parts.Length == 3 && parts[2].StartsWith("fw=", StringComparison.Ordinal):
                var version = parts[2][3..];
                return Version.TryParse(version, out _) ? new KnobEvent(KnobEventKind.Hello, Version: version) : null;
            case "BOARD" when parts.Length == 3 && KnobModels.Find(parts[2]) != null:
                // Dal firmware 1.6.0: il modello della manopola («128» o «146»).
                return new KnobEvent(KnobEventKind.Board, Text: parts[2]);
            case "ENC" when parts.Length == 4:
                return int.TryParse(parts[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var steps) &&
                       int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var millis) &&
                       steps != 0 && Math.Abs(steps) <= 50
                    ? new KnobEvent(KnobEventKind.Turn, steps, millis)
                    : null;
            case "BTN" when parts.Length == 2:
                return new KnobEvent(KnobEventKind.Press);
            case "TAP" when parts.Length == 3 && parts[2] is "L" or "R":
                return new KnobEvent(KnobEventKind.Tap, parts[2] == "L" ? -1 : 1);
            case "BEAT" when parts.Length == 2:
                return new KnobEvent(KnobEventKind.Beat);
            case "RAW" when parts.Length == 4:
                // «<microsecondi> <contatti o passo>» oppure, alla fine, «END <quante righe>».
                var first = parts[2] == "END" || int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out _);
                var second = parts[2] == "END"
                    ? int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    : parts[3] is "00" or "01" or "10" or "11" or "S+" or "S-";
                return first && second ? new KnobEvent(KnobEventKind.Record, Text: parts[2] + " " + parts[3]) : null;
            default:
                return null;
        }
    }

    /// <summary>La riga che dice alla manopola cosa mostrare.</summary>
    public static string Show(KnobRadioState radio, string note)
    {
        var fields = new[]
        {
            radio.Transmitting ? "1" : "0",
            radio.Online ? "1" : "0",
            Plain(radio.Name, 18),
            radio.FrequencyHz.ToString(CultureInfo.InvariantCulture),
            Plain(radio.Mode, 10),
            Plain(radio.Step, 16),
            Percent(radio.SMeter),
            Plain(radio.SMeterText, 12),
            Percent(radio.Power),
            Plain(radio.PowerText, 8),
            Percent(radio.Swr),
            Plain(radio.SwrText, 8),
            radio.SwrHigh ? "1" : "0",
            Plain(note, 26),
        };
        return "K1 SHOW\t" + string.Join('\t', fields);
    }

    private static string Percent(double value) =>
        ((int)Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0, 0, 1) * 100)).ToString(CultureInfo.InvariantCulture);

    /// <summary>Lo schermo della manopola ha solo caratteri ASCII: si tolgono accenti e caratteri speciali.</summary>
    public static string Plain(string text, int maximum)
    {
        var result = new StringBuilder();
        foreach (var c in (text ?? "").Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (c is >= ' ' and <= '~') result.Append(c);
            else if (c is '\t' or '\n' or '\r') result.Append(' ');
            else if (c is '—' or '–') result.Append('-');
            else result.Append('?');
            if (result.Length == maximum) break;
        }
        return result.ToString();
    }

    /// <summary>Sotto questi millisecondi fra uno scatto e il successivo si sta girando in fretta.</summary>
    public const int FastMillis = 30;

    /// <summary>
    /// Passi più rapidi quando si gira veloce (solo se scelto): il moltiplicatore dipende dai millisecondi fra uno
    /// scatto e il successivo (valori stimati, da affinare provando la manopola).
    /// </summary>
    public static int Acceleration(int millisPerStep) =>
        millisPerStep < 15 ? 4 : millisPerStep < FastMillis ? 2 : 1;
}
