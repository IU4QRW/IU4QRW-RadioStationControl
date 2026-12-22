using DualRigControl.ViewModels;

namespace DualRigControl.Digital;

/// <summary>
/// Una «radio» per il server TCI che in ogni momento è la radio della scheda selezionata (vedi la scheda «Log4OM»):
/// frequenza, modo e stato vengono da lei, i cambi di frequenza e modo vanno a lei. Il PTT e l'audio non passano mai:
/// un programma collegato così legge e comanda la sintonia, non trasmette.
/// </summary>
public sealed class FollowedTciRadio : ITciRadio
{
    private readonly Func<ITciRadio?> _target;

    public FollowedTciRadio(Func<ITciRadio?> target, CatPortManager cat)
    {
        _target = target;
        Cat = cat;
    }

    private ITciRadio? Target => _target();

    public string Name => Target?.Name ?? "Log4OM";
    public bool IsOnline => Target?.IsOnline ?? false;
    public bool IsTransmitting => Target?.IsTransmitting ?? false;
    public long Frequency => Target?.Frequency ?? 0;
    public long OtherFrequency => Target?.OtherFrequency ?? 0;
    public bool Split => Target?.Split ?? false;
    public string TciMode => Target?.TciMode ?? "usb";
    public int Drive => Target?.Drive ?? 0;
    public bool CanReceive(long hz) => Target?.CanReceive(hz) ?? false;
    public void TciSetDigitalBandwidth() { }

    /// <summary>Nessun audio: chi si collega così legge e comanda la sintonia.</summary>
    public int ProgramAudioRate => 0;

    public event Action<byte[], int>? ProgramRxAudio { add { } remove { } }

    public CatPortManager Cat { get; }

    public void TciSetFrequency(long hz) => Target?.TciSetFrequency(hz);
    public void TciSetOtherFrequency(long hz) => Target?.TciSetOtherFrequency(hz);
    public void TciSetSplit(bool split) => Target?.TciSetSplit(split);
    public void TciSetMode(string mode) => Target?.TciSetMode(mode);

    /// <summary>La potenza non si cambia da qui.</summary>
    public void TciSetDrive(int percent) { }

    /// <summary>Mai in trasmissione; il «ricevi» non tocca la radio (potrebbe trasmettere per altra via).</summary>
    public bool TciPtt(bool transmit, bool programAudio) => !transmit;

    public void SendProgramAudio(byte[] pcm) { }
}
