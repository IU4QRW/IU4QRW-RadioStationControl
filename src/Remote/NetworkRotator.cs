using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

/// <summary>Un collegamento col rotore che sa dire qualcosa in più dei comandi GS-232.</summary>
public interface IRotatorDevice : ITextLink
{
    /// <summary>Falso se il rotore accetta solo «vai a» e STOP (niente rotazione tenendo premuto).</summary>
    bool CanRotateManually { get; }
    /// <summary>Vero se il controller dice di essere in movimento (anche se comandato da altri).</summary>
    bool ReportsMoving { get; }
    event Action<string>? Notice;
}

/// <summary>Ciò che il controller dice di sé. <paramref name="Azimuth"/> è contato dall'inizio corsa.</summary>
public sealed record RotorWebStatus(int Azimuth, int State)
{
    /// <summary>«readStat» vale 4 da fermo.</summary>
    public const int Stopped = 4;
    public bool Moving => State != Stopped;
    /// <summary>La rampa di arresto è già cominciata (stati 1 e 7): basta aspettare.</summary>
    public bool Stopping => State is 1 or 7;
}

/// <summary>
/// Le richieste alla pagina web del controller RemoteQTH. Una connessione per richiesta e nessuna ripetizione
/// automatica: un comando ripetuto fermerebbe il rotore, o lo farebbe ripartire.
/// </summary>
public static class RotorWeb
{
    public const int DefaultPort = 88;
    private const int TimeoutMs = 1500;
    /// <summary>Al comando il controller non risponde: non si resta ad aspettare, per non ritardare uno STOP.</summary>
    private const int CommandWaitMs = 400;

    /// <summary>
    /// Il solo comando di movimento del controller è «POST / ROT=gradi»: da fermo avvia la rotazione verso
    /// quei gradi, in movimento la ferma. Il controller non risponde nulla: si controlla rileggendo lo stato.
    /// </summary>
    public static void SendRotate(IPEndPoint controller, int degrees) =>
        Exchange(controller, "POST", "/", "ROT=" + degrees.ToString(CultureInfo.InvariantCulture), expectReply: false);

