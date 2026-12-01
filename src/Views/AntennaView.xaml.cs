using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DualRigControl.ViewModels;
using DualRigControl.Localization;

namespace DualRigControl.Views;

public partial class AntennaView : UserControl
{
    public AntennaView()
    {
        InitializeComponent();
        // Il colore della scheda antenna.
        var accent = new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C));
        accent.Freeze();
        Resources["AccentBrush"] = accent;
        DataContextChanged += (_, _) =>
        {
            if (DataContext is AntennaViewModel antenna)
                antenna.Confirm = (title, message) =>
                    MessageBox.Show(Window.GetWindow(this)!, message, L.F($"Antenna — {title}"),
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        };
    }

    private void PortsOpened(object? sender, EventArgs e)
    {
        // Così compaiono anche le porte appena collegate.
        if (sender is ComboBox box && DataContext is AntennaViewModel antenna)
        {
            antenna.RefreshPorts();
            box.IsDropDownOpen = true;
        }
    }
}
