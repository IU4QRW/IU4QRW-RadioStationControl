using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DualRigControl.Digital;

/// <summary>
/// I comandi UDP di PstRotator (manuale «UDP Control»): «&lt;PST&gt;&lt;AZIMUTH&gt;85&lt;/AZIMUTH&gt;&lt;/PST&gt;», STOP, PARK, QRA,
/// «AZ?» e «TGA?». Così Log4OM (e gli altri programmi che parlano con PstRotator) comandano il rotore di questa app.
/// Ascolta solo su questo PC; le risposte vanno alla porta successiva, come fa PstRotator.
/// </summary>
public sealed class PstRotatorListener : IDisposable
{
    private const int MaximumMessage = 1000;

    private static readonly Regex Command = new(@"<([A-Za-z0-9]+)>([^<>]*)</\1>|(AZ\?|TGA\?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private readonly List<UdpClient> _sockets = new();
    private readonly CancellationTokenSource _stop = new();

    public int Port { get; private set; }

    /// <summary>Un messaggio ricevuto e chi l'ha mandato (da un thread di rete).</summary>
    public event Action<string, IPEndPoint>? Received;

    /// <summary>I comandi di un messaggio, nell'ordine in cui sono scritti; niente se non è un messaggio «PST».</summary>
    public static IReadOnlyList<(string Name, string Value)> Parse(string message)
    {
        var text = message.Trim('\0', ' ', '\r', '\n', '\t');
        if (text.Length > MaximumMessage || !text.StartsWith("<PST>", StringComparison.OrdinalIgnoreCase) ||
            !text.EndsWith("</PST>", StringComparison.OrdinalIgnoreCase)) return Array.Empty<(string, string)>();
        var inner = text[5..^6];
        return Command.Matches(inner)
            .Select(m => m.Groups[3].Success ? (m.Groups[3].Value.ToUpperInvariant(), "")
                : (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.Trim()))
            .ToList();
    }

    /// <summary>Apre la porta; lancia SocketException se è già usata (per esempio da PstRotator).</summary>
    public void Start(int port)
    {
        var v4 = Open(IPAddress.Loopback, port);
        _sockets.Add(v4);
        Port = ((IPEndPoint)v4.Client.LocalEndPoint!).Port;
        try { _sockets.Add(Open(IPAddress.IPv6Loopback, Port)); }
        catch (SocketException) { }   // senza IPv6 basta 127.0.0.1
        foreach (var socket in _sockets) _ = ReceiveAsync(socket);
    }

    private static UdpClient Open(IPAddress address, int port)
    {
        var socket = new UdpClient(address.AddressFamily);
        try
        {
            // Se un altro programma ha già la porta si deve sapere, non dividersi i messaggi.
            socket.ExclusiveAddressUse = true;
            socket.Client.Bind(new IPEndPoint(address, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task ReceiveAsync(UdpClient socket)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var datagram = await socket.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (datagram.Buffer.Length <= MaximumMessage)
                    Received?.Invoke(Encoding.ASCII.GetString(datagram.Buffer), datagram.RemoteEndPoint);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            // Windows segnala qui una risposta che nessuno ha ascoltato: si continua.
            catch (SocketException) { }
        }
    }

    /// <summary>La risposta, come PstRotator, alla porta successiva di chi ha chiesto.</summary>
    public void Reply(string text, IPEndPoint to)
    {
        var socket = _sockets.FirstOrDefault(s => s.Client.AddressFamily == to.AddressFamily);
        if (socket == null || Port >= 65535) return;
        var data = Encoding.ASCII.GetBytes(text);
        try { socket.Send(data, data.Length, new IPEndPoint(to.Address, Port + 1)); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) { }
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        foreach (var socket in _sockets) socket.Dispose();
        _sockets.Clear();
    }
}
