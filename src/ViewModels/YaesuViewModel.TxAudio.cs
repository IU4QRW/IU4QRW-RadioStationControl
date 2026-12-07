using DualRigControl.Remote;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>
/// Il controllo della modulazione: durante ogni trasmissione si confronta il livello del microfono di questo PC
/// con quello che la stazione manda alla scheda audio USB della radio, per dire dove si perde la voce.
/// </summary>
public sealed partial class YaesuViewModel
{
    /// <summary>Prima di dare un giudizio si ascolta per questo tempo.</summary>
    public const int TxAudioCheckMs = 1500;

    private long _txAudioStartedAt = -1;
    private double _micPeakOnAir;
    private int _radioPeakOnAir;
    private string _txAudioVerdict = "";
    private bool _txFromProgram;
    private volatile int _programPeakOnAir;

    /// <summary>Sotto questo picco l'audio di un programma è troppo basso per far uscire la radio.</summary>
    private const int WeakProgramPeak = 10;

    public bool TxAudioVisible => _txAudioStartedAt >= 0 || _txAudioVerdict.Length > 0;

    /// <summary>L'audio che la stazione sta mandando alla radio (0…1).</summary>
    public double TxAudioLevel => _txAudioStartedAt >= 0 ? State.AudioToRadioPeak / 100.0 : 0;
    public string TxAudioLevelText => _txAudioStartedAt >= 0 ? $"{State.AudioToRadioPeak}%" : "";

    public string TxAudioHint => _txAudioStartedAt < 0 ? _txAudioVerdict : Judge(final: false);

    /// <summary>Da chiamare quando il PTT di questa scheda si accende o si spegne.</summary>
    private void TrackTransmitAudio(bool transmitting, bool fromProgram)
    {
        if (transmitting && _txAudioStartedAt < 0)
        {
            _txAudioStartedAt = Environment.TickCount64;
            _micPeakOnAir = 0;
            _radioPeakOnAir = 0;
            _programPeakOnAir = 0;
            _txFromProgram = fromProgram;
            _txAudioVerdict = "";
            _txWasTone = false;
        }
        else if (!transmitting && _txAudioStartedAt >= 0)
        {
            var longEnough = Environment.TickCount64 - _txAudioStartedAt >= TxAudioCheckMs;
            _txAudioVerdict = longEnough ? L.T("Ultima trasmissione. ") + Judge(final: true) : "";
            _txAudioStartedAt = -1;
            if (longEnough && _txFromProgram) NoteProgramTransmission();
        }
        else return;
        RaiseTransmitAudio();
    }

