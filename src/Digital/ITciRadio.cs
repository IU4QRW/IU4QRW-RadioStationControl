using System.Collections.ObjectModel;
using DualRigControl.Audio;
using DualRigControl.ViewModels;

namespace DualRigControl.Digital;

/// <summary>
/// Ciò che il server TCI chiede a una radio. Tutto si chiama sul thread dell'interfaccia, tranne
/// <see cref="SendProgramAudio"/> (arriva dal thread di rete, come il microfono dal thread audio).
/// </summary>
public interface ITciRadio
{
    string Name { get; }
    bool IsOnline { get; }
    bool IsTransmitting { get; }
    long Frequency { get; }
    /// <summary>L'altro VFO (per lo split).</summary>
    long OtherFrequency { get; }
    bool Split { get; }
    /// <summary>Il modo con il nome usato da TCI: lsb, usb, cw, am, nfm, digl, digu.</summary>
    string TciMode { get; }
    /// <summary>Potenza da 0 a 100.</summary>
    int Drive { get; }
    /// <summary>La radio riceve questa frequenza (per mostrare le sole bande che ha).</summary>
    bool CanReceive(long hz);
    /// <summary>Mette nella radio la larghezza di banda per FT8 e FT4 (3 kHz, filtro 1) nel modo dati in corso.</summary>
    void TciSetDigitalBandwidth();
    /// <summary>La frequenza dell'audio della radio (Hz); 0 se questa radio non ha audio sul PC.</summary>
    int ProgramAudioRate { get; }
    /// <summary>L'audio ricevuto (16 bit mono) e la sua frequenza, da qualunque thread.</summary>
    event Action<byte[], int>? ProgramRxAudio;
    /// <summary>PTT dai programmi, STOP TX: gli stessi permessi delle porte CAT.</summary>
    CatPortManager Cat { get; }

    void TciSetFrequency(long hz);
    void TciSetOtherFrequency(long hz);
    void TciSetSplit(bool split);
    void TciSetMode(string mode);
    void TciSetDrive(int percent);
    /// <summary>Trasmette o torna in ricezione per un programma; <paramref name="programAudio"/> = l'audio arriva da lui.</summary>
    bool TciPtt(bool transmit, bool programAudio);
    /// <summary>Audio del programma da mandare alla radio (16 bit mono alla frequenza dell'audio della radio).</summary>
    void SendProgramAudio(byte[] pcm);
}

/// <summary>La parte della barra audio che il pulsante «Modi digitali» cambia e rimette.</summary>
public interface IDigitalAudio
{
    ObservableCollection<AudioDevice> AudioOutputs { get; }
    ObservableCollection<AudioDevice> AudioInputs { get; }
    void RefreshAudioDevices();
    AudioDevice? SelectedAudioOutput { get; set; }
    AudioDevice? SelectedAudioInput { get; set; }
    bool RxMuted { get; set; }
    bool AutoMuteUnselected { get; set; }
    bool UseRadioAudio { get; set; }
    double MicrophoneBoost { get; set; }
}