    /// <summary>Una lettura («readAZ», «readStat», «readStart», «readMax»): non muove nulla.</summary>
    public static int ReadNumber(IPEndPoint controller, string page)
    {
        var reply = Exchange(controller, "GET", "/" + page, null, expectReply: true);
        var line = reply.Split("\r\n")[0];
        if (line.Contains(" 401", StringComparison.Ordinal))
            throw new IOException(L.T("Il controller chiede la password della pagina web, che non è supportata."));
        var body = reply.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (!line.Contains(" 200", StringComparison.Ordinal) || body < 0 ||
            !int.TryParse(reply[(body + 4)..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw new IOException(L.T("A questo indirizzo non risponde il controller del rotore."));
        return value;
    }

    private static string Exchange(IPEndPoint controller, string method, string path, string? form, bool expectReply)
    {
        try
        {
            using var client = new TcpClient(controller.AddressFamily);
            using (var cancel = new CancellationTokenSource(TimeoutMs))
                client.ConnectAsync(controller, cancel.Token).AsTask().GetAwaiter().GetResult();
            client.NoDelay = true;
            var stream = client.GetStream();
            stream.ReadTimeout = stream.WriteTimeout = TimeoutMs;
            var request = new StringBuilder($"{method} {path} HTTP/1.1\r\nHost: {controller}\r\nConnection: close\r\n");
            if (form != null)
                request.Append($"Content-Type: application/x-www-form-urlencoded\r\nContent-Length: {form.Length}\r\n");
            request.Append("\r\n").Append(form);
            var bytes = Encoding.ASCII.GetBytes(request.ToString());
            stream.Write(bytes, 0, bytes.Length);

            if (!expectReply) stream.ReadTimeout = CommandWaitMs;
            var reply = new MemoryStream();
            var chunk = new byte[512];
            try
            {
                int count;
                while (reply.Length < 4096 && !IsComplete(reply) && (count = stream.Read(chunk, 0, chunk.Length)) > 0)
                    reply.Write(chunk, 0, count);
            }
            catch (IOException) when (!expectReply || reply.Length > 0) { }
            return Encoding.ASCII.GetString(reply.ToArray());
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            throw new IOException(L.T("Il controller del rotore non risponde in rete."), ex);
        }
    }

    /// <summary>Vero quando è arrivato tutto ciò che l'intestazione annuncia.</summary>
    private static bool IsComplete(MemoryStream reply)
    {
        var text = Encoding.ASCII.GetString(reply.GetBuffer(), 0, (int)reply.Length);
        var body = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var length = text.IndexOf("Content-Length:", StringComparison.OrdinalIgnoreCase);
        return body > 0 && length > 0 && length < body &&
               int.TryParse(text[(length + 15)..].Split('\r')[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var expected) &&
               text.Length - body - 4 >= expected;
    }

    /// <summary>Per controllare il collegamento: legge direzione, stato e limiti. Non manda alcun comando.</summary>
    public static string Describe(string host, int port)
    {
        var controller = Resolve(host, port);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var values = new[] { "readStart", "readMax", "readAZ", "readStat" }.Select(page => $"{page} = {ReadNumber(controller, page)}").ToList();
        return string.Join(Environment.NewLine, values) + L.F($"{Environment.NewLine}4 letture in {watch.ElapsedMilliseconds} ms");
    }

    /// <summary>L'indirizzo del controller, solo in rete privata o VPN: la sua pagina non chiede password.</summary>
    public static IPEndPoint Resolve(string host, int port)
    {
        IPAddress[] found;
        try { found = IPAddress.TryParse(host, out var address) ? new[] { address } : Dns.GetHostAddresses(host); }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new IOException(L.F($"Indirizzo «{host}» non trovato."), ex);
        }
        var chosen = found.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault()
                     ?? throw new IOException(L.F($"Indirizzo «{host}» non trovato."));
        if (!RemoteProtocol.IsPrivate(chosen))
            throw new IOException(L.T("Il rotore via rete si comanda solo con un indirizzo di rete privata o VPN, non da Internet."));
        return new IPEndPoint(chosen, port);
    }

    /// <summary>
    /// Il valore da mandare per fermare: la direzione in cui il rotore si trova ora. Così, se nel frattempo si
    /// fosse già fermato, il comando lo sposta al massimo di pochi gradi invece di mandarlo altrove.
    /// L'inizio e la fine corsa sono esclusi di un grado: proprio alla fine, il controller sceglierebbe
    /// l'altra estremità (quasi un giro intero).
    /// </summary>
    public static int StopValue(int azimuth, int start, int range) =>
        ((Math.Clamp(azimuth, 0, Math.Max(0, range - 1)) + start) % 360 + 360) % 360;
}

/// <summary>
/// Il rotore del controller RemoteQTH via rete, presentato con i comandi GS-232 (C, Mnnn, S) così valgono le
/// stesse protezioni del collegamento USB. Stato e comportamento letti dal firmware 20250811.
/// </summary>
public sealed class NetworkRotatorLink : IRotatorDevice
{
    /// <summary>Un «vai a» non eseguito entro questo tempo si abbandona: non deve partire a sorpresa più tardi.</summary>
    private const int GoToValidMs = 5000;
    private const int StopRepeatMs = 600;
    private const int LimitsEveryMs = 60_000;

    private readonly string _host;
    private readonly int _port;
    private readonly object _gate = new();
    private readonly Queue<string> _replies = new();
    private IPEndPoint? _controller;
    private int _start, _range;
    private long _limitsAt = -LimitsEveryMs;
    private bool _stopWanted;
    private int? _goTo;
    private long _goToAt, _stopSentAt = -StopRepeatMs;
    private volatile bool _moving;
    private string _problem = "";

    public NetworkRotatorLink(string host, int port)
    {
        _host = host.Trim();
        _port = port;
    }

    public bool CanRotateManually => false;
    public bool ReportsMoving => _moving;
    public event Action<string>? Notice;

    public void Open() { }

    public void Write(string text)
    {
        lock (_gate)
        {
            var command = text.Trim();
            if (command == "S")
            {
                // Lo STOP resta in sospeso finché il controller non risulta fermo, anche se ora la rete non va.
                _stopWanted = true;
                _goTo = null;
                Run(report: false);
            }
            else if (command.StartsWith('M') && int.TryParse(command.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var degrees))
            {
                _goTo = degrees % 360;
                _goToAt = Environment.TickCount64;
                _stopWanted = false;
                Run(report: false);
            }
            else if (command == "C") Run(report: true);
            // Gli altri comandi (rotazione manuale) il controller in rete non li ha.
        }
    }

    /// <summary>Legge lo stato, poi esegue ciò che è in sospeso secondo lo stato appena letto.</summary>
    private void Run(bool report)
    {
        try
        {
            var controller = _controller ??= RotorWeb.Resolve(_host, _port);
            if (Environment.TickCount64 - _limitsAt >= LimitsEveryMs)
            {
                var start = RotorWeb.ReadNumber(controller, "readStart");
                var range = RotorWeb.ReadNumber(controller, "readMax");
                if (start is < -360 or > 360 || range is < 90 or > 720)
                    throw new IOException(L.T("Il controller dà limiti di rotazione non plausibili: non lo comando."));
                (_start, _range) = (start, range);
                _limitsAt = Environment.TickCount64;
            }
            var status = Read(controller);
            if (report) _replies.Enqueue($"+0{Math.Max(0, status.Azimuth + _start):000}");
            if (_stopWanted) Stop(controller, status);
            else if (_goTo is { } target) GoTo(controller, status, target);
            _problem = "";
        }
        catch (IOException ex)
        {
            if (_problem != ex.Message)
            {
                _problem = ex.Message;
                Notice?.Invoke(_stopWanted && _moving ? L.T("STOP non ancora arrivato: ") + ex.Message : ex.Message);
            }
            throw;
        }
    }

    private RotorWebStatus Read(IPEndPoint controller)
    {
        // Prima la direzione e per ultimo lo stato: è lo stato più fresco a decidere se mandare un comando.
        var azimuth = RotorWeb.ReadNumber(controller, "readAZ");
        var status = new RotorWebStatus(azimuth, RotorWeb.ReadNumber(controller, "readStat"));
        _moving = status.Moving;
        return status;
    }

    private void Stop(IPEndPoint controller, RotorWebStatus status)
    {
        if (!status.Moving)
        {
            // Da fermo non si manda nulla: il comando lo farebbe ripartire.
            _stopWanted = false;
            return;
        }
        if (status.Stopping || Environment.TickCount64 - _stopSentAt < StopRepeatMs) return;
        _stopSentAt = Environment.TickCount64;
        RotorWeb.SendRotate(controller, RotorWeb.StopValue(status.Azimuth, _start, _range));
        if (!Read(controller).Moving) _stopWanted = false;
    }

    private void GoTo(IPEndPoint controller, RotorWebStatus status, int target)
    {
        if (Environment.TickCount64 - _goToAt > GoToValidMs)
        {
            _goTo = null;
            Notice?.Invoke(L.T("«Vai a» non eseguito in tempo: annullato."));
            return;
        }
        if (status.Moving)
        {
            // In movimento il comando fermerebbe soltanto: prima si ferma, poi (al giro dopo) si parte.
            if (!status.Stopping && Environment.TickCount64 - _stopSentAt >= StopRepeatMs)
            {
                _stopSentAt = Environment.TickCount64;
                RotorWeb.SendRotate(controller, RotorWeb.StopValue(status.Azimuth, _start, _range));
            }
            return;
        }
        // Si cancella prima di inviare: qualunque cosa succeda, il comando non parte due volte.
        _goTo = null;
        var difference = Math.Abs((((status.Azimuth + _start - target) % 360) + 360) % 360);
        if (Math.Min(difference, 360 - difference) <= 1) return;
        RotorWeb.SendRotate(controller, target);
        Read(controller);
    }

    public string? Read(char terminator, int timeoutMs)
    {
        lock (_gate) return _replies.TryDequeue(out var reply) ? reply : null;
    }

    public void Discard()
    {
        lock (_gate) _replies.Clear();
    }

    public void Dispose()
    {
        // Chiudendo il collegamento, uno STOP non ancora confermato si riprova ancora un paio di volte.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            lock (_gate)
            {
                if (!_stopWanted || _problem.Length > 0) return;
            }
            Thread.Sleep(StopRepeatMs + 50);
            try
            {
                lock (_gate) Run(report: false);
            }
            catch (IOException) { return; }
        }
    }
}
