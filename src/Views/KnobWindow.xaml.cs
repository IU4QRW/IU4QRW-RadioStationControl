using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DualRigControl.Knob;
using DualRigControl.ViewModels;
using DualRigControl.Localization;

namespace DualRigControl.Views;

/// <summary>La finestra dell'accessorio: attivazione, porta e firmware della manopola.</summary>
public partial class KnobWindow : Window
{
    private readonly KnobViewModel _knob;
    private bool _filling;

    public KnobWindow(KnobViewModel knob)
    {
        _knob = knob;
        InitializeComponent();
        DataContext = knob;
        knob.Retarget();
        knob.Confirm = (title, text) => MessageBox.Show(this, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning,
            MessageBoxResult.Cancel) == MessageBoxResult.OK;
        FillPorts();
        knob.PropertyChanged += KnobChanged;
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            knob.PropertyChanged -= KnobChanged;
            knob.Confirm = (_, _) => false;
        };
        SetBusy(knob.IsFlashing);
    }

    private void KnobChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KnobViewModel.IsFlashing)) SetBusy(_knob.IsFlashing);
    }

    private void SetBusy(bool busy)
    {
        UseKnob.IsEnabled = !busy;
        Ports.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
    }

    private void FillPorts()
    {
        _filling = true;
        var choices = new List<PortOption> { new(L.T("Automatica (la porta USB di Espressif)"), "") };
        var present = _knob.FindPorts();
        choices.AddRange(present.Select(p => new PortOption(p + L.T(" (Espressif)"), p)));
        if (_knob.Port.Length > 0 && !present.Contains(_knob.Port)) choices.Add(new PortOption(_knob.Port + L.T(" (non presente)"), _knob.Port));
        Ports.ItemsSource = choices;
        Ports.SelectedValue = _knob.Port;
        _filling = false;
    }

    private void PortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_filling && Ports.SelectedValue is string port) _knob.Port = port;
    }

    private void RefreshClicked(object sender, RoutedEventArgs e) => FillPorts();

    private void FolderClicked(object sender, RoutedEventArgs e) => OpenFolder(KnobFlasher.BackupFolder);

    private void RecordFolderClicked(object sender, RoutedEventArgs e) => OpenFolder(KnobViewModel.RecordFolder);

    private static void OpenFolder(string folder)
    {
        if (Directory.Exists(folder))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false });
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_knob.IsFlashing) return;
        e.Cancel = true;
        MessageBox.Show(this, L.T("Sto caricando il firmware sul CrowPanel: attendi la fine."), Title, MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}
