namespace DualRigControl.Civ;

/// <summary>Conversioni da valore grezzo (0…255) a unità leggibili.</summary>
public static class Scales
{
    private static double Interpolate(int raw, params (int Raw, double Value)[] points)
    {
        if (raw <= points[0].Raw) return points[0].Value;
        for (var i = 1; i < points.Length; i++)
        {
            if (raw > points[i].Raw) continue;
            var (r0, v0) = points[i - 1];
            var (r1, v1) = points[i];
            return v0 + (v1 - v0) * (raw - r0) / (r1 - r0);
        }
        return points[^1].Value;
    }

    // S-meter: 0 = S0, 120 = S9, 241 = S9+60 dB.
    public static string SMeterText(int raw)
    {
        if (raw <= 120) return $"S{(int)Math.Round(raw * 9 / 120.0)}";
        return $"S9+{(int)Math.Round((raw - 120) * 60 / 121.0)} dB";
    }

    public static double SMeterPosition(int raw) => Math.Clamp(raw / 241.0, 0, 1);

    public static double PowerPercent(int raw) => Interpolate(raw, (0, 0), (143, 50), (213, 100), (255, 120));

    public static double Swr(int raw) => Interpolate(raw, (0, 1.0), (48, 1.5), (80, 2.0), (120, 3.0), (255, 6.0));

    public static double AlcPercent(int raw) => Math.Clamp(raw * 100 / 120.0, 0, 100);

    public static double CompDb(int raw) => Interpolate(raw, (0, 0), (130, 15), (241, 30));

    public static double Volts(int raw) => Interpolate(raw, (0, 0), (13, 10), (241, 16));

    public static double Amps(int raw) => Interpolate(raw, (0, 0), (97, 10), (146, 15), (241, 25));

    public static double CwPitchHz(int raw) => 300 + raw * 600 / 255.0;

    public static double KeySpeedWpm(int raw) => 6 + raw * 42 / 255.0;

    public static double BreakInDots(int raw) => 2 + raw * 11 / 255.0;

    private static readonly string[] AgcSsb = { "OFF", "0,1", "0,2", "0,3", "0,5", "0,8", "1,2", "1,6", "2,0", "2,5", "3,0", "4,0", "5,0", "6,0" };
    private static readonly string[] AgcAm = { "OFF", "0,3", "0,5", "0,8", "1,2", "1,6", "2,0", "2,5", "3,0", "4,0", "5,0", "6,0", "7,0", "8,0" };

    public static string AgcTime(int index, string mode)
    {
        var table = mode == "AM" ? AgcAm : AgcSsb;
        var text = table[Math.Clamp(index, 0, table.Length - 1)];
        return text == "OFF" ? text : text + " s";
    }

    /// <summary>Larghezza del filtro in Hz per l'indice del comando 1A 03.</summary>
    public static int FilterWidthHz(int index, string mode)
    {
        if (mode == "AM") return 200 * (index + 1);
        return index <= 9 ? 50 * (index + 1) : 600 + 100 * (index - 10);
    }

    public static int FilterWidthMaximum(string mode) => mode switch
    {
        "AM" => 49,
        "RTTY" or "RTTY-R" => 31,
        _ => 40,
    };

    /// <summary>Larghezza tipica di FIL1/2/3 quando la radio non l'ha ancora comunicata.</summary>
    public static int DefaultFilterHz(string mode, int filter) => mode switch
    {
        "CW" or "CW-R" => filter switch { 1 => 1200, 2 => 500, _ => 250 },
        "RTTY" or "RTTY-R" => filter switch { 1 => 2400, 2 => 500, _ => 250 },
        "AM" => filter switch { 1 => 9000, 2 => 6000, _ => 3000 },
        "FM" or "DV" => filter switch { 1 => 15000, 2 => 10000, _ => 7000 },
        "DD" => 130_000,
        _ => filter switch { 1 => 3000, 2 => 2400, _ => 1800 },
    };

    public static string FormatFrequency(long hz) =>
        hz >= 1_000_000_000
            ? $"{hz / 1_000_000_000}.{hz / 1_000_000 % 1000:000}.{hz / 1000 % 1000:000}.{hz % 1000:000}"
            : $"{hz / 1_000_000}.{hz / 1000 % 1000:000}.{hz % 1000:000}";
}
