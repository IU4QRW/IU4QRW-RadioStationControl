using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class BandStrip : UserControl
{
    public BandStrip() => InitializeComponent();

    // Il clic cambia da solo lo stato del pulsante: lo si riallinea a quello della radio.
    // Serve SetCurrentValue: scrivere IsChecked direttamente scollegherebbe il pulsante dalla radio.
    private void KeepSelection(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { DataContext: SelectableItem item } button)
            button.SetCurrentValue(ToggleButton.IsCheckedProperty, item.IsSelected);
    }
}
