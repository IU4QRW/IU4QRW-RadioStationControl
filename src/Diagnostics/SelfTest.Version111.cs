using System.IO;
using System.Windows.Threading;
using DualRigControl.Common;
using DualRigControl.Geo;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della versione 1.11: mappa del rotore, audio USB automatico, ritorno in ricezione e memorie.</summary>
public static partial class SelfTest
{
    private static void TestMap()
    {
        Report.AppendLine("Mappa azimutale del rotore");
        var rome = new GeoPoint(41.9, 12.5);
        var locator = Geodesy.ParsePosition("jn61fv");
        var degrees = Geodesy.ParsePosition("41.9, 12.5");
        var comma = Geodesy.ParsePosition("41,9; 12,5");
        Check(locator is { } l && Math.Abs(l.Lat - 41.896) < 0.01 && Math.Abs(l.Lon - 12.458) < 0.01 &&
              degrees == rome && comma == rome && Geodesy.ParsePosition("-33.9 151.2") == new GeoPoint(-33.9, 151.2) &&
              Geodesy.ParsePosition("JN61") != null && Geodesy.ParsePosition("Roma") == null &&
              Geodesy.ParsePosition("95, 12") == null && Geodesy.ParsePosition("") == null,
            "posizione: locator o «latitudine, longitudine», anche con la virgola decimale");

        var tokyo = new GeoPoint(35.68, 139.69);
        var (bearing, distance) = Geodesy.To(rome, tokyo);
        var back = Geodesy.From(rome, bearing, distance);
        var (north, quarter) = Geodesy.To(new GeoPoint(0, 0), new GeoPoint(90, 0));
        Check(distance is > 9750 and < 9950 && bearing is > 30 and < 45 && Math.Abs(back.Lat - tokyo.Lat) < 0.01 &&
              Math.Abs(back.Lon - tokyo.Lon) < 0.01 && Math.Abs(north) < 0.1 && Math.Abs(quarter - Geodesy.HalfWorldKm / 2) < 1,
            $"direzione e distanza (Roma → Tokyo {bearing:0}°, {distance:0} km) e ritorno");

        var countries = WorldMap.Countries;
        Check(countries.Count > 200 && WorldMap.At(rome)?.Name == "Italia" && WorldMap.At(tokyo)?.Name == "Giappone" &&
              WorldMap.At(new GeoPoint(-23.5, -46.6))?.Name == "Brasile" && WorldMap.At(new GeoPoint(30, -40)) == null,
            $"confini inclusi nel programma ({countries.Count} stati, nomi in italiano)");

        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        using var model = new RotatorViewModel(device, settings, Dispatcher.CurrentDispatcher);
        var empty = !model.HasMap;
        model.PositionText = "JN61fv";
        var set = model.HasMap && device.Rotor!.Position == "JN61fv";
        model.PositionText = "da qualche parte";
        var kept = device.Rotor!.Position == "JN61fv";
        model.CountryMapCommand.Execute(null);
        var close = Math.Abs(model.MapRange - Controls.Compass.CountryRange) < 1;
        model.WorldMapCommand.Execute(null);
        Check(empty && set && kept && close && (model.MapRange == 0 || model.MapRange >= Geodesy.HalfWorldKm - 1),
            "rotore: la mappa compare con la posizione; «Nazione» e «Mondo»; un testo non valido non si salva");
    }

