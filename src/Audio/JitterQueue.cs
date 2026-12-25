namespace DualRigControl.Audio;

/// <summary>
/// La coda dell'audio che arriva da una stazione remota (rete con ritardi irregolari): tiene una <b>scorta</b> prima di
/// riprodurre, e se la rete si ferma riproduce silenzio e ricostruisce la scorta prima di ripartire. Dopo una raffica non
/// svuota tutto: sopra il limite scarta solo l'audio più vecchio in eccesso (con una breve dissolvenza, senza schiocchi) e,
/// sotto il limite, recupera il ritardo gradualmente accelerando o rallentando di poco la riproduzione.
/// <para>
/// È logica pura, senza scheda audio né orologio: il tempo scorre con i campioni letti e scritti, così si prova con un
/// orologio simulato. <see cref="Write"/> si chiama dal thread di rete, <see cref="Read"/> dal thread audio; un lock le protegge.
/// </para>
/// </summary>
public sealed class JitterQueue
{
    /// <summary>Scorta di partenza in millisecondi, e i limiti che l'utente può scegliere.</summary>
    public const int DefaultReserveMs = 300, MinReserveMs = 100, MaxReserveMs = 1000;

    /// <summary>Il limite della coda è la scorta più questo margine: 300 + 700 = 1000 ms.</summary>
    public const int ExcessMs = 700;

    /// <summary>Dissolvenza (ms) a ogni taglio dell'eccesso.</summary>
    public const int FadeMs = 8;

    /// <summary>Scostamento dalla scorta (ms) sotto il quale la velocità non cambia.</summary>
    public const int DeadZoneMs = 40;

    /// <summary>Scostamento (ms) oltre la zona morta al quale la velocità raggiunge il massimo.</summary>
    public const int FullSpeedMs = 150;

    /// <summary>Variazione massima della velocità di riproduzione (1,5%, circa 25 centesimi di tono).</summary>
    public const double MaxRateChange = 0.015;

    private readonly int _rate;
    private readonly Func<int> _reserveMs;
    private readonly object _gate = new();
    private short[] _ring = new short[4096];
    private int _head, _count;
    private double _position;            // posizione frazionaria di lettura rispetto alla testa
    private bool _playing;
    private long _underruns, _discardedSamples;

    /// <param name="sampleRate">Campioni al secondo (16 bit, mono).</param>
    /// <param name="reserveMs">La scorta in millisecondi (riletta a ogni uso, così si può cambiare mentre si ascolta).</param>
    public JitterQueue(int sampleRate, Func<int>? reserveMs = null)
    {
        _rate = sampleRate;
        _reserveMs = reserveMs ?? (() => DefaultReserveMs);
    }

    private int ReserveMs => Math.Clamp(_reserveMs(), MinReserveMs, MaxReserveMs);
    private int Samples(int ms) => (int)((long)ms * _rate / 1000);
    private double Ms(int samples) => samples * 1000.0 / _rate;

    /// <summary>Quanti vuoti (silenzio per coda esaurita) ci sono stati.</summary>
    public long Underruns { get { lock (_gate) return _underruns; } }

    /// <summary>Quanto audio, in millisecondi, è stato scartato perché oltre il limite.</summary>
    public long DiscardedMs { get { lock (_gate) return (long)Math.Round(_discardedSamples * 1000.0 / _rate); } }

    /// <summary>L'audio in coda, in millisecondi (anche se ancora non si riproduce: sta formando la scorta).</summary>
    public double QueuedMs { get { lock (_gate) return Ms(_count); } }

    /// <summary>Vero mentre si riproduce; falso mentre si forma la scorta (esce silenzio).</summary>
    public bool Playing { get { lock (_gate) return _playing; } }

    /// <summary>Il limite della coda in millisecondi con la scorta in uso.</summary>
    public int LimitMs => ReserveMs + ExcessMs;

    /// <summary>La velocità di riproduzione ora (1 = normale), per le prove.</summary>
    public double Rate { get { lock (_gate) return RateFor(Ms(_count) - ReserveMs); } }

    // ---------- Scrittura (thread di rete) ----------

