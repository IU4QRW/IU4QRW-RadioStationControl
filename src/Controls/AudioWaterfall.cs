using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DualRigControl.Controls;

/// <summary>
/// Spettro e waterfall dell'audio ricevuto, da 0 a 4 kHz. Non è lo spettro della banda: la FT-991A via USB
/// non lo manda, quindi si vede solo ciò che passa nel filtro del ricevitore.
/// </summary>
public sealed class AudioWaterfall : FrameworkElement
{
    private const int SampleRate = Remote.MuLaw.SampleRate;
    private const int Size_ = 1024;
    private const int Bins = 4000 * Size_ / SampleRate;
    private const int Rows = 160;
    private const double SpectrumShare = 0.34;
    private const double ScaleHeight = 16;

    private readonly object _gate = new();
    private readonly float[] _samples = new float[Size_];
    private int _write;
    private int _fresh;
    private readonly double[] _level = new double[Bins];
    private readonly byte[] _pixels = new byte[Bins * Rows * 4];
    private readonly WriteableBitmap _bitmap = new(Bins, Rows, 96, 96, PixelFormats.Bgr32, null);
    private readonly DispatcherTimer _timer;
    private double _floor = -70;

    public AudioWaterfall()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => Advance();
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    /// <summary>Si può chiamare da qualsiasi thread (PCM 16 kHz, 16 bit, mono).</summary>
    public void Feed(byte[] pcm)
    {
        lock (_gate)
        {
            for (var i = 0; i + 1 < pcm.Length; i += 2)
            {
                _samples[_write] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i)) / 32768f;
                _write = (_write + 1) % Size_;
                _fresh++;
            }
        }
    }

    private void Advance()
    {
        if (!IsVisible) return;
        var data = new Complex[Size_];
        lock (_gate)
        {
            if (_fresh < SampleRate / 40) return;
            _fresh = 0;
            for (var i = 0; i < Size_; i++)
            {
                var window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Size_ - 1));
                data[i] = _samples[(_write + i) % Size_] * window;
            }
        }
        Transform(data);

        var sum = 0.0;
        for (var bin = 0; bin < Bins; bin++)
        {
            _level[bin] = 20 * Math.Log10(data[bin].Magnitude / (Size_ / 4.0) + 1e-9);
            sum += _level[bin];
        }
        // Il fondo segue il rumore medio, lentamente.
        _floor += (Math.Clamp(sum / Bins - 6, -110, -30) - _floor) * 0.05;

        Buffer.BlockCopy(_pixels, 0, _pixels, Bins * 4, Bins * 4 * (Rows - 1));
        for (var bin = 0; bin < Bins; bin++)
        {
            var (r, g, b) = Colour(Math.Clamp((_level[bin] - _floor) / 55, 0, 1));
            _pixels[bin * 4] = b;
            _pixels[bin * 4 + 1] = g;
            _pixels[bin * 4 + 2] = r;
        }
        _bitmap.WritePixels(new Int32Rect(0, 0, Bins, Rows), _pixels, Bins * 4, 0);
        InvalidateVisual();
    }

    private static (byte, byte, byte) Colour(double v)
    {
        static byte Mix(double a, double b, double t) => (byte)(a + (b - a) * t);
        (double R, double G, double B)[] stops = { (6, 10, 20), (16, 50, 120), (30, 150, 190), (240, 200, 60), (255, 250, 235) };
        var position = v * (stops.Length - 1);
        var index = Math.Min((int)position, stops.Length - 2);
        var t = position - index;
        var from = stops[index];
        var to = stops[index + 1];
        return (Mix(from.R, to.R, t), Mix(from.G, to.G, t), Mix(from.B, to.B, t));
    }

    /// <summary>FFT in base 2, sul posto.</summary>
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
        double.IsInfinity(availableSize.Height) ? 240 : availableSize.Height);

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight - ScaleHeight;
        if (width < 10 || height < 20) return;
        var spectrumHeight = height * SpectrumShare;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(6, 10, 20)), null, new Rect(0, 0, width, height));

        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0x8B, 0x97, 0xA8)), 1);
        var muted = new SolidColorBrush(Color.FromRgb(0x8B, 0x97, 0xA8));
        for (var hz = 0; hz <= 4000; hz += 500)
        {
            var x = hz / 4000.0 * width;
            dc.DrawLine(grid, new Point(x, 0), new Point(x, spectrumHeight));
            var text = new FormattedText(hz == 0 ? "0 Hz" : (hz / 1000.0).ToString("0.#", CultureInfo.CurrentCulture) + " k",
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, muted,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(text, new Point(Math.Clamp(x - text.Width / 2, 0, width - text.Width), height + 1));
        }

        var line = new StreamGeometry();
        using (var path = line.Open())
        {
            for (var bin = 0; bin < Bins; bin++)
            {
                var v = Math.Clamp((_level[bin] - _floor) / 60, 0, 1);
                var point = new Point(bin * width / (Bins - 1), spectrumHeight - 2 - v * (spectrumHeight - 6));
                if (bin == 0) path.BeginFigure(point, false, false);
                else path.LineTo(point, true, false);
            }
        }
        if (_level.Any(v => v != 0)) dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(0xC4, 0x9B, 0xFF)), 1.2), line);
        dc.DrawImage(_bitmap, new Rect(0, spectrumHeight, width, height - spectrumHeight));
    }
}
