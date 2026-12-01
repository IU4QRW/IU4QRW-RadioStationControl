using System.Collections.Concurrent;
using System.IO;
using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.Antenna;

/// <summary>
/// Il dialogo con la centralina: chiede lo stato ogni 400 ms; i comandi di movimento attendono la
/// conferma 100 ms e si ripetono fino a 4 volte.
/// </summary>
public sealed class UltrabeamClient : IDisposable
{
    public const int PollIntervalMs = 400;
    public const int ReplyTimeoutMs = 100;
    public const int Attempts = 4;

    private sealed record Request(byte Command, byte[] Data, TaskCompletionSource<bool> Done);

    private readonly ICivTransport _port;
    private readonly UltrabeamProtocol.Decoder _decoder = new();
    private readonly BlockingCollection<Request> _requests = new();
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _acknowledged = new(false);
    private readonly CancellationTokenSource _cancel = new();
    private Thread? _worker;
    private int _sequence;
    private int _expectedAck = -1;
    private int _statusSequence = -1;
    private volatile bool _closed;

    private readonly int _replyTimeoutMs;

    /// <param name="replyTimeoutMs">Più lungo quando la centralina è su una stazione remota.</param>
    public UltrabeamClient(ICivTransport port, int replyTimeoutMs = ReplyTimeoutMs)
    {
        _port = port;
        _replyTimeoutMs = replyTimeoutMs;
    }

    public event Action<AntennaStatus>? StatusReceived;
    public event Action<string>? Failed;

    public void Open()
    {
        _port.DataReceived += OnData;
        _port.Failed += OnPortFailed;
        _port.Open();
        _worker = new Thread(Run) { IsBackground = true, Name = L.T("Antenna") };
        _worker.Start();
    }

    private void OnPortFailed(string message)
    {
        if (!_closed) Failed?.Invoke(message);
    }

    /// <summary>Invia un comando di movimento. Vero se la centralina lo ha confermato.</summary>
    public Task<bool> SendAsync(byte command, byte[] data)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_closed) done.SetResult(false);
        else
        {
            try { _requests.Add(new Request(command, data, done)); }
            catch (InvalidOperationException) { done.SetResult(false); }
        }
        return done.Task;
    }

    private byte NextSequence(bool action)
    {
        _sequence = (_sequence & 0x7F) + 1;
        return (byte)(action ? _sequence | UltrabeamProtocol.ActionBit : _sequence);
    }

    private void Run()
    {
        var nextPoll = Environment.TickCount64;
        try
        {
            while (!_cancel.IsCancellationRequested)
            {
                var wait = (int)Math.Clamp(nextPoll - Environment.TickCount64, 0, PollIntervalMs);
                if (_requests.TryTake(out var request, wait, _cancel.Token))
                {
                    Execute(request);
                    continue;
                }
                if (Environment.TickCount64 < nextPoll) continue;
                nextPoll = Environment.TickCount64 + PollIntervalMs;
                var sequence = NextSequence(false);
                lock (_gate) _statusSequence = sequence;
                Write(UltrabeamProtocol.Message(sequence, UltrabeamProtocol.CommandStatus));
            }
        }
        catch (OperationCanceledException) { }
        while (_requests.TryTake(out var left)) left.Done.TrySetResult(false);
    }

    private void Execute(Request request)
    {
        var sequence = NextSequence(true);
        var frame = UltrabeamProtocol.Message(sequence, request.Command, request.Data);
        lock (_gate)
        {
            _expectedAck = sequence;
            _acknowledged.Reset();
        }
        var confirmed = false;
        for (var attempt = 0; attempt < Attempts && !confirmed && !_cancel.IsCancellationRequested; attempt++)
        {
            if (!Write(frame)) break;
            confirmed = _acknowledged.Wait(_replyTimeoutMs);
        }
        lock (_gate) _expectedAck = -1;
        request.Done.TrySetResult(confirmed);
    }

    private bool Write(byte[] frame)
    {
        if (_closed) return false;
        try
        {
            _port.Write(frame);
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            OnPortFailed(L.T("Scrittura sulla porta dell'antenna non riuscita: ") + ex.Message);
            return false;
        }
    }

    private void OnData(byte[] data) => _decoder.Feed(data, OnPayload);

    private void OnPayload(byte[] payload)
    {
        AntennaStatus? status = null;
        lock (_gate)
        {
            if (payload[0] == _expectedAck) _acknowledged.Set();
            else if (payload[0] == _statusSequence) status = UltrabeamProtocol.ParseStatus(payload);
        }
        if (status != null && !_closed) StatusReceived?.Invoke(status);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _cancel.Cancel();
        _requests.CompleteAdding();
        _worker?.Join(1000);
        _port.DataReceived -= OnData;
        _port.Failed -= OnPortFailed;
        _port.Dispose();
    }
}
