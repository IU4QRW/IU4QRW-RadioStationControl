using DualRigControl.Civ;
using DualRigControl.Digital;

namespace DualRigControl.ViewModels;

/// <summary>Modi digitali: il pulsante dei cavi virtuali e il server TCI (vedi <see cref="DigitalControl"/>).</summary>
public sealed partial class RadioViewModel : ITciRadio, IDigitalAudio
{
    private volatile bool _programAudio;

    public DigitalControl Digital { get; private set; } = null!;

    private void CreateDigital()
    {
        // 40003 è della FT-991A.
        var port = Profile.Id switch { "ic9700" => 40001, "ic705" => 40004, _ => 40002 };
        Digital = new DigitalControl(this, this, Settings.Digital ??= new DigitalSettings(), port, _dispatcher);
    }

    public event Action<byte[], int>? ProgramRxAudio;

    /// <summary>L'audio della radio per i programmi collegati (anche per le prove).</summary>
    public void OfferProgramAudio(byte[] pcm, int rate) => ProgramRxAudio?.Invoke(pcm, rate);

    /// <summary>Byte di audio dei programmi mandati alla radio (per le prove).</summary>
    public long ProgramAudioSent { get; private set; }

    public long OtherFrequency => _otherFrequency;
    public int ProgramAudioRate => _audioLink != null ? _audioRate : TestAudioRate;
    /// <summary>Per le prove: la frequenza dell'audio quando il simulatore non ne ha.</summary>
    public int TestAudioRate { get; set; }

    public string TciMode => ModeName switch
    {
        "USB" => DataMode ? "digu" : "usb",
        "LSB" => DataMode ? "digl" : "lsb",
        "CW" or "CW-R" => "cw",
        "AM" => "am",
        "RTTY" or "RTTY-R" => "digl",
        _ => "nfm",
    };

    public int Drive => (int)Math.Round(RfPower.Value * 100 / 255.0);

    public void TciSetFrequency(long hz)
    {
        if (LinkState == LinkState.Online) Tune(hz);
    }

    public void TciSetOtherFrequency(long hz)
    {
        if (LinkState != LinkState.Online || _radioSequence || hz == _otherFrequency || !Profile.CanReceive(hz)) return;
        _otherFrequency = hz;
        Send(new byte[] { 0x25, 0x01 }.Concat(CivBcd.EncodeFrequency(hz)).ToArray());
        Raise(nameof(OtherFrequencyText));
    }

    public void TciSetSplit(bool split)
    {
        if (LinkState == LinkState.Online) Split = split;
    }

    public void TciSetMode(string mode)
    {
        if (LinkState != LinkState.Online || mode == TciMode) return;
        (byte Code, bool Data)? wanted = mode switch
        {
            "lsb" => (0x00, false), "usb" => (0x01, false), "cw" => (0x03, false), "am" => (0x02, false),
            "nfm" or "fm" => (0x05, false), "digl" => (0x00, true), "digu" => (0x01, true), _ => null,
        };
        if (wanted is not { } target) return;
        if (target.Code != ModeCode) SetMode(target.Code);
        DataMode = target.Data;
    }

    public void TciSetDrive(int percent)
    {
        if (LinkState == LinkState.Online) RfPower.Value = percent * 255 / 100.0;
    }

    public bool TciPtt(bool transmit, bool programAudio)
    {
        if (!transmit)
        {
            _programAudio = false;
            Cat.PttOwner = null;
            if (IsTransmitting) SetTransmit(false);
            else if (LinkState == LinkState.Online) Send(0x1C, 0x00, 0x00);
            return true;
        }
        if (!Cat.MayKey || LinkState != LinkState.Online || _radioSequence) return false;
        _programAudio = programAudio;
        Cat.NoteKeyed();
        if (!IsTransmitting) SetTransmit(true);
        else UpdateMicrophone();
        if (!IsTransmitting) _programAudio = false;
        return IsTransmitting;
    }

    public void SendProgramAudio(byte[] pcm)
    {
        if (!_programAudio || !IsTransmitting) return;
        _audioLink?.SendRadioAudio(pcm);
        ProgramAudioSent += pcm.Length;
        RecordMicrophone(pcm, _audioRate > 0 ? _audioRate : 48000);
    }
}
