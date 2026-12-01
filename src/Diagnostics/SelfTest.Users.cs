using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using DualRigControl.Antenna;
using DualRigControl.Civ;
using DualRigControl.Remote;
using DualRigControl.Sim;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove di più utenti sulla stessa stazione, con accesso completo o in sola ricezione.</summary>
public static partial class SelfTest
{
    // ---------- Un operatore finto, per le prove che parlano direttamente con un apparato ----------

    private static readonly ConditionalWeakTable<StationShare, ShareSession> TestOperators = new();

    private static ShareSession OperatorJoins(StationShare share)
    {
        if (TestOperators.TryGetValue(share, out var present) && share.Sessions.Contains(present)) return present;
        var session = new ShareSession
        {
            Client = new TcpClient(), Sender = new FrameSender(Stream.Null, () => { }), BaseId = "prova", Address = "prova",
        };
        share.Join(session);
        TestOperators.AddOrUpdate(share, session);
        return session;
    }

    private static void OperatorLeaves(StationShare share)
    {
        if (TestOperators.TryGetValue(share, out var session)) share.Leave(session);
    }

    private static void FromOperator(StationShare share, FrameType type, byte[] body) => share.Receive(OperatorJoins(share), type, body);

    private const string ListenerPassword = "ascolto-prova-123";
    private const string SecondPassword = "seconda-prova-456";

    private static StationHost UsersStation(params StationShare[] shares) => new(new StationOptions
    {
        Shares = shares, Port = 0,
        Users = new[]
        {
            new StationAccount("operatore", TestPassword, true), new StationAccount("Anna", SecondPassword, true),
            new StationAccount("ascolto", ListenerPassword, false),
        },
    });

    private static async Task<TestClient> Join(StationHost host, string device, string user, string password, string baseId)
    {
        var client = new TestClient();
        await client.Client.ConnectAsync("127.0.0.1", host.Port, password, device, baseId, user);
        return client;
    }

