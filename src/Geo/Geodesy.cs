using System.Globalization;
using System.Text.RegularExpressions;

namespace DualRigControl.Geo;

/// <summary>Distanze e direzioni sulla Terra (sfera), proiezione azimutale equidistante e locator Maidenhead.</summary>
public static class Geodesy
{
    public const double EarthRadiusKm = 6371.0;
    /// <summary>Mezza circonferenza: il raggio della mappa del mondo intero.</summary>
    public const double HalfWorldKm = Math.PI * EarthRadiusKm;

    private static double Rad(double degrees) => degrees * Math.PI / 180;
    private static double Deg(double radians) => radians * 180 / Math.PI;

    /// <summary>Direzione iniziale (0…360, nord = 0) e distanza in km lungo il cerchio massimo.</summary>
    public static (double Bearing, double DistanceKm) To(GeoPoint from, GeoPoint to)
    {
        double lat1 = Rad(from.Lat), lat2 = Rad(to.Lat), dLon = Rad(to.Lon - from.Lon);
        var cosC = Math.Clamp(Math.Sin(lat1) * Math.Sin(lat2) + Math.Cos(lat1) * Math.Cos(lat2) * Math.Cos(dLon), -1, 1);
        var bearing = Math.Atan2(Math.Sin(dLon) * Math.Cos(lat2),
            Math.Cos(lat1) * Math.Sin(lat2) - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(dLon));
        return ((Deg(bearing) + 360) % 360, Math.Acos(cosC) * EarthRadiusKm);
    }

    /// <summary>Il punto a quella distanza e direzione (l'inverso di <see cref="To"/>).</summary>
    public static GeoPoint From(GeoPoint from, double bearing, double distanceKm)
    {
        double lat1 = Rad(from.Lat), lon1 = Rad(from.Lon), c = distanceKm / EarthRadiusKm, az = Rad(bearing);
        var lat = Math.Asin(Math.Clamp(Math.Sin(lat1) * Math.Cos(c) + Math.Cos(lat1) * Math.Sin(c) * Math.Cos(az), -1, 1));
        var lon = lon1 + Math.Atan2(Math.Sin(az) * Math.Sin(c) * Math.Cos(lat1), Math.Cos(c) - Math.Sin(lat1) * Math.Sin(lat));
        return new GeoPoint(Deg(lat), (Deg(lon) + 540) % 360 - 180);
    }

    /// <summary>
    /// La posizione della stazione: un locator (per esempio JN61 o JN61fv) o «latitudine, longitudine» in
    /// gradi (per esempio 41.9, 12.5; con «;» si può usare la virgola decimale). Null se non si capisce.
    /// </summary>
    public static GeoPoint? ParsePosition(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return null;
        if (FromLocator(text) is { } locator) return locator;
        string[] parts;
        if (text.Contains(';')) parts = text.Split(';').Select(p => p.Trim().Replace(',', '.')).ToArray();
        else parts = Regex.Split(text, @"[,\s]+(?=[+-]?\d)").Select(p => p.Trim().TrimEnd(',')).ToArray();
        if (parts.Length != 2 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
            Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return null;
        return new GeoPoint(lat, lon);
    }

    /// <summary>Il centro del riquadro di un locator Maidenhead di 4, 6 o 8 caratteri.</summary>
    public static GeoPoint? FromLocator(string locator)
    {
        var text = (locator ?? "").Trim().ToUpperInvariant();
        if (!Regex.IsMatch(text, @"^[A-R]{2}\d{2}([A-X]{2}(\d{2})?)?$")) return null;
        var lon = (text[0] - 'A') * 20.0 - 180 + (text[2] - '0') * 2.0;
        var lat = (text[1] - 'A') * 10.0 - 90 + (text[3] - '0') * 1.0;
        double width = 2, height = 1;
        if (text.Length >= 6)
        {
            width /= 24;
            height /= 24;
            lon += (text[4] - 'A') * width;
            lat += (text[5] - 'A') * height;
        }
        if (text.Length == 8)
        {
            width /= 10;
            height /= 10;
            lon += (text[6] - '0') * width;
            lat += (text[7] - '0') * height;
        }
        return new GeoPoint(lat + height / 2, lon + width / 2);
    }
}
