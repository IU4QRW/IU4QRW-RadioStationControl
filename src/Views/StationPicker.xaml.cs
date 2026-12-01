using System.Windows;
using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class StationPicker : UserControl
{
    private bool _loading;

    public StationPicker()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            // La casella della password non si può collegare direttamente: si riempie qui.
            _loading = true;
            Password.Password = (DataContext as StationTarget)?.GetPassword() ?? "";
            _loading = false;
        };
    }

    private void PasswordEdited(object sender, RoutedEventArgs e)
    {
        if (!_loading) (DataContext as StationTarget)?.SetPassword(Password.Password);
    }
}
