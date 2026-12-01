using System.Collections.ObjectModel;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>La scelta, in una scheda della stazione base, dell'apparato di una stazione remota.</summary>
public sealed class StationTarget : ObservableObject
{
    private readonly IStationAddress _address;
    private SharedDeviceInfo? _selected;
    private string _message = "";
    private bool _busy;

    public StationTarget(IStationAddress address, DeviceKind kind)
    {
        _address = address;
        Kind = kind;
        ListCommand = new RelayCommand(_ => { _ = ListAsync(); }, _ => !_busy);
        if (address.StationDevice.Length > 0)
        {
            _selected = new SharedDeviceInfo(address.StationDevice, kind, L.T("(quello scelto in precedenza)"));
            Devices.Add(_selected);
        }
    }

    public DeviceKind Kind { get; }
    private string _remoteVersion = "";
    private bool _linked;

    /// <summary>La versione del programma sulla stazione remota (vuota se non collegati o se è una versione che non la dice).</summary>
    public string RemoteVersion => _remoteVersion;

    /// <summary>Da chiamare quando ci si collega alla stazione (con la sua versione, vuota se non la dice) e quando ci si scollega.</summary>
    public void SetRemote(bool linked, string version)
    {
        version = linked ? version ?? "" : "";
        if (_linked == linked && _remoteVersion == version) return;
        _linked = linked;
        _remoteVersion = version;
        Raise(nameof(RemoteVersion));
        Raise(nameof(VersionText));
        Raise(nameof(VersionDiffers));
    }

    /// <summary>La versione del programma sulla stazione, sempre visibile da collegati (vuota altrimenti).</summary>
    public string VersionText => !_linked ? ""
        : _remoteVersion.Length == 0 ? L.T("Programma della stazione: versione non indicata (precedente alla 1.15)")
        : _remoteVersion == AppInfo.Version ? L.F($"Programma della stazione: versione {_remoteVersion}")
        : L.F($"Programma della stazione: versione {_remoteVersion} (questo PC: {AppInfo.Version})");

    /// <summary>Vero se la stazione ha un'altra versione del programma (o non la dice).</summary>
    public bool VersionDiffers => _linked && _remoteVersion != AppInfo.Version;

    /// <summary>Il promemoria sotto il nome della stazione.</summary>
    public string Hint =>
        L.T("Prima attiva la VPN e avvia la «Stazione remota» su quel PC. Se lì c'è un solo apparato di questo tipo, l'elenco non serve.");

    public string Host
    {
        get => _address.StationHost;
        set
        {
            var host = (value ?? "").Trim();
            if (host == _address.StationHost) return;
            _address.StationHost = host;
            Forget();
            Raise();
        }
    }

    public string PortText
    {
        get => _address.StationPort.ToString();
        set
        {
            if (int.TryParse(value, out var port) && port is > 0 and <= 65535) _address.StationPort = port;
            Raise();
        }
    }

    /// <summary>Il nome utente sulla stazione.</summary>
    public string User
    {
        get => _address.StationUser;
        set
        {
            var user = (value ?? "").Trim();
            if (user.Length == 0) user = RemoteProtocol.DefaultUser;
            if (user != _address.StationUser) _address.StationUser = user;
            Raise();
        }
    }

    public string GetPassword() => Secrets.Unprotect(_address.StationSecret);
    public void SetPassword(string password) => _address.StationSecret = Secrets.Protect(password);

    public ObservableCollection<SharedDeviceInfo> Devices { get; } = new();

    public SharedDeviceInfo? SelectedDevice
    {
        get => _selected;
        set
        {
            if (value == null || !Set(ref _selected, value)) return;
            _address.StationDevice = value.Id;
        }
    }

    public string Message { get => _message; private set => Set(ref _message, value); }

    public ICommand ListCommand { get; }

    /// <summary>Un'altra stazione: l'apparato scelto non vale più.</summary>
    private void Forget()
    {
        _address.StationDevice = "";
        _selected = null;
        Devices.Clear();
        Raise(nameof(SelectedDevice));
    }

    /// <summary>L'apparato è stato individuato durante il collegamento.</summary>
    public void Chosen(string deviceId) => _address.StationDevice = deviceId;

    /// <summary>I dati bastano per collegarsi?</summary>
    public string? Problem() => _address.StationHost.Length == 0 || GetPassword().Length == 0
        ? L.T("Scrivi l'indirizzo VPN del PC remoto e la password della stazione.")
        : null;

    public async Task ListAsync()
    {
        if (Problem() is { } problem)
        {
            Message = problem;
            return;
        }
        _busy = true;
        Message = L.T("Leggo l'elenco…");
        try
        {
            var list = await Task.Run(() => StationClient.ListAsync(Host, _address.StationPort, GetPassword(), User));
            var matching = list.Where(d => d.Kind == Kind).ToList();
            var wanted = _address.StationDevice;
            _selected = null;
            Devices.Clear();
            foreach (var device in matching) Devices.Add(device);
            SelectedDevice = matching.FirstOrDefault(d => d.Id == wanted) ?? (matching.Count == 1 ? matching[0] : null);
            Raise(nameof(SelectedDevice));
            Message = matching.Count == 0 ? L.F($"La stazione non condivide nessun {DeviceCatalog.Info(Kind).Title}.")
                : SelectedDevice == null ? L.T("Scegli l'apparato dall'elenco.") : L.T("Elenco letto.");
        }
        catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
        {
            Message = StationErrors.Explain(ex, Host, _address.StationPort);
        }
        finally
        {
            _busy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
