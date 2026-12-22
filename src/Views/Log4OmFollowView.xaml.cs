using System.Windows;
using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class Log4OmFollowView : UserControl
{
    public Log4OmFollowView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not Log4OmFollowViewModel model) return;
            // Creare o eliminare le porte virtuali chiede conferma, sopra questa finestra.
            model.Confirm = (title, message) => MessageBox.Show(Window.GetWindow(this) ?? Application.Current.MainWindow, message, $"{model.TabName} — {title}",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        };
    }
}
