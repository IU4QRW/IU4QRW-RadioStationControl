using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DualRigControl.Diagnostics;

/// <summary>Opzione --screenshot: disegna la finestra senza prendere il fuoco, salva un PNG ed esce.</summary>
public static class ScreenshotRunner
{
    private const int MinimumFrames = 120;
    private static readonly TimeSpan MinimumTime = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan MaximumTime = TimeSpan.FromSeconds(20);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public static void Prepare(Window window, string path)
    {
        window.ShowActivated = false;
        window.SourceInitialized += (_, _) =>
        {
            // HWND_BOTTOM, senza spostare, ridimensionare o attivare.
            SetWindowPos(new WindowInteropHelper(window).Handle, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        };

        var frames = 0;
        var clock = new Stopwatch();
        EventHandler count = (_, _) => frames++;
        window.ContentRendered += (_, _) =>
        {
            if (clock.IsRunning) return;
            clock.Start();
            CompositionTarget.Rendering += count;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (_, _) =>
            {
                var ready = frames >= MinimumFrames && clock.Elapsed >= MinimumTime;
                if (!ready && clock.Elapsed < MaximumTime) return;
                timer.Stop();
                CompositionTarget.Rendering -= count;
                var code = 0;
                try { Save((FrameworkElement)window.Content, path); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Salvataggio dell'immagine non riuscito: " + ex);
                    code = 1;
                }
                window.Close();
                Application.Current.Shutdown(code);
            };
            timer.Start();
        };
    }

    private static void Save(FrameworkElement root, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(root);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
