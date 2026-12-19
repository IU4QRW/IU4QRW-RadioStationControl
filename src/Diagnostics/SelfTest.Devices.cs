using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Sim;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove dei dispositivi configurabili: conversione delle vecchie impostazioni, aggiunta, memorie, IC-7300.</summary>
public static partial class SelfTest
{
    private static async Task TestOriginalIc7300(Dispatcher dispatcher)
    {
        var profile = RadioProfile.Ic7300Original();
        Report.AppendLine("IC-7300 (solo USB)");
        var record = new MemoryRecord { Channel = 3, FrequencyHz = 14_074_000, Mode = 1, Filter = 2, Name = "Dieci lett" };
        var command = record.WriteCommand(profile);
        Check(MemoryRecord.DataLength(profile) == 39 && MemoryRecord.Parse(profile, command) is { Complete: true } read && read.Name == "Dieci lett",
            "canale di memoria di 39 byte con nome di 10 caratteri");
        Check(profile.DefaultAddress == 0x94 && Same(profile.IpPlusCommand, 0x1A, 0x07) && Same(profile.TimeOutTimerCommand, 0x1A, 0x05, 0x00, 0x29),
            "indirizzo 94h, IP+ e timer di trasmissione del suo modello");

        var app = new AppSettings();
        using var radio = new RadioViewModel(profile, new RadioSettings { Port = RadioViewModel.LanPort }, app, dispatcher);
        radio.Confirm = (_, _) => true;
        Check(radio.Ports.All(p => p.Port != RadioViewModel.LanPort) && radio.Settings.Port == "" && !radio.HelpText.Contains("IN RETE", StringComparison.Ordinal),
            "nessun collegamento di rete");
        radio.Connect();
        await Until(() => radio.LinkState == LinkState.Online, 4000);
        await TestRadio(radio, 21_200_000, 50);
        radio.IpPlus!.IsOn = true;
        await Task.Delay(800);
        radio.ConsoleLog.Clear();
        radio.ConsoleInput = "1A 07";
        radio.SendConsoleCommand.Execute(null);
        await Until(() => radio.ConsoleLog.Any(l => l.Contains("RX ← 1A 07", StringComparison.Ordinal)), 2000);
        Check(radio.ConsoleLog.Any(l => l.EndsWith("RX ← 1A 07 01", StringComparison.Ordinal)) && radio.IpPlus.IsOn, "IP+ acceso con 1A 07");
        radio.Disconnect();
    }

