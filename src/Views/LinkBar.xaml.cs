using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class LinkBar : UserControl
{
    public LinkBar() => InitializeComponent();

    private void PortsOpened(object? sender, EventArgs e)
    {
        // Così compaiono anche le porte appena collegate.
        if (sender is not ComboBox box || DataContext is not LinkedDeviceViewModel model) return;
        model.RefreshComPorts();
        box.IsDropDownOpen = true;
    }
}
