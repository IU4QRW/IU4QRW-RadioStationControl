using System.Collections.ObjectModel;
using System.IO.Ports;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Una direzione preferita, modificabile nella tabella.</summary>
public sealed class PresetItem : ObservableObject
{
    private string _name;
    private int _degrees;

    public PresetItem(string name, int degrees)
    {
        _name = name;
        _degrees = degrees;
    }

    public event Action? Edited;

    public string Name
    {
        get => _name;
        set { if (Set(ref _name, value ?? "")) { Raise(nameof(Label)); Edited?.Invoke(); } }
    }

    public int Degrees
    {
        get => _degrees;
        set { if (Set(ref _degrees, Math.Clamp(value, 0, 359))) { Raise(nameof(Label)); Edited?.Invoke(); } }
    }

    public string Label => $"{Name}  {Degrees}°";
}

/// <summary>La scheda di un rotore con protocollo Yaesu GS-232.</summary>
public sealed partial class RotatorViewModel : LinkedDeviceViewModel
{
    private readonly RotorSettings _rotor;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _hold;
    private string _holdCommand = "";
    private string _targetText = "";

    public RotatorViewModel(DeviceSettings device, AppSettings app, Dispatcher dispatcher)
        : base(device, device.Rotor!, app, dispatcher)
    {
        _rotor = device.Rotor!;
        _dispatcher = dispatcher;
        _hold = new DispatcherTimer(DispatcherPriority.Send, dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        _hold.Tick += (_, _) => Link?.Send("rot-hold");

        GoToCommand = new RelayCommand(GoToTarget);
        PresetCommand = new RelayCommand(p => { if (p is PresetItem preset) GoTo(preset.Degrees); });
        RotorStopCommand = new RelayCommand(StopRotor);
        AddPresetCommand = new RelayCommand(AddPreset);
        RemovePresetCommand = new RelayCommand(p =>
        {
            if (p is PresetItem preset && Presets.Remove(preset)) SavePresets();
        });

        ParkCommand = new RelayCommand(Park);
        SetParkCommand = new RelayCommand(SetParkFromText);
        ParkHereCommand = new RelayCommand(SetParkHere);
        _parkText = _rotor.ParkDegrees?.ToString() ?? "";
        _positionText = _rotor.Position;

        var saved = _rotor.Presets ?? new List<RotorPreset>
        {
            new() { Name = L.T("Nord"), Degrees = 0 }, new() { Name = L.T("Est"), Degrees = 90 },
            new() { Name = L.T("Sud"), Degrees = 180 }, new() { Name = L.T("Ovest"), Degrees = 270 },
        };
        foreach (var preset in saved) Hook(new PresetItem(preset.Name, preset.Degrees));
        Status = L.T("Scegli il collegamento e premi «Collega».");
    }

    public override int[] Bauds { get; } = { 1200, 2400, 4800, 9600, 115200 };

    public override bool IsTransmitting => false;

    protected override LocalStationLink OpenLocal(bool demo) => LocalStationLink.Open(new RotorShare("locale", Name,
        demo ? new SimulatedRotator() : new SerialLine(_rotor.ComPort, _rotor.ComBaud, StopBits.One, false)));

    private static readonly LinkChoice[] RotorChoices =
    {
        new(LinkKind.Com, L.T("Porta COM di questo PC")),
        new(LinkKind.Network, L.T("Rete (controller RemoteQTH)")),
        new(LinkKind.Station, L.T("Stazione remota (VPN)")),
        new(LinkKind.Demo, L.T("Simulato (demo)")),
    };

    public override LinkChoice[] LinkChoices => RotorChoices;

    protected override IStationLink? OpenNetwork()
    {
        if (_rotor.NetHost.Length == 0)
        {
            Status = L.T("Scrivi l'indirizzo del controller del rotore, poi premi «Collega».");
            return null;
        }
        Store.Save("impostazioni.json", App);
        // Anche in rete il rotore passa dalla stazione interna: stesse protezioni del collegamento USB.
        return LocalStationLink.Open(new RotorShare("locale", Name, new NetworkRotatorLink(_rotor.NetHost, _rotor.NetPort)));
    }

    /// <summary>Il controller in rete accetta solo «vai a» e STOP.</summary>
    public bool ManualRotation => !IsNetworkLink;
    public string HeaderText => IsNetworkLink ? L.T("Rotore in rete") : L.T("Rotore GS-232");

    public string ProtectionText => (IsNetworkLink
        ? L.T("STOP (anche Esc) ferma il rotore, anche se lo ha avviato la pagina del controller. Si ferma da solo se la " +
          "direzione non cambia per 8 secondi. Se la rete cade, da qui non si può fermare finché non torna: allora parte " +
          "subito lo STOP. La pagina del controller non chiede password: chi è nella stessa rete o VPN può comandarlo. ")
        : L.T("Si ferma con STOP (anche Esc), quando rilasci Antiorario/Orario, se il collegamento cade o se la direzione non " +
          "cambia per 8 secondi. ")) + L.T("Fine corsa e zone vietate restano affidati al controller.");

    protected override void OnLinkChanged()
    {
        Raise(nameof(ManualRotation));
        Raise(nameof(HeaderText));
        Raise(nameof(ProtectionText));
    }

    protected override void OnState(StationState state) { }

    protected override void OnDisconnecting() => StopRotor();

    public override void ConnectAtStartup()
    {
        if (_rotor.Log4OmEnabled && _pst == null) StartLog4Om();
        base.ConnectAtStartup();
    }

    public override void Dispose()
    {
        StopLog4Om();
        base.Dispose();
    }

    protected override void OnDisconnected()
    {
        _holdCommand = "";
        _hold.Stop();
    }

    protected override void RaiseState()
    {
        foreach (var name in new[]
                 {
                     nameof(RotatorReady), nameof(Azimuth), nameof(AzimuthText), nameof(RotatorTarget), nameof(RotatorStatus),
                     nameof(BadgeText), nameof(IsMoving),
                 })
            Raise(name);
    }

    // ---------- Stato ----------

    public bool RotatorReady => Link != null && HasState && State.RotatorEnabled && State.RotatorOnline;
    public double Azimuth => HasState && State.RotatorOnline ? State.Azimuth : double.NaN;
    public double RotatorTarget => HasState && State.RotatorTarget is { } t ? t : double.NaN;
    public string AzimuthText => double.IsNaN(Azimuth) ? "—" : $"{State.Azimuth}°";
    public bool IsMoving => RotatorReady && State.RotatorMoving;

    public string RotatorStatus => Link == null ? L.T("Non collegato.")
        : !HasState ? L.T("In attesa…")
        : !State.RotatorEnabled ? L.T("Nella stazione remota non è configurato un rotore.")
        : !State.RotatorOnline ? IsNetworkLink ? L.T("Il controller non risponde: indirizzo, porta, VPN accesa?")
            : L.T("Il rotore non risponde: porta, velocità e controller acceso?")
        : State.RotatorMoving ? State.RotatorTarget is { } t ? L.F($"In movimento verso {t}°")
            : IsNetworkLink ? L.T("In movimento (comandato da un'altra parte)") : L.T("Rotazione manuale")
        : State.Azimuth > 360 ? L.T("Fermo (oltre 360°: zona di sovrapposizione)") : L.T("Fermo");

    public string BadgeText => !IsOpen ? L.T("SCOLLEGATO")
        : Link == null || !HasState ? L.T("IN ATTESA")
        : !RotatorReady ? L.T("ASSENTE")
        : State.RotatorMoving ? L.T("IN MOTO")
        : IsDemo ? "DEMO" : IsStationLink || IsNetworkLink ? L.T("IN RETE") : L.T("ONLINE");

    // ---------- Comandi ----------

    public ObservableCollection<PresetItem> Presets { get; } = new();
    public ICommand GoToCommand { get; }
    public ICommand PresetCommand { get; }
    public ICommand RotorStopCommand { get; }
    public ICommand AddPresetCommand { get; }
    public ICommand RemovePresetCommand { get; }

    public string TargetText { get => _targetText; set => Set(ref _targetText, value); }

    private void GoToTarget()
    {
        if (!int.TryParse(TargetText.Trim().TrimEnd('°'), out var degrees) || degrees is < 0 or > 360)
        {
            Status = L.T("Scrivi una direzione fra 0 e 360 gradi.");
            return;
        }
        GoTo(degrees);
    }

    public void GoTo(int degrees)
    {
        if (!RotatorReady)
        {
            Status = RotatorStatus;
            return;
        }
        TargetText = degrees.ToString();
        Link!.Send("rot-goto", value: degrees % 360);
    }

    /// <summary>Rotazione manuale: dura finché il pulsante resta premuto.</summary>
    public void StartRotate(bool clockwise)
    {
        if (!RotatorReady || !ManualRotation) return;
        _holdCommand = clockwise ? "rot-cw" : "rot-ccw";
        Link!.Send(_holdCommand);
        _hold.Start();
    }

    public void EndRotate()
    {
        if (_holdCommand.Length == 0) return;
        StopRotor();
    }

    public void StopRotor()
    {
        _holdCommand = "";
        _hold.Stop();
        Link?.Send("rot-stop");
    }

    public override void StopAll() => StopRotor();

    // ---------- Parcheggio ----------
    // Solo a richiesta: l'app non parcheggia mai da sola, perché muoverebbe l'antenna senza che nessuno guardi.
    // L'unica eccezione è l'opzione «Parcheggia alla chiusura», spenta di base e scelta dalla persona.

    private string _parkText = "";

    public ICommand ParkCommand { get; }
    public ICommand SetParkCommand { get; }
    public ICommand ParkHereCommand { get; }

    public string ParkText { get => _parkText; set => Set(ref _parkText, value); }
    /// <summary>Per la bussola (NaN finché non è impostato).</summary>
    public double ParkPosition => _rotor.ParkDegrees ?? double.NaN;
    public string ParkButtonText => _rotor.ParkDegrees is { } p ? L.F($"Parcheggia  ({p}°)") : L.T("Parcheggia");
    public string ParkInfo => _rotor.ParkDegrees is { } p ? L.F($"Posizione di parcheggio: {p}°") : L.T("Nessuna posizione di parcheggio impostata.");

    /// <summary>Chiudendo il programma il rotore va nella posizione di parcheggio (e il programma aspetta che arrivi).</summary>
    public bool ParkOnExit
    {
        get => _rotor.ParkOnExit;
        set
        {
            _rotor.ParkOnExit = value;
            Raise();
            Store.Save("impostazioni.json", App);
        }
    }

    /// <summary>Alla chiusura: manda il rotore al parcheggio. Falso se non si può (non collegato o posizione non impostata).</summary>
    public bool ParkForExit()
    {
        if (_rotor.ParkDegrees == null || !RotatorReady) return false;
        Park();
        return true;
    }

    /// <summary>Vero se il rotore è fermo nella posizione di parcheggio (a 3° o meno).</summary>
    public bool IsParked => RotatorReady && !IsMoving && _rotor.ParkDegrees is { } park &&
                            Math.Min(Math.Abs(Azimuth - park), 360 - Math.Abs(Azimuth - park)) <= 3;

    public void Park()
    {
        if (_rotor.ParkDegrees is not { } degrees)
        {
            Status = L.T("Imposta prima la posizione di parcheggio.");
            return;
        }
        if (!RotatorReady)
        {
            Status = RotatorStatus;
            return;
        }
        GoTo(degrees);
        Status = L.F($"Parcheggio dell'antenna a {degrees}°.");
    }

    private void SetParkFromText()
    {
        if (!int.TryParse(ParkText.Trim().TrimEnd('°'), out var degrees) || degrees is < 0 or > 360)
        {
            Status = L.T("Scrivi una direzione di parcheggio fra 0 e 360 gradi.");
            return;
        }
        SetPark(degrees % 360);
    }

    private void SetParkHere()
    {
        if (double.IsNaN(Azimuth))
        {
            Status = L.T("Collega il rotore per usare la direzione attuale.");
            return;
        }
        SetPark((int)Azimuth % 360);
    }

    private void SetPark(int degrees)
    {
        _rotor.ParkDegrees = degrees;
        ParkText = degrees.ToString();
        foreach (var name in new[] { nameof(ParkPosition), nameof(ParkButtonText), nameof(ParkInfo) }) Raise(name);
        Status = L.F($"Posizione di parcheggio salvata: {degrees}°.");
        Store.Save("impostazioni.json", App);
    }

    private void Hook(PresetItem preset)
    {
        preset.Edited += SavePresets;
        Presets.Add(preset);
    }

    private void AddPreset()
    {
        var degrees = double.IsNaN(Azimuth) ? 0 : (int)Azimuth % 360;
        Hook(new PresetItem(L.T("Nuova"), degrees));
        SavePresets();
    }

    private void SavePresets()
    {
        _rotor.Presets = Presets.Select(p => new RotorPreset { Name = p.Name, Degrees = p.Degrees }).ToList();
        Store.Save("impostazioni.json", App);
    }
}
