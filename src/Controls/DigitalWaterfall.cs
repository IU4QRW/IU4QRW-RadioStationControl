using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DualRigControl.Controls;

/// <summary>
/// Spettro e waterfall dell'audio a 12000 Hz della scheda «Modi digitali», da 0 a 3000 Hz, con i segni della
/// frequenza di ricezione (verde) e di trasmissione (rosso). Il clic sceglie la frequenza di ricezione, Maiusc + clic
/// quella di trasmissione, Ctrl + clic tutte e due (come in WSJT-X). Una riga ogni 0,15 s; contrasto e luminosità
/// si regolano.
/// </summary>
public sealed class DigitalWaterfall : FrameworkElement
{
    private const int SampleRate = 12000;
    private const int FftSize = 4096;
    private const int Hop = 1800;                 // 0,15 s per riga
    public const int MaxHz = 3000;
    private const int Bins = MaxHz * FftSize / SampleRate;
    private const int Rows = 200;
    private const double ScaleHeight = 16;

    private readonly object _gate = new();
    private readonly List<float> _pending = new();
    private readonly double[] _level = new double[Bins];
    private readonly double[] _sorted = new double[Bins];
    private readonly byte[] _pixels = new byte[Bins * Rows * 4];
    private readonly WriteableBitmap _bitmap = new(Bins, Rows, 96, 96, PixelFormats.Bgr32, null);
    private readonly DispatcherTimer _timer;
    private double _floor = -70;
    private bool _hasData;
    private bool _dirty;

