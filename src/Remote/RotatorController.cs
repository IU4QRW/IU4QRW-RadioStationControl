using System.Collections.Concurrent;
using System.IO;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

public enum RotatorMotion { None, Clockwise, CounterClockwise, GoTo }

/// <summary>Il rotore: legge la direzione, esegue i comandi e lo ferma se qualcosa non va.</summary>
public sealed class RotatorController : IDisposable
{
    private const int PollMs = 400;
    private const int SilenceLimitMs = 3000;
    /// <summary>Se la direzione non cambia per questo tempo durante un movimento, si ferma.</summary>
    private const int ArrivedAfterMs = 2500;

    private readonly ITextLink _link;
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private Thread? _worker;
    private volatile bool _closed;
    private long _lastReply = -SilenceLimitMs;
    private int _azimuth;
    private int _lastAzimuth;
    private long _lastChange;
    private long _startedAt;
    private RotatorMotion _motion;
    private int? _target;

    public RotatorController(ITextLink link)
    {
        _link = link;
        if (link is IRotatorDevice device) device.Notice += message => Notice?.Invoke(message);
    }

    public event Action<string>? Notice;

    /// <summary>Falso se il rotore accetta solo «vai a» e STOP (controller in rete).</summary>
    public bool CanRotateManually => (_link as IRotatorDevice)?.CanRotateManually ?? true;
    /// <summary>Vero se il controller dice di girare, anche per un comando partito da altrove.</summary>
    public bool DeviceMoving => Online && (_link as IRotatorDevice)?.ReportsMoving == true;

    /// <summary>Tempo senza variazioni oltre il quale un movimento è considerato bloccato.</summary>
    public int StallMilliseconds { get; set; } = 8000;

    public bool Online => Environment.TickCount64 - Interlocked.Read(ref _lastReply) < SilenceLimitMs;
    public int Azimuth => Volatile.Read(ref _azimuth);
    public RotatorMotion Motion { get { lock (_gate) return _motion; } }
    public int? Target { get { lock (_gate) return _target; } }

    /// <summary>Null se la porta si è aperta; altrimenti il problema (si riprova da soli).</summary>
    public string? Start()
    {
        string? problem = null;
        try { _link.Open(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            problem = SerialLine.Explain(ex);
        }
        _worker = new Thread(Run) { IsBackground = true, Name = L.T("Rotore") };
        _worker.Start();
        return problem;
    }

    private void Begin(RotatorMotion motion, int? target, string command)
    {
        lock (_gate)
        {
            _motion = motion;
            _target = target;
            _startedAt = _lastChange = Environment.TickCount64;
            _lastAzimuth = Azimuth;
        }
        _commands.Enqueue(command);
        _wake.Set();
    }

    /// <summary>Falso se il rotore non risponde: non si comanda alla cieca.</summary>
    public bool GoTo(int degrees)
    {
        if (!Online) return false;
        var target = ((degrees % 360) + 360) % 360;
        Begin(RotatorMotion.GoTo, target, Gs232.GoTo(target));
        return true;
    }

    public bool Rotate(bool clockwise)
    {
        if (!Online || !CanRotateManually) return false;
        Begin(clockwise ? RotatorMotion.Clockwise : RotatorMotion.CounterClockwise, null,
            clockwise ? Gs232.Clockwise : Gs232.CounterClockwise);
        return true;
    }

    /// <summary>Si invia sempre, anche se l'app crede che il rotore sia fermo.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _motion = RotatorMotion.None;
            _target = null;
        }
        while (_commands.TryDequeue(out _)) { }
        _commands.Enqueue(Gs232.Stop);
        _wake.Set();
    }

    private static int Distance(int a, int b)
    {
        var d = Math.Abs(((a - b) % 360 + 360) % 360);
        return Math.Min(d, 360 - d);
    }

    private void Run()
    {
        var nextPoll = 0L;
        while (!_closed)
        {
            try
            {
                if (_commands.TryDequeue(out var command))
                {
                    _link.Write(command);
                    Thread.Sleep(30);
                    continue;
                }
                if (Environment.TickCount64 >= nextPoll)
                {
                    nextPoll = Environment.TickCount64 + PollMs;
                    _link.Discard();
                    _link.Write(Gs232.ReadPosition);
                    var until = Environment.TickCount64 + 300;
                    while (Environment.TickCount64 < until && !_closed)
                    {
                        var line = _link.Read('\n', 100);
                        if (line == null)
                        {
                            Thread.Sleep(5);
                            continue;
                        }
                        // Il controller scrive anche altre righe (conferme, messaggi): si ignorano.
                        if (Gs232.ParsePosition(line) is not { } degrees) continue;
                        Volatile.Write(ref _azimuth, degrees);
                        Interlocked.Exchange(ref _lastReply, Environment.TickCount64);
                        break;
                    }
                    Watch();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
            {
                // Anche con il collegamento in errore un movimento in corso va sorvegliato (e fermato).
                Watch();
                Thread.Sleep(500);
            }
            _wake.WaitOne(20);
        }
    }

    private void Watch()
    {
        string? notice = null;
        var stop = false;
        lock (_gate)
        {
            if (_motion == RotatorMotion.None) return;
            var now = Environment.TickCount64;
            if (Math.Abs(Azimuth - _lastAzimuth) >= 1)
            {
                _lastAzimuth = Azimuth;
                _lastChange = now;
            }
            var still = now - _lastChange;
            if (!Online)
            {
                notice = L.T("Il rotore non risponde più: invio STOP.");
                stop = true;
            }
            else if (_target is { } target && Distance(Azimuth, target) <= 5 && (still >= ArrivedAfterMs || Distance(Azimuth, target) <= 1))
            {
                // Arrivato.
                _motion = RotatorMotion.None;
                _target = null;
            }
            else if (now - _startedAt > StallMilliseconds && still > StallMilliseconds)
            {
                notice = L.T("Il rotore non si muove (fine corsa o blocco): invio STOP.");
                stop = true;
            }
        }
        if (stop) Stop();
        if (notice != null) Notice?.Invoke(notice);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _wake.Set();
        _worker?.Join(1000);
        try
        {
            // Chiudendo il programma il rotore si ferma.
            _link.Write(Gs232.Stop);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException) { }
        _link.Dispose();
    }
}
