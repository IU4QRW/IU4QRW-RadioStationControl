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

    /// <summary>
    /// Il modo appena chiesto da un programma, finché la stazione non lo conferma. Rispondendo con il modo vecchio
    /// WSJT-X segnava «TCI non è riuscito a impostare la modalità».
    /// </summary>
    private const int ModeConfirmMs = 2500;
    private string _tciWantedMode = "";
    private long _tciWantedUntil;

    public string TciMode
    {
        get
        {
            var actual = !HasState ? "usb" : YaesuCat.ModeName(DisplayedMode) switch
            {
                "LSB" => "lsb", "USB" => "usb", "CW-U" or "CW-L" => "cw", "AM" or "AM-N" => "am",
                "DATA-U" => "digu", "DATA-L" or "RTTY-L" => "digl", "RTTY-U" => "digu", _ => "nfm",
            };
            if (_tciWantedUntil == 0) return actual;
            if (actual != _tciWantedMode && Environment.TickCount64 < _tciWantedUntil) return _tciWantedMode;
            _tciWantedUntil = 0;
            return actual;
        }
    }

    public int Drive => (int)Math.Clamp(Math.Round(Power), 0, 100);

    /// <summary>Nei modi dati la larghezza va a 3000 Hz (come per il cambio di modo o di banda chiesto da un programma).</summary>
    public void TciSetDigitalBandwidth()
    {
        if (IsOnline) _ = WidenDataFilterAsync();
    }

    /// <summary>La FT-991A riceve da 30 kHz a 56 MHz, da 118 a 164 MHz e da 420 a 470 MHz.</summary>
    public bool CanReceive(long hz) => hz is >= 30_000 and <= 56_000_000 or >= 118_000_000 and <= 164_000_000 or >= 420_000_000 and <= 470_000_000;

    // ---------- Filtro largo nei modi dati chiesti da un programma ----------

    /// <summary>Nei modi dati la larghezza «di serie» della FT-991A è 500 Hz; la voce 17 di «SH0» è 3000 Hz (manuale CAT 1711-D).</summary>
    private const int DataWidthIndex = 17;
    private const int DataFilterDelayMs = 600;
    private int _dataFilterRequest;

    private static string BandOf(long hz) => YaesuCat.Bands.FirstOrDefault(b => hz >= b.Low && hz <= b.High).Name ?? "";

    /// <summary>
    /// Un programma ha messo la radio in DATA o le ha cambiato banda: poco dopo, se è davvero in DATA, si toglie
    /// «Stretto» e si mette la larghezza di 3000 Hz. Dentro la stessa banda la scelta dell'operatore resta.
    /// </summary>
    private async Task WidenDataFilterAsync()
    {
        var request = ++_dataFilterRequest;
        await Task.Delay(DataFilterDelayMs);
        if (request != _dataFilterRequest || Link is not { } link || !IsOnline || State.Role is "tune" or "listen") return;
        // Il modo si chiede alla radio: cambiando banda può richiamarne un altro.
        if (await link.CatRequestAsync("MD0;") is not ("MD0C;" or "MD08;") || !ReferenceEquals(link, Link)) return;
        Send("NA0", "NA00;");
        Send("SH0", YaesuCat.Setting("SH0").Command(DataWidthIndex));
    }

    public void TciSetFrequency(long hz)
    {
        if (!IsOnline || hz == Frequency) return;
        var newBand = BandOf(hz) != BandOf(Frequency);
        SetFrequency(hz);
        if (newBand) _ = WidenDataFilterAsync();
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
        if (!IsOnline) return;
        // Anche se la radio è già in DATA: il filtro può essere rimasto quello stretto.
        if (mode is "digu" or "digl") _ = WidenDataFilterAsync();
        if (mode == TciMode) return;
        char? code = mode switch
        {
            "lsb" => '1', "usb" => '2', "cw" => '3', "am" => '5', "nfm" or "fm" => '4', "digu" => 'C', "digl" => '8', _ => null,
        };
        if (code is not { } wanted) return;
        SetMode(wanted);
        _tciWantedMode = mode == "fm" ? "nfm" : mode;
        _tciWantedUntil = Environment.TickCount64 + ModeConfirmMs;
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
        NoteProgramPeak(pcm);
        if (IsTransmitting) Recording.Recorder.Feed(pcm, MuLaw.SampleRate, null, () => $"{TabName} {FrequencyText}");
    }
}