    private static async Task TestIc705(Dispatcher dispatcher)
    {
        var profile = RadioProfile.Ic705();
        Report.AppendLine("IC-705");
        var call = new MemoryRecord
        {
            Group = 100, Channel = 2, FrequencyHz = 432_500_000, Mode = 5, Filter = 1, Duplex = 2, OffsetHz = 1_600_000, ToneType = 2,
            SquelchTone = 103.5, Name = "Sedici caratteri",
        };
        var command = call.WriteCommand(profile);
        Check(MemoryRecord.DataLength(profile) == 111 && command.Length == 2 + 4 + 111 && command[2..6] is [0x01, 0x00, 0x00, 0x02] &&
              MemoryRecord.Parse(profile, command) is { Complete: true, Group: 100, Channel: 2, Duplex: 2, OffsetHz: 1_600_000 } back &&
              back.Name == call.Name && back.SquelchTone == 103.5 && back.TransmitBlock is { Length: 47 },
            "canale di memoria di 111 byte, gruppo di 2 byte (dal manuale CI-V)");
        Check(profile.DefaultAddress == 0xA4 && profile.MaxPowerWatts(14_000_000) == 10 && profile.MaxPowerWatts(432_500_000) == 10 &&
              profile.CanReceive(145_500_000) && profile.CanReceive(433_000_000) && profile.IpPlusCommand.Length == 0 &&
              Same(profile.TimeOutTimerCommand, 0x1A, 0x05, 0x00, 0x43) && profile.Mode(0x06)?.Name == "WFM" && profile.Mode(0x17)?.Name == "DV",
            "indirizzo A4h, 10 W, HF-430 MHz, WFM e DV, timer di trasmissione del suo modello");
        var menu = IcomAudioMenu.For(profile)!;
        Check(Same(menu.Items[0].Code, 0x1A, 0x05, 0x01, 0x18) && menu.Items[0].Wanted == 1 && Same(menu.Items[1].Code, 0x1A, 0x05, 0x01, 0x19) &&
              Same(menu.Items[2].Code, 0x1A, 0x05, 0x01, 0x09) && Same(menu.LevelCode!, 0x1A, 0x05, 0x01, 0x10) &&
              Scales.PortableVolts(75) == 5 && Scales.PortableAmps(121) == 2 && profile.MemoryGroups.Length == 101,
            "menu audio USB, strumenti di alimentazione e 101 gruppi di memorie");

        var app = new AppSettings();
        var device = DeviceCatalog.Create(DeviceKind.Ic705, new List<DeviceSettings>());
        using var radio = new RadioViewModel(profile, device.Radio!, app, dispatcher, device);
        radio.Confirm = (_, _) => true;
        radio.Connect();
        await Until(() => radio.LinkState == LinkState.Online, 4000);
        Check(DeviceCatalog.IsIcom(DeviceKind.Ic705) && radio.LinkState == LinkState.Online && radio.IpPlus == null &&
              radio.AudioPeakFilter == null && radio.Afc == null && radio.HasTuner && radio.HasDuplex && radio.HasMemoryGroups,
            "si aggiunge come le altre Icom, senza i comandi che non ha");
        await TestRadio(radio, 145_350_000, 50);
        radio.Tune(432_500_000);
        Check(radio.BandText == "banda 430 MHz" && radio.RfPower.Display.Contains(" W", StringComparison.Ordinal), "bande VHF e UHF indicate in MHz");
        radio.SelectedMemoryGroup = radio.MemoryGroups[^1];
        await radio.ReadRadioMemoriesAsync();
        var rows = radio.RadioMemories.ToList();
        await radio.ClearRadioMemoryAsync(rows[0]);
        Check(rows.Count == 4 && rows[0].Label == "144 C1" && rows[0].HasData && radio.MemoryStatus.Contains("non si cancellano", StringComparison.Ordinal),
            "canali di chiamata letti, e non cancellabili");
        radio.Disconnect();
    }

