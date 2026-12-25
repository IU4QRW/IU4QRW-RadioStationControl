using DualRigControl.Audio;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della coda con scorta dell'ascolto di una stazione remota: orologio simulato, nessuna scheda audio.</summary>
public static partial class SelfTest
{
    private const int QueueRate = 16000;

    private sealed record QueueRun(long Underruns, long DiscardedMs, double MaxQueued, double MinQueuedPlaying, double Final, bool Playing, double LimitMs);

    /// <summary>Pacchetti regolari da 20 ms.</summary>
    private static List<(double At, int Ms)> Regular(double durationMs, double offsetMs = 0)
    {
        var list = new List<(double, int)>();
        for (var t = 0.0; t < durationMs; t += 20) list.Add((t + offsetMs, 20));
        return list;
    }

    /// <summary>
    /// Fa girare la coda con un orologio simulato: il consumatore legge ogni <paramref name="readMs"/> (più o meno veloce di
    /// <paramref name="skew"/>, per orologi diversi) e prima di ogni lettura arrivano i pacchetti arrivati fin lì.
    /// </summary>
    private static QueueRun SimulateQueue(List<(double At, int Ms)> packets, double durationMs, double skew = 0, double readMs = 10, Func<int>? reserve = null)
    {
        var queue = new JitterQueue(QueueRate, reserve);
        var next = 0;
        double phase = 0, maxQueued = 0, minPlaying = double.MaxValue;
        var chunk = new byte[(int)(readMs * QueueRate / 1000) * 2];
        var step = readMs / (1 + skew);
        for (var t = 0.0; t < durationMs; t += step)
        {
            while (next < packets.Count && packets[next].At <= t)
            {
                var samples = packets[next].Ms * QueueRate / 1000;
                var pcm = new byte[samples * 2];
                for (var i = 0; i < samples; i++, phase += 2 * Math.PI * 440 / QueueRate)
                {
                    var value = (short)(8000 * Math.Sin(phase));
                    pcm[2 * i] = (byte)value;
                    pcm[2 * i + 1] = (byte)(value >> 8);
                }
                queue.Write(pcm);
                maxQueued = Math.Max(maxQueued, queue.QueuedMs);
                next++;
            }
            queue.Read(chunk, 0, chunk.Length);
            if (queue.Playing) minPlaying = Math.Min(minPlaying, queue.QueuedMs);
        }
        return new QueueRun(queue.Underruns, queue.DiscardedMs, maxQueued, minPlaying, queue.QueuedMs, queue.Playing, queue.LimitMs);
    }

