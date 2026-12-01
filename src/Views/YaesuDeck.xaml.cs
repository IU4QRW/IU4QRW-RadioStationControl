using System.Windows.Controls;
using System.Windows.Input;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class YaesuDeck : UserControl
{
    public YaesuDeck()
    {
        InitializeComponent();
        Display.StepRequested += delta => (DataContext as YaesuViewModel)?.StepFrequency(delta);
        Display.EntryRequested += () => Entry.Focus();
    }

    private void EntryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        (DataContext as YaesuViewModel)?.EnterFrequencyCommand.Execute(null);
        e.Handled = true;
    }
}
