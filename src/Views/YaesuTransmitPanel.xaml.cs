using System.Windows;
using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class YaesuTransmitPanel : UserControl
{
    public YaesuTransmitPanel()
    {
        InitializeComponent();
        // Il limite di trasmissione è comune a tutte le radio, come nelle schede Icom.
        TimeoutBox.ItemsSource = TransmitPanel.Timeouts;
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this)?.DataContext is MainViewModel main)
                TimeoutBox.SelectedItem = TransmitPanel.Timeouts.FirstOrDefault(t => t.Seconds == main.TxTimeoutSeconds) ??
                                          TransmitPanel.Timeouts[0];
        };
    }

    public int SelectedTab
    {
        get => Tabs.SelectedIndex;
        set { if (value >= 0 && value < Tabs.Items.Count) Tabs.SelectedIndex = value; }
    }

    private void TimeoutSelected(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && TimeoutBox.SelectedItem is TransmitPanel.Timeout timeout &&
            Window.GetWindow(this)?.DataContext is MainViewModel main)
            main.TxTimeoutSeconds = timeout.Seconds;
    }
}
