using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DualRigControl.Views;

/// <summary>La scelta, al primo avvio, fra stazione base e stazione remota.</summary>
public partial class ModeWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public ModeWindow()
    {
        InitializeComponent();
        Title = Common.AppInfo.Title();
        SourceInitialized += (_, _) =>
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
    }

    /// <summary>«base», «remota» o "" se la finestra è stata chiusa.</summary>
    public string Choice { get; private set; } = "";

    private void BaseClicked(object sender, RoutedEventArgs e) => Choose(Storage.AppMode.Base);
    private void StationClicked(object sender, RoutedEventArgs e) => Choose(Storage.AppMode.Station);

    private void Choose(string mode)
    {
        Choice = mode;
        DialogResult = true;
    }
}
