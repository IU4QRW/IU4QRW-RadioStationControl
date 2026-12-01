using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DualRigControl.Diagnostics;

/// <summary>
/// Opzione --make-icon cartella: ridisegna l'icona del programma (app.ico e icon.png).
/// Disegno originale: antenna a traliccio, onde radio nei colori delle due schede
/// (arancio IC-9700, azzurro IC-7300MK2) e uno spettro con due segnali.
/// </summary>
public static class IconMaker
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

    public static void Write(string folder)
    {
        Directory.CreateDirectory(folder);
        var images = new List<(int Size, byte[] Data)>();
        foreach (var size in Sizes)
        {
            var bitmap = Render(size);
            // La misura grande va in PNG, le piccole in formato bitmap: così le legge qualunque parte di Windows.
            images.Add((size, size == 256 ? Png(bitmap) : Dib(bitmap)));
        }

        using (var file = File.Create(Path.Combine(folder, "app.ico")))
        using (var writer = new BinaryWriter(file))
        {
            writer.Write((short)0);
            writer.Write((short)1);
            writer.Write((short)images.Count);
            var offset = 6 + 16 * images.Count;
            foreach (var (size, data) in images)
            {
                writer.Write((byte)(size == 256 ? 0 : size));
                writer.Write((byte)(size == 256 ? 0 : size));
                writer.Write((short)0);
                writer.Write((short)1);
                writer.Write((short)32);
                writer.Write(data.Length);
                writer.Write(offset);
                offset += data.Length;
            }
            foreach (var (_, data) in images) writer.Write(data);
        }

        File.WriteAllBytes(Path.Combine(folder, "icon.png"), Png(Render(256)));
    }

    private static Brush Colour(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

    private static Pen Line(Brush brush, double width) => new(brush, width)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round,
    };

    private static BitmapSource Render(int size)
    {
        // Alle misure piccole il disegno si semplifica e si ingrossa, per restare leggibile.
        var small = size <= 24;
        var visual = new DrawingVisual();
        using (var g = visual.RenderOpen())
        {
            g.PushTransform(new ScaleTransform(size / 256.0, size / 256.0));

            var background = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#27344A"), (Color)ColorConverter.ConvertFromString("#0B0E13"), 90);
            g.DrawRoundedRectangle(background, new Pen(Colour("#4A5A78"), small ? 10 : 4), new Rect(5, 5, 246, 246), 54, 54);

            double centre = small ? 100 : 84;
            var radii = small ? new[] { 52.0, 94.0 } : new[] { 42.0, 74.0 };
            var arcWidth = small ? 26.0 : 15.0;
            var mast = small ? 24.0 : 11.0;
            var dot = small ? 22.0 : 15.0;
            double foot = small ? 214 : 186;
            double half = small ? 46 : 40;

            foreach (var radius in radii)
            {
                g.DrawGeometry(null, Line(Colour("#F5A524"), arcWidth), Arc(128, centre, radius, 138, 222));
                g.DrawGeometry(null, Line(Colour("#38BDF8"), arcWidth), Arc(128, centre, radius, -42, 42));
            }

            var white = Colour("#EEF3FA");
            var tower = Line(white, mast);
            g.DrawLine(tower, new Point(128, centre), new Point(128, foot));
            g.DrawLine(tower, new Point(128, centre + 18), new Point(128 - half, foot));
            g.DrawLine(tower, new Point(128, centre + 18), new Point(128 + half, foot));
            if (!small)
            {
                var brace = Line(white, 6);
                g.DrawLine(brace, new Point(112, 137), new Point(144, 137));
                g.DrawLine(brace, new Point(99, 165), new Point(157, 165));
            }
            g.DrawEllipse(white, null, new Point(128, centre), dot, dot);

            if (!small)
            {
                double[] trace =
                {
                    34, 218, 46, 212, 55, 219, 66, 170, 76, 217, 90, 209, 100, 219, 112, 212, 124, 218,
                    138, 213, 150, 219, 162, 210, 174, 218, 188, 182, 200, 217, 210, 211, 222, 218,
                };
                var spectrum = new StreamGeometry();
                using (var path = spectrum.Open())
                {
                    path.BeginFigure(new Point(trace[0], trace[1]), false, false);
                    for (var i = 2; i < trace.Length; i += 2) path.LineTo(new Point(trace[i], trace[i + 1]), true, true);
                }
                g.DrawGeometry(null, Line(Colour("#3DD68C"), 8), spectrum);
            }
            g.Pop();
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    /// <summary>Arco in senso orario; angoli in gradi, 0 = verso destra, 90 = verso il basso.</summary>
    private static Geometry Arc(double x, double y, double radius, double from, double to)
    {
        Point At(double degrees) =>
            new(x + radius * Math.Cos(degrees * Math.PI / 180), y + radius * Math.Sin(degrees * Math.PI / 180));
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(At(from), false, false);
            path.ArcTo(At(to), new Size(radius, radius), 0, to - from > 180, SweepDirection.Clockwise, true, false);
        }
        return geometry;
    }

    private static byte[] Png(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>Immagine a 32 bit come la vuole il formato ICO: righe dal basso, poi la maschera vuota.</summary>
    private static byte[] Dib(BitmapSource bitmap)
    {
        var size = bitmap.PixelWidth;
        var straight = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[size * size * 4];
        straight.CopyPixels(pixels, size * 4, 0);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(40);
        writer.Write(size);
        writer.Write(size * 2);
        writer.Write((short)1);
        writer.Write((short)32);
        for (var i = 0; i < 6; i++) writer.Write(0);
        for (var row = size - 1; row >= 0; row--) writer.Write(pixels, row * size * 4, size * 4);
        writer.Write(new byte[(size + 31) / 32 * 4 * size]);
        writer.Flush();
        return stream.ToArray();
    }
}
