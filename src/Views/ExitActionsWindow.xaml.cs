using System.Windows;

namespace DualRigControl.Views;

/// <summary>La finestra che compare chiudendo il programma con «ritira l'antenna» o «parcheggia il rotore» attivi.</summary>
public partial class ExitActionsWindow : Window
{
    private readonly CancellationTokenSource _cancel = new();

    public ExitActionsWindow()
    {
        InitializeComponent();
    }

    /// <summary>Scatta se la persona preme «Chiudi subito».</summary>
    public CancellationToken Token => _cancel.Token;

    public void SetMessage(string text) => Message.Text = text;

    private void SkipClicked(object sender, RoutedEventArgs e) => _cancel.Cancel();
}
