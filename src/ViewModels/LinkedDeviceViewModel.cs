using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

public sealed record LinkChoice(LinkKind Kind, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Un dispositivo collegato via COM a questo PC, via stazione remota o simulato (FT-991A e rotore): qui
/// stanno il collegamento, le impostazioni comuni e ciò che arriva dalla stazione.
/// </summary>
public abstract class LinkedDeviceViewModel : ObservableObject, IDeviceViewModel
{
    private readonly ILinkSettings _settings;
    private IStationLink? _connecting;
    private PortOption? _selectedCom;
    private int _noticeNumber;
    private string _status = "";

    protected LinkedDeviceViewModel(DeviceSettings device, ILinkSettings settings, AppSettings app, Dispatcher dispatcher)
    {
        Device = device;
        _settings = settings;
        App = app;
        Dispatcher = dispatcher;
        Station = new StationTarget((IStationAddress)settings, device.Kind);
        ConnectCommand = new RelayCommand(() =>
        {
            if (IsOpen) Disconnect();
            else _ = ConnectAsync();
        });
        RefreshComPorts();
    }

    public DeviceSettings Device { get; }
    public string Name => Device.Name;
    public string TabName => Device.Name;
    public void RaiseName()
    {
        Raise(nameof(Name));
        Raise(nameof(TabName));
    }

    protected AppSettings App { get; }
    protected Dispatcher Dispatcher { get; }
    /// <summary>L'apparato di una stazione remota.</summary>
    public StationTarget Station { get; }
    /// <summary>Il collegamento attivo.</summary>
    protected IStationLink? Link { get; private set; }
    protected StationState State { get; private set; } = new();
    protected bool HasState { get; private set; }

    /// <summary>Vero se la porta COM è assegnata a un altro dispositivo.</summary>
    public Func<string, bool> PortUsedElsewhere { get; set; } = _ => false;

    public ICommand ConnectCommand { get; }

    public bool IsConnected => Link != null;
    public bool IsOpen => Link != null || _connecting != null;
    public bool IsClosed => !IsOpen;
    public string ConnectText => _connecting != null ? L.T("Annulla") : Link != null ? L.T("Scollega") : L.T("Collega");

    public string Status { get => _status; set => Set(ref _status, value); }

    // ---------- Tipo di collegamento ----------

    private static readonly LinkChoice[] CommonChoices =
    {
        new(LinkKind.Com, L.T("Porta COM di questo PC")),
        new(LinkKind.Station, L.T("Stazione remota (VPN)")),
        new(LinkKind.Demo, L.T("Simulato (demo)")),
    };

    public virtual LinkChoice[] LinkChoices => CommonChoices;

    public LinkChoice SelectedLink
    {
        get => LinkChoices.FirstOrDefault(c => c.Kind == _settings.Link) ?? LinkChoices[0];
        set
        {
            if (value == null || IsOpen || value.Kind == _settings.Link) return;
            _settings.Link = value.Kind;
            Raise();
            foreach (var name in new[] { nameof(IsComLink), nameof(IsStationLink), nameof(IsNetworkLink) }) Raise(name);
            OnLinkChanged();
        }
    }

    protected virtual void OnLinkChanged() { }

    public bool IsComLink => _settings.Link == LinkKind.Com;
    public bool IsStationLink => _settings.Link == LinkKind.Station;
    public bool IsDemo => _settings.Link == LinkKind.Demo;
    public bool IsNetworkLink => _settings.Link == LinkKind.Network;

    // ---------- Collegamento diretto in rete ----------

    /// <summary>L'indirizzo; si può incollare anche com'è scritto nel browser (http://…:88/pagina).</summary>
    public string NetHost
    {
        get => (_settings as INetworkLinkSettings)?.NetHost ?? "";
        set
        {
            if (_settings is not INetworkLinkSettings network) return;
            var text = (value ?? "").Trim();
            var scheme = text.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) text = text[(scheme + 3)..];
            text = text.Split('/')[0];
            if (text.Split(':') is [var host, var port] && int.TryParse(port, out var number) && number is > 0 and <= 65535)
            {
                text = host;
                network.NetPort = number;
                Raise(nameof(NetPortText));
            }
            network.NetHost = text;
            Raise();
        }
    }

    public string NetPortText
    {
        get => (_settings as INetworkLinkSettings)?.NetPort.ToString() ?? "";
        set
        {
            if (_settings is INetworkLinkSettings network && int.TryParse(value, out var port) && port is > 0 and <= 65535)
                network.NetPort = port;
            Raise();
        }
    }

    /// <summary>Il collegamento diretto in rete, se l'apparato lo ha; null se manca qualcosa (lo dice lo stato).</summary>
    protected virtual IStationLink? OpenNetwork() => null;

    public bool AutoConnect
    {
        get => _settings.AutoConnect;
        set { _settings.AutoConnect = value; Raise(); }
    }

    // ---------- Porta COM di questo PC ----------

    public ObservableCollection<PortOption> SerialChoices { get; } = new();

    public PortOption? SelectedCom
    {
        get => _selectedCom;
        set
        {
            if (value == null || !Set(ref _selectedCom, value)) return;
            _settings.ComPort = value.Port;
        }
    }

    /// <summary>Le velocità fra cui scegliere.</summary>
    public abstract int[] Bauds { get; }

    public int ComBaud
    {
        get => _settings.ComBaud;
        set { _settings.ComBaud = value; Raise(); }
    }

    public void RefreshComPorts()
    {
        var wanted = _settings.ComPort;
        SerialChoices.Clear();
        SerialChoices.Add(new PortOption(L.T("Scegli la porta…"), ""));
        foreach (var port in SerialTransport.AvailablePorts()) SerialChoices.Add(new PortOption(port, port));
        if (SerialChoices.All(p => p.Port != wanted)) SerialChoices.Add(new PortOption(wanted + " (assente)", wanted));
        _selectedCom = SerialChoices.First(p => p.Port == wanted);
        Raise(nameof(SelectedCom));
    }

    public virtual IEnumerable<string> ComPorts =>
        _settings.Link == LinkKind.Com && _settings.ComPort.Length > 0 ? new[] { _settings.ComPort } : Array.Empty<string>();

    // ---------- Collegamento ----------

    /// <summary>Apre la porta COM (o il simulatore) con una stazione interna a questo PC.</summary>
    protected abstract LocalStationLink OpenLocal(bool demo);
    protected abstract void OnState(StationState state);
    protected virtual void OnAudio(byte[] pcm) { }
    protected virtual void OnConnected() { }
    /// <summary>Prima di lasciare il collegamento: si ferma ciò che questa scheda ha avviato.</summary>
    protected virtual void OnDisconnecting() { }
    protected virtual void OnDisconnected() { }
    /// <summary>Aggiorna tutte le proprietà mostrate.</summary>
    protected abstract void RaiseState();

    private IStationLink? Open()
    {
        switch (_settings.Link)
        {
            case LinkKind.Station:
                if (Station.Problem() is { } missing)
                {
                    Status = missing;
                    return null;
                }
                Store.Save("impostazioni.json", App);
                return RemoteStationLink.Open(_settings.Host, _settings.Port, Station.GetPassword(),
                    ((IStationAddress)_settings).StationDevice, Device.Kind, App.BaseId, Station.Chosen, Station.User);
            case LinkKind.Com:
                if (_settings.ComPort.Length == 0)
                {
                    Status = L.T("Scegli la porta COM, poi premi «Collega».");
                    return null;
                }
                if (PortUsedElsewhere(_settings.ComPort))
                {
                    Status = L.F($"{_settings.ComPort} è già assegnata a un altro dispositivo.");
                    return null;
                }
                return OpenLocal(false);
            case LinkKind.Network:
                return OpenNetwork();
            default:
                return OpenLocal(true);
        }
    }

    public async Task ConnectAsync()
    {
        if (IsOpen) return;
        IStationLink? link;
        try { link = Open(); }
        catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
        {
            Status = _settings.Link != LinkKind.Com ? StationErrors.Explain(ex, _settings.Host, _settings.Port)
                : L.F($"Impossibile aprire {_settings.ComPort}. {ex.Message}");
            return;
        }
        if (link == null) return;

        link.StateReceived += state => Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(link, Link)) Apply(state);
        });
        link.AudioReceived += pcm =>
        {
            if (ReferenceEquals(link, Link)) OnAudio(pcm);
        };
        link.Failed += message => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(link, Link)) return;
            Disconnect();
            Status = message;
        });

        _connecting = link;
        Status = _settings.Link == LinkKind.Station ? L.F($"Collegamento alla stazione {_settings.Host}…") : L.T("Collegamento…");
        RaiseConnection();
        try
        {
            await link.Ready;
        }
        catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
        {
            link.Dispose();
            if (!ReferenceEquals(_connecting, link)) return;
            _connecting = null;
            Status = StationErrors.Explain(ex, _settings.Host, _settings.Port);
            RaiseConnection();
            return;
        }
        if (!ReferenceEquals(_connecting, link))
        {
            link.Dispose();
            return;
        }
        _connecting = null;
        Link = link;
        HasState = false;
        _noticeNumber = 0;
        Status = _settings.Link switch
        {
            LinkKind.Station => L.F($"Collegato alla stazione {_settings.Host}."),
            LinkKind.Com => L.F($"Aperta {_settings.ComPort}."),
            LinkKind.Network => L.F($"Controller in rete: {NetHost}, porta {NetPortText}."),
            _ => L.T("Dimostrazione: apparato finto, nulla viene trasmesso o mosso."),
        };
        OnConnected();
        RaiseConnection();
    }

    public void Disconnect()
    {
        var pending = _connecting;
        _connecting = null;
        pending?.Dispose();
        var link = Link;
        if (link != null) OnDisconnecting();
        Link = null;
        link?.Dispose();
        State = new StationState();
        HasState = false;
        Station.SetRemote(false, "");
        OnDisconnected();
        Status = L.T("Scollegato.");
        RaiseConnection();
        RaiseState();
    }

    private void RaiseConnection()
    {
        Raise(nameof(IsConnected));
        Raise(nameof(IsOpen));
        Raise(nameof(IsClosed));
        Raise(nameof(ConnectText));
        RaiseState();
        CommandManager.InvalidateRequerySuggested();
    }

    private void Apply(StationState state)
    {
        State = state;
        HasState = true;
        if (IsStationLink) Station.SetRemote(true, state.AppVersion);
        if (state.NoticeNumber != _noticeNumber)
        {
            _noticeNumber = state.NoticeNumber;
            if (state.Notice.Length > 0) Status = (IsStationLink ? L.T("Stazione: ") : "") + state.Notice;
        }
        OnState(state);
        RaiseState();
    }

    public abstract bool IsTransmitting { get; }
    public abstract void StopAll();
    public virtual void ToggleTransmit() { }
    public virtual void TuneSteps(int steps) { }

    public virtual void ConnectAtStartup()
    {
        if (_settings.AutoConnect) _ = ConnectAsync();
    }

    public virtual void Dispose() => Disconnect();
}
