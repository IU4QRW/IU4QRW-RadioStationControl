using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DualRigControl.Geo;
using DualRigControl.Localization;

namespace DualRigControl.Controls;

/// <summary>
/// Bussola del rotore: lancetta piena = direzione attuale, segno tratteggiato = destinazione. Se si conosce la
/// posizione della stazione, dentro la bussola c'è la mappa azimutale equidistante centrata su di essa: la
/// direzione di ogni punto sullo schermo è la direzione in cui puntare l'antenna. La rotella cambia lo zoom.
/// </summary>
public sealed class Compass : FrameworkElement
{
    /// <summary>I livelli di zoom: il raggio della mappa in chilometri (il primo è il mondo intero).</summary>
    public static readonly double[] Ranges = { Geodesy.HalfWorldKm, 10_000, 6000, 3500, 2000, 1200, 700 };
    /// <summary>Il raggio di partenza del pulsante «Nazione».</summary>
    public const double CountryRange = 1200;

    private static DependencyProperty Register(string name, double initial = double.NaN) => DependencyProperty.Register(
        name, typeof(double), typeof(Compass), new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AzimuthProperty = Register(nameof(Azimuth));
    public static readonly DependencyProperty TargetProperty = Register(nameof(Target));
    public static readonly DependencyProperty ParkProperty = Register(nameof(Park));
    public static readonly DependencyProperty LatitudeProperty = Register(nameof(Latitude));
    public static readonly DependencyProperty LongitudeProperty = Register(nameof(Longitude));
    public static readonly DependencyProperty RangeKmProperty = DependencyProperty.Register(nameof(RangeKm), typeof(double),
        typeof(Compass), new FrameworkPropertyMetadata(Geodesy.HalfWorldKm,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>La posizione di parcheggio, segnata con una «P».</summary>
    public double Park { get => (double)GetValue(ParkProperty); set => SetValue(ParkProperty, value); }
    public double Azimuth { get => (double)GetValue(AzimuthProperty); set => SetValue(AzimuthProperty, value); }
    public double Target { get => (double)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }
    /// <summary>La posizione della stazione; NaN = senza mappa.</summary>
    public double Latitude { get => (double)GetValue(LatitudeProperty); set => SetValue(LatitudeProperty, value); }
    public double Longitude { get => (double)GetValue(LongitudeProperty); set => SetValue(LongitudeProperty, value); }
    public double RangeKm { get => (double)GetValue(RangeKmProperty); set => SetValue(RangeKmProperty, value); }

    public bool HasMap => !double.IsNaN(Latitude) && !double.IsNaN(Longitude);

    /// <summary>Un clic sceglie una direzione (non muove nulla); il doppio clic chiede di andarci.</summary>
    public event Action<int, bool>? DirectionPicked;
    /// <summary>Che cosa c'è sotto il puntatore sulla mappa ("" fuori dalla mappa).</summary>
    public event Action<string>? Pointed;

    private static readonly Typeface Face = new(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Brush Dial = Frozen(0x0A, 0x0F, 0x16);
    private static readonly Brush Muted = Frozen(0x8B, 0x97, 0xA8);
    private static readonly Brush Bright = Frozen(0xE8, 0xED, 0xF4);
    private static readonly Brush Needle = Frozen(0x3D, 0xD6, 0x8C);
    private static readonly Brush Wanted = Frozen(0xF5, 0xA5, 0x24);
    private static readonly Brush Sea = Frozen(0x0B, 0x16, 0x24);
    private static readonly Brush Land = Frozen(0x23, 0x33, 0x45);
    private static readonly Brush Border = Frozen(0x5B, 0x70, 0x8A);
    private static readonly Brush CountryText = Frozen(0xB8, 0xC4, 0xD4);
    private static readonly Brush Halo = Frozen(0x0A, 0x0F, 0x16);

    private DrawingGroup? _map;
    private (double, double, double, double, double) _mapKey;

    public Compass()
    {
        Focusable = false;
        MouseLeave += (_, _) => Pointed?.Invoke("");
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var side = Math.Min(double.IsInfinity(availableSize.Width) ? 330 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 330 : availableSize.Height);
        return new Size(side, side);
    }

    private Point Center => new(ActualWidth / 2, ActualHeight / 2);
    private double Radius => Math.Max(20, Math.Min(ActualWidth, ActualHeight) / 2 - 2);
    /// <summary>Con la mappa la scala in gradi sta fuori, in una corona.</summary>
    private double MapRadius => Math.Max(10, Radius - 26);

    private static Point At(Point center, double radius, double degrees)
    {
        var angle = degrees * Math.PI / 180;
        return new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
    }

    private FormattedText Text(string text, double size, Brush brush) => new(text, CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight, Face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void Label(DrawingContext dc, string text, double size, Brush brush, Point center)
    {
        var formatted = Text(text, size, brush);
        dc.DrawText(formatted, new Point(center.X - formatted.Width / 2, center.Y - formatted.Height / 2));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var center = Center;
        var radius = Radius;
        dc.DrawEllipse(Dial, new Pen(Muted, 1), center, radius, radius);
        var map = HasMap;
        if (map) dc.DrawDrawing(Map(center, MapRadius));

        var outer = radius - 1;
        for (var degrees = 0; degrees < 360; degrees += map ? 5 : 10)
        {
            var major = degrees % 30 == 0;
            var length = map ? major ? 6 : 3 : major ? 10 : 6;
            dc.DrawLine(new Pen(major ? Bright : Muted, major ? 1.5 : 0.8), At(center, outer - length, degrees), At(center, outer, degrees));
        }
        foreach (var (name, degrees) in new[] { ("N", 0), ("E", 90), ("S", 180), (L.T("O"), 270) })
            Label(dc, name, map ? 15 : 17, Bright, At(center, map ? radius - 16 : radius - 24, degrees));
        for (var degrees = 30; degrees < 360; degrees += 30)
            if (degrees % 90 != 0) Label(dc, degrees.ToString(), 11, Muted, At(center, map ? radius - 16 : radius - 23, degrees));

        var inner = map ? MapRadius : radius - 36;
        if (!double.IsNaN(Park))
        {
            var spot = At(center, map ? MapRadius * 0.82 : radius * 0.52, Park);
            dc.DrawEllipse(Dial, new Pen(Muted, 1.5), spot, 11, 11);
            Label(dc, "P", 13, Bright, spot);
        }

        if (!double.IsNaN(Target))
        {
            var pen = new Pen(Wanted, 2) { DashStyle = DashStyles.Dash };
            dc.DrawLine(pen, center, At(center, map ? inner : radius - 38, Target));
            dc.DrawEllipse(Wanted, null, At(center, map ? inner : radius - 4, Target), 5, 5);
        }

        if (!double.IsNaN(Azimuth))
        {
            if (map)
            {
                // Una linea fino al bordo lascia vedere la mappa: è il cerchio massimo verso cui punta l'antenna.
                dc.DrawLine(new Pen(Halo, 5), center, At(center, inner, Azimuth));
                dc.DrawLine(new Pen(Needle, 2.5), center, At(center, inner, Azimuth));
                Triangle(dc, At(center, inner + 2, Azimuth), At(center, inner - 14, Azimuth - 3), At(center, inner - 14, Azimuth + 3));
            }
            else
            {
                var shape = new StreamGeometry();
                using (var path = shape.Open())
                {
                    path.BeginFigure(At(center, radius - 36, Azimuth), true, true);
                    path.LineTo(At(center, 12, Azimuth - 90), true, false);
                    path.LineTo(At(center, 22, Azimuth + 180), true, false);
                    path.LineTo(At(center, 12, Azimuth + 90), true, false);
                }
                dc.DrawGeometry(Needle, null, shape);
            }
        }
        dc.DrawEllipse(Dial, new Pen(Bright, 1.5), center, map ? 4 : 5, map ? 4 : 5);
    }

    private static void Triangle(DrawingContext dc, Point tip, Point left, Point right)
    {
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            path.BeginFigure(tip, true, true);
            path.LineTo(left, true, false);
            path.LineTo(right, true, false);
        }
        dc.DrawGeometry(Needle, null, shape);
    }

    // ---------- Mappa ----------

    /// <summary>Il punto della mappa: distanza proporzionale e direzione vera dalla stazione.</summary>
    public Point Project(GeoPoint point, Point center, double mapRadius)
    {
        var (bearing, distance) = Geodesy.To(new GeoPoint(Latitude, Longitude), point);
        return At(center, distance / RangeKm * mapRadius, bearing);
    }

    private DrawingGroup Map(Point center, double mapRadius)
    {
        var key = (Latitude, Longitude, RangeKm, ActualWidth, ActualHeight);
        if (_map != null && _mapKey == key) return _map;
        var group = new DrawingGroup();
        using (var dc = group.Open()) DrawMap(dc, center, mapRadius);
        group.Freeze();
        (_map, _mapKey) = (group, key);
        return group;
    }

    private void DrawMap(DrawingContext dc, Point center, double mapRadius)
    {
        var station = new GeoPoint(Latitude, Longitude);
        var antipode = new GeoPoint(-Latitude, Longitude > 0 ? Longitude - 180 : Longitude + 180);
        var wholeWorld = RangeKm > Geodesy.HalfWorldKm - 500;
        dc.PushClip(new EllipseGeometry(center, mapRadius, mapRadius));
        dc.DrawEllipse(Sea, null, center, mapRadius, mapRadius);
        var borders = new Pen(Border, 0.7);
        borders.Freeze();
        foreach (var country in WorldMap.Countries)
        {
            var filled = new StreamGeometry { FillRule = FillRule.EvenOdd };
            var outlines = new StreamGeometry();
            using (var fill = filled.Open())
            using (var line = outlines.Open())
                foreach (var ring in country.Rings)
                {
                    // Vicino agli antipodi la proiezione stira i contorni lungo tutto il bordo: quello che li
                    // contiene non si riempie e si disegna senza i tratti lunghi.
                    var torn = wholeWorld && WorldMap.Contains(ring, antipode);
                    var points = new Point[ring.Length];
                    var nearest = double.MaxValue;
                    for (var i = 0; i < ring.Length; i++)
                    {
                        points[i] = Project(ring[i], center, mapRadius);
                        nearest = Math.Min(nearest, (points[i] - center).Length);
                    }
                    if (nearest > mapRadius * 1.5 && !WorldMap.Contains(ring, station)) continue;
                    if (!torn)
                    {
                        fill.BeginFigure(points[0], true, true);
                        fill.PolyLineTo(points, true, false);
                    }
                    line.BeginFigure(points[0], false, false);
                    for (var i = 1; i < points.Length; i++)
                        line.LineTo(points[i], !torn || (points[i] - points[i - 1]).Length < mapRadius / 4, false);
                }
            filled.Freeze();
            outlines.Freeze();
            dc.DrawGeometry(Land, null, filled);
            dc.DrawGeometry(null, borders, outlines);
        }

        // Cerchi di distanza.
        var step = RangeKm > 12_000 ? 5000 : RangeKm > 5000 ? 2500 : RangeKm > 2500 ? 1000 : RangeKm > 900 ? 500 : 200;
        var rings = new Pen(Muted, 0.6) { DashStyle = new DashStyle(new double[] { 2, 4 }, 0) };
        for (var km = step; km < RangeKm * 0.97; km += step)
        {
            var r = km / RangeKm * mapRadius;
            dc.DrawEllipse(null, rings, center, r, r);
            Label(dc, $"{km:N0} km", 9.5, Muted, At(center, r, 135));
        }

        DrawNames(dc, center, mapRadius);
        dc.Pop();
        dc.DrawEllipse(null, new Pen(Muted, 1), center, mapRadius, mapRadius);
        var credit = Text("Natural Earth", 8.5, Muted);
        dc.DrawText(credit, new Point(2, ActualHeight - credit.Height - 1));
    }

    private void DrawNames(DrawingContext dc, Point center, double mapRadius)
    {
        // Da lontano solo gli stati più grandi; ingrandendo compaiono anche gli altri.
        var rank = RangeKm > 15_000 ? 2 : RangeKm > 8000 ? 3 : RangeKm > 5000 ? 4 : RangeKm > 3000 ? 5 : RangeKm > 1500 ? 6 : 20;
        var size = RangeKm > 3000 ? 10 : 12;
        var used = new List<Rect> { new(center.X - 10, center.Y - 10, 20, 20) };
        foreach (var country in WorldMap.Countries.Where(c => c.Rank <= rank).OrderBy(c => c.Rank).ThenBy(c => c.Name, StringComparer.Ordinal))
        {
            var spot = Project(country.Label, center, mapRadius);
            if ((spot - center).Length > mapRadius * 0.93) continue;
            var name = Text(country.Shown, size, CountryText);
            var box = new Rect(spot.X - name.Width / 2, spot.Y - name.Height / 2, name.Width, name.Height);
            if (used.Any(r => r.IntersectsWith(box))) continue;
            used.Add(box);
            var shade = Text(country.Shown, size, Halo);
            foreach (var (dx, dy) in new[] { (1.0, 1.0), (-1.0, -1.0), (1.0, -1.0), (-1.0, 1.0) })
                dc.DrawText(shade, new Point(box.X + dx, box.Y + dy));
            dc.DrawText(name, box.TopLeft);
        }
    }

    /// <summary>Direzione, distanza e stato del punto della mappa, per esempio «62° · 9.870 km · Giappone».</summary>
    public string Describe(Point position)
    {
        if (!HasMap) return "";
        var offset = position - Center;
        var distance = offset.Length / MapRadius * RangeKm;
        if (offset.Length > MapRadius || distance > Geodesy.HalfWorldKm) return "";
        var bearing = (Math.Atan2(offset.X, -offset.Y) * 180 / Math.PI + 360) % 360;
        var place = Geodesy.From(new GeoPoint(Latitude, Longitude), bearing, distance);
        return L.F($"{Math.Round(bearing) % 360:0}° · {distance:N0} km · {WorldMap.At(place)?.Shown ?? L.T("mare")}");
    }

    /// <summary>Un passo di zoom: positivo avvicina.</summary>
    public void Zoom(int steps)
    {
        var index = 0;
        for (var i = 1; i < Ranges.Length; i++)
            if (Math.Abs(Ranges[i] - RangeKm) < Math.Abs(Ranges[index] - RangeKm)) index = i;
        SetCurrentValue(RangeKmProperty, Ranges[Math.Clamp(index + steps, 0, Ranges.Length - 1)]);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!HasMap || e.Delta == 0) return;
        Zoom(Math.Sign(e.Delta));
        Pointed?.Invoke(Describe(e.GetPosition(this)));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (HasMap) Pointed?.Invoke(Describe(e.GetPosition(this)));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        var dx = point.X - ActualWidth / 2;
        var dy = point.Y - ActualHeight / 2;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance < (HasMap ? 6 : 15) || distance > Math.Min(ActualWidth, ActualHeight) / 2) return;
        var degrees = (int)Math.Round(Math.Atan2(dx, -dy) * 180 / Math.PI);
        DirectionPicked?.Invoke((degrees + 360) % 360, e.ClickCount == 2);
        e.Handled = true;
    }
}
