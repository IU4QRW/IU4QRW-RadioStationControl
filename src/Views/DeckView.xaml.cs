using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class DeckView : UserControl
{
    public DeckView()
    {
        InitializeComponent();
        Dial.StepRequested += delta =>
        {
            if (DataContext is RadioViewModel radio) radio.Tune(radio.Frequency + delta);
        };
        Dial.EntryRequested += () =>
        {
            EntryBox.Focus();
            EntryBox.SelectAll();
        };
    }
}
