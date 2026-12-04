using DualRigControl.Digital;
using DualRigControl.Remote;

namespace DualRigControl.ViewModels;

/// <summary>Modi digitali: il pulsante dei cavi virtuali e il server TCI (vedi <see cref="DigitalControl"/>).</summary>
public sealed partial class YaesuViewModel : ITciRadio, IDigitalAudio
{
    private volatile bool _programAudio;
    private bool _tciSplit;

    public DigitalControl Digital { get; private set; } = null!;

    private void CreateDigital()
    {
        Digital = new DigitalControl(this, this, _yaesu.Digital ??= new DigitalSettings(), 40003, Dispatcher);
    }

    public event Action<byte[], int>? ProgramRxAudio;

    /// <summary>Byte di audio dei programmi mandati alla radio (per le prove).</summary>
    public long ProgramAudioSent { get; private set; }

    public long OtherFrequency => HasState ? State.FrequencyB : 0;
    public bool Split => _tciSplit;
    public int ProgramAudioRate => Link != null ? MuLaw.SampleRate : 0;

    public string TciMode => !HasState ? "usb" : YaesuCat.ModeName(DisplayedMode) switch
    {
        "LSB" => "lsb", "USB" => "usb", "CW-U" or "CW-L" => "cw", "AM" or "AM-N" => "am",
        "DATA-U" => "digu", "DATA-L" or "RTTY-L" => "digl", "RTTY-U" => "digu", _ => "nfm",
    };

    public int Drive => (int)Math.Clamp(Math.Round(Power), 0, 100);

    public void TciSetFrequency(long hz)
    {
        if (IsOnline && hz != Frequency) SetFrequency(hz);
    }

    public void TciSetOtherFrequency(long hz)
    {
        if (IsOnline && hz is >= YaesuCat.MinimumHz and <= YaesuCat.MaximumHz && hz != OtherFrequency)
            SendCat(YaesuCat.Frequency(hz, 'B'));
    }

    public void TciSetSplit(bool split)
    {
        if (!IsOnline) return;
        _tciSplit = split;
        SendCat(split ? "FT3;" : "FT2;");
    }

    public void TciSetMode(string mode)
    {
        if (!IsOnline || mode == TciMode) return;
        char? code = mode switch
        {
            "lsb" => '1', "usb" => '2', "cw" => '3', "am" => '5', "nfm" or "fm" => '4', "digu" => 'C', "digl" => '8', _ => null,
        };
        if (code is { } wanted) SetMode(wanted);
    }

    public void TciSetDrive(int percent)
    {
        if (IsOnline) Power = percent;
    }

    public bool TciPtt(bool transmit, bool programAudio)
    {
        if (!transmit)
        {
            _programAudio = false;
            Cat.PttOwner = null;
            SetTransmit(false);
            return true;
        }
        if (!Cat.MayKey || !IsOnline) return false;
        _programAudio = programAudio;
        Cat.NoteKeyed();
        if (!_pttRequested) SetTransmit(true);
        else UpdateMicrophone();
        if (!_pttRequested) _programAudio = false;
        return _pttRequested;
    }

    public void SendProgramAudio(byte[] pcm)
    {
        if (!_programAudio || !_pttRequested) return;
        Link?.SendAudio(pcm);
        ProgramAudioSent += pcm.Length;
        if (IsTransmitting) Recording.Recorder.Feed(pcm, MuLaw.SampleRate, null, () => $"{TabName} {FrequencyText}");
    }
}
