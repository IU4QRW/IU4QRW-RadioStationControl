using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class YaesuConnectionBar : UserControl
{
    public YaesuConnectionBar() => InitializeComponent();

    private void PortsOpened(object? sender, EventArgs e)
    {
        // Così compaiono anche le porte appena collegate.
        if (sender is not ComboBox box || DataContext is not YaesuViewModel model) return;
        model.RefreshComPorts();
        box.IsDropDownOpen = true;
    }

    private void RadioAudioOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox box || DataContext is not YaesuViewModel model) return;
        model.RefreshRadioAudio();
        box.IsDropDownOpen = true;
    }
}
