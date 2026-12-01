using System.Reflection;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DualRigControl.ViewModels;
using DualRigControl.Views;

namespace DualRigControl.Diagnostics;

/// <summary>Prove sui pulsanti veri della finestra: dopo un clic deve restare acceso solo quello scelto.</summary>
public static partial class SelfTest
{
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var inner in Descendants<T>(child)) yield return inner;
        }
    }

    /// <summary>Lo stesso percorso di un clic del mouse: cambio di stato, evento Click e poi il comando.</summary>
    private static void Press(ButtonBase button) =>
        typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(button, null);

    private static async Task TestSelectionButtons(RadioViewModel radio)
    {
        Report.AppendLine($"Pulsanti di scelta ({radio.Profile.Name})");
        var strip = new BandStrip { DataContext = radio };
        // Una finestra mai mostrata non serve: basta disporre il controllo perché crei i pulsanti.
        void Arrange()
        {
            strip.Measure(new Size(1600, 200));
            strip.Arrange(new Rect(0, 0, 1600, 200));
            strip.UpdateLayout();
        }
        Arrange();
        await Task.Delay(100);
        Arrange();

        var buttons = Descendants<ToggleButton>(strip).Where(b => b.DataContext is SelectableItem).ToList();
        List<ToggleButton> Group(System.Collections.IEnumerable items)
        {
            var wanted = items.Cast<object>().ToHashSet();
            return buttons.Where(b => wanted.Contains(b.DataContext)).ToList();
        }
        string Lit(List<ToggleButton> group) =>
            string.Join("+", group.Where(b => b.IsChecked == true).Select(b => ((SelectableItem)b.DataContext).Label));

        var filters = Group(radio.FilterItems);
        Check(filters.Count == 3, "tre pulsanti filtro");
        if (filters.Count != 3) return;
        var sequence = new List<string>();
        var right = true;
        foreach (var index in new[] { 0, 1, 2, 0, 0, 2, 1 })
        {
            Press(filters[index]);
            await Task.Delay(120);
            sequence.Add(Lit(filters));
            right &= Lit(filters) == $"FIL{index + 1}" && radio.Filter == index + 1;
        }
        Check(right, "filtri: resta acceso solo quello scelto (" + string.Join(", ", sequence) + ")");

        foreach (var (name, group) in new[] { ("modi", Group(radio.ModeItems)), ("bande", Group(radio.BandItems)) })
        {
            var ok = group.Count > 2;
            var seen = new List<string>();
            foreach (var index in new[] { 0, 1, 2, 2, 0 })
            {
                if (!ok) break;
                Press(group[index]);
                await Task.Delay(150);
                var label = ((SelectableItem)group[index].DataContext).Label;
                seen.Add(Lit(group));
                ok &= Lit(group) == label;
            }
            Check(ok, $"{name}: resta acceso solo quello scelto (" + string.Join(", ", seen) + ")");
        }

        // Anche quando il valore cambia dalla radio (non da un clic) i pulsanti devono seguirlo.
        radio.SetMode(((Civ.ModeDef)radio.ModeItems[1].Value).Code, 3);
        await Task.Delay(150);
        Check(Lit(filters) == "FIL3", "filtri: seguono la radio anche dopo i clic (" + Lit(filters) + ")");
    }
}
