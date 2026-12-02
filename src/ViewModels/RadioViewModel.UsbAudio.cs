using System.Collections.ObjectModel;
using DualRigControl.Audio;
using DualRigControl.Localization;
using DualRigControl.Remote;

namespace DualRigControl.ViewModels;

/// <summary>
/// Radio Icom collegata con il cavo USB (porta COM): l'audio passa dalla scheda «USB Audio CODEC» della radio, così si
/// ascolta dagli altoparlanti del PC e si trasmette con il suo microfono, come con la rete o la stazione remota.
/// </summary>
public sealed partial class RadioViewModel
{
    private UsbRadioAudio? _usb;
    private AudioDevice? _radioInput, _radioOutput;

    /// <summary>La radio è collegata a una porta COM di questo PC (cavo USB), non simulata.</summary>
    public bool IsComSelected => !IsLanSelected && !IsRemoteSelected && Settings.Port.Length > 0;

    /// <summary>Altoparlanti e microfono del PC si usano con la rete, la stazione remota e il cavo USB.</summary>
    public bool HasPcmAudio => HasNetworkAudio || IsComSelected;

    /// <summary>Per le prove: l'audio USB della radio aperto.</summary>
    public bool IsUsbAudioOpen => _usb != null;

    public ObservableCollection<AudioDevice> RadioInputs { get; } = new();
    public ObservableCollection<AudioDevice> RadioOutputs { get; } = new();

    public void RefreshRadioAudio()
    {
        var inputs = RadioAudio.Inputs();
        var outputs = RadioAudio.Outputs();
        RadioInputs.Clear();
        foreach (var device in inputs) RadioInputs.Add(device);
        RadioOutputs.Clear();
        foreach (var device in outputs) RadioOutputs.Add(device);
        _radioInput = RadioCodec.Choose(inputs, Settings.UsbAudioInput);
        _radioOutput = RadioCodec.Choose(outputs, Settings.UsbAudioOutput);
        Raise(nameof(RadioInput));
        Raise(nameof(RadioOutput));
    }

    public AudioDevice? RadioInput
    {
        get => _radioInput;
        set
        {
            if (value == null || !Set(ref _radioInput, value)) return;
            Settings.UsbAudioInput = value.Name;
            RestartUsbAudio();
        }
    }

    public AudioDevice? RadioOutput
    {
        get => _radioOutput;
        set
        {
            if (value == null || !Set(ref _radioOutput, value)) return;
            Settings.UsbAudioOutput = value.Name;
            RestartUsbAudio();
        }
    }

    public double FromRadioLevel
    {
        get => Settings.FromRadioLevel;
        set
        {
            Settings.FromRadioLevel = (int)Math.Clamp(Math.Round(value), 0, 200);
            if (_usb != null) _usb.FromRadio = Settings.FromRadioLevel / 100f;
            Raise();
        }
    }

    public double ToRadioLevel
    {
        get => Settings.ToRadioLevel;
        set
        {
            Settings.ToRadioLevel = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (_usb != null) _usb.ToRadio = Settings.ToRadioLevel / 100f;
            Raise();
        }
    }

    /// <summary>Dopo il collegamento via cavo: apre l'audio della radio, se le sue due schede sono scelte.</summary>
    private void StartUsbAudio()
    {
        if (!AudioEnabled || !IsComSelected || _client == null) return;
        if (RadioInputs.Count == 0) RefreshRadioAudio();
        var usb = UsbRadioAudio.Start(_radioInput, _radioOutput, Settings.FromRadioLevel, Settings.ToRadioLevel, out var problem);
        if (usb == null)
        {
            AudioStatus = L.T("Senza audio della radio: ") + problem;
            return;
        }
        _usb = usb;
        StartAudio(usb);
    }

    /// <summary>Cambiata una scheda mentre si è collegati: si riapre l'audio con la nuova scelta.</summary>
    private void RestartUsbAudio()
    {
        if (_usb == null) return;
        StopAudio();
        StartUsbAudio();
    }
}
