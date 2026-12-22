using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using DualRigControl.Cat;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Una porta CAT aperta verso un programma esterno, in CI-V (Icom) o nel linguaggio Yaesu.</summary>
public interface ICatBridge : IDisposable
{
    bool Echo { set; }
    event Action? CommandReceived;
    event Action<string>? Failed;
    void Start();
}

/// <summary>La radio a cui appartengono le porte CAT.</summary>
public interface ICatRadio
{
    string Name { get; }
    string CatHelpText { get; }
    /// <summary>Il primo numero COM proposto alle righe di questa radio.</summary>
    int FirstSuggestedCom { get; }
    /// <summary>L'eco dei comandi esiste solo sul bus CI-V Icom.</summary>
    bool ShowCatEcho { get; }
    ICatBridge CreateCatBridge(CatPortViewModel port, ICivTransport transport);
    /// <summary>La porta che stava trasmettendo si chiude, o i programmi non possono più trasmettere.</summary>
    void ReleaseExternalPtt(CatPortViewModel? port);
}

/// <summary>Porte CAT ausiliarie di una radio: altri programmi la comandano tramite porte COM (virtuali).</summary>
public sealed class CatPortManager : ObservableObject
{
    /// <summary>Le porte sempre presenti; se ne possono aggiungere altre.</summary>
    public const int StandardCatPorts = 6;
    public const int MaxCatPorts = 12;
    /// <summary>I numeri COM proposti per le porte da creare.</summary>
    private const int FirstOfferedCom = 10, LastOfferedCom = 60;
    /// <summary>STOP TX blocca il PTT esterno se un programma ha trasmesso da poco (un ciclo FT8 dura 30 s).</summary>
    private const int CatSuspendWindowMs = 60_000;

    private readonly ICatRadio _radio;
    private readonly List<CatPortSettings> _rows;
    private readonly Func<bool> _allowPtt;
    private readonly Action<bool> _setAllowPtt;
    private long _keyedAt = -CatSuspendWindowMs;
    private bool _suspended;
    private bool _managingPorts;
    private string _message = "";

    public CatPortManager(ICatRadio radio, List<CatPortSettings> rows, Func<bool> allowPtt, Action<bool> setAllowPtt)
    {
        _radio = radio;
        _rows = rows;
        _allowPtt = allowPtt;
        _setAllowPtt = setAllowPtt;
        // Finché non è inserita in una stazione, la radio conosce solo le proprie porte CAT.
        StationPorts = () => CatPorts.Select(p => (this, p));

        while (rows.Count < StandardCatPorts) rows.Add(new CatPortSettings());
        for (var i = 0; i < rows.Count; i++)
        {
            // Anche le due righe già pronte della versione precedente diventano generiche.
            var old = rows[i].Program is "Log4OM" or "WSJT-X" && rows[i].Port.Length == 0 && !rows[i].Enabled;
            if (rows[i].Program.Length == 0 || old) rows[i].Program = L.F($"Porta CAT {i + 1}");
        }
        foreach (var port in rows.Take(MaxCatPorts)) CatPorts.Add(new CatPortViewModel(this, port, CatPorts.Count + 1));

        AddCatPortCommand = new RelayCommand(_ => AddCatPort(), _ => CatPorts.Count < MaxCatPorts);
        RemoveCatRowCommand = new RelayCommand(_ => RemoveLastCatPort(),
            _ => CatPorts.Count > StandardCatPorts && !CatPorts[^1].Settings.Enabled);
        ActivateAllCatCommand = new RelayCommand(async () => await ActivateAllCatPortsAsync());
        RefreshCatCommand = new RelayCommand(RefreshCatChoices);
        ResumeCatPttCommand = new RelayCommand(() =>
        {
            IsCatPttSuspended = false;
            _keyedAt = -CatSuspendWindowMs;
        });
    }

    public string Name => _radio.Name;

