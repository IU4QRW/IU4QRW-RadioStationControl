using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Threading;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove del rotore via rete, con un controller simulato su questo PC. Il rotore vero non si tocca.</summary>
public static partial class SelfTest
{
    /// <summary>
    /// Il controller in rete come si comporta il firmware 20250811: letture «read…», «POST / ROT=gradi» che da
    /// fermo avvia e in movimento ferma, nessuna risposta al comando, scelta del verso nella zona oltre 360°.
    /// </summary>
    private sealed class SimulatedRotorWeb : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly object _gate = new();
        private double _azimuth = 208;
        private int _direction, _target;
        private long _last = Environment.TickCount64;

        public SimulatedRotorWeb()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var client = await _listener.AcceptTcpClientAsync();
                        _ = Task.Run(() => Serve(client));
                    }
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Start { get; set; }
        public int Range { get; set; } = 410;
        public double DegreesPerSecond { get; set; } = 60;
        /// <summary>La rete non risponde: le connessioni cadono subito.</summary>
        public volatile bool Down;
        public volatile bool Password;
        /// <summary>Il rotore si ferma da solo un attimo prima che arrivi il prossimo comando.</summary>
        public volatile bool StopsJustBeforeNextPost;
        /// <summary>I valori dei comandi ricevuti.</summary>
        public List<int> Posts { get; } = new();

        public int PostCount { get { lock (_gate) return Posts.Count; } }
        public int LastPost { get { lock (_gate) return Posts.Count == 0 ? -1 : Posts[^1]; } }
        public bool Moving { get { lock (_gate) { Advance(); return _direction != 0; } } }
        public int Azimuth { get { lock (_gate) { Advance(); return (int)Math.Round(_azimuth); } } }

        public void Place(int azimuth, int direction = 0, int target = 0)
        {
            lock (_gate) (_azimuth, _direction, _target, _last) = (azimuth, direction, target, Environment.TickCount64);
        }

        private void Advance()
        {
            var now = Environment.TickCount64;
            var step = (now - _last) / 1000.0 * DegreesPerSecond;
            _last = now;
            if (_direction == 0) return;
            _azimuth += _direction * step;
            if (_direction > 0 ? _azimuth >= _target : _azimuth <= _target)
            {
                _azimuth = _target;
                _direction = 0;
            }
        }

        /// <summary>Dove il controller andrebbe partendo da fermo; null se ignora il comando.</summary>
        public static int? Resolve(int azimuth, int requested, int start, int range)
        {
            var target = requested - start;
            if (target < 0) target += 360;
            if (!(azimuth < range / 2 && target < range / 2) && range > 360 && target < range - 360) target += 360;
            if (target >= 0 && target <= range) return target;
            return azimuth < 0 && target > 0 || azimuth > range && target < range ? target : null;
        }

        private void Rotate(int requested)
        {
            lock (_gate)
            {
                Advance();
                if (StopsJustBeforeNextPost)
                {
                    StopsJustBeforeNextPost = false;
                    _direction = 0;
                }
                Posts.Add(requested);
                if (_direction != 0)
                {
                    _direction = 0;
                    return;
                }
                var azimuth = (int)Math.Round(_azimuth);
                if (Resolve(azimuth, requested, Start, Range) is not { } target || target == azimuth) return;
                (_target, _direction) = (target, target > _azimuth ? 1 : -1);
            }
        }

        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    if (Down) return;
                    var stream = client.GetStream();
                    var text = new StringBuilder();
                    var chunk = new byte[1024];
                    int header;
                    while ((header = text.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0 ||
                           text.Length < header + 4 + ContentLength(text.ToString()))
                    {
                        var count = await stream.ReadAsync(chunk);
                        if (count == 0) return;
                        text.Append(Encoding.ASCII.GetString(chunk, 0, count));
                    }
                    var request = text.ToString();
                    var parts = request.Split(' ');
                    if (Password)
                    {
                        await stream.WriteAsync("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                        return;
                    }
                    if (parts[0] == "POST")
                    {
                        var body = request[(header + 4)..];
                        if (parts[1] == "/" && body.StartsWith("ROT=", StringComparison.Ordinal) && int.TryParse(body[4..], out var degrees))
                            Rotate(degrees);
                        return;
                    }
                    string? value = parts[1] switch
                    {
                        "/readAZ" => Azimuth.ToString(),
                        "/readStat" => (Moving ? _direction > 0 ? 6 : 2 : 4).ToString(),
                        "/readStart" => Start.ToString(),
                        "/readMax" => Range.ToString(),
                        _ => null,
                    };
                    var reply = value == null ? "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : $"HTTP/1.1 200 OK\r\nContent-Type: text/plane\r\nContent-Length: {value.Length}\r\nConnection: close\r\n\r\n{value}";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
            }
        }

        private static int ContentLength(string request)
        {
            var index = request.IndexOf("Content-Length: ", StringComparison.Ordinal);
            return index < 0 ? 0 : int.Parse(request[(index + 16)..].Split('\r')[0]);
        }

        public void Dispose() => _listener.Stop();
    }

    private static async Task TestNetworkRotor(Dispatcher dispatcher)
    {
        TestRotorStopSafety();
        await TestRotorNetworkLink();
        await TestRotorNetworkTab(dispatcher);
    }

    private static void TestRotorStopSafety()
    {
        Report.AppendLine("Rotore via rete: lo STOP non può far partire un giro");
        Check(RotorWeb.StopValue(208, 0, 410) == 208 && RotorWeb.StopValue(380, 0, 410) == 20 && RotorWeb.StopValue(410, 0, 410) == 49 &&
              RotorWeb.StopValue(-3, 0, 410) == 0 && RotorWeb.StopValue(10, 180, 410) == 190, "valore dello STOP = direzione attuale");
        // Il caso peggiore: il comando di STOP arriva a rotore già fermo. In ogni posizione può muoversi di poco.
        var worst = 0;
        var cases = 0;
        foreach (var start in new[] { 0, 90, 180, 270 })
        foreach (var range in new[] { 180, 360, 410, 450 })
            for (var azimuth = -5; azimuth <= range + 5; azimuth++)
            {
                cases++;
                if (SimulatedRotorWeb.Resolve(azimuth, RotorWeb.StopValue(azimuth, start, range), start, range) is { } target)
                    worst = Math.Max(worst, Math.Abs(target - azimuth));
            }
        Check(worst <= 6, $"in {cases} posizioni, un STOP arrivato in ritardo muove al massimo {worst}°");
        Check(SimulatedRotorWeb.Resolve(410, 50, 0, 410) == 50, "(senza il margine di un grado, a fine corsa farebbe quasi un giro)");

        var refused = false;
        try { RotorWeb.Resolve("8.8.8.8", 88); }
        catch (IOException) { refused = true; }
        Check(refused && RotorWeb.Resolve("192.168.1.60", 88).Port == 88, "solo indirizzi di rete privata o VPN");
    }

    private static async Task TestRotorNetworkLink()
    {
        Report.AppendLine("Rotore via rete con un controller simulato");
        using var web = new SimulatedRotorWeb();
        var notices = new List<string>();
        var controller = new RotatorController(new NetworkRotatorLink("127.0.0.1", web.Port));
        controller.Notice += message => { lock (notices) notices.Add(message); };
        controller.Start();
        await Until(() => controller.Online && controller.Azimuth == 208, 5000);
        Check(controller.Online && controller.Azimuth == 208 && !controller.DeviceMoving, "lettura di direzione e stato");
        controller.Stop();
        await Task.Delay(1500);
        Check(web.PostCount == 0, "STOP a rotore fermo: al controller non si manda nessun comando");
        Check(!controller.Rotate(true) && !controller.CanRotateManually, "la rotazione manuale in rete non c'è");

        controller.GoTo(150);
        await Until(() => web.Azimuth == 150 && !web.Moving && controller.Motion == RotatorMotion.None, 8000);
        Check(web.Azimuth == 150 && web.PostCount == 1 && web.LastPost == 150 && controller.Motion == RotatorMotion.None,
            "«Vai a»: un solo comando, arriva");
        controller.GoTo(150);
        await Task.Delay(1200);
        Check(web.PostCount == 1, "già in posizione: nessun comando");

        web.DegreesPerSecond = 25;
        controller.GoTo(330);
        await Until(() => web.Moving && web.Azimuth > 165, 5000);
        var before = web.Azimuth;
        controller.Stop();
        await Until(() => !web.Moving, 3000);
        var stoppedAt = web.Azimuth;
        await Task.Delay(1500);
        Check(!web.Moving && stoppedAt < 220 && web.Azimuth == stoppedAt && web.PostCount == 3 && Math.Abs(web.LastPost - before) <= 15,
            $"STOP in movimento: un solo comando e fermo ({before}° → {stoppedAt}°)");

        controller.GoTo(330);
        await Until(() => web.Moving && web.Azimuth > stoppedAt + 8, 5000);
        controller.GoTo(100);
        await Until(() => web.LastPost == 100 && !web.Moving && web.Azimuth == 100, 12000);
        Check(web.Azimuth == 100 && !web.Moving, "nuova direzione mentre gira: prima si ferma, poi parte");

        web.DegreesPerSecond = 40;
        controller.GoTo(250);
        await Until(() => web.Moving && web.Azimuth > 115, 5000);
        web.StopsJustBeforeNextPost = true;
        var posts = web.PostCount;
        before = web.Azimuth;
        controller.Stop();
        await Until(() => web.PostCount > posts, 3000);
        await Task.Delay(2000);
        Check(!web.Moving && Math.Abs(web.Azimuth - before) <= 20 && web.PostCount <= posts + 2,
            $"si ferma da solo mentre parte lo STOP: nessun giro ({before}° → {web.Azimuth}°)");

        // La rete cade durante un movimento: appena torna, lo STOP arriva.
        web.Place(100);
        web.DegreesPerSecond = 12;
        await Until(() => controller.Azimuth == 100, 3000);
        controller.GoTo(300);
        await Until(() => web.Moving, 5000);
        web.Down = true;
        await Task.Delay(6000);
        var lost = !controller.Online && web.Moving;
        web.Down = false;
        await Until(() => !web.Moving, 6000);
        Check(lost && !web.Moving && web.Azimuth < 220,
            $"rete caduta durante il movimento: STOP appena torna (fermo a {web.Azimuth}°)");
        lock (notices) Check(notices.Any(n => n.Contains("non risponde", StringComparison.Ordinal)), "e lo segnala");

        // Mosso da un'altra parte (pagina web o comandi della stazione): la scheda lo vede e lo STOP lo ferma.
        web.Place(40, 1, 200);
        await Until(() => controller.DeviceMoving, 3000);
        var seen = controller.DeviceMoving && controller.Motion == RotatorMotion.None;
        controller.Stop();
        await Until(() => !web.Moving, 3000);
        Check(seen && !web.Moving, "un movimento comandato altrove si vede, e STOP lo ferma");

        web.Place(405, -1, 380);
        await Task.Delay(100);
        web.DegreesPerSecond = 0.1;
        await Until(() => controller.DeviceMoving && controller.Azimuth >= 400, 3000);
        controller.Stop();
        await Until(() => !web.Moving, 3000);
        await Task.Delay(1000);
        Check(!web.Moving && web.Azimuth >= 400 && web.LastPost is >= 39 and <= 45, $"STOP oltre 360°: resta dov'è ({web.Azimuth}°, comando {web.LastPost})");

        web.DegreesPerSecond = 15;
        web.Place(200);
        await Until(() => controller.Azimuth == 200, 3000);
        controller.GoTo(20);
        await Until(() => web.Moving, 5000);
        controller.Dispose();
        await Until(() => !web.Moving, 2000);
        Check(!web.Moving, "chiudendo il collegamento il rotore si ferma");

        web.Password = true;
        web.Place(90);
        var count = web.PostCount;
        var locked = new List<string>();
        using (var protectedController = new RotatorController(new NetworkRotatorLink("127.0.0.1", web.Port)))
        {
            protectedController.Notice += message => { lock (locked) locked.Add(message); };
            protectedController.Start();
            await Task.Delay(1500);
            Check(!protectedController.Online && !protectedController.GoTo(10), "pagina protetta da password: nessun comando");
        }
        lock (locked) Check(web.PostCount == count && locked.Any(n => n.Contains("password", StringComparison.Ordinal)), "e lo spiega");
    }

    private static async Task TestRotorNetworkTab(Dispatcher dispatcher)
    {
        Report.AppendLine("Scheda Rotore collegata in rete (controller simulato)");
        using var web = new SimulatedRotorWeb { DegreesPerSecond = 30 };
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        using var model = new RotatorViewModel(device, settings, dispatcher);
        model.SelectedLink = model.LinkChoices.First(c => c.Kind == LinkKind.Network);
        model.NetHost = "http://192.168.1.60:88/set";
        Check(device.Rotor!.NetHost == "192.168.1.60"&& device.Rotor.NetPort == 88, "indirizzo incollato dal browser");
        model.NetHost = "";
        await model.ConnectAsync();
        Check(!model.IsOpen && model.Status.Contains("indirizzo", StringComparison.Ordinal), "senza indirizzo non si collega");
        model.NetHost = $"127.0.0.1:{web.Port}";
        await model.ConnectAsync();
        await Until(() => model.RotatorReady && model.AzimuthText == "208°", 6000);
        Check(model.RotatorReady && model.AzimuthText == "208°" && model.BadgeText == "IN RETE" && model.HeaderText == "Rotore in rete" &&
              !model.ManualRotation, "collegata in rete");
        model.StartRotate(true);
        await Task.Delay(900);
        Check(web.PostCount == 0, "i pulsanti tieni-premuto non esistono in rete");
        model.GoTo(180);
        await Until(() => model.AzimuthText == "180°" && !model.IsMoving, 8000);
        model.ParkText = "230";
        model.SetParkCommand.Execute(null);
        model.Park();
        await Until(() => model.AzimuthText == "230°" && !model.IsMoving, 9000);
        Check(web.Azimuth == 230, "direzione e parcheggio via rete");
        model.GoTo(30);
        await Until(() => web.Moving && model.IsMoving, 5000);
        model.StopAll();
        await Until(() => !web.Moving, 3000);
        await Task.Delay(1000);
        Check(!web.Moving && web.Azimuth > 150 && !model.IsMoving, $"STOP TX / Esc ferma il rotore in rete ({web.Azimuth}°)");
        model.GoTo(30);
        await Until(() => web.Moving, 5000);
        model.Disconnect();
        await Until(() => !web.Moving, 3000);
        Check(!web.Moving && !model.IsOpen, "scollegando, il rotore si ferma");
    }
}