    private static async Task TestAutoUsbAudio()
    {
        Report.AppendLine("FT-991A: audio USB automatico");
        static void Command(YaesuShare share, string name, int value, string? text = null) =>
            FromOperator(share, FrameType.Command, RemoteProtocol.Json(new StationCommand(name, Value: value, Text: text)));
        static List<string> Writes(SimulatedFt991 radio)
        {
            lock (radio.Received) return radio.Received.Where(c => c.StartsWith("EX", StringComparison.Ordinal)).ToList();
        }

        foreach (var (older, applied, restored) in new[]
                 {
                     (false, "EX1061; EX1091;", "EX1060; EX1090;"),
                     (true, "EX1081; EX1111;", "EX1080; EX1110;"),
                 })
        {
            var radio = new SimulatedFt991 { OlderNumbering = older };
            radio.SetSsbAudio(0, 0, 0);
            using var share = new YaesuShare("p", "FT-991A", radio, autoUsbAudio: true);
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            await Task.Delay(900);
            // Prima che la base si colleghi: nulla viene scritto e l'ingresso su MIC non è segnalato come problema.
            var waiting = Writes(radio).Count == 0 && share.State.AutoUsbAudio && share.State.AudioWarning.Length == 0 &&
                          share.StatusText.Contains("si imposta da solo", StringComparison.Ordinal);
            OperatorJoins(share);
            var on = await Until(() => share.State.CanUseRadioMic && !share.State.CanUseUsbAudio, 4000);
            await Task.Delay(900);
            var first = string.Join(" ", Writes(radio));
            OperatorLeaves(share);
            var off = await Until(() => Writes(radio).Count == 4 && share.State.CanUseUsbAudio, 4000);
            var second = string.Join(" ", Writes(radio).Skip(2));
            Check(waiting && on && first == applied && off && second == restored &&
                  share.State.Notice.Contains("rimesso com'era", StringComparison.Ordinal),
                $"collegandosi scrive solo {applied} e scollegandosi {restored}{(older ? " (firmware precedente)" : "")}");
        }

        var changing = new SimulatedFt991();
        using (var share = new YaesuShare("p", "FT-991A", changing, autoUsbAudio: true))
        {
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            var before = (changing.MenuItem(74), changing.MenuItem(77), changing.MenuItem(106), changing.MenuItem(109));
            OperatorJoins(share);
            await Until(() => changing.MenuItem(106) == "1", 4000);
            Command(share, "cat", 0, "MD04;");
            var fm = await Until(() => changing.MenuItem(74) == "1" && changing.MenuItem(77) == "2", 5000);
            OperatorLeaves(share);
            var all = await Until(() => (changing.MenuItem(74), changing.MenuItem(77), changing.MenuItem(106), changing.MenuItem(109)) == before, 5000);
            Check(fm && all, "cambiando modo imposta anche quello nuovo; alla fine rimette tutti i modi toccati");
        }

        var manual = new SimulatedFt991();
        using (var share = new YaesuShare("p", "FT-991A", manual, autoUsbAudio: true))
        {
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            OperatorJoins(share);
            await Until(() => share.State.CanUseRadioMic, 4000);
            Command(share, "audio-usb", 0);
            var mic = await Until(() => manual.MenuItem(106) == "0", 4000);
            await Task.Delay(1500);
            var stays = manual.MenuItem(106) == "0";
            var count = Writes(manual).Count;
            OperatorLeaves(share);
            await Task.Delay(900);
            Check(mic && stays && Writes(manual).Count == count,
                "«Torna al microfono» ferma l'automatismo fino al prossimo collegamento");
        }

        var locked = new SimulatedFt991 { LockedMenu = true };
        using (var share = new YaesuShare("p", "FT-991A", locked, autoUsbAudio: true))
        {
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            OperatorJoins(share);
            var told = await Until(() => share.State.Notice.Contains("non ha accettato", StringComparison.Ordinal), 4000);
            var count = Writes(locked).Count;
            await Task.Delay(1500);
            Check(told && count is > 0 and <= 2 && Writes(locked).Count == count, "se la radio rifiuta, lo dice e non insiste");
        }

        var listen = new SimulatedFt991();
        using (var share = new YaesuShare("p", "FT-991A", listen, allowTransmit: false, autoUsbAudio: true))
        {
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);
            OperatorJoins(share);
            await Task.Delay(1500);
            Check(!share.State.AutoUsbAudio && Writes(listen).Count == 0, "con la trasmissione disattivata il menu non si tocca");
        }

