using System.Collections.Concurrent;
using System.Diagnostics;

namespace Ft8Decoder;

/// <summary>Una decodifica prodotta da <see cref="Ft8RealtimeDecoder"/>.</summary>
/// <param name="PeriodStartUtc">Inizio (UTC) del periodo di 15 s.</param>
/// <param name="Stage">Passaggio che l'ha prodotta: 41, 47 o 50 simboli ricevuti.</param>
public readonly record struct Ft8RealtimeDecode(DateTime PeriodStartUtc, int Stage, Ft8Decode Decode)
{
    /// <summary>In Q65 la decodifica completa (snr1, tipo q0..q5, periodi mediati); in
    /// <see cref="Decode"/> ApType = tipo e Quality = periodi mediati.</summary>
    public Q65Decode? Q65 { get; init; }

    /// <summary>In FST4/FST4W la decodifica completa (AP e qualita').</summary>
    public Fst4Decode? Fst4 { get; init; }

    /// <summary>In WSPR la decodifica completa (frequenza RF, deriva, riga di ALL_WSPR.TXT).</summary>
    public Dsp.WsprDecode? Wspr { get; init; }

    /// <summary>In JT65 la decodifica completa (sync, deriva, qualita' del decoder Reed-Solomon soft).</summary>
    public Dsp.Jt65Decode? Jt65 { get; init; }

    /// <summary>In JT9 la decodifica completa (sync, frequenza non arrotondata, deriva).</summary>
    public Dsp.Jt9Decode? Jt9 { get; init; }

    /// <summary>In MSK144 la decodifica completa (istante nel periodo, frequenza stimata, MSK40).</summary>
    public Dsp.Msk144Decode? Msk144 { get; init; }

    /// <summary>In JT4 la riga completa (sincronismo, ricerca profonda, media).</summary>
    public Dsp.Jt4Decode? Jt4 { get; init; }

    public override string ToString() => Q65 is { } q ? $"{PeriodStartUtc:HHmmss} {q}" :
        Fst4 is { } f ? $"{PeriodStartUtc:HHmmss} {f}" : Wspr is { } w ? w.ConsoleLine() :
        Jt65 is { } j ? j.ConsoleLine(PeriodStartUtc.Hour * 100 + PeriodStartUtc.Minute) :
        Jt9 is { } j9 ? j9.ConsoleLine(PeriodStartUtc.Hour * 100 + PeriodStartUtc.Minute) :
        Msk144 is { } m ? m.ConsoleLine() : Jt4 is { } j4 ? j4.ConsoleLine(PeriodStartUtc.Hour * 100 + PeriodStartUtc.Minute) :
        $"{PeriodStartUtc:HHmmss} {Decode}";
}

/// <summary>Fine di un passaggio di decodifica.</summary>
/// <param name="Decodes">Decodifiche nuove prodotte dal passaggio.</param>
/// <param name="QueueDelay">Attesa in coda (il passaggio precedente non era ancora finito).</param>
/// <param name="DecodeTime">Durata della decodifica.</param>
public readonly record struct Ft8StageInfo(DateTime PeriodStartUtc, int Stage, int Decodes, TimeSpan QueueDelay, TimeSpan DecodeTime);

/// <summary>
/// Decodifica FT8 su un flusso continuo di campioni (12000 Hz, 16 bit), come WSJT-X: i
/// campioni vengono allineati ai periodi UTC di 15 s e il periodo viene decodificato quando
/// sono arrivati 41, 47 e 50 simboli (11,8 s, 13,5 s e 14,4 s dall'inizio). Le decodifiche
/// avvengono in ordine su un thread dedicato, quindi <see cref="Write(ReadOnlySpan{short}, DateTime)"/>
/// non blocca mai la cattura audio.
/// <para>
/// I passaggi sono gli stessi di <see cref="ManagedFt8Decoder.Decode"/>: un flusso che
/// contiene periodi completi da' esattamente le stesse decodifiche della decodifica dei file.
/// </para>
/// <para>
/// L'orologio: ogni blocco di campioni porta l'ora UTC del suo primo campione. Le posizioni
/// si contano sui campioni; la differenza rispetto alle ore dichiarate viene mediata e, se
/// supera <see cref="ClockToleranceSeconds"/>, il flusso viene riallineato (inserendo zeri o
/// sovrascrivendo). Salti oltre <see cref="ResyncSeconds"/> riallineano subito.
/// </para>
/// </summary>
public sealed class Ft8RealtimeDecoder : IDisposable
{
    public const int SampleRate = ManagedFt8Decoder.SampleRate;
    private const int SymbolSamples = 3456;                           // passo di nzhsym
    private static readonly long EpochTicks = DateTime.UnixEpoch.Ticks;
    private readonly int Period;            // campioni per periodo: 180000 (FT8), 90000 (FT4), T/R*12000 (Q65)
    private readonly int[] Stages;          // FT8 41/47/50, FT4 21 (21*3456 campioni = 6,048 s), Q65 85
    private readonly int[] _stageAt;        // campioni necessari per ogni passaggio

