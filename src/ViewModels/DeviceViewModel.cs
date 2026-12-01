using System.ComponentModel;
using DualRigControl.Storage;

namespace DualRigControl.ViewModels;

/// <summary>Ciò che ogni dispositivo (una scheda) sa fare, qualunque sia il suo tipo.</summary>
public interface IDeviceViewModel : INotifyPropertyChanged, IDisposable
{
    DeviceSettings Device { get; }
    /// <summary>Il nome scelto per la scheda.</summary>
    string TabName { get; }
    bool IsTransmitting { get; }
    /// <summary>STOP: radio in ricezione, rotore fermo.</summary>
    void StopAll();
    void ConnectAtStartup();
    /// <summary>F9.</summary>
    void ToggleTransmit();
    /// <summary>Frecce della tastiera.</summary>
    void TuneSteps(int steps);
    /// <summary>Le porte COM di questo PC assegnate al dispositivo: gli altri non devono usarle.</summary>
    IEnumerable<string> ComPorts { get; }
    /// <summary>Il nome è cambiato.</summary>
    void RaiseName();
}

/// <summary>Una scheda radio con la barra audio del PC (vedi Views/AudioBar).</summary>
public interface IPcAudio
{
    void RefreshAudioDevices();
}

/// <summary>Un dispositivo con porte CAT per altri programmi.</summary>
public interface IHasCatPorts
{
    CatPortManager Cat { get; }
}

/// <summary>Una radio a cui può essere collegata un'antenna dinamica.</summary>
public interface IAntennaRadio
{
    string Name { get; }
    long Frequency { get; }
    bool IsTransmitting { get; }
    bool IsOnline { get; }
    void SetTransmit(bool transmit);
    string Status { set; }
}

public sealed record AntennaRadio(string Id, IAntennaRadio Radio);
