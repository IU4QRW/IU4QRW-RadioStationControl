using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

public sealed partial class RadioViewModel
{
    public string CatHelpText =>
        L.F($"Porte CAT ausiliarie di {Name}: qualunque programma che parla CI-V Icom può usarle.\n\n") +
        L.T("1. In una riga scrivi la descrizione che vuoi e scegli il numero COM che userà il programma.\n") +
        L.T("2. Premi «Attiva»: se la porta non esiste, l'app la crea (Windows chiede l'autorizzazione).\n") +
        L.T("   Con «Crea e attiva tutte» le crei in una volta sola.\n") +
        L.T("3. Nel programma scegli quella COM, come radio «") +
        (Profile.Id == "ic7760" ? "Icom IC-7760" : Profile.HasDualReceiver ? "Icom IC-9700" : Profile.PortableSupply ? "Icom IC-705" : "Icom IC-7300") +
        L.T("», PTT tramite CAT.\n\n") +
        L.T("Ogni porta ha la sua velocità. Con le porte virtuali anche il programma può usarne una qualsiasi.\n") +
        L.T("Il programma può usare il proprio indirizzo CI-V consueto: l'app risponde da quello.\n") +
        L.T("«Eco» va di norma lasciata accesa. La radio deve essere collegata nell'app (USB, rete o demo).\n") +
        L.T("Il cestino elimina da Windows la porta della riga.\n\n") +
        L.T("Per creare le porte serve il driver gratuito com0com, da installare una sola volta: poi non occorre\n") +
        L.T("più aprirlo. Con la radio in rete, per i modi digitali usa un cavo audio virtuale come audio.\n") +
        L.T("STOP TX ferma anche il PTT dei programmi: si riattiva con il pulsante che compare.");

    public string HelpText => UsbHelp +
        (Profile.PortableSupply ? WlanHelp : Profile.Id == "ic7760" ? DeckNetworkHelp : Profile.HasLan ? NetworkHelp : L.T("\n\nQuesta radio si collega solo con il cavo USB."));

    /// <summary>L'IC-705 va in rete via Wi-Fi; l'audio dalla rete si sceglie con «MOD Input = WLAN».</summary>
    private static string WlanHelp => L.T(
        "\n\nCOLLEGAMENTO IN RETE (Wi-Fi, audio sul PC) — sulla radio (i nomi delle voci possono differire):\n" +
        "  • MENU → SET → WLAN Set: collegala alla rete di casa e attiva il controllo remoto («Network Control»);\n" +
        "    crea un utente di rete con nome e password.\n" +
        "  • Nel programma scrivi l'indirizzo della radio e le tre porte come sono nel menu.\n" +
        "  • MENU → SET → Connectors → MOD Input: «DATA OFF MOD» = WLAN (e «DATA MOD» = WLAN per i digitali).\n" +
        "    Con il cavo USB invece le due voci vanno su USB.\n" +
        "  • Se non si collega, premi «Registro»; chiudi RS-BA1, wfview o altri programmi collegati alla radio.\n" +
        "  • Attiva il «Timer TX della radio» (scheda TX): ferma la trasmissione se cade la rete.\n" +
        "Da fuori casa usa una VPN: non aprire le porte della radio su Internet.\n" +
        "L'accordatore è l'AH-705 esterno: «ACCORDA» funziona solo con quello collegato.");

