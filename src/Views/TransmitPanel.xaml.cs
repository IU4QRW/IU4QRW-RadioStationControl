using System.Windows;
using System.Windows.Controls;
using DualRigControl.Localization;

namespace DualRigControl.Views;

public partial class TransmitPanel : UserControl
{
    internal sealed record Timeout(string Label, int Seconds)
    {
        public override string ToString() => Label;
    }

    // Durate del limite di trasmissione (la proposta iniziale è 3 minuti).
    internal static readonly Timeout[] Timeouts =
    {
        new(L.T("3 minuti"), 180), new(L.T("5 minuti"), 300), new(L.T("10 minuti"), 600), new(L.T("20 minuti"), 1200),
        new(L.T("30 minuti"), 1800), new(L.T("mai"), 0),
    };

    public TransmitPanel()
    {
        InitializeComponent();
        TimeoutBox.ItemsSource = Timeouts;
        // L'impostazione è comune alle due radio: si legge dal modello della finestra.
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this)?.DataContext is ViewModels.MainViewModel main)
                TimeoutBox.SelectedItem = Timeouts.FirstOrDefault(t => t.Seconds == main.TxTimeoutSeconds) ?? Timeouts[0];
        };
    }

    public int SelectedTab
    {
        get => Tabs.SelectedIndex;
        set => Tabs.SelectedIndex = value;
    }

    private void TimeoutSelected(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && TimeoutBox.SelectedItem is Timeout timeout &&
            Window.GetWindow(this)?.DataContext is ViewModels.MainViewModel main)
            main.TxTimeoutSeconds = timeout.Seconds;
    }
}