    private static void TestAudioQueue()
    {
        Report.AppendLine("Coda con scorta dell'ascolto della stazione remota");

        // a) blocchi regolari da 20 ms: nessun vuoto e nessuno scarto.
        var regular = SimulateQueue(Regular(60_000), 60_000);
        Check(regular is { Underruns: 0, DiscardedMs: 0, Playing: true } && regular.MaxQueued <= regular.LimitMs && regular.MinQueuedPlaying > 200,
            $"coda: blocchi regolari da 20 ms, nessun vuoto e nessuno scarto (in coda {regular.Final:0} ms)");

        // b) ritardi casuali fino a 200 ms: nessun vuoto dopo la scorta iniziale.
        var random = new Random(7);
        var jitter = new List<(double At, int Ms)>();
        var previous = 0.0;
        for (var t = 0.0; t < 300_000; t += 20)
        {
            previous = Math.Max(previous + 0.01, t + random.NextDouble() * 200);
            jitter.Add((previous, 20));
        }
        var irregular = SimulateQueue(jitter, 300_000);
        Check(irregular is { Underruns: 0, DiscardedMs: 0, Playing: true } && irregular.MaxQueued <= irregular.LimitMs,
            $"coda: ritardi casuali fino a 200 ms, nessun vuoto dopo la scorta (minimo in coda {irregular.MinQueuedPlaying:0} ms)");

        // c) blocco di 600 ms seguito da raffica: al più un vuoto, coda mai oltre il limite, niente svuotamento totale.
        var stall = new List<(double At, int Ms)>();
        foreach (var (at, ms) in Regular(120_000)) stall.Add((at is >= 10_000 and < 10_600 ? 10_600 : at, ms));
        var short600 = SimulateQueue(stall, 120_000);
        Check(short600.Underruns <= 1 && short600.MaxQueued <= short600.LimitMs && short600.DiscardedMs == 0 && short600.Playing &&
              Math.Abs(short600.Final - 300) < 100,
            $"coda: fermo di 600 ms e raffica: vuoti {short600.Underruns}, massimo in coda {short600.MaxQueued:0} ms, scartati {short600.DiscardedMs} ms, poi torna a {short600.Final:0} ms");

        // d) blocco di 3 s seguito da raffica: riparte correttamente e scarta solo l'eccesso.
        var longStall = new List<(double At, int Ms)>();
        foreach (var (at, ms) in Regular(180_000)) longStall.Add((at is >= 10_000 and < 13_000 ? 13_000 : at, ms));
        var long3s = SimulateQueue(longStall, 180_000);
        Check(long3s.Underruns == 1 && long3s.MaxQueued <= long3s.LimitMs && long3s.DiscardedMs is > 1000 and < 2700 && long3s.Playing &&
              Math.Abs(long3s.Final - 300) < 100,
            $"coda: fermo di 3 s e raffica: un vuoto, massimo in coda {long3s.MaxQueued:0} ms, scartato solo l'eccesso ({long3s.DiscardedMs} ms), poi {long3s.Final:0} ms");

        // e) orologi diversi dello 0,1% per 10 minuti, nei due versi: il ritardo resta limitato e non ci sono vuoti.
        foreach (var skew in new[] { 0.001, -0.001 })
        {
            var drift = SimulateQueue(Regular(600_000), 600_000, skew);
            Check(drift.Underruns == 0 && drift.MaxQueued <= drift.LimitMs && Math.Abs(drift.Final - 300) < 120 && drift.Playing,
                $"coda: orologi diversi dello {skew * 100:+0.0;-0.0}% per 10 minuti: nessun vuoto, in coda {drift.Final:0} ms (massimo {drift.MaxQueued:0})");
        }

        // La scorta regolabile: con 600 ms il limite sale a 1300 ms e il ritardo si assesta lì.
        var wide = SimulateQueue(Regular(60_000), 60_000, 0, 10, () => 600);
        Check(wide is { Underruns: 0, DiscardedMs: 0 } && Math.Abs(wide.Final - 600) < 60 && wide.LimitMs == 1300,
            $"coda: con la scorta a 600 ms il ritardo si assesta a {wide.Final:0} ms e il limite è {wide.LimitMs} ms");

        // Velocità di recupero: nella zona morta 1, fino a ±1,5% lontano dalla scorta.
        var queue = new JitterQueue(QueueRate);
        void Fill(int ms) => queue.Write(new byte[ms * QueueRate / 1000 * 2]);
        Fill(300);
        var calm = queue.Rate;
        Fill(400);
        var fast = queue.Rate;
        Check(Math.Abs(calm - 1) < 1e-9 && Math.Abs(fast - 1.015) < 1e-9, "coda: velocità normale vicino alla scorta, +1,5% quando il ritardo è alto");

        // Dissolvenza: dopo lo scarto dell'eccesso l'audio non ha salti bruschi (una sinusoide a 440 Hz resta liscia).
        var smooth = new JitterQueue(QueueRate);
        var raw = new byte[QueueRate * 2 * 3];
        for (var i = 0; i < QueueRate * 3; i++)
        {
            var value = (short)(10000 * Math.Sin(2 * Math.PI * 440 * i / QueueRate));
            raw[2 * i] = (byte)value;
            raw[2 * i + 1] = (byte)(value >> 8);
        }
        smooth.Write(raw);
        var heard = new byte[QueueRate * 2 / 10];
        var maxJump = 0;
        var last = 0;
        while (smooth.QueuedMs > 50)
        {
            smooth.Read(heard, 0, heard.Length);
            for (var i = 0; i < heard.Length; i += 2)
            {
                var sample = (short)(heard[i] | heard[i + 1] << 8);
                maxJump = Math.Max(maxJump, Math.Abs(sample - last));
                last = sample;
            }
        }
        // Una sinusoide a 440 Hz e 10000 di picco cambia al massimo di circa 1730 da un campione all'altro.
        Check(smooth.DiscardedMs > 1500 && maxJump < 2200, $"coda: lo scarto dell'eccesso ha la dissolvenza (salto massimo {maxJump}, scartati {smooth.DiscardedMs} ms)");

        // Il registro: solo se i contatori cambiano e non più di una volta ogni 10 secondi.
        var lines = new List<string>();
        var clock = 0L;
        var reporter = new AudioStatsReporter(() => clock, lines.Add);
        var counted = new JitterQueue(QueueRate);
        var first = reporter.Note("radio", counted);                // nulla è cambiato
        counted.Write(new byte[QueueRate * 2 * 2]);                 // due secondi: scarto
        var logged = reporter.Note("radio", counted);
        clock += 5_000;
        counted.Write(new byte[QueueRate * 2 * 2]);
        var tooSoon = reporter.Note("radio", counted);              // cambiato, ma sono passati solo 5 s
        clock += 6_000;
        var later = reporter.Note("radio", counted);
        var same = reporter.Note("radio", counted);                 // niente di nuovo
        Check(!first && logged && !tooSoon && later && !same && lines.Count == 2 && lines[0].Contains("scartati", StringComparison.Ordinal),
            $"coda: il registro scrive solo se i contatori cambiano e non più di una volta ogni 10 s ({lines.Count} righe)");

        // f) la scorta c'è solo dove serve: 48 kHz, USB e stazione (voce verso la radio) restano com'erano; PlaybackBacklogMs con la scorta.
        using var icom = new RadioAudio();
        using var usbLike = new RadioAudio(48000);
        using var stationTx = new RadioAudio(16000);
        using var listening = new RadioAudio(16000, reserve: true);
        var backlogOff = icom.PlaybackBacklogMs == 0 && !icom.UsesReserve && !usbLike.UsesReserve && !stationTx.UsesReserve && listening.UsesReserve;
        listening.UseQueueForTests(new JitterQueue(QueueRate));
        var empty = listening.PlaybackBacklogMs;
        listening.Play(new byte[QueueRate / 10 * 2]);               // 100 ms: accumulati ma ancora non in riproduzione
        var held = listening.PlaybackBacklogMs;
        Check(backlogOff && empty == 0 && held >= 100 + 100 && held <= 100 + 140 && !listening.Queue!.Playing,
            $"coda: scorta spenta per 48 kHz, USB e voce verso la radio; con la scorta il backlog conta anche l'audio non ancora in riproduzione ({held} ms)");
    }
}
