using System.Windows.Threading;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove del PTT con RTS/DTR secondo i menu della FT-991A, con la radio e la porta simulate.</summary>
public static partial class SelfTest
{
    private static async Task TestYaesuPttLine(Dispatcher dispatcher)
    {
        Report.AppendLine("FT-991A: menu audio e PTT sulla porta «Standard»");
        var ssb = YaesuAudioGroup.For('2', false)!;
        var older = YaesuAudioGroup.For('1', true)!;
        var data = YaesuAudioGroup.For('C', false)!;
        Check((ssb.MicItem, ssb.PttItem, ssb.PortItem) == (106, 108, 109) && (older.MicItem, older.PttItem, older.PortItem) == (108, 110, 111) &&
              (data.MicItem, data.PttItem, data.PortItem) == (70, 71, 72) && YaesuAudioGroup.For('3', false) == null,
            "voci del menu per modo, nelle due numerazioni dei manuali");
        Check(ssb.Choose(1, 1, 1) == PttKind.Rts && ssb.Choose(1, 2, 1) == PttKind.Dtr && ssb.Choose(1, 0, 1) == PttKind.Cat &&
              ssb.Choose(0, 1, 1) == PttKind.Cat && ssb.Choose(1, 1, 0) == PttKind.Cat && data.Choose(1, 1, 2) == PttKind.Rts,
            "la linea si usa solo con ingresso REAR, porta USB e PTT RTS o DTR");

        static UsbSerialPort Usb(string kind, string device, string port) =>
            new($"Silicon Labs Dual CP210x USB to UART Bridge: {kind} COM Port ({port})", device, port);
        var two = new[]
        {
            Usb("Enhanced", @"6&1a&0&0000", "COM3"), Usb("Standard", @"6&1a&0&0001", "COM4"),
            Usb("Enhanced", @"6&9f&0&0000", "COM7"), Usb("Standard", @"6&9f&0&0001", "COM8"),
        };
        Check(YaesuStandardPort.Find("COM3", two) == "COM4" && YaesuStandardPort.Find("com7", two) == "COM8" &&
              YaesuStandardPort.Find("COM4", two) == null && YaesuStandardPort.Find("COM9", two) == null &&
              YaesuStandardPort.Find("COM3", two[..1]) == null && YaesuStandardPort.LineFor("off", "COM3") == null &&
              YaesuStandardPort.LineFor("COM3", "COM3") == null,
            "porta «Standard» trovata accanto alla «Enhanced», anche con due radio; mai la porta CAT");

        static void Command(YaesuShare share, string name, int value) =>
            FromOperator(share, FrameType.Command, RemoteProtocol.Json(new StationCommand(name, Value: value)));
        static List<string> Written(SimulatedFt991 radio)
        {
            lock (radio.Received) return radio.Received.ToList();
        }

        foreach (var (numbering, ptt, name) in new[] { (false, 1, "RTS"), (true, 2, "DTR") })
        {
            var radio = new SimulatedFt991 { OlderNumbering = numbering };
            radio.SetSsbAudio(1, ptt, 1);
            var line = new SimulatedPttLine(radio);
            using var share = new YaesuShare("p", "FT-991A", radio, pttLine: line);
            share.Start();
            var read = await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            var planned = share.State.PttMethod;
            var menu = share.State.RadioAudioMenu;
            Command(share, "ptt", 1);
            var keyed = await Until(() => radio.KeyedByLine && share.State.Transmitting, 3000);
            await Task.Delay(700);
            var still = radio.KeyedByLine && !Written(radio).Contains("TX1;");
            var used = share.State.PttMethod;
            Command(share, "ptt", 0);
            var released = await Until(() => !radio.KeyedByLine && !share.State.Transmitting, 3000);
            Check(read && planned.Contains(name, StringComparison.Ordinal) && menu.Contains("REAR", StringComparison.Ordinal) &&
                  keyed && still && used.Contains($"linea {name}", StringComparison.Ordinal) && released &&
                  share.State.AudioWarning.Length == 0,
                $"PTT {name} nel menu ({(numbering ? "firmware precedente" : "firmware recente")}): trasmette con la linea, non con «TX1», e torna in ricezione");

            Command(share, "ptt", 1);
            await Until(() => radio.KeyedByLine, 3000);
            share.Dispose();
            Check(!radio.KeyedByLine, "chiudendo la stazione la linea PTT si abbassa");
        }

        foreach (var (mic, ptt, port, hasLine, expected, label) in new[]
                 {
                     (1, 0, 1, true, "", "PTT DAKY: comando CAT"),
                     (0, 1, 1, true, "MIC", "ingresso MIC: comando CAT e avviso"),
                     (1, 1, 1, false, "Standard", "porta «Standard» mancante: comando CAT e avviso"),
                 })
        {
            var radio = new SimulatedFt991();
            radio.SetSsbAudio(mic, ptt, port);
            var line = hasLine ? new SimulatedPttLine(radio) : null;
            using var share = new YaesuShare("p", "FT-991A", radio, pttLine: line);
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            var warning = share.State.AudioWarning;
            Command(share, "ptt", 1);
            var keyed = await Until(() => radio.Transmitting, 3000);
            var untouched = line == null || line.Moves.Count == 0;
            Command(share, "ptt", 0);
            await Until(() => !radio.Transmitting, 3000);
            Check(keyed && untouched && !radio.KeyedByLine && (expected.Length == 0 ? warning.Length == 0
                : warning.Contains(expected, StringComparison.Ordinal)), label);
        }

        var busyRadio = new SimulatedFt991();
        busyRadio.SetSsbAudio(1, 1, 1);
        using (var share = new YaesuShare("p", "FT-991A", busyRadio,
                   pttLine: new SimulatedPttLine(busyRadio) { Problem = "la porta COM è usata da un altro programma." }))
        {
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            Command(share, "ptt", 1);
            var keyed = await Until(() => busyRadio.Transmitting, 3000);
            await Task.Delay(200);
            var told = share.State.AudioWarning;
            Command(share, "ptt", 0);
            await Until(() => !busyRadio.Transmitting, 3000);
            Check(keyed && told.Contains("usata da un altro programma", StringComparison.Ordinal) &&
                  told.Contains("comando CAT", StringComparison.Ordinal), "porta «Standard» occupata: lo dice e usa il comando CAT");
        }

        static List<string> MenuWrites(SimulatedFt991 radio) => Written(radio).Where(c => c.StartsWith("EX", StringComparison.Ordinal)).ToList();

        foreach (var (numbering, expected) in new[] { (false, "EX1061; EX1091;"), (true, "EX1081; EX1111;") })
        {
            var radio = new SimulatedFt991 { OlderNumbering = numbering };
            // Com'è di fabbrica, nella numerazione di quel firmware.
            radio.SetSsbAudio(0, 0, 0);
            using var share = new YaesuShare("p", "FT-991A", radio);
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            var offered = share.State.CanUseUsbAudio && !share.State.CanUseRadioMic && share.State.AudioMenuControl &&
                          share.State.AudioGroup == "SSB" && share.State.AudioWarning.Contains("Usa l'audio USB", StringComparison.Ordinal);
            var untouched = MenuWrites(radio).Count == 0;
            Command(share, "audio-usb", 1);
            var changed = await Until(() => share.State.CanUseRadioMic && !share.State.CanUseUsbAudio, 4000);
            var written = string.Join(" ", MenuWrites(radio));
            Check(offered && untouched && changed && written == expected && share.State.AudioWarning.Length == 0 &&
                  share.State.RadioAudioMenu == "SSB MIC SELECT = REAR, PTT = DAKY, PORT = USB" &&
                  share.State.Notice.Contains("cambiato", StringComparison.Ordinal),
                $"«Usa l'audio USB» ({(numbering ? "firmware precedente" : "firmware recente")}): scrive solo {expected}");
            Command(share, "ptt", 1);
            var byCat = await Until(() => radio.Transmitting, 3000);
            var before = MenuWrites(radio).Count;
            Command(share, "audio-usb", 0);
            await Task.Delay(500);
            var refused = MenuWrites(radio).Count == before;
            Command(share, "ptt", 0);
            await Until(() => !radio.Transmitting, 3000);
            Command(share, "audio-usb", 0);
            var back = await Until(() => share.State.CanUseUsbAudio && !share.State.CanUseRadioMic, 4000);
            Check(byCat && refused && back && MenuWrites(radio).Count == before + 1 &&
                  MenuWrites(radio)[^1] == (numbering ? "EX1080;" : "EX1060;"),
                "in trasmissione il menu non cambia; «Torna al microfono» rimette solo l'ingresso su MIC");
        }

        // Alla chiusura della base il microfono della radio torna a funzionare, anche se era su REAR (USB) da una sessione prima.
        foreach (var (numbering, expected) in new[] { (false, "EX1060;"), (true, "EX1080;") })
        {
            var radio = new SimulatedFt991 { OlderNumbering = numbering };
            radio.SetSsbAudio(1, 1, 1);
            using var share = new YaesuShare("p", "FT-991A", radio);
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            var first = MenuWrites(radio).Count;
            Command(share, "audio-mic", 0);
            var done = await Until(() => share.State.RadioAudioMenu.StartsWith("SSB MIC SELECT = MIC", StringComparison.Ordinal), 4000);
            await Task.Delay(400);
            var writes = MenuWrites(radio).Skip(first).ToList();
            // In trasmissione non si cambia nulla.
            radio.SetSsbAudio(1, 1, 1);
            Command(share, "ptt", 1);
            await Until(() => radio.Transmitting, 3000);
            var before = MenuWrites(radio).Count;
            Command(share, "audio-mic", 0);
            await Task.Delay(500);
            var refused = MenuWrites(radio).Count == before;
            Command(share, "ptt", 0);
            await Until(() => !radio.Transmitting, 3000);
            Check(done && writes.SequenceEqual(new[] { expected }) && refused,
                $"chiudendo la base ({(numbering ? "firmware precedente" : "firmware recente")}) il microfono della radio torna a MIC: scrive solo {expected}, e non in trasmissione");
        }

        var listenOnly = new SimulatedFt991();
        using (var share = new YaesuShare("p", "FT-991A", listenOnly, allowTransmit: false))
        {
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            Command(share, "audio-usb", 1);
            await Task.Delay(700);
            Check(!share.State.AudioMenuControl && MenuWrites(listenOnly).Count == 0, "con la trasmissione disattivata il menu non si cambia");
        }

        var locked = new SimulatedFt991 { LockedMenu = true };
        using (var share = new YaesuShare("p", "FT-991A", locked))
        {
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            Command(share, "audio-usb", 1);
            var told = await Until(() => share.State.Notice.Contains("non ha accettato", StringComparison.Ordinal), 4000);
            Check(told && share.State.CanUseUsbAudio, "se la radio non accetta il cambio lo dice");
        }

        var asked = new List<string>();
        var answer = false;
        var tab = new SimulatedFt991();
        var tabSettings = new AppSettings { Devices = new() };
        var tabDevice = DeviceCatalog.Create(DeviceKind.Ft991a, tabSettings.Devices);
        tabDevice.Yaesu!.Link = LinkKind.Demo;
        using (var panel = new YaesuViewModel(tabDevice, tabSettings, dispatcher) { AudioEnabled = false, DemoRadio = () => tab })
        {
            panel.Confirm = (_, text) => { asked.Add(text); return answer; };
            await panel.ConnectAsync();
            var offered = await Until(() => panel.CanUseUsbAudio, 6000);
            panel.UseUsbAudioCommand.Execute(null);
            await Task.Delay(600);
            var kept = tab.MenuItem(106) == "0" && MenuWrites(tab).Count == 0;
            answer = true;
            panel.UseUsbAudioCommand.Execute(null);
            var done = await Until(() => panel.CanUseRadioMic, 4000);
            Check(offered && kept && done && asked.Count == 2 && asked[0].Contains("SSB MIC SELECT → REAR", StringComparison.Ordinal) &&
                  asked[0].Contains("SSB PORT SELECT → USB", StringComparison.Ordinal) && tab.MenuItem(106) == "1" &&
                  tab.MenuItem(109) == "1" && tab.MenuItem(108) == "0",
                "nella scheda: il pulsante chiede conferma dicendo cosa cambia; annullando non cambia nulla");
        }

        var local = new SimulatedFt991();
        local.SetSsbAudio(1, 1, 1);
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        device.Yaesu!.Link = LinkKind.Demo;
        using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false, DemoRadio = () => local };
        await model.ConnectAsync();
        var shown = await Until(() => model.TxPathText.Contains("linea RTS", StringComparison.Ordinal), 6000);
        model.SetTransmit(true);
        var onLine = await Until(() => local.KeyedByLine && model.IsTransmitting, 3000);
        await Task.Delay(1800);
        var verdict = model.TxAudioHint;
        model.StopAll();
        var off = await Until(() => !local.KeyedByLine && !model.IsTransmitting, 3000);
        Check(shown && onLine && off, "nella scheda: mostra i menu letti, trasmette con la linea e STOP TX la abbassa");
        Report.AppendLine($"         riga MODULAZIONE: {verdict}");
    }
}
