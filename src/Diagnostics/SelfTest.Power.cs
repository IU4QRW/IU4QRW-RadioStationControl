using System.Windows.Threading;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove di accensione e spegnimento della FT-991A, con la radio simulata.</summary>
public static partial class SelfTest
{
    private static async Task TestYaesuPower(Dispatcher dispatcher)
    {
        Report.AppendLine("FT-991A: accensione e spegnimento");
        var radio = new SimulatedFt991 { PoweredOff = true };
        var notices = new List<int>();
        using var share = new YaesuShare("p", "FT-991A", radio);
        share.Start();
        void Command(string name, int value) => FromOperator(share, FrameType.Command, RemoteProtocol.Json(new StationCommand(name, Value: value)));
        List<string> Written()
        {
            lock (radio.Received) return radio.Received.ToList();
        }

        await Task.Delay(1500);
        Check(!share.State.RadioOnline && share.State.PowerControl && radio.PoweredOff &&
              share.StatusText.Contains("accendila", StringComparison.Ordinal), "radio spenta: non risponde e la stazione lo dice");

        Command("power", 1);
        await Task.Delay(300);
        var starting = share.State.PoweringOn;
        var on = await Until(() => share.State.RadioOnline, 10_000);
        await Until(() => !share.State.PoweringOn, 3000);
        Check(starting && on && !radio.PoweredOff && !share.State.PoweringOn && share.State.Notice.Contains("accesa", StringComparison.Ordinal),
            "si accende con la sequenza «PS1;», pausa, «PS1;» senza altro in mezzo");

        var writes = Written().Count;
        Command("power", 1);
        await Task.Delay(1800);
        Check(!Written().Skip(writes).Contains("PS1;") && share.State.Notice.Contains("già accesa", StringComparison.Ordinal),
            "già accesa: non si invia nulla");

        Command("ptt", 1);
        var onAir = await Until(() => radio.Transmitting, 3000);
        writes = Written().Count;
        Command("power", 0);
        var off = await Until(() => radio.PoweredOff, 3000);
        var sent = Written().Skip(writes).ToList();
        await Task.Delay(300);
        Check(onAir && off && !radio.Transmitting && sent.IndexOf("TX0;") >= 0 && sent.IndexOf("TX0;") < sent.IndexOf("PS0;") &&
              !share.State.RadioOnline && !share.State.Transmitting, "spegnendo mentre trasmette: prima in ricezione, poi spenta");

        Command("ptt", 1);
        await Task.Delay(500);
        Check(!radio.Transmitting && radio.PoweredOff, "spenta: non si trasmette e i normali comandi non la riaccendono");

        var other = new SimulatedFt991 { Identity = "0650" };
        using var wrong = new YaesuShare("w", "altro", other);
        wrong.Start();
        await Task.Delay(1200);
        FromOperator(wrong, FrameType.Command, RemoteProtocol.Json(new StationCommand("power", Value: 0)));
        FromOperator(wrong, FrameType.Command, RemoteProtocol.Json(new StationCommand("power", Value: 1)));
        await Task.Delay(2000);
        bool none;
        lock (other.Received) none = !other.Received.Any(c => c.StartsWith("PS", StringComparison.Ordinal));
        Check(none && !other.PoweredOff, "a un apparato diverso dalla FT-991A non si manda né accensione né spegnimento");

        Report.AppendLine("FT-991A: pulsanti della scheda");
        var asleep = new SimulatedFt991 { PoweredOff = true };
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        device.Yaesu!.Link = LinkKind.Demo;
        using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false, DemoRadio = () => asleep };
        var offline = !model.CanPowerOn && !model.CanPowerOff;
        await model.ConnectAsync();
        var ready = await Until(() => model.CanPowerOn, 5000);
        Check(offline && ready && !model.CanPowerOff && model.PowerHint.Contains("Accendi", StringComparison.Ordinal),
            "con la radio spenta è attivo solo «Accendi»");
        model.PowerOn();
        var booted = await Until(() => model.IsOnline && model.CanPowerOff, 10_000);
        Check(booted && !model.CanPowerOn, "«Accendi» accende e poi resta attivo solo «Spegni»");
        var asked = 0;
        model.Confirm = (_, _) => { asked++; return false; };
        model.PowerOff();
        await Task.Delay(800);
        var kept = !asleep.PoweredOff;
        model.Confirm = (_, _) => { asked++; return true; };
        model.PowerOff();
        var shutDown = await Until(() => asleep.PoweredOff && !model.IsOnline && model.CanPowerOn, 5000);
        Check(asked == 2 && kept && shutDown, "«Spegni» chiede conferma; annullando la radio resta accesa");
    }
}