    private static async Task TestStationUsers()
    {
        Report.AppendLine("Stazione remota: più utenti e livelli di accesso");
        Check(StationAccessRules.IsCivRead(new byte[] { 0x03 }) && StationAccessRules.IsCivRead(new byte[] { 0x14, 0x0A }) &&
              StationAccessRules.IsCivRead(new byte[] { 0x1C, 0x00 }) && !StationAccessRules.IsCivRead(new byte[] { 0x1C, 0x00, 0x01 }) &&
              !StationAccessRules.IsCivRead(new byte[] { 0x14, 0x0A, 0x01, 0x28 }) &&
              !new byte[][]
              {
                  new byte[] { 0x1C, 0x00, 0x01 }, new byte[] { 0x1C, 0x01, 0x02 }, new byte[] { 0x17, 0x43 }, new byte[] { 0x28, 0x00, 0x01 },
                  new byte[] { 0x14, 0x0A, 0x01, 0x28 }, new byte[] { 0x14, 0x0B, 0x00, 0x50 }, new byte[] { 0x16, 0x46, 0x01 },
                  new byte[] { 0x16, 0x47, 0x01 }, new byte[] { 0x18, 0x00 }, new byte[] { 0x1A, 0x05, 0x00, 0x32, 0x00 },
                  new byte[] { 0x09 }, new byte[] { 0x0B }, new byte[] { 0x0F, 0x01 }, new byte[] { 0x21, 0x02, 0x01 },
                  new byte[] { 0x1B, 0x00, 0x00, 0x08, 0x85 },
              }.Any(StationAccessRules.IsCivTuning) &&
              StationAccessRules.IsCivTuning(new byte[] { 0x05, 0, 0x40, 0x07, 0x14, 0 }) &&
              StationAccessRules.IsCivTuning(new byte[] { 0x14, 0x01, 0x01, 0x28 }),
            "sola ricezione Icom: letture e sintonia sì; PTT, accordatore, CW, voce, potenza, VOX, menu e memorie no");
        Check(new[] { "FA014074000;", "MD02;", "AG0100;", "SH0010;", "VM;", "RC;" }.All(StationAccessRules.IsFt991Tuning) &&
              !new[]
              {
                  "TX1;", "PC100;", "MG050;", "VX1;", "BI1;", "KY6;", "PB01;", "EX1061;", "PS0;", "AC002;", "ST1;", "FT3;", "QI;",
                  "MW001;", "KM1X;", "CT01;", "OS01;", "FA014074000;TX1;",
              }.Any(StationAccessRules.IsFt991Tuning),
            "sola ricezione FT-991A: solo la sintonia");

        var radio = new SimulatedFt991();
        var yaesu = new YaesuShare("radio", "FT-991A", radio);
        using var host = UsersStation(yaesu, new RotorShare("rotore", "Rotore", new SimulatedRotator()));
        host.Start();

        var wrongUser = await Refusal(() => Join(host, "radio", "sconosciuto", TestPassword, "x"));
        var wrongPassword = await Refusal(() => Join(host, "radio", "Anna", TestPassword, "x"));
        Check(wrongUser.Contains("errati") && wrongPassword == wrongUser, "utente o password errati: stessa risposta");

        // In sola ricezione e da soli: si può sintonizzare, non trasmettere.
        using var listener = await Join(host, "radio", "ascolto", ListenerPassword, "base-ascolto");
        await Until(() => listener.Last is { RadioOnline: true, Role: "tune" }, 5000);
        listener.Client.Send("cat", "FA007074000;");
        var tuned = await Until(() => listener.Last is { FrequencyA: 7_074_000 }, 4000);
        listener.Client.Send("ptt", value: 1);
        listener.Client.Send("cat", "PC100;");
        listener.Client.Send("power", value: 0);
        var cat = await listener.Client.CatRequestAsync("PC005;");
        await Task.Delay(700);
        Check(tuned && !radio.Transmitting && !radio.PoweredOff && cat == "?;" && listener.Last is { Power: not 100 } &&
              listener.Last.Notice.Contains("sola ricezione", StringComparison.Ordinal),
            "sola ricezione senza operatore: sintonizza, ma niente PTT, potenza o spegnimento");

        var first = await Join(host, "radio", "operatore", TestPassword, "base-1");
        var taken = await Until(() => first.Last is { Role: "operator" } && listener.Last is { Role: "listen" }, 4000);
        var announced = listener.Last?.Notice.Contains("ha il comando operatore", StringComparison.Ordinal) == true;
        listener.Client.Send("cat", "FA003500000;");
        await Task.Delay(700);
        Check(taken && announced && first.Last is { FrequencyA: 7_074_000 } &&
              listener.Last!.Notice.Contains("rifiutato", StringComparison.Ordinal),
            "arriva un operatore: prende il comando e chi è in sola ricezione ascolta soltanto");

        using var anna = await Join(host, "radio", "Anna", SecondPassword, "base-2");
        await Until(() => anna.Last is { Role: "listen" }, 4000);
        listener.AudioBlocks = anna.AudioBlocks = first.AudioBlocks = 0;
        yaesu.SendAudio(new byte[640]);
        var heard = await Until(() => listener.AudioBlocks > 0 && anna.AudioBlocks > 0 && first.AudioBlocks > 0, 2000);
        anna.Client.Send("ptt", value: 1);
        await Task.Delay(600);
        var secondBlocked = !radio.Transmitting && anna.Last!.Notice.Contains("operatore", StringComparison.Ordinal);
        first.Client.Send("ptt", value: 1);
        var onAir = await Until(() => radio.Transmitting, 3000);
        listener.Client.Send("stop-all");
        await Task.Delay(500);
        var stillOnAir = radio.Transmitting;
        anna.Client.Send("stop-all");
        var stopped = await Until(() => !radio.Transmitting, 3000);
        Check(heard && secondBlocked && onAir && stillOnAir && stopped,
            "tutti ascoltano; trasmette solo chi ha il comando; STOP vale per ogni accesso completo, non per la sola ricezione");

        first.Client.Send("ptt", value: 1);
        await Until(() => radio.Transmitting, 3000);
        // Chi ascolta se ne va: la trasmissione dell'operatore non si interrompe.
        var guest = await Join(host, "radio", "ascolto", ListenerPassword, "base-3");
        guest.Dispose();
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(150);
        }
        var undisturbed = radio.Transmitting;
        first.Dispose();
        var released = await Until(() => !radio.Transmitting, 3000);
        var promoted = await Until(() => anna.Last is { Role: "operator" }, 4000);
        Check(undisturbed && released && promoted && anna.Last!.Notice.Contains("hai il comando", StringComparison.Ordinal),
            "quando l'operatore esce si torna in ricezione e il comando passa al secondo con accesso completo");

