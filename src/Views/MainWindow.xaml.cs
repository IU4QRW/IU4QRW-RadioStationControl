using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DualRigControl.ViewModels;
using DualRigControl.Localization;

namespace DualRigControl.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model;
    /// <summary>Ogni dispositivo ha la sua scheda e la sua vista, che restano finché il dispositivo esiste.</summary>
    private readonly Dictionary<IDeviceViewModel, TabItem> _tabs = new();
    private bool _rebuilding;
    private int? _memoryTab, _sideTab;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public MainWindow(MainViewModel model)
    {
        _model = model;
        InitializeComponent();
        Title = Common.AppInfo.Title();
        DataContext = model;

        var settings = model.Settings;
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(settings.Width, area.Width));
        Height = Math.Max(MinHeight, Math.Min(settings.Height, area.Height));
        if (settings.Maximized) WindowState = WindowState.Maximized;

        RebuildTabs();
        model.Devices.CollectionChanged += DevicesChanged;
        model.PropertyChanged += ModelChanged;
        EmptyAddButton.Click += (_, _) => OpenDevices();

        SizeChanged += (_, _) => FitTitleLater();
        Loaded += (_, _) =>
        {
            FitTitleLater();
            RadioTabs.ApplyTemplate();
            if (Part<Button>("DevicesButton") is { } devices) devices.Click += (_, _) => OpenDevices();
            if (Part<Button>("KnobButton") is { } knob) knob.Click += (_, _) => OpenKnob();
            if (Part<Button>("ProgramButton") is { } program) program.Click += (_, _) => OpenProgram();
            if (Part<Button>("ManualButton") is { } manual) manual.Click += (_, _) => Manual.Open(this);
            if (Part<ScrollViewer>("HeaderScroll") is { } scroll)
                scroll.PreviewMouseWheel += (_, e) =>
                {
                    scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta / 2.0);
                    e.Handled = scroll.ScrollableWidth > 0;
                };
            BringSelectedIntoView();
        };

        SourceInitialized += (_, _) =>
        {
            // Barra del titolo scura, come il resto della finestra.
            var dark = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        PreviewKeyDown += OnShortcut;
        Closing += (_, e) =>
        {
            if (_model.Knob.IsFlashing)
            {
                e.Cancel = true;
                MessageBox.Show(this, L.T("Sto caricando il firmware sul CrowPanel: attendi la fine prima di chiudere."),
                    L.T("Firmware del CrowPanel"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            settings.Maximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal)
            {
                settings.Width = Width;
                settings.Height = Height;
            }
            // Con «ritira» o «parcheggia alla chiusura» attivi si aspetta che finiscano, poi si chiude davvero.
            if (!_skipExitActions && !_exitActionsDone && _model.HasExitActions)
            {
                e.Cancel = true;
                _exitActionsDone = true;
                _ = RunExitActionsThenCloseAsync();
                return;
            }
            // Chiudendo, le radio tornano in ricezione, i rotori si fermano e le porte vengono liberate.
            _model.Dispose();
        };
    }

    private bool _skipExitActions, _exitActionsDone;

    /// <summary>Chiude senza ritirare le antenne né parcheggiare i rotori (per riavviare il programma o aggiornarlo).</summary>
    public void CloseWithoutExitActions()
    {
        _skipExitActions = true;
        Close();
    }

    private async Task RunExitActionsThenCloseAsync()
    {
        var window = new ExitActionsWindow { Owner = this };
        window.Show();
        var finished = false;
        try { finished = await _model.RunExitActionsAsync(window.SetMessage, window.Token); }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or TimeoutException) { }
        var skipped = window.Token.IsCancellationRequested;
        window.Close();
        if (!finished && !skipped)
            MessageBox.Show(this, L.T("Non tutto è finito: tempo scaduto o un apparato non risponde. Controlla l'antenna e il rotore prima di lasciare la stazione."),
                L.T("Chiusura: antenne e rotori"), MessageBoxButton.OK, MessageBoxImage.Warning);
        Close();
    }

    private T? Part<T>(string name) where T : class => RadioTabs.Template?.FindName(name, RadioTabs) as T;

    /// <summary>Accanto all'icona il nome del programma compare solo se tutte le schede ci stanno lo stesso.</summary>
    private void FitTitleLater() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (Part<FrameworkElement>("TitleText") is not { } title) return;
        const double titleWidth = 165, buttonsAndMargins = 557;
        var tabs = _tabs.Values.Sum(t => t.ActualWidth + t.Margin.Left + t.Margin.Right);
        title.Visibility = tabs + titleWidth + buttonsAndMargins <= ActualWidth ? Visibility.Visible : Visibility.Collapsed;
    });

    // ---------- Schede ----------

    private TabItem CreateTab(IDeviceViewModel device)
    {
        FrameworkElement view;
        string header;
        Color colour;
        switch (device)
        {
            case RadioViewModel radio:
                var radioView = new RadioView { DataContext = radio };
                radioView.ApplyMemoryHeight(_model.Settings.MemoryPanelHeight);
                radioView.MemoryHeightChanged += height =>
                {
                    _model.Settings.MemoryPanelHeight = height;
                    foreach (var other in Views<RadioView>()) other.ApplyMemoryHeight(height);
                    foreach (var other in Views<YaesuView>()) other.ApplyMemoryHeight(height);
                };
                (view, header, colour) = (radioView, "RadioHeader", RadioView.AccentOf(radio));
                break;
            case YaesuViewModel:
                var yaesuView = new YaesuView();
                yaesuView.ApplyMemoryHeight(_model.Settings.MemoryPanelHeight);
                yaesuView.MemoryHeightChanged += height =>
                {
                    _model.Settings.MemoryPanelHeight = height;
                    foreach (var other in Views<RadioView>()) other.ApplyMemoryHeight(height);
                    foreach (var other in Views<YaesuView>()) other.ApplyMemoryHeight(height);
                };
                (view, header, colour) = (yaesuView, "YaesuHeader", Color.FromRgb(0xC4, 0x9B, 0xFF));
                break;
            case RotatorViewModel:
                (view, header, colour) = (new RotatorView(), "RotorHeader", Color.FromRgb(0xF4, 0x72, 0xB6));
                break;
            case DigitalModesViewModel:
                (view, header, colour) = (new DigitalModesView(), "DigitalHeader", Color.FromRgb(0xFB, 0xBF, 0x24));
                break;
            case Log4OmFollowViewModel:
                (view, header, colour) = (new Log4OmFollowView(), "FollowHeader", Color.FromRgb(0x38, 0xBD, 0xF8));
                break;
            default:
                (view, header, colour) = (new AntennaView(), "AntennaHeader", Color.FromRgb(0x3D, 0xD6, 0x8C));
                break;
        }
        view.DataContext = device;
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        var tab = new TabItem
        {
            Header = device, HeaderTemplate = (DataTemplate)FindResource(header), Content = view, Tag = brush,
        };
        AutomationProperties.SetName(tab, device.TabName);
        device.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IDeviceViewModel.TabName)) AutomationProperties.SetName(tab, device.TabName);
        };
        return tab;
    }

    private IEnumerable<T> Views<T>() where T : FrameworkElement => _tabs.Values.Select(t => t.Content).OfType<T>();

    private void RebuildTabs()
    {
        _rebuilding = true;
        try
        {
            foreach (var gone in _tabs.Keys.Where(k => !_model.Devices.Contains(k)).ToList()) _tabs.Remove(gone);
            RadioTabs.Items.Clear();
            foreach (var device in _model.Devices)
            {
                if (!_tabs.TryGetValue(device, out var tab))
                {
                    tab = CreateTab(device);
                    _tabs[device] = tab;
                    ApplyViewTabs(tab);
                }
                RadioTabs.Items.Add(tab);
            }
            RadioTabs.SelectedIndex = _model.Devices.Count == 0 ? -1 : _model.SelectedTab;
        }
        finally { _rebuilding = false; }
    }

    private void DevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildTabs();
        FitTitleLater();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MainViewModel.SelectedTab) or nameof(MainViewModel.Current))) return;
        if (_model.SelectedTab < RadioTabs.Items.Count && RadioTabs.SelectedIndex != _model.SelectedTab)
        {
            _rebuilding = true;
            RadioTabs.SelectedIndex = _model.SelectedTab;
            _rebuilding = false;
        }
        BringSelectedIntoView();
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Anche gli elenchi dentro le schede segnalano la selezione: contano solo le schede.
        if (_rebuilding || !ReferenceEquals(e.OriginalSource, RadioTabs)) return;
        _model.SelectedTab = RadioTabs.SelectedIndex;
        BringSelectedIntoView();
    }

    private void BringSelectedIntoView() => (RadioTabs.SelectedItem as TabItem)?.BringIntoView();

    public DevicesWindow CreateDevicesWindow() => new(_model);

    public ProgramWindow CreateProgramWindow() => new(_model.Program);

    /// <summary>Chiesto di riaprire il programma (per cambiare lingua).</summary>
    public event Action? RestartRequested;

    private void OpenProgram()
    {
        // Come per le altre finestre: nessuna radio resta in trasmissione con i comandi coperti.
        _model.StopAll();
        var window = CreateProgramWindow();
        window.Owner = this;
        var restart = false;
        window.RestartRequested += () => restart = true;
        window.ShowDialog();
        if (restart) RestartRequested?.Invoke();
        // La finestra era di conferma: fuori di lì nessuna domanda resta senza risposta.
        _model.Program.Confirm = ConfirmUpdate;
    }

    /// <summary>Le domande del programma compaiono sopra questa finestra.</summary>
    public void ConfirmUpdatesHere() => _model.Program.Confirm = ConfirmUpdate;

    /// <summary>Una domanda del programma mentre la finestra «Programma» è chiusa.</summary>
    private bool ConfirmUpdate(string title, string message) =>
        MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    public KnobWindow CreateKnobWindow() => new(_model.Knob);

    private void OpenKnob()
    {
        // Come per i dispositivi: nessuna radio resta in trasmissione con i comandi coperti.
        _model.StopAll();
        var window = CreateKnobWindow();
        window.Owner = this;
        window.ShowDialog();
        _model.Save();
    }

    /// <summary>Chiesto di usare questo PC come stazione remota.</summary>
    public event Action? SwitchToStationRequested;

    private void OpenDevices()
    {
        // Con la finestra dei dispositivi aperta nessuna radio deve restare in trasmissione senza i comandi a portata.
        _model.StopAll();
        var window = CreateDevicesWindow();
        window.Owner = this;
        var wantsStation = false;
        window.SwitchRequested += () => wantsStation = true;
        window.ShowDialog();
        if (wantsStation) SwitchToStationRequested?.Invoke();
    }

    public void SelectViewTabs(int? memoryTab, int? sideTab)
    {
        (_memoryTab, _sideTab) = (memoryTab, sideTab);
        foreach (var tab in _tabs.Values) ApplyViewTabs(tab);
    }

    private void ApplyViewTabs(TabItem tab)
    {
        if (tab.Content is YaesuView yaesu)
        {
            yaesu.ShowTabs(_memoryTab, _sideTab);
            return;
        }
        if (tab.Content is not RadioView view) return;
        if (_memoryTab is { } m) view.MemoryTab = m;
        if (_sideTab is { } s) view.SideTab = s;
    }

    // ---------- Tasti rapidi ----------

    private void OnShortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            if (!e.IsRepeat) Manual.Open(this);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            // Non si segna come gestito: Esc deve anche chiudere menu e annullare le modifiche in tabella.
            _model.StopAll();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            var number = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D1
                : e.Key is >= Key.NumPad1 and <= Key.NumPad9 ? e.Key - Key.NumPad1 : -1;
            if (number >= 0)
            {
                _model.SelectedTab = number;
                e.Handled = true;
                return;
            }
        }
        // I tasti rapidi comandano solo la scheda che si vede.
        if (_model.Current is not { } device) return;
        if (e.Key == Key.F9)
        {
            if (!e.IsRepeat) device.ToggleTransmit();
            e.Handled = true;
            return;
        }

        // Le frecce sintonizzano solo quando non si sta usando un altro controllo.
        if (device is not (RadioViewModel or YaesuViewModel) ||
            Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem or Slider or ListBoxItem or DataGridCell or TabItem)
            return;
        var steps = e.Key switch { Key.Up => 1, Key.Down => -1, Key.PageUp => 10, Key.PageDown => -10, _ => 0 };
        if (steps == 0) return;
        device.TuneSteps(steps);
        e.Handled = true;
    }
}
