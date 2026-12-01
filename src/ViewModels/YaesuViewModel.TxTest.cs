using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>
/// «Prova modulazione»: trasmette per pochi secondi, senza il microfono, da ascoltare con un'altra radio. Nella
/// prima metà manda silenzio: un rumore sentito allora non viene dall'audio del programma, ma nasce nella radio o
/// nel PC a cui è collegata. Nella seconda metà manda un tono: se si sente pulito, la strada fino all'antenna
/// funziona. Parte solo dopo una conferma, perché la radio trasmette davvero.
/// </summary>
public sealed partial class YaesuViewModel
{
    public const int ToneTestHz = 1000;
    /// <summary>Ampiezza del tono (su 1): abbastanza per sentirlo senza saturare l'ALC.</summary>
    public const double ToneTestAmplitude = 0.3;
    private const int ToneBlockSamples = MuLaw.SampleRate / 50;

    private System.Threading.Timer? _toneTimer;
    private volatile bool _toneActive;
    private bool _txWasTone;
    private long _toneStartedAt;

    /// <summary>Durata della prova, metà muta e metà con il tono (le prove automatiche la accorciano).</summary>
    public int ToneTestMs { get; set; } = 8000;

    /// <summary>La stazione interna (radio su questo PC o simulata): le prove automatiche ne ascoltano l'audio.</summary>
    internal StationShare? LocalShare => (Link as LocalStationLink)?.Share;

    public bool IsToneTesting => _toneActive;
    /// <summary>Si è nella prima metà della prova, quella muta.</summary>
    private bool InSilentHalf => _toneActive && Environment.TickCount64 - _toneStartedAt < ToneTestMs / 2;
    public string ToneTestText => _toneActive ? L.T("■ Ferma la prova") : L.T("Prova modulazione (muto + tono)");

    private ICommand? _toneTestCommand;
    public ICommand ToneTestCommand => _toneTestCommand ??= new RelayCommand(StartOrStopToneTest);

    private void StartOrStopToneTest()
    {
        if (_toneActive)
        {
            SetTransmit(false);
            return;
        }
        if (!IsOnline || IsTransmitting)
        {
            Status = !IsOnline ? L.T("La radio non è collegata.") : L.T("La radio sta già trasmettendo.");
            return;
        }
        var mode = YaesuCat.ModeName(DisplayedMode);
        if (mode.StartsWith("CW", StringComparison.Ordinal) || mode.StartsWith("RTTY", StringComparison.Ordinal))
        {
            Status = L.F($"In {mode} la radio non trasmette l'audio: scegli SSB, AM, FM o DATA.");
            return;
        }
        var outside = IsAmateurFrequency(_frequency) ? ""
            : L.T("ATTENZIONE: questa frequenza è fuori dalle bande radioamatoriali.\n\n");
        var question =
            L.F($"La radio trasmette DAVVERO per {ToneTestMs / 1000} secondi, senza il microfono:\n\n") +
            L.F($"    {FrequencyText} MHz  {mode}   potenza {PowerText}\n\n") + outside +
            L.F($"Primi {ToneTestMs / 2000} secondi: silenzio. Poi {ToneTestMs / 2000} secondi di tono.\n\n") +
            L.T("Prima controlla che l'antenna (o il carico fittizio) sia quella giusta, che la frequenza sia libera e che ") +
            L.T("la potenza sia bassa; identificati con il tuo nominativo.\n\n") +
            L.T("Per ascoltare, metti l'altra radio sulla stessa frequenza e nello stesso modo: IC-7300MK2 per HF e 50 MHz, ") +
            L.T("IC-9700 per 144 e 430 MHz. STOP TX (Esc) ferma subito.\n\nTrasmettere?");
        if (Confirm?.Invoke(L.T("Prova modulazione"), question) != true) return;
        // La conferma può essere rimasta aperta a lungo: si ricontrolla tutto.
        if (!IsOnline || IsTransmitting) return;
        SetTransmit(true);
        if (!_pttRequested) return;
        _txWasTone = true;
        _toneActive = true;
        var link = Link;
        var started = _toneStartedAt = Environment.TickCount64;
        long sent = 0;
        var gate = new object();
        _toneTimer = new System.Threading.Timer(_ =>
        {
            lock (gate)
            {
                var elapsed = Environment.TickCount64 - started;
                if (!_toneActive) return;
                if (elapsed >= ToneTestMs)
                {
                    Dispatcher.BeginInvoke(() => { if (_toneActive && ReferenceEquals(link, Link)) SetTransmit(false); });
                    return;
                }
                // Si manda il suono dovuto fino a questo momento (con un blocco di anticipo), a blocchi di 20 ms.
                var due = (elapsed + 20) * MuLaw.SampleRate / 1000;
                var half = (long)ToneTestMs / 2 * MuLaw.SampleRate / 1000;
                for (var blocks = 0; sent < due && blocks < 5; blocks++, sent += ToneBlockSamples)
                    link?.SendAudio(sent < half ? new byte[ToneBlockSamples * 2] : Tone(sent));
            }
        }, null, 0, 20);
        RaiseToneTest();
        RaiseTransmitAudio();
    }

    private static bool IsAmateurFrequency(long hz) => YaesuCat.Bands.Any(b => hz >= b.Low && hz <= b.High);

    /// <summary>20 ms di tono (PCM a 16 bit) a partire dal campione indicato.</summary>
    public static byte[] Tone(long firstSample)
    {
        var pcm = new byte[ToneBlockSamples * 2];
        for (var i = 0; i < ToneBlockSamples; i++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * ToneTestHz * (firstSample + i) / MuLaw.SampleRate) *
                                ToneTestAmplitude * short.MaxValue);
            pcm[2 * i] = (byte)value;
            pcm[2 * i + 1] = (byte)(value >> 8);
        }
        return pcm;
    }

    /// <summary>La prova finisce con la trasmissione, per qualunque motivo si fermi.</summary>
    private void StopToneTest()
    {
        if (!_toneActive && _toneTimer == null) return;
        _toneActive = false;
        _toneTimer?.Dispose();
        _toneTimer = null;
        RaiseToneTest();
    }

    private void RaiseToneTest()
    {
        Raise(nameof(IsToneTesting));
        Raise(nameof(ToneTestText));
    }
}
