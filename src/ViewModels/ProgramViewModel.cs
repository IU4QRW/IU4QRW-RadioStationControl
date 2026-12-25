using System.IO;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Update;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>La finestra «Programma»: lingua, aggiornamenti e licenza. La stessa per base e stazione remota.</summary>
public sealed class ProgramViewModel : ObservableObject, IDisposable
{
    private readonly Preferences _preferences;
    private readonly UpdateService _service;
    private readonly Version _current;
    private readonly string _startLanguage;
    private UpdateManifest? _available;
    private string _status = "";
    private bool _busy;
    private int _progress;
    private readonly CancellationTokenSource _closing = new();

    public ProgramViewModel(Preferences preferences, UpdateService? service = null, Version? current = null, string? downloadFolder = null)
    {
        _preferences = preferences;
        _service = service ?? new UpdateService();
        _current = current ?? typeof(ProgramViewModel).Assembly.GetName().Version ?? new Version(0, 0, 0);
        DownloadFolder = downloadFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualRigControl", "aggiornamenti");
        _startLanguage = preferences.Language;
        CheckCommand = new RelayCommand(() => _ = CheckAsync());
        InstallCommand = new RelayCommand(() => _ = InstallAsync(ask: true));
    }

    public string DownloadFolder { get; }
    public string CurrentVersion => _current.ToString(3);
    public ICommand CheckCommand { get; }
    public ICommand InstallCommand { get; }

    /// <summary>Come riaprire il programma dopo l'aggiornamento («--base» o «--stazione --avvia»).</summary>
    public Func<string> Relaunch { get; set; } = () => "--base";
    /// <summary>Perché adesso non si può aggiornare (radio in trasmissione, base collegata...), o null.</summary>
    public Func<string?> Blocked { get; set; } = () => null;
    /// <summary>L'installer è partito: il programma deve chiudersi per bene.</summary>
    public Action ExitRequested { get; set; } = () => { };
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;
    /// <summary>Sostituibile nelle prove: normalmente avvia l'installer vero.</summary>
    public Func<string, string, IInstallerProcess?>? StartInstaller { get; set; }
    /// <summary>La stazione remota: l'aggiornamento la ferma e serve qualcuno che risponda a Windows.</summary>
    public bool IsStation { get; set; }
    /// <summary>Ogni quanto si ricontrolla se si può installare quando adesso non si può.</summary>
    public TimeSpan RetryEvery { get; set; } = TimeSpan.FromSeconds(10);

    // ---------- Lingua ----------

    public bool IsItalian
    {
        get => _preferences.Language != "en";
        set { if (value) SetLanguage("it"); }
    }

    public bool IsEnglish
    {
        get => _preferences.Language == "en";
        set { if (value) SetLanguage("en"); }
    }

    private void SetLanguage(string language)
    {
        if (_preferences.Language == language) return;
        _preferences.Language = language;
        Save();
        Raise(nameof(IsItalian));
        Raise(nameof(IsEnglish));
        Raise(nameof(LanguageChanged));
    }

    /// <summary>La lingua scelta è diversa da quella in uso: serve riaprire il programma.</summary>
    public bool LanguageChanged => _preferences.Language != _startLanguage;

    // ---------- Ascolto di una stazione remota ----------

    /// <summary>La scorta dell'ascolto di una stazione remota esiste solo sulla base.</summary>
    public bool ShowAudioReserve => !IsStation;

    /// <summary>
    /// Scorta (ms, da 100 a 1000, di base 300) che l'ascolto di una stazione remota accumula prima di riprodurre: con la
    /// rete irregolare evita le interruzioni, al prezzo di un ritardo uguale alla scorta. Vale subito.
    /// </summary>
    public int AudioReserveMs
    {
        get => Math.Clamp(_preferences.RemoteAudioReserveMs, Audio.JitterQueue.MinReserveMs, Audio.JitterQueue.MaxReserveMs);
        set
        {
            value = Math.Clamp(value, Audio.JitterQueue.MinReserveMs, Audio.JitterQueue.MaxReserveMs);
            if (value == _preferences.RemoteAudioReserveMs) return;
            _preferences.RemoteAudioReserveMs = value;
            Audio.RadioAudio.RemoteReserveMs = value;
            Save();
            Raise();
            Raise(nameof(AudioReserveText));
        }
    }

    public string AudioReserveText => L.F($"{AudioReserveMs} ms");

    // ---------- Aggiornamenti ----------

    public bool CheckAtStartup
    {
        get => _preferences.CheckUpdatesAtStartup;
        set { if (_preferences.CheckUpdatesAtStartup != value) { _preferences.CheckUpdatesAtStartup = value; Save(); Raise(); } }
    }

