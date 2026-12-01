using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Knob;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>La stazione dell'operatore: i dispositivi configurati, uno per scheda.</summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private bool _disposed;

    public MainViewModel(AppSettings settings, Dispatcher dispatcher)
    {
        DeviceCatalog.Migrate(settings);
        Settings = settings;
        if (Settings.BaseId.Length == 0) Settings.BaseId = Guid.NewGuid().ToString("N")[..12];
        _dispatcher = dispatcher;
        foreach (var device in settings.Devices!) Devices.Add(Create(device));
        foreach (var antenna in Antennas) antenna.RadiosChanged();
        Settings.SelectedTab = Math.Clamp(Settings.SelectedTab, 0, Math.Max(0, Devices.Count - 1));
        UpdateTabSelection();
        StopAllCommand = new RelayCommand(StopAll);
        Settings.Knob ??= new KnobSettings();
        // La manopola comanda la radio della scheda aperta; sulle altre schede resta l'ultima radio.
        Knob = new KnobViewModel(Settings.Knob, dispatcher, () => Current as IKnobRadio,
            () => Devices.OfType<IKnobRadio>().ToList());
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Current)) Knob.Retarget();
        };
    }

    public KnobViewModel Knob { get; }

    private ProgramViewModel? _program;

    /// <summary>Lingua, aggiornamenti e licenza.</summary>
    public ProgramViewModel Program
    {
        get => _program ??= new ProgramViewModel(new Preferences());
        set
        {
            _program = value;
            value.Blocked = () => AnyTransmitting ? L.T("Una radio sta trasmettendo: l'aggiornamento aspetta.")
                : Knob.IsFlashing ? L.T("Sto caricando il firmware sul CrowPanel: l'aggiornamento aspetta.") : null;
            Raise();
        }
    }

    public AppSettings Settings { get; }
    public ObservableCollection<IDeviceViewModel> Devices { get; } = new();

    /// <summary>Le radio Icom.</summary>
    public IEnumerable<RadioViewModel> Radios => Devices.OfType<RadioViewModel>();
    public IEnumerable<AntennaViewModel> Antennas => Devices.OfType<AntennaViewModel>();

    public bool HasNoDevices => Devices.Count == 0;
    public bool AnyTransmitting => Devices.Any(d => d.IsTransmitting);

    public int SelectedTab
    {
        get => Settings.SelectedTab;
        set
        {
            if (value < 0 || value >= Devices.Count || value == Settings.SelectedTab) return;
            Settings.SelectedTab = value;
            UpdateTabSelection();
            Raise();
            Raise(nameof(Current));
        }
    }

    public IDeviceViewModel? Current => SelectedTab >= 0 && SelectedTab < Devices.Count ? Devices[SelectedTab] : null;

    public int TxTimeoutSeconds
    {
        get => Settings.TxTimeoutSeconds;
        set
        {
            Settings.TxTimeoutSeconds = value;
            Raise();
        }
    }

    public ICommand StopAllCommand { get; }

    private static bool SamePort(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Vero se la porta COM è assegnata a un dispositivo diverso da quello indicato.</summary>
    private bool UsedByOther(IDeviceViewModel? self, string port) =>
        Devices.Any(d => !ReferenceEquals(d, self) && d.ComPorts.Any(p => SamePort(p, port)));

    /// <summary>La radio come la vede un'antenna.</summary>
    private IReadOnlyList<AntennaRadio> AntennaRadios() =>
        Devices.Where(d => d is IAntennaRadio).Select(d => new AntennaRadio(d.Device.Id, (IAntennaRadio)d)).ToList();

    private string? AntennaBlock(IAntennaRadio radio) =>
        Antennas.Select(a => a.TransmitBlockReason(radio)).FirstOrDefault(reason => reason != null);

    private IDeviceViewModel Create(DeviceSettings device)
    {
        DeviceCatalog.Complete(device);
        IDeviceViewModel model;
        switch (device.Kind)
        {
            case DeviceKind.Ft991a:
                var yaesu = new YaesuViewModel(device, Settings, _dispatcher);
                yaesu.PortUsedElsewhere = port => UsedByOther(yaesu, port);
                yaesu.TransmitBlock = () => AntennaBlock(yaesu);
                yaesu.Cat.IsRadioPort = IsApparatusPort;
                yaesu.Cat.StationPorts = AllCatPorts;
                model = yaesu;
                break;
            case DeviceKind.Rotator:
                var rotor = new RotatorViewModel(device, Settings, _dispatcher);
                rotor.PortUsedElsewhere = port => UsedByOther(rotor, port);
                model = rotor;
                break;
            case DeviceKind.Ultrabeam:
                var antenna = new AntennaViewModel(device.Antenna!, _dispatcher, AntennaRadios, device);
                antenna.IsPortInUse = port => UsedByOther(antenna, port);
                antenna.BaseId = () => Settings.BaseId;
                model = antenna;
                break;
            default:
                var radio = new RadioViewModel(RadioProfile.For(device.Kind), device.Radio!, Settings, _dispatcher, device);
                // La porta CI-V di una radio, o di un altro apparato, non va usata per le porte CAT.
                radio.IsRadioPort = IsApparatusPort;
                radio.PortUsedElsewhere = port => UsedByOther(radio, port);
                radio.TransmitBlock = () => AntennaBlock(radio);
                radio.Cat.StationPorts = AllCatPorts;
                model = radio;
                break;
        }
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IDeviceViewModel.IsTransmitting)) Raise(nameof(AnyTransmitting));
        };
        return model;
    }

    /// <summary>La porta di un apparato (radio, antenna, rotore): non va usata come porta CAT per un programma.</summary>
    private bool IsApparatusPort(string port) => port.Length > 0 && Devices.Any(d => d switch
    {
        RadioViewModel r => SamePort(r.Settings.Port, port),
        LinkedDeviceViewModel l => l.Device.Yaesu is { Link: LinkKind.Com } y && SamePort(y.ComPort, port) ||
                                   l.Device.Rotor is { Link: LinkKind.Com } t && SamePort(t.ComPort, port),
        _ => d.ComPorts.Any(p => SamePort(p, port)),
    });

    private IEnumerable<(CatPortManager, CatPortViewModel)> AllCatPorts() =>
        Devices.OfType<IHasCatPorts>().SelectMany(d => d.Cat.CatPorts.Select(p => (d.Cat, p)));

    /// <summary>
    /// Aggiunge un dispositivo che sta su una stazione remota, già pronto per collegarsi.
    /// </summary>
    public IDeviceViewModel AddRemote(SharedDeviceInfo shared, string host, int port, string password,
        string user = RemoteProtocol.DefaultUser)
    {
        var settings = DeviceCatalog.Create(shared.Kind, Settings.Devices!);
        if (Settings.Devices!.All(d => !string.Equals(d.Name, shared.Name, StringComparison.CurrentCultureIgnoreCase)) &&
            shared.Name.Length is > 0 and <= 24)
            settings.Name = shared.Name;
        IStationAddress address = shared.Kind switch
        {
            DeviceKind.Ft991a => settings.Yaesu!,
            DeviceKind.Rotator => settings.Rotor!,
            DeviceKind.Ultrabeam => settings.Antenna!,
            _ => settings.Radio!,
        };
        address.StationHost = host;
        address.StationPort = port;
        address.StationSecret = Secrets.Protect(password);
        address.StationDevice = shared.Id;
        address.StationUser = user;
        switch (shared.Kind)
        {
            case DeviceKind.Ft991a:
                settings.Yaesu!.Link = LinkKind.Station;
                settings.Yaesu.AutoConnect = true;
                break;
            case DeviceKind.Rotator:
                settings.Rotor!.Link = LinkKind.Station;
                settings.Rotor.AutoConnect = true;
                break;
            case DeviceKind.Ultrabeam:
                settings.Antenna!.Port = AntennaViewModel.RemotePort;
                break;
            default:
                settings.Radio!.Port = RadioViewModel.RemotePort;
                if (shared.CivAddress is > 0 and <= 0xDF)
                {
                    settings.Radio.Address = shared.CivAddress;
                    settings.Radio.Model = RadioProfile.For(shared.Kind).Name;
                }
                break;
        }
        return Insert(settings);
    }

    /// <summary>Vero se un dispositivo della base usa già quell'apparato di quella stazione.</summary>
    public bool UsesRemote(string host, string deviceId) => Settings.Devices!.Any(d =>
    {
        IStationAddress? a = (IStationAddress?)d.Yaesu ?? (IStationAddress?)d.Rotor ?? (IStationAddress?)d.Antenna ?? d.Radio;
        return a != null && a.StationDevice == deviceId && string.Equals(a.StationHost, host, StringComparison.OrdinalIgnoreCase);
    });

    // ---------- Configurazione dei dispositivi ----------

    public IDeviceViewModel Add(DeviceKind kind) => Insert(DeviceCatalog.Create(kind, Settings.Devices!));

    private IDeviceViewModel Insert(DeviceSettings settings)
    {
        Settings.Devices!.Add(settings);
        var model = Create(settings);
        Devices.Add(model);
        DevicesChanged();
        SelectedTab = Devices.Count - 1;
        Raise(nameof(Current));
        // Le radio Icom nuove partono simulate; gli altri aspettano che si scelga il collegamento.
        model.ConnectAtStartup();
        if (model is IHasCatPorts cat) cat.Cat.StartCatPorts();
        return model;
    }

    /// <summary>Scollega e toglie il dispositivo. Le sue memorie sul PC restano.</summary>
    public void Remove(IDeviceViewModel model)
    {
        var index = Devices.IndexOf(model);
        if (index < 0) return;
        var selected = Current;
        model.StopAll();
        Devices.RemoveAt(index);
        Settings.Devices!.Remove(model.Device);
        model.Dispose();
        DevicesChanged();
        Reselect(selected, index);
    }

    public void Move(IDeviceViewModel model, int direction)
    {
        var from = Devices.IndexOf(model);
        var to = from + direction;
        if (from < 0 || to < 0 || to >= Devices.Count) return;
        var selected = Current;
        Devices.Move(from, to);
        Settings.Devices!.Remove(model.Device);
        Settings.Devices.Insert(to, model.Device);
        DevicesChanged();
        Reselect(selected, to);
    }

    /// <summary>Falso se il nome è vuoto o già usato da un altro dispositivo.</summary>
    public bool Rename(IDeviceViewModel model, string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || name.Length > 24 ||
            Devices.Any(d => !ReferenceEquals(d, model) && string.Equals(d.TabName, name, StringComparison.CurrentCultureIgnoreCase)))
            return false;
        if (name == model.Device.Name) return true;
        model.Device.Name = name;
        model.RaiseName();
        DevicesChanged();
        return true;
    }

    private void Reselect(IDeviceViewModel? selected, int fallback)
    {
        var index = selected == null ? -1 : Devices.IndexOf(selected);
        Settings.SelectedTab = index >= 0 ? index : Math.Clamp(fallback, 0, Math.Max(0, Devices.Count - 1));
        UpdateTabSelection();
        Raise(nameof(SelectedTab));
        Raise(nameof(Current));
    }

    /// <summary>Dice a ogni radio se la sua scheda è quella aperta (per «Auto-muto»).</summary>
    private void UpdateTabSelection()
    {
        for (var i = 0; i < Devices.Count; i++)
            if (Devices[i] is IAutoMuteDevice device) device.IsTabSelected = i == Settings.SelectedTab;
    }

    private void DevicesChanged()
    {
        UpdateTabSelection();
        foreach (var antenna in Antennas) antenna.RadiosChanged();
        Raise(nameof(HasNoDevices));
        Raise(nameof(AnyTransmitting));
        Save();
    }

    public void Save() => Store.Save("impostazioni.json", Settings);

    // ---------- Tutti insieme ----------

    /// <summary>Riporta tutte le radio in ricezione, ferma CW, voce e i rotori.</summary>
    public void StopAll()
    {
        // Prima gli apparati che possono essere lontani, dove nessuno arriva a mano.
        foreach (var device in Devices.OrderBy(d => d is RadioViewModel ? 1 : 0)) device.StopAll();
    }

    public void ConnectAtStartup()
    {
        foreach (var device in Devices) device.ConnectAtStartup();
        // Le porte CAT che erano attive si riaprono.
        foreach (var device in Devices.OfType<IHasCatPorts>()) device.Cat.StartCatPorts();
        Knob.Retarget();
        Knob.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _program?.Dispose();
        // Prima la manopola: se aveva avviato la trasmissione, le radio sono ancora collegate.
        Knob.Dispose();
        // Poi le antenne, che osservano le radio.
        foreach (var antenna in Antennas.ToList()) antenna.Dispose();
        foreach (var device in Devices.Where(d => d is not AntennaViewModel)) device.Dispose();
        Save();
    }
}
