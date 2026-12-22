using System.Windows.Threading;
using DualRigControl.Cat;
using DualRigControl.Digital;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove della scheda «Log4OM»: la porta CAT che segue la radio della scheda selezionata.</summary>
public static partial class SelfTest
{
    private static async Task TestLog4OmFollow(Dispatcher dispatcher)
    {
        Report.AppendLine("Scheda Log4OM che segue la radio selezionata");
        Check(DeviceCatalog.Info(DeviceKind.Log4OmFollow).DataKey == "log4om" && !DeviceCatalog.IsRadio(DeviceKind.Log4OmFollow) &&
              DeviceCatalog.SharableKinds.All(k => k.Kind != DeviceKind.Log4OmFollow),
            "tipo di dispositivo «Log4OM»: non è una radio e non si condivide dalla stazione remota");

        var settings = new AppSettings { Devices = new() };
        using var model = new MainViewModel(settings, dispatcher);
        var mk2 = (RadioViewModel)model.Add(DeviceKind.Ic7300Mk2);
        var nine = (RadioViewModel)model.Add(DeviceKind.Ic9700);
        var follow = (Log4OmFollowViewModel)model.Add(DeviceKind.Log4OmFollow);
        foreach (var radio in new[] { mk2, nine }) radio.Confirm = (_, _) => true;
        await Until(() => mk2.LinkState == LinkState.Online && nine.LinkState == LinkState.Online, 6000);
        mk2.Tune(14_200_000);
        nine.Tune(144_300_000);
        await Task.Delay(1500);

        // Aperta la scheda «Log4OM» (che non è una radio) resta l'ultima radio vista: l'IC-9700 era l'ultima aggiunta.
        model.SelectedTab = 0;
        var first = ReferenceEquals(follow.Followed, mk2) && follow.FollowedName == "IC-7300MK2";
        model.SelectedTab = 1;
        var second = ReferenceEquals(follow.Followed, nine);
        var answerNine = follow.Handle("FA;");
        model.SelectedTab = 2;
        var kept = ReferenceEquals(follow.Followed, nine);
        model.SelectedTab = 0;
        var answerMk2 = follow.Handle("FA;");
        Check(first && second && kept && answerNine == "FA144300000;" && answerMk2 == "FA014200000;",
            "la scheda Log4OM segue la radio della scheda aperta e sulle altre schede resta l'ultima");

        // I comandi di una FT-991: lettura di frequenza e modo, cambio di frequenza e modo, mai il PTT.
        var ifReply = follow.Handle("IF;");
        var mdReply = follow.Handle("MD0;");
        var reads = ifReply is { Length: 28 } && ifReply.StartsWith("IF000014200000", StringComparison.Ordinal) && ifReply.EndsWith(';') &&
                    mdReply is { Length: 5 } && mdReply == $"MD0{ifReply[21]};" &&
                    follow.Handle("ID;") == "ID0670;" && follow.Handle("TX;") == "TX0;" && follow.Handle("AI;") == "AI0;";
        var set = follow.Handle("FA014250000;") == null && follow.Handle("MD01;") == null;
        await Until(() => mk2.Frequency == 14_250_000 && mk2.ModeName == "LSB", 3000);
        var keyed = follow.Handle("TX1;");
        await Task.Delay(300);
        Check(reads && set && mk2.Frequency == 14_250_000 && mk2.ModeName == "LSB" && keyed == "?;" && !mk2.IsTransmitting &&
              FollowCat.ModeCode("digu") == 'C' && FollowCat.TciMode('C') == "digu",
            $"comandi FT-991: IF, FA, MD0, ID, TX, AI letti; frequenza e modo cambiati nella radio; TX1 rifiutato ({reads} {set} {mk2.Frequency} {mk2.ModeName} {keyed} {ifReply} {mdReply})");
        Check(new Log4OmFollowViewModel(follow.Device, dispatcher).Handle("FA;") == null,
            "senza radio seguita nessuna risposta, come una radio spenta");

        // Una porta vera: il programma scrive «FA;» e riceve la frequenza della radio selezionata.
        var program = new TextPort();
        follow.Cat.DriverInstalled = () => false;
        follow.Cat.CatTransportFactory = _ => program;
        follow.Cat.CatPorts[0].ChoiceKey = CatPortViewModel.AppKeyPrefix + "COM78";
        follow.Cat.CatPorts[0].IsEnabled = true;
        await Until(() => follow.Cat.CatPorts[0].IsActive, 2000);
        model.SelectedTab = 1;
        var onPort = await program.Ask("FA;");
        model.SelectedTab = 0;
        var otherPort = await program.Ask("FA;");
        var ptt = await program.Ask("TX1;");
        Check(follow.Cat.CatPorts.Count == 6 && !follow.Cat.ShowPtt && !follow.Cat.CatAllowPtt && onPort == "FA144300000;" &&
              otherPort == "FA014250000;" && ptt == "?;" && settings.Devices!.Single(d => d.Kind == DeviceKind.Log4OmFollow).Follow!.CatPorts.Count == 6,
            $"sulla porta COM il programma legge la radio della scheda aperta; il PTT non passa; le porte restano nelle impostazioni ({onPort} {otherPort} {ptt} {follow.Cat.CatPorts.Count} {follow.Cat.ShowPtt} {follow.Cat.CatAllowPtt} attiva={follow.Cat.CatPorts[0].IsActive} «{follow.Cat.CatPorts[0].Status}» seguita={follow.FollowedName})");
        follow.Cat.CatPorts[0].IsEnabled = false;

        // TCI (Log4OM con «CAT Engine» TCIProtocol): stesso server delle altre radio, ma sulla radio della scheda aperta.
        follow.StartTci(0);
        model.SelectedTab = 1;
        using var tci = new TciTestClient();
        var connected = await tci.ConnectAsync(follow.Server!.Port);
        var ready = await Until(() => tci.Has("ready;"), 5000);
        var onNine = tci.Has("vfo:0,0,144300000;");
        model.SelectedTab = 0;
        var moved = await Until(() => tci.Has("vfo:0,0,14250000;"), 4000);
        await tci.Send("vfo:0,0,14260000;");
        var tuned = await Until(() => mk2.Frequency == 14_260_000, 4000);
        await tci.Send("trx:0,true,tci;");
        var refused = await Until(() => tci.Has("trx:0,false;"), 3000) && !mk2.IsTransmitting && !nine.IsTransmitting;
        using var web = new TciTestClient();
        var browser = await web.ConnectAsync(follow.Server.Port, "http://pagina.example");
        Check(connected && ready && onNine && moved && tuned && refused && !browser && follow.TciStatus.Contains("collegato", StringComparison.Ordinal),
            $"TCI: Log4OM vede la radio della scheda aperta, la segue cambiando scheda, comanda frequenza e modo, non trasmette ({connected} {ready} {onNine} {moved} {tuned} {refused} {browser} {follow.TciStatus})");
        follow.IsTci = false;
        Check(follow.Server == null && !follow.IsTci && !follow.Device.Follow!.TciEnabled && follow.Device.Follow.TciPort == 40100,
            "il server TCI si spegne e si ricorda; la porta di base è 40100 (la 50001 di Log4OM la usa AnyDesk)");
        var oldDevice = DeviceCatalog.Create(DeviceKind.Log4OmFollow, new List<DeviceSettings>());
        oldDevice.Follow!.TciPort = 50001;
        oldDevice.Follow.TciEnabled = false;
        using var migrated = new Log4OmFollowViewModel(oldDevice, dispatcher);
        Check(migrated.TciPort == 40100 && oldDevice.Follow.TciEnabled, "chi aveva la porta 50001 delle prime versioni passa a 40100 e il TCI si riaccende");
        model.StopAll();
    }
}