    public static readonly DependencyProperty RxHzProperty = DependencyProperty.Register(
        nameof(RxHz), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(1500, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TxHzProperty = DependencyProperty.Register(
        nameof(TxHz), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(1500, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ContrastProperty = DependencyProperty.Register(
        nameof(Contrast), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(65, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BrightnessProperty = DependencyProperty.Register(
        nameof(Brightness), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(50, FrameworkPropertyMetadataOptions.AffectsRender));

    public int RxHz { get => (int)GetValue(RxHzProperty); set => SetValue(RxHzProperty, value); }
    public int TxHz { get => (int)GetValue(TxHzProperty); set => SetValue(TxHzProperty, value); }
    /// <summary>Da 0 a 100: più è alto, più stretta è la gamma di livelli che va dal nero al bianco.</summary>
    public int Contrast { get => (int)GetValue(ContrastProperty); set => SetValue(ContrastProperty, value); }
    /// <summary>Da 0 a 100: più è alto, più si illuminano anche i segnali deboli.</summary>
    public int Brightness { get => (int)GetValue(BrightnessProperty); set => SetValue(BrightnessProperty, value); }

    /// <summary>Si è fatto clic su una frequenza: Hz, scelta della ricezione e della trasmissione.</summary>
    public event Action<int, bool, bool>? FrequencyClicked;

    public DigitalWaterfall()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => Advance();
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        Cursor = Cursors.Cross;
    }

    /// <summary>Si può chiamare da qualsiasi thread (16 bit, 12000 Hz).</summary>
    public void Feed(short[] samples)
    {
        lock (_gate)
        {
            foreach (var s in samples) _pending.Add(s / 32768f);
            // Con la scheda nascosta non si accumula senza fine.
            if (_pending.Count > SampleRate * 4) _pending.RemoveRange(0, _pending.Count - SampleRate * 2);
        }
    }

    private double RangeDb => 55 - Math.Clamp(Contrast, 0, 100) * 0.4;       // 55 dB (poco contrasto) … 15 dB (molto)
    private double OffsetDb => (Math.Clamp(Brightness, 0, 100) - 50) * 0.3;   // ±15 dB

    private void Advance()
    {
        if (!IsVisible) return;
        // Tutte le righe dei campioni arrivati: così il waterfall scorre alla stessa velocità dell'audio.
        var lines = 0;
        while (lines < 8 && NextLine()) lines++;
        if (lines == 0 && !_dirty) return;
        _dirty = false;
        _bitmap.WritePixels(new Int32Rect(0, 0, Bins, Rows), _pixels, Bins * 4, 0);
        InvalidateVisual();
    }

    private bool NextLine()
    {
        float[] block;
        lock (_gate)
        {
            if (_pending.Count < FftSize) return false;
            block = _pending.GetRange(0, FftSize).ToArray();
            _pending.RemoveRange(0, Math.Min(Hop, _pending.Count));
        }
        var data = new Complex[FftSize];
        for (var i = 0; i < FftSize; i++)
            data[i] = block[i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)));
        Transform(data);
        for (var bin = 0; bin < Bins; bin++)
        {
            _level[bin] = 20 * Math.Log10(data[bin].Magnitude / (FftSize / 4.0) + 1e-9);
            _sorted[bin] = _level[bin];
        }
        // Il fondo è il rumore: un percentile basso, che i segnali forti non spostano.
        Array.Sort(_sorted);
        var noise = _sorted[Bins / 4];
        _floor = _hasData ? _floor + (noise - _floor) * 0.08 : noise;
        _hasData = true;

        Buffer.BlockCopy(_pixels, 0, _pixels, Bins * 4, Bins * 4 * (Rows - 1));
        var range = RangeDb;
        var offset = OffsetDb;
        for (var bin = 0; bin < Bins; bin++)
        {
            var v = Math.Clamp((_level[bin] - _floor + 3 + offset) / range, 0, 1);
            var (r, g, b) = Colour(v);
            _pixels[bin * 4] = b;
            _pixels[bin * 4 + 1] = g;
            _pixels[bin * 4 + 2] = r;
        }
        _dirty = true;
        return true;
    }

    private static readonly (double R, double G, double B)[] Stops =
    {
        (0, 0, 14), (8, 24, 140), (0, 140, 230), (50, 225, 150), (255, 232, 40), (255, 90, 20), (255, 255, 255),
    };

    private static (byte, byte, byte) Colour(double v)
    {
        static byte Mix(double a, double b, double t) => (byte)(a + (b - a) * t);
        var position = Math.Pow(v, 0.85) * (Stops.Length - 1);
        var index = Math.Min((int)position, Stops.Length - 2);
        var t = position - index;
        var from = Stops[index];
        var to = Stops[index + 1];
        return (Mix(from.R, to.R, t), Mix(from.G, to.G, t), Mix(from.B, to.B, t));
    }

    private static void Transform(Complex[] data)
    {
        var n = data.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }
        for (var length = 2; length <= n; length <<= 1)
        {
            var step = Complex.FromPolarCoordinates(1, -2 * Math.PI / length);
            for (var start = 0; start < n; start += length)
            {
                var factor = Complex.One;
                for (var k = 0; k < length / 2; k++)
                {
                    var even = data[start + k];
                    var odd = data[start + k + length / 2] * factor;
                    data[start + k] = even + odd;
                    data[start + k + length / 2] = even - odd;
                    factor *= step;
                }
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? 500 : availableSize.Width,
        double.IsInfinity(availableSize.Height) ? 150 : availableSize.Height);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (ActualWidth < 10) return;
        var hz = (int)Math.Round(Math.Clamp(e.GetPosition(this).X / ActualWidth, 0, 1) * MaxHz);
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        FrequencyClicked?.Invoke(hz, ctrl || !shift, ctrl || shift);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight - ScaleHeight;
        if (width < 10 || height < 20) return;
        var spectrumHeight = height * 0.3;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0, 0, 14)), null, new Rect(0, 0, width, height));
        var muted = new SolidColorBrush(Color.FromRgb(0x8B, 0x97, 0xA8));
        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x38, 0x8B, 0x97, 0xA8)), 1);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var hz = 0; hz <= MaxHz; hz += 500)
        {
            var x = hz / (double)MaxHz * width;
            dc.DrawLine(grid, new Point(x, 0), new Point(x, height));
            var text = new FormattedText(hz.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 10, muted, dpi);
            dc.DrawText(text, new Point(Math.Clamp(x - text.Width / 2, 0, width - text.Width), height + 1));
        }
        if (_hasData)
        {
            var range = RangeDb;
            var offset = OffsetDb;
            var line = new StreamGeometry();
            using (var path = line.Open())
            {
                for (var bin = 0; bin < Bins; bin++)
                {
                    var v = Math.Clamp((_level[bin] - _floor + 3 + offset) / range, 0, 1);
                    var point = new Point(bin * width / (Bins - 1), spectrumHeight - 2 - v * (spectrumHeight - 6));
                    if (bin == 0) path.BeginFigure(point, false, false);
                    else path.LineTo(point, true, false);
                }
            }
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)), 1.3), line);
            dc.DrawImage(_bitmap, new Rect(0, spectrumHeight, width, height - spectrumHeight));
        }
        var rx = new Pen(new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C)), 2);
        var tx = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x52)), 2);
        var rxX = Math.Clamp(RxHz, 0, MaxHz) / (double)MaxHz * width;
        var txX = Math.Clamp(TxHz, 0, MaxHz) / (double)MaxHz * width;
        dc.DrawLine(rx, new Point(rxX, 0), new Point(rxX, 12));
        dc.DrawLine(tx, new Point(txX, 0), new Point(txX, 12));
        dc.DrawLine(new Pen(rx.Brush, 1) { DashStyle = DashStyles.Dot }, new Point(rxX, 12), new Point(rxX, height));
        dc.DrawLine(new Pen(tx.Brush, 1) { DashStyle = DashStyles.Dot }, new Point(txX, 12), new Point(txX, height));
    }
}
