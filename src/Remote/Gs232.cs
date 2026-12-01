using System.Globalization;
using System.Text.RegularExpressions;

namespace DualRigControl.Remote;

/// <summary>
/// Protocollo Yaesu GS-232 per il rotore. Ricavato dal firmware del controller RemoteQTH
/// (ok1hra/IP-rotator): 115200 baud di serie; «C» legge la direzione, «Mxxx» ci va, «R»/«L» ruotano,
/// «S» ferma. Lo stesso controller usa altri caratteri per comandi delicati («O» e «F» tarature,
/// «k» mostra la password web, «noauth» la disattiva): qui si possono generare SOLO i cinque sopra.
/// </summary>
public static class Gs232
{
    public const int DefaultBaudRate = 115200;
    /// <summary>La velocità USB impostata sul controller di questa stazione (letta dalla sua pagina di configurazione).</summary>
    public const int StationBaudRate = 9600;

    public const string ReadPosition = "C\r";
    public const string Clockwise = "R\r";
    public const string CounterClockwise = "L\r";
    public const string Stop = "S\r";

    /// <summary>Va a una direzione 0…359; l'eventuale sovrapposizione la gestisce il controller.</summary>
    public static string GoTo(int degrees) =>
        "M" + (((degrees % 360) + 360) % 360).ToString("D3", CultureInfo.InvariantCulture) + "\r";

    // «+0123» (GS-232A, il formato del controller RemoteQTH) oppure «AZ=123» (GS-232B).
    private static readonly Regex Position = new(@"^\s*(?:\+0(\d{3})(?:\+0\d{3})?|AZ=\s*(\d{1,3})(?:\s*EL=\s*\d{1,3})?)\s*$",
        RegexOptions.CultureInvariant);

    /// <summary>La direzione letta (può superare 360 nella zona di sovrapposizione), o null.</summary>
    public static int? ParsePosition(string line)
    {
        var match = Position.Match(line);
        if (!match.Success) return null;
        var text = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        var degrees = int.Parse(text, CultureInfo.InvariantCulture);
        return degrees <= 540 ? degrees : null;
    }
}
