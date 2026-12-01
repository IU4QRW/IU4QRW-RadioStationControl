using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DualRigControl.Geo;

/// <summary>Un punto sulla Terra, in gradi.</summary>
public readonly record struct GeoPoint(double Lat, double Lon);

/// <summary>
/// Uno stato: nome in italiano, punto per l'etichetta, importanza (più piccolo = più grande), contorni e nome
/// in inglese.
/// </summary>
public sealed record Country(string Name, GeoPoint Label, int Rank, IReadOnlyList<GeoPoint[]> Rings, string EnglishName = "")
{
    /// <summary>Il nome nella lingua del programma.</summary>
    public string Shown => Localization.L.IsEnglish && EnglishName.Length > 0 ? EnglishName : Name;
}

/// <summary>
/// I confini degli stati per la mappa del rotore. Dati: Natural Earth, scala 1:50 milioni (pubblico dominio),
/// semplificati e ridotti al centesimo di grado con «--make-map».
/// </summary>
public static class WorldMap
{
    private const string Resource = "mappa/mondo.gz";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("MAP2");
    private static IReadOnlyList<Country>? _countries;

    public static IReadOnlyList<Country> Countries => _countries ??= LoadEmbedded();

    private static IReadOnlyList<Country> LoadEmbedded()
    {
        using var stream = typeof(WorldMap).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidDataException("La mappa non è inclusa nel programma.");
        return Read(stream);
    }

    public static IReadOnlyList<Country> Read(Stream compressed)
    {
        using var reader = new BinaryReader(new GZipStream(compressed, CompressionMode.Decompress), Encoding.UTF8);
        if (!reader.ReadBytes(4).SequenceEqual(Magic)) throw new InvalidDataException("Mappa non riconosciuta.");
        var list = new List<Country>();
        for (var c = reader.ReadInt32(); c > 0; c--)
        {
            var name = reader.ReadString();
            var english = reader.ReadString();
            var label = ReadPoint(reader);
            var rank = reader.ReadByte();
            var rings = new GeoPoint[reader.ReadInt32()][];
            for (var r = 0; r < rings.Length; r++)
            {
                rings[r] = new GeoPoint[reader.ReadInt32()];
                for (var p = 0; p < rings[r].Length; p++) rings[r][p] = ReadPoint(reader);
            }
            list.Add(new Country(name, label, rank, rings, english));
        }
        return list;
    }

    private static GeoPoint ReadPoint(BinaryReader reader)
    {
        var lon = reader.ReadInt16() / 100.0;
        var lat = reader.ReadInt16() / 100.0;
        return new GeoPoint(lat, lon);
    }

    /// <summary>Lo stato in cui cade il punto, o null (mare).</summary>
    public static Country? At(GeoPoint point) => Countries.FirstOrDefault(c => c.Rings.Count(r => Contains(r, point)) % 2 == 1);