    private static async Task TestIc7760(Dispatcher dispatcher)
    {
        var profile = RadioProfile.Ic7760();
        Report.AppendLine("IC-7760");
        var record = new MemoryRecord { Channel = 7, FrequencyHz = 14_074_000, Mode = 1, Filter = 2, DataValue = 1, ToneType = 1, RepeaterTone = 100.0, Name = "Dieci lett" };
        var command = record.WriteCommand(profile);
        Check(MemoryRecord.DataLength(profile) == 25 && command.Length == 2 + 2 + 25 && command[2..4] is [0x00, 0x07] &&
              MemoryRecord.Parse(profile, command) is { Complete: true, Channel: 7, FrequencyHz: 14_074_000, DataValue: 1, ToneType: 1 } back &&
              back.Name == "Dieci lett" && back.RepeaterTone == 100.0 && back.TransmitBlock == null,
            "canale di memoria di 25 byte, un solo blocco, nome di 10 caratteri (dal manuale CI-V)");
        Check(MemoryRecord.Address(profile, 0, 100) is [0x01, 0x00] && profile.ChannelLabel(100) == "P1" && profile.ChannelLabel(101) == "P2",
            "P1 e P2 sono i canali 01 00 e 01 01");
        Check(profile.DefaultAddress == 0xB2 && profile.MaxPowerWatts(14_000_000) == 200 && profile.MaxPowerWatts(50_100_000) == 200 &&
              profile.CanReceive(7_100_000) && profile.CanReceive(50_100_000) && !profile.CanReceive(144_000_000) && profile.HasLan &&
              profile.HasDualReceiver && Same(profile.TimeOutTimerCommand, 0x1A, 0x05, 0x00, 0x56) && profile.AttenuatorValue == 0x18,
            "indirizzo B2h, 200 W, HF e 6 m, doppio ricevitore, timer di trasmissione del suo modello");
        var menu = IcomAudioMenu.For(profile)!;
        Check(Same(menu.Items[0].Code, 0x1A, 0x05, 0x01, 0x29) && menu.Items[0].Wanted == 1 && menu.Items[0].IsAccepted(4) &&
              Same(menu.Items[1].Code, 0x1A, 0x05, 0x01, 0x30) && Same(menu.Items[2].Code, 0x1A, 0x05, 0x01, 0x03) &&
              Same(menu.LevelCode!, 0x1A, 0x05, 0x01, 0x05),
            "menu audio USB dal manuale CI-V");
        var lanMenu = IcomAudioMenu.ForNetwork(profile)!;
        Check(lanMenu.IsNetwork && lanMenu.Items.Count == 2 && Same(lanMenu.Items[0].Code, 0x1A, 0x05, 0x01, 0x29) && lanMenu.Items[0].Wanted == 9 &&
              Same(lanMenu.Items[1].Code, 0x1A, 0x05, 0x01, 0x30) && lanMenu.Items[0].Describe(9) == "LAN" && Same(lanMenu.LevelCode!, 0x1A, 0x05, 0x01, 0x28),
            "menu audio di rete: ingresso LAN = 9, livello «LAN MOD»");
        Check(Math.Abs(Scales.DeckVolts(151) - 44) < 0.01 && Math.Abs(Scales.DeckVolts(211) - 52) < 0.01 &&
              Math.Abs(Scales.DeckAmps(77) - 5) < 0.01 && Math.Abs(Scales.DeckAmps(165) - 10) < 0.01,
            "scale di tensione e corrente del finale");

        var app = new AppSettings();
        var device = DeviceCatalog.Create(DeviceKind.Ic7760, new List<DeviceSettings>());
        using var radio = new RadioViewModel(profile, device.Radio!, app, dispatcher, device);
        radio.Confirm = (_, _) => true;
        radio.Connect();
        await Until(() => radio.LinkState == LinkState.Online, 4000);
        Check(DeviceCatalog.IsIcom(DeviceKind.Ic7760) && DeviceCatalog.Info(DeviceKind.Ic7760).DataKey == "ic7760" &&
              radio.LinkState == LinkState.Online && radio.IpPlus != null && radio.HasTuner && radio.HasDualReceiver &&
              radio.Ports.Any(p => p.Port == RadioViewModel.LanPort) && radio.Attenuator.Options[1].Label == "18 dB",
            "si aggiunge come le altre Icom, con MAIN/SUB e attenuatore da 18 dB");
        await TestRadio(radio, 14_250_000, 50);
        radio.Tune(7_100_000);
        await Task.Delay(600);
        radio.ReceiverCommand.Execute("1");
        await Task.Delay(800);
        radio.Tune(3_700_000);
        await Task.Delay(800);
        radio.ReceiverCommand.Execute("0");
        await Task.Delay(1200);
        Check(radio.Frequency == 7_100_000 && radio.RfPower.Display.Contains(" W", StringComparison.Ordinal) && radio.BandText.Contains("40", StringComparison.Ordinal),
            "MAIN e SUB tengono ognuno la sua frequenza");
        radio.Disconnect();

        // Collegamento di rete con un controller finto (stesso protocollo delle altre Icom).
        using var server = new FakeLanRadio(profile, "operatore", "Segreta-123");
        using var lanRadio = new RadioViewModel(profile, new RadioSettings(), app, dispatcher);
        lanRadio.Confirm = (_, _) => true;
        lanRadio.AudioEnabled = false;
        lanRadio.Settings.Port = RadioViewModel.LanPort;
        lanRadio.Settings.NetHost = "127.0.0.1";
        lanRadio.Settings.NetPort = server.ControlPort;
        lanRadio.Settings.NetUser = "operatore";
        lanRadio.SetNetPassword("Segreta-123");
        lanRadio.Connect();
        await Until(() => lanRadio.LinkState == LinkState.Online, 15000);
        await Task.Delay(1500);
        lanRadio.Tune(14_195_000);
        await Task.Delay(1500);
        Check(lanRadio.LinkState == LinkState.Online && lanRadio.Frequency == 14_195_000 && lanRadio.HelpText.Contains("Network Control", StringComparison.Ordinal),
            "IC-7760 in rete: collegata, sintonia e guida di rete");
        lanRadio.Disconnect();
    }

