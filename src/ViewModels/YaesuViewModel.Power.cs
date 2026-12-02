using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>
/// Accensione e spegnimento della FT-991A, via porta CAT: anche da spenta la radio riceve i comandi USB.
/// Con la stazione remota li esegue la stazione, che rispetta i tempi della sequenza di accensione.
/// </summary>
public sealed partial class YaesuViewModel
{
    private ICommand? _powerOnCommand, _powerOffCommand;

    public ICommand PowerOnCommand => _powerOnCommand ??= new RelayCommand(PowerOn);
    public ICommand PowerOffCommand => _powerOffCommand ??= new RelayCommand(PowerOff);

    public bool CanPowerOn => Link != null && HasState && State.PowerControl && !State.RadioOnline && !State.PoweringOn;
    public bool CanPowerOff => IsOnline && State.PowerControl && !State.PoweringOn;

    public string PowerHint => Link == null ? L.T("Collega la scheda per accendere o spegnere la radio.")
        : !HasState ? L.T("In attesa della radio…")
        : !State.PowerControl ? L.T("La stazione remota ha una versione precedente: aggiornala per accendere e spegnere la radio.")
        : State.PoweringOn ? L.T("Accensione in corso: qualche secondo.")
        : !State.RadioOnline ? L.T("La radio non risponde: se è spenta, premi «Accendi».")
        : L.T("La radio è accesa.");

    public void PowerOn()
    {
        if (!CanPowerOn) return;
        Status = L.T("Accensione richiesta…");
        Link?.Send("power", value: 1);
    }

    /// <summary>Chiudendo il programma la radio viene spenta (di base no).</summary>
    public bool PowerOffOnExit
    {
        get => _yaesu.PowerOffOnExit;
        set { _yaesu.PowerOffOnExit = value; Raise(); }
    }

    /// <summary>
    /// Alla chiusura: spegne la radio senza chiedere (la persona ha scelto l'opzione) e aspetta, fino a 10 secondi,
    /// che la radio non risponda più. Falso se non si può spegnere o non si è spenta in tempo.
    /// </summary>
    public async Task<bool> PowerOffForExitAsync()
    {
        if (!CanPowerOff) return false;
        SetTransmit(false);
        Status = L.T("Chiusura del programma: spegnimento della radio.");
        Link?.Send("power", value: 0);
        var started = Environment.TickCount64;
        while (IsOnline && Environment.TickCount64 - started < 10_000) await Task.Delay(200);
        return !IsOnline;
    }

    public void PowerOff()
    {
        if (!CanPowerOff) return;
        if (!Confirm(L.T("Spegnere la radio?"),
                L.F($"{Name} verrà spenta. Potrai riaccenderla da qui con «Accendi», finché la radio resta alimentata e il suo PC acceso.")))
            return;
        // Prima in ricezione, poi lo spegnimento (la stazione ferma anche CW, messaggi vocali e VOX).
        SetTransmit(false);
        Link?.Send("power", value: 0);
    }
}
