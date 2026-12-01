using System.Windows;
using System.Windows.Controls;
using DualRigControl.Localization;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class ScopePanel : UserControl
{
    private static readonly int[] AveragingChoices = { 1, 2, 3, 4, 6, 8 };
    // Valori salvati nelle impostazioni: restano in italiano, si traducono nell'elenco.
    private static readonly string[] PaletteChoices = { L.N("Classico"), L.N("Ambra"), L.N("Verde"), L.N("Grigi") };

    private RadioViewModel? _radio;
    private bool _loading;

    public ScopePanel()
    {
        InitializeComponent();
        AveragingBox.ItemsSource = AveragingChoices;
        PaletteBox.ItemsSource = PaletteChoices;
        DataContextChanged += (_, _) => Attach(DataContext as RadioViewModel);
        Spectrum.TuneRequested += hz => _radio?.TuneFromClick(hz);
        Spectrum.WheelTuned += notches => _radio?.TuneSteps(notches);
        Spectrum.LostMouseCapture += (_, _) =>
        {
            if (_radio != null) _radio.Settings.SpectrumRatio = Spectrum.SpectrumRatio;
        };
    }

    private void Attach(RadioViewModel? radio)
    {
        if (_radio != null) _radio.ScopeLineArrived -= Spectrum.PushLine;
        _radio = radio;
        if (radio == null) return;

        _loading = true;
        var settings = radio.Settings;
        Spectrum.Bands = radio.Profile.Bands;
        Spectrum.SpectrumRatio = settings.SpectrumRatio;
        PeakButton.IsChecked = settings.PeakHold;
        SingleClickButton.IsChecked = settings.SingleClickTunes;
        AveragingBox.SelectedItem = AveragingChoices.Contains(settings.Averaging) ? settings.Averaging : 1;
        PaletteBox.SelectedItem = PaletteChoices.Contains(settings.Palette) ? settings.Palette : PaletteChoices[0];
        _loading = false;
        Apply();

        radio.ScopeLineArrived += Spectrum.PushLine;
        radio.PropertyChanged += (_, e) =>
        {
            // Cambiando ricevitore, collegamento o radio la storia del waterfall non è più valida.
            if (e.PropertyName is nameof(RadioViewModel.ActiveReceiver) or nameof(RadioViewModel.IsOpen)) Spectrum.Clear();
        };
    }

    private void Apply()
    {
        if (_radio == null) return;
        Spectrum.PeakHold = _radio.Settings.PeakHold;
        Spectrum.SingleClickTunes = _radio.Settings.SingleClickTunes;
        Spectrum.Averaging = _radio.Settings.Averaging;
        Spectrum.Palette = _radio.Settings.Palette;
    }

    private void OptionClicked(object sender, RoutedEventArgs e) => Store();

    private void OptionSelected(object sender, SelectionChangedEventArgs e) => Store();

    private void Store()
    {
        if (_loading || _radio == null) return;
        _radio.Settings.PeakHold = PeakButton.IsChecked == true;
        _radio.Settings.SingleClickTunes = SingleClickButton.IsChecked == true;
        if (AveragingBox.SelectedItem is int averaging) _radio.Settings.Averaging = averaging;
        if (PaletteBox.SelectedItem is string palette) _radio.Settings.Palette = palette;
        Apply();
    }
}
