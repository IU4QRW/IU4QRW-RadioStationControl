using System.IO;
using System.Net;
using System.Text;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Remote;
using DualRigControl.Sim;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della stazione remota: tutto su questo PC, con apparati simulati.</summary>
public static partial class SelfTest
{
    private const string TestPassword = "prova-stazione-991";

    /// <summary>Un collegamento di prova con un apparato, che ricorda ciò che arriva.</summary>
    private sealed class TestClient : IDisposable
    {
        private readonly List<CivFrame> _frames = new();
        private readonly CivFrameParser _parser = new();
        public StationClient Client { get; } = new();
        public volatile StationState? Last;
        public int AudioBlocks;

        public TestClient()
        {
            Client.StateReceived += state => Last = state;
            Client.AudioReceived += _ => Interlocked.Increment(ref AudioBlocks);
            Client.SerialReceived += data =>
            {
                lock (_frames) _parser.Feed(data, _frames.Add);
            };
        }

        public List<CivFrame> Frames
        {
            get { lock (_frames) return _frames.ToList(); }
        }

        public Task Connect(StationHost host, string device, string password = TestPassword, string baseId = "base-1") =>
            Client.ConnectAsync("127.0.0.1", host.Port, password, device, baseId);

        /// <summary>La rete cade di colpo: nessun saluto, nessuno STOP.</summary>
        public void Drop()
        {
            Client.Muted = true;
            Client.Dispose();
        }

        public void Dispose() => Client.Dispose();
    }

    /// <summary>La radio simulata, ricordando ciò che la stazione le scrive.</summary>
    private sealed class RecordingRadio : ICivTransport
    {
        private readonly SimulatedRadio _inner;
        private readonly CivFrameParser _parser = new();
        private readonly List<CivFrame> _written = new();
        private int _longestWake;

        public RecordingRadio(RadioProfile profile)
        {
            _inner = new SimulatedRadio(profile);
            _inner.DataReceived += data => DataReceived?.Invoke(data);
        }

        public string Description => "radio registrata";
        public event Action<byte[]>? DataReceived;
        public event Action<string>? Failed { add { } remove { } }
        public void Open() => _inner.Open();

        public void Write(byte[] data)
        {
            lock (_written)
            {
                _longestWake = Math.Max(_longestWake, data.TakeWhile(b => b == CivFrame.Preamble).Count());
                _parser.Feed(data, _written.Add);
            }
            _inner.Write(data);
        }

        public void Dispose() => _inner.Dispose();

        public int LongestWake { get { lock (_written) return _longestWake; } }

        public List<CivFrame> Written
        {
            get { lock (_written) return _written.ToList(); }
        }

        /// <summary>L'ultimo comando di trasmissione ricevuto dalla radio.</summary>
        public bool Keyed => Written.LastOrDefault(f => f.Body is [0x1C, 0x00, _])?.Body[2] == 1;

        public bool Got(Func<byte[], bool> match) => Written.Any(f => match(f.Body));
    }

    /// <summary>La porta di un programma che parla il CAT Yaesu.</summary>
    private sealed class TextPort : ICivTransport
    {
        private readonly StringBuilder _received = new();
        public string Description => "programma Yaesu finto";
        public event Action<byte[]>? DataReceived;
        public event Action<string>? Failed { add { } remove { } }
        public void Open() { }

        public void Write(byte[] data)
        {
            lock (_received) _received.Append(Encoding.ASCII.GetString(data));
        }

        public void Dispose() { }

        private string Text
        {
            get { lock (_received) return _received.ToString(); }
        }

        /// <summary>Manda un comando; restituisce ciò che torna (anche niente).</summary>
        public async Task<string> Ask(string command, bool expectsReply = true)
        {
            lock (_received) _received.Clear();
            DataReceived?.Invoke(Encoding.ASCII.GetBytes(command));
            if (expectsReply) await Until(() => Text.EndsWith(';'), 2500);
            await Task.Delay(250);
            return Text;
        }
    }

    private static async Task<string> Refusal(Func<Task> connect)
    {
        try
        {
            await connect();
            return "";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            return ex.Message.Length > 0 ? ex.Message : ex.GetType().Name;
        }
    }

