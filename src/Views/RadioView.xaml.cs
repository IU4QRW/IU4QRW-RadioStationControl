using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class RadioView : UserControl
{
    public RadioView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as RadioViewModel);
    }

    public int MemoryTab { set => Memories.SelectedTab = value; }
    public int SideTab { set => Transmit.SelectedTab = value; }

    public event Action<double>? MemoryHeightChanged;

    private void Attach(RadioViewModel? radio)
    {
        if (radio == null) return;

        // Ogni radio ha il suo colore: si capisce subito su quale si sta lavorando.
        var accent = new SolidColorBrush(AccentOf(radio));
        accent.Freeze();
        Resources["AccentBrush"] = accent;

        radio.Confirm = (title, message) =>
            MessageBox.Show(Window.GetWindow(this)!, message, $"{radio.Name} — {title}",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    public static Color AccentOf(RadioViewModel radio) => radio.Profile.Id switch
    {
        "ic9700" => Color.FromRgb(0xF5, 0xA5, 0x24),
        "ic7300" => Color.FromRgb(0x38, 0xBD, 0xF8),
        "ic705" => Color.FromRgb(0xA7, 0x8B, 0xFA),
        "ic7760" => Color.FromRgb(0xF4, 0x72, 0xB6),
        _ => Color.FromRgb(0x2D, 0xD4, 0xBF),
    };

    private double _wantedMemoryHeight = 236;

    public void ApplyMemoryHeight(double height)
    {
        _wantedMemoryHeight = Math.Clamp(height, 110, 700);
        FitMemoryRow();
    }

    private const double MinimumContentHeight = 700;

    private void ViewResized(object sender, SizeChangedEventArgs e) =>
        Layout.Height = Math.Max(MinimumContentHeight, Scroller.ActualHeight) - Layout.Margin.Top - Layout.Margin.Bottom;

    private void CenterResized(object sender, SizeChangedEventArgs e) => FitMemoryRow();

    // Nelle finestre basse le memorie si stringono per lasciare spazio al waterfall.
    private void FitMemoryRow()
    {
        var limit = Center.ActualHeight > 0 ? Math.Max(110, Center.ActualHeight * 0.45) : double.MaxValue;
        MemoryRow.Height = new GridLength(Math.Min(_wantedMemoryHeight, limit));
    }

    private void MemoryResized(object sender, DragCompletedEventArgs e)
    {
        // Il divisore lascia le righe in proporzione: la memoria torna a un'altezza fissa.
        var height = Math.Min(MemoryRow.ActualHeight, Math.Max(110, Center.ActualHeight * 0.45));
        ApplyMemoryHeight(height);
        ((Grid)((GridSplitter)sender).Parent).RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        MemoryHeightChanged?.Invoke(height);
    }
}