    /// <summary>Aggiunge audio (16 bit little endian, mono).</summary>
    public void Write(ReadOnlySpan<byte> pcm)
    {
        var n = pcm.Length / 2;
        if (n == 0) return;
        lock (_gate)
        {
            EnsureCapacity(_count + n);
            for (var i = 0; i < n; i++)
                _ring[(_head + _count + i) % _ring.Length] = (short)(pcm[2 * i] | pcm[2 * i + 1] << 8);
            _count += n;
            var reserve = Samples(ReserveMs);
            if (!_playing && _count >= reserve)
            {
                _playing = true;
                _position = 0;
            }
            // Oltre il limite si tiene solo la scorta: via l'audio più vecchio in eccesso, non tutto.
            if (_count > Samples(ReserveMs + ExcessMs)) DiscardExcess(reserve);
        }
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _ring.Length) return;
        var bigger = new short[Math.Max(needed, _ring.Length * 2)];
        for (var i = 0; i < _count; i++) bigger[i] = _ring[(_head + i) % _ring.Length];
        _ring = bigger;
        _head = 0;
    }

    private short At(int index) => _ring[(_head + index) % _ring.Length];
    private void Put(int index, short value) => _ring[(_head + index) % _ring.Length] = value;

    /// <summary>
    /// Toglie l'eccesso più vecchio lasciando <paramref name="keep"/> campioni. Le due estremità del taglio hanno una
    /// dissolvenza (fuori e dentro), così non c'è lo schiocco di un salto brusco.
    /// </summary>
    private void DiscardExcess(int keep)
    {
        var fade = Math.Max(1, Samples(FadeMs));
        var excess = _count - keep;
        if (excess <= 0 || _count < excess + 2 * fade) return;
        // L'audio che sta per uscire si spegne piano...
        for (var i = 0; i < fade; i++) Put(i, (short)Math.Round(At(i) * (1.0 - (i + 1.0) / fade)));
        // ...poi c'è il salto, e dopo l'audio riprende piano.
        for (var i = fade; i < _count - excess; i++) Put(i, At(i + excess));
        _count -= excess;
        for (var i = 0; i < fade; i++) Put(fade + i, (short)Math.Round(At(fade + i) * ((i + 1.0) / fade)));
        _discardedSamples += excess;
        _position = 0;
    }

    // ---------- Lettura (thread audio) ----------

    /// <summary>La velocità di riproduzione per uno scostamento dalla scorta (ms): 1 nella zona morta, poi fino a ±1,5%.</summary>
    private static double RateFor(double errorMs)
    {
        var beyond = Math.Abs(errorMs) - DeadZoneMs;
        if (beyond <= 0) return 1;
        return 1 + Math.Sign(errorMs) * Math.Min(MaxRateChange, MaxRateChange * beyond / FullSpeedMs);
    }

    /// <summary>
    /// Riempie <paramref name="buffer"/> con <paramref name="count"/> byte di audio; mai meno: dove manca l'audio c'è
    /// silenzio. Se la coda si esaurisce, conta un vuoto e rifà la scorta prima di ripartire.
    /// </summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        var samples = count / 2;
        lock (_gate)
        {
            var written = 0;
            if (_playing)
            {
                var ratio = RateFor(Ms(_count) - ReserveMs);
                while (written < samples)
                {
                    var index = (int)_position;
                    if (index + 1 >= _count) break;            // la coda finisce: serve un campione in più per interpolare
                    var fraction = _position - index;
                    var value = (int)Math.Round(At(index) * (1 - fraction) + At(index + 1) * fraction);
                    buffer[offset + 2 * written] = (byte)value;
                    buffer[offset + 2 * written + 1] = (byte)(value >> 8);
                    written++;
                    _position += ratio;
                }
                var used = Math.Min((int)_position, _count);
                _head = (_head + used) % _ring.Length;
                _count -= used;
                _position -= used;
                if (written < samples)
                {
                    // Coda esaurita: silenzio e scorta da ricostruire.
                    _underruns++;
                    _playing = false;
                    _head = 0;
                    _count = 0;
                    _position = 0;
                }
            }
            for (var i = written; i < samples; i++)
            {
                buffer[offset + 2 * i] = 0;
                buffer[offset + 2 * i + 1] = 0;
            }
            for (var i = 2 * samples; i < count; i++) buffer[offset + i] = 0;
        }
        return count;
    }

    /// <summary>Svuota tutto e riparte da capo (cambio di scheda, nuova riproduzione).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _head = _count = 0;
            _position = 0;
            _playing = false;
        }
    }
}

/// <summary>
/// Scrive i contatori dell'audio nel registro solo quando cambiano e non più di una volta ogni 10 secondi (orologio e
/// destinazione si possono sostituire nelle prove).
/// </summary>
public sealed class AudioStatsReporter
{
    public const int MinimumSeconds = 10;

    private readonly Func<long> _nowMs;
    private readonly Action<string> _sink;
    private long _lastAt = long.MinValue;
    private (long Underruns, long Discarded) _lastSeen;

    public AudioStatsReporter(Func<long> nowMs, Action<string> sink)
    {
        _nowMs = nowMs;
        _sink = sink;
    }

    /// <summary>Da chiamare spesso: scrive una riga se i contatori sono cambiati e sono passati 10 secondi dall'ultima.</summary>
    public bool Note(string name, JitterQueue queue)
    {
        var seen = (Underruns: queue.Underruns, Discarded: queue.DiscardedMs);
        if (seen == _lastSeen) return false;
        var now = _nowMs();
        if (_lastAt != long.MinValue && now - _lastAt < MinimumSeconds * 1000L) return false;
        _lastAt = now;
        _lastSeen = seen;
        _sink($"{name}: vuoti {seen.Underruns}, scartati {seen.Discarded} ms, in coda {queue.QueuedMs:0} ms (scorta {queue.LimitMs - JitterQueue.ExcessMs} ms)");
        return true;
    }
}
