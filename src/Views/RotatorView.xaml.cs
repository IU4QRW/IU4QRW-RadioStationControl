using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class RotatorView : UserControl
{
    public RotatorView()
    {
        InitializeComponent();
        // Il colore delle schede rotore.
        var accent = new SolidColorBrush(Color.FromRgb(0xF4, 0x72, 0xB6));
        accent.Freeze();
        Resources["AccentBrush"] = accent;

        Dial.DirectionPicked += (degrees, go) =>
        {
            if (Model == null) return;
            Model.TargetText = degrees.ToString();
            if (go) Model.GoTo(degrees);
        };
        foreach (var button in new[] { TurnLeft, TurnRight })
        {
            var clockwise = (string)button.Tag == "cw";
            button.PreviewMouseLeftButtonDown += (_, _) => Model?.StartRotate(clockwise);
            button.PreviewMouseLeftButtonUp += (_, _) => Model?.EndRotate();
            // Se il pulsante perde il mouse (altra finestra, tocco perso) il rotore si ferma.
            button.LostMouseCapture += (_, _) => Model?.EndRotate();
            button.MouseLeave += (_, _) => Model?.EndRotate();
        }
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) Model?.EndRotate();
        };
        Dial.Pointed += text =>
        {
            if (Model != null) Model.PointerText = text;
        };
    }

    private void ZoomInClicked(object sender, System.Windows.RoutedEventArgs e) => Dial.Zoom(1);

    private void ZoomOutClicked(object sender, System.Windows.RoutedEventArgs e) => Dial.Zoom(-1);

    private void PositionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        PositionBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

    private RotatorViewModel? Model => DataContext as RotatorViewModel;

    private void LocatorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Model?.GoToLocatorCommand.Execute(null);
        e.Handled = true;
    }

    private void TargetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Model?.GoToCommand.Execute(null);
        e.Handled = true;
    }
}
