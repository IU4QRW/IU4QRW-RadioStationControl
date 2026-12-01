using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.Controls;

/// <summary>Spettro in alto, scala delle frequenze, waterfall in basso.</summary>
public sealed class SpectrumDisplay : FrameworkElement
{
    private const int Columns = ScopeAssembler.PointCount;
    private const int Rows = 520;
    private const double RowHeight = 1.6;
    private const double AxisHeight = 22;

    private static DependencyProperty Register<T>(string name, T initial, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(SpectrumDisplay),
            new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender, changed));

    public static readonly DependencyProperty FrequencyProperty = Register(nameof(Frequency), 0L);
    public static readonly DependencyProperty PassbandLowProperty = Register(nameof(PassbandLow), 100.0);
    public static readonly DependencyProperty PassbandHighProperty = Register(nameof(PassbandHigh), 2500.0);
    public static readonly DependencyProperty PeakHoldProperty = Register(nameof(PeakHold), false,
        (d, _) => ((SpectrumDisplay)d).ResetPeaks());
    public static readonly DependencyProperty AveragingProperty = Register(nameof(Averaging), 1);
    public static readonly DependencyProperty PaletteProperty = Register(nameof(Palette), "Classico",
        (d, _) => ((SpectrumDisplay)d).BuildPalette());
    public static readonly DependencyProperty SpectrumRatioProperty = DependencyProperty.Register(
        nameof(SpectrumRatio), typeof(double), typeof(SpectrumDisplay),
        new FrameworkPropertyMetadata(0.36, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty SingleClickTunesProperty = Register(nameof(SingleClickTunes), false);
    public static readonly DependencyProperty AccentProperty = Register<Brush>(nameof(Accent), Brushes.DeepSkyBlue);

    public long Frequency { get => (long)GetValue(FrequencyProperty); set => SetValue(FrequencyProperty, value); }
    public double PassbandLow { get => (double)GetValue(PassbandLowProperty); set => SetValue(PassbandLowProperty, value); }
    public double PassbandHigh { get => (double)GetValue(PassbandHighProperty); set => SetValue(PassbandHighProperty, value); }
    public bool PeakHold { get => (bool)GetValue(PeakHoldProperty); set => SetValue(PeakHoldProperty, value); }
    public int Averaging { get => (int)GetValue(AveragingProperty); set => SetValue(AveragingProperty, value); }
    public string Palette { get => (string)GetValue(PaletteProperty); set => SetValue(PaletteProperty, value); }
    public double SpectrumRatio { get => (double)GetValue(SpectrumRatioProperty); set => SetValue(SpectrumRatioProperty, value); }
    public bool SingleClickTunes { get => (bool)GetValue(SingleClickTunesProperty); set => SetValue(SingleClickTunesProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    public IReadOnlyList<BandDef> Bands { get; set; } = Array.Empty<BandDef>();

    public event Action<long>? TuneRequested;
    public event Action<int>? WheelTuned;

    private readonly WriteableBitmap _bitmap = new(Columns, Rows, 96, 96, PixelFormats.Bgr32, null);
    private readonly int[] _pixels = new int[Columns * Rows];
    private readonly double[] _trace = new double[Columns];
    private readonly double[] _peaks = new double[Columns];
    private readonly int[] _palette = new int[ScopeAssembler.MaxAmplitude + 1];
    private long _start;
    private long _end;
    private bool _hasData;
    private bool _outOfRange;
    private Point? _mouse;
    private bool _draggingSplit;
    private int _wheelRemainder;

    // Colori del grafico dello spettro.
    private static readonly Brush Background = Solid(0xFF, 0x08, 0x0C, 0x12);
    private static readonly Brush AxisBackground = Solid(0xFF, 0x12, 0x18, 0x22);
    private static readonly Brush AxisText = Solid(0xFF, 0x9A, 0xA8, 0xBA);
    private static readonly Brush TraceFill = Solid(0x55, 0x80, 0x80, 0x80);
    private static readonly Brush PassbandFill = Solid(0x48, 0x80, 0x80, 0x80);
    private static readonly Brush LabelBackground = Solid(0xE0, 0x1C, 0x25, 0x33);
    private static readonly Pen GridPen = Frozen(new Pen(Solid(0x50, 0x00, 0x80, 0x00), 1));
    private static readonly Pen TracePen = Frozen(new Pen(Solid(0xF0, 0xFF, 0xFF, 0xFF), 1.1));
    private static readonly Pen PeakPen = Frozen(new Pen(Solid(0xFF, 0x46, 0x82, 0xB4), 1.2));
    private static readonly Pen MarkerPen = Frozen(new Pen(Solid(0xFF, 0xFF, 0x00, 0x00), 1.4));
    private static readonly Pen EdgePen = Frozen(new Pen(Solid(0xC0, 0xFF, 0x00, 0x00), 2) { DashStyle = DashStyles.Dash });
    private static readonly Pen CursorPen = Frozen(new Pen(Solid(0xC0, 0xFF, 0xD7, 0x00), 1));
    private static readonly Typeface Face = new("Segoe UI");

    private static Brush Solid(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen Frozen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }

    public SpectrumDisplay()
    {
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        BuildPalette();
        Clear();
    }

    public void Clear()
    {
        _hasData = false;
        Array.Clear(_trace);
        Array.Clear(_peaks);
        Array.Fill(_pixels, _palette[0]);
        Upload();
        InvalidateVisual();
    }

    private void ResetPeaks()
    {
        Array.Clear(_peaks);
        InvalidateVisual();
    }

    private void BuildPalette()
    {
        (double At, byte R, byte G, byte B)[] stops = Palette switch
        {
            "Ambra" => new (double, byte, byte, byte)[] { (0, 8, 6, 4), (0.18, 22, 14, 6), (0.45, 140, 72, 8), (0.7, 245, 158, 20), (1, 255, 244, 200) },
            "Verde" => new (double, byte, byte, byte)[] { (0, 3, 10, 6), (0.18, 6, 26, 14), (0.45, 12, 110, 52), (0.7, 60, 210, 90), (1, 224, 255, 214) },
            "Grigi" => new (double, byte, byte, byte)[] { (0, 6, 7, 9), (0.18, 20, 23, 28), (0.5, 105, 112, 124), (1, 255, 255, 255) },
            _ => new (double, byte, byte, byte)[]
            {
                (0, 5, 8, 24), (0.17, 10, 20, 62), (0.30, 14, 62, 150), (0.45, 0, 160, 190),
                (0.58, 80, 210, 90), (0.72, 245, 220, 40), (0.86, 245, 90, 30), (1, 255, 230, 230),
            },
        };
        for (var i = 0; i < _palette.Length; i++)
        {
            var t = i / (double)(_palette.Length - 1);
            var upper = 1;
            while (upper < stops.Length - 1 && stops[upper].At < t) upper++;
            var a = stops[upper - 1];
            var b = stops[upper];
            var f = Math.Clamp((t - a.At) / (b.At - a.At), 0, 1);
            var r = (int)(a.R + (b.R - a.R) * f);
            var g = (int)(a.G + (b.G - a.G) * f);
            var bl = (int)(a.B + (b.B - a.B) * f);
            _palette[i] = (r << 16) | (g << 8) | bl;
        }
        InvalidateVisual();
    }

    private void Upload() => _bitmap.WritePixels(new Int32Rect(0, 0, Columns, Rows), _pixels, Columns * 4, 0);

    /// <summary>Quando cambia l'intervallo, la storia del waterfall viene riallineata alle nuove frequenze.</summary>
    private void Realign(long start, long end)
    {
        var oldStep = (_end - _start) / (double)(Columns - 1);
        var newStep = (end - start) / (double)(Columns - 1);
        var map = new int[Columns];
        for (var x = 0; x < Columns; x++)
        {
            var old = (int)Math.Round((start + x * newStep - _start) / oldStep);
            map[x] = old is >= 0 and < Columns ? old : -1;
        }
        var row = new int[Columns];
        for (var y = 0; y < Rows; y++)
        {
            Array.Copy(_pixels, y * Columns, row, 0, Columns);
            for (var x = 0; x < Columns; x++)
                _pixels[y * Columns + x] = map[x] < 0 ? _palette[0] : row[map[x]];
        }
        var trace = (double[])_trace.Clone();
        for (var x = 0; x < Columns; x++) _trace[x] = map[x] < 0 ? 0 : trace[map[x]];
        Array.Clear(_peaks);
    }

    public void PushLine(ScopeLine line)
    {
        _outOfRange = line.OutOfRange;
        if (line.OutOfRange || line.Points.Length == 0)
        {
            InvalidateVisual();
            return;
        }

        if (_hasData && (line.StartHz != _start || line.EndHz != _end)) Realign(line.StartHz, line.EndHz);
        _start = line.StartHz;
        _end = line.EndHz;

        Array.Copy(_pixels, 0, _pixels, Columns, Columns * (Rows - 1));
        var weight = 1.0 / Math.Clamp(Averaging, 1, 16);
        for (var x = 0; x < Columns; x++)
        {
            var index = (int)((long)x * (line.Points.Length - 1) / (Columns - 1));
            var value = Math.Min((int)line.Points[index], ScopeAssembler.MaxAmplitude);
            _pixels[x] = _palette[value];
            _trace[x] = _hasData ? _trace[x] + (value - _trace[x]) * weight : value;
            _peaks[x] = Math.Max(_peaks[x], _trace[x]);
        }
        _hasData = true;
        Upload();
        InvalidateVisual();
    }

    private double SpectrumHeight => Math.Round(Math.Clamp(SpectrumRatio, 0.15, 0.8) * Math.Max(0, ActualHeight - AxisHeight));

    private double XOf(long hz) => (hz - _start) * ActualWidth / Math.Max(1.0, _end - _start);

    private long FrequencyAt(double x) => _start + (long)((_end - _start) * Math.Clamp(x / Math.Max(1, ActualWidth), 0, 1));

    private FormattedText Text(string value, double size, Brush brush) =>
        new(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static long NiceStep(double range, double width)
    {
        var target = range / Math.Max(2, width / 100);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1, target))));
        foreach (var factor in new[] { 1.0, 2, 2.5, 5, 10 })
            if (magnitude * factor >= target) return (long)Math.Max(1, magnitude * factor);
        return (long)(magnitude * 10);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        dc.DrawRectangle(Background, null, new Rect(0, 0, width, height));
        if (width < 10 || height < 60) return;

        var top = SpectrumHeight;
        var waterfallTop = top + AxisHeight;

        for (var i = 1; i < 5; i++)
        {
            var y = Math.Round(top * i / 5) + 0.5;
            dc.DrawLine(GridPen, new Point(0, y), new Point(width, y));
        }
        dc.DrawRectangle(AxisBackground, null, new Rect(0, top, width, AxisHeight));

        if (!_hasData || _end <= _start)
        {
            var waiting = Text(L.T("In attesa dei dati dello scope…"), 14, AxisText);
            dc.DrawText(waiting, new Point((width - waiting.Width) / 2, top / 2 - waiting.Height / 2));
            return;
        }

        // Ogni riga ha altezza fissa: la velocità di scorrimento non cambia ridimensionando la finestra.
        dc.PushClip(new RectangleGeometry(new Rect(0, waterfallTop, width, Math.Max(0, height - waterfallTop))));
        dc.DrawImage(_bitmap, new Rect(0, waterfallTop, width, Math.Max(Rows * RowHeight, height - waterfallTop)));
        dc.Pop();

        // Scala delle frequenze
        var step = NiceStep(_end - _start, width);
        for (var hz = (_start / step + 1) * step; hz < _end; hz += step)
        {
            var x = Math.Round(XOf(hz)) + 0.5;
            dc.DrawLine(GridPen, new Point(x, 0), new Point(x, top));
            var label = Text((hz / 1_000_000.0).ToString(step < 1000 ? "0.0000" : "0.000", CultureInfo.InvariantCulture), 11, AxisText);
            if (x - label.Width / 2 > 2 && x + label.Width / 2 < width - 2)
                dc.DrawText(label, new Point(x - label.Width / 2, top + (AxisHeight - label.Height) / 2));
        }

        // Spettro
        var trace = Curve(_trace, width, top, true);
        dc.DrawGeometry(TraceFill, null, trace);
        dc.DrawGeometry(null, TracePen, Curve(_trace, width, top, false));
        if (PeakHold) dc.DrawGeometry(null, PeakPen, Curve(_peaks, width, top, false));

        // Banda passante e marcatore del VFO
        var left = XOf(Frequency + (long)PassbandLow);
        var right = XOf(Frequency + (long)PassbandHigh);
        if (right > 0 && left < width)
        {
            var from = Math.Clamp(left, 0, width);
            var to = Math.Clamp(right, 0, width);
            dc.DrawRectangle(PassbandFill, null, new Rect(from, 0, Math.Max(2, to - from), top));
        }
        var marker = XOf(Frequency);
        if (marker >= 0 && marker <= width)
        {
            dc.DrawLine(MarkerPen, new Point(marker, 0), new Point(marker, top));
            dc.PushOpacity(0.55);
            dc.DrawLine(MarkerPen, new Point(marker, waterfallTop), new Point(marker, height));
            dc.Pop();
        }

        // Limiti di banda
        foreach (var band in Bands)
        {
            foreach (var edge in new[] { band.Low, band.High })
            {
                if (edge <= _start || edge >= _end) continue;
                var x = XOf(edge);
                dc.DrawLine(EdgePen, new Point(x, 0), new Point(x, top));
            }
        }

        if (_outOfRange)
        {
            var warning = Text(L.T("Fuori dall'intervallo dello scope"), 14, Brushes.Orange);
            dc.DrawText(warning, new Point((width - warning.Width) / 2, 8));
        }

        if (_mouse is { } p && !_draggingSplit && Math.Abs(p.Y - (top + AxisHeight / 2)) > AxisHeight / 2)
        {
            dc.DrawLine(CursorPen, new Point(p.X, 0), new Point(p.X, height));
            var hz = FrequencyAt(p.X);
            var label = Text(Scales.FormatFrequency(hz), 12.5, Brushes.White);
            var x = p.X + 10 + label.Width + 10 > width ? p.X - label.Width - 18 : p.X + 10;
            var y = Math.Clamp(p.Y - 26, 2, height - 24);
            dc.DrawRoundedRectangle(LabelBackground, null, new Rect(x, y, label.Width + 12, label.Height + 4), 4, 4);
            dc.DrawText(label, new Point(x + 6, y + 2));
        }
    }

    private static StreamGeometry Curve(double[] values, double width, double height, bool filled)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            Point At(int i) => new(i * width / (Columns - 1),
                height - 2 - Math.Clamp(values[i] / ScopeAssembler.MaxAmplitude, 0, 1) * (height - 6));

            context.BeginFigure(filled ? new Point(0, height) : At(0), filled, filled);
            for (var i = filled ? 0 : 1; i < Columns; i++) context.LineTo(At(i), true, false);
            if (filled) context.LineTo(new Point(width, height), true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private bool OnAxis(Point p) => p.Y >= SpectrumHeight && p.Y <= SpectrumHeight + AxisHeight;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_draggingSplit)
            SpectrumRatio = Math.Clamp((p.Y - AxisHeight / 2) / Math.Max(1, ActualHeight - AxisHeight), 0.15, 0.8);
        _mouse = p;
        Cursor = OnAxis(p) || _draggingSplit ? Cursors.SizeNS : Cursors.Cross;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _mouse = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        if (OnAxis(p))
        {
            _draggingSplit = true;
            CaptureMouse();
        }
        else if (_hasData && (SingleClickTunes || e.ClickCount == 2))
        {
            TuneRequested?.Invoke(FrequencyAt(p.X));
        }
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_draggingSplit) return;
        _draggingSplit = false;
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) => _draggingSplit = false;

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        _wheelRemainder += e.Delta;
        var notches = _wheelRemainder / 120;
        if (notches == 0) return;
        _wheelRemainder -= notches * 120;
        WheelTuned?.Invoke(notches);
    }
}
