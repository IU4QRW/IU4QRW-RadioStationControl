using System.Windows.Threading;
using DualRigControl.Cat;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Digital;
using DualRigControl.Localization;
using DualRigControl.Storage;

namespace DualRigControl.ViewModels;

/// <summary>
/// La scheda «Log4OM»: porte CAT (virtuali, come le porte ausiliarie delle radio) su cui Log4OM, o un altro programma
/// per Yaesu FT-991, legge frequenza e modo della <b>radio della scheda selezionata</b>: cambiando scheda, il programma
/// segue la nuova radio senza cambiare porta. Sulle schede che non sono radio (rotore, antenna, modi digitali…) resta
/// l'ultima radio. Si può cambiare frequenza e modo; il PTT non passa mai.
/// </summary>
public sealed class Log4OmFollowViewModel : ObservableObject, IDeviceViewModel, IHasCatPorts, ICatRadio
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private ITciRadio? _followed;
    private string _followedText = "";

    private readonly FollowSettings _settings;
    private TciServer? _server;
    private string _tciStatus = "";

    public Log4OmFollowViewModel(DeviceSettings device, Dispatcher dispatcher)
    {
        Device = device;
        _dispatcher = dispatcher;
        var settings = _settings = device.Follow ??= new FollowSettings();
        // La 50001 delle prime versioni la usa AnyDesk: si passa alla nuova porta e il server si riaccende.
        if (settings.TciPort == 50001)
        {
            settings.TciPort = FollowSettings.DefaultTciPort;
            settings.TciEnabled = true;
        }
        Cat = new CatPortManager(this, settings.CatPorts, () => false, _ => { }) { ShowPtt = false };
        TciRadio = new FollowedTciRadio(() => _followed, Cat);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => RefreshText(), dispatcher);
        _timer.Start();
    }

    public DeviceSettings Device { get; }
    public string TabName => Device.Name;
    public void RaiseName() => Raise(nameof(TabName));

    // ---------- La radio seguita ----------

    /// <summary>La radio di cui Log4OM legge frequenza e modo in questo momento.</summary>
    public ITciRadio? Followed => _followed;

    /// <summary>Da ora si segue questa radio (null = nessuna).</summary>
    public void Follow(ITciRadio? radio)
    {
        if (ReferenceEquals(radio, _followed)) return;
        _followed = radio;
        Raise(nameof(Followed));
        Raise(nameof(FollowedName));
        RefreshText();
    }

    public string FollowedName => _followed?.Name ?? L.T("nessuna radio");

    /// <summary>«144.360.000 · USB», aggiornato mentre la radio cambia.</summary>
    public string FollowedText
    {
        get => _followedText;
        private set => Set(ref _followedText, value);
    }

    private void RefreshText()
    {
        FollowedText = _followed switch
        {
            null => "",
            { IsOnline: false } => L.T("non collegata"),
            var radio => $"{Scales.FormatFrequency(radio.Frequency)} · {radio.TciMode.ToUpperInvariant()}",
        };
    }

    /// <summary>La risposta a un comando che Log4OM manda sulla porta (null = nessuna).</summary>
    public string? Handle(string command) => FollowCat.Answer(command, _followed);

    // ---------- Dispositivo ----------

    // ---------- TCI: Log4OM con «CAT Engine» TCIProtocol ----------

    /// <summary>La radio che il server TCI mostra: sempre quella della scheda selezionata.</summary>
    public ITciRadio TciRadio { get; }

    public int TciPort => _settings.TciPort is >= 1024 and <= 65535 ? _settings.TciPort : FollowSettings.DefaultTciPort;

    public string TciPortText
    {
        get => TciPort.ToString();
        set
        {
            _settings.TciPort = int.TryParse(value, out var port) && port is >= 1024 and <= 65535 ? port : FollowSettings.DefaultTciPort;
            Raise();
            if (_server != null) StartTci(TciPort);
        }
    }

    public bool IsTci
    {
        get => _server != null;
        set
        {
            if (value == (_server != null)) return;
            _settings.TciEnabled = value;
            if (value) StartTci(TciPort);
            else StopTci();
            Raise();
        }
    }

    /// <summary>«TCI attivo: in Log4OM…» o quanti programmi sono collegati.</summary>
    public string TciStatus
    {
        get => _tciStatus;
        private set => Set(ref _tciStatus, value);
    }

    public TciServer? Server => _server;

    /// <summary>Apre il server TCI sulla porta (0 = una libera, per le prove).</summary>
    public void StartTci(int port)
    {
        StopTci();
        var server = new TciServer(TciRadio, _dispatcher);
        try
        {
            server.Start(port);
        }
        catch (System.Net.Sockets.SocketException)
        {
            server.Dispose();
            _settings.TciEnabled = false;
            Raise(nameof(IsTci));
            TciStatus = L.F($"La porta {port} è già usata da un altro programma: scegline un'altra.");
            return;
        }
        server.Changed += () => _dispatcher.BeginInvoke(() => ShowTci(server));
        _server = server;
        Raise(nameof(IsTci));
        ShowTci(server);
    }

    private void ShowTci(TciServer server)
    {
        if (!ReferenceEquals(server, _server)) return;
        TciStatus = server.ClientCount > 0
            ? L.F($"{server.ClientCount} programma collegato (porta {server.Port}).")
            : L.F($"TCI attivo: in Log4OM indirizzo 127.0.0.1, porta {server.Port}.");
    }

    private void StopTci()
    {
        var server = _server;
        _server = null;
        if (server == null) return;
        server.Dispose();
        TciStatus = "";
        Raise(nameof(IsTci));
    }

    public bool IsTransmitting => false;
    public void StopAll() { }

    /// <summary>All'avvio riapre il server TCI se era acceso (di base lo è).</summary>
    public void ConnectAtStartup()
    {
        if (_settings.TciEnabled && _server == null) StartTci(TciPort);
    }

    public void ToggleTransmit() { }
    public void TuneSteps(int steps) { }

    public IEnumerable<string> ComPorts =>
        Cat.CatPorts.SelectMany(c => new[] { c.Settings.Port, c.Settings.ProgramPort }).Where(p => p.Length > 0);

    public void Dispose()
    {
        _timer.Stop();
        StopTci();
        Cat.StopAllCatPorts();
    }

    // ---------- Porte CAT ----------

    public CatPortManager Cat { get; }

    /// <summary>La vista decide come chiedere conferma.</summary>
    public Func<string, string, bool> Confirm
    {
        get => Cat.Confirm;
        set => Cat.Confirm = value;
    }

    string ICatRadio.Name => TabName;

    public string CatHelpText =>
        L.T("Log4OM (o un altro programma per Yaesu FT-991) legge frequenza e modo della radio della scheda selezionata.\n\n") +
        L.T("1. Scegli per la riga il numero COM e premi «Attiva» (o «Crea e attiva tutte»).\n") +
        L.T("2. In Log4OM, nella configurazione della radio, scegli OmniRig o Hamlib con la radio «Yaesu FT-991», quella COM e la velocità della riga.\n\n") +
        L.T("Cambiando scheda (per esempio dall'IC-9700 all'IC-7300) Log4OM segue la nuova radio senza cambiare porta; sulle schede\n") +
        L.T("che non sono radio resta l'ultima. Cambiando frequenza o modo in Log4OM cambiano nella radio; il PTT non passa mai.\n") +
        L.T("Per creare le porte serve il driver gratuito com0com.");

    public int FirstSuggestedCom => 51;
    public bool ShowCatEcho => false;

    ICatBridge ICatRadio.CreateCatBridge(CatPortViewModel port, ICivTransport transport) =>
        new YaesuCatBridge(transport, command => _dispatcher.InvokeAsync(() => Handle(command)).Task);

    void ICatRadio.ReleaseExternalPtt(CatPortViewModel? port) { }
}
