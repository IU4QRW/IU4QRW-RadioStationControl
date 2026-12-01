using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DualRigControl.Controls;

/// <summary>Strumento a barra segmentata con scala.</summary>
public sealed class MeterBar : FrameworkElement
{
    private static DependencyProperty Register<T>(string name, T initial) => DependencyProperty.Register(
        name, typeof(T), typeof(MeterBar), new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), 0.0);
    public static readonly DependencyProperty CaptionProperty = Register(nameof(Caption), "");
    public static readonly DependencyProperty ValueTextProperty = Register(nameof(ValueText), "");
    public static readonly DependencyProperty MarksProperty = Register(nameof(Marks), "");
    public static readonly DependencyProperty RedFromProperty = Register(nameof(RedFrom), 2.0);
    public static readonly DependencyProperty AccentProperty = Register<Brush>(nameof(Accent), Brushes.DeepSkyBlue);

    private static readonly Typeface Face = new("Segoe UI");
    private static readonly Typeface Strong = new(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Brush Muted = Frozen(0x8B, 0x97, 0xA8);
    private static readonly Brush Bright = Frozen(0xE8, 0xED, 0xF4);
    private static readonly Brush Off = Frozen(0x25, 0x2D, 0x39);
    private static readonly Brush Red = Frozen(0xFF, 0x5A, 0x5F);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    public string ValueText { get => (string)GetValue(ValueTextProperty); set => SetValue(ValueTextProperty, value); }
    /// <summary>Tacche "posizione:etichetta" separate da spazi, es. "0.125:1 0.5:9".</summary>
    public string Marks { get => (string)GetValue(MarksProperty); set => SetValue(MarksProperty, value); }
    public double RedFrom { get => (double)GetValue(RedFromProperty); set => SetValue(RedFromProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 260 : availableSize.Width;
        return new Size(width, string.IsNullOrEmpty(Marks) ? 18 : 40);
    }

    private FormattedText Text(string value, double size, Brush brush, Typeface? face = null) =>
        new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face ?? Face, size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var large = !string.IsNullOrEmpty(Marks);
        const double captionWidth = 40;
        var valueWidth = large ? 86.0 : 52.0;
        var barLeft = captionWidth;
        var barWidth = Math.Max(20, ActualWidth - captionWidth - valueWidth);
        var barHeight = large ? 18.0 : 9.0;
        var barTop = large ? 2.0 : (ActualHeight - barHeight) / 2;

        var caption = Text(Caption, large ? 15 : 11, large ? Bright : Muted, Strong);
        dc.DrawText(caption, new Point(0, barTop + (barHeight - caption.Height) / 2));

        var segments = Math.Max(10, (int)(barWidth / (large ? 6 : 5)));
        var pitch = barWidth / segments;
        var value = Math.Clamp(Value, 0, 1);
        for (var i = 0; i < segments; i++)
        {
            var position = (i + 0.5) / segments;
            var lit = position <= value;
            var brush = lit ? position >= RedFrom ? Red : Accent : Off;
            dc.DrawRectangle(brush, null, new Rect(barLeft + i * pitch, barTop, Math.Max(1, pitch - 1.5), barHeight));
        }

        var reading = Text(ValueText, large ? 17 : 11.5, Bright, Strong);
        dc.DrawText(reading, new Point(ActualWidth - reading.Width, barTop + (barHeight - reading.Height) / 2));

        if (!large) return;
        foreach (var mark in Marks.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = mark.Split(':');
            if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var position)) continue;
            var x = barLeft + position * barWidth;
            var red = position > RedFrom + 0.001;
            dc.DrawRectangle(red ? Red : Muted, null, new Rect(x - 0.5, barTop + barHeight + 2, 1, 4));
            var label = Text(parts[1], 10.5, red ? Red : Muted);
            dc.DrawText(label, new Point(Math.Min(x - label.Width / 2, barLeft + barWidth - label.Width), barTop + barHeight + 6));
        }
    }
}
