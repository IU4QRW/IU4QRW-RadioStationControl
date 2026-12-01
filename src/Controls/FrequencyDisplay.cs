using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DualRigControl.Controls;

/// <summary>Display di frequenza: la rotella sopra una cifra cambia quella cifra.</summary>
public sealed class FrequencyDisplay : FrameworkElement
{
    public static readonly DependencyProperty FrequencyProperty = DependencyProperty.Register(
        nameof(Frequency), typeof(long), typeof(FrequencyDisplay),
        new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(FrequencyDisplay),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(FrequencyDisplay),
        new FrameworkPropertyMetadata(Brushes.DeepSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Typeface Face = new(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);

    private readonly List<(Rect Area, long Place)> _digits = new();
    private int _hover = -1;
    private int _wheelRemainder;

    public long Frequency
    {
        get => (long)GetValue(FrequencyProperty);
        set => SetValue(FrequencyProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    /// <summary>Richiesta di cambiare la frequenza di una quantità in Hz.</summary>
    public event Action<long>? StepRequested;

    public event Action? EntryRequested;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 430 : Math.Min(430, availableSize.Width);
        return new Size(width, 66);
    }

    private FormattedText Text(string value, double size, Brush brush) =>
        new(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        _digits.Clear();

        // 10 cifre: GHz | MHz (3) . kHz (3) . Hz (3). Gli zeri iniziali non si disegnano.
        var text = Math.Max(0, Frequency).ToString("D10", CultureInfo.InvariantCulture);
        var first = 0;
        while (first < 3 && text[first] == '0') first++;

        const double bigSize = 56, smallSize = 42;
        var bigCell = Text("0", bigSize, Foreground).Width * 1.04;
        var smallCell = Text("0", smallSize, Foreground).Width * 1.06;
        var dot = bigCell * 0.5;
        var total = (7 - first) * bigCell + 3 * smallCell + (first == 0 ? 3 : 2) * dot;
        var scale = Math.Min(1.0, Math.Min(ActualWidth / total, ActualHeight / 64));

        dc.PushTransform(new ScaleTransform(scale, scale));
        var baseline = 54.0;
        var x = 0.0;

        for (var i = first; i < 10; i++)
        {
            var small = i >= 7;
            var size = small ? smallSize : bigSize;
            var cell = small ? smallCell : bigCell;
            var brush = small ? Accent : Foreground;
            var glyph = Text(text[i].ToString(), size, brush);
            dc.DrawText(glyph, new Point(x + (cell - glyph.Width) / 2, baseline - glyph.Baseline));

            var place = (long)Math.Pow(10, 9 - i);
            var area = new Rect(x * scale, 0, cell * scale, ActualHeight);
            if (_hover == _digits.Count)
                dc.DrawRoundedRectangle(Accent, null, new Rect(x + 3, baseline + 5, cell - 6, 3), 1.5, 1.5);
            _digits.Add((area, place));
            x += cell;

            if (i is 0 or 3 or 6)
            {
                var separator = Text(".", bigSize, Foreground);
                dc.DrawText(separator, new Point(x + (dot - separator.Width) / 2, baseline - separator.Baseline));
                x += dot;
            }
        }
        dc.Pop();
    }

    private int HitDigit(Point p)
    {
        for (var i = 0; i < _digits.Count; i++)
            if (_digits[i].Area.Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hit = HitDigit(e.GetPosition(this));
        if (hit == _hover) return;
        _hover = hit;
        Cursor = hit >= 0 ? Cursors.SizeNS : Cursors.Arrow;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var hit = HitDigit(e.GetPosition(this));
        if (hit < 0) return;
        e.Handled = true;
        _wheelRemainder += e.Delta;
        var notches = _wheelRemainder / 120;
        if (notches == 0) return;
        _wheelRemainder -= notches * 120;
        StepRequested?.Invoke(notches * _digits[hit].Place);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        EntryRequested?.Invoke();
        e.Handled = true;
    }
}
