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
        DigitalRadiosChanged();
        Settings.SelectedTab = Math.Clamp(Settings.SelectedTab, 0, Math.Max(0, Devices.Count - 1));
        UpdateTabSelection();
        RefreshRotorLinks();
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

    /// <summary>Le radio che la scheda «Modi digitali» può usare (Icom e FT-991A).</summary>
    private IReadOnlyList<DigitalRadio> DigitalRadios() =>
        Devices.Where(d => d is Digital.ITciRadio).Select(d => new DigitalRadio(d.Device.Id, d.TabName, (Digital.ITciRadio)d)).ToList();

    private void DigitalRadiosChanged()
    {
        foreach (var tab in Devices.OfType<DigitalModesViewModel>()) tab.RadiosChanged();
    }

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
                rotor.RadiosProvider = RadiosForRotors;
                rotor.RadioLinksChanged += UpdateRotorLinks;
                model = rotor;
                break;
            case DeviceKind.Ultrabeam:
                var antenna = new AntennaViewModel(device.Antenna!, _dispatcher, AntennaRadios, device);
                antenna.IsPortInUse = port => UsedByOther(antenna, port);
                antenna.BaseId = () => Settings.BaseId;
                model = antenna;
                break;
            case DeviceKind.DigitalModes:
                model = new DigitalModesViewModel(device, Settings, _dispatcher, DigitalRadios);
                break;
            case DeviceKind.Log4OmFollow:
                var follow = new Log4OmFollowViewModel(device, _dispatcher);
                follow.Cat.IsRadioPort = IsApparatusPort;
                follow.Cat.StationPorts = AllCatPorts;
                model = follow;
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
        // La scheda «Log4OM» ha solo porte CAT per programmi: non sono porte di un apparato.
        Log4OmFollowViewModel => false,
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
        RetargetFollowers();
    }

    /// <summary>
    /// Le schede «Log4OM» seguono la radio della scheda aperta; sulle schede che non sono radio restano sull'ultima
    /// (o, se non c'è più, sulla prima radio).
    /// </summary>
    private void RetargetFollowers()
    {
        var radios = Devices.OfType<Digital.ITciRadio>().ToList();
        var selected = Settings.SelectedTab >= 0 && Settings.SelectedTab < Devices.Count ? Devices[Settings.SelectedTab] as Digital.ITciRadio : null;
        foreach (var follower in Devices.OfType<Log4OmFollowViewModel>())
        {
            var kept = follower.Followed is { } old && radios.Contains(old) ? old : null;
            follower.Follow(selected ?? kept ?? radios.FirstOrDefault());
        }
    }

    /// <summary>Le radio per la scheda del rotore (Icom e FT-991A), con il nome della loro scheda.</summary>
    private IEnumerable<(string Id, string Name)> RadiosForRotors() =>
        Devices.Where(d => d is RadioViewModel or YaesuViewModel).Select(d => (d.Device.Id, d.TabName));

    /// <summary>Ogni radio mostra i rotori che le sono associati (il widget di puntamento compare solo se ce n'è almeno uno).</summary>
    private void UpdateRotorLinks()
    {
        var rotors = Devices.OfType<RotatorViewModel>().ToList();
        foreach (var radio in Devices.OfType<IRotorAssociated>())
        {
            var id = ((IDeviceViewModel)radio).Device.Id;
            radio.Rotors.Set(rotors.Where(r => r.IsAssociatedWith(id)).ToList());
        }
    }

    private void RefreshRotorLinks()
    {
        foreach (var rotor in Devices.OfType<RotatorViewModel>()) rotor.RefreshRadioLinks();
        UpdateRotorLinks();
    }

    private void DevicesChanged()
    {
        RefreshRotorLinks();
        UpdateTabSelection();
        foreach (var antenna in Antennas) antenna.RadiosChanged();
        DigitalRadiosChanged();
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

    // ---------- Alla chiusura: ritira le antenne e parcheggia i rotori (solo se scelto) ----------

    /// <summary>Quanto si aspetta al massimo che antenne e rotori finiscano (poi si chiude comunque).</summary>
    public const int ExitActionsLimitMs = 4 * 60 * 1000;

    private IEnumerable<AntennaViewModel> AntennasToRetract() => Antennas.Where(a => a.RetractOnExit && a.IsLinked);

    private IEnumerable<RotatorViewModel> RotorsToPark() =>
        Devices.OfType<RotatorViewModel>().Where(r => r.ParkOnExit && r.RotatorReady && r.Device.Rotor?.ParkDegrees != null);

    private IEnumerable<IDeviceViewModel> RadiosToPowerOff() => Devices.Where(d =>
        d is RadioViewModel { PowerOffOnExit: true, IsOnline: true } or YaesuViewModel { PowerOffOnExit: true, IsOnline: true });

    /// <summary>Vero se chiudendo c'è qualcosa da ritirare, parcheggiare o spegnere.</summary>
    public bool HasExitActions => AntennasToRetract().Any() || RotorsToPark().Any() || RadiosToPowerOff().Any();

    private static Task<bool> PowerOffAsync(IDeviceViewModel radio) => radio switch
    {
        RadioViewModel icom => icom.PowerOffForExitAsync(),
        YaesuViewModel yaesu => yaesu.PowerOffForExitAsync(),
        _ => Task.FromResult(false),
    };

    /// <summary>
    /// Alla chiusura: prima le radio tornano in ricezione, poi le antenne scelte si ritirano e i rotori scelti vanno
    /// al parcheggio, e si aspetta che finiscano. <paramref name="progress"/> riceve il testo da mostrare.
    /// Restituisce vero se tutto è finito; falso se si è scaduto il tempo, annullato o un comando non è partito.
    /// </summary>
    public async Task<bool> RunExitActionsAsync(Action<string> progress, CancellationToken cancel)
    {
        // Le radio in ricezione prima di muovere l'antenna (che altrimenti rifiuta, se una trasmette).
        foreach (var device in Devices.Where(d => d is not RotatorViewModel and not AntennaViewModel)) device.StopAll();
        await Task.Delay(500, CancellationToken.None);
        var antennas = AntennasToRetract().ToList();
        var rotors = RotorsToPark().ToList();
        var everythingStarted = true;
        foreach (var antenna in antennas)
        {
            progress(L.F($"Ritiro degli elementi: {antenna.TabName}…"));
            if (!await antenna.RetractForExitAsync()) everythingStarted = false;
        }
        foreach (var rotor in rotors)
        {
            progress(L.F($"Parcheggio del rotore: {rotor.TabName}…"));
            if (!rotor.ParkForExit()) everythingStarted = false;
        }
        // Poi le radio scelte si spengono (è rapido: si fa anche se poi si preme «Chiudi subito»).
        foreach (var radio in RadiosToPowerOff().ToList())
        {
            progress(L.F($"Spegnimento della radio: {radio.TabName}…"));
            if (!await PowerOffAsync(radio)) everythingStarted = false;
        }
        var started = Environment.TickCount64;
        // Si aspetta che il movimento sia davvero cominciato (lo stato arriva con qualche istante di ritardo).
        await Task.Delay(1500, CancellationToken.None);
        while (!cancel.IsCancellationRequested && Environment.TickCount64 - started < ExitActionsLimitMs)
        {
            // Un apparato che non risponde più non si aspetta: non finirebbe mai.
            var waiting = antennas.Where(a => a.IsLinked && !a.IsRetractedAndStill).Select(a => a.TabName)
                .Concat(rotors.Where(r => r.RotatorReady && !r.IsParked).Select(r => r.TabName)).ToList();
            if (waiting.Count == 0) return everythingStarted;
            var names = string.Join(", ", waiting);
            progress(L.F($"Aspetto che finiscano: {names}…"));
            try { await Task.Delay(500, cancel); }
            catch (OperationCanceledException) { break; }
        }
        return false;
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