    private readonly ManagedFt8Decoder? _decoder;
    private readonly Dsp.Ft4Decoder? _ft4;
    private readonly Dsp.Q65Decoder? _q65;
    private Dsp.Q65DecodeOptions _q65Options = new();
    private volatile bool _q65Clear;
    private readonly Dsp.Fst4Decoder? _fst4;
    private Dsp.Fst4DecodeOptions _fst4Options = new();
    private readonly Dsp.WsprDecoder? _wspr;
    private readonly Dsp.Jt65Decoder? _jt65;
    private Dsp.Jt65Options _jt65Options = new();
    private readonly Dsp.Jt9Decoder? _jt9;
    private Dsp.Jt9Options _jt9Options = new();
    private readonly Dsp.Msk144Decoder? _msk;
    private Dsp.Msk144Options _mskOptions = new();
    private readonly int _mskTr;
    private readonly Dsp.Jt4Decoder? _jt4;
    private Dsp.Jt4Options _jt4Options = new();
    private volatile bool _jt4Clear;
    private readonly bool _ownsDecoder;
    private readonly short[] _buf;
    private long _pos = long.MinValue;      // indice assoluto (campioni dall'epoca Unix) del prossimo campione
    private long _period = long.MinValue;   // periodo corrente (indice assoluto)
    private int _nextStage;
    private double _drift;                  // media di (ora dichiarata - posizione contata), in campioni
    private readonly object _writeLock = new();

    private readonly BlockingCollection<Job> _queue = new();
    private readonly Thread _worker;
    private int _pending;
    private readonly object _idle = new();
    private bool _disposed;

    private sealed record Job(short[] Samples, DateTime Start, int Utc, int Stage, Ft8DecodeOptions Options, Dsp.Q65DecodeOptions Q65,
        Dsp.Fst4DecodeOptions Fst4, Dsp.WsprOptions? Wspr, Dsp.Jt65Options Jt65, Dsp.Jt9Options Jt9, Dsp.Msk144Options Msk, Dsp.Jt4Options Jt4,
        long Enqueued);

    /// <summary>JT4: blocchi di 3456 campioni dopo i quali WSJT-X decodifica (hsymStop = 176, 50,688 s).</summary>
    public const int Jt4DecodeAtBlocks = 176;

    /// <summary>JT65: blocchi di 3456 campioni dopo i quali WSJT-X decodifica (hsymStop = 174, 50,112 s).</summary>
    public const int Jt65DecodeAtBlocks = 174;

    /// <summary>WSPR: blocchi di 3456 campioni dopo i quali WSJT-X decodifica (hsymStop = 396, 114,048 s).</summary>
    public const int WsprDecodeAtBlocks = 396;

    /// <summary>Istante di decodifica Q65 di WSJT-X dall'inizio del periodo (s), per periodo T/R.</summary>
    public static double Q65DecodeAtSeconds(int trPeriod) => trPeriod switch
    {
        15 => 13.8, 30 => 27.6, 120 => 117.5, 300 => 296.6, _ => 56.4,
    };

    /// <summary>FST4/FST4W: blocchi di 3456 campioni (0,288 s) dopo i quali WSJT-X decodifica (hsymStop);
    /// con ritardo EME (solo fino a 300 s) qualche blocco in piu'.</summary>
    public static int Fst4DecodeAtBlocks(int trPeriod, bool eme = false) => (trPeriod, eme) switch
    {
        (15, false) => 39, (30, false) => 85, (60, false) => 187, (120, false) => 387, (300, false) => 1003,
        (15, true) => 48, (30, true) => 95, (60, true) => 197, (120, true) => 396, (300, true) => 1012,
        (900, _) => 3107, (1800, _) => 6232, _ => throw new ArgumentException($"periodo FST4 non valido: {trPeriod} s"),
    };

