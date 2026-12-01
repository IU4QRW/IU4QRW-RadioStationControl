using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Localization;
using DualRigControl.Storage;
using DualRigControl.ViewModels;
using DualRigControl.Views;

namespace DualRigControl.Diagnostics;

/// <summary>
/// I comandi comuni devono stare negli stessi punti in tutte le schede radio: si disegnano le barre in memoria,
/// senza finestre, e si confrontano le posizioni.
/// </summary>
public static partial class SelfTest
{
    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var deeper in Visuals<T>(child)) yield return deeper;
        }
    }

    private static double TextWidth(Control control, string text) => new FormattedText(text,
        System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        new Typeface(control.FontFamily, control.FontStyle, control.FontWeight, control.FontStretch),
        control.FontSize, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace;

    /// <summary>Posizione e misure dei comandi comuni, e l'altezza della barra.</summary>
    private static (Dictionary<string, Rect> Places, double Height) MeasureBar(FrameworkElement bar, object model, double width)
    {
        bar.DataContext = model;
        // Due giri: il primo applica i collegamenti, il secondo ridispone ciò che è comparso o scomparso.
        for (var pass = 0; pass < 2; pass++)
        {
            bar.InvalidateMeasure();
            bar.Measure(new Size(width, double.PositiveInfinity));
            bar.Arrange(new Rect(0, 0, width, bar.DesiredSize.Height));
            bar.UpdateLayout();
            bar.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }
        Rect Place(FrameworkElement element) =>
            element.TransformToAncestor(bar).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var places = new Dictionary<string, Rect>();
        // Le scritte sullo schermo sono nella lingua in uso; i nomi nella prova restano quelli italiani.
        var wanted = new[] { "Collega", "Accendi", "Spegni", "Auto", "?", "Muto", "Prova" }.ToDictionary(n => L.T(n), n => n);
        var linking = new[] { L.T("Collega"), L.T("Scollega"), L.T("Annulla") };
        foreach (var button in Visuals<ButtonBase>(bar))
        {
            if (button.Content is not string content) continue;
            var name = button is Button { Command: not null } && linking.Contains(content) ? "Collega"
                : wanted.GetValueOrDefault(content);
            if (name != null) places[name] = Place(button);
            if (name != null && TextWidth(button, content) > button.ActualWidth - 4) places["scritta tagliata: " + content] = default;
        }
        if (Visuals<AudioBar>(bar).FirstOrDefault() is { } audio)
        {
            var index = 0;
            foreach (var box in Visuals<ComboBox>(audio)) places[$"elenco audio {++index}"] = Place(box);
            index = 0;
            foreach (var slider in Visuals<Slider>(audio)) places[$"cursore audio {++index}"] = Place(slider);
        }
        return (places, bar.ActualHeight);
    }

    private static void TestAlignment(Dispatcher dispatcher)
    {
        Report.AppendLine("Comandi comuni nella stessa posizione in tutte le schede radio");
        var app = new AppSettings { Devices = new() };
        using var lan = new RadioViewModel(RadioProfile.Ic9700(),
            new RadioSettings { Port = RadioViewModel.LanPort, NetHost = "192.168.1.50" }, app, dispatcher) { AudioEnabled = false };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, app.Devices);
        device.Yaesu!.Link = LinkKind.Station;
        using var remote = new YaesuViewModel(device, app, dispatcher) { AudioEnabled = false };

        foreach (var width in new double[] { 1480, 1244 })
        {
            var icom = MeasureBar(new ConnectionBar(), lan, width);
            var yaesu = MeasureBar(new YaesuConnectionBar(), remote, width);
            var names = new[]
            {
                "Collega", "Accendi", "Spegni", "Auto", "?", "Muto", "Prova",
                "elenco audio 1", "elenco audio 2", "cursore audio 1", "cursore audio 2",
            };
            var different = names.Where(n => !icom.Places.TryGetValue(n, out var a) || !yaesu.Places.TryGetValue(n, out var b) ||
                                             Math.Abs(a.X - b.X) > 0.6 || Math.Abs(a.Y - b.Y) > 0.6 ||
                                             Math.Abs(a.Width - b.Width) > 0.6 || Math.Abs(a.Height - b.Height) > 0.6).ToList();
            Check(different.Count == 0, $"Icom in rete e FT-991A remota a {width:0} punti: collegamento e audio coincidono" +
                                        (different.Count > 0 ? " (diversi: " + string.Join(", ", different) + ")" : ""));
            var cut = icom.Places.Keys.Concat(yaesu.Places.Keys).Where(k => k.StartsWith("scritta tagliata", StringComparison.Ordinal))
                .Distinct().ToList();
            Check(cut.Count == 0, $"scritte intere nei pulsanti comuni a {width:0} punti" +
                                  (cut.Count > 0 ? " (" + string.Join(", ", cut) + ")" : ""));
            Check(Math.Abs(icom.Height - yaesu.Height) < 0.6,
                $"barre alte uguali, quindi anche ciò che sta sotto ({icom.Height:0.#} e {yaesu.Height:0.#})");
        }
    }
}