        var extra = new List<TestClient>();
        try
        {
            for (var i = 4; i <= 6; i++) extra.Add(await Join(host, "rotore", "ascolto", ListenerPassword, "base-" + i));
            var tooMany = await Refusal(() => Join(host, "rotore", "ascolto", ListenerPassword, "base-7"));
            Check(host.Connected.Count == StationHost.MaximumBases && tooMany.Contains("utenti collegati", StringComparison.Ordinal),
                $"al massimo {StationHost.MaximumBases} stazioni base insieme");
            await Until(() => extra[0].Last is { RotatorOnline: true }, 4000);
            var before = extra[0].Last?.Azimuth ?? -1;
            extra[0].Client.Send("rot-goto", value: 200);
            await Task.Delay(900);
            Check(extra[0].Last is { Role: "listen", RotatorMoving: false } && extra[0].Last!.Azimuth == before &&
                  extra[0].Last!.Notice.Contains("sola ricezione", StringComparison.Ordinal),
                "in sola ricezione il rotore non si muove");
        }
        finally
        {
            foreach (var client in extra) client.Dispose();
        }
        await TestStationUsersIcomAndAntenna();
        await TestTwoBasePrograms(RadioProfile.Ic7300Original(), DeviceKind.Ic7300);
        await TestTwoBasePrograms(RadioProfile.Ic7300(), DeviceKind.Ic7300Mk2);
        await TestTwoBasePrograms(RadioProfile.Ic9700(), DeviceKind.Ic9700);
        TestStationUserSettings();
    }

    /// <summary>Due programmi base veri (scheda Icom) sulla stessa radio: uno opera, l'altro ascolta.</summary>
    private static async Task TestTwoBasePrograms(RadioProfile profile, DeviceKind kind)
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var port = new RecordingRadio(profile);
        var icom = new IcomShare("icom", kind, profile.Name, profile.DefaultAddress, () => port);
        using var host = UsersStation(icom);
        host.Start();
        RadioViewModel Base(string user, string password, string baseId) => new(profile, new RadioSettings
        {
            Port = RadioViewModel.RemotePort, StationHost = "127.0.0.1", StationPort = host.Port,
            StationUser = user, StationSecret = Secrets.Protect(password),
        }, new AppSettings { BaseId = baseId }, dispatcher) { AudioEnabled = false };

        using var first = Base("operatore", TestPassword, "base-1");
        using var second = Base("ascolto", ListenerPassword, "base-2");
        var lines = 0;
        second.ScopeLineArrived += _ => lines++;
        first.Connect();
        await Until(() => first.LinkState == LinkState.Online, 8000);
        second.Connect();
        await Until(() => second.LinkState == LinkState.Online, 12000);
        var both = first.LinkState == LinkState.Online && second.LinkState == LinkState.Online;
        var wanted = profile.HasDualReceiver ? 144_310_000L : 7_030_000L;
        first.Tune(wanted);
        var followed = await Until(() => second.Frequency == wanted, 6000);
        var waterfall = await Until(() => lines > 3, 5000);
        int Notices() => icom.Sessions.FirstOrDefault(s => s.User == "ascolto")?.Notice.Number ?? -1;
        await Task.Delay(1500);
        var told = Notices();
        await Task.Delay(3000);
        var quiet = told >= 0 && Notices() == told;
        var writes = port.Written.Count(f => f.Body is [0x05, ..]);
        var turned = string.Join(" ", icom.Sessions.Where(s => s.User == "ascolto").SelectMany(s => s.Refused));
        second.Tune(profile.HasDualReceiver ? 144_400_000L : 3_600_000L);
        await Task.Delay(1500);
        var refused = port.Written.Count(f => f.Body is [0x05, ..]) == writes && first.Frequency == wanted;
        Check(both && followed && waterfall && refused,
            $"{profile.Name}, due programmi base: chi ascolta segue l'operatore e vede il waterfall, ma non comanda " +
            $"(collegati {both}, segue {followed}, waterfall {waterfall}, rifiutato {refused})");
        Check(quiet && turned.Length == 0, $"{profile.Name}: collegandosi e leggendo, chi ascolta non riceve nessun rifiuto" +
            (turned.Length > 0 ? " (rifiutati: " + turned + ")" : ""));
        second.Disconnect();
        first.Disconnect();
    }

    private static async Task TestStationUsersIcomAndAntenna()
    {
        var profile = RadioProfile.Ic7300();
        var port = new RecordingRadio(profile);
        var icom = new IcomShare("icom", DeviceKind.Ic7300Mk2, "IC-7300MK2", profile.DefaultAddress, () => port);
        var antennaPort = new SimulatedUltrabeam();
        using var host = UsersStation(icom, new AntennaShare("antenna", "Antenna", () => antennaPort));
        host.Start();

        byte[] Civ(params byte[] body) => CivFrame.Build(profile.DefaultAddress, CivFrame.DefaultController, body);
        bool Answered(TestClient client, Func<CivFrame, bool> match) =>
            client.Frames.Any(f => f.To == CivFrame.DefaultController && f.From == profile.DefaultAddress && match(f));

        using var listener = await Join(host, "icom", "ascolto", ListenerPassword, "base-ascolto");
        listener.Client.SendSerial(Civ(0x1C, 0x00, 0x01));
        var refused = await Until(() => Answered(listener, f => f.Body is [CivFrame.Ng]), 2000);
        listener.Client.SendSerial(Civ(0x03));
        var read = await Until(() => Answered(listener, f => f.Body is [0x03, ..] && f.Body.Length == 6), 2000);
        Check(refused && read && !port.Got(b => b is [0x1C, 0x00, 0x01]),
            "Icom in sola ricezione: il PTT non arriva alla radio, le letture tornano con l'indirizzo della base");

        using var first = await Join(host, "icom", "operatore", TestPassword, "base-1");
        first.Client.SendSerial(Civ(0x1C, 0x00, 0x01));
        var keyed = await Until(() => port.Keyed, 2000);
        var routed = await Until(() => Answered(first, f => f.Body is [CivFrame.Ok]), 2000);
        var quiet = !listener.Frames.Any(f => f.Body is [CivFrame.Ok]);
        var before = port.Written.Count;
        listener.Client.SendSerial(Civ(0x05, 0x00, 0x00, 0x50, 0x03, 0x00));
        await Task.Delay(400);
        var noTune = !port.Written.Skip(before).Any(f => f.Body is [0x05, ..]);
        first.Dispose();
        var released = await Until(() => !port.Keyed, 3000);
        Check(keyed && routed && quiet && noTune && released,
            "ogni risposta torna a chi l'ha chiesta; con un operatore l'ascolto non sintonizza; se esce si torna in ricezione");

        using var viewer = await Join(host, "antenna", "ascolto", ListenerPassword, "base-ascolto");
        var moved = antennaPort.FrequencyKHz;
        viewer.Client.SendSerial(UltrabeamProtocol.Frame(new byte[] { 0x81, UltrabeamProtocol.CommandRetract }));
        var told = await Until(() => viewer.Last?.Notice.Contains("sola ricezione", StringComparison.Ordinal) == true, 2000);
        await Task.Delay(300);
        Check(told && antennaPort.FrequencyKHz == moved && viewer.Last is { Role: "listen" },
            "antenna in sola ricezione: si legge lo stato, non si muove");
    }

    private static void TestStationUserSettings()
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var settings = new StationSettings { Devices = new(), Secret = Secrets.Protect(TestPassword) };
        using var station = new StationViewModel(settings, dispatcher) { AudioEnabled = false };
        var migrated = station.Users.Count == 1 && station.Users[0] is { Name: "operatore", FullAccess: true, Enabled: true } &&
                       station.GetPassword() == TestPassword && settings.Secret == "";
        var added = station.AddUser();
        var receiveOnly = !added.FullAccess && station.Users.Count == 2;
        station.Add(DeviceKind.Ft991a).Settings.Port = SharedDeviceViewModel.Simulated;
        station.Settings.TcpPort = 0;
        station.Start();
        var noPassword = !station.IsRunning && station.Message.Contains(added.Name, StringComparison.Ordinal);
        added.SetPassword(SecondPassword);
        added.Name = "OPERATORE";
        station.Start();
        var duplicate = !station.IsRunning;
        added.Name = "ascolto";
        station.Start();
        var started = station.IsRunning;
        station.Stop();
        Check(migrated && receiveOnly && noPassword && duplicate && started,
            "la password di prima diventa quella di «operatore»; i nuovi utenti nascono in sola ricezione e vanno completati");
    }
}
