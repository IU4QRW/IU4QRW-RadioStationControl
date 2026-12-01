using System.IO;
using System.IO.Ports;
using System.Text;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>Una porta seriale a testo: si scrivono comandi e si leggono risposte fino a un terminatore.</summary>
public interface ITextLink : IDisposable
{
    void Open();
    void Write(string text);
    /// <summary>La prossima risposta (senza terminatore), o null se non arriva in tempo.</summary>
    string? Read(char terminator, int timeoutMs);
    /// <summary>Butta via ciò che è arrivato e non è stato letto.</summary>
    void Discard();
}

public sealed class SerialLine : ITextLink
{
    private const int ReopenEveryMs = 3000;
    private readonly SerialPort _port;
    private readonly StringBuilder _buffer = new();
    private bool _opened;
    private long _lastReopen;

    /// <param name="rts">Solo se la radio lo richiede: sulla porta sbagliata RTS può azionare un PTT.</param>
    public SerialLine(string portName, int baudRate, StopBits stopBits, bool rts)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, stopBits)
        {
            // DTR resta basso: su alcune schede (anche nel controller del rotore) riavvierebbe l'apparato.
            DtrEnable = false,
            RtsEnable = rts,
            Handshake = Handshake.None,
            ReadTimeout = 100,
            WriteTimeout = 500,
        };
    }

    public void Open()
    {
        // Anche se ora non si apre (cavo staccato, radio spenta) in seguito si riprova.
        _opened = true;
        _port.Open();
        _port.DiscardInBuffer();
    }

    public static string Explain(Exception problem) => problem is UnauthorizedAccessException
        ? L.T("la porta COM è usata da un altro programma.")
        : L.T("la porta COM non si apre: ") + problem.Message;

    /// <summary>Sul PC remoto nessuno può premere «riconnetti»: se la porta cade (USB), si riapre da sola.</summary>
    private void EnsureOpen()
    {
        if (_port.IsOpen || !_opened) return;
        if (Environment.TickCount64 - _lastReopen < ReopenEveryMs) throw new IOException(L.T("Porta seriale non disponibile."));
        _lastReopen = Environment.TickCount64;
        _port.Open();
        _buffer.Clear();
    }

    private void Close()
    {
        try { _port.Close(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Write(string text)
    {
        EnsureOpen();
        var bytes = Encoding.ASCII.GetBytes(text);
        try { _port.Write(bytes, 0, bytes.Length); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Close();
            throw;
        }
    }

    public string? Read(char terminator, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        var chunk = new byte[256];
        while (true)
        {
            var text = _buffer.ToString();
            var end = text.IndexOf(terminator);
            if (end >= 0)
            {
                _buffer.Remove(0, end + 1);
                return text[..end].Trim('\r', '\n');
            }
            if (Environment.TickCount64 >= until) return null;
            try
            {
                var count = _port.Read(chunk, 0, chunk.Length);
                _buffer.Append(Encoding.ASCII.GetString(chunk, 0, count));
                if (_buffer.Length > 4096) _buffer.Remove(0, _buffer.Length - 1024);
            }
            catch (TimeoutException) { }
        }
    }

    public void Discard()
    {
        _buffer.Clear();
        try { _port.DiscardInBuffer(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    public void Dispose()
    {
        _opened = false;
        try { _port.Dispose(); }
        catch (IOException) { }
    }
}
