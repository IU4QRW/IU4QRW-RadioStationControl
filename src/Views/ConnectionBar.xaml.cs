using System.Windows;
using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class ConnectionBar : UserControl
{
    private bool _loading;

    public ConnectionBar()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            // La casella della password non si può collegare direttamente: si riempie qui.
            _loading = true;
            Password.Password = (DataContext as RadioViewModel)?.GetNetPassword() ?? "";
            _loading = false;
        };
    }

    // Aprendo l'elenco si rileggono le porte: un cavo appena collegato compare subito.
    private void PortsOpened(object? sender, EventArgs e) => (DataContext as RadioViewModel)?.RefreshPorts();

    // Aprendo l'elenco delle schede audio si rileggono: una radio appena collegata compare subito.
    private void RadioAudioOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox box || DataContext is not RadioViewModel model) return;
        model.RefreshRadioAudio();
        box.IsDropDownOpen = true;
    }

    private void NetworkLogClicked(object sender, RoutedEventArgs e) => (DataContext as RadioViewModel)?.OpenNetworkLog();

    private void PasswordEdited(object sender, RoutedEventArgs e)
    {
        if (!_loading && DataContext is RadioViewModel radio) radio.SetNetPassword(Password.Password);
    }
}
