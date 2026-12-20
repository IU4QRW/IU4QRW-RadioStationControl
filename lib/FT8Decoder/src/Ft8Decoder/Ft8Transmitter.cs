using System.Runtime.Versioning;
using Ft8Decoder.Audio;

namespace Ft8Decoder;

/// <summary>Sequenza di trasmissione: periodi pari (:00, :30) o dispari (:15, :45).</summary>
public enum Ft8Slot { Even, Odd }

/// <summary>
/// Calendario dei periodi: 15 s in FT8, 7,5 s in FT4, 15/30/60/120/300 s in Q65
/// (<c>trPeriod</c>; 0 = 60 s, il default di WSJT-X per Q65), 15..1800 s in FST4 (default 60) e 120..1800 s in FST4W (default 120).
/// </summary>
public static class Ft8Period
{
    public const double Seconds = 15.0;
    /// <summary>Ritardo nominale dell'audio di trasmissione dall'inizio del periodo (DT = 0) in FT8.</summary>
    public const double AudioDelaySeconds = 0.5;

    private static int Q65Tr(int trPeriod) => trPeriod is 15 or 30 or 60 or 120 or 300 ? trPeriod :
        trPeriod == 0 ? 60 : throw new ArgumentException($"periodo Q65 non valido: {trPeriod} s (15, 30, 60, 120 o 300)");

    /// <summary>Periodo FST4 (15..1800 s, default 60) o FST4W (120..1800 s, default 120).</summary>
    internal static int Fst4Tr(DigitalMode mode, int trPeriod)
    {
        if (trPeriod == 0) return mode == DigitalMode.Fst4W ? 120 : 60;
        bool ok = trPeriod is 120 or 300 or 900 or 1800 || (mode == DigitalMode.Fst4 && trPeriod is 15 or 30 or 60);
        return ok ? trPeriod : throw new ArgumentException($"periodo {mode} non valido: {trPeriod} s");
    }

    /// <summary>Durata del periodo T/R.</summary>
    public static double PeriodSeconds(DigitalMode mode, int trPeriod = 0) => mode switch
    {
        DigitalMode.Ft4 => 7.5,
        DigitalMode.Q65 => Q65Tr(trPeriod),
        DigitalMode.Fst4 or DigitalMode.Fst4W => Fst4Tr(mode, trPeriod),
        DigitalMode.Wspr => trPeriod is 0 or 120 ? 120 : throw new ArgumentException($"periodo WSPR non valido: {trPeriod} s (120)"),
        DigitalMode.Jt65 => trPeriod is 0 or 60 ? 60 : throw new ArgumentException($"periodo JT65 non valido: {trPeriod} s (60)"),
        DigitalMode.Jt9 => trPeriod is 0 or 60 ? 60 : throw new ArgumentException($"periodo JT9 non valido: {trPeriod} s (60)"),
        DigitalMode.Jt4 => trPeriod is 0 or 60 ? 60 : throw new ArgumentException($"periodo JT4 non valido: {trPeriod} s (60)"),
        DigitalMode.Msk144 => trPeriod == 0 ? 15 : trPeriod is 5 or 10 or 15 or 30 ? trPeriod
            : throw new ArgumentException($"periodo MSK144 non valido: {trPeriod} s (5, 10, 15, 30)"),
        _ => 15.0,
    };

    /// <summary>Partenza dell'audio di trasmissione dall'inizio del periodo, come il modulatore di WSJT-X
    /// (FT8 0,5 s, FT4 0,3 s, Q65 0,5 s fino a 30 s e 1 s per i periodi piu' lunghi, FST4/FST4W 1 s, 0,5 s in FST4-15, WSPR, JT65 e JT9 1 s).</summary>
    public static double TxAudioDelaySeconds(DigitalMode mode, int trPeriod = 0) => mode switch
    {
        DigitalMode.Ft4 => 0.3,
        DigitalMode.Q65 => Q65Tr(trPeriod) <= 30 ? 0.5 : 1.0,
        DigitalMode.Fst4 or DigitalMode.Fst4W => Fst4Tr(mode, trPeriod) == 15 ? 0.5 : 1.0,
        DigitalMode.Wspr or DigitalMode.Jt65 or DigitalMode.Jt9 or DigitalMode.Jt4 => 1.0,
        DigitalMode.Msk144 => 0.0,
        _ => 0.5,
    };

