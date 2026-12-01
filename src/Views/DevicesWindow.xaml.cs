using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.ViewModels;
using DualRigControl.Localization;

namespace DualRigControl.Views;

/// <summary>Aggiunge, toglie, rinomina e riordina i dispositivi. Ogni modifica vale subito.</summary>
public partial class DevicesWindow : Window
{
    private readonly MainViewModel _model;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public DevicesWindow(MainViewModel model)
    {
        _model = model;
        InitializeComponent();
        Kinds.ItemsSource = DeviceCatalog.Kinds;
        Kinds.SelectedIndex = 0;
        RemoteTcp.Text = RemoteProtocol.DefaultPort.ToString();
        SourceInitialized += (_, _) =>
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        Build();
    }

    private void Build()
    {
        Rows.Children.Clear();
        if (_model.Devices.Count == 0)
            Rows.Children.Add(new TextBlock { Text = L.T("Nessun dispositivo: scegline uno qui sotto e premi «Aggiungi»."), Margin = new Thickness(4) });
        for (var i = 0; i < _model.Devices.Count; i++) Rows.Children.Add(Row(_model.Devices[i], i));
    }

    private UIElement Row(IDeviceViewModel device, int index)
    {
        var panel = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

        Button Add(string content, string tip, bool enabled, Action action)
        {
            var button = new Button { Content = content, ToolTip = tip, IsEnabled = enabled, Margin = new Thickness(6, 0, 0, 0), MinWidth = 32 };
            AutomationProperties.SetName(button, $"{tip}: {device.TabName}");
            button.Click += (_, _) => action();
            DockPanel.SetDock(button, Dock.Right);
            panel.Children.Add(button);
            return button;
        }

        Add(L.T("Togli"), L.T("Togli il dispositivo"), true, () => Remove(device));
        Add("▼", L.T("Sposta in basso"), index < _model.Devices.Count - 1, () => Move(device, 1));
        Add("▲", L.T("Sposta in alto"), index > 0, () => Move(device, -1));

        var name = new TextBox { Text = device.TabName, Width = 170, MaxLength = 24, ToolTip = L.T("Nome della scheda") };
        AutomationProperties.SetName(name, L.F($"Nome di {device.TabName}"));
        void Rename()
        {
            if (!_model.Rename(device, name.Text))
                Note.Text = L.T("Il nome non può essere vuoto né uguale a quello di un altro dispositivo.");
            name.Text = device.TabName;
        }
        name.LostKeyboardFocus += (_, _) => Rename();
        name.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Rename();
            e.Handled = true;
        };
        DockPanel.SetDock(name, Dock.Left);
        panel.Children.Add(name);

        panel.Children.Add(new TextBlock
        {
            Text = DeviceCatalog.Info(device.Device.Kind).Title, Margin = new Thickness(10, 0, 0, 0),
            Style = (Style)FindResource("Caption"), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        return panel;
    }

    private void Move(IDeviceViewModel device, int direction)
    {
        _model.Move(device, direction);
        Build();
    }

    private void Remove(IDeviceViewModel device)
    {
        if (MessageBox.Show(this, L.F($"Togliere «{device.TabName}»?\n\nViene scollegato e la sua scheda sparisce. Le memorie salvate sul PC restano."),
                L.T("Dispositivi"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _model.Remove(device);
        Build();
    }

    private void AddClicked(object sender, RoutedEventArgs e)
    {
        if (Kinds.SelectedItem is not DeviceKindInfo info) return;
        var added = _model.Add(info.Kind);
        Note.Text = L.F($"Aggiunto «{added.TabName}». Chiudi questa finestra e scegli il collegamento nella sua scheda.");
        Build();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    // ---------- Apparati di una stazione remota ----------

    private async void ReadRemoteClicked(object sender, RoutedEventArgs e)
    {
        var host = RemoteHost.Text.Trim();
        var password = RemotePassword.Password;
        var user = RemoteUser.Text.Trim().Length > 0 ? RemoteUser.Text.Trim() : RemoteProtocol.DefaultUser;
        if (!int.TryParse(RemoteTcp.Text, out var port) || port is <= 0 or > 65535) port = RemoteProtocol.DefaultPort;
        if (host.Length == 0 || password.Length == 0)
        {
            RemoteNote.Text = L.T("Scrivi l'indirizzo del PC remoto e la password della stazione.");
            return;
        }
        ReadButton.IsEnabled = false;
        RemoteList.Children.Clear();
        RemoteNote.Text = L.T("Leggo l'elenco…");
        try
        {
            var list = await Task.Run(() => StationClient.ListAsync(host, port, password, user));
            ShowRemote(list, host, port, password, user);
        }
        catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
        {
            RemoteNote.Text = StationErrors.Explain(ex, host, port);
        }
        finally { ReadButton.IsEnabled = true; }
    }

    private void ShowRemote(List<SharedDeviceInfo> list, string host, int port, string password, string user)
    {
        RemoteList.Children.Clear();
        foreach (var shared in list)
        {
            var used = _model.UsesRemote(host, shared.Id);
            var button = new Button
            {
                Content = (used ? "✓ " : "+ ") + $"{shared.Name} ({DeviceCatalog.Info(shared.Kind).Title})",
                IsEnabled = !used, Margin = new Thickness(0, 0, 6, 6),
            };
            button.Click += (_, _) =>
            {
                var added = _model.AddRemote(shared, host, port, password, user);
                Note.Text = L.F($"Aggiunto «{added.TabName}» dalla stazione {host}.");
                Build();
                ShowRemote(list, host, port, password, user);
            };
            RemoteList.Children.Add(button);
        }
        RemoteNote.Text = list.Count == 0 ? L.T("La stazione non condivide apparati.")
            : L.T("Premi un apparato per aggiungerlo. ✓ = già nella tua stazione.");
    }

    /// <summary>Chiesto di usare questo PC come stazione remota.</summary>
    public event Action? SwitchRequested;

    private void SwitchClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, L.T("Il programma si riavvia come «Stazione remota», per il PC a cui sono collegati gli apparati. " +
                                  "Le schede configurate restano per quando tornerai alla stazione base. Continuare?"),
                L.T("Stazione remota"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Close();
        SwitchRequested?.Invoke();
    }
}