    private static async Task TestDevices(Dispatcher dispatcher)
    {
        Report.AppendLine("Dispositivi configurabili");
        var folder = Path.Combine(Store.FolderOverride!, "dispositivi");
        var previous = Store.FolderOverride;
        Store.FolderOverride = folder;
        Directory.CreateDirectory(folder);
        Store.ReadOnly = false;
        try
        {
            // Le impostazioni come le salvava la versione 1.1.
            var old = new
            {
                Antenna = new { Port = "COM7", Radio = "7300", Follow = false, StepKHz = 25 },
                Ic7300 = new { Port = "COM3", NetUser = "operatore" },
                Ic9700 = new { Port = "LAN", NetHost = "192.168.1.30" },
                Ft991 = new { Host = "10.8.0.2", Port = 7388, Secret = "abc", Presets = new[] { new { Name = "JA", Degrees = 35 } } },
                SelectedTab = 3,
                TxTimeoutSeconds = 120,
            };
            File.WriteAllText(Path.Combine(folder, "impostazioni.json"), JsonSerializer.Serialize(old));
            var settings = DeviceCatalog.LoadSettings("impostazioni.json");
            var kinds = string.Join(",", settings.Devices!.Select(d => d.Kind));
            Check(kinds == "Ic9700,Ic7300Mk2,Ft991a,Rotator,Ultrabeam", "le vecchie impostazioni diventano dispositivi (" + kinds + ")");
            var nine = settings.Devices![0];
            var mk2 = settings.Devices[1];
            Check(nine.Radio is { Port: "LAN", NetHost: "192.168.1.30" } && mk2.Radio is { Port: "COM3", NetUser: "operatore" } &&
                  nine.DataKey == "ic9700" && mk2.DataKey == "ic7300" && settings.TxTimeoutSeconds == 120,
                "collegamenti conservati e stesse memorie sul PC di prima");
            Check(settings.Devices[2].Yaesu is { Link: LinkKind.Station, Host: "10.8.0.2", Secret: "abc" } &&
                  settings.Devices[3].Rotor is { Link: LinkKind.Station, Host: "10.8.0.2" } rotor && rotor.Presets is [{ Name: "JA", Degrees: 35 }],
                "FT-991A e rotore della stazione remota, con le direzioni preferite");
            Check(settings.Devices[4].Antenna is { Port: "COM7", StepKHz: 25 } antenna && antenna.Radio == mk2.Id, "l'antenna resta legata alla sua radio");
            Check(File.ReadAllText(Path.Combine(folder, "impostazioni.prima-dei-dispositivi.json")).Contains("Ic9700", StringComparison.Ordinal),
                "resta una copia delle impostazioni precedenti");
            Store.Save("impostazioni.json", settings);
            var saved = File.ReadAllText(Path.Combine(folder, "impostazioni.json"));
            var again = DeviceCatalog.LoadSettings("impostazioni.json");
            Check(!saved.Contains("\"Ic9700\":", StringComparison.Ordinal) && !saved.Contains("\"Ft991\":", StringComparison.Ordinal) &&
                  again.Devices!.Select(d => d.Id).SequenceEqual(settings.Devices.Select(d => d.Id)), "salvate e rilette nel nuovo formato");

            var unused = new AppSettings { Antenna = new AntennaSettings(), Ic9700 = new RadioSettings(), Ft991 = new YaesuSettings() };
            DeviceCatalog.Migrate(unused);
            Check(unused.Devices!.Select(d => d.Kind).SequenceEqual(new[] { DeviceKind.Ic9700 }),
                "antenna e stazione mai configurate non diventano schede");
            var fresh = new AppSettings();
            DeviceCatalog.Migrate(fresh);
            Check(fresh.Devices is { Count: 0 }, "installazione nuova: nessun dispositivo");

            var station = new AppSettings { Devices = new() };
            using (var model = new MainViewModel(station, dispatcher))
            {
                Check(model.HasNoDevices && model.Current == null, "stazione vuota");
                var first = (RadioViewModel)model.Add(DeviceKind.Ic7300);
                var second = (RadioViewModel)model.Add(DeviceKind.Ic7300);
                Check(first.Name == "IC-7300" && second.Name == "IC-7300 2" && first.Device.DataKey != second.Device.DataKey &&
                      !model.HasNoDevices && ReferenceEquals(model.Current, second), "due radio uguali, con nomi e memorie distinti");
                foreach (var radio in new[] { first, second }) radio.Confirm = (_, _) => true;
                await Until(() => first.LinkState == LinkState.Online && second.LinkState == LinkState.Online, 4000);
                first.Tune(7_030_000);
                await Task.Delay(1200);
                Check(first.Frequency == 7_030_000 && second.Frequency != 7_030_000, "le due radio sono indipendenti");

                first.PcMemories.Add(new PcMemoryItem(new PcMemory { Name = "Solo della prima", FrequencyHz = 7_030_000 }, c => c.ToString()));
                first.SaveMemories();
                second.SaveMemories();

                Check(!model.Rename(second, "IC-7300") && !model.Rename(second, "  ") && model.Rename(second, "Portatile") && second.Name == "Portatile",
                    "nomi: né vuoti né doppi");
                var tuner = (AntennaViewModel)model.Add(DeviceKind.Ultrabeam);
                var yaesu = (YaesuViewModel)model.Add(DeviceKind.Ft991a);
                var rotorTab = model.Add(DeviceKind.Rotator);
                Check(string.Join("|", tuner.RadioChoices.Select(c => c.Label)) == "IC-7300|Portatile|FT-991A|Nessuna (solo a mano)",
                    "l'antenna può essere legata a qualunque radio, anche la FT-991A");
                tuner.RadioKey = second.Device.Id;
                Check(ReferenceEquals(tuner.Radio, second), "radio dell'antenna scelta");

                model.Move(rotorTab, -1);
                // Oltre il primo posto non si va.
                model.Move(rotorTab, -10);
                Check(ReferenceEquals(model.Devices[3], rotorTab) && station.Devices![3].Kind == DeviceKind.Rotator &&
                      ReferenceEquals(model.Current, rotorTab), "schede riordinate");

                first.Settings.Port = "COM91";
                yaesu.Device.Yaesu!.ComPort = "COM91";
                await yaesu.ConnectAsync();
                Check(!yaesu.IsOpen && yaesu.Status.Contains("già assegnata", StringComparison.Ordinal), "una porta COM non va a due dispositivi");
                first.Settings.Port = "";
                yaesu.Device.Yaesu.ComPort = "";

                model.Remove(second);
                Check(model.Devices.Count == 4 && tuner.Radio == null && station.Devices!.All(d => d.Name != "Portatile"),
                    "togliendo una radio, l'antenna non resta legata a niente");
                var back = (RadioViewModel)model.Add(DeviceKind.Ic7300);
                Check(back.Device.DataKey == "ic7300old-2", "rimettendola ritrova il suo file di memorie");
            }
            var reloaded = DeviceCatalog.LoadSettings("impostazioni.json");
            using (var model = new MainViewModel(reloaded, dispatcher))
            {
                var radios = model.Radios.ToList();
                Check(model.Devices.Count == 5 && radios[0].PcMemories.Any(m => m.Name == "Solo della prima") &&
                      radios[1].PcMemories.All(m => m.Name != "Solo della prima"), "alla riapertura: stessi dispositivi, ognuno con le sue memorie");
                model.StopAll();
            }
        }
        finally
        {
            Store.ReadOnly = true;
            Store.FolderOverride = previous;
        }
    }
}
