using System.IO;
using System.Text;
using System.Threading.Channels;
using DualRigControl.Civ;
using DualRigControl.ViewModels;
using DualRigControl.Localization;

namespace DualRigControl.Cat;

/// <summary>
/// Una porta CAT per programmi Yaesu: comandi di testo che finiscono con «;», passati alla radio uno alla
/// volta. A differenza del CI-V non c'è eco.
/// </summary>
public sealed class YaesuCatBridge : ICatBridge
{
    private const int Longest = 64;
    private readonly ICivTransport _port;
    private readonly Func<string, Task<string?>> _handler;
    private readonly StringBuilder _buffer = new();
    private readonly Channel<string> _requests =
        Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private volatile bool _closed;
    private int _failureReported;

    /// <param name="handler">Riceve il comando (con «;») e restituisce la risposta (null = nessuna).</param>
    public YaesuCatBridge(ICivTransport port, Func<string, Task<string?>> handler)
    {
        _port = port;
        _handler = handler;
    }

    public bool Echo { set { } }
    public event Action? CommandReceived;
    public event Action<string>? Failed;

    public void Start()
    {
        _port.DataReceived += OnData;
        _port.Failed += Fail;
        _port.Open();
        _ = Task.Run(RunAsync);
    }

    private void OnData(byte[] data)
    {
        lock (_buffer)
        {
            foreach (var b in data)
            {
                if (b is (byte)'\r' or (byte)'\n' or 0) continue;
                _buffer.Append(char.ToUpperInvariant((char)b));
                if (b == ';')
                {
                    var command = _buffer.ToString();
                    _buffer.Clear();
                    if (_closed || command.Length < 2) continue;
                    CommandReceived?.Invoke();
                    _requests.Writer.TryWrite(command);
                }
                else if (_buffer.Length > Longest) _buffer.Clear();
            }
        }
    }

    private async Task RunAsync()
    {
        await foreach (var command in _requests.Reader.ReadAllAsync())
        {
            if (_closed) return;
            string? reply;
            try { reply = await _handler(command); }
            catch (OperationCanceledException) { continue; }
            if (reply == null || _closed) continue;
            try { _port.Write(Encoding.ASCII.GetBytes(reply)); }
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