    /// <summary>Tiene vivo il «pulsante premuto» per un po', come fa la stazione base.</summary>
    private static async Task Hold(StationClient client, int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            client.Send("rot-hold");
            await Task.Delay(150);
        }
    }

    private static StationHost TestStation(params StationShare[] shares) =>
        new(new StationOptions { Shares = shares, Password = TestPassword, Port = 0 });

    private static async Task TestRemoteStation(Dispatcher dispatcher)
    {
        TestRemoteFormats();
        await TestStationFt991();
        await TestStationRotor();
        await TestStationLimits();
        await TestStationUsers();
        await TestStationIcom(dispatcher);
        await TestStationAntenna(dispatcher);
        await TestYaesuTab(dispatcher);
        await TestYaesuPanel(dispatcher);
        await TestRotorTab(dispatcher);
        await TestNetworkRotor(dispatcher);
        await TestBaseWithStation(dispatcher);
        await TestStationWindowModel(dispatcher);
        TestAppMode();
    }

    private static void TestRemoteFormats()
    {
        Report.AppendLine("FT-991A e rotore: formati dei comandi");
        Check(Gs232.ParsePosition("+0045") == 45 && Gs232.ParsePosition("+0405") == 405 && Gs232.ParsePosition("AZ=123") == 123 &&
              Gs232.ParsePosition("Rotate to 90°") == null && Gs232.ParsePosition("CW") == null, "lettura della direzione del rotore");
        Check(Gs232.GoTo(90) == "M090\r" && Gs232.GoTo(450) == "M090\r" && Gs232.GoTo(-10) == "M350\r" && Gs232.Stop == "S\r", "comandi del rotore");
        Check(YaesuCat.Frequency(14_200_000) == "FA014200000;" && YaesuCat.Mode('C') == "MD0C;" && YaesuCat.Number("PC", 50) == "PC050;", "comandi CAT");
        Check(new[] { "FA014200000;", "MD02;", "PC100;", "SQ0050;", "GT04;", "SV;" }.All(YaesuCat.IsAllowed), "comandi consentiti da remoto");
        Check(!new[] { "TX1;", "TX0;", "PS0;", "EX001;", "KY0TEST;", "MW001;", "PC101;", "FA014200000;TX1;", "MD02;PS0;", "" }.Any(YaesuCat.IsAllowed),
            "vietati da remoto: PTT diretto, spegnimento, menu, tasto CW, memorie, comandi concatenati");
        Check(new[] { "ID;", "IF;", "FA;", "MD0;", "TX;", "RM6;", "SH0;", "EX031;" }.All(c => YaesuCat.Classify(c) == ProgramCommand.Read) &&
              new[] { "FA007074000;", "MD0C;", "SH0010;", "ST0;", "RU0100;", "FT3;" }.All(c => YaesuCat.Classify(c) == ProgramCommand.Write),
            "programmi: letture e modifiche riconosciute");
        Check(YaesuCat.Classify("TX1;") == ProgramCommand.Transmit && YaesuCat.Classify("MX1;") == ProgramCommand.Transmit &&
              YaesuCat.Classify("TX0;") == ProgramCommand.Receive && YaesuCat.Classify("AC002;") == ProgramCommand.Tune &&
              new[] { "PS0;", "PS1;", "EX0311;", "MW001;", "KY0TEST;", "PB01;", "VX1;", "AM;", "TX2;", "FA;TX1;" }
                  .All(c => YaesuCat.Classify(c) == ProgramCommand.Blocked),
            "programmi: PTT protetto; spegnimento, menu, memorie, CW, voce e VOX bloccati");

        var worst = 0.0;
        for (var sample = -32000; sample <= 32000; sample += 97)
            worst = Math.Max(worst, Math.Abs(MuLaw.Decode(MuLaw.Encode((short)sample)) - sample) / Math.Max(256.0, Math.Abs(sample)));
        Check(worst < 0.07, "audio compresso e ricostruito");
        Check(new[] { "127.0.0.1", "10.8.0.2", "172.16.3.4", "192.168.1.5", "100.100.1.2", "::1", "::ffff:192.168.1.5", "fd00::1" }
                  .All(a => RemoteProtocol.IsPrivate(IPAddress.Parse(a))) &&
              !new[] { "8.8.8.8", "172.32.0.1", "100.128.0.1", "192.169.0.1", "2001:db8::1", "::ffff:1.2.3.4" }
                  .Any(a => RemoteProtocol.IsPrivate(IPAddress.Parse(a))), "accettate solo reti private e VPN");
    }

    private static async Task TestStationFt991()
    {
        Report.AppendLine("Stazione remota: accesso e FT-991A");
        var radio = new SimulatedFt991();
        var share = new YaesuShare("radio", "FT-991A", radio);
        var transmitBlocks = 0;
        share.TransmitAudio += _ => Interlocked.Increment(ref transmitBlocks);
        using var host = TestStation(share, new RotorShare("rotore", "Rotore", new SimulatedRotator()));
        host.Start();

        using (var wrong = new TestClient())
            Check((await Refusal(() => wrong.Connect(host, "radio", "password-sbagliata"))).Contains("errati"), "password errata respinta");
        host.AllowAddress = _ => false;
        using (var outsider = new TestClient())
            Check((await Refusal(() => outsider.Connect(host, "radio"))).Length > 0, "indirizzo non consentito respinto");
        host.AllowAddress = RemoteProtocol.IsPrivate;

        var list = await StationClient.ListAsync("127.0.0.1", host.Port, TestPassword);
        Check(list.Count == 2 && list[0] is { Id: "radio", Kind: DeviceKind.Ft991a } && list[1] is { Kind: DeviceKind.Rotator, Name: "Rotore" },
            "elenco degli apparati condivisi");
        using (var unknown = new TestClient())
            Check((await Refusal(() => unknown.Connect(host, "altro"))).Contains("non è condiviso"), "apparato inesistente rifiutato");

        var home = new TestClient();
        await home.Connect(host, "radio");
        await Until(() => home.Last is { RadioOnline: true, FrequencyA: > 0 }, 5000);
        Check(home.Last is { RadioOnline: true, FrequencyA: 14_200_000, Mode: '2' }, "stato della radio ricevuto dalla base");
        Check(radio.Received.Count > 0 && radio.Received[0] == "TX0;" && !radio.Transmitting, "all'avvio la radio viene messa in ricezione");

        using (var second = new TestClient())
            Check((await Refusal(() => second.Connect(host, "radio"))).Contains("già in uso"), "un apparato serve un collegamento alla volta");
        using (var rotor = new TestClient())
        {
            await rotor.Connect(host, "rotore");
            await Until(() => rotor.Last is { RotatorOnline: true }, 4000);
            Check(rotor.Last is { RotatorOnline: true }, "la stessa base usa insieme radio e rotore");
        }
        using (var other = new TestClient())
            Check((await Refusal(() => other.Connect(host, "rotore", baseId: "base-2"))).Length == 0,
                "una seconda stazione base può collegarsi (più utenti)");

        home.Client.Send("cat", YaesuCat.Frequency(7_074_000));
        home.Client.Send("cat", YaesuCat.Number("PC", 25));
        home.Client.Send("cat", "RA01;");
        await Until(() => home.Last is { FrequencyA: 7_074_000, Power: 25, Attenuator: true }, 4000);
        Check(home.Last is { FrequencyA: 7_074_000, Power: 25, Attenuator: true }, "frequenza, potenza e attenuatore cambiati dalla base");

        home.Client.Send("cat", "TX1;");
        await Task.Delay(500);
        Check(!radio.Transmitting && home.Last?.Notice.Contains("non consentito") == true, "il PTT non passa come comando generico");

        var read = await home.Client.CatRequestAsync("FA;");
        var mode = await home.Client.CatRequestAsync("MD0;");
        var written = await home.Client.CatRequestAsync("FA014074000;");
        var again = await home.Client.CatRequestAsync("FA;");
        Check(read == "FA007074000;" && mode == "MD02;" && written == "" && again == "FA014074000;",
            $"CAT di un programma passato alla radio ({read} {mode} {again})");
        var denied = new List<string?>();
        foreach (var command in new[] { "PS0;", "TX1;", "EX0311;" }) denied.Add(await home.Client.CatRequestAsync(command));
        Check(denied.All(r => r == "?;") && !radio.Transmitting && !radio.Received.Any(c => c is "PS0;" or "TX1;" or "EX0311;"),
            "la stazione rifiuta da sé spegnimento, PTT diretto e menu");

        share.SendAudio(new byte[640]);
        await Until(() => home.AudioBlocks > 0, 2000);
        Check(home.AudioBlocks > 0, "l'audio della radio arriva alla base");
        home.Client.SendAudio(new byte[640]);
        await Task.Delay(300);
        Check(transmitBlocks == 0, "in ricezione l'audio della base non va alla radio");

        Report.AppendLine("Stazione remota: protezioni della trasmissione");
        home.Client.Send("ptt", value: 1);
        await Until(() => radio.Transmitting && home.Last is { RemotePtt: true }, 2000);
        Check(radio.Transmitting, "PTT dalla base");
        home.Client.SendAudio(new byte[640]);
        await Until(() => transmitBlocks > 0, 2000);
        Check(transmitBlocks > 0, "in trasmissione l'audio della base va alla radio");
        await Task.Delay(2200);
        Check(radio.Transmitting, "la trasmissione resta attiva finché dalla base arrivano segnali");
        home.Client.Send("ptt", value: 0);
        await Until(() => !radio.Transmitting, 2000);
        Check(!radio.Transmitting, "ritorno in ricezione");

        home.Client.Send("ptt", value: 1);
        await Until(() => radio.Transmitting, 2000);
        var started = Environment.TickCount64;
        home.Client.Muted = true;
        await Until(() => !radio.Transmitting, 4000);
        Check(!radio.Transmitting && Environment.TickCount64 - started < 3000, "rete muta: ricezione entro pochi secondi");
        home.Client.Muted = false;
        await Task.Delay(400);

        home.Client.Send("ptt", value: 1);
        await Until(() => radio.Transmitting, 2000);
        started = Environment.TickCount64;
        home.Drop();
        await Until(() => !radio.Transmitting, 3000);
        Check(!radio.Transmitting && Environment.TickCount64 - started < 1200, "collegamento caduto: ricezione subito");

        home = new TestClient();
        await home.Connect(host, "radio", baseId: "base-2");
        await Until(() => home.Last is { RadioOnline: true }, 4000);
        Check(home.Last != null, "liberata la stazione, può entrare un'altra base");

        radio.Silent = true;
        await Until(() => home.Last is { RadioOnline: false }, 7000);
        Check(home.Last is { RadioOnline: false }, "radio assente segnalata");
        home.Client.Send("ptt", value: 1);
        await Task.Delay(500);
        Check(home.Last is { RemotePtt: false }, "con la radio assente non si trasmette");
        radio.Silent = false;
        await Until(() => home.Last is { RadioOnline: true }, 5000);
        Check(home.Last is { RadioOnline: true }, "la radio torna da sola");

        home.Client.Send("ptt", value: 1);
        await Until(() => radio.Transmitting, 2000);
        host.Dispose();
        Check(!radio.Transmitting, "chiudendo la stazione la radio torna in ricezione");
        home.Dispose();
    }

    private static async Task TestStationRotor()
    {
        Report.AppendLine("Stazione remota: rotore");
        var rotator = new SimulatedRotator { DegreesPerSecond = 60 };
        var share = new RotorShare("rotore", "Rotore", rotator);
        using var host = TestStation(share);
        host.Start();
        var home = new TestClient();
        await home.Connect(host, "rotore");
        await Until(() => home.Last is { RotatorOnline: true }, 4000);
        home.Client.Send("rot-goto", value: 90);
        await Until(() => home.Last is { Azimuth: 90, RotatorMoving: false }, 5000);
        Check(home.Last is { Azimuth: 90, RotatorMoving: false } && !rotator.IsMoving, "va alla direzione richiesta");

        home.Client.Send("rot-cw");
        await Hold(home.Client, 1500);
        var movingWhileHeld = rotator.IsMoving;
        await Task.Delay(1400);
        Check(movingWhileHeld && !rotator.IsMoving, "rotazione manuale: gira finché è premuto, poi si ferma da sola");

        home.Client.Send("rot-goto", value: 330);
        await Until(() => rotator.IsMoving, 2000);
        home.Client.Send("rot-stop");
        await Until(() => !rotator.IsMoving, 2000);
        Check(!rotator.IsMoving, "STOP rotore");

        home.Client.Send("rot-goto", value: 330);
        await Until(() => rotator.IsMoving, 2000);
        home.Drop();
        await Until(() => !rotator.IsMoving, 3000);
        Check(!rotator.IsMoving, "collegamento caduto: il rotore si ferma");

        home = new TestClient();
        await home.Connect(host, "rotore");
        await Until(() => home.Last is { RotatorOnline: true }, 4000);
        rotator.Stuck = true;
        share.Controller.StallMilliseconds = 1200;
        var stops = rotator.Received.Count(c => c == "S");
        home.Client.Send("rot-goto", value: 300);
        await Until(() => home.Last?.Notice.Contains("non si muove") == true, 6000);
        Check(home.Last?.Notice.Contains("non si muove") == true && rotator.Received.Count(c => c == "S") > stops, "motore bloccato: STOP e avviso");
        rotator.Stuck = false;
        Check(rotator.Received.All(c => c is "S" or "R" or "L" || c.Length == 4 && c[0] == 'M'),
            "al rotore arrivano solo i comandi C, M, R, L, S");
        home.Dispose();
    }

    private static async Task TestStationLimits()
    {
        Report.AppendLine("Stazione remota: limiti");
        var limited = new SimulatedFt991();
        using (var shortHost = TestStation(new YaesuShare("r", "FT-991A", limited, transmitTimeoutSeconds: 1)))
        {
            shortHost.Start();
            using var home = new TestClient();
            await home.Connect(shortHost, "r");
            await Until(() => home.Last is { RadioOnline: true }, 4000);
            home.Client.Send("ptt", value: 1);
            await Until(() => limited.Transmitting, 2000);
            var wasTransmitting = limited.Transmitting;
            await Until(() => !limited.Transmitting, 3000);
            Check(wasTransmitting && !limited.Transmitting, "tempo massimo di trasmissione");
        }

        var forbidden = new SimulatedFt991();
        using (var listenOnly = TestStation(new YaesuShare("r", "FT-991A", forbidden, allowTransmit: false)))
        {
            listenOnly.Start();
            using var home = new TestClient();
            await home.Connect(listenOnly, "r");
            await Until(() => home.Last is { RadioOnline: true }, 4000);
            home.Client.Send("ptt", value: 1);
            home.Client.Send("tune");
            await Task.Delay(600);
            Check(!forbidden.Transmitting && !forbidden.Received.Contains("TX1;") && !forbidden.Received.Contains(YaesuCat.StartTune),
                "trasmissione disattivata: né PTT né accordatore");
        }

        var stranger = new SimulatedFt991 { Identity = "0000" };
        using (var wrongRadio = TestStation(new YaesuShare("r", "FT-991A", stranger)))
        {
            wrongRadio.Start();
            using var home = new TestClient();
            await home.Connect(wrongRadio, "r");
            await Task.Delay(1500);
            home.Client.Send("ptt", value: 1);
            home.Client.Send("cat", YaesuCat.Frequency(7_000_000));
            var reply = await home.Client.CatRequestAsync("FA;");
            await Task.Delay(600);
            Check(reply == null && !stranger.Transmitting && !stranger.Received.Any(c => c == "TX1;" || c.StartsWith("FA", StringComparison.Ordinal)),
                "apparato diverso dalla FT-991A: nessun comando");
        }

        var shortPassword = false;
        try { _ = new StationHost(new StationOptions { Shares = Array.Empty<StationShare>(), Password = "breve" }); }
        catch (ArgumentException) { shortPassword = true; }
        Check(shortPassword, "password troppo corta non accettata");

        using var local = LocalStationLink.Open(new RotorShare("locale", "Rotore", new SimulatedRotator()));
        await local.Ready;
        Check(!local.Host.AllowAddress(IPAddress.Parse("192.168.1.5")) && local.Host.AllowAddress(IPAddress.Loopback),
            "la stazione interna accetta solo questo computer");
    }

    private static async Task TestStationIcom(Dispatcher dispatcher)
    {
        Report.AppendLine("Stazione remota: radio Icom via USB");
        var profile = RadioProfile.Ic7300Original();
        var radio = new RecordingRadio(profile);
        var share = new IcomShare("icom", DeviceKind.Ic7300, "IC-7300", 0x94, () => radio);
        using var host = TestStation(share);
        host.Start();

        var app = new AppSettings { BaseId = "base-1" };
        var settings = new RadioSettings
        {
            Port = RadioViewModel.RemotePort, StationHost = "127.0.0.1", StationPort = host.Port, StationSecret = Secrets.Protect(TestPassword),
        };
        using (var model = new RadioViewModel(profile, settings, app, dispatcher) { AudioEnabled = false })
        {
            model.Confirm = (_, _) => true;
            var lines = 0;
            model.ScopeLineArrived += _ => lines++;
            model.Connect();
            await Until(() => model.LinkState == LinkState.Online, 8000);
            Check(model.LinkState == LinkState.Online && model.BadgeText == "IN RETE" && settings.StationDevice == "icom" && settings.Address == 0x94,
                "scheda Icom collegata tramite la stazione, trovando da sé l'apparato e l'indirizzo (" + model.Status + ")");
            var menuRead = await Until(() => model.AudioMenuStatus.Contains("per l'audio USB", StringComparison.Ordinal), 8000);
            Check(model.HasAudioMenu && menuRead && model.AudioMenuStatus.Contains("DATA MOD = MIC", StringComparison.Ordinal),
                "tramite la stazione controlla il menu audio della radio e avvisa se DATA MOD non è USB (" + model.AudioMenuStatus + ")");
            await Until(() => lines > 3, 5000);
            Check(lines > 3, "il waterfall arriva attraverso la stazione");
            var versionShown = await Until(() => model.Station.RemoteVersion == Common.AppInfo.Version, 3000);
            Check(versionShown && model.Station.VersionText.Contains(Common.AppInfo.Version, StringComparison.Ordinal) && !model.Station.VersionDiffers,
                "scheda Icom: la versione del programma della stazione è visibile");
            model.Tune(7_030_000);
            await Until(() => radio.Got(b => b is [0x05, ..]), 2000);
            await Task.Delay(1500);
            Check(model.Frequency == 7_030_000, "sintonia attraverso la stazione");
            await model.ReadRadioMemoriesAsync();
            Check(model.RadioMemories.Count(r => r.HasData) >= 4, "memorie della radio lette attraverso la stazione");

            // Una porta CAT sulla base funziona anche con la radio remota.
            var program = new ProgramPort();
            model.DriverInstalled = () => false;
            model.CatTransportFactory = _ => program;
            model.CatPorts[0].ChoiceKey = CatPortViewModel.AppKeyPrefix + "COM77";
            model.CatPorts[0].IsEnabled = true;
            await Until(() => model.CatPorts[0].IsActive, 2000);
            var identity = await program.Reply(0x19, 0x00);
            var frequency = await program.Reply(0x03);
            Check(identity is [0x19, 0x00, 0x94] && frequency.Length == 6 && CivBcd.DecodeFrequency(frequency.AsSpan(1)) == 7_030_000,
                "porta CAT per un programma con la radio remota");
            var keyed = await program.Reply(0x1C, 0x00, 0x01);
            await Until(() => radio.Keyed, 2000);
            var onAir = radio.Keyed && model.IsTransmitting;
            await program.Reply(0x1C, 0x00, 0x00);
            await Until(() => !radio.Keyed, 2000);
            Check(keyed is [0xFB] && onAir && !radio.Keyed, "PTT del programma, dalla base alla radio remota");

            model.SetTransmit(true);
            await Until(() => radio.Keyed, 2000);
            onAir = radio.Keyed;
            await Task.Delay(2200);
            var still = radio.Keyed;
            model.RemoteLink!.Mute();
            var started = Environment.TickCount64;
            await Until(() => !radio.Keyed, 4000);
            Check(onAir && still && !radio.Keyed && Environment.TickCount64 - started < 3000,
                "rete muta: la stazione riporta la radio in ricezione");
            await Until(() => !model.IsTransmitting, 3000);
            Check(!model.IsTransmitting, "anche la scheda sa che non si trasmette più");
            model.Disconnect();
        }
        await Until(() => share.Session == null, 3000);

        var home = new TestClient();
        await home.Connect(host, "icom");
        byte[] Command(params byte[] body) => CivFrame.Build(0x94, 0xF4, body);
        home.Client.SendSerial(Command(0x1C, 0x00, 0x01));
        await Until(() => radio.Keyed, 2000);
        var keyedBefore = radio.Keyed;
        var dropped = Environment.TickCount64;
        home.Drop();
        await Until(() => !radio.Keyed, 3000);
        Check(keyedBefore && !radio.Keyed && Environment.TickCount64 - dropped < 1200, "collegamento caduto in trasmissione: ricezione subito");

        home = new TestClient();
        await home.Connect(host, "icom");
        home.Client.SendSerial(Command(0x16, 0x46, 0x01));
        await Until(() => home.Frames.Any(f => f.IsNg), 2000);
        Check(home.Frames.Any(f => f.IsNg) && !radio.Got(b => b is [0x16, 0x46, 0x01]), "il VOX non si accende da remoto");
        home.Client.SendSerial(RadioViewModel.PowerOnBytes(115200, 0x94));
        await Until(() => radio.LongestWake > 100, 2000);
        Check(radio.LongestWake >= 180, $"la sequenza di accensione arriva intera ({radio.LongestWake} FE)");
        home.Client.SendSerial(Command(0x17, 0x43, 0x51));
        await Until(() => radio.Got(b => b is [0x17, 0x43, 0x51]), 2000);
        home.Drop();
        await Until(() => radio.Got(b => b is [0x17, 0xFF]) && radio.Got(b => b is [0x28, 0x00, 0x00]), 3000);
        Check(radio.Got(b => b is [0x17, 0xFF]) && radio.Got(b => b is [0x28, 0x00, 0x00]), "collegamento caduto: si fermano CW e messaggi vocali");
        Check(home.Frames.All(f => f.To != IcomShare.GuardAddress && f.From != IcomShare.GuardAddress),
            "le risposte ai comandi della stazione non arrivano alla base");

        var silent = new RecordingRadio(profile);
        using var quiet = TestStation(new IcomShare("q", DeviceKind.Ic7300, "IC-7300", 0x94, () => silent, allowTransmit: false));
        quiet.Start();
        using var listener = new TestClient();
        await listener.Connect(quiet, "q");
        listener.Client.SendSerial(Command(0x1C, 0x00, 0x01));
        listener.Client.SendSerial(Command(0x1C, 0x01, 0x02));
        await Until(() => listener.Frames.Count(f => f.IsNg) >= 2, 2000);
        Check(listener.Frames.Count(f => f.IsNg) >= 2 && !silent.Got(b => b is [0x1C, 0x00, 0x01]) && !silent.Got(b => b is [0x1C, 0x01, 0x02]),
            "radio condivisa in solo ascolto: né PTT né accordatore");
    }

    private static async Task TestStationAntenna(Dispatcher dispatcher)
    {
        Report.AppendLine("Stazione remota: antenna Ultrabeam");
        using var host = TestStation(new AntennaShare("antenna", "Antenna", () => new Antenna.SimulatedUltrabeam()));
        host.Start();
        var settings = new AntennaSettings
        {
            Port = AntennaViewModel.RemotePort, Radio = "", StationHost = "127.0.0.1", StationPort = host.Port,
            StationSecret = Secrets.Protect(TestPassword),
        };
        using var model = new AntennaViewModel(settings, dispatcher, () => Array.Empty<AntennaRadio>());
        model.Connect();
        await Until(() => model.IsLinked, 8000);
        Check(model.IsLinked && settings.StationDevice == "" && model.ComPorts.Any() == false, "centralina collegata tramite la stazione");
        var antennaVersion = await Until(() => model.Station.RemoteVersion == Common.AppInfo.Version, 3000);
        Check(antennaVersion && model.Station.VersionText.Length > 0, "scheda Antenna: la versione del programma della stazione è visibile");
        await model.SelectBandAsync(14200);
        await Until(() => model.Status is { FrequencyKHz: 14200, Moving: false }, 8000);
        Check(model.Status is { FrequencyKHz: 14200 } && !model.Events.Any(e => e.Contains("non ha confermato")),
            "comando alla centralina confermato anche attraverso la stazione");
        model.Disconnect();
        await Until(() => host.ClientAddress == null, 3000);
        Check(!model.IsOpen && host.ClientAddress == null && model.Station.VersionText == "", "antenna scollegata, e la versione della stazione non si vede più");
    }

    private static async Task TestYaesuTab(Dispatcher dispatcher)
    {
        Report.AppendLine("Scheda FT-991A (simulata)");
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        device.Yaesu!.Link = LinkKind.Demo;
        using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false };
        await model.ConnectAsync();
        await Until(() => model.FrequencyText == "14.200.000", 5000);
        Check(model.IsConnected && model.BadgeText == "DEMO" && model.FrequencyText == "14.200.000" && model.ModeBadge == "USB", "collegata e aggiornata");
        model.TransmitBlock = () => "antenna in movimento";
        model.SetTransmit(true);
        model.TuneCommand.Execute(null);
        await Task.Delay(600);
        Check(!model.IsPttOn && !model.IsTransmitting && model.Status == "antenna in movimento", "con l'antenna in movimento non si trasmette");
        model.TransmitBlock = () => null;
        model.AddMemoryCommand.Execute(null);
        model.TuneSteps(3);
        await Task.Delay(1700);
        Check(model.Frequency == 14_200_300, "sintonia a passi");
        model.AddMemoryCommand.Execute(null);
        model.SelectedMemory = model.Memories[^1];
        var movedUp = model.MovePcMemory(model.SelectedMemory, MemoryMove.Up);
        Check(movedUp && model.Memories.Count >= 2 && model.Memories[^2].FrequencyHz == 14_200_300, "memorie riordinate");
        model.Recall(model.Memories[^1]);
        await Task.Delay(1700);
        Check(model.Frequency == 14_200_000, "memoria richiamata");
        model.SetTransmit(true);
        await Task.Delay(900);
        var onAir = model.IsPttOn && model.IsTransmitting;
        model.StopAll();
        await Task.Delay(900);
        Check(onAir && !model.IsPttOn && !model.IsTransmitting, "PTT e STOP dalla scheda");

        Report.AppendLine("Porte CAT della FT-991A (programma Yaesu finto)");
        var program = new TextPort();
        model.Cat.DriverInstalled = () => false;
        model.Cat.CatTransportFactory = _ => program;
        model.Cat.CatPorts[0].ChoiceKey = CatPortViewModel.AppKeyPrefix + "COM78";
        model.Cat.CatPorts[0].IsEnabled = true;
        await Until(() => model.Cat.CatPorts[0].IsActive, 2000);
        var id = await program.Ask("ID;");
        var read = await program.Ask("fa;\r\n");
        Check(id == "ID0670;" && read == "FA014200000;", $"il programma legge identificativo e frequenza ({id} {read})");
        var silent = await program.Ask("FA014074000;", false);
        await Until(() => model.Frequency == 14_074_000, 3000);
        Check(silent == "" && model.Frequency == 14_074_000 && await program.Ask("FA;") == "FA014074000;", "il programma cambia frequenza e la scheda la segue");
        var info = await program.Ask("AI;");
        var refused = await program.Ask("PS0;");
        Check(info == "AI0;" && refused == "?;", "notifiche automatiche spente; spegnimento rifiutato");
        await program.Ask("TX1;", false);
        await Until(() => model.IsPttOn && model.IsTransmitting, 3000);
        var keyed = model.IsPttOn && model.Cat.PttOwner != null;
        await program.Ask("TX0;", false);
        await Until(() => !model.IsTransmitting, 3000);
        Check(keyed && !model.IsTransmitting, "PTT dal programma e ritorno in ricezione");
        await program.Ask("TX1;", false);
        await Until(() => model.IsPttOn, 2000);
        model.StopAll();
        await Task.Delay(700);
        var again = await program.Ask("TX1;");
        Check(model.Cat.IsCatPttSuspended && again == "?;" && !model.IsPttOn, "STOP TX sospende il PTT del programma");
        model.Cat.ResumeCatPttCommand.Execute(null);
        model.TransmitBlock = () => "antenna in movimento";
        var blocked = await program.Ask("TX1;");
        model.TransmitBlock = () => null;
        model.Cat.CatAllowPtt = false;
        var denied = await program.Ask("TX1;");
        Check(blocked == "?;" && denied == "?;" && !model.IsPttOn, "PTT del programma negato con antenna in movimento o PTT dei programmi spento");
        model.Cat.CatAllowPtt = true;
        await program.Ask("TX1;", false);
        await Until(() => model.IsPttOn, 2000);
        var before = model.IsPttOn;
        model.Cat.CatPorts[0].IsEnabled = false;
        await Until(() => !model.IsTransmitting, 3000);
        Check(before && !model.IsTransmitting, "spegnendo la porta che trasmetteva si torna in ricezione");
        model.Disconnect();
        Check(!model.IsOpen && model.FrequencyText == "—" && model.BadgeText == "SCOLLEGATA", "scollegata");
    }

    private static async Task TestRotorTab(Dispatcher dispatcher)
    {
        Report.AppendLine("Scheda Rotore (simulato) e parcheggio");
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        Check(device.Rotor!.ComBaud == 9600 && device.Rotor.Link == LinkKind.Com, "rotore nuovo: porta COM a 9600");
        device.Rotor.Link = LinkKind.Demo;
        using var model = new RotatorViewModel(device, settings, dispatcher);
        await model.ConnectAsync();
        await Until(() => model.RotatorReady, 5000);
        Check(model.RotatorReady && model.AzimuthText == "45°" && model.BadgeText == "DEMO", "collegato");
        model.GoTo(60);
        await Until(() => model.AzimuthText == "60°", 6000);
        Check(model.AzimuthText == "60°", "va alla direzione scelta");
        model.StartRotate(true);
        await Task.Delay(1200);
        var moving = model.IsMoving;
        model.EndRotate();
        await Until(() => !model.IsMoving, 2000);
        Check(moving && !model.IsMoving, "gira solo finché è premuto");

        model.Park();
        await Task.Delay(500);
        Check(!model.IsMoving && model.Status.Contains("Imposta prima", StringComparison.Ordinal) && double.IsNaN(model.ParkPosition),
            "senza posizione di parcheggio non si muove nulla");
        model.ParkText = "500";
        model.SetParkCommand.Execute(null);
        var refused = device.Rotor.ParkDegrees == null;
        model.ParkText = "40°";
        model.SetParkCommand.Execute(null);
        Check(refused && device.Rotor.ParkDegrees == 40 && model.ParkButtonText == "Parcheggia  (40°)" && model.ParkPosition == 40,
            "posizione di parcheggio impostata e controllata");
        await Task.Delay(600);
        var stayed = !model.IsMoving;
        model.ParkCommand.Execute(null);
        await Until(() => model.AzimuthText == "40°", 10000);
        Check(stayed && model.AzimuthText == "40°", "«Parcheggia» porta l'antenna lì, solo quando lo premi");
        model.GoTo(48);
        await Until(() => model.AzimuthText == "48°", 6000);
        model.ParkHereCommand.Execute(null);
        Check(device.Rotor.ParkDegrees == 48, "«Usa la direzione attuale»");
        model.Disconnect();
        Check(!model.IsOpen && model.AzimuthText == "—" && model.BadgeText == "SCOLLEGATO", "scollegato");
    }

    /// <summary>La stazione base con più apparati della stessa stazione remota, aggiunti dal suo elenco.</summary>
    private static async Task TestBaseWithStation(Dispatcher dispatcher)
    {
        Report.AppendLine("Stazione base con più apparati remoti");
        var radio = new SimulatedFt991();
        var rotator = new SimulatedRotator { DegreesPerSecond = 40 };
        var icomSim = new RecordingRadio(RadioProfile.Ic9700());
        using var host = TestStation(new YaesuShare("ft", "FT del sito", radio), new RotorShare("rot", "Torre", rotator),
            new IcomShare("vhf", DeviceKind.Ic9700, "VHF remota", 0xA2, () => icomSim),
            new AntennaShare("ant", "Ultrabeam sito", () => new Antenna.SimulatedUltrabeam()));
        host.Start();

        var settings = new AppSettings { Devices = new() };
        using var model = new MainViewModel(settings, dispatcher);
        var shared = await StationClient.ListAsync("127.0.0.1", host.Port, TestPassword);
        foreach (var item in shared) model.AddRemote(item, "127.0.0.1", host.Port, TestPassword);
        var yaesu = model.Devices.OfType<YaesuViewModel>().Single();
        var rotor = model.Devices.OfType<RotatorViewModel>().Single();
        var vhf = model.Radios.Single();
        var antenna = model.Antennas.Single();
        foreach (var tab in new object[] { yaesu, vhf })
        {
            if (tab is YaesuViewModel y) y.AudioEnabled = false;
            if (tab is RadioViewModel r) r.AudioEnabled = false;
        }
        antenna.Connect();
        await Until(() => yaesu.IsOnline && rotor.RotatorReady && vhf.LinkState == LinkState.Online && antenna.IsLinked, 12000);
        Check(string.Join("|", model.Devices.Select(d => d.TabName)) == "FT del sito|Torre|VHF remota|Ultrabeam sito" &&
              yaesu.IsOnline && rotor.RotatorReady && vhf.LinkState == LinkState.Online && antenna.IsLinked,
            $"quattro apparati remoti aggiunti dall'elenco e collegati insieme ({vhf.Status} | {yaesu.Status} | {rotor.Status})");
        Check(shared.All(s => model.UsesRemote("127.0.0.1", s.Id)) && !model.UsesRemote("10.0.0.1", "ft") &&
              settings.Devices!.All(d => !(d.Radio?.StationSecret ?? d.Yaesu?.Secret ?? d.Rotor?.Secret ?? d.Antenna!.StationSecret).Contains(TestPassword)),
            "la base ricorda quali apparati usa; la password è protetta");

        yaesu.SetTransmit(true);
        vhf.SetTransmit(true);
        rotor.GoTo(300);
        await Until(() => radio.Transmitting && icomSim.Keyed && rotator.IsMoving, 4000);
        var busy = radio.Transmitting && icomSim.Keyed && rotator.IsMoving;
        model.StopAll();
        await Until(() => !radio.Transmitting && !icomSim.Keyed && !rotator.IsMoving, 3000);
        Check(busy && !radio.Transmitting && !icomSim.Keyed && !rotator.IsMoving, "STOP TX ferma insieme le due radio e il rotore");

        yaesu.SetTransmit(true);
        await Until(() => radio.Transmitting, 3000);
        model.Remove(yaesu);
        await Until(() => !radio.Transmitting, 2000);
        await Task.Delay(500);
        Check(!radio.Transmitting && rotor.RotatorReady && vhf.LinkState == LinkState.Online,
            "togliendo una scheda in trasmissione, la sua radio torna in ricezione e gli altri restano collegati");
        rotor.GoTo(200);
        await Until(() => rotator.IsMoving, 2000);
        model.Dispose();
        await Until(() => !rotator.IsMoving && host.ClientAddress == null, 3000);
        Check(!rotator.IsMoving && host.ClientAddress == null, "chiudendo la base, il rotore si ferma e la stazione è libera");
    }

    private static async Task TestStationWindowModel(Dispatcher dispatcher)
    {
        Report.AppendLine("Configurazione della stazione remota");
        var old = new StationSettings
        {
            CatPort = "COM5", CatBaud = 9600, RadioInput = "ingresso", ToRadioLevel = 70, RotatorPort = "COM6", RotatorBaud = 9600,
            AllowTransmit = false, TcpPort = 7400,
        };
        DeviceCatalog.MigrateStation(old);
        Check(old.Devices is [{ Kind: DeviceKind.Ft991a, Port: "COM5", Baud: 9600, AudioInput: "ingresso", ToRadioLevel: 70, AllowTransmit: false },
                  { Kind: DeviceKind.Rotator, Port: "COM6", Baud: 9600 }] && old.CatPort == null && old.TcpPort == 7400,
            "le impostazioni della stazione precedente diventano l'elenco degli apparati");

        var settings = new StationSettings();
        using var station = new StationViewModel(settings, dispatcher) { AudioEnabled = false };
        station.Start();
        Check(!station.IsRunning && station.Message.Contains("password", StringComparison.Ordinal), "senza password non parte");
        station.SetPassword(TestPassword);
        station.Start();
        Check(!station.IsRunning && station.Message.Contains("almeno un apparato", StringComparison.Ordinal), "senza apparati non parte");
        var first = station.Add(DeviceKind.Ic7300);
        var second = station.Add(DeviceKind.Ic7300);
        Check(first.Name == "IC-7300" && second.Name == "IC-7300 2" && first.Settings.CivAddress == 0x94 && first.Baud == 115200,
            "due apparati uguali, con nomi diversi e valori del modello");
        first.Settings.Port = "COM41";
        second.Settings.Port = "com41";
        station.Start();
        Check(!station.IsRunning && station.Message.Contains("ogni apparato ha la sua porta", StringComparison.Ordinal), "una porta COM per due apparati: rifiutata");
        first.Settings.Port = SharedDeviceViewModel.Simulated;
        second.Settings.Port = "";
        station.Start();
        Check(!station.IsRunning && station.Message.Contains("scegli la porta", StringComparison.Ordinal), "apparato senza porta: rifiutato");
        second.Settings.Port = SharedDeviceViewModel.Simulated;
        station.Add(DeviceKind.Rotator).Settings.Port = SharedDeviceViewModel.Simulated;
        station.Add(DeviceKind.Ultrabeam).Settings.Port = SharedDeviceViewModel.Simulated;
        settings.TcpPort = 0;
        station.Start();
        Check(station.IsRunning, "stazione con quattro apparati simulati avviata (" + station.Message + ")");
        var list = await StationClient.ListAsync("127.0.0.1", station.Host!.Port, TestPassword);
        using var home = new TestClient();
        await home.Connect(station.Host, first.Settings.Id);
        await Until(() => first.InUse, 2000);
        await Task.Delay(600);
        Check(list.Count == 4 && first.InUse && !second.InUse && home.Frames.Count == 0 && home.Last != null, "la finestra mostra quale apparato è in uso");
        station.Stop();
        Check(!station.IsRunning && first.StateText == "Fermo", "stazione fermata");
    }

    private static void TestAppMode()
    {
        Report.AppendLine("Stazione base o remota");
        var previous = Store.FolderOverride;
        var folder = Path.Combine(previous!, "modo");
        Directory.CreateDirectory(folder);
        Store.FolderOverride = folder;
        Store.ReadOnly = false;
        try
        {
            var fresh = AppMode.Decide(Array.Empty<string>());
            File.WriteAllText(Path.Combine(folder, "stazione.json"), "{}");
            var wasStation = AppMode.Decide(Array.Empty<string>());
            File.WriteAllText(Path.Combine(folder, "impostazioni.json"), "{}");
            var wasBase = AppMode.Decide(Array.Empty<string>());
            Check(fresh == null && wasStation == AppMode.Station && wasBase == AppMode.Base,
                "al primo avvio si chiede; chi usava già il programma resta com'era");
            AppMode.Remember(AppMode.Station);
            Check(AppMode.Decide(Array.Empty<string>()) == AppMode.Station && AppMode.Decide(new[] { "--base" }) == AppMode.Base &&
                  AppMode.Decide(new[] { "--stazione" }) == AppMode.Station, "la scelta resta salvata; i collegamenti del menu Start la forzano");
        }
        finally
        {
            Store.ReadOnly = true;
            Store.FolderOverride = previous;
        }
    }
}
