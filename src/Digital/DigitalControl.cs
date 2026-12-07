using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Audio;
using DualRigControl.Common;
using DualRigControl.Localization;
using NAudio.CoreAudioApi;

namespace DualRigControl.Digital;

/// <summary>
/// La riga «Modi digitali» di una radio. Il pulsante sceglie da solo i cavi di VB-CABLE A+B (CABLE-A come
/// altoparlante, CABLE-B come microfono), toglie muto, auto-muto e «Audio radio», e spegnendolo rimette com'era.
/// «TCI» apre il server per i programmi che lo usano (vedi <see cref="TciServer"/>).
/// </summary>
public sealed class DigitalControl : ObservableObject, IDisposable
{
    private readonly IDigitalAudio _audio;
    private readonly ITciRadio _radio;
    private readonly DigitalSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly int _defaultPort;
    private TciServer? _server;
    private string _status = "";

    public DigitalControl(IDigitalAudio audio, ITciRadio radio, DigitalSettings settings, int defaultPort, Dispatcher dispatcher)
    {
        (_audio, _radio, _settings, _defaultPort, _dispatcher) = (audio, radio, settings, defaultPort, dispatcher);
        OpenGuideCommand = new RelayCommand(_ => OpenGuide());
    }

    /// <summary>I nomi delle schede predefinite di Windows (uscita e ingresso), per avvisare se sono un cavo virtuale.</summary>
    public Func<IReadOnlyList<string>> DefaultDevices { get; set; } = WindowsDefaults;

    public ICommand OpenGuideCommand { get; }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    // ---------- Cavi virtuali ----------

    public bool IsDigital
    {
        get => _settings.CablesOn;
        set
        {
            if (value == _settings.CablesOn) return;
            if (value) TurnOn();
            else TurnOff();
            Raise();
        }
    }

    public static AudioDevice? FindCable(IEnumerable<AudioDevice> devices, string cable) =>
        devices.FirstOrDefault(d => d.Name.StartsWith("CABLE-" + cable, StringComparison.OrdinalIgnoreCase));

    private void TurnOn()
    {
        _audio.RefreshAudioDevices();
        var output = FindCable(_audio.AudioOutputs, "A");
        var input = FindCable(_audio.AudioInputs, "B");
        if (output == null || input == null)
        {
            Status = L.T("Non trovo i cavi virtuali CABLE-A e CABLE-B: installa VB-CABLE A+B (vedi «Guida»).");
            return;
        }
        _settings.Previous = new PreviousAudio
        {
            Output = _audio.SelectedAudioOutput?.Name ?? "", Input = _audio.SelectedAudioInput?.Name ?? "",
            Muted = _audio.RxMuted, AutoMute = _audio.AutoMuteUnselected, RadioAudio = _audio.UseRadioAudio,
            MicGain = (int)_audio.MicrophoneBoost,
        };
        _audio.SelectedAudioOutput = output;
        _audio.SelectedAudioInput = input;
        _audio.RxMuted = false;
        _audio.AutoMuteUnselected = false;
        _audio.UseRadioAudio = false;
        _audio.MicrophoneBoost = 100;
        _settings.CablesOn = true;
        var cables = DefaultDevices().Where(n => n.Contains("CABLE", StringComparison.OrdinalIgnoreCase)).ToList();
        Status = cables.Count > 0
            ? L.T("Attenzione: un cavo virtuale è la scheda predefinita di Windows (i suoni del PC andrebbero in aria). Rimetti casse e microfono veri: ") +
              string.Join(", ", cables)
            : L.T("Modi digitali: nel programma digitale (WSJT-X…) scegli ingresso CABLE-A Output e uscita CABLE-B Input.");
    }