        Report.AppendLine("FT-991A: ritorno in ricezione dopo la voce in coda");
        var tail = new SimulatedFt991();
        using (var share = new YaesuShare("p", "FT-991A", tail))
        {
            share.TransmitBacklogMs = () => 600;
            share.TransmitAudio += _ => { };
            share.Start();
            await Until(() => share.State.RadioAudioMenu.Length > 0, 5000);

            async Task<bool> KeyAndSpeak()
            {
                Command(share, "ptt", 1);
                var keyed = await Until(() => tail.Transmitting, 3000);
                FromOperator(share, FrameType.Audio, MuLaw.Compress(new byte[640]));
                return keyed;
            }

            var keyed = await KeyAndSpeak();
            var released = Environment.TickCount64;
            Command(share, "ptt", 0);
            await Task.Delay(250);
            var still = tail.Transmitting;
            var off = await Until(() => !tail.Transmitting, 3000);
            var took = Environment.TickCount64 - released;
            Check(keyed && still && off && took >= 500, $"rilasciato il PTT trasmette ancora la voce in coda ({took} ms)");

            await KeyAndSpeak();
            Command(share, "ptt", 0);
            await Task.Delay(100);
            Command(share, "ptt", 1);
            await Task.Delay(1200);
            var again = tail.Transmitting;
            Command(share, "stop-all", 0);
            var stopped = Environment.TickCount64;
            var quick = await Until(() => !tail.Transmitting, 3000);
            Check(again && quick && Environment.TickCount64 - stopped < 400,
                "ripremendo il PTT durante l'attesa resta in aria; STOP torna in ricezione subito");

            await Task.Delay(1200);
            Command(share, "ptt", 1);
            await Until(() => tail.Transmitting, 3000);
            var silent = Environment.TickCount64;
            Command(share, "ptt", 0);
            var now = await Until(() => !tail.Transmitting, 3000);
            Check(now && Environment.TickCount64 - silent < 400, "senza voce in arrivo non si aspetta");
        }
    }

    private static void TestYaesuPcMemories(Dispatcher dispatcher)
    {
        Report.AppendLine("FT-991A: memorie sul PC come le Icom");
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false };
        foreach (var memory in model.Memories.ToList()) model.Memories.Remove(memory);

        var path = Path.Combine(Path.GetTempPath(), $"memorie-991-{Guid.NewGuid():N}.csv");
        try
        {
            // Un file scritto dalle schede Icom (stessi nomi dei modi e «Dati»).
            MemoryCsv.Export(path, new[]
            {
                new PcMemory { Name = "FT8 20 m", Group = "Digitali", FrequencyHz = 14_074_000, Mode = 1, DataMode = true },
                new PcMemory { Name = "CW QRP", Group = "CW", FrequencyHz = 14_060_000, Mode = 3, Notes = "con; punto e virgola" },
                new PcMemory { Name = "Satellite", FrequencyHz = 1_296_200_000, Mode = 1 },
                new PcMemory { Name = "D-STAR", FrequencyHz = 145_700_000, Mode = 9 },
            }, code => code switch { 1 => "USB", 3 => "CW", _ => "DV" });
            var imported = model.ImportPcMemories(path);
            Check(imported && model.Memories.Count == 2 && model.Memories[0].ModeText == "DATA-U" && model.Memories[1].ModeText == "CW-U" &&
                  model.Memories[1].Notes == "con; punto e virgola" && model.Memories[0].Group == "Digitali",
                "importa i file delle Icom; salta ciò che la FT-991A non può fare");

            foreach (var (name, mode) in new[] { ("a", '7'), ("b", '8'), ("c", 'A'), ("d", '9'), ("e", 'B') })
                model.Memories.Add(new YaesuMemory { Name = name, FrequencyHz = 29_600_000, Mode = mode });
            var expected = model.Memories.Select(m => (m.Name, m.Mode, m.FrequencyHz, m.Group, m.Notes)).ToList();
            var exported = model.ExportPcMemories(path);
            foreach (var memory in model.Memories.ToList()) model.Memories.Remove(memory);
            model.ImportPcMemories(path);
            Check(exported && model.Memories.Select(m => (m.Name, m.Mode, m.FrequencyHz, m.Group, m.Notes)).SequenceEqual(expected),
                "esportando e reimportando restano modi, gruppi e note");
        }
        finally { File.Delete(path); }

        string Order() => string.Join(",", model.PcMemoryView.Cast<YaesuMemory>().Select(m => m.Name));
        var top = model.MovePcMemory(model.Memories[^1], MemoryMove.Top) && Order().StartsWith("e,", StringComparison.Ordinal);
        model.Search = "CW";
        var found = Order();
        var moved = model.MovePcMemory(model.PcMemoryView.Cast<YaesuMemory>().Last(), MemoryMove.Top);
        var searched = Order();
        model.Search = "";
        Check(top && found.Contains("CW QRP", StringComparison.Ordinal) && moved && searched != found,
            "«Cerca» e riordino, anche tra le sole memorie trovate");

        var asked = 0;
        var answer = false;
        model.Confirm = (_, _) => { asked++; return answer; };
        var count = model.Memories.Count;
        model.DeleteMemory(model.Memories[0]);
        var kept = model.Memories.Count == count;
        answer = true;
        model.DeleteMemory(model.Memories[0]);
        Check(kept && model.Memories.Count == count - 1 && asked == 2, "«Elimina» chiede conferma");
    }
}
