using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>
/// «Usa l'audio USB nella radio» e «Torna al microfono della radio»: cambiano nel menu della FT-991A solo
/// l'ingresso (e la porta) audio del modo in uso, dopo una conferma che dice esattamente cosa cambia.
/// </summary>
public sealed partial class YaesuViewModel
{
    private bool MenuReady => IsOnline && State.AudioMenuControl && State.AudioGroup.Length > 0 && !IsTransmitting;

    public bool CanUseUsbAudio => MenuReady && State.CanUseUsbAudio;
    public bool CanUseRadioMic => MenuReady && State.CanUseRadioMic;

    private ICommand? _useUsbAudioCommand, _useRadioMicCommand;
    public ICommand UseUsbAudioCommand => _useUsbAudioCommand ??= new RelayCommand(() => ChangeAudioMenu(usb: true));
    public ICommand UseRadioMicCommand => _useRadioMicCommand ??= new RelayCommand(() => ChangeAudioMenu(usb: false));

    private void ChangeAudioMenu(bool usb)
    {
        if (usb ? !CanUseUsbAudio : !CanUseRadioMic) return;
        var group = State.AudioGroup;
        var input = group == "DATA" ? "DATA IN SELECT" : $"{group} MIC SELECT";
        var port = group == "FM" ? "FM PKT PORT SELECT" : $"{group} PORT SELECT";
        var question = usb
            ? L.F($"Cambio nel menu della FT-991A, solo per il modo {group}:\n\n    {input} → REAR\n    {port} → USB\n\n") +
              L.F($"Ora: {State.RadioAudioMenu}.\n\n") +
              L.T("Così la radio trasmette l'audio che arriva dalla USB (la voce di questo PC). Il microfono attaccato ") +
              L.F($"davanti alla radio non funzionerà in {group} finché non premi «Torna al microfono della radio». ") +
              L.T("Non cambio nient'altro e la radio non trasmette.\n\nProcedere?")
            : L.F($"Cambio nel menu della FT-991A, solo per il modo {group}:\n\n    {input} → MIC\n\n") +
              L.F($"In {group} la radio torna a usare il microfono attaccato davanti, e la voce di questo PC non va più in ") +
              L.T("aria.\n\nProcedere?");
        if (Confirm?.Invoke(L.T("Menu della radio"), question) != true) return;
        // La conferma può essere rimasta aperta a lungo: si ricontrolla tutto.
        if (usb ? !CanUseUsbAudio : !CanUseRadioMic) return;
        if (State.AudioGroup != group)
        {
            Status = L.T("Il modo della radio è cambiato: premi di nuovo il pulsante.");
            return;
        }
        Link?.Send("audio-usb", value: usb ? 1 : 0);
    }
}
