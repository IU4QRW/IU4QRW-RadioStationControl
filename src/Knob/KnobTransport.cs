using System.Collections.Concurrent;
using System.IO;
using System.IO.Ports;
using System.Text;
using Microsoft.Win32;

namespace DualRigControl.Knob;

/// <summary>Il collegamento a righe con la manopola.</summary>
public interface IKnobTransport : IDisposable
{
    /// <summary>Una riga ricevuta (da un thread qualsiasi).</summary>
    event Action<string>? Line;
    /// <summary>La porta non funziona più, per esempio perché il cavo è stato staccato (da un thread qualsiasi).</summary>
    event Action? Failed;
    /// <summary>Inizia a leggere; va chiamato dopo essersi iscritti agli eventi.</summary>
    void Start();
    /// <summary>Accoda una riga da mandare, senza aspettare.</summary>
    void Send(string line);
}

/// <summary>La manopola sulla sua porta USB seriale.</summary>
public sealed class SerialKnobTransport : IKnobTransport
{
    private readonly SerialPort _port;
    private readonly BlockingCollection<string> _outgoing = new(8);
    private readonly Thread _reader, _writer;
    private volatile bool _closed;

    public SerialKnobTransport(string portName)
    {
        // DTR e RTS restano spenti: sulla USB dell'ESP32-S3 certe loro sequenze riavviano il microprocessore.
        _port = new SerialPort(portName, 115200)
        {
            DtrEnable = false, RtsEnable = false, ReadTimeout = 200, WriteTimeout = 500,
            Encoding = Encoding.ASCII, NewLine = "\n",
        };
        _port.Open();
        _reader = new Thread(Read) { IsBackground = true, Name = "manopola-lettura" };
        _writer = new Thread(Write) { IsBackground = true, Name = "manopola-scrittura" };
    }

    public event Action<string>? Line;
    public event Action? Failed;

    public void Start()
    {
        _reader.Start();
        _writer.Start();
    }

    public void Send(string line)
    {
        // Se la manopola non legge, le righe vecchie non servono più: si scartano le nuove finché non riprende.
        if (!_closed) _outgoing.TryAdd(line);
    }

    private void Read()
    {
        var text = new StringBuilder();
        var buffer = new byte[256];
        while (!_closed)
        {
            int count;
            try
            {
                count = _port.Read(buffer, 0, buffer.Length);
            }
            catch (TimeoutException) { continue; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (!_closed) Failed?.Invoke();
                return;
            }
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] == '\n')
                {
                    Line?.Invoke(text.ToString().TrimEnd('\r'));
                    text.Clear();
                }
                else if (text.Length < 500) text.Append((char)buffer[i]);
                else text.Clear();
            }
        }
    }

    private void Write()
    {
        try
        {
            foreach (var line in _outgoing.GetConsumingEnumerable())
            {
                try { _port.Write(line + "\n"); }
                catch (TimeoutException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!_closed) Failed?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _outgoing.CompleteAdding();
        if (_reader.IsAlive) _reader.Join(600);
        if (_writer.IsAlive) _writer.Join(900);
        try { _port.Dispose(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Le porte COM che appartengono a un dispositivo USB di Espressif (VID 303A). Solo queste vengono aperte per la
/// manopola: le porte delle radio e degli altri apparati non si toccano mai.
/// </summary>
public static class EspPorts
{
    private const string UsbKey = @"SYSTEM\CurrentControlSet\Enum\USB";

    public static IReadOnlyList<string> Present()
    {
        var present = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(UsbKey);
            if (usb == null) return Array.Empty<string>();
            foreach (var device in usb.GetSubKeyNames().Where(n => n.StartsWith("VID_303A&", StringComparison.OrdinalIgnoreCase)))
            {
                using var deviceKey = usb.OpenSubKey(device);
                if (deviceKey == null) continue;
                foreach (var instance in deviceKey.GetSubKeyNames())
                {
                    using var parameters = deviceKey.OpenSubKey(instance + @"\Device Parameters");
                    if (parameters?.GetValue("PortName") is string name && present.Contains(name)) found.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return Array.Empty<string>();
        }
        return found.ToList();
    }
}