    /// <summary>Durata del segnale trasmesso (FT4 comprese le due rampe; Q65 85 simboli).</summary>
    public static double SignalSeconds(DigitalMode mode, int trPeriod = 0) => mode switch
    {
        DigitalMode.Ft4 => 105 * 0.048,
        DigitalMode.Q65 => 85.0 * Dsp.Q65DecodeOptions.NspsOf(Q65Tr(trPeriod)) / 12000.0,
        DigitalMode.Fst4 or DigitalMode.Fst4W => 160.0 * Dsp.Fst4DecodeOptions.NspsOf(Fst4Tr(mode, trPeriod)) / 12000.0,
        DigitalMode.Wspr => 162 * 8192 / 12000.0,
        DigitalMode.Jt65 => 126 * 4096 / 11025.0,
        DigitalMode.Jt9 => 85 * 6912 / 12000.0,
        DigitalMode.Jt4 => 206 * 2520 / 11025.0,
        DigitalMode.Msk144 => PeriodSeconds(mode, trPeriod) - 0.5,
        _ => 79 * 0.16,
    };

    /// <summary>
    /// Prossimo periodo utile della sequenza (o il primo qualsiasi se null): quello in corso se
    /// l'audio puo' ancora partire entro <paramref name="maxLate"/> secondi dall'inizio nominale.
    /// </summary>
    public static DateTime NextStart(DateTime nowUtc, Ft8Slot? slot, double maxLate, DigitalMode mode = DigitalMode.Ft8, int trPeriod = 0)
    {
        long ticksPerPeriod = TimeSpan.FromSeconds(PeriodSeconds(mode, trPeriod)).Ticks;
        long now = nowUtc.Ticks - DateTime.UnixEpoch.Ticks;
        long p = now / ticksPerPeriod;
        double into = (now - p * ticksPerPeriod) / (double)TimeSpan.TicksPerSecond;
        if (into > TxAudioDelaySeconds(mode, trPeriod) + maxLate) p++;
        if (slot is { } s && (p & 1) != (s == Ft8Slot.Odd ? 1 : 0)) p++;
        return new DateTime(DateTime.UnixEpoch.Ticks + p * ticksPerPeriod, DateTimeKind.Utc);
    }

