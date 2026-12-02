using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Geo;
using DualRigControl.Knob;
using DualRigControl.Localization;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della versione 1.15: S-meter in punti S, puntamento con il locatore, auto-muto, versione della stazione, modello della manopola.</summary>
public static partial class SelfTest
{
    /// <summary>Alla chiusura, solo se scelto: l'antenna si ritira e il rotore va al parcheggio, e si aspetta che finiscano.</summary>
    private static async Task TestExitActions(Dispatcher dispatcher)
    {
        Report.AppendLine("Alla chiusura: ritira l'antenna e parcheggia il rotore");
        var settings = new AppSettings { Devices = new() };
        var antennaDevice = DeviceCatalog.Create(DeviceKind.Ultrabeam, settings.Devices);
        antennaDevice.Antenna!.Port = AntennaViewModel.Simulator;
        settings.Devices.Add(antennaDevice);
        var rotorDevice = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        rotorDevice.Rotor!.Link = LinkKind.Demo;
        settings.Devices.Add(rotorDevice);
        Check(!new AntennaSettings().RetractOnExit && !new RotorSettings().ParkOnExit, "di base alla chiusura non si muove nulla");

        using var main = new MainViewModel(settings, dispatcher);
        var antenna = (AntennaViewModel)main.Devices[0];
        var rotor = (RotatorViewModel)main.Devices[1];
        antenna.Connect();
        await rotor.ConnectAsync();
        await Until(() => antenna.IsLinked && rotor.RotatorReady, 6000);
        await Until(() => antenna.Status is { Retracted: false, Moving: false }, 6000);
        Check(!main.HasExitActions, "con le opzioni spente non c'è nulla da fare alla chiusura");

        rotor.ParkOnExit = true;
        Check(!main.HasExitActions && !rotor.ParkForExit(), "senza la posizione di parcheggio il rotore non viene mosso");
        antenna.RetractOnExit = true;
        Check(main.HasExitActions, "con «Ritira alla chiusura» acceso e l'antenna collegata la chiusura ha qualcosa da fare");
        settings.Devices[1].Rotor!.ParkDegrees = 100;
        Check(main.HasExitActions, "con le opzioni accese e il parcheggio impostato la chiusura ha qualcosa da fare");

        var texts = new List<string>();
        var finished = await main.RunExitActionsAsync(texts.Add, CancellationToken.None);
        Check(finished && antenna.Status is { Retracted: true } && !antenna.IsBusy && rotor.IsParked && rotor.AzimuthText == "100°",
            $"alla chiusura l'antenna è ritirata e il rotore è a 100° ({texts.LastOrDefault()})");

        // «Chiudi subito» smette di aspettare.
        antenna.Disconnect();
        antenna.Connect();
        await Until(() => antenna.IsLinked, 6000);
        rotor.GoTo(10);
        await Until(() => rotor.AzimuthText == "10°", 8000);
        using var cancel = new CancellationTokenSource(1800);
        var started = Environment.TickCount64;
        var early = await main.RunExitActionsAsync(_ => { }, cancel.Token);
        Check(Environment.TickCount64 - started < 6000, "«Chiudi subito» non aspetta la fine del movimento" + (early ? " (era già finito)" : ""));
        rotor.StopRotor();
        main.StopAll();
    }

