using System.IO;
using System.Threading.Channels;
using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.Cat;

/// <summary>
/// Una porta CAT condivisa: un programma esterno (Log4OM, WSJT-X…) parla in CI-V come se la radio
/// fosse collegata alla sua porta COM. I comandi vengono passati alla radio uno alla volta.
/// La risposta torna dall'indirizzo che il programma ha usato.
/// </summary>
public sealed class CatBridge : ViewModels.ICatBridge
{
    private readonly ICivTransport _port;
    private readonly Func<byte, byte[], Task<byte[]?>> _handler;
    private readonly CivFrameParser _parser = new();
    private readonly Channel<CivFrame> _requests =
        Channel.CreateBounded<CivFrame>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object _writeGate = new();
    private volatile bool _closed;
    private int _failureReported;

    /// <param name="handler">Riceve l'indirizzo radio usato dal programma e il comando; restituisce il corpo della risposta (null = nessuna).</param>
    public CatBridge(ICivTransport port, Func<byte, byte[], Task<byte[]?>> handler)
    {
        _port = port;
        _handler = handler;
    }

    private volatile bool _echo = true;

    /// <summary>Rimanda al programma il suo stesso comando, come fa il bus CI-V.</summary>
    public bool Echo { get => _echo; set => _echo = value; }

    public event Action<CivFrame>? RequestReceived;
    public event Action? CommandReceived;
    public event Action<string>? Failed;

    public void Start()
    {
        _port.DataReceived += OnData;
        _port.Failed += Fail;
        _port.Open();
        _ = Task.Run(RunAsync);
    }

    private void OnData(byte[] data) => _parser.Feed(data, OnFrame);

    private void OnFrame(CivFrame frame)
    {
        // Solo i comandi diretti a una radio: gli indirizzi da E0 in su sono dei computer.
        if (_closed || frame.To == 0 || frame.To >= 0xE0 || frame.To == frame.From) return;
        if (Echo) Write(frame.ToBytes());
        RequestReceived?.Invoke(frame);
        CommandReceived?.Invoke();
        _requests.Writer.TryWrite(frame);
    }

    private async Task RunAsync()
    {
        await foreach (var frame in _requests.Reader.ReadAllAsync())
        {
            if (_closed) return;
            byte[]? reply;
            try { reply = await _handler(frame.To, frame.Body); }
            catch (OperationCanceledException) { continue; }
            if (reply != null) Write(CivFrame.Build(frame.From, frame.To, reply));
        }
    }

    private void Write(byte[] bytes)
    {
        lock (_writeGate)
        {
            if (_closed) return;
            try { _port.Write(bytes); }
            catch (TimeoutException) { /* il programma dall'altra parte non sta leggendo: la risposta si perde */ }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                Fail(L.T("Scrittura sulla porta CAT non riuscita: ") + ex.Message);
            }
        }
    }

    private void Fail(string message)
    {
        if (!_closed && Interlocked.Exchange(ref _failureReported, 1) == 0) Failed?.Invoke(message);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _requests.Writer.TryComplete();
        _port.DataReceived -= OnData;
        _port.Dispose();
    }
}
