using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Media;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class DigitalModesView : UserControl
{
    private DigitalModesViewModel? _model;

    public DigitalModesView()
    {
        InitializeComponent();
        // Il colore della scheda dei modi digitali.
        var accent = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
        accent.Freeze();
        Resources["AccentBrush"] = accent;
        Waterfall.FrequencyClicked += (hz, rx, tx) => _model?.SetFrequencies(hz, rx, tx);
        DataContextChanged += (_, _) =>
        {
            if (_model != null) _model.Spectrum -= OnSpectrum;
            _model = DataContext as DigitalModesViewModel;
            if (_model == null) return;
            _model.Spectrum += OnSpectrum;
            _model.Confirm = (title, message) => System.Windows.Window.GetWindow(this) is { } owner
                ? System.Windows.MessageBox.Show(owner, message, title, System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.Yes) == System.Windows.MessageBoxResult.Yes
                : System.Windows.MessageBox.Show(message, title, System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.Yes) == System.Windows.MessageBoxResult.Yes;
            Follow(_model.BandActivity, BandGrid);
            Follow(_model.RxFrequency, RxGrid);
        };
    }

    private void OnSpectrum(short[] samples) => Waterfall.Feed(samples);

    /// <summary>Con Invio il valore scritto vale subito, senza aspettare che il campo perda il fuoco.</summary>
    private void CommitOnEnter(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

    /// <summary>Con un messaggio nuovo la lista scorre fino in fondo.</summary>
    private static void Follow(INotifyCollectionChanged rows, DataGrid grid) =>
        rows.CollectionChanged += (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems is not { Count: > 0 }) return;
            // Dopo che la tabella ha elaborato la modifica: farlo subito la lascia incoerente con l'elenco.
            grid.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                if (grid.Items.Count > 0) grid.ScrollIntoView(grid.Items[^1]);
            });
        };

    private void BandDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => _model?.Answer(BandGrid.SelectedItem as DecodeRow);

    private void RxDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => _model?.Answer(RxGrid.SelectedItem as DecodeRow);
}