    private void TurnOff()
    {
        _settings.CablesOn = false;
        if (_settings.Previous is not { } before)
        {
            Status = "";
            return;
        }
        _audio.RefreshAudioDevices();
        if (_audio.AudioOutputs.FirstOrDefault(d => d.Name == before.Output) is { } output) _audio.SelectedAudioOutput = output;
        if (_audio.AudioInputs.FirstOrDefault(d => d.Name == before.Input) is { } input) _audio.SelectedAudioInput = input;
        _audio.RxMuted = before.Muted;
        _audio.AutoMuteUnselected = before.AutoMute;
        _audio.UseRadioAudio = before.RadioAudio;
        _audio.MicrophoneBoost = before.MicGain;
        _settings.Previous = null;
        Status = L.T("Audio rimesso com'era.");
    }

    private static IReadOnlyList<string> WindowsDefaults()
    {
        var names = new List<string>();
        try
        {
            using var devices = new MMDeviceEnumerator();
            foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
                foreach (var role in new[] { Role.Multimedia, Role.Communications })
                    if (devices.HasDefaultAudioEndpoint(flow, role))
                    {
                        using var device = devices.GetDefaultAudioEndpoint(flow, role);
                        if (!names.Contains(device.FriendlyName)) names.Add(device.FriendlyName);
                    }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException or UnauthorizedAccessException) { }
        return names;
    }

    // ---------- TCI ----------

    public int TciPort => _settings.TciPort is > 0 and <= 65535 ? _settings.TciPort : _defaultPort;

    public string TciPortText
    {
        get => TciPort.ToString();
        set
        {
            if (!int.TryParse(value, out var port) || port is < 1024 or > 65535) port = 0;
            _settings.TciPort = port == _defaultPort ? 0 : port;
            Raise();
            if (_server != null) StartServer();
        }
    }

    public bool IsTci
    {
        get => _settings.TciEnabled;
        set
        {
            if (value == _settings.TciEnabled && value == (_server != null)) return;
            _settings.TciEnabled = value;
            if (value) StartServer();
            else StopServer();
            Raise();
        }
    }

    /// <summary>Per le prove e per sapere se un programma è collegato.</summary>
    public TciServer? Server => _server;

    /// <summary>Una riga nel registro delle trasmissioni TCI, con la porta di questa radio.</summary>
    public void TciLogLine(string line) => TciLog.Write($"[{TciPort}] {line}");

    /// <summary>All'avvio del programma: riapre il server se era acceso.</summary>
    public void Resume()
    {
        if (_settings.TciEnabled && _server == null) StartServer();
    }

    private void StartServer()
    {
        StopServer();
        var server = new TciServer(_radio, _dispatcher);
        try
        {
            server.Start(TciPort);
        }
        catch (SocketException)
        {
            server.Dispose();
            _settings.TciEnabled = false;
            Raise(nameof(IsTci));
            Status = L.F($"La porta {TciPort} è già usata da un altro programma: scegline un'altra per TCI.");
            return;
        }
        server.Changed += () => _dispatcher.BeginInvoke(() => ShowTci(server));
        _server = server;
        ShowTci(server);
    }

    private void ShowTci(TciServer server)
    {
        if (!ReferenceEquals(server, _server)) return;
        Status = server.ClientCount > 0
            ? L.F($"TCI: {server.ClientCount} programma collegato (porta {server.Port}).")
            : L.F($"TCI attivo: nel programma scegli localhost, porta {server.Port}.");
    }

    private void StopServer()
    {
        var server = _server;
        _server = null;
        if (server == null) return;
        server.Dispose();
        Status = "";
    }

    private void OpenGuide()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "manuale", "Guida-WSJT-X-VB-CABLE.pdf");
        if (!File.Exists(path)) path = Views.Manual.Find(AppContext.BaseDirectory) is { } manual
            ? Path.Combine(Path.GetDirectoryName(manual)!, "Guida-WSJT-X-VB-CABLE.pdf")
            : path;
        if (!File.Exists(path))
        {
            Status = L.T("La guida non c'è in questa copia del programma: apri il manuale.");
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Status = L.T("Non riesco ad aprire la guida: ") + ex.Message;
        }
    }

    public void Dispose() => StopServer();
}