    // Che cosa fare con una versione nuova: tre scelte che si escludono.
    public bool IsNotifyOnly { get => Mode == UpdateMode.Notify; set { if (value) Mode = UpdateMode.Notify; } }
    public bool IsDownloadThenAsk { get => Mode == UpdateMode.DownloadThenAsk; set { if (value) Mode = UpdateMode.DownloadThenAsk; } }
    public bool IsAutomatic { get => Mode == UpdateMode.Automatic; set { if (value) Mode = UpdateMode.Automatic; } }

    public UpdateMode Mode
    {
        get => _preferences.UpdateMode;
        set
        {
            if (_preferences.UpdateMode == value) return;
            _preferences.UpdateMode = value;
            Save();
            Raise();
            Raise(nameof(IsNotifyOnly));
            Raise(nameof(IsDownloadThenAsk));
            Raise(nameof(IsAutomatic));
        }
    }

    /// <summary>Anche le versioni beta; di base solo le stabili.</summary>
    public bool IncludeBeta
    {
        get => _preferences.IncludeBetaVersions;
        set
        {
            if (_preferences.IncludeBetaVersions == value) return;
            _preferences.IncludeBetaVersions = value;
            _preferences.IncludeBetaChosen = true;
            // Quello trovato prima non vale più: va cercato di nuovo.
            Available = null;
            Status = "";
            Save();
            Raise();
        }
    }

    private ReleaseEntry? _release;
    private ReleaseChannel _installed;

    /// <summary>Che cosa risulta su GitHub della versione installata (vuoto finché non si è controllato).</summary>
    public string InstalledChannelText => _installed switch
    {
        ReleaseChannel.Stable => L.T("versione stabile (verificata)"),
        ReleaseChannel.Beta => L.T("versione beta"),
        _ => "",
    };

    /// <summary>Per la stazione: l'installer è pronto sul disco e aspetta una decisione.</summary>
    public event Action<string>? ReadyToInstall;

    public string Repository
    {
        get => _preferences.UpdateRepository;
        set
        {
            var text = (value ?? "").Trim();
            // Si accetta anche l'indirizzo intero copiato dal browser.
            if (text.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) text = text["https://github.com/".Length..];
            text = text.TrimEnd('/');
            if (text.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) text = text[..^4];
            if (text.Length == 0) text = UpdateService.DefaultRepository;
            if (!UpdateService.IsValidRepository(text))
            {
                Status = L.T("L'archivio va scritto come «proprietario/nome».");
                Raise();
                return;
            }
            if (_preferences.UpdateRepository == text) { Raise(); return; }
            _preferences.UpdateRepository = text;
            Available = null;
            Status = "";
            Save();
            Raise();
        }
    }

