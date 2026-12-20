using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Digital;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Modi digitali: il pulsante dei cavi virtuali e il server TCI (vedi <see cref="DigitalControl"/>).</summary>
public sealed partial class RadioViewModel : ITciRadio, IDigitalAudio
{
    private volatile bool _programAudio;

    public DigitalControl Digital { get; private set; } = null!;

    private void CreateDigital()
    {
        // 40003 è della FT-991A.
        var port = Profile.Id switch { "ic9700" => 40001, "ic705" => 40004, "ic7760" => 40005, _ => 40002 };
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

    public bool CanReceive(long hz) => Profile.CanReceive(hz);

    /// <summary>Larghezza di banda dei modi digitali: 3000 Hz (indice 34 di «1A 03»: 600 Hz + 100 Hz per ogni passo dal 10).</summary>
    public const int DigitalWidthIndex = 34;

    private DispatcherTimer? _bandwidthTimer;

    /// <summary>
    /// Dopo il cambio di modo la radio ha bisogno di un momento: la larghezza si manda quando il modo è già quello dati
    /// (solo dove il modo ha una larghezza regolabile: non in FM).
    /// </summary>
    public void TciSetDigitalBandwidth()
    {
        if (LinkState != LinkState.Online) return;
        _bandwidthTimer?.Stop();
        _bandwidthTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Normal, (_, _) =>
        {
            _bandwidthTimer?.Stop();
            if (LinkState != LinkState.Online || !HasFilterWidth) return;
            FilterWidth.Restore(Math.Min(DigitalWidthIndex, FilterWidth.Maximum));
        }, _dispatcher);
        _bandwidthTimer.Start();
    }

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
        _txFromProgram = IsTransmitting && programAudio;
        return IsTransmitting;
    }

    public void SendProgramAudio(byte[] pcm)
    {
        if (!_programAudio || !IsTransmitting) return;
        _audioLink?.SendRadioAudio(pcm);
        ProgramAudioSent += pcm.Length;
        var peak = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)(short)(pcm[i] | pcm[i + 1] << 8)));
        _programPeak = Math.Max(_programPeak, Math.Min(100, peak * 100 / 32767));
        RecordMicrophone(pcm, _audioRate > 0 ? _audioRate : 48000);
    }

    // ---------- Com'è andata la trasmissione di un programma ----------

    /// <summary>Sotto questa durata non si giudica: la radio può non aver ancora risposto con le misure.</summary>
    private const int ProgramTxCheckMs = 3000;

    private bool _txFromProgram;
    private int _poPeak, _alcPeak;
    private volatile int _programPeak;

    private void NoteProgramTransmission()
    {
        _txFromProgram = false;
        if (Environment.TickCount64 - _txStartedAt < ProgramTxCheckMs) return;
        var power = Math.Round(Scales.PowerPercent((int)Math.Round(_poPeak * Profile.PowerMeterFactor)));
        Digital.TciLogLine($"base: potenza misurata fino a {power}% (impostata {Drive}%), ALC {Math.Round(Scales.AlcPercent(_alcPeak))}%, " +
                           $"picco dal programma {_programPeak}%, modo {ModeName}{(DataMode ? "-D" : "")}");
        if (power < 1) _ = ExplainNoPowerAsync();
    }

    /// <summary>La radio è andata in trasmissione ma non è uscito nulla: di solito prende l'audio da un altro ingresso.</summary>
    private async Task ExplainNoPowerAsync()
    {
        if (HasAudioMenu) await CheckAudioMenuAsync();
        var advice = AudioMenuStatus.Length > 0 ? AudioMenuStatus
            : L.T("Controlla nel menu della radio «MOD Input > DATA MOD» (LAN in rete, USB con il cavo) e la potenza RF.");
        Status = L.T("La radio non ha dato potenza. ") + advice;
        Digital.TciLogLine($"base: nessuna potenza. {advice}");
    }
}