    /// <summary>Il picco (0…100) dell'audio che il programma manda in trasmissione.</summary>
    private void NoteProgramPeak(byte[] pcm)
    {
        var peak = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)(short)(pcm[i] | pcm[i + 1] << 8)));
        _programPeakOnAir = Math.Max(_programPeakOnAir, Math.Min(100, peak * 100 / 32767));
    }

    /// <summary>Nel registro (e, se qualcosa non va, nella riga in basso) com'è andata la trasmissione del programma.</summary>
    private void NoteProgramTransmission()
    {
        Digital.TciLogLine($"base: picco dal programma {_programPeakOnAir}%, picco alla stazione {_radioPeakOnAir}%, " +
                           $"uscita «{State.AudioToRadioDevice}», menu «{State.RadioAudioMenu}», PTT «{State.PttMethod}», " +
                           $"avviso «{State.AudioWarning}», modo {ModeBadge}, potenza {Drive} W");
        if (_programPeakOnAir < WeakProgramPeak || _radioPeakOnAir < 2 || State.AudioWarning.Length > 0) Status = _txAudioVerdict;
    }

    private string JudgeProgram(bool final, string target)
    {
        if (!final && Environment.TickCount64 - _txAudioStartedAt < TxAudioCheckMs) return L.T("Controllo l'audio del programma…");
        if (_programPeakOnAir == 0)
            return L.T("Il programma non sta mandando audio: in WSJT-X scegli «TCI audio» come ingresso e uscita.");
        if (_programPeakOnAir < WeakProgramPeak)
            return L.F($"Il programma manda un audio molto basso (picco {_programPeakOnAir}%): alza il cursore «Pwr» di WSJT-X, in basso a destra.");
        if (_radioPeakOnAir < 2)
            return L.F($"L'audio del programma (picco {_programPeakOnAir}%) non arriva alla stazione: controlla il collegamento (VPN).");
        return L.F($"L'audio del programma arriva a {target} (picco {_radioPeakOnAir}%).{PathSummary()}");
    }

    private void ForgetTransmitAudio()
    {
        _txAudioStartedAt = -1;
        _txAudioVerdict = "";
        RaiseTransmitAudio();
    }

    private void SampleTransmitAudio()
    {
        if (_txAudioStartedAt < 0) return;
        _micPeakOnAir = Math.Max(_micPeakOnAir, MicrophoneLevel);
        _radioPeakOnAir = Math.Max(_radioPeakOnAir, State.AudioToRadioPeak);
    }

    private string Judge(bool final)
    {
        if (!HasState) return "";
        var silent = L.T("FASE 1 di 2: mando silenzio. Sull'altra radio non dovresti sentire nessun ronzio.");
        if (!State.ReportsTransmitAudio)
            return !final && InSilentHalf ? silent
                : L.T("La stazione remota ha una versione precedente: aggiornala per controllare l'audio di trasmissione. " +
                  "Intanto, con «Prova modulazione»: se sull'altra radio senti il tono pulito, il problema è il microfono di " +
                  "questo PC; altrimenti è sul PC della radio o nella radio.");
        if (!State.HasAudioToRadio)
            return L.T("La stazione non ha l'audio verso la radio: nella stazione scegli come uscita «USB Audio CODEC», poi fermala e riavviala.");
        var device = State.AudioToRadioDevice;
        if (device.Length > 0 && !LooksLikeRadioCodec(device))
            return L.F($"ATTENZIONE: nella stazione l'uscita verso la radio è «{device}», che non sembra la scheda USB della ") +
                   L.T("radio. Scegli lì «USB Audio CODEC», poi ferma e riavvia la stazione.");
        if (!final && InSilentHalf) return silent;
        var target = device.Length > 0 ? L.F($"«{device}» della stazione") : L.T("la scheda audio della radio");
        if (_txFromProgram) return JudgeProgram(final, target);
        if (!final && !_toneActive && Environment.TickCount64 - _txAudioStartedAt < TxAudioCheckMs)
            return L.T("Controllo l'audio: parla nel microfono…");
        if (!_txWasTone && AudioEnabled && !IsDemo && _micPeakOnAir < 0.02)
            return L.T("Il microfono di questo PC non dà segnale: scegli quello giusto nella riga «Mic» in alto e premi «Prova» " +
                   "(controlla anche in Windows: Privacy → Microfono).");
        if (_txWasTone)
        {
            if (!final) return L.F($"FASE 2 di 2: mando il tono a {target}. Sull'altra radio dovresti sentirlo pulito.{PttNote()}");
            if (_radioPeakOnAir < 2)
                return L.T("Il tono non è arrivato alla stazione: controlla il collegamento (VPN) e lascia finire la prova.");
            return L.F($"Il tono è arrivato a {target} (picco {_radioPeakOnAir}%).{PathSummary()} Sull'altra radio: ") +
                   L.T("silenzio e poi tono pulito → la radio usa l'audio USB: se la voce non va, controlla il microfono di questo PC; ") +
                   L.T("ronzio senza tono → la radio non sta usando l'audio USB: ") +
                   $"{MenuAdvice()}";
        }
        if (_radioPeakOnAir < 2)
            return L.T("Alla stazione non arriva la voce: controlla il microfono scelto, il guadagno accanto a «Mic» e il collegamento.");
        var loud = _radioPeakOnAir >= 95 ? L.T(" Il livello è al massimo e può distorcere: abbassa il guadagno accanto a «Mic».") : "";
        return L.F($"La voce arriva a {target} (picco {_radioPeakOnAir}%).{loud}{PathSummary()} Se sull'altra radio senti un ronzio ") +
               L.T("o solo la portante, premi «Prova modulazione».");
    }

    private string PttNote() => State.PttMethod.Length > 0 ? $" PTT: {State.PttMethod}." : "";

    /// <summary>Ciò che la stazione ha letto nel menu della radio e come ha mandato in trasmissione.</summary>
    private string PathSummary()
    {
        if (!State.ReportsAudioMenu) return L.T(" Aggiorna la stazione remota alla 1.10.0: legge i menu audio della radio.");
        return PttNote() +
               (State.RadioAudioMenu.Length > 0 ? L.F($" Menu radio {State.RadioAudioMenu}.") : L.T(" Menu audio della radio non letti.")) +
               (State.AudioWarning.Length > 0 ? L.F($" ATTENZIONE: {State.AudioWarning}") : "");
    }

    private string MenuAdvice() => State.AudioWarning.Length > 0 ? L.T("vedi l'avviso.")
        : State.RadioAudioMenu.Length > 0
            ? L.T("i menu letti qui sopra dicono come è impostata la radio.")
            : L.F($"nel menu della radio, per {ModeBadge}, {RadioAudioMenu(DisplayedMode)}.");

    /// <summary>Sotto «Prova modulazione»: come la radio è impostata per l'audio di trasmissione.</summary>
    public string TxPathText => !HasState ? ""
        : !State.ReportsAudioMenu ? L.T("Aggiorna la stazione remota (1.10.0) per leggere i menu audio della radio.")
        : State.RadioAudioMenu.Length == 0 ? L.T("Menu audio della radio non ancora letti (o modo senza audio dal PC).")
        : L.F($"Menu radio: {State.RadioAudioMenu}\nPTT: {State.PttMethod}") +
          (State.AutoUsbAudio ? L.T("\nAudio USB automatico: quando ti scolleghi il menu torna com'era.") : "") +
          (State.AudioWarning.Length > 0 ? L.F($"\nATTENZIONE: {State.AudioWarning}") : "") +
          (State.CanUseUsbAudio && !State.AudioMenuControl
              ? L.T("\nPer cambiarlo da qui servono la stazione 1.10.0 e «Consenti di trasmettere».") : "");

    /// <summary>Il nome che Windows dà alla scheda audio USB della radio.</summary>
    public static bool LooksLikeRadioCodec(string device) =>
        device.Contains("USB Audio", StringComparison.OrdinalIgnoreCase) || device.Contains("CODEC", StringComparison.OrdinalIgnoreCase);

    /// <summary>Le voci del menu della FT-991A che scelgono l'audio USB per il modo in uso.</summary>
    public static string RadioAudioMenu(char mode)
    {
        var name = YaesuCat.ModeName(mode);
        if (name.StartsWith("DATA", StringComparison.Ordinal)) return L.T("imposta DATA IN SELECT = REAR e DATA PORT SELECT = USB");
        if (name.StartsWith("FM", StringComparison.Ordinal)) return L.T("imposta FM MIC SELECT = REAR e FM PKT PORT SELECT = USB");
        if (name.StartsWith("AM", StringComparison.Ordinal)) return L.T("imposta AM MIC SELECT = REAR e AM PORT SELECT = USB");
        return L.T("imposta SSB MIC SELECT = REAR e SSB PORT SELECT = USB");
    }

    private void RaiseTransmitAudio()
    {
        Raise(nameof(TxAudioVisible));
        Raise(nameof(TxAudioLevel));
        Raise(nameof(TxAudioLevelText));
        Raise(nameof(TxAudioHint));
        Raise(nameof(TxClock));
    }
}