    /// <summary>Il tasto «PTT dai programmi» si mostra (non nella scheda «Log4OM», che non trasmette mai).</summary>
    public bool ShowPtt { get; init; } = true;
    public string CatHelpText => _radio.CatHelpText;
    public bool ShowEcho => _radio.ShowCatEcho;

    public ObservableCollection<CatPortViewModel> CatPorts { get; } = new();
    public ObservableCollection<CatChoice> CatChoices { get; } = new();

    /// <summary>La vista decide come chiedere conferma all'utente.</summary>
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;

    /// <summary>Vero se la porta è quella di una radio o di un altro apparato (non va condivisa).</summary>
    public Func<string, bool> IsRadioPort { get; set; } = _ => false;

    /// <summary>Le porte CAT di tutte le radio: una stessa COM non può servire due righe.</summary>
    public Func<IEnumerable<(CatPortManager Owner, CatPortViewModel Port)>> StationPorts { get; set; }

    // Le operazioni sul sistema si possono sostituire: le prove automatiche non toccano le porte del PC.
    public Func<IReadOnlyList<PairRequest>, Task<string?>> PairCreator { get; set; } = VirtualPorts.CreateAsync;
    public Func<int, Task<string?>> PairRemover { get; set; } = VirtualPorts.RemoveAsync;
    public Func<bool> DriverInstalled { get; set; } = () => VirtualPorts.IsDriverInstalled;

    /// <summary>Come si apre la porta condivisa; le prove automatiche ne usano una finta.</summary>
    public Func<CatPortSettings, ICivTransport> CatTransportFactory { get; set; } = settings =>
        // DTR e RTS si alzano solo sulle porte com0com: su un cavo vero potrebbero comandare un PTT.
        new SerialTransport(settings.Port, settings.BaudRate, VirtualPorts.Pairs().Any(p => p.Contains(settings.Port)));

    public bool CatAllowPtt
    {
        get => _allowPtt();
        set
        {
            _setAllowPtt(value);
            if (!value && PttOwner != null) _radio.ReleaseExternalPtt(null);
            Raise();
        }
    }

    public bool IsCatPttSuspended
    {
        get => _suspended;
        private set => Set(ref _suspended, value);
    }

    public string CatMessage
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    /// <summary>La porta del programma che in questo momento tiene la radio in trasmissione.</summary>
    public CatPortViewModel? PttOwner { get; set; }

    /// <summary>Vero se ora un programma esterno può mandare in trasmissione.</summary>
    public bool MayKey => CatAllowPtt && !IsCatPttSuspended;

    /// <summary>Altri collegamenti di programmi esterni oltre alle porte COM (il server TCI).</summary>
    public Func<bool> OtherLinks { get; set; } = () => false;

    /// <summary>Un programma ha appena trasmesso.</summary>
    public void NoteKeyed() => _keyedAt = Environment.TickCount64;

    /// <summary>
    /// STOP TX: se un programma esterno ha trasmesso da poco, il suo PTT resta bloccato finché non lo si
    /// riattiva, altrimenti al ciclo successivo la radio tornerebbe in trasmissione. Vero se l'ha sospeso.
    /// </summary>
    public bool Suspend()
    {
        if (Environment.TickCount64 - _keyedAt >= CatSuspendWindowMs || (CatPorts.All(p => !p.IsActive) && !OtherLinks())) return false;
        IsCatPttSuspended = true;
        PttOwner = null;
        return true;
    }

    public ICommand AddCatPortCommand { get; }
    public ICommand RemoveCatRowCommand { get; }
    public ICommand ActivateAllCatCommand { get; }
    public ICommand RefreshCatCommand { get; }
    public ICommand ResumeCatPttCommand { get; }

    private void AddCatPort()
    {
        if (CatPorts.Count >= MaxCatPorts) return;
        var settings = new CatPortSettings { Program = L.F($"Porta CAT {CatPorts.Count + 1}") };
        _rows.Add(settings);
        CatPorts.Add(new CatPortViewModel(this, settings, CatPorts.Count + 1));
        RefreshCatChoices();
    }