    /// <summary>Il punto è dentro il contorno (regola pari/dispari, in gradi).</summary>
    public static bool Contains(GeoPoint[] ring, GeoPoint point)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if (a.Lat > point.Lat != b.Lat > point.Lat &&
                point.Lon < (b.Lon - a.Lon) * (point.Lat - a.Lat) / (b.Lat - a.Lat) + a.Lon)
                inside = !inside;
        }
        return inside;
    }

    // ---------- Preparazione dei dati («--make-map») ----------

    private const double Tolerance = 0.03;

    /// <summary>Trasforma il GeoJSON «admin 0 countries» di Natural Earth nel formato compatto del programma.</summary>
    public static (int Countries, int Points) Build(string geoJson, Stream output)
    {
        using var document = JsonDocument.Parse(geoJson);
        var countries = new List<Country>();
        foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
        {
            var properties = feature.GetProperty("properties");
            var name = Text(properties, "NAME_IT") ?? Text(properties, "NAME") ?? "";
            var english = Text(properties, "NAME_EN") ?? Text(properties, "NAME") ?? "";
            var label = new GeoPoint(Number(properties, "LABEL_Y"), Number(properties, "LABEL_X"));
            var rank = (int)Math.Clamp(Number(properties, "LABELRANK"), 0, 20);
            var geometry = feature.GetProperty("geometry");
            var coordinates = geometry.GetProperty("coordinates");
            var polygons = geometry.GetProperty("type").GetString() == "Polygon"
                ? new[] { coordinates }
                : coordinates.EnumerateArray().ToArray();
            var rings = new List<GeoPoint[]>();
            foreach (var polygon in polygons)
                foreach (var ring in polygon.EnumerateArray())
                {
                    var points = ring.EnumerateArray()
                        .Select(p => new GeoPoint(p[1].GetDouble(), p[0].GetDouble())).ToList();
                    var simple = Simplify(points, Tolerance);
                    if (simple.Count >= 4) rings.Add(simple.ToArray());
                }
            if (rings.Count == 0) continue;
            // Gli isolotti piccolissimi non si vedono: restano solo se lo stato non ha altro.
            var visible = rings.Where(r => Extent(r) >= 0.08).ToList();
            countries.Add(new Country(name, label, rank, visible.Count > 0 ? visible : new List<GeoPoint[]> { rings.MaxBy(Extent)! }, english));
        }

        var total = 0;
        using (var writer = new BinaryWriter(new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true), Encoding.UTF8))
        {
            writer.Write(Magic);
            writer.Write(countries.Count);
            foreach (var country in countries)
            {
                writer.Write(country.Name);
                writer.Write(country.EnglishName);
                WritePoint(writer, country.Label);
                writer.Write((byte)country.Rank);
                writer.Write(country.Rings.Count);
                foreach (var ring in country.Rings)
                {
                    writer.Write(ring.Length);
                    foreach (var point in ring) WritePoint(writer, point);
                    total += ring.Length;
                }
            }
        }
        return (countries.Count, total);
    }

    private static string? Text(JsonElement properties, string name) =>
        properties.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double Number(JsonElement properties, string name) =>
        properties.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;

    private static void WritePoint(BinaryWriter writer, GeoPoint point)
    {
        writer.Write((short)Math.Clamp(Math.Round(point.Lon * 100), -18000, 18000));
        writer.Write((short)Math.Clamp(Math.Round(point.Lat * 100), -9000, 9000));
    }

    private static double Extent(GeoPoint[] ring) =>
        Math.Max(ring.Max(p => p.Lat) - ring.Min(p => p.Lat), ring.Max(p => p.Lon) - ring.Min(p => p.Lon));

    /// <summary>Douglas-Peucker: toglie i punti che spostano il contorno meno della tolleranza.</summary>
    private static List<GeoPoint> Simplify(List<GeoPoint> points, double tolerance)
    {
        if (points.Count < 8) return points;
        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        // Un contorno chiuso si divide anche a metà, altrimenti inizio e fine coincidono.
        var middle = points.Count / 2;
        keep[middle] = true;
        var work = new Stack<(int, int)>();
        work.Push((0, middle));
        work.Push((middle, points.Count - 1));
        while (work.Count > 0)
        {
            var (first, last) = work.Pop();
            double worst = 0;
            var index = -1;
            for (var i = first + 1; i < last; i++)
            {
                var distance = Distance(points[i], points[first], points[last]);
                if (distance > worst) (worst, index) = (distance, i);
            }
            if (index < 0 || worst <= tolerance) continue;
            keep[index] = true;
            work.Push((first, index));
            work.Push((index, last));
        }
        return points.Where((_, i) => keep[i]).ToList();
    }

    private static double Distance(GeoPoint p, GeoPoint a, GeoPoint b)
    {
        double dx = b.Lon - a.Lon, dy = b.Lat - a.Lat;
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(((p.Lon - a.Lon) * dx + (p.Lat - a.Lat) * dy) / length, 0, 1);
        double x = a.Lon + t * dx - p.Lon, y = a.Lat + t * dy - p.Lat;
        return Math.Sqrt(x * x + y * y);
    }
}
