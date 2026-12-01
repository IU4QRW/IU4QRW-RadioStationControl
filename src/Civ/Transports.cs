using System.IO;
using System.IO.Ports;
using DualRigControl.Localization;

namespace DualRigControl.Civ;

/// <summary>Il canale su cui viaggiano i byte CI-V (porta seriale o simulatore).</summary>
public interface ICivTransport : IDisposable
{
    string Description { get; }
    event Action<byte[]>? DataReceived;
    event Action<string>? Failed;
    void Open();
    void Write(byte[] data);
}

public sealed class SerialTransport : ICivTransport
{
    private readonly SerialPort _port;
    private Thread? _reader;
    private volatile bool _closing;

    /// <param name="raiseLines">Solo per le porte virtuali: il programma all'altro capo vede DSR e CTS attivi.</param>
    public SerialTransport(string portName, int baudRate, bool raiseLines = false)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            // Verso la radio DTR e RTS restano bassi: su Icom USB possono essere configurati come PTT o tasto CW.
            DtrEnable = raiseLines,
            RtsEnable = raiseLines,
            Handshake = Handshake.None,
            ReadTimeout = 200,
            WriteTimeout = 500,
            ReadBufferSize = 65536,
        };
        Description = $"{portName} @ {baudRate}";
    }

    public string Description { get; }
    public event Action<byte[]>? DataReceived;
    public event Action<string>? Failed;

    public void Open()
    {
        _port.Open();
        _port.DiscardInBuffer();
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "CI-V " + _port.PortName };
        _reader.Start();
    }

    private void ReadLoop()
    {
        var buffer = new byte[4096];
        while (!_closing)
        {
            try
            {
                var count = _port.Read(buffer, 0, buffer.Length);
                if (count > 0) DataReceived?.Invoke(buffer.AsSpan(0, count).ToArray());
            }
            catch (TimeoutException) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (!_closing) Failed?.Invoke(L.T("Porta seriale interrotta: ") + ex.Message);
                return;
            }
        }
    }

    public void Write(byte[] data)
    {
        if (_closing) return;
        _port.Write(data, 0, data.Length);
    }

    public void Dispose()
    {
        _closing = true;
        try { _reader?.Join(600); } catch (ThreadStateException) { }
        try { _port.Dispose(); } catch (IOException) { }
    }

    public static string[] AvailablePorts()
    {
        try
        {
            return SerialPort.GetPortNames()
                .Distinct()
                .OrderBy(n => int.TryParse(n.AsSpan(Math.Min(3, n.Length)), out var i) ? i : 999)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            return Array.Empty<string>();
        }
    }
}