    private void RemoveLastCatPort()
    {
        if (CatPorts.Count <= StandardCatPorts) return;
        var port = CatPorts[^1];
        StopCatPort(port);
        _rows.Remove(port.Settings);
        CatPorts.Remove(port);
    }

    // ---------- Elenco delle porte ----------

    /// <summary>Le porte COM viste da Windows (nessuna nelle prove, dove le coppie sono di esempio).</summary>
    private static string[] PresentPorts() => VirtualPorts.Override == null ? SerialTransport.AvailablePorts() : Array.Empty<string>();

    private static VirtualPair? FindPair(IEnumerable<VirtualPair> pairs, string port) =>
        port.Length == 0 ? null : pairs.FirstOrDefault(p => p.Contains(port));

    private static bool SamePort(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Porte COM esistenti che non appartengono a una coppia virtuale (radio, cavi, altri strumenti).</summary>
    private static HashSet<string> OtherDevices(IReadOnlyList<VirtualPair> pairs) =>
        PresentPorts().Where(p => FindPair(pairs, p) == null).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Propone un numero COM alle righe che non ne hanno, a partire da quello della radio.</summary>
    private void SuggestPorts(IReadOnlyList<VirtualPair> pairs, HashSet<string> devices)
    {
        var first = _radio.FirstSuggestedCom;
        for (var i = 0; i < CatPorts.Count; i++)
        {
            var row = CatPorts[i].Settings;
            if (row.ProgramPort.Length > 0 || row.Port.Length > 0) continue;
            for (var number = first + i; number <= LastOfferedCom; number++)
            {
                var name = $"COM{number}";
                var pair = FindPair(pairs, name);
                var ours = pair == null || VirtualPorts.ComNumber(pair.Other(name)) == number + VirtualPorts.AppSideOffset;
                if (!ours || devices.Contains(name) || StationPorts().Any(x => SamePort(x.Port.Settings.ProgramPort, name))) continue;
                row.ProgramPort = name;
                break;
            }
        }
    }

    /// <summary>Rilegge le porte presenti e aggiorna le scelte di tutte le righe.</summary>
    public void RefreshCatChoices()
    {
        var pairs = VirtualPorts.Pairs();
        var devices = OtherDevices(pairs);
        var driver = DriverInstalled();
        if (driver) SuggestPorts(pairs, devices);

        var virtualChoices = new SortedDictionary<int, CatChoice>();
        var otherChoices = new List<CatChoice>();
        void Offer(string port, string note) =>
            virtualChoices.TryAdd(VirtualPorts.ComNumber(port), new CatChoice(port, $"{port} · {note}"));

        // Le coppie esistenti: si indica la porta per il programma, anche se la riga usa l'altra estremità.
        foreach (var row in _rows)
            if (FindPair(pairs, row.ProgramPort) != null) Offer(row.ProgramPort, L.T("pronta"));
        foreach (var pair in pairs)
            if (!_rows.Any(r => pair.Contains(r.ProgramPort))) Offer(pair.ProgramSide, L.T("pronta"));
        if (driver)
            for (var number = FirstOfferedCom; number <= LastOfferedCom; number++)
            {
                var name = $"COM{number}";
                if (FindPair(pairs, name) == null && !devices.Contains(name)) Offer(name, L.T("da creare"));
            }
        foreach (var row in _rows.Where(r => r.ProgramPort.Length > 0))
            Offer(row.ProgramPort, devices.Contains(row.ProgramPort) ? L.T("occupata") : driver ? L.T("da creare") : L.T("non esiste"));

        foreach (var device in devices.Where(d => !IsRadioPort(d)).OrderBy(VirtualPorts.ComNumber))
            otherChoices.Add(new CatChoice(CatPortViewModel.AppKeyPrefix + device, L.F($"{device} · di altro programma")));
        foreach (var row in _rows.Where(r => r.ProgramPort.Length == 0 && r.Port.Length > 0))
            if (otherChoices.All(c => c.Key != CatPortViewModel.AppKeyPrefix + row.Port))
                otherChoices.Add(new CatChoice(CatPortViewModel.AppKeyPrefix + row.Port, L.F($"{row.Port} · di altro programma")));

        CatChoices.Clear();
        foreach (var choice in virtualChoices.Values.Concat(otherChoices)) CatChoices.Add(choice);
        foreach (var port in CatPorts)
        {
            // Dopo la ricarica la casella deve ritrovare la porta scelta.
            port.RaiseSelection();
            if (port.Bridge == null) port.Status = IdleStatus(port, pairs, driver);
        }

        CatMessage = driver
            ? L.F($"Driver com0com presente · coppie sul PC: {pairs.Count}. Nelle porte virtuali ogni programma può usare la velocità che vuole.")
            : pairs.Count > 0
                ? L.T("Non trovo gli strumenti di com0com: le porte già presenti si possono usare, ma l'app non può crearne o eliminarne.")
                : L.T("Manca com0com: l'app non può creare porte virtuali. Funzionano solo porte fatte con un altro strumento di porte virtuali.");
    }

    private static string IdleStatus(CatPortViewModel port, IReadOnlyList<VirtualPair> pairs, bool driver)
    {
        var row = port.Settings;
        if (row.ProgramPort.Length > 0)
            return FindPair(pairs, row.ProgramPort) != null ? L.T("Spenta (porta pronta)")
                : driver ? L.F($"«Attiva» crea {row.ProgramPort}")
                : L.F($"Manca com0com: {row.ProgramPort} non esiste");
        return row.Port.Length > 0 ? L.T("Spenta") : L.T("Scegli la porta");
    }

    internal void RefreshCatState(CatPortViewModel port)
    {
        if (port.Bridge == null) port.Status = IdleStatus(port, VirtualPorts.Pairs(), DriverInstalled());
    }

    // ---------- Creazione ed eliminazione delle porte virtuali ----------

    /// <summary>Crea, con una sola autorizzazione di Windows, le porte che mancano. Null se è andata bene.</summary>
    private async Task<string?> CreateMissingPortsAsync(IReadOnlyList<CatPortViewModel> rows)
    {
        var pairs = VirtualPorts.Pairs();
        var missing = rows.Where(r => r.Settings.ProgramPort.Length > 0 && FindPair(pairs, r.Settings.ProgramPort) == null).ToList();
        if (missing.Count == 0) return null;
        if (!DriverInstalled()) return L.T("Manca com0com: senza il suo driver l'app non può creare la porta.");
        if (_managingPorts) return L.T("È già in corso un'operazione sulle porte: attendi che finisca.");

        var devices = OtherDevices(pairs);
        var taken = devices.Concat(pairs.SelectMany(p => new[] { p.AppSide, p.ProgramSide }))
            .Select(VirtualPorts.ComNumber)
            .Concat(missing.Select(r => VirtualPorts.ComNumber(r.Settings.ProgramPort)))
            .ToHashSet();
        var requests = new List<PairRequest>();
        foreach (var row in missing)
        {
            var name = row.Settings.ProgramPort;
            var number = VirtualPorts.ComNumber(name);
            if (number == 0 || devices.Contains(name) || requests.Any(r => r.Program == number))
                return L.F($"{name} è già usata da un altro dispositivo o da un'altra riga: scegli un altro numero.");
            var app = Enumerable.Range(number + VirtualPorts.AppSideOffset, VirtualPorts.HighestComNumber - number - VirtualPorts.AppSideOffset + 1)
                .FirstOrDefault(n => !taken.Contains(n));
            if (app == 0) return L.T("Non trovo un numero COM libero per il lato dell'app.");
            taken.Add(app);
            requests.Add(new PairRequest(number, app));
        }

        var list = string.Join("\n", requests.Select(r => L.F($"  • COM{r.Program} per il programma (l'app usa COM{r.App})")));
        if (!Confirm(L.T("Creare le porte COM virtuali?"),
                L.F($"Verranno aggiunte a Windows:\n{list}\n\nWindows chiederà l'autorizzazione di amministratore. ") +
                L.T("Può volerci un minuto. Le porte restano anche dopo la chiusura del programma.")))
            return L.T("Creazione annullata.");

        _managingPorts = true;
        try
        {
            CatMessage = L.T("Creazione delle porte in corso…");
            var error = await PairCreator(requests);
            // Windows può impiegare qualche secondo a mostrare le nuove porte.
            var absent = requests;
            for (var attempt = 0; attempt < (error == null ? 20 : 1); attempt++)
            {
                if (attempt > 0) await Task.Delay(500);
                var now = VirtualPorts.Pairs();
                absent = requests.Where(r => FindPair(now, $"COM{r.Program}")?.Contains($"COM{r.App}") != true).ToList();
                if (absent.Count == 0) break;
            }
            RefreshCatChoices();
            if (absent.Count == 0) return null;
            return error ?? L.F($"Windows non mostra COM{absent[0].Program}: in Gestione dispositivi controlla che il driver com0com non sia bloccato.");
        }
        finally { _managingPorts = false; }
    }

    /// <summary>Elimina da Windows la coppia di porte virtuali di una riga.</summary>
    internal async Task DeleteCatPortAsync(CatPortViewModel port)
    {
        var name = port.Settings.ProgramPort;
        var pair = FindPair(VirtualPorts.Pairs(), name);
        if (pair == null || pair.Index < 0)
        {
            CatMessage = L.T("Questa riga non ha una porta virtuale da eliminare.");
            return;
        }
        var other = StationPorts().FirstOrDefault(x => x.Port != port && x.Port.Settings.Enabled &&
                                                       (pair.Contains(x.Port.Settings.ProgramPort) || pair.Contains(x.Port.Settings.Port)));
        if (other.Port != null)
        {
            CatMessage = L.F($"{name} è in uso anche nella riga «{other.Port.Description}» di {other.Owner.Name}: spegnila prima.");
            return;
        }
        if (_managingPorts) return;
        if (!Confirm(L.T("Eliminare la porta virtuale?"),
                L.F($"Verrà rimossa da Windows la coppia {name} / {pair.Other(name)}: i programmi non la vedranno più. ") +
                L.T("Windows chiederà l'autorizzazione di amministratore.")))
            return;

        port.IsEnabled = false;
        _managingPorts = true;
        try
        {
            CatMessage = L.T("Eliminazione in corso…");
            var error = await PairRemover(pair.Index);
            for (var attempt = 0; error == null && attempt < 20 && FindPair(VirtualPorts.Pairs(), name) != null; attempt++)
                await Task.Delay(500);
            RefreshCatChoices();
            CatMessage = error ?? (FindPair(VirtualPorts.Pairs(), name) == null ? L.F($"Porta {name} eliminata.") : L.F($"Windows mostra ancora {name}."));
        }
        finally { _managingPorts = false; }
    }

    // ---------- Apertura e chiusura ----------

    /// <summary>All'avvio riapre le porte che erano attive (senza creare nulla).</summary>
    public void StartCatPorts()
    {
        RefreshCatChoices();
        var pairs = VirtualPorts.Pairs();
        foreach (var port in CatPorts.Where(p => p.IsEnabled))
        {
            var name = port.Settings.ProgramPort;
            if (name.Length > 0)
            {
                var pair = FindPair(pairs, name);
                if (pair == null)
                {
                    DisableCatPort(port, DriverInstalled() ? L.F($"{name} non c'è più: premi «Attiva»") : L.F($"{name} non c'è più: manca com0com"));
                    continue;
                }
                port.Settings.Port = pair.Other(name);
            }
            StartCatPort(port);
        }
    }

    /// <summary>Premuto «Attiva»: se la porta virtuale non c'è ancora viene creata, poi si apre.</summary>
    internal async Task ActivateCatPortAsync(CatPortViewModel port)
    {
        var name = port.Settings.ProgramPort;
        if (name.Length > 0)
        {
            var error = await CreateMissingPortsAsync(new[] { port });
            if (error != null)
            {
                CatMessage = error;
                DisableCatPort(port, error);
                return;
            }
            // Nel frattempo la riga può essere stata spenta o cambiata.
            if (!port.Settings.Enabled || port.Settings.ProgramPort != name) return;
            var pair = FindPair(VirtualPorts.Pairs(), name);
            if (pair == null) return;
            port.Settings.Port = pair.Other(name);
        }
        StartCatPort(port);
    }

    /// <summary>Crea in una volta sola le porte scelte che mancano e le attiva tutte.</summary>
    private async Task ActivateAllCatPortsAsync()
    {
        var rows = CatPorts.Where(p => !p.IsActive && p.ChoiceKey.Length > 0).ToList();
        if (rows.Count == 0) return;
        var error = await CreateMissingPortsAsync(rows);
        if (error != null)
        {
            CatMessage = error;
            return;
        }
        foreach (var row in rows)
        {
            if (row.Settings.Enabled) await ActivateCatPortAsync(row);
            else row.IsEnabled = true;
        }
    }

    internal void StartCatPort(CatPortViewModel port)
    {
        if (port.Bridge != null) return;
        var settings = port.Settings;
        string? problem = null;
        var same = StationPorts().FirstOrDefault(x => x.Port != port && x.Port.Bridge != null &&
            (SamePort(x.Port.Settings.Port, settings.Port) || SamePort(x.Port.Settings.ProgramPort, settings.ProgramPort)));
        if (settings.Port.Length == 0) problem = L.T("Scegli prima la porta.");
        else if (IsRadioPort(settings.Port) || IsRadioPort(settings.ProgramPort)) problem = L.T("È la porta di un apparato: scegline un'altra.");
        else if (same.Port != null) problem = L.F($"Già usata dalla riga «{same.Port.Description}» di {same.Owner.Name}.");
        if (problem != null)
        {
            DisableCatPort(port, problem);
            return;
        }

        ICatBridge? bridge = null;
        try
        {
            bridge = _radio.CreateCatBridge(port, CatTransportFactory(settings));
            bridge.Echo = settings.Echo;
            var opened = bridge;
            bridge.CommandReceived += () => OnUi(() =>
            {
                if (ReferenceEquals(port.Bridge, opened)) port.CountCommand();
            });
            bridge.Failed += message => OnUi(() =>
            {
                if (ReferenceEquals(port.Bridge, opened)) DisableCatPort(port, message);
            });
            bridge.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            bridge?.Dispose();
            DisableCatPort(port, ex is UnauthorizedAccessException
                ? L.F($"{settings.Port} è occupata: nel programma va scelta {(settings.ProgramPort.Length > 0 ? settings.ProgramPort : L.T("l'altra porta della coppia"))}.")
                : L.F($"Impossibile aprire {settings.Port}: {ex.Message}"));
            return;
        }
        port.Bridge = bridge;
        port.ResetCount();
        port.IsActive = true;
        port.Status = settings.ProgramPort.Length > 0 ? L.F($"Attiva: nel programma scegli {settings.ProgramPort}") : L.T("Attiva");
    }

    internal void StopCatPort(CatPortViewModel port)
    {
        // Se il programma di questa porta stava trasmettendo, si torna in ricezione.
        if (ReferenceEquals(PttOwner, port)) _radio.ReleaseExternalPtt(port);
        var bridge = port.Bridge;
        port.Bridge = null;
        bridge?.Dispose();
        port.IsActive = false;
        port.Status = L.T("Spenta");
    }

    private void DisableCatPort(CatPortViewModel port, string reason)
    {
        StopCatPort(port);
        port.Settings.Enabled = false;
        port.RaiseEnabled();
        port.Status = reason;
    }

    public void StopAllCatPorts()
    {
        foreach (var port in CatPorts) StopCatPort(port);
    }

    private readonly System.Windows.Threading.Dispatcher _ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;

    private void OnUi(Action action) => _ui.BeginInvoke(action);
}
