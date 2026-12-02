using System.IO;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Localization;

namespace DualRigControl.Knob;

/// <summary>Installazione, aggiornamento e ripristino del firmware dalla finestra della manopola.</summary>
public sealed partial class KnobViewModel
{
    private bool _isFlashing;
    private double _flashFraction;
    private string _flashText = "";

    /// <summary>La vista decide come chiedere conferma.</summary>
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;
    /// <summary>Apre la porta per il caricamento (sostituibile nelle prove).</summary>
    public Func<string, IEspPort> OpenFlashPort { get; set; } = port => new EspSerialPort(port);
    /// <summary>Crea chi carica il firmware (sostituibile nelle prove).</summary>
    public Func<Func<IEspPort>, KnobFlasher> CreateFlasher { get; set; } = open => new KnobFlasher(open);
    /// <summary>Il firmware incluso nel programma (sostituibile nelle prove).</summary>
    public Func<FirmwarePackage> Package { get; set; } = null!;

    /// <summary>I modelli tra cui scegliere (finestra Manopola).</summary>
    public IReadOnlyList<KnobModel> Models => KnobModels.Supported;

    /// <summary>
    /// Il modello della manopola collegata o da collegare: serve a scegliere il firmware giusto. Una manopola con il
    /// firmware 1.6.0 o successivo lo dichiara da sola e la scelta si aggiorna.
    /// </summary>
    public KnobModel Model
    {
        get => KnobModels.Find(_settings.Model) ?? KnobModels.CrowPanel128;
        set
        {
            if (value == null || value.Id == _settings.Model) return;
            _settings.Model = value.Id;
            Raise();
            Raise(nameof(ModelText));
            RaiseFirmware();
        }
    }

    public ICommand InstallCommand { get; private set; } = null!;
    public ICommand RestoreCommand { get; private set; } = null!;

    public bool IsFlashing
    {
        get => _isFlashing;
        private set
        {
            if (!Set(ref _isFlashing, value)) return;
            RaiseFirmware();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public double FlashFraction { get => _flashFraction; private set => Set(ref _flashFraction, value); }
    public string FlashText { get => _flashText; private set => Set(ref _flashText, value); }

    public string BundledVersion
    {
        get
        {
            try { return Package().Version; }
            catch (EspException) { return ""; }
        }
    }

    public bool UpdateAvailable => IsConnected && Version.TryParse(DeviceVersion, out var device) &&
                                   Version.TryParse(BundledVersion, out var bundled) && bundled > device;

    public string FirmwareText => !IsConnected ? L.F($"Nel programma: firmware {BundledVersion}.")
        : UpdateAvailable ? L.F($"Nella manopola: {DeviceVersion}. Nel programma c'è la {BundledVersion}: conviene aggiornare.")
        : DeviceVersion == BundledVersion ? L.F($"Nella manopola: {DeviceVersion}, la stessa del programma.")
        : L.F($"Nella manopola: {DeviceVersion}. Nel programma: {BundledVersion}.");

    /// <summary>Marca e modello delle manopole supportate, con i loro componenti.</summary>
    public string ModelText => KnobModels.Describe();

    public string InstallText => !IsConnected ? L.T("Installa il firmware")
        : UpdateAvailable ? L.T("Aggiorna il firmware") : L.T("Reinstalla il firmware");

    public bool HasBackup => CreateFlasher(() => throw new InvalidOperationException()).HasAnyBackup();

    private void CreateFirmwareCommands()
    {
        InstallCommand = new RelayCommand(_ => { _ = InstallAsync(); }, _ => !IsFlashing);
        RestoreCommand = new RelayCommand(_ => { _ = RestoreAsync(); }, _ => !IsFlashing && HasBackup);
    }

    private void RaiseFirmware()
    {
        Raise(nameof(FirmwareText));
        Raise(nameof(InstallText));
        Raise(nameof(UpdateAvailable));
        Raise(nameof(HasBackup));
    }

    /// <summary>La porta su cui lavorare: quella collegata, quella scelta o l'unica di Espressif.</summary>
    private string? FlashTarget(out string problem)
    {
        problem = "";
        if (_openPort.Length > 0) return _openPort;
        var ports = FindPorts();
        if (Port.Length > 0 && ports.Contains(Port, StringComparer.OrdinalIgnoreCase)) return Port;
        if (Port.Length == 0 && ports.Count == 1) return ports[0];
        problem = ports.Count == 0 ? L.T("Non trovo il CrowPanel: collega il cavo USB e riprova.")
            : Port.Length > 0 ? L.F($"La porta {Port} non c'è: scegli quella giusta.")
            : L.T("Ci sono più dispositivi Espressif collegati: scegli la porta del CrowPanel.");
        return null;
    }

    public async Task InstallAsync()
    {
        if (IsFlashing) return;
        var port = FlashTarget(out var problem);
        if (port == null)
        {
            FlashText = problem;
            return;
        }
        FirmwarePackage package;
        try { package = Package(); }
        catch (EspException ex)
        {
            FlashText = ex.Message;
            return;
        }
        var ours = IsConnected;
        var question = L.F($"Carico il firmware {package.Version} sul dispositivo collegato a {port}.\n\n") +
                       (ours ? "" :
                           L.T("Il firmware presente verrà sostituito. Prima ne salvo una copia completa sul PC, una volta sola: " +
                           "può richiedere parecchi minuti.\n\n")) +
                       L.T("Non staccare il cavo e non chiudere il programma fino alla fine.");
        if (!Confirm(L.T("Firmware del CrowPanel"), question)) return;
        await Work(port, (flasher, progress) => flasher.Install(package, ours, progress), L.T("Firmware installato."));
    }

    public async Task RestoreAsync()
    {
        if (IsFlashing) return;
        var port = FlashTarget(out var problem);
        if (port == null)
        {
            FlashText = problem;
            return;
        }
        if (!Confirm(L.T("Ripristino del firmware"),
                L.F($"Rimetto sul dispositivo collegato a {port} la copia del firmware che aveva prima della prima ") +
                L.T("installazione. La manopola VFO non funzionerà più finché non reinstalli il firmware.\n\n") +
                L.T("Non staccare il cavo e non chiudere il programma fino alla fine.")))
            return;
        await Work(port, (flasher, progress) => flasher.Restore(progress), L.T("Firmware di prima ripristinato."));
    }

    private async Task Work(string port, Action<KnobFlasher, IProgress<FlashProgress>> job, string done)
    {
        // Durante il caricamento il collegamento normale resta chiuso (e la radio in ricezione).
        _busy = true;
        Close(L.T("Carico il firmware…"));
        IsFlashing = true;
        FlashFraction = 0;
        var progress = new Progress<FlashProgress>(p =>
        {
            if (!IsFlashing) return;
            FlashFraction = p.Fraction;
            FlashText = p.Text;
        });
        string result;
        try
        {
            var flasher = CreateFlasher(() => OpenFlashPort(port));
            await Task.Run(() => job(flasher, progress));
            result = done + L.T(" Se lo schermo non si riaccende, stacca e riattacca il cavo USB.");
            FlashFraction = 1;
        }
        catch (Exception ex) when (ex is EspException or IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            result = ex is EspException ? ex.Message
                : L.F($"Errore sulla porta {port}: {ex.Message} Stacca e riattacca il cavo e riprova.");
        }
        finally
        {
            IsFlashing = false;
            _busy = false;
            _retryAt = Clock() + RetryMs;
        }
        FlashText = result;
        Status = _started ? L.T("Cerco la manopola…") : L.T("Manopola non attiva.");
        RaiseFirmware();
    }
}