    private string UsbHelp =>
        L.F($"Come preparare {Name} (collegamento con cavo USB)\n\n") +
        L.T("1. Installa sul PC il driver USB di Icom e collega il cavo.\n") +
        L.T("2. Sulla radio apri MENU → SET → Connectors → CI-V e imposta:\n") +
        L.T("     • CI-V USB Port: «Unlink from [REMOTE]»\n") +
        L.T("     • CI-V USB Baud Rate: 115200\n") +
        L.F($"     • CI-V Address: {Profile.DefaultAddress:X2}h (se lo cambi, scrivilo anche qui)\n") +
        L.T("     • CI-V Transceive: ON\n") +
        L.T("3. In MENU → SET → Connectors, lascia «USB SEND» e «USB Keying» su OFF.\n") +
        (Profile.PortableSupply
            ? L.T("4. IC-705 crea due porte COM: per il CI-V usa la «IC-705 Serial Port A» (la trova il pulsante Rileva).\n")
            : Profile.Id == "ic7760"
            ? L.T("4. Il cavo USB va nella presa [USB B] del controller (non nel finale): crea due porte COM, per il CI-V usa quella\n" +
                  "che trova il pulsante Rileva. Controller e finale (RF deck) devono essere già collegati e accoppiati.\n" +
                  "I nomi delle voci di menu possono differire leggermente.\n")
            : Profile.HasDualReceiver
            ? L.T("4. IC-9700 crea due porte COM: per il CI-V usa la porta «A» (la trova il pulsante Rileva).\n")
            : Profile.HasLan
                ? L.T("4. Il pulsante Rileva cerca da solo porta e indirizzo CI-V (B6h o 94h).\n" +
                  "I nomi delle voci di menu della MK2 possono differire leggermente.\n")
                : L.T("4. Il pulsante Rileva cerca da solo porta e indirizzo CI-V (94h).\n")) +
        L.T("\nSenza 115200 baud e «Unlink from [REMOTE]» il waterfall via USB non arriva.\n") +
        L.T("Le radio configurate funzionano insieme.");

    private static string DeckNetworkHelp => L.T(
        "\n\nCOLLEGAMENTO IN RETE (cavo LAN del controller, audio sul PC) — sul controller (i nomi delle voci possono differire):\n" +
        "  • Il cavo di rete del PC va nella presa LAN del controller; controller e finale devono già essere collegati e accoppiati.\n" +
        "  • MENU → SET → Network: indirizzo IP fisso (o prenotato nel router); in «Remote Settings» «Network Control» ON,\n" +
        "    crea «Network User1» con nome e password (almeno 8 caratteri) e annota le tre porte UDP (controllo, seriale, audio).\n" +
        "  • Nel programma scrivi indirizzo, porte, utente e password come sono nel menu.\n" +
        "  • MENU → SET → Connectors → MOD Input: «DATA OFF MOD» = LAN (e «DATA1 MOD» = LAN per i digitali).\n" +
        "  • Se non si collega, premi «Registro»; chiudi RS-BA1, wfview o altri programmi collegati alla radio.\n" +
        "  • Attiva il «Timer TX della radio» (scheda TX): ferma la trasmissione se cade la rete.\n" +
        "Da fuori casa usa una VPN: non aprire le porte della radio su Internet, perché il protocollo Icom non cifra i dati.\n" +
        "Il collegamento di rete dell'IC-7760 non è ancora stato provato su una radio vera.");

    private static string NetworkHelp => L.T(
        "\n\nCOLLEGAMENTO IN RETE (cavo LAN, audio sul PC) — sulla radio:\n" +
        "  • MENU → SET → Network: indirizzo IP fisso (o prenotato nel router), «Network Control» ON;\n" +
        "    crea «Network User1» con nome e password.\n" +
        "  • Nel programma scrivi le tre porte come sono nel menu della radio (controllo, CI-V/seriale, audio).\n" +
        "  • Se non si collega, premi «Registro»: mostra a quale passaggio si ferma (senza utente e password).\n" +
        "  • MENU → SET → Connectors → MOD Input: «DATA OFF MOD» = LAN (e «DATA MOD» = LAN per i digitali).\n" +
        "  • Chiudi RS-BA1, wfview o altri programmi collegati alla radio.\n" +
        "  • Attiva il «Timer TX della radio» (scheda TX): ferma la trasmissione se cade la rete.\n" +
        "Da fuori casa usa una VPN: non aprire le porte della radio su Internet, perché il protocollo\n" +
        "Icom non cifra i dati.");
}
