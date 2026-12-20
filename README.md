# IU4QRW Radio station Control

**English:** [README.en.md](README.en.md)

Un'unica finestra per più apparati della stazione radio (Windows 10/11 a 64 bit, C#, WPF): **IC-9700**,
**IC-7300MK2**, **IC-7300**, **IC-705**, **IC-7760**, **Yaesu FT-991A**, antenna **Ultrabeam** e **rotore**, anche in una **stazione
remota** collegata con una VPN (più utenti insieme, con accesso completo o in sola ricezione), con porte CAT per Log4OM, WSJT-X e altri programmi, una scheda **FT8 e FT4** in stile WSJT-X e una manopola VFO
facoltativa (CrowPanel). In italiano e in inglese.

> ⚠️ Il programma può mandare una radio in trasmissione e muovere antenne. Molte funzioni sono state provate
> solo con apparati **simulati**: la prima volta ascolta soltanto, poi prova a potenza minima su carico
> fittizio, con il tempo massimo di trasmissione della radio attivo, e sorveglia antenna e rotore.

C'è anche un'**app Android** («IU4QRW Remoto») per telefono e tablet, che comanda solo gli apparati remoti, con
tasti grandi.

## Schermate

Le immagini mostrano apparati simulati.

### Programma per Windows

![Finestra principale con la scheda IC-9700](manuale/img/it/principale.png)

| FT-991A | Rotore con la mappa azimutale |
|---|---|
| ![Scheda FT-991A](manuale/img/it/ft991.png) | ![Scheda del rotore](manuale/img/it/rotore.png) |

![Scheda dell'antenna Ultrabeam](manuale/img/it/antenna.png)

### App Android

<p>
  <img src="manuale/img/it/android-elenco.png" alt="Elenco degli apparati" width="24%">
  <img src="manuale/img/it/android.png" alt="Schermata di una radio" width="24%">
  <img src="manuale/img/it/android-rotore.png" alt="Rotore" width="24%">
  <img src="manuale/img/it/android-antenna.png" alt="Antenna" width="24%">
</p>

## Scaricare

Dalla pagina **[Releases](../../releases)** del progetto:

* **Windows**: il file `…-Setup.exe`;
* **Android** (8 o successivo): il file `IU4QRW-Remoto-…-Android.apk`; aprilo sul telefono e consenti
  l'installazione. Fuori casa serve la VPN.


* Le versioni con l'etichetta **Pre-release** sono **beta**: nuove e non ancora verificate.
* Le versioni senza etichetta sono **stabili** (verificate).

Il programma controlla da sé le versioni nuove: di base **solo quelle stabili**, e ti avvisa soltanto. Dal
pulsante **ⓘ Programma** puoi ricevere anche le beta e scegliere lo scaricamento o l'installazione automatici.
L'installer non è firmato digitalmente: Windows può mostrare l'avviso di SmartScreen. .NET è incluso.

## Manuale

Il **manuale utente**, con le **note di rilascio**, si apre dal programma con il pulsante **? Manuale** o con
**F1**. È anche qui: [`manuale/manuale-it.html`](manuale/manuale-it.html) (scaricalo e aprilo nel browser).

## Compilare

L'app Android è nella cartella [`android`](android/) e si compila con `android\Crea app Android.ps1` (servono il
carico di lavoro .NET «android», Java e l'Android SDK). Il programma per Windows:

1. Apri `IU4QRW-RadioStationControl.slnx` con Visual Studio 2026 (carico di lavoro «Sviluppo di applicazioni
   desktop .NET», .NET 10) e premi **F5**.
2. Per l'installer serve anche **Inno Setup 7** (o 6.3): doppio clic su `installer\Crea installer.cmd`.
   La versione si cambia in `<Version>` nel file del progetto; le novità in `installer\novita.it.txt` e
   `novita.en.txt`. Nella cartella `download` restano l'installer e `ultima-versione.json`.
3. Per pubblicare una versione: `installer\Pubblica installer su GitHub.cmd` apre la pagina «New release»;
   si allegano i due file. Con la spunta **Set as a pre-release** è una beta; togliendola in seguito diventa
   stabile, con lo stesso file.

La prova automatica, con apparati, GitHub e installer finti:
`"IU4QRW Radio station Control.exe" --selftest rapporto.txt`. Aggiungi `--lingua en` per aprire il programma
in inglese senza cambiare la scelta salvata. L'icona è un disegno originale: `--make-icon src\Assets` la
rigenera.

### Testi nelle due lingue

Nel codice i testi sono in italiano, segnati con `L.T("…")`, `L.F($"…")` o, nelle finestre, `{l:T '…'}`;
l'inglese è in `src/Localization/en.json`. `dotnet run --project strumenti\Traduzioni -- verifica .` elenca ciò
che manca o non torna.

## Licenza

Copyright © 2026 IU4QRW. Software libero con licenza **GNU General Public License, versione 3**
([LICENSE](LICENSE)), con un permesso aggiuntivo per i file di .NET ([LICENZA.md](LICENZA.md)). **Nessuna
garanzia e nessuna responsabilità per l'uso** (chi lo usa è responsabile della propria stazione: vedi [LICENZA.md](LICENZA.md)). I componenti di terzi hanno le loro licenze ([THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md),
cartella `licenze`). Il sorgente del firmware della manopola è nella cartella [`firmware`](firmware/).
Icom, Yaesu, Ultrabeam, RemoteQTH, Elecrow e gli altri nomi sono marchi dei rispettivi proprietari; il progetto
non è affiliato a loro né approvato da loro.
