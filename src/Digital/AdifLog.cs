using System.Globalization;
using System.IO;
using System.Text;
using Ft8Decoder;

namespace DualRigControl.Digital;

/// <summary>Il registro dei QSO dei modi digitali, in formato ADIF 3 (si importa in Log4OM e negli altri registri).</summary>
public static class AdifLog
{
    /// <summary>Per le prove: un altro file al posto di quello in Documenti.</summary>
    public static string? PathOverride { get; set; }

    public static string DefaultPath => PathOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "IU4QRW Radio station Control", "Registro QSO digitali.adi");

    private static string Field(string name, string value) =>
        value.Length == 0 ? "" : $"<{name}:{Encoding.UTF8.GetByteCount(value)}>{value} ";

    /// <summary>Una riga ADIF per il QSO. <paramref name="dialHz"/> è la frequenza della radio; l'audio di trasmissione si somma.</summary>
    public static string Format(Ft8QsoLog qso, DigitalMode mode, long dialHz, string stationCall, string stationGrid)
    {
        var rf = dialHz + (long)Math.Round(qso.TxFrequencyHz);
        var text = new StringBuilder();
        text.Append(Field("CALL", qso.DxCall));
        if (mode == DigitalMode.Ft4)
        {
            text.Append(Field("MODE", "MFSK"));
            text.Append(Field("SUBMODE", "FT4"));
        }
        else text.Append(Field("MODE", "FT8"));
        if (DigitalBands.Of(rf) is { } band) text.Append(Field("BAND", band.Adif));
        text.Append(Field("FREQ", (rf / 1_000_000.0).ToString("0.000000", CultureInfo.InvariantCulture)));
        text.Append(Field("QSO_DATE", qso.StartUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
        text.Append(Field("TIME_ON", qso.StartUtc.ToString("HHmmss", CultureInfo.InvariantCulture)));
        text.Append(Field("QSO_DATE_OFF", qso.EndUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
        text.Append(Field("TIME_OFF", qso.EndUtc.ToString("HHmmss", CultureInfo.InvariantCulture)));
        text.Append(Field("RST_SENT", qso.ReportSent.ToString("+00;-00", CultureInfo.InvariantCulture)));
        if (qso.ReportReceived is { } received) text.Append(Field("RST_RCVD", received.ToString("+00;-00", CultureInfo.InvariantCulture)));
        text.Append(Field("GRIDSQUARE", qso.DxGrid ?? ""));
        text.Append(Field("STATION_CALLSIGN", stationCall));
        text.Append(Field("MY_GRIDSQUARE", stationGrid));
        text.Append("<EOR>");
        return text.ToString();
    }

    /// <summary>Aggiunge il QSO al file (creandolo con l'intestazione se manca). Falso se non si riesce a scrivere.</summary>
    public static bool Append(string path, string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var header = File.Exists(path) ? "" : "IU4QRW Radio station Control\r\n<ADIF_VER:5>3.1.4 <PROGRAMID:28>IU4QRW Radio station Control <EOH>\r\n";
            File.AppendAllText(path, header + line + "\r\n", new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