    private void Save()
    {
        if (!_preferences.Save()) Status = L.T("Non riesco a salvare le preferenze.");
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!Set(ref _busy, value)) return;
            Raise(nameof(IsIdle));
            Raise(nameof(CanInstall));
        }
    }

    public bool IsIdle => !IsBusy;

    public int Progress
    {
        get => _progress;
        private set => Set(ref _progress, value);
    }

    public UpdateManifest? Available
    {
        get => _available;
        private set
        {
            if (!Set(ref _available, value)) return;
            Raise(nameof(HasUpdate));
            Raise(nameof(CanInstall));
            Raise(nameof(AvailableText));
            Raise(nameof(Notes));
        }
    }

    public bool HasUpdate => Available != null;
    public bool CanInstall => HasUpdate && IsIdle;
    public string AvailableText => Available is not { } m ? ""
        : _release is { IsBeta: true } ? L.F($"È disponibile la versione beta {m.Version.ToString(3)} ({m.Size / 1048576.0:0} MB).")
        : L.F($"È disponibile la versione stabile {m.Version.ToString(3)} ({m.Size / 1048576.0:0} MB).");
    public string Notes => Available is { } m ? (IsEnglishNow && m.NotesEnglish.Length > 0 ? m.NotesEnglish : m.NotesItalian) : "";
    private bool IsEnglishNow => _startLanguage == "en";

    /// <summary>Dove è installato questo programma (sostituibile nelle prove).</summary>
    public InstallScope Scope { get; set; } = UpdateInstaller.ScopeOf(AppContext.BaseDirectory);

    /// <summary>Che cosa aspettarsi dall'aggiornamento, secondo dove è installato il programma ("" se non si sa).</summary>
    public string ScopeText => Scope switch
    {
        InstallScope.CurrentUser => L.T("Installato solo per il tuo utente: l'aggiornamento non chiede il consenso di Windows, quindi può avvenire anche senza nessuno davanti allo schermo."),
        InstallScope.AllUsers => L.T("Installato per tutti gli utenti: l'aggiornamento chiede il consenso di Windows. Per aggiornare senza nessuno davanti allo schermo (stazione remota) disinstalla e reinstalla con l'installer scegliendo «Solo per me»."),
        _ => "",
    };

    /// <summary>Una scelta per «Cerca una versione nuova»: ogni quante ore (0 = solo all'avvio).</summary>
    public sealed record CheckIntervalChoice(int Hours, string Label);

    public IReadOnlyList<CheckIntervalChoice> CheckIntervalChoices =>
        Preferences.UpdateCheckHoursChoices.Select(hours => new CheckIntervalChoice(hours, IntervalLabel(hours))).ToList();

    private static string IntervalLabel(int hours) => hours == 0 ? L.T("Solo all'avvio")
        : hours == 1 ? L.T("Ogni ora") : L.F($"Ogni {hours} ore");

    /// <summary>Ogni quante ore la stazione remota, sempre accesa, cerca una versione nuova (0 = solo all'avvio).</summary>
    public int CheckIntervalHours
    {
        get => _preferences.UpdateCheckHours;
        set
        {
            // Solo le scelte offerte: mai meno di un'ora (GitHub limita le richieste).
            if (!Preferences.UpdateCheckHoursChoices.Contains(value) || _preferences.UpdateCheckHours == value) return;
            _preferences.UpdateCheckHours = value;
            Save();
            Raise();
            Raise(nameof(CheckInterval));
            Raise(nameof(CheckScheduleText));
            IntervalChanged?.Invoke();
        }
    }

    /// <summary>L'intervallo scelto fra un controllo e l'altro; null = solo all'avvio.</summary>
    public TimeSpan? CheckInterval => _preferences.UpdateCheckHours > 0 ? TimeSpan.FromHours(_preferences.UpdateCheckHours) : null;

    /// <summary>La scelta è cambiata: chi programma i controlli periodici deve ripartire da capo.</summary>
    public event Action? IntervalChanged;

    /// <summary>Un controllo è finito: il testo dell'esito (per il registro della stazione).</summary>
    public event Action<string>? CheckFinished;
    /// <summary>Nella stazione, un aggiornamento automatico non è partito (di solito aspetta il consenso di Windows).</summary>
    public event Action<string>? Attention;

    /// <summary>Quando si è cercato l'ultima volta, nell'ora di questo PC.</summary>
    public string LastCheckText => _preferences.LastUpdateCheckUtc is { } at
        ? L.F($"Ultimo controllo: {at.ToLocalTime():dd/MM/yyyy HH:mm}.")
        : L.T("Nessun controllo ancora fatto.");

    public string CheckScheduleText
    {
        get
        {
            if (!IsStation) return L.T("La stazione base controlla all'avvio.");
            var hours = _preferences.UpdateCheckHours;
            return hours == 0 ? L.T("La stazione remota controlla solo all'avvio.")
                : L.F($"La stazione remota controlla all'avvio e poi ogni {hours} ore.");
        }
    }

    public async Task<UpdateState> CheckAsync()
    {
        if (IsBusy) return UpdateState.Failed;
        IsBusy = true;
        Status = L.T("Cerco una versione nuova su GitHub…");
        try
        {
            var result = await _service.CheckAsync(Repository, _current, IncludeBeta, _closing.Token);
            // Finché non esiste nessuna versione stabile, chi non ha scelto niente riceve comunque le beta: altrimenti non vedrebbe mai nulla.
            if (result.State == UpdateState.NoStable && !IncludeBeta && !_preferences.IncludeBetaChosen)
                result = await _service.CheckAsync(Repository, _current, true, _closing.Token);
            _release = result.State == UpdateState.Available ? result.Release : null;
            _installed = result.Installed;
            Raise(nameof(InstalledChannelText));
            Available = result.State == UpdateState.Available ? result.Manifest : null;
            Status = result.State switch
            {
                UpdateState.UpToDate => IncludeBeta ? L.T("Hai l'ultima versione pubblicata.") : L.T("Non ci sono versioni stabili più nuove."),
                UpdateState.Available => AvailableText,
                UpdateState.NotPublished => L.T("Nell'archivio indicato non c'è ancora una versione pubblicata (o l'archivio è privato)."),
                UpdateState.NoStable => L.T("Non c'è ancora una versione stabile: per ricevere le beta attiva «Anche le versioni beta»."),
                _ => result.Problem,
            };
            return result.State;
        }
        finally
        {
            IsBusy = false;
            _preferences.LastUpdateCheckUtc = DateTime.UtcNow;
            Save();
            Raise(nameof(LastCheckText));
            CheckFinished?.Invoke(Status);
        }
    }

    /// <summary>Scarica, controlla e avvia l'installer; poi chiede al programma di chiudersi.</summary>
    public async Task<bool> InstallAsync(bool ask)
    {
        if (IsBusy || Available is not { } manifest || _release is not { } release) return false;
        if (Blocked() is { } reason)
        {
            Status = reason;
            return false;
        }
        if (ask && !Confirm(L.T("Aggiornare il programma?"),
                L.F($"Installare la versione {manifest.Version.ToString(3)}?\n\n") +
                (release.IsBeta ? L.T("È una versione beta, non ancora verificata. ") : "") +
                (IsStation
                    ? Scope == InstallScope.CurrentUser
                        ? L.T("La stazione si ferma durante l'aggiornamento e riparte da sola. ")
                        : L.T("La stazione si ferma durante l'aggiornamento. Windows chiede il consenso sullo schermo di questo PC: se non c'è nessuno davanti, serve il desktop remoto. ")
                    : Scope == InstallScope.CurrentUser
                        ? L.T("Il programma si chiude (le radio tornano in ricezione e i rotori si fermano). ")
                        : L.T("Il programma si chiude (le radio tornano in ricezione e i rotori si fermano). Windows chiede il consenso. ")) +
                L.T("Poi il programma si riapre da solo. Aggiorna allo stesso modo anche l'altro PC."))) return false;
        IsBusy = true;
        try
        {
            var download = await FetchAsync(manifest, release);
            if (download.Path == null) return false;
            // Scaricare richiede tempo: si ricontrolla che nel frattempo non sia cominciata una trasmissione.
            if (Blocked() is { } now)
            {
                Status = now;
                return false;
            }
            Status = L.T("Avvio l'installazione: rispondi «Sì» alla richiesta di Windows.");
            var (result, problem) = await UpdateInstaller.StartAsync(download.Path, Relaunch(), StartInstaller);
            if (result != InstallStart.Ready)
            {
                Status = problem;
                return false;
            }
            Status = L.T("Installazione partita: il programma si chiude e si riaprirà.");
            ExitRequested();
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<UpdateDownload> FetchAsync(UpdateManifest manifest, ReleaseEntry release)
    {
        Progress = 0;
        Status = L.F($"Scarico la versione {manifest.Version.ToString(3)}…");
        var download = await _service.DownloadAsync(Repository, release.Tag, manifest, DownloadFolder,
            new Progress<int>(p => Progress = p), _closing.Token);
        if (download.Path == null) Status = download.Problem;
        return download;
    }

    /// <summary>Scarica l'installer senza avviarlo.</summary>
    public async Task<bool> DownloadOnlyAsync()
    {
        if (IsBusy || Available is not { } manifest || _release is not { } release) return false;
        IsBusy = true;
        try
        {
            if ((await FetchAsync(manifest, release)).Path == null) return false;
            Status = L.F($"Versione {manifest.Version.ToString(3)} scaricata e controllata: premi «Scarica e installa…» per installarla.");
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// All'avvio (e per la stazione ogni giorno): cerca e poi, secondo la scelta, avvisa soltanto, scarica e
    /// chiede, oppure scarica e installa appena si può.
    /// </summary>
    /// <param name="giveUpAfter">Oltre questo tempo non si installa più da soli (null: si aspetta finché serve).</param>
    public async Task AutomaticAsync(TimeSpan? giveUpAfter)
    {
        if (!CheckAtStartup || IsBusy) return;
        var started = DateTime.UtcNow;
        if (await CheckAsync() != UpdateState.Available || Mode == UpdateMode.Notify) return;
        if (Mode == UpdateMode.DownloadThenAsk)
        {
            if (!await DownloadOnlyAsync()) return;
            ReadyToInstall?.Invoke(AvailableText);
            // Nella stazione di solito non c'è nessuno: basta l'avviso. Sulla base si chiede, se non si trasmette.
            if (!IsStation && Blocked() == null && (giveUpAfter is not { } window || DateTime.UtcNow - started <= window))
                await InstallAsync(ask: true);
            return;
        }
        while (!_closing.IsCancellationRequested && Mode == UpdateMode.Automatic && Available != null)
        {
            if (giveUpAfter is { } limit && DateTime.UtcNow - started > limit) return;
            if (Blocked() is not { } reason)
            {
                // Nella stazione di solito nessuno è davanti allo schermo: se l'installazione non parte (per esempio
                // perché Windows aspetta il consenso) lo si fa sapere vicino all'orologio e nel registro.
                if (!await InstallAsync(ask: false) && IsStation) Attention?.Invoke(Status);
                return;
            }
            Status = AvailableText + " " + reason;
            try { await Task.Delay(RetryEvery, _closing.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    public void Dispose()
    {
        _closing.Cancel();
        _service.Dispose();
    }
}