    /// <param name="options">Parametri iniziali (modificabili con <see cref="Options"/>).</param>
    /// <param name="decoder">Decoder da usare; se null ne crea uno proprio.</param>
    /// <param name="mode">FT8 (periodi di 15 s, passaggi a 41/47/50 simboli), FT4 (periodi di
    /// 7,5 s, un passaggio a 6,048 s come WSJT-X) o Q65 (un passaggio, "85", all'istante di
    /// <see cref="Q65DecodeAtSeconds"/>). In FT4 e Q65 <paramref name="decoder"/> non si usa.</param>
    /// <param name="q65">Solo Q65: periodo, sottomodo, Ftol, media... (frequenza RX, profondita' 1..3,
    /// nominativi e stato del QSO vengono da <see cref="Options"/>).</param>
    public Ft8RealtimeDecoder(Ft8DecodeOptions? options = null, ManagedFt8Decoder? decoder = null, DigitalMode mode = DigitalMode.Ft8,
        Dsp.Q65DecodeOptions? q65 = null, Dsp.Fst4DecodeOptions? fst4 = null, Dsp.Jt65Options? jt65 = null, Dsp.Jt9Options? jt9 = null,
        Dsp.Msk144Options? msk144 = null, int mskTrPeriod = 15, Dsp.Jt4Options? jt4 = null)
    {
        Options = options ?? new Ft8DecodeOptions();
        Mode = mode;
        if (mode == DigitalMode.Ft4)
        {
            Period = 90000;
            Stages = [21];
            _stageAt = [21 * SymbolSamples];
            _ft4 = new Dsp.Ft4Decoder();
            _ownsDecoder = true;
        }
        else if (mode == DigitalMode.Q65)
        {
            _q65Options = q65 ?? new Dsp.Q65DecodeOptions { TrPeriod = 60 };
            int trp = (int)Ft8Period.PeriodSeconds(mode, _q65Options.TrPeriod);
            _q65Options = _q65Options with { TrPeriod = trp };
            Period = trp * SampleRate;
            Stages = [85];
            _stageAt = [(int)Math.Round(Q65DecodeAtSeconds(trp) * SampleRate)];
            _q65 = new Dsp.Q65Decoder();
            _ownsDecoder = true;
        }
        else if (mode is DigitalMode.Fst4 or DigitalMode.Fst4W)
        {
            _fst4Options = fst4 ?? new Dsp.Fst4DecodeOptions();
            int trp = (int)Ft8Period.PeriodSeconds(mode, fst4?.TrPeriod ?? 0);
            _fst4Options = _fst4Options with { TrPeriod = trp, Wspr = mode == DigitalMode.Fst4W };
            Period = trp * SampleRate;
            int blocks = Fst4DecodeAtBlocks(trp, _fst4Options.EmeDelay > 0 && trp <= 300);
            Stages = [blocks];
            _stageAt = [Math.Min(blocks * SymbolSamples, Period)];
            _fst4 = new Dsp.Fst4Decoder(null);
            _ownsDecoder = true;
        }
        else if (mode == DigitalMode.Wspr)
        {
            Period = 120 * SampleRate;
            Stages = [WsprDecodeAtBlocks];
            _stageAt = [WsprDecodeAtBlocks * SymbolSamples];
            _wspr = new Dsp.WsprDecoder();
            _ownsDecoder = true;
        }
        else if (mode == DigitalMode.Jt65)
        {
            _jt65Options = jt65 ?? new Dsp.Jt65Options();
            Period = 60 * SampleRate;
            Stages = [Jt65DecodeAtBlocks];
            _stageAt = [Jt65DecodeAtBlocks * SymbolSamples];
            _jt65 = new Dsp.Jt65Decoder();
            _ownsDecoder = true;
        }
        else if (mode == DigitalMode.Jt9)
        {
            _jt9Options = jt9 ?? new Dsp.Jt9Options();
            Period = 60 * SampleRate;
            int blocks = Math.Clamp(_jt9Options.NHSym, 1, 184);
            Stages = [blocks];
            _stageAt = [blocks * SymbolSamples];
            _jt9 = new Dsp.Jt9Decoder();
            _ownsDecoder = true;
        }
        else if (mode == DigitalMode.Jt4)
        {
            // MainWindow: m_hsymStop = 176 (50,688 s); decoder.f90 usa 52 s di campioni (zeri oltre)
            _jt4Options = jt4 ?? new Dsp.Jt4Options();
            Period = 60 * SampleRate;
            Stages = [Jt4DecodeAtBlocks];
            _stageAt = [Jt4DecodeAtBlocks * SymbolSamples];
            _jt4 = new Dsp.Jt4Decoder();
            _ownsDecoder = true;
        }
        else if (mode == DigitalMode.Msk144)
        {
            // come la GUI: hspec ogni 7*512 campioni, mskrtd sugli ultimi 7168 da k = 7168 fino a 30 s
            _mskOptions = msk144 ?? new Dsp.Msk144Options();
            _mskTr = (int)Ft8Period.PeriodSeconds(mode, mskTrPeriod);
            Period = _mskTr * SampleRate;
            int last = Math.Min(Period, 30 * SampleRate) / Dsp.Msk144Decoder.BlockSamples;
            Stages = Enumerable.Range(2, last - 1).ToArray();
            _stageAt = Stages.Select(s => s * Dsp.Msk144Decoder.BlockSamples).ToArray();
            _msk = new Dsp.Msk144Decoder();
            _ownsDecoder = true;
        }
        else
        {
            Period = ManagedFt8Decoder.SamplesPerPeriod;
            Stages = [41, 47, 50];
            _stageAt = [41 * SymbolSamples, 47 * SymbolSamples, 50 * SymbolSamples];
            _ownsDecoder = decoder == null;
            _decoder = decoder ?? new ManagedFt8Decoder();
        }
        _buf = new short[Period];
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = $"{mode} decoder", Priority = ThreadPriority.AboveNormal };
        _worker.Start();
    }

    /// <summary>Parametri usati dai passaggi accodati da qui in poi (MyCall, HisCall, frequenza RX...).</summary>
    public Ft8DecodeOptions Options { get; set; }

    /// <summary>Modo decodificato.</summary>
    public DigitalMode Mode { get; }

    /// <summary>Q65: parametri propri del modo (il periodo T/R non si puo' cambiare dopo la creazione).</summary>
    public Dsp.Q65DecodeOptions Q65Options
    {
        get => _q65Options;
        set
        {
            if (Mode == DigitalMode.Q65 && value.TrPeriod != _q65Options.TrPeriod)
                throw new ArgumentException("il periodo T/R Q65 e' fissato alla creazione del decoder");
            _q65Options = value;
        }
    }

    /// <summary>FST4/FST4W: parametri propri del modo (il periodo T/R non si puo' cambiare dopo la creazione).</summary>
    public Dsp.Fst4DecodeOptions Fst4Options
    {
        get => _fst4Options;
        set
        {
            if (_fst4 != null && (value.TrPeriod != _fst4Options.TrPeriod || value.Wspr != _fst4Options.Wspr))
                throw new ArgumentException("periodo T/R e FST4/FST4W sono fissati alla creazione del decoder");
            _fst4Options = value;
        }
    }

    /// <summary>FST4W: nominativi gia' decodificati (per le decodifiche a 50 bit, come fst4w_calls.txt).</summary>
    public IReadOnlyList<string> Fst4WCalls => _fst4?.WsprCalls ?? [];

    /// <summary>WSPR: frequenza di dial in MHz (per le frequenze RF dei risultati, come -f di wsprd).</summary>
    public double WsprDialMHz { get; set; }

    /// <summary>WSPR: opzioni di wsprd; se null quelle di WSJT-X per la profondita' di <see cref="Options"/>
    /// (<see cref="Dsp.WsprOptions.ForDepth"/>) con <see cref="WsprDialMHz"/>.</summary>
    public Dsp.WsprOptions? WsprOptions { get; set; }

    /// <summary>WSPR: tabella dei nominativi per i messaggi con hash (come hashtable.txt di wsprd).</summary>
    public Codec.WsprHashTable? WsprHashTable => _wspr?.HashTable;

    /// <summary>Q65: azzera la media dei periodi alla prossima decodifica (il "Clear Avg" di WSJT-X).</summary>
    public void ClearQ65Average() => _q65Clear = true;

    /// <summary>Q65, FST4, FST4W: periodo T/R in secondi (0 negli altri modi).</summary>
    public int TrPeriod => Mode == DigitalMode.Q65 ? _q65Options.TrPeriod : _fst4 != null ? _fst4Options.TrPeriod : _wspr != null ? 120 :
        _jt65 != null || _jt9 != null || _jt4 != null ? 60 : _msk != null ? _mskTr : 0;

    /// <summary>JT65: parametri propri del modo (sottomodo, Ntol, tentativi...); frequenza RX, banda,
    /// profondita' e nominativi vengono da <see cref="Options"/>.</summary>
    public Dsp.Jt65Options Jt65Options { get => _jt65Options; set => _jt65Options = value ?? throw new ArgumentNullException(nameof(value)); }

    /// <summary>JT9: parametri propri del modo (Ntol, "Low sidelobes"...; il mezzo simbolo di decodifica
    /// e' fissato alla creazione); frequenza RX, banda, profondita' vengono da <see cref="Options"/>.</summary>
    public Dsp.Jt9Options Jt9Options
    {
        get => _jt9Options;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_jt9 != null && value.NHSym != _jt9Options.NHSym) throw new ArgumentException("NHSym e' fissato alla creazione del decoder");
            _jt9Options = value;
        }
    }

    /// <summary>JT4: parametri propri del modo (sottomodo, Ftol, media e ricerca profonda nei bit 16/32 di Depth, CALL3.TXT);
    /// frequenza RX e nominativi vengono da <see cref="Options"/> (profondita' 1..3 nei bit 0-2).</summary>
    public Dsp.Jt4Options Jt4Options { get => _jt4Options; set => _jt4Options = value ?? throw new ArgumentNullException(nameof(value)); }

    /// <summary>JT4: azzera la media dei periodi alla prossima decodifica (il "Clear Avg" di WSJT-X).</summary>
    public void ClearJt4Average() => _jt4Clear = true;

    /// <summary>MSK144: parametri propri del modo (Ntol, messaggi brevi, SWL); frequenza RX, profondita' e
    /// nominativi vengono da <see cref="Options"/>.</summary>
    public Dsp.Msk144Options Msk144Options { get => _mskOptions; set => _mskOptions = value ?? throw new ArgumentNullException(nameof(value)); }

    /// <summary>Ultimo passaggio di ogni periodo (50 in FT8, 21 in FT4; in MSK144 k/3584 dell'ultima chiamata).</summary>
    public int FinalStage => Stages[^1];

    /// <summary>Thread usati dentro un passaggio FT8 (vedi <see cref="ManagedFt8Decoder.MaxDegreeOfParallelism"/>).</summary>
    public int MaxDegreeOfParallelism
    {
        get => _decoder?.MaxDegreeOfParallelism ?? 1;
        set { if (_decoder != null) _decoder.MaxDegreeOfParallelism = value; }
    }

    /// <summary>Scostamento medio dell'orologio oltre il quale il flusso si riallinea (s).</summary>
    public double ClockToleranceSeconds { get; set; } = 0.05;

    /// <summary>Salto dell'orologio oltre il quale il flusso si riallinea subito (s).</summary>
    public double ResyncSeconds { get; set; } = 0.2;

    /// <summary>Una decodifica (thread del decoder).</summary>
    public event Action<Ft8RealtimeDecode>? Decoded;

    /// <summary>Fine di un passaggio (thread del decoder).</summary>
    public event Action<Ft8StageInfo>? StageCompleted;

    /// <summary>Inizio di un nuovo periodo nel flusso (thread di chi chiama Write).</summary>
    public event Action<DateTime>? PeriodStarted;

    /// <summary>Eccezione nel decoder o in un gestore di eventi (thread del decoder).</summary>
    public event Action<Exception>? Error;

    /// <summary>Passaggi in coda o in corso.</summary>
    public int PendingStages => Volatile.Read(ref _pending);

    /// <summary>Ora UTC del prossimo campione atteso (null prima del primo Write).</summary>
    public DateTime? StreamTimeUtc
    {
        get { lock (_writeLock) return _pos == long.MinValue ? null : FromSamples(_pos); }
    }

    /// <summary>Accoda campioni senza ora: continuano il flusso (il primo blocco si data con l'ora attuale).</summary>
    public void Write(ReadOnlySpan<short> samples)
    {
        lock (_writeLock)
        {
            if (_pos == long.MinValue) Seek(ToSamples(DateTime.UtcNow) - samples.Length);
            Append(samples);
        }
    }

    /// <summary>Accoda campioni a 12000 Hz; <paramref name="firstSampleUtc"/> e' l'ora UTC del primo.</summary>
    public void Write(ReadOnlySpan<short> samples, DateTime firstSampleUtc)
    {
        long ts = ToSamples(firstSampleUtc);
        lock (_writeLock)
        {
            if (_pos == long.MinValue) Seek(ts);
            else
            {
                double diff = ts - _pos;
                if (Math.Abs(diff) > ResyncSeconds * SampleRate)
                {
                    Seek(ts);
                    _drift = 0;
                }
                else
                {
                    _drift += 0.02 * (diff - _drift);
                    if (Math.Abs(_drift) > ClockToleranceSeconds * SampleRate)
                    {
                        long d = (long)Math.Round(_drift);
                        Seek(_pos + d);
                        _drift -= d;
                    }
                }
            }
            Append(samples);
        }
    }

    /// <summary>
    /// Accoda subito i passaggi non ancora eseguiti del periodo corrente con i campioni arrivati
    /// (zeri per il resto): utile alla fine di un flusso finito.
    /// </summary>
    public void Flush()
    {
        lock (_writeLock)
        {
            if (_period == long.MinValue) return;
            while (_nextStage < Stages.Length) Enqueue(Stages[_nextStage++], (int)(_pos - _period * Period));
        }
    }

    /// <summary>Attende che tutti i passaggi accodati siano finiti.</summary>
    public bool WaitIdle(TimeSpan? timeout = null)
    {
        var sw = Stopwatch.StartNew();
        lock (_idle)
        {
            while (Volatile.Read(ref _pending) > 0)
            {
                var left = timeout is { } t ? t - sw.Elapsed : Timeout.InfiniteTimeSpan;
                if (timeout != null && left <= TimeSpan.Zero) return false;
                Monitor.Wait(_idle, timeout == null ? Timeout.InfiniteTimeSpan : left);
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ flusso

    private void Seek(long target)
    {
        if (_pos == long.MinValue || _period == long.MinValue)
        {
            _pos = target;
            return;
        }
        long gap = target - _pos;
        if (gap > 0 && gap < Period)
        {
            // buco breve: zeri, cosi' i passaggi dovuti partono comunque
            Span<short> zeros = stackalloc short[1024];
            zeros.Clear();
            while (gap > 0)
            {
                int n = (int)Math.Min(gap, zeros.Length);
                Append(zeros[..n]);
                gap -= n;
            }
        }
        else if (gap < 0)
        {
            // indietro: si riscrive, ma senza tornare al periodo precedente
            _pos = Math.Max(target, _period * Period);
        }
        else _pos = target;   // salto lungo: il nuovo periodo parte da zero
    }

    private void Append(ReadOnlySpan<short> samples)
    {
        while (samples.Length > 0)
        {
            long p = FloorDiv(_pos, Period);
            int k = (int)(_pos - p * Period);
            if (p != _period) StartPeriod(p, k);
            int n = Math.Min(samples.Length, Period - k);
            samples[..n].CopyTo(_buf.AsSpan(k));
            _pos += n;
            samples = samples[n..];
            int end = k + n;
            while (_nextStage < Stages.Length && end >= _stageAt[_nextStage])
            {
                Enqueue(Stages[_nextStage], _stageAt[_nextStage]);
                _nextStage++;
            }
        }
    }

    private void StartPeriod(long p, int k0)
    {
        Array.Clear(_buf);
        _period = p;
        // a periodo iniziato si saltano i passaggi gia' scaduti (mancano i loro campioni)
        _nextStage = 0;
        while (_nextStage < Stages.Length && k0 >= _stageAt[_nextStage]) _nextStage++;
        PeriodStarted?.Invoke(FromSamples(p * Period));
    }

    private void Enqueue(int stage, int nvalid)
    {
        // MSK144: un passaggio ogni 0,3 s, basta copiare i campioni fino al blocco
        var copy = new short[_msk != null ? stage * Dsp.Msk144Decoder.BlockSamples : Period];
        _buf.AsSpan(0, Math.Clamp(Math.Min(nvalid, copy.Length), 0, Period)).CopyTo(copy);
        var start = FromSamples(_period * Period);
        // nutc come in WSJT-X: hhmmss, ma hhmm per i periodi Q65 da 60 s in su
        int utc = TrPeriod >= 60
            ? start.Hour * 100 + start.Minute
            : start.Hour * 10000 + start.Minute * 100 + start.Second;
        Interlocked.Increment(ref _pending);
        var wo = _wspr == null ? null : WsprOptions ?? Dsp.WsprOptions.ForDepth(Options.Depth, WsprDialMHz);
        _queue.Add(new Job(copy, start, utc, stage, Options, _q65Options, _fst4Options, wo, _jt65Options, _jt9Options, _mskOptions, _jt4Options,
            Stopwatch.GetTimestamp()));
    }

    // ------------------------------------------------------------------ decoder

    private void WorkerLoop()
    {
        foreach (var job in _queue.GetConsumingEnumerable())
        {
            long t0 = Stopwatch.GetTimestamp();
            int count = 0;
            try
            {
                void Emit(Ft8Decode d)
                {
                    count++;
                    try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d)); }
                    catch (Exception ex) { RaiseError(ex); }
                }
                if (_ft4 != null)
                {
                    foreach (var d in _ft4.Decode(job.Samples.AsSpan(0, Dsp.Ft4Decoder.NMAX), Ft4Options(job.Options))) Emit(d);
                }
                else if (_q65 != null)
                {
                    bool clear = _q65Clear;
                    _q65Clear = false;
                    foreach (var q in _q65.Decode(job.Samples, MergeQ65Options(job.Options, job.Q65), job.Utc, newData: true, clearAverage: clear))
                    {
                        count++;
                        var d = new Ft8Decode(q.Snr, q.Dt, q.FrequencyHz, q.SyncSnr, q.DecodeType, q.NUsed, q.Message);
                        try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d) { Q65 = q }); }
                        catch (Exception ex) { RaiseError(ex); }
                    }
                }
                else if (_fst4 != null)
                {
                    foreach (var f in _fst4.Decode(job.Samples, MergeFst4Options(job.Options, job.Fst4), job.Utc))
                    {
                        count++;
                        var d = new Ft8Decode(f.Snr, f.Dt, f.FrequencyHz, 0f, f.ApType, f.Quality, f.Message);
                        try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d) { Fst4 = f }); }
                        catch (Exception ex) { RaiseError(ex); }
                    }
                }
                else if (_wspr != null)
                {
                    // wsprd: 114 s dall'inizio del periodo; data e ora (aammgg, hhmm) come il nome del file di WSJT-X
                    foreach (var w in _wspr.Decode(job.Samples, job.Wspr!, job.Start.ToString("yyMMdd"), job.Start.ToString("HHmm")))
                    {
                        count++;
                        var d = new Ft8Decode((int)MathF.Round(w.Snr), w.Dt, w.AudioHz, w.Sync, w.DecodeType, 0f, w.Message);
                        try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d) { Wspr = w }); }
                        catch (Exception ex) { RaiseError(ex); }
                    }
                }
                else if (_jt65 != null)
                {
                    foreach (var j in _jt65.Decode(job.Samples, MergeJt65Options(job.Options, job.Jt65), job.Utc))
                    {
                        count++;
                        var d = new Ft8Decode(j.Snr, j.Dt, j.Freq, j.Sync, 0, j.Qual, j.Message.TrimEnd());
                        try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d) { Jt65 = j }); }
                        catch (Exception ex) { RaiseError(ex); }
                    }
                }
                else if (_jt9 != null)
                {
                    foreach (var j in _jt9.Decode(job.Samples, MergeJt9Options(job.Options, job.Jt9)))
                    {
                        count++;
                        var d = new Ft8Decode(j.Snr, j.Dt, j.Freq, j.Sync, 0, 0f, j.Message.TrimEnd());
                        try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d) { Jt9 = j }); }
                        catch (Exception ex) { RaiseError(ex); }
                    }
                }
                else if (_jt4 != null)
                {
                    bool clear = _jt4Clear;
                    _jt4Clear = false;
                    var jo = MergeJt4Options(job.Options, job.Jt4);
                    if (clear) jo = jo with { ClearAverage = true };
                    foreach (var j in _jt4.Decode(job.Samples, job.Utc, jo))
                    {
                        if (!j.HaveSync) continue;                       // riga senza sincronismo: niente da mostrare
                        count++;
                        var d = new Ft8Decode(j.Snr, j.Dt, j.Freq, j.IsDeep ? j.Qual : 0f, j.IsDeep ? 1 : 0, j.Ave, j.Message.TrimEnd());
                        try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d) { Jt4 = j }); }
                        catch (Exception ex) { RaiseError(ex); }
                    }
                }
                else if (_msk != null)
                {
                    if (_msk.DecodeAt(job.Samples, job.Utc, MergeMsk144Options(job.Options, job.Msk)) is { } m)
                    {
                        count++;
                        var d = new Ft8Decode(m.Snr, m.T, m.Freq, 0f, m.Short ? 1 : 0, 0f, m.Message.TrimEnd());
                        try { Decoded?.Invoke(new Ft8RealtimeDecode(job.Start, job.Stage, d) { Msk144 = m }); }
                        catch (Exception ex) { RaiseError(ex); }
                    }
                }
                else _decoder!.DecodeStage(job.Samples, job.Utc, job.Stage, job.Options, Emit);
            }
            catch (Exception ex) { RaiseError(ex); }
            long t1 = Stopwatch.GetTimestamp();
            try
            {
                StageCompleted?.Invoke(new Ft8StageInfo(job.Start, job.Stage, count,
                    Stopwatch.GetElapsedTime(job.Enqueued, t0), Stopwatch.GetElapsedTime(t0, t1)));
            }
            catch (Exception ex) { RaiseError(ex); }
            lock (_idle)
            {
                Interlocked.Decrement(ref _pending);
                Monitor.PulseAll(_idle);
            }
        }
    }

    /// <summary>Parametri di ft4_decode da quelli comuni (in FT4 la decodifica a priori e' sempre attiva, come in WSJT-X).</summary>
    public static Dsp.Ft4DecodeOptions Ft4Options(Ft8DecodeOptions o) => new()
    {
        NfQso = o.RxFrequencyHz,
        Nfa = o.MinFrequencyHz,
        Nfb = o.MaxFrequencyHz,
        Depth = o.Depth,
        QsoProgress = Math.Clamp(o.QsoProgress, 0, 5),
        MyCall = o.MyCall,
        HisCall = o.HisCall,
    };

    /// <summary>Parametri di q65_decode: quelli propri del modo con frequenza RX, banda, profondita' (bit 0-1),
    /// nominativi e stato del QSO dai parametri comuni.</summary>
    public static Dsp.Q65DecodeOptions MergeQ65Options(Ft8DecodeOptions o, Dsp.Q65DecodeOptions q65) => q65 with
    {
        NfQso = o.RxFrequencyHz,
        Nfa = o.MinFrequencyHz,
        Nfb = o.MaxFrequencyHz,
        Depth = (q65.Depth & ~3) | Math.Clamp(o.Depth, 1, 3),
        QsoProgress = Math.Clamp(o.QsoProgress, 0, 5),
        MyCall = o.MyCall,
        HisCall = o.HisCall,
        HisGrid = o.HisGrid,
    };

    /// <summary>Parametri di fst4_decode: quelli propri del modo con frequenza RX, banda (F Low/F High),
    /// profondita' 1..3, nominativi e stato del QSO dai parametri comuni.</summary>
    public static Dsp.Fst4DecodeOptions MergeFst4Options(Ft8DecodeOptions o, Dsp.Fst4DecodeOptions fst4) => fst4 with
    {
        NfQso = o.RxFrequencyHz,
        Nfa = o.MinFrequencyHz,
        Nfb = o.MaxFrequencyHz,
        Depth = Math.Clamp(o.Depth, 1, 3),
        QsoProgress = Math.Clamp(o.QsoProgress, 0, 5),
        MyCall = o.MyCall,
        HisCall = o.HisCall,
    };

    /// <summary>Parametri di jt65_decode: quelli propri del modo con frequenza RX, banda (F Low/F High),
    /// profondita' 1..3, nominativi e stato del QSO dai parametri comuni.</summary>
    public static Dsp.Jt65Options MergeJt65Options(Ft8DecodeOptions o, Dsp.Jt65Options jt65) => jt65 with
    {
        NfQso = o.RxFrequencyHz,
        Nfa = o.MinFrequencyHz,
        Nfb = o.MaxFrequencyHz,
        Depth = Math.Clamp(o.Depth, 1, 3),
        QsoProgress = Math.Clamp(o.QsoProgress, 0, 5),
        MyCall = o.MyCall,
        HisCall = o.HisCall,
    };

    /// <summary>Parametri di jt9_decode: quelli propri del modo con frequenza RX, banda e profondita' 1..3 dai parametri comuni.</summary>
    public static Dsp.Jt9Options MergeJt9Options(Ft8DecodeOptions o, Dsp.Jt9Options jt9) => jt9 with
    {
        NfQso = o.RxFrequencyHz,
        Nfa = o.MinFrequencyHz,
        Nfb = o.MaxFrequencyHz,
        Depth = Math.Clamp(o.Depth, 1, 3),
    };

    /// <summary>Parametri del decoder JT4: quelli propri del modo con frequenza RX, profondita' (bit 0-2) e nominativi dai parametri comuni.</summary>
    public static Dsp.Jt4Options MergeJt4Options(Ft8DecodeOptions o, Dsp.Jt4Options j) => j with
    {
        NfQso = o.RxFrequencyHz,
        Depth = (j.Depth & ~7) | Math.Clamp(o.Depth, 1, 3),
        MyCall = o.MyCall ?? "",
        HisCall = o.HisCall ?? "",
        HisGrid = o.HisGrid ?? "",
    };

    /// <summary>Parametri di mskrtd: quelli propri del modo con frequenza RX, profondita' (1..3) e nominativi dai parametri comuni.</summary>
    public static Dsp.Msk144Options MergeMsk144Options(Ft8DecodeOptions o, Dsp.Msk144Options m) => m with
    {
        RxFrequencyHz = o.RxFrequencyHz,
        Depth = Math.Clamp(o.Depth, 1, 3),
        MyCall = o.MyCall ?? "",
        HisCall = o.HisCall ?? "",
    };

    private void RaiseError(Exception ex)
    {
        try { Error?.Invoke(ex); } catch { /* nessun posto dove segnalarlo */ }
    }

    // ------------------------------------------------------------------ tempo

    // Campioni dall'epoca Unix; 1 campione = 10^7/12000 tick, si calcola in modo esatto.
    private static long ToSamples(DateTime utc)
    {
        if (utc.Kind == DateTimeKind.Local) utc = utc.ToUniversalTime();
        long ticks = utc.Ticks - EpochTicks;
        return (long)Math.Round((decimal)ticks * SampleRate / TimeSpan.TicksPerSecond);
    }

    private static DateTime FromSamples(long s) =>
        new(EpochTicks + (long)Math.Round((decimal)s * TimeSpan.TicksPerSecond / SampleRate), DateTimeKind.Utc);

    private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
        _worker.Join();
        _queue.Dispose();
        if (_ownsDecoder) _decoder?.Dispose();
        _ft4?.Dispose();
        _q65?.Dispose();
        _fst4?.Dispose();
        _wspr?.Dispose();
        _jt65?.Dispose();
        _jt9?.Dispose();
        _msk?.Dispose();
        _jt4?.Dispose();
    }
}
