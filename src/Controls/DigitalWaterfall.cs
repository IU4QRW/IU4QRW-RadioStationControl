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
    private DateTime _fedAtUtc = DateTime.UtcNow;     // quando è arrivato l'ultimo blocco di audio
    private long _periodIndex = -1;
    private int _markRows;
    private const int MarkThickness = 2;               // righe del waterfall (0,15 s ciascuna) della linea di cambio periodo

    // «Fast Graph» (MSK144): finestre di 512 campioni ogni 32 ms, 128 righe di frequenza (23 Hz l'una, 0–3000 Hz), 30 s per pannello.
    private const int FastFft = 512, FastHop = 384, FastBins = 128, FastCols = 938, FastSeconds = 30;
    private readonly byte[][] _fastPixels = { new byte[FastCols * FastBins * 4], new byte[FastCols * FastBins * 4] };
    private readonly WriteableBitmap[] _fastBitmaps =
    {
        new(FastCols, FastBins, 96, 96, PixelFormats.Bgr32, null), new(FastCols, FastBins, 96, 96, PixelFormats.Bgr32, null),
    };
    private readonly float[][] _fastTrace = { new float[FastCols], new float[FastCols] };   // 0..1, -1 = ancora niente
    private readonly DateTime[] _fastStart = new DateTime[2];                             // 0 = pannello in corso, 1 = quello di prima
    private long _fastPanel = long.MinValue;
    private int _fastLastCol = -1;
    private double _fastFloor;
    private bool _fastHasData;

    private void ResetForMode()
    {
        lock (_gate) _pending.Clear();
        _hasData = false;
        _periodIndex = -1;
        _markRows = 0;
        _fastPanel = long.MinValue;
        _fastLastCol = -1;
        _fastHasData = false;
        Array.Clear(_pixels);
        foreach (var pixels in _fastPixels) Array.Clear(pixels);
        foreach (var trace in _fastTrace) Array.Fill(trace, -1f);
        _dirty = true;
        InvalidateVisual();
    }

    public static readonly DependencyProperty RxHzProperty = DependencyProperty.Register(
        nameof(RxHz), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(1500, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TxHzProperty = DependencyProperty.Register(
        nameof(TxHz), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(1500, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ContrastProperty = DependencyProperty.Register(
        nameof(Contrast), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(65, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BrightnessProperty = DependencyProperty.Register(
        nameof(Brightness), typeof(int), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(50, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PeriodSecondsProperty = DependencyProperty.Register(
        nameof(PeriodSeconds), typeof(double), typeof(DigitalWaterfall), new FrameworkPropertyMetadata(15.0));

    /// <summary>Durata del periodo (15 s per FT8, 7,5 s per FT4): a ogni cambio una riga orizzontale attraversa il waterfall.</summary>
    public double PeriodSeconds { get => (double)GetValue(PeriodSecondsProperty); set => SetValue(PeriodSecondsProperty, value); }

    public static readonly DependencyProperty FastModeProperty = DependencyProperty.Register(
        nameof(FastMode), typeof(bool), typeof(DigitalWaterfall),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((DigitalWaterfall)d).ResetForMode()));

    /// <summary>
    /// Il «Fast Graph» di WSJT-X per il MSK144: il tempo corre in orizzontale (30 s per pannello, dal secondo 0 o 30 dell'ora
    /// UTC), la frequenza in verticale, e sotto ogni pannello la potenza nel tempo in verde. Il pannello in corso sta in
    /// alto, quello di prima sotto.
    /// </summary>
    public bool FastMode { get => (bool)GetValue(FastModeProperty); set => SetValue(FastModeProperty, value); }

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
        foreach (var trace in _fastTrace) Array.Fill(trace, -1f);
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        Cursor = Cursors.Cross;
    }

    /// <summary>Si può chiamare da qualsiasi thread (16 bit, 12000 Hz).</summary>
    public void Feed(short[] samples)
    {
        lock (_gate)
        {
            foreach (var s in samples) _pending.Add(s / 32768f);
            _fedAtUtc = DateTime.UtcNow;
            // Con la scheda nascosta non si accumula senza fine.
            if (_pending.Count > SampleRate * 4) _pending.RemoveRange(0, _pending.Count - SampleRate * 2);
        }
    }

    private double RangeDb => 55 - Math.Clamp(Contrast, 0, 100) * 0.4;       // 55 dB (poco contrasto) … 15 dB (molto)
    private double OffsetDb => (Math.Clamp(Brightness, 0, 100) - 50) * 0.3;   // ±15 dB

    private void Advance()
    {
        if (!IsVisible) return;
        if (FastMode)
        {
            var columns = 0;
            while (columns < 64 && NextFastColumn()) columns++;
            if (columns == 0 && !_dirty) return;
            _dirty = false;
            for (var panel = 0; panel < 2; panel++)
                _fastBitmaps[panel].WritePixels(new Int32Rect(0, 0, FastCols, FastBins), _fastPixels[panel], FastCols * 4, 0);
            InvalidateVisual();
            return;
        }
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
        DateTime rowUtc;
        lock (_gate)
        {
            if (_pending.Count < FftSize) return false;
            block = _pending.GetRange(0, FftSize).ToArray();
            // L'ora della riga: la fine della sua finestra di audio, contando a ritroso dall'arrivo dell'ultimo blocco.
            rowUtc = _fedAtUtc.AddSeconds(-(_pending.Count - FftSize) / (double)SampleRate);
            _pending.RemoveRange(0, Math.Min(Hop, _pending.Count));
        }
        var period = Math.Max(1, PeriodSeconds);
        var index = (long)Math.Floor((rowUtc - DateTime.UnixEpoch).TotalSeconds / period);
        if (_periodIndex >= 0 && index != _periodIndex) _markRows = MarkThickness;
        _periodIndex = index;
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
        if (_markRows > 0)
        {
            // La linea del cambio di periodo: chiara e piena, si legge su qualunque colore.
            _markRows--;
            for (var bin = 0; bin < Bins; bin++)
            {
                _pixels[bin * 4] = 0xFF;
                _pixels[bin * 4 + 1] = 0xE8;
                _pixels[bin * 4 + 2] = 0xB0;
            }
        }
        _dirty = true;
        return true;
    }

    /// <summary>Una colonna del Fast Graph: 512 campioni ogni 32 ms, messa nel pannello dei 30 s UTC a cui appartiene.</summary>
    private bool NextFastColumn()
    {
        float[] block;
        DateTime endUtc;
        lock (_gate)
        {
            if (_pending.Count < FastFft) return false;
            block = _pending.GetRange(0, FastFft).ToArray();
            endUtc = _fedAtUtc.AddSeconds(-(_pending.Count - FastFft) / (double)SampleRate);
            _pending.RemoveRange(0, Math.Min(FastHop, _pending.Count));
        }
        var seconds = (endUtc.AddSeconds(-FastFft / 2.0 / SampleRate) - DateTime.UnixEpoch).TotalSeconds;
        var panel = (long)Math.Floor(seconds / FastSeconds);
        var column = Math.Clamp((int)((seconds - panel * FastSeconds) / FastSeconds * FastCols), 0, FastCols - 1);
        if (panel != _fastPanel)
        {
            if (_fastPanel != long.MinValue && panel == _fastPanel + 1)
            {
                // Il pannello finito scende, quello nuovo parte vuoto.
                (_fastPixels[0], _fastPixels[1]) = (_fastPixels[1], _fastPixels[0]);
                (_fastTrace[0], _fastTrace[1]) = (_fastTrace[1], _fastTrace[0]);
                _fastStart[1] = _fastStart[0];
            }
            else
            {
                Array.Clear(_fastPixels[1]);
                Array.Fill(_fastTrace[1], -1f);
                _fastStart[1] = default;
            }
            Array.Clear(_fastPixels[0]);
            Array.Fill(_fastTrace[0], -1f);
            _fastStart[0] = DateTime.UnixEpoch.AddSeconds(panel * FastSeconds);
            _fastPanel = panel;
            _fastLastCol = -1;
        }

        var data = new Complex[FastFft];
        for (var i = 0; i < FastFft; i++)
            data[i] = block[i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FastFft - 1)));
        Transform(data);
        var level = new double[FastBins];
        var sorted = new double[FastBins];
        double power = 0;
        for (var bin = 0; bin < FastBins; bin++)
        {
            var magnitude = data[bin].Magnitude / (FastFft / 4.0);
            level[bin] = 20 * Math.Log10(magnitude + 1e-9);
            sorted[bin] = level[bin];
            power += magnitude * magnitude;
        }
        Array.Sort(sorted);
        var noise = sorted[FastBins / 4];
        // Un ping dura pochi millisecondi: il fondo segue il rumore lentamente.
        _fastFloor = _fastHasData ? _fastFloor + (noise - _fastFloor) * 0.02 : noise;
        _fastHasData = true;
        var trace = (float)Math.Clamp((10 * Math.Log10(power / FastBins + 1e-18) - _fastFloor + 3) / 30, 0, 1);

        var range = RangeDb;
        var offset = OffsetDb;
        var pixels = _fastPixels[0];
        // Le colonne saltate (audio mancante o colonna più larga di un passo) prendono lo stesso colore.
        for (var c = _fastLastCol >= 0 && column > _fastLastCol ? _fastLastCol + 1 : column; c <= column; c++)
        {
            for (var bin = 0; bin < FastBins; bin++)
            {
                var v = Math.Clamp((level[bin] - _fastFloor + 3 + offset) / range, 0, 1);
                var (r, g, b) = Colour(v);
                var index = ((FastBins - 1 - bin) * FastCols + c) * 4;
                pixels[index] = b;
                pixels[index + 1] = g;
                pixels[index + 2] = r;
            }
            _fastTrace[0][c] = trace;
        }
        _fastLastCol = column;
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
        int hz;
        if (FastMode)
        {
            // Nel Fast Graph la frequenza è l'altezza dentro il pannello (in alto 3000 Hz, in basso 0).
            var panelHeight = Math.Max(1, (ActualHeight - ScaleHeight) / 2);
            var imageHeight = panelHeight * 0.74;
            var inside = e.GetPosition(this).Y % panelHeight;
            hz = (int)Math.Round((1 - Math.Clamp(inside / imageHeight, 0, 1)) * MaxHz);
        }
        else hz = (int)Math.Round(Math.Clamp(e.GetPosition(this).X / ActualWidth, 0, 1) * MaxHz);
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        FrequencyClicked?.Invoke(hz, ctrl || !shift, ctrl || shift);
    }

    /// <summary>Il Fast Graph: due pannelli da 30 s uno sopra l'altro, ognuno con lo spettro nel tempo e la potenza in verde sotto.</summary>
    private void RenderFast(DrawingContext dc, double width, double height)
    {
        var panelHeight = height / 2;
        var imageHeight = panelHeight * 0.74;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0, 0, 14)), null, new Rect(0, 0, width, height));
        var muted = new SolidColorBrush(Color.FromRgb(0x8B, 0x97, 0xA8));
        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x38, 0x8B, 0x97, 0xA8)), 1);
        var green = new Pen(new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C)), 1.2);
        var separator = new Pen(new SolidColorBrush(Color.FromRgb(0xE8, 0xED, 0xF4)), 1);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var rxY = (1 - Math.Clamp(RxHz, 0, MaxHz) / (double)MaxHz) * (imageHeight - 1);
        for (var panel = 0; panel < 2; panel++)
        {
            var top = panel * panelHeight;
            if (_fastStart[panel] != default)
            {
                dc.DrawImage(_fastBitmaps[panel], new Rect(0, top, width, imageHeight));
                var trace = _fastTrace[panel];
                var traceTop = top + imageHeight + 3;
                var traceHeight = panelHeight - imageHeight - 6;
                var line = new StreamGeometry();
                using (var path = line.Open())
                {
                    var started = false;
                    for (var c = 0; c < FastCols; c++)
                    {
                        if (trace[c] < 0) { started = false; continue; }
                        var point = new Point(c * width / (FastCols - 1), traceTop + traceHeight * (1 - trace[c]));
                        if (!started) { path.BeginFigure(point, false, false); started = true; }
                        else path.LineTo(point, true, false);
                    }
                }
                dc.DrawGeometry(null, green, line);
                var label = new FormattedText(_fastStart[panel].ToString("HH:mm:ss", CultureInfo.InvariantCulture), CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface("Consolas"), 11, Brushes.White, dpi);
                // A destra dei numeri RX e TX, che stanno in alto a sinistra sopra il waterfall.
                dc.DrawText(label, new Point(Math.Min(132, Math.Max(4, width - label.Width - 4)), top + panelHeight - label.Height - 1));
            }
            // La frequenza di ricezione: una riga orizzontale su ogni pannello.
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C)), 1) { DashStyle = DashStyles.Dot },
                new Point(0, top + rxY), new Point(width, top + rxY));
            for (var second = 5; second < FastSeconds; second += 5)
            {
                var x = second / (double)FastSeconds * width;
                dc.DrawLine(grid, new Point(x, top), new Point(x, top + imageHeight));
            }
            if (panel == 1) dc.DrawLine(separator, new Point(0, top), new Point(width, top));
        }
        for (var second = 0; second <= FastSeconds; second += 5)
        {
            var x = second / (double)FastSeconds * width;
            var text = new FormattedText(second.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 10, muted, dpi);
            dc.DrawText(text, new Point(Math.Clamp(x - text.Width / 2, 0, width - text.Width), height + 1));
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight - ScaleHeight;
        if (width < 10 || height < 20) return;
        if (FastMode)
        {
            RenderFast(dc, width, height);
            return;
        }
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
