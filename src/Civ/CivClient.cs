using DualRigControl.Localization;

namespace DualRigControl.Civ;

/// <summary>
/// Gestisce il dialogo con una radio: un comando alla volta, attesa della risposta,
/// priorità ai comandi dell'utente rispetto alle letture periodiche.
/// </summary>
public sealed class CivClient : IDisposable
{
    /// <summary>Attesa massima di una risposta ai comandi dell'utente: 2 s.</summary>
    public const int ReplyTimeoutMs = 2000;
    /// <summary>Attesa di una lettura periodica; più lunga quando la radio è dietro una stazione remota.</summary>
    public int PollTimeoutMs { get; set; } = 250;

    private sealed record Request(byte[] Body, string? Key, TaskCompletionSource<CivFrame?>? Completion, int TimeoutMs);

    private readonly ICivTransport _transport;
    private readonly CivFrameParser _parser = new();
    private readonly object _gate = new();
    private readonly LinkedList<Request> _userQueue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly ManualResetEventSlim _replied = new(false);
    private readonly ScopeAssembler _scope = new();
    private readonly CancellationTokenSource _cts = new();

    private Request? _pending;
    private CivFrame? _reply;
    private Task? _worker;
    private int _timeouts;
    private bool? _linkAlive;

    public CivClient(ICivTransport transport, byte radioAddress, byte controllerAddress = CivFrame.DefaultController)
    {
        _transport = transport;
        RadioAddress = radioAddress;
        ControllerAddress = controllerAddress;
        _transport.DataReceived += OnData;
        _transport.Failed += msg => Failed?.Invoke(msg);
    }

    private volatile byte _radioAddress;

    /// <summary>Modificabile per cercare l'indirizzo giusto subito dopo il collegamento in rete.</summary>
    public byte RadioAddress { get => _radioAddress; set => _radioAddress = value; }
    public byte ControllerAddress { get; }

    /// <summary>La radio ha risposto di recente.</summary>
    public bool IsAlive => _linkAlive == true;

    /// <summary>Fornisce la prossima lettura periodica (null = niente da leggere).</summary>
    public Func<byte[]?>? NextPoll { get; set; }

    /// <summary>Pausa fra due letture periodiche.</summary>
    public int PollIntervalMs { get; set; } = 30;

    public event Action<CivFrame>? FrameReceived;
    public event Action<ScopeLine>? ScopeReceived;
    public event Action<bool>? LinkChanged;
    public event Action<string>? Failed;
    public event Action<bool, byte[]>? Traffic;

    public void Start()
    {
        _transport.Open();
        _worker = Task.Factory.StartNew(Run, _cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Accoda un comando dell'utente. Con la stessa chiave, il più recente sostituisce quello in attesa.</summary>
    public void Post(byte[] body, string? coalesceKey = null)
    {
        lock (_gate)
        {
            // Si sostituisce solo l'ultimo comando in coda, così l'ordine dei comandi non cambia.
            var last = _userQueue.Last;
            if (coalesceKey != null && last != null && last.Value.Key == coalesceKey)
            {
                last.Value = last.Value with { Body = body };
                return;
            }
            _userQueue.AddLast(new Request(body, coalesceKey, null, ReplyTimeoutMs));
        }
        _signal.Release();
    }

    /// <summary>Invia un comando e restituisce la risposta (null se la radio non risponde).</summary>
    public Task<CivFrame?> RequestAsync(byte[] body, int timeoutMs = ReplyTimeoutMs)
    {
        var tcs = new TaskCompletionSource<CivFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_cts.IsCancellationRequested)
        {
            tcs.SetResult(null);
            return tcs.Task;
        }
        lock (_gate) _userQueue.AddLast(new Request(body, null, tcs, timeoutMs));
        _signal.Release();
        return tcs.Task;
    }

    /// <summary>Scrive subito byte grezzi (serve per l'accensione).</summary>
    public void WriteRaw(byte[] bytes) => SafeWrite(bytes);

    private void Run()
    {
        var token = _cts.Token;
        var lastPoll = Environment.TickCount64;
        try
        {
            while (!token.IsCancellationRequested)
            {
                Request? request = null;
                lock (_gate)
                {
                    if (_userQueue.First != null)
                    {
                        request = _userQueue.First.Value;
                        _userQueue.RemoveFirst();
                    }
                }

                if (request == null)
                {
                    var interval = _linkAlive == true ? PollIntervalMs : 400;
                    var wait = (int)Math.Max(0, lastPoll + interval - Environment.TickCount64);
                    if (wait > 0 && _signal.Wait(wait, token)) continue;
                    lastPoll = Environment.TickCount64;
                    var poll = NextPoll?.Invoke();
                    if (poll == null) { _signal.Wait(50, token); continue; }
                    request = new Request(poll, null, null, PollTimeoutMs);
                }

                Execute(request, token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_gate)
            {
                foreach (var r in _userQueue) r.Completion?.TrySetResult(null);
                _userQueue.Clear();
            }
        }
    }

    private void Execute(Request request, CancellationToken token)
    {
        lock (_gate)
        {
            _pending = request;
            _reply = null;
            _replied.Reset();
        }

        if (!SafeWrite(CivFrame.Build(RadioAddress, ControllerAddress, request.Body)))
        {
            request.Completion?.TrySetResult(null);
            return;
        }

        bool got;
        try { got = _replied.Wait(request.TimeoutMs, token); }
        catch (OperationCanceledException)
        {
            request.Completion?.TrySetResult(null);
            throw;
        }

        CivFrame? reply;
        lock (_gate)
        {
            reply = _reply;
            _pending = null;
        }

        if (!got && ++_timeouts == 4) SetLink(false);
        request.Completion?.TrySetResult(reply);
    }

    private bool SafeWrite(byte[] bytes)
    {
        try
        {
            _transport.Write(bytes);
            Traffic?.Invoke(true, bytes);
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            Failed?.Invoke(L.T("Scrittura sulla porta non riuscita: ") + ex.Message);
            return false;
        }
    }

    private void OnData(byte[] data) => _parser.Feed(data, OnFrame);

    private void OnFrame(CivFrame frame)
    {
        // Ignora l'eco dei nostri comandi e i messaggi di altre radio sullo stesso bus.
        if (frame.From != RadioAddress) return;
        if (frame.To != ControllerAddress && frame.To != 0x00) return;

        _timeouts = 0;
        SetLink(true);

        if (frame.Body.Length >= 2 && frame.Body[0] == 0x27 && frame.Body[1] == 0x00)
        {
            var line = _scope.Feed(frame.Body);
            if (line != null) ScopeReceived?.Invoke(line);
            return;
        }

        Traffic?.Invoke(false, frame.ToBytes());
        FrameReceived?.Invoke(frame);

        lock (_gate)
        {
            if (_pending == null || frame.To == 0x00) return;
            if (frame.IsOk || frame.IsNg || frame.StartsWith(_pending.Body))
            {
                _reply = frame;
                _replied.Set();
            }
        }
    }

    private void SetLink(bool alive)
    {
        if (_linkAlive == alive) return;
        _linkAlive = alive;
        LinkChanged?.Invoke(alive);
    }

    /// <summary>Attende che i comandi in coda siano stati inviati (per la chiusura ordinata).</summary>
    public void Flush(int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            lock (_gate)
                if (_userQueue.Count == 0 && (_pending == null || _pending.Completion == null)) break;
            Thread.Sleep(10);
        }
        Thread.Sleep(40);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _worker?.Wait(1000); } catch (AggregateException) { }
        _transport.DataReceived -= OnData;
        _transport.Dispose();
    }
}
