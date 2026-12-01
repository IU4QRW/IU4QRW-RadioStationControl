using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using DualRigControl.ViewModels;
using Forms = System.Windows.Forms;
using DualRigControl.Localization;

namespace DualRigControl.Views;

public partial class StationWindow : Window
{
    private readonly StationViewModel _model;
    private Forms.NotifyIcon? _tray;
    private bool _exiting;
    private bool _toldAboutTray;
    private bool _loading;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public StationWindow(StationViewModel model)
    {
        _model = model;
        InitializeComponent();
        Title = Common.AppInfo.Title(L.T("IU4QRW — Stazione remota"));
        DataContext = model;
        // La casella della password non si può collegare: si riempie quando cambia l'utente scelto.
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(StationViewModel.SelectedUser)) ShowPassword();
        };
        ShowPassword();
        model.Confirm = (title, message) => MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
        SourceInitialized += (_, _) =>
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) _model.EmergencyStop();
            if (e.Key == Key.F1 && !e.IsRepeat) Manual.Open(this);
        };
        Closing += (_, e) =>
        {
            // Con la stazione attiva la «X» la lascia lavorare vicino all'orologio.
            if (!_exiting && _tray != null && _model.IsRunning)
            {
                e.Cancel = true;
                Hide();
                if (!_toldAboutTray) _tray.ShowBalloonTip(4000, L.T("Stazione remota attiva"), L.T("Resta in funzione vicino all'orologio."), Forms.ToolTipIcon.Info);
                _toldAboutTray = true;
                return;
            }
            _tray?.Dispose();
            _tray = null;
            _model.Dispose();
        };
    }

    /// <summary>L'icona vicino all'orologio di Windows.</summary>
    public void CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(L.T("Apri la finestra"), null, (_, _) => Restore());
        menu.Items.Add(L.T("STOP: radio in ricezione e rotore fermo"), null, (_, _) => _model.EmergencyStop());
        menu.Items.Add(L.T("Chiudi la stazione"), null, (_, _) =>
        {
            _exiting = true;
            _tray?.Dispose();
            _tray = null;
            // Vale anche se la finestra non è mai stata mostrata (avvio con Windows): prima ci si ferma.
            _model.Dispose();
            Application.Current.Shutdown();
        });
        System.Drawing.Icon? icon = null;
        if (Environment.ProcessPath is { } path) icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
        _tray = new Forms.NotifyIcon
        {
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            Text = L.T("IU4QRW — Stazione remota"),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => Restore();
    }

    /// <summary>Chiesto di riaprire il programma (per cambiare lingua).</summary>
    public event Action? RestartRequested;

    private void ProgramClicked(object sender, RoutedEventArgs e)
    {
        var window = new ProgramWindow(_model.Program) { Owner = this };
        var restart = false;
        window.RestartRequested += () => restart = true;
        window.ShowDialog();
        if (restart) RestartRequested?.Invoke();
    }

    private void ManualClicked(object sender, RoutedEventArgs e) => Manual.Open(this);

    /// <summary>Per le istantanee del manuale: porta in vista «Accesso e protezioni», con gli utenti.</summary>
    public void ShowUsers() => Loaded += (_, _) => SettingsScroll.ScrollToEnd();

    /// <summary>Un avviso accanto all'orologio, anche con la finestra chiusa.</summary>
    public void Notify(string title, string text) => _tray?.ShowBalloonTip(6000, title, text, Forms.ToolTipIcon.Info);

    private void Restore()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Chiesto di usare questo PC come stazione base.</summary>
    public event Action? SwitchRequested;

    private void SwitchClicked(object sender, RoutedEventArgs e)
    {
        if (_model.IsRunning) return;
        if (!_model.Confirm(L.T("Stazione base"), L.T("Il programma si riavvia come stazione base, quella da cui si opera. " +
                                             "Le impostazioni della stazione remota restano. Continuare?"))) return;
        SwitchRequested?.Invoke();
    }

    /// <summary>Chiude tutto senza lasciare l'icona (per riavviare il programma).</summary>
    public void CloseForRestart()
    {
        _exiting = true;
        _tray?.Dispose();
        _tray = null;
        _model.Dispose();
    }

    private void PortsOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox box) return;
        _model.RefreshPorts();
        box.IsDropDownOpen = true;
    }

    private void AudioOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox box) return;
        _model.RefreshAudio();
        box.IsDropDownOpen = true;
    }

    private void ShowPassword()
    {
        _loading = true;
        Password.Password = _model.SelectedUser?.GetPassword() ?? "";
        _loading = false;
    }

    private void PasswordEdited(object sender, RoutedEventArgs e)
    {
        if (!_loading) _model.SelectedUser?.SetPassword(Password.Password);
    }
}
