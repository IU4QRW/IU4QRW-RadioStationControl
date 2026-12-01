using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using DualRigControl.ViewModels;
using DualRigControl.Localization;

namespace DualRigControl.Views;

public partial class ProgramWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public ProgramWindow(ProgramViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        SourceInitialized += (_, _) =>
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        model.Confirm = (title, message) => MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    /// <summary>Chiesto di riaprire il programma (per cambiare lingua).</summary>
    public event Action? RestartRequested;

    private void RestartClicked(object sender, RoutedEventArgs e)
    {
        RestartRequested?.Invoke();
        Close();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void ManualClicked(object sender, RoutedEventArgs e) => Manual.Open(this);

    private void LicenseClicked(object sender, RoutedEventArgs e) => ShowFile("LICENSE.txt", "LICENSE");
    private void ScopeClicked(object sender, RoutedEventArgs e) => ShowFile("LICENZA.md");
    private void ThirdPartyClicked(object sender, RoutedEventArgs e) => ShowFile("THIRD-PARTY-NOTICES.md");

    /// <summary>I file di licenza stanno nella cartella del programma (in Visual Studio, in quella del progetto).</summary>
    private void ShowFile(params string[] names)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        for (var level = 0; level < 5 && folder != null; level++, folder = folder.Parent)
            foreach (var name in names)
            {
                var path = Path.Combine(folder.FullName, name);
                if (!File.Exists(path)) continue;
                try
                {
                    var start = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
                    start.ArgumentList.Add(path);
                    Process.Start(start);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    MessageBox.Show(this, L.F($"Non riesco ad aprire il file:\n{path}"), Title);
                }
                return;
            }
        MessageBox.Show(this, L.T("Il file non è nella cartella del programma. Il testo della licenza è su https://www.gnu.org/licenses/gpl-3.0.html"), Title);
    }
}