    private static void TestVersion115(Dispatcher dispatcher)
    {
        Report.AppendLine("Versione 1.15");

        // S-meter della FT-991A in punti S.
        Check(Scales.YaesuSMeterText(0) == "S0" && Scales.YaesuSMeterText(51) == "S4" && Scales.YaesuSMeterText(81) == "S6" &&
              Scales.YaesuSMeterText(130) == "S9" && Scales.YaesuSMeterText(157) == "S9+12 dB" && Scales.YaesuSMeterText(255) == "S9+60 dB" &&
              Scales.YaesuSMeterDb(0) == -54 && Scales.YaesuSMeterDb(130) == 0,
            "FT-991A: S-meter in punti S (S0, S4, S6, S9, S9+12 dB, S9+60 dB)");
        var settings = new AppSettings { Devices = new() };
        var yaesuDevice = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        using (var yaesu = new YaesuViewModel(yaesuDevice, settings, dispatcher) { AudioEnabled = false })
            Check(yaesu.SMeterText.StartsWith('S') && !yaesu.SMeterText.Contains('%', StringComparison.Ordinal) && yaesu.MainMeterText == "",
                "FT-991A: lo strumento principale non è più una percentuale");

        // Puntamento con il locatore, da Roma a Tokyo (percorso breve e lungo).
        var rotorSettings = new AppSettings { Devices = new() };
        var rotorDevice = DeviceCatalog.Create(DeviceKind.Rotator, rotorSettings.Devices);
        using var rotor = new RotatorViewModel(rotorDevice, rotorSettings, dispatcher);
        rotor.LocatorTargetText = "35.68, 139.69";
        var withoutAntenna = !rotor.TryLocatorBearing(out _, out _, out var noAntenna) && noAntenna.Contains("antenna", StringComparison.Ordinal);
        rotor.PositionText = "JN61fv";
        var shortOk = rotor.TryLocatorBearing(out var shortDegrees, out var shortKm, out _);
        rotor.LongPath = true;
        var longOk = rotor.TryLocatorBearing(out var longDegrees, out var longKm, out _);
        rotor.LongPath = false;
        rotor.LocatorTargetText = "JN61fv";
        var same = !rotor.TryLocatorBearing(out _, out _, out var samePoint) && samePoint.Contains("coincide", StringComparison.Ordinal);
        rotor.LocatorTargetText = "da qualche parte";
        var bad = !rotor.TryLocatorBearing(out _, out _, out var badText) && badText.Contains("locatore", StringComparison.Ordinal);
        rotor.LocatorTargetText = "";
        var empty = !rotor.TryLocatorBearing(out _, out _, out _);
        rotor.LocatorTargetText = "48.2, 16.4";  // Vienna
        var near = rotor.TryLocatorBearing(out var nearDegrees, out var nearKm, out _) && nearDegrees is > 5 and < 40 && nearKm is > 600 and < 900;
        Check(withoutAntenna && shortOk && shortDegrees is > 30 and < 45 && shortKm is > 9750 and < 9950 &&
              longOk && Math.Abs(longDegrees - (shortDegrees + 180) % 360) <= 1 && Math.Abs(longKm - (2 * Math.PI * Geodesy.EarthRadiusKm - shortKm)) < 1 &&
              same && bad && empty && near,
            $"rotore: «Punta» con il locatore (Roma → Tokyo {shortDegrees}° breve, {longDegrees}° lungo; Vienna {nearDegrees}°)");
        rotor.LocatorTargetText = "35.68, 139.69";
        var info = rotor.LocatorTargetInfo;
        rotor.LongPath = true;
        Check(info.Contains($"{shortDegrees}°", StringComparison.Ordinal) && rotor.LocatorTargetInfo.Contains($"{longDegrees}°", StringComparison.Ordinal),
            "rotore: sotto il campo si vede la direzione e cambia con «Percorso lungo»");

        // Auto-muto: solo la radio della scheda aperta suona.
        var audioSettings = new AppSettings { Devices = new() };
        audioSettings.Devices.Add(DeviceCatalog.Create(DeviceKind.Ic7300Mk2, audioSettings.Devices));
        audioSettings.Devices.Add(DeviceCatalog.Create(DeviceKind.Ft991a, audioSettings.Devices));
        using var main = new MainViewModel(audioSettings, dispatcher);
        var first = (IAutoMuteDevice)main.Devices[0];
        var second = (IAutoMuteDevice)main.Devices[1];
        var start = first.IsTabSelected && !second.IsTabSelected;
        main.SelectedTab = 1;
        var swapped = !first.IsTabSelected && second.IsTabSelected;
        var radio = (RadioViewModel)main.Devices[0];
        var yaesuTab = (YaesuViewModel)main.Devices[1];
        radio.AutoMuteUnselected = true;
        yaesuTab.AutoMuteUnselected = true;
        Check(start && swapped && audioSettings.Devices[0].Radio!.AutoMuteUnselected && audioSettings.Devices[1].Yaesu!.AutoMuteUnselected &&
              !new RadioSettings().AutoMuteUnselected && !new YaesuSettings().AutoMuteUnselected,
            "auto-muto: ogni radio sa se la sua scheda è quella aperta; la scelta si salva e di base è spenta");

        // Versione del programma della stazione remota, mostrata dalla base.
        var address = DeviceCatalog.Create(DeviceKind.Ft991a, new List<DeviceSettings>()).Yaesu!;
        var target = new StationTarget(address, DeviceKind.Ft991a);
        var hidden = target.VersionText == "" && !target.VersionDiffers && target.Hint.Contains("VPN", StringComparison.Ordinal);
        target.SetRemote(true, AppInfo.Version);
        var same2 = target.VersionText.Contains(AppInfo.Version, StringComparison.Ordinal) && !target.VersionDiffers;
        target.SetRemote(true, "0.9.0");
        var different = target.VersionText.Contains("0.9.0", StringComparison.Ordinal) && target.VersionText.Contains(AppInfo.Version, StringComparison.Ordinal) &&
                        target.VersionDiffers;
        target.SetRemote(true, "");
        var older = target.VersionText.Contains("non indicata", StringComparison.Ordinal) && target.VersionDiffers;
        target.SetRemote(false, "");
        Check(hidden && same2 && different && older && target.VersionText == "" && target.Hint.Contains("VPN", StringComparison.Ordinal),
            "la base mostra sempre la versione del programma della stazione remota da collegata, e segnala se è diversa o non indicata");

        // La manopola supportata è descritta con marca e modello; un nuovo modello si aggiunge all'elenco.
        var description = KnobModels.Describe();
        Check(KnobModels.Supported.Count >= 1 && description.Contains("Elecrow", StringComparison.Ordinal) &&
              description.Contains("CrowPanel 1.28", StringComparison.Ordinal) && description.Contains("EC3501", StringComparison.Ordinal) &&
              description.Contains("GC9A01", StringComparison.Ordinal) && description.Contains("Altre marche", StringComparison.Ordinal),
            "manopola: marca, modello e componenti descritti nella finestra");
        L.Use(L.English);
        var english = KnobModels.Describe();
        L.Use(L.Italian);
        Check(english.Contains("Brand: Elecrow", StringComparison.Ordinal) && english.Contains("Other brands or models", StringComparison.Ordinal),
            "manopola: descrizione anche in inglese");
    }
}
