using System.Windows.Controls;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class AudioBar : UserControl
{
    public AudioBar() => InitializeComponent();

    private void AudioOpened(object? sender, EventArgs e)
    {
        // Così compaiono anche cuffie e microfoni appena collegati.
        if (sender is not ComboBox box || DataContext is not IPcAudio radio) return;
        radio.RefreshAudioDevices();
        box.IsDropDownOpen = true;
    }
}
