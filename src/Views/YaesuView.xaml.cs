using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class YaesuView : UserControl
{
    private YaesuViewModel? _model;
    private double _wantedMemoryHeight = 236;
    private const double MinimumContentHeight = 700;

    public YaesuView()
    {
        InitializeComponent();
        // Il colore delle schede FT-991A.
        var accent = new SolidColorBrush(Color.FromRgb(0xC4, 0x9B, 0xFF));
        accent.Freeze();
        Resources["AccentBrush"] = accent;

        DataContextChanged += (_, _) =>
        {
            if (_model != null) _model.ReceiveAudio -= Waterfall.Feed;
            _model = DataContext as YaesuViewModel;
            if (_model == null) return;
            _model.ReceiveAudio += Waterfall.Feed;
            var model = _model;
            model.Confirm = (title, message) => MessageBox.Show(Window.GetWindow(this)!, message, $"{model.Name} — {title}",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible || _model is not { AudioEnabled: true } model) return;
            // Gli elenchi delle schede audio si leggono quando la scheda si vede la prima volta.
            if (model.AudioOutputs.Count == 0) model.RefreshAudioDevices();
            if (model.RadioInputs.Count == 0) model.RefreshRadioAudio();
        };
    }

    // ---------- Altezza delle memorie, comune alle schede radio ----------

    public event Action<double>? MemoryHeightChanged;

    public void ApplyMemoryHeight(double height)
    {
        _wantedMemoryHeight = Math.Clamp(height, 110, 700);
        FitMemoryRow();
    }

    private void ViewResized(object sender, SizeChangedEventArgs e) =>
        Layout.Height = Math.Max(MinimumContentHeight, Scroller.ActualHeight) - Layout.Margin.Top - Layout.Margin.Bottom;

    private void CenterResized(object sender, SizeChangedEventArgs e) => FitMemoryRow();

    private void FitMemoryRow()
    {
        var limit = Center.ActualHeight > 0 ? Math.Max(110, Center.ActualHeight * 0.55) : double.MaxValue;
        MemoryRow.Height = new GridLength(Math.Min(_wantedMemoryHeight, limit));
    }

    private void MemoryResized(object sender, DragCompletedEventArgs e)
    {
        var height = Math.Min(MemoryRow.ActualHeight, Math.Max(110, Center.ActualHeight * 0.55));
        ApplyMemoryHeight(height);
        ((Grid)((GridSplitter)sender).Parent).RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        MemoryHeightChanged?.Invoke(height);
    }

    /// <summary>Per le immagini di controllo: quali schede secondarie mostrare (gli stessi numeri delle Icom).</summary>
    public void ShowTabs(int? bottom, int? side)
    {
        if (side is { } s) Side.SelectedTab = s;
        if (bottom is { } b) Bottom.ShowTab(b);
    }
}