    /// <summary>Sequenza (pari/dispari) del periodo che inizia a <paramref name="periodStartUtc"/>.</summary>
    public static Ft8Slot SlotOf(DateTime periodStartUtc, DigitalMode mode = DigitalMode.Ft8, int trPeriod = 0) =>
        ((periodStartUtc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.FromSeconds(PeriodSeconds(mode, trPeriod)).Ticks & 1) == 0 ? Ft8Slot.Even : Ft8Slot.Odd;

    /// <summary>Inizio del periodo che contiene <paramref name="utc"/>.</summary>
    public static DateTime StartOf(DateTime utc, DigitalMode mode = DigitalMode.Ft8, int trPeriod = 0)
    {
        long tp = TimeSpan.FromSeconds(PeriodSeconds(mode, trPeriod)).Ticks;
        long t = utc.Ticks - DateTime.UnixEpoch.Ticks;
        return new DateTime(DateTime.UnixEpoch.Ticks + t / tp * tp, DateTimeKind.Utc);
    }
}

/// <summary>Esito di una trasmissione.</summary>
/// <param name="PeriodStartUtc">Inizio del periodo in cui si e' trasmesso.</param>
/// <param name="AudioStartUtc">Ora prevista di uscita del primo campione trasmesso.</param>
/// <param name="SkippedSeconds">Parte iniziale del segnale saltata (partenza in ritardo).</param>
/// <param name="Completed">false se interrotta.</param>
public sealed record Ft8TxResult(Ft8TxMessage Message, float FrequencyHz, DateTime PeriodStartUtc, DateTime AudioStartUtc,
    double SkippedSeconds, bool Completed);

/// <summary>
/// Trasmissione FT8 temporizzata come in WSJT-X: l'audio parte 0,5 s dopo l'inizio del periodo
/// (DT = 0 per chi riceve); se si parte in ritardo, entro <see cref="MaxLateStartSeconds"/>,
/// l'inizio del segnale viene saltato come fa il modulatore di WSJT-X, altrimenti si aspetta il
/// periodo successivo della sequenza scelta. Il PTT si comanda dall'evento <see cref="Ptt"/>
/// (CAT, porta seriale...) oppure con il VOX della radio.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Ft8Transmitter : IDisposable
{
    private readonly WaveOutSink _sink;
    private readonly bool _ownsSink;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private CancellationTokenSource? _current;

    /// <param name="sink">Uscita audio; se null il dispositivo predefinito a 48 kHz.</param>
    /// <param name="disposeSink">Chiude anche <paramref name="sink"/> con il trasmettitore.</param>
    public Ft8Transmitter(WaveOutSink? sink = null, bool disposeSink = false)
    {
        _ownsSink = sink == null || disposeSink;
        _sink = sink ?? new WaveOutSink(-1, Ft8Encoder.TxSampleRate);
    }

    /// <summary>Ampiezza in uscita, 0..1 del fondo scala (lo "Pwr" di WSJT-X).</summary>
    public double Level { get; set; } = 0.5;

    /// <summary>Anticipo del PTT sull'audio (il "Tx delay" di WSJT-X).</summary>
    public double TxDelaySeconds { get; set; } = 0.2;

    /// <summary>Ritardo massimo accettato sull'inizio nominale; oltre si attende il periodo successivo
    /// (in FT4 al massimo 1 s, il segnale dura solo 5 s).</summary>
    public double MaxLateStartSeconds { get; set; } = 2.0;

    private double MaxLate(DigitalMode mode) => mode == DigitalMode.Ft4 ? Math.Min(MaxLateStartSeconds, 1.0) : MaxLateStartSeconds;

    /// <summary>PTT: true = trasmissione, false = ricezione. Chiamato dal thread di trasmissione.</summary>
    public event Action<bool>? Ptt;

    /// <summary>Errore nel rilascio del PTT (la radio potrebbe essere rimasta in trasmissione!).</summary>
    public event Action<Exception>? PttError;

    /// <summary>Trasmissione in corso.</summary>
    public bool IsTransmitting => _busy.CurrentCount == 0;

    /// <summary>
    /// Prossimo periodo utile della sequenza (o il primo qualsiasi se null): quello in corso se
    /// l'audio puo' ancora partire entro <paramref name="maxLate"/> secondi dall'inizio nominale.
    /// </summary>
    public static DateTime NextPeriodStart(DateTime nowUtc, Ft8Slot? slot, double maxLate, DigitalMode mode = DigitalMode.Ft8, int trPeriod = 0) =>
        Ft8Period.NextStart(nowUtc, slot, maxLate, mode, trPeriod);

    /// <summary>Periodo in cui <see cref="TransmitAsync"/> trasmetterebbe se chiamato ora (Q65: <paramref name="trPeriod"/> s).</summary>
    public DateTime NextTransmitPeriod(Ft8Slot? slot, DigitalMode mode = DigitalMode.Ft8, int trPeriod = 0) =>
        NextPeriodStart(DateTime.UtcNow.AddSeconds(TxDelaySeconds), slot, MaxLate(mode), mode, trPeriod);

    /// <summary>Trasmette un messaggio nel prossimo periodo della sequenza.</summary>
    /// <param name="frequencyHz">Frequenza audio del tono 0 (la "Tx" di WSJT-X).</param>
    /// <param name="slot">Pari/dispari; null = il primo periodo utile.</param>
    public Task<Ft8TxResult> TransmitAsync(Ft8TxMessage message, float frequencyHz, Ft8Slot? slot, CancellationToken cancel = default)
    {
        if (!message.IsValid) throw new ArgumentException($"messaggio non codificabile: {message.Message}", nameof(message));
        return Task.Factory.StartNew(() => Transmit(message, frequencyHz, slot, cancel),
            cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Tono fisso per la regolazione (il "Tune" di WSJT-X).</summary>
    public Task TuneAsync(float frequencyHz, TimeSpan duration, CancellationToken cancel = default) =>
        Task.Factory.StartNew(() =>
        {
            int n = (int)(duration.TotalSeconds * Ft8Encoder.TxSampleRate);
            var pcm = new short[n];
            double level = Level;
            // tono continuo alla frequenza del tono 0
            double w = 2 * Math.PI * frequencyHz / Ft8Encoder.TxSampleRate;
            for (int i = 0; i < n; i++) pcm[i] = (short)Math.Round(32767.0 * level * Math.Sin(w * i));
            Run(cancel, token =>
            {
                SetPtt(true);
                if (!PreciseClock.WaitUntil(DateTime.UtcNow.AddSeconds(TxDelaySeconds), token)) return false;
                return _sink.Play(pcm, token);
            });
        }, cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Interrompe subito la trasmissione o l'attesa in corso.</summary>
    public void Stop()
    {
        _current?.Cancel();
        _sink.Stop();
    }

    private Ft8TxResult Transmit(Ft8TxMessage message, float frequencyHz, Ft8Slot? slot, CancellationToken cancel)
    {
        var mode = message.Mode;
        var wave = Ft8Encoder.Synthesize(message, frequencyHz);
        var pcm = Ft8Encoder.ToPcm16(wave, Level);
        // il PTT deve precedere l'audio di TxDelaySeconds: conta anche quello nel ritardo
        var period = NextTransmitPeriod(slot, mode, message.TrPeriod);
        var audioStart = period.AddSeconds(Ft8Period.TxAudioDelaySeconds(mode, message.TrPeriod));
        double skipped = 0;
        bool done = false;
        Run(cancel, token =>
        {
            if (!PreciseClock.WaitUntil(audioStart.AddSeconds(-TxDelaySeconds), token)) return false;
            SetPtt(true);
            var start = audioStart;
            var earliest = DateTime.UtcNow.AddSeconds(TxDelaySeconds);
            if (earliest > start) start = earliest;   // partenza in ritardo: si salta l'inizio
            int lateSkip = (int)Math.Round((start - audioStart).TotalSeconds * Ft8Encoder.TxSampleRate);
            done = _sink.Play(pcm.AsSpan(Math.Min(lateSkip, pcm.Length)), start, out double s, token);
            skipped = (double)lateSkip / Ft8Encoder.TxSampleRate + s;
            return done;
        });
        return new Ft8TxResult(message, frequencyHz, period, audioStart.AddSeconds(skipped), skipped, done);
    }

    private void Run(CancellationToken cancel, Func<CancellationToken, bool> body)
    {
        _busy.Wait(cancel);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _current = cts;
        try { body(cts.Token); }
        finally
        {
            try { SetPtt(false); }
            catch (Exception ex) { PttError?.Invoke(ex); }   // non nasconde l'eccezione originale
            _current = null;
            _busy.Release();
        }
    }

    private bool _pttOn;
    private void SetPtt(bool on)
    {
        if (_pttOn == on) return;
        _pttOn = on;
        Ptt?.Invoke(on);
    }

    public void Dispose()
    {
        Stop();
        if (_ownsSink) _sink.Dispose();
        _busy.Dispose();
    }
}
