# FT8Decoder

> Questo progetto sta dentro **IU4QRW Radio station Control** (cartella `lib/FT8Decoder`): il programma lo usa, tramite
> `src/Ft8Decoder`, per la scheda «Modi digitali» (FT8 e FT4). Si compila insieme al programma. La DLL Fortran
> (`native/build.ps1`, serve gfortran) è solo per i confronti. In `Ft8QsoSequencer` il programma ha aggiunto `Preview`,
> `SetStep` e `StepName` (i passi Tx1…Tx6 mostrati e scelti dall'operatore). Licenza: GPL 3.0, come WSJT-X.

Libreria .NET per la decodifica e la trasmissione FT8, FT4, Q65, FST4/FST4W, WSPR, JT65, JT9, MSK144 e JT4 basata su **WSJT-X 3.0.2**,
con un banco di prova per confrontarla con `jt9.exe` e con segnali simulati di cui
si conosce il contenuto.

Ci sono due decoder con la stessa interfaccia:

- `WsjtxFt8Decoder`: il codice Fortran originale in una DLL nativa, chiamato via P/Invoke.
  È identico a WSJT-X ed è il riferimento.
- `ManagedFt8Decoder`: il port in C# dell'intero decoder (`ft8_decode` con sync8, ft8b,
  sottrazione, a7, a8). Dà gli stessi risultati della DLL bit per bit, usa più core dentro
  il singolo periodo (3,7 volte più veloce della DLL a depth 3) e ha lo stato per istanza,
  quindi più istanze possono lavorare in parallelo. Usa ancora FFTW
  (`libfftw3f-3.dll`), ma non la DLL Fortran.

## Struttura

```
FT8Decoder.slnx                Soluzione Visual Studio 2026 / dotnet
native/
  build.ps1                    Compila ft8wsjtx.dll e ft8sim.exe con gfortran (MinGW-w64)
  capi/ft8_capi.f90            API C esportata (ft8w_decode, ...) - stessa sequenza di jt9
  capi/ft4_capi.f90            API C FT4 (ft4w_decode, genft4, stadi del decoder)
  capi/ft4_gen_tx.f90          Copia di gen_ft4wave per la trasmissione a 48 kHz (vedi sotto)
  capi/crc_c.c                 CRC14/13/10 senza Boost
  capi/q65_capi.f90            API C Q65 (q65w_decode, genq65, genwave, codec QRA, stadi del decoder)
  capi/fst4_capi.f90           API C FST4/FST4W (fst4w_decode, genfst4, gen_fst4wave, LDPC(240,*), stadi)
  capi/wspr_capi.c/.f90        wsprd.c originale (main rinominato, righe di ALL_WSPR.TXT catturate), genwspr, osdwspr
  capi/jt65_capi.f90           API C JT65 (jt65w_decode, gen65, packmsg/unpackmsg, Reed-Solomon, stadi del decoder)
  capi/jt9_capi.f90            API C JT9 (symspec come la GUI + jt9_decode, gen9, jt9fano, stadi del decoder)
  capi/msk_capi.f90            API C MSK144 (mskrtd via hspec come la GUI, genmsk, BP (128,90)/(32,16), stadi del decoder)
  capi/jt4_capi.f90            API C JT4 (wav11 + jt4_decoder%decode con le righe della media, gen4, encode4, extract4, stadi)
  capi/pk77_capi.f90           Azzeramento delle tabelle hash di packjt77 (prove indipendenti fra loro)
  wsjtx/lib/...                Sottoinsieme non modificato dei sorgenti WSJT-X 3.0.2 (GPLv3)
  fftw/libfftw3f-3.dll         FFTW 3 (dalla distribuzione WSJT-X)
  bin/                         Output: ft8wsjtx.dll, libfftw3f-3.dll, ft8sim.exe
src/Ft8Decoder/                Libreria C# (net10.0, x64)
  WsjtxFt8Decoder.cs           Decode(samples, utc, options) -> List<Ft8Decode> (DLL Fortran)
  ManagedFt8Decoder.cs         Stessa interfaccia, tutto in C# (port di ft8_decode)
  Ft8RealtimeDecoder.cs        Flusso continuo di campioni -> decodifiche (FT8 41/47/50 simboli, FT4 a 6,048 s,
                               Q65, FST4/FST4W, WSPR e JT65 all'istante di decodifica di WSJT-X, Q65 con la media dei periodi)
  Ft8Encoder.cs                Messaggio -> toni -> forma d'onda (genft8/genft4/genq65/genfst4/genwspr/gen65 + gen_ft8wave/
                               gen_ft4wave/genwave/gen_fst4wave e il Modulator per WSPR e JT65)
  Ft8Transmitter.cs            Trasmissione temporizzata (periodi pari/dispari, PTT, Tune)
  Audio/WaveInSource.cs        Cattura dalla scheda audio (winmm, 12 kHz mono, nessuna dipendenza)
  Audio/WaveOutSink.cs         Uscita audio (winmm, 48 kHz mono) con partenza a un'ora precisa
  WavFile.cs                   Lettura/scrittura WAV 16 bit mono
  Codec/                       Port C#: CRC14, LDPC(174,91) BP/OSD, packjt77
  Dsp/                         Port C#: sync8, ft8b, sottrazione, a7/a8, downsampling,
                               forma d'onda GFSK, linea di base, binding FFTW
  WsjtxReference.cs            Routine originali della DLL, per i confronti
tools/Ft8Bench/                Banco di prova (gen / run / selftest)
tools/Ft8Listen/               Esempio: decodifica dalla scheda audio o da WAV riprodotti
testdata/sim/                  Periodi simulati + file .truth.txt
testdata/sim-weak/             Periodi con segnali deboli (−23…−19 dB) per le AP
```

## Build

Requisiti: .NET SDK 10+, gfortran MinGW-w64 x86_64 nel PATH
(`winget install BrechtSanders.WinLibs.POSIX.UCRT`).

```powershell
.\native\build.ps1                 # flag Release di WSJT-X (-O3 -fbounds-check ...)
.\native\build.ps1 -Fast           # senza bounds-check, -march=x86-64-v3
dotnet build FT8Decoder.slnx -c Release
```

La DLL dipende solo da `KERNEL32` e `libfftw3f-3.dll`: il runtime gfortran è linkato
staticamente.

## Uso

```csharp
using Ft8Decoder;

short[] audio = WavFile.ReadPcm16Mono12k("231219_134500.wav");
var opts = new Ft8DecodeOptions { Depth = 3, RxFrequencyHz = 1500, MyCall = "IU4XXX" };
foreach (var d in WsjtxFt8Decoder.Decode(audio, 134500, opts))
    Console.WriteLine(d);   // SNR  DT  Freq  [aN]  messaggio
```

`utc` (hhmmss) serve a distinguere i periodi pari e dispari: le decodifiche a7 usano
i messaggi del periodo precedente con la stessa parità. Il decoder nativo ha stato
globale, per cui le chiamate vengono serializzate.

Con il decoder C# lo stato è nell'istanza; i periodi vanno passati in ordine:

```csharp
using var dec = new ManagedFt8Decoder();
foreach (var d in dec.Decode(audio, 134500, opts))
    Console.WriteLine(d);
```

### Tempo reale

`Ft8RealtimeDecoder` riceve un flusso continuo di campioni (12000 Hz, 16 bit). Li allinea ai
periodi UTC di 15 s e decodifica ogni periodo quando sono arrivati 41, 47 e 50 simboli
(11,8 s, 13,5 s e 14,4 s dall'inizio), come WSJT-X. Le decodifiche girano in ordine su un
thread dedicato, quindi `Write` non blocca la cattura audio.

```csharp
using Ft8Decoder;
using Ft8Decoder.Audio;

using var rt = new Ft8RealtimeDecoder(new Ft8DecodeOptions { MyCall = "IU4XXX", RxFrequencyHz = 1500 });
rt.Decoded += d => Console.WriteLine(d);        // hhmmss SNR DT Freq messaggio
using var audio = new WaveInSource(WaveInSource.FindDevice("USB Audio CODEC"));
audio.DataAvailable += (samples, firstSampleUtc) => rt.Write(samples, firstSampleUtc);
audio.Start();
// ... durante il QSO: rt.Options = rt.Options with { HisCall = "K1ABC", HisGrid = "FN42", QsoProgress = 2 };
```

- **Orologio.** Ogni blocco porta l'ora UTC del primo campione. Le posizioni si contano sui
  campioni. Lo scostamento rispetto alle ore dichiarate viene mediato; oltre
  `ClockToleranceSeconds` (50 ms) il flusso si riallinea, inserendo zeri o sovrascrivendo.
  Un salto oltre `ResyncSeconds` (0,2 s), per esempio campioni persi, riallinea subito.
  L'orologio del PC deve essere sincronizzato con NTP, come per WSJT-X.
- **`WaveInSource`.** Non passa l'ora grezza di consegna di ogni blocco. Conta i campioni e
  stima l'origine come minimo del ritardo sulle ultime due finestre di 5 s. In questo modo le
  ore sono stabili e seguono la deriva dell'orologio della scheda. `LatencySeconds` corregge
  un ritardo fisso dell'ingresso, se noto.
- **Partenza a periodo iniziato.** I campioni mancanti valgono zero e i passaggi già scaduti
  si saltano.
- **Eventi.** `Decoded`, `StageCompleted` (durata e attesa in coda di ogni passaggio),
  `PeriodStarted`, `Error`. `Options` si può cambiare in qualunque momento: vale dal
  passaggio successivo. `Flush()` e `WaitIdle()` servono per i flussi finiti.

Chi gestisce da sé i campioni può chiamare direttamente `DecodeStage(iwave, utc, nzhsym,
opts, callback)` con nzhsym = 41, 47 e 50 (zeri oltre nzhsym×3456 campioni).

Esempio completo:

```powershell
$l = ".\tools\Ft8Listen\bin\Release\net10.0-windows\Ft8Listen.exe"
& $l devices                                          # elenco degli ingressi
& $l listen --device "USB Audio CODEC" --mycall IU4XXX -v
& $l play testdata\sim --speed 1                      # WAV riprodotti come flusso in tempo reale
& $l tx "CQ IU4XXX JN54" --freq 1500 --slot even --device "USB Audio CODEC" --level 0.3
& $l tune --freq 1500 --seconds 10 --device "USB Audio CODEC"
& $l tx "CQ IU4XXX JN54" --freq 1500 --wav 260101_120000.wav   # su file, senza audio
```

`selftest --only stream` verifica che il flusso dia esattamente le decodifiche del decoder a
file sulla stessa sequenza di periodi. I periodi vengono passati in blocchi di lunghezza
casuale, in quattro scenari:

- flusso continuo;
- ore con ±20 ms di rumore;
- partenza a metà periodo;
- buco di 0,3 s.

Esiti: `testdata/sim` 81 casi, `testdata/sim-weak` 41 casi, 0 differenze in entrambi.
Un'ulteriore prova simula una scheda audio veloce di 300 ppm: lo scarto resta entro circa
50 ms e ogni periodo ha i suoi tre passaggi.

### Trasmissione

Si fa come in WSJT-X:

1. `genft8` trasforma il messaggio in 77 bit e 79 toni (pack77, LDPC, mappa Gray, Costas).
2. `gen_ft8wave`, in modalità reale, genera la forma d'onda GFSK a 48 kHz.
3. Il modulatore fa partire l'audio 0,5 s dopo l'inizio del periodo (DT = 0 per chi riceve).

```csharp
var enc = new Ft8Encoder { MyCall = "IU4XXX" };
var msg = enc.Encode("CQ IU4XXX JN54");          // msg.Sent = testo effettivamente codificato
using var tx = new Ft8Transmitter(new WaveOutSink(WaveOutSink.FindDevice("USB Audio CODEC")), disposeSink: true)
{
    Level = 0.3,                                // ampiezza 0..1 del fondo scala
    TxDelaySeconds = 0.2,                       // PTT prima dell'audio
};
using var radio = new IcomCiv("COM7");           // CI-V, vedi "Controllo CAT"
tx.Ptt += on => radio.SetPtt(on);               // oppure VOX
var r = await tx.TransmitAsync(msg, 1500, Ft8Slot.Even);
```

- **Sequenza.** `Ft8Slot.Even` corrisponde a :00/:30, `Odd` a :15/:45; con `null` si usa il
  primo periodo utile.
- **Partenza in ritardo.** Se si parte in ritardo, entro `MaxLateStartSeconds` (2 s), si salta
  l'inizio del segnale come fa il modulatore di WSJT-X. Oltre, si aspetta il periodo
  successivo.
- **Apertura dell'uscita.** `WaveOutSink` apre il dispositivo prima dell'ora di partenza e
  poi aspetta l'istante esatto, con un'attesa che finisce in rotazione. `LatencySeconds`
  compensa un ritardo fisso dell'uscita.
- **Tune.** `TuneAsync` emette un tono fisso, per regolare livello e ALC.
- **Testo trasmesso.** Come in WSJT-X, il testo libero è limitato a 13 caratteri e i
  nominativi tra `<>` viaggiano come hash. Controllare `msg.Sent`.

`selftest --only tx` verifica tre cose:

- `genft8` contro la DLL su 1093 messaggi (corpus e casuali, con MyCall e DxCall diversi):
  testo inviato, i3.n3, 77 bit e 79 toni;
- `gen_ft8wave` reale a 48000, 44100 e 12000 Hz su 100 forme d'onda: tutti i campioni sono
  identici al bit;
- andata e ritorno: messaggi sintetizzati a 48 kHz, portati a 12 kHz con rumore (SNR da −14 a
  −4 dB) e otto segnali per periodo. Criterio: frequenza entro 2,5 Hz (0,4 toni) e DT entro
  0,08 s, con al massimo due segnali persi su 48 (con alcune sequenze casuali due segnali deboli non si decodificano, né in C# né in WSJT-X). La stima di frequenza del decoder, identica a
  WSJT-X, sbaglia di 1–2 Hz con il rumore. Su 20 semi diversi le prove passano tutte.

Infine i periodi scritti con `Ft8Listen tx --wav` vengono decodificati da DLL, C# e da `jt9`
di WSJT-X 3.1.0 installato, con DT 0,0 e frequenza esatta.

**Prova in tempo reale sul cavo virtuale.** `Ft8Listen tx` trasmette su VB-Audio "CABLE-A
Input" e `Ft8Listen listen` riceve da "CABLE-A Output".

| Prova | Esito |
|---|---|
| Tre periodi di fila | DT 0,07–0,08 s a 700, 1500 e 2300 Hz, frequenza esatta |
| Partenza 1,4 s in ritardo | Inizio saltato, messaggio decodificato con DT 0,1 |
| Temporizzazione | PTT 0,2 s prima dell'audio; audio a +0,500 s; PTT rilasciato a fine segnale (+13,14 s) |

Gli 0,07–0,08 s sono il ritardo complessivo di uscita più ingresso del motore audio di
Windows. Rientrano ampiamente nella tolleranza di FT8. Se serve, si possono compensare con
`WaveOutSink.LatencySeconds` e `WaveInSource.LatencySeconds`.

### Controllo CAT (Icom CI-V)

`Ft8Decoder.Radio.IcomCiv` comanda le radio Icom con il protocollo CI-V: IC-7300MK2, IC-7300,
IC-705, IC-9700, IC-7760 e simili. Segue le scelte di IU4QRW-RadioStationControl:

- controller F4h;
- stesso parser di trame: la collisione FC o un FE a metà trama scartano la trama in corso;
- si ignorano l'eco dei propri comandi, le trame transceive (destinatario 00h) e quelle per
  altri controller;
- per le letture la risposta valida è quella il cui corpo inizia con il comando inviato;
- timeout di 2 s, con un nuovo tentativo.

La porta seriale si apre con le API di Windows, senza pacchetti esterni. È 8N1, senza controllo
di flusso, con **DTR e RTS sempre spenti**: sulle Icom USB possono essere configurati come PTT
o tasto CW.

```csharp
using var radio = new IcomCiv("COM7");              // 38400 baud; indirizzo cercato da solo (B6h = IC-7300MK2)
radio.SetFrequencyHz(14_074_000);
radio.SetMode(IcomMode.Usb, data: true);            // USB-D, filtro 1
long f = radio.ReadFrequencyHz();
radio.SetPtt(true); /* ... */ radio.SetPtt(false);  // 1C 00 01 / 1C 00 00
```

- **Indirizzo.** Se non è indicato, si cerca con il comando di sola lettura 19 00. Si provano
  prima gli indirizzi predefiniti (B6h, 94h, A4h, A2h, B2h, 98h, 88h), poi il broadcast 00h.
- **Radio spenta.** Un'Icom spenta ma con l'USB collegato risponde NG a tutto, anche a 19 00.
  In quel caso compare un messaggio esplicito; la radio non viene accesa da programma.
- **Sicurezza.**
  - Se si è mai andati in trasmissione, `Dispose` rilascia sempre il PTT.
  - `Ft8Transmitter` lo rilascia nel `finally`; se il rilascio fallisce, solleva l'evento
    `PttError`.
  - Un errore su PTT ON interrompe la trasmissione.
- **DATA MOD.** In USB-D la radio prende la modulazione dalla sorgente scelta nel menu
  MOD Input > DATA MOD. Se è LAN (come la imposta RadioStationControl per il lavoro in rete),
  va in TX con potenza zero.
  - `SelectUsbDataModulation()` la porta su USB solo se serve e mai in trasmissione.
  - `RestoreDataModulation()`, chiamato anche da `Dispose`, la rimette com'era.
  - I codici per modello sono quelli di `IcomAudioMenu`: MK2 1A 05 00 85, IC-7300 00 67,
    IC-9700 01 16, IC-705 01 19, IC-7760 01 30.
  - In Ft8Listen: opzione `--usbmod`; `cat` mostra il valore attuale.
- **Porta condivisa.** Se RadioStationControl è aperto e occupa la porta della radio, si usa
  una delle sue porte CAT com0com. Il PTT passa allora dalle sue sicurezze: STOP TX e tempo
  massimo.

```
Ft8Listen cat --cat COM7                                  # stato: modello, frequenza, modo, PTT
Ft8Listen cat --cat COM7 --dial 14074000 --usbd          # imposta 20 m FT8, USB-D
Ft8Listen tx "CQ IU4QRW JN54" --cat COM7 --usbmod --device "USB Audio Device" --slot even
```

`selftest --only cat` prova `IcomCiv` contro una radio simulata, con 300 cicli
frequenza/modo, PTT, Echo Back ON e OFF e BCD. Disturbi simulati:

- trame transceive;
- collisioni FC;
- byte spuri;
- risposte per altri controller;
- risposte spezzate;
- trame perse;
- NG, radio spenta e radio muta.

Prova sull'IC-7300MK2 reale (COM7, solo comandi di lettura):

- risponde dall'indirizzo B6h a ogni velocità (baud automatico), con Echo Back disattivato;
- da spenta: NG a ogni comando, riconosciuto correttamente;
- da accesa:
  - lettura e impostazione di 14,074 MHz USB-D in 183 ms;
  - PTT via CAT con tune di 3 s: ON e OFF regolari, ricezione verificata dopo.
- Con DATA MOD = LAN, potenza zero. Con `--usbmod` DATA MOD passa da LAN a USB e torna LAN
  alla fine.
`MaxDegreeOfParallelism` (predefinito: numero di processori logici) limita i thread usati
dentro un periodo; con 1 il decoder lavora in sequenza. Il risultato è lo stesso in entrambi i
casi.

### Sequenza automatica del QSO

`Ft8QsoSequencer` sceglie il prossimo messaggio (Tx1…Tx6) dai messaggi ricevuti, come "Auto Seq"
di WSJT-X. Non usa audio né radio:

- `OnDecode(periodo, decodifica)` riceve le decodifiche;
- `Next(inizioPeriodo)` va chiamato all'inizio di ogni periodo e restituisce cosa trasmettere,
  oppure null;
- `QsoLogged` segnala un QSO completato.

| Ricevuto dal corrispondente | Risposta |
|---|---|
| chiamata (con o senza locatore) | Tx2, rapporto = SNR con cui lo si riceve |
| rapporto | Tx3, R + rapporto |
| R + rapporto | Tx4, RR73 (o RRR), QSO registrato |
| RRR / RR73 | Tx5, 73, QSO registrato |
| 73 | fine, senza trasmettere |

- **Ripetizioni.** Se il corrispondente ripete il suo messaggio, non ci ha sentiti: si ripete il
  nostro. Senza risposta si rinuncia dopo `MaxRepeats` trasmissioni (5).
- **Fine del QSO.** Dopo RR73 o 73 senza repliche il QSO è finito. Con `ContinueCq` si torna a
  chiamare CQ.
- **Chiamanti.** Mentre si chiama CQ si risponde al chiamante più forte; chi manda subito il
  rapporto ha la precedenza.
- **Periodo.** Si trasmette sempre nel periodo opposto a quello del corrispondente. Con
  `Call(dx)` senza periodo si aspetta di sentirlo.
- **Nominativi composti** (PJ4/K1ABC), come `genStdMsgs` di WSJT-X:
  - Tx1, Tx4 e Tx5 sono di tipo 4: il composto per intero, l'altro tra `<>`;
  - Tx2 e Tx3 sono di tipo 1, con il composto tra `<>`;
  - niente locatore.
- **Decodifica AP.** `QsoProgress` dà lo stato 0..5 per l'AP, come nQSOProgress.

```
Ft8Listen qso --mycall IU4QRW --mygrid JN54 --cq --slot even --in 3 --out 2 --freq 1750 \
              --cat COM7 --usbmod --max-qso 1 --adif ft8.adi
Ft8Listen qso --mycall IU4QRW --mygrid JN54 --call PD9JPV --in 3 --out 2 --cat COM7 --usbmod
Ft8Listen qso ... --dry-run          # decodifica e mostra le decisioni, senza audio né PTT
```

**Funzionamento del comando `qso`.**

- **Decisione.** Si decide appena il periodo precedente è decodificato per intero (passaggio a
  50 simboli), al più tardi 0,6 s dopo l'inizio del periodo.
- **Decodifica.** Le opzioni AP (HisCall, HisGrid, QsoProgress, frequenza RX) seguono il QSO.
- **Arresto.** Il programma si ferma:
  - dopo `--max-qso` QSO;
  - con `--call`, a fine sequenza;
  - fuori da un QSO, dopo `--watchdog` minuti (6), come il Tx watchdog di WSJT-X.
- **Log.** I QSO vanno in ADIF (`--adif`), con banda e frequenza prese dalla radio via CAT.

`selftest --only qso` verifica:

- il parser dei messaggi;
- le sequenze esatte con due stazioni simulate:
  - standard;
  - RRR;
  - RR73 perso;
  - rinuncia;
  - nominativo composto in tutti e due i versi;
  - /P.
- 2000 QSO con perdite casuali dallo 0 al 50% dei messaggi, con questo risultato:
  - nessun log incoerente: rapporti diversi da quelli scambiati, o un QSO registrato senza che
    l'altro abbia avuto i dati;
  - nessuna sequenza che non termina.

Ogni messaggio passa dal codificatore FT8. Il testo ricevuto è quindi quello che stamperebbe il
decoder.

Prova dal vivo con `--dry-run`, ricevendo dall'IC-7300MK2: decisione tra 0,3 e 0,45 s prima
dell'inizio del periodo, con il periodo precedente già decodificato.

## Banco di prova

```powershell
$b = ".\tools\Ft8Bench\bin\Release\net10.0\Ft8Bench.exe"
& $b gen testdata\sim --files 20 --signals 15 --snr -24:-4     # banda affollata simulata
& $b run testdata\sim --depth 3 -v                             # DLL vs C# vs jt9 vs verità
& $b run testdata\sim --depth 3 --no-jt9 --profile             # tempi per modulo del C#
& $b run testdata\sim --depth 3 --threads 1                    # C# in sequenza
& $b run "C:\Users\<utente>\AppData\Local\WSJT-X\save"         # registrazioni reali
```

Le registrazioni reali si ottengono da WSJT-X con *Save → Save all*.

### Risultati di riferimento (19/12/2026, depth 3, 20 periodi × 15 segnali, SNR −24…−4 dB)

| | Decodifiche | Rispetto alla verità | Decodifiche false | ms/periodo |
|---|---|---|---|---|
| ft8wsjtx.dll (flag WSJT-X) | 257 | 257/300 (85.7%) | 0 | ~1950 |
| ft8wsjtx.dll `-Fast` | 257 | 257/300 (85.7%) | 0 | ~1875 |
| jt9.exe 3.1.0 installato | 257 | 257/300 (85.7%) | 0 | ~3200* |
| `ManagedFt8Decoder` (C#, 16 thread) | 257 | 257/300 (85.7%) | 0 | ~530 |
| `ManagedFt8Decoder` (C#, 1 thread) | 257 | 257/300 (85.7%) | 0 | ~1190 |

Le decodifiche coincidono messaggio per messaggio in tutti i 20 file. Il decoder C# coincide
con la DLL anche in SNR, DT, frequenza, sync, tipo AP e qualità (20 periodi su 20).
\* Il tempo di jt9 include l'I/O dei file e il suo timer interno.
Macchina: Xeon W-2245 (8 core, 16 thread).

Altre profondità e segnali deboli (ms per periodo; decodifiche uguali per DLL, C# e jt9):

| Dati | depth | Decodifiche | DLL | C# | jt9* |
|---|---|---|---|---|---|
| `testdata/sim` | 2 | 245/300 | 531 | 375 | 1143 |
| `testdata/sim` | 1 | 235/300 | 320 | 197 | 900 |
| `testdata/sim-weak` | 3 | 35/60 | 1493 | 304 | 2833 |

## Port in C# (`src/Ft8Decoder/Codec`)

| Modulo | File C# | Originale WSJT-X | Stato |
|---|---|---|---|
| CRC14 | `Crc14.cs` | `crc14`, `get_crc14`, `chkcrc14a` | identico |
| Codifica LDPC(174,91) | `Ldpc174_91.cs` | `encode174_91` | identico |
| Decodifica BP + OSD | `Ldpc174_91Decoder.cs` | `decode174_91` | identico (anche `dmin` bit per bit) |
| Messaggi a 77 bit | `MessagePacker77.cs` | `packjt77` (`pack77`/`unpack77`, tabelle hash) | identico |
| Ricerca candidati | `Dsp/Sync8.cs` | `sync8` | identico (candidati e `sbase` bit per bit) |
| Demodulazione e decodifica di un candidato | `Dsp/Ft8b.cs`, `Dsp/Ft8Downsampler.cs` | `ft8b`, `ft8_downsample`, `sync8d`, `normalizebmet`, `ft8apset` | identico (messaggio, SNR, f1, DT, passo, AP, `dmin`, toni) |
| Toni e nominativi standard | `Codec/Ft8Tones.cs` | `get_ft8_tones_from_77bits`, `stdcall` | identico |
| Linea di base del rumore | `Dsp/SpectrumBaseline.cs` | `get_spectrum_baseline`, `baseline`, `polyfit`, `determ`, `pctile`, `shell`, `nuttal_window` | identico |
| Sottrazione dei segnali | `Dsp/SignalSubtractor.cs`, `Dsp/Ft8Wave.cs` | `subtractft8`, `gen_ft8wave`, `gfsk_pulse`, `peakup` | identico (tutti i 180000 campioni bit per bit) |
| Decodifica a7 e a8 | `Dsp/Ft8ListDecoder.cs` | `ft8_a7d`, `ft8_a8d`, `genft8`, `getmsg`, `twkfreq1`, `smo121`, `db` | identico |
| Decoder completo | `ManagedFt8Decoder.cs` | `ft8_decode` (41/47/50, passate, dedup, `ft8_a7_save`, tabelle a7) | identico (tutti i campi di ogni decodifica) |

`WsjtxReference` espone le routine originali della DLL (`ft8w_pack77`, `ft8w_unpack77`,
`ft8w_set_calls`, `ft8w_encode174_91`, `ft8w_decode174_91`, `ft8w_sync8`, `ft8w_ft8apset`, `ft8w_ft8b`,
`ft8w_subtractft8`, `ft8w_gen_ft8wave`, `ft8w_a7d`, `ft8w_a8d` in `capi/ft8_capi_test.f90`).
`--only decode,msg,ldpc,sync8,ft8b,sub,a7a8` sceglie i gruppi e `--wav <cartella>` i file.
Il confronto si lancia così:

```powershell
& $b selftest --n 2000 --seed 12345 -v
```

Ogni gruppo confronta il port C# con la DLL WSJT-X; risultati (19/12/2026, semi 12345 e 777):

- CRC14 + codifica: 8000 messaggi casuali, 0 differenze.
- `unpack77` su 12000 parole casuali di 77 bit (tutti i tipi i3/n3), con tabelle hash condivise: 0 differenze.
- `pack77`/`unpack77` sui 49 messaggi di prova di WSJT-X, più casi limite e 2000 messaggi casuali, con nrx 0/1 e diversi MyCall/DxCall: 0 differenze.
- `decode174_91` su 2000 parole BPSK rumorose (Eb/N0 1–5 dB, AP casuale, maxosd −1…3, norder 0…4): 0 differenze in tipo, errori, `dmin` e parola di codice.

Sono esclusi circa 20 messaggi per seme. Su quei messaggi `pack77_3`/`pack77_4` di WSJT-X
leggono variabili non inizializzate (`nserial`, `c11`, `n12`), quindi il risultato dipende
dallo stack (ad esempio `K1ABC W9XYZ 73 GL`). Il port usa 0/spazi e lo segnala con
`MessagePacker77.LastPackUndefined`.

Nel fuzz di `unpack77`, qualche caso su 10000 produce in WSJT-X caratteri di controllo
(memoria non inizializzata) dove il port mette spazi. Il test li conta a parte.

### Prestazioni di `decode174_91`

Le ottimizzazioni non cambiano il risultato, che resta identico al bit:

- **OSD**: la generatrice è tenuta come bitset (righe a 3×64 bit, colonne `UInt128`) e
  l'eliminazione di Gauss lavora per colonne.
- **Codifica dei candidati**: sfrutta la linearità, encode(m0⊕mi) = c0 ⊕ encode(mi), dove
  mi ha al massimo 5 bit, al posto di 91×174 XOR per candidato.
- **Somme pesate**: si fanno solo sui bit a 1, in ordine crescente, come nel Fortran.
- **BP**: array piatti e tabelle di indici precalcolate.

Tempi su 6000 parole (seme 777, in ms, totale per configurazione):

| maxosd / norder | C# | WSJT-X (gfortran -O3) |
|---|---|---|
| −1 / 0 (solo BP) | 123 | 110 |
| 0 / 1 | 177 | 206 |
| 0 / 2 | 136 | 224 |
| 2 / 2 | 145 | 252 |
| 3 / 3 | 279 | 982 |
| 1 / 4 | 1577 | 8519 |
| **Totale** | **2571** | **10463** |

Il BP puro è circa il 10% più lento: lo domina `tanh`, che deve restare identico a quello di
gfortran. L'OSD è da 1,5 a 5 volte più veloce.

### `sync8`: FFT e funzioni matematiche

Il port usa la stessa `libfftw3f-3.dll` di WSJT-X (FFTW 3.3.10), con il flag di four2a
(`FFTW_ESTIMATE_PATIENT`) e la FFT reale in place: FFTW sceglie lo stesso algoritmo, quindi
il risultato è identico al bit. Anche `cosf`, `log10f`, `tanhf` e `_hypot` sono quelli della
UCRT di Windows, la stessa della DLL: `abs(complex)` di gfortran diventa `(float)_hypot(re, im)`
come in mingw.

Il confronto (`selftest`) usa i 20 WAV di `testdata/sim`, ciascuno in 7 varianti:

- banda 200–4000 Hz;
- `syncmin` 2,1;
- limiti da correggere (50–5000 Hz);
- banda stretta ±20 Hz come *nagain*;
- dati azzerati dopo 41×3456 e 47×3456 campioni, come le decodifiche anticipate;
- valori frazionari, come dopo la sottrazione dei segnali.

C'è anche un periodo di silenzio, dove la correlazione dà NaN. In tutto sono 141 casi e
circa 31600 candidati, con 0 differenze.

La correlazione Costas è vettorizzata con `Vector<float>` su frequenze adiacenti. Ogni corsia
esegue le stesse operazioni nello stesso ordine del codice scalare. Le somme
`sum(s(i:i+12:2,m))` sono precalcolate una volta per ogni coppia (i, m). Una chiamata impiega
circa 12 ms in C# contro circa 17 ms in WSJT-X.

### `ft8b`

Il test usa i 20 WAV di `testdata/sim`. Per ogni file legge tutti i candidati di `sync8` e varia:

- MyCall/HisCall, spesso presi dal messaggio più debole della verità perché le AP trovino qualcosa;
- `nQSOProgress` 0–5;
- AP attive o no;
- `ncontest` 0–8;
- `ndepth` 2/3;
- `imetric` 1/2;
- `nzhsym` 41/50;
- *nagain*;
- frequenze RX/TX.

Risultato: 5218 candidati, 364 decodifiche, 0 differenze in f1, DT, nbadcrc, passo, tipo AP,
errori, `dmin`, messaggio, SNR e toni. Su `testdata/sim-weak` (10 periodi × 6 segnali, da −23 a
−19 dB) ci sono 820 candidati e 36 decodifiche, di cui 5 con AP: anche qui 0 differenze.
`ft8b` in C# impiega circa la metà del tempo del Fortran (3,9 s contro 7,3 s su 5218 candidati).

gfortran traduce `cmplx(cos(x),sin(x))` in `sincosf` e `abs(complex)` in `cabsf`, che sono di
mingw. Su 36 milioni di campioni ho verificato che danno gli stessi valori di
`sinf`/`cosf` della UCRT e di `(float)_hypot`. `MOD` sui reali usa `fprem`, cioè il resto
esatto, come `%` in C#.

Ci sono due differenze di struttura, che non cambiano il risultato:

- La sottrazione del segnale (`lsubtract`) la fa il chiamante con `Ft8bResult.Tones`. Nel
  Fortran avviene subito prima del calcolo dell'SNR, che non usa `dd0`. Avviene anche quando
  la decodifica viene poi scartata dal controllo finale (nsync ≤ 10 e SNR < −25 dB):
  `Ft8bResult.ReachedValid` lo segnala.
- `twkfreq1` è omesso, perché il suo risultato viene sovrascritto dalla seconda chiamata a
  `ft8_downsample`.

### Sottrazione, a7/a8 e decoder completo

`subtractft8` ricostruisce il segnale decodificato (forma d'onda GFSK da `gen_ft8wave`),
ne stima l'ampiezza complessa con un filtro passa-basso in frequenza (FFT di 180000 punti) e
lo sottrae. Il port usa la stessa FFTW e `erff` della UCRT per l'impulso gaussiano. Il test
sottrae i messaggi della verità con frequenza e DT leggermente sbagliati, con e senza
affinamento del DT, e confronta tutti i 180000 campioni: 340 sottrazioni, 0 differenze.

`ft8_a7d` e `ft8_a8d` sono confrontati su coppie di nominativi della verità (anche CQ,
nominativi tra `<>`, nominativi assenti, griglie diverse): 310 casi, 191 decodifiche a7 e 9 a8,
0 differenze in DT, frequenza, errori, `dmin`, messaggio, SNR e `plog`.

`selftest --only decode` confronta il decoder completo con la DLL sulla stessa sequenza di
periodi (va eseguito per primo, con lo stato della DLL ancora vuoto):

- tutti i periodi in ordine, depth 3 con AP;
- coppie di periodi seguite da copie indebolite delle stesse (MyCall/HisCall/HisGrid da un
  messaggio della verità): fanno scattare a7;
- periodi in cui il messaggio di HisCall è sotto la soglia della decodifica normale: fanno
  scattare a8;
- depth 1 e 2, con e senza AP.

Risultati: `testdata/sim` 58 periodi, 597 decodifiche (29 a7, 1 a8); `testdata/sim-weak`
44 periodi, 88 decodifiche (1 a7, 6 a8). Tutti i campi di tutte le decodifiche sono identici.

Alcuni comportamenti di WSJT-X sono riprodotti così come sono:

- Se a nzhsym = 41 non decodifica niente, a nzhsym = 50 lavora sul buffer di nzhsym = 47,
  senza gli ultimi 3 simboli.
- La callback delle decodifiche a7 riporta il `sync` dell'ultimo candidato esaminato.
- Il segnale viene sottratto anche quando ft8b scarta poi la decodifica per SNR troppo basso.

Tempi delle singole routine (C# contro WSJT-X): `ft8_a7d` circa 2 volte più veloce,
`subtractft8` alla pari (dominano le FFT), `ft8_a8d` circa il 10% più lento.

### Parallelismo dentro il periodo

WSJT-X elabora i candidati uno dopo l'altro, e ogni decodifica sottrae il proprio segnale
prima del candidato successivo. Il port usa più core solo dove l'ordine non cambia il
risultato:

- **ft8b.** Dentro una passata ft8b legge i campioni solo attraverso la FFT lunga di
  `ft8_downsample`, calcolata al primo candidato. Quindi tutti i candidati della passata si
  possono demodulare in parallelo sui campioni di inizio passata. L'unico stato condiviso è
  il packer (tabelle hash dei nominativi), che `unpack77` aggiorna. Ogni thread lavora su una
  copia del packer e registra le chiamate a `unpack77`. Poi, in ordine di candidato, le
  chiamate si rigiocano sul packer vero. Se un esito è diverso, il candidato si rifà in
  sequenza. Sottrazioni, eliminazione dei doppioni e callback restano in ordine. Anche la
  forma d'onda di riferimento della sottrazione si prepara nel thread del candidato.
- **a7.** Nel ciclo a7 i campioni non cambiano, quindi lo schema è lo stesso: si rigiocano
  `pack77` e `unpack77` di `genft8`. Le voci che `ft8_a7_save` marca con −98 durante il ciclo
  vengono saltate al momento del commit, come nel Fortran.
- **a8.** I 206 messaggi si preparano in ordine (pack77/genft8). La ricerca di ritardo e
  frequenza si fa in parallelo, e il migliore si sceglie in ordine (vince il primo a parità).
- **Sottrazione.** Le tre prove `sqf(−90, +90, 0)` dell'affinamento del DT sono indipendenti
  e girano in parallelo, ciascuna con le proprie FFT. Le forme d'onda delle sottrazioni a 47 e
  50 si calcolano tutte in anticipo.
- **sync8.** Gli spettri dei 372 passi e la correlazione Costas sono divisi tra i thread. La
  linea di base si calcola nel frattempo.

Non si usano i piani multithread di FFTW. Si è provato: con 2 e 4 thread le uscite delle FFT
da 180000 punti cambiano negli ultimi bit e il guadagno è minimo. Le FFT eseguite in
parallelo usano invece piani distinti a un thread, che danno risultati identici.

Profilo a depth 3 su `testdata/sim`, in ms per periodo (`run --profile`):

| | sync8 | ft8b | sottrazioni | a7 | totale |
|---|---|---|---|---|---|
| sequenziale (prima del parallelismo) | 77 | 682 | 380 | 98 | 1239 |
| 16 thread | 42 | 184 | 251 | 50 | 530 |

Ora il tempo è dominato dalle sottrazioni, che sono sequenziali per natura: ognuna modifica
quasi tutto il buffer. `selftest --only decode` è stato eseguito con 16 thread, con 1 thread
e forzando il ripiego in sequenza di tutte le speculazioni (variabile d'ambiente
`FT8_FORCE_MISS=1`): in tutti e tre i casi i risultati sono identici alla DLL. Sui dati di
prova nessuna speculazione è mai stata rifatta.

Più periodi o più ricevitori si possono elaborare in parallelo, con un'istanza di
`ManagedFt8Decoder` ciascuno.

## FT4

Il modo FT4 (periodi di 7,5 s) è portato con lo stesso metodo di FT8: le routine Fortran di
`lib/ft4` e `lib/ft4_decode.f90` sono esportate dalla DLL (`ft4_capi.f90`) e ogni stadio C# è
confrontato con loro al bit.

| Fortran | C# |
|---|---|
| `genft4`, `get_ft4_tones_from_77bits` | `Codec/Ft4Tones.cs` (rvec, LDPC(174,91), Gray 4-FSK, 4 Costas 4x4) |
| `gen_ft4wave` (complessa e reale) | `Dsp/Ft4Wave.cs` (GFSK BT = 1, una rampa all'inizio e una alla fine) |
| `getcandidates4`, `ft4_baseline` | `Ft4Decoder.GetCandidates4` |
| `ft4_downsample` (666,67 Hz) | `Ft4Decoder.Downsample` |
| `sync4d`, `twkfreq1` | `Ft4Decoder.Sync4d` |
| `get_ft4_bitmetrics` | `Ft4Decoder.Bitmetrics` |
| `subtractft4` | `Ft4Decoder.Subtract` |
| `ft4_decode` (3 passaggi, AP 1..6, BP+OSD) | `Ft4Decoder.Decode` |

Come nella DLL si usano `powf`, `log10f` e `_hypot` della UCRT e FFTW con gli stessi piani.

Nota: `gen_ft4wave` calcola l'impulso GFSK solo alla prima chiamata, con l'nsps di quella
chiamata (variabile SAVE). In WSJT-X trasmissione (48 kHz, nsps 2304) e sottrazione (12 kHz,
nsps 576) non si incontrano mai nello stesso processo; nella DLL di riferimento la versione
per la trasmissione è quindi una copia separata (`gen_ft4wave_tx`). Il port C# tiene un impulso
per ogni nsps e non ha questo vincolo.

Tempi come in WSJT-X: decodifica sui primi 21×3456 campioni (6,048 s), audio di trasmissione a
0,3 s dall'inizio del periodo (il segnale ricevuto ha quindi DT ≈ −0,15 s), RR73 sempre.
In FT4 la decodifica a priori è sempre attiva, come in WSJT-X.

Uso dalla libreria:

```csharp
using var rt = new Ft8RealtimeDecoder(options, mode: DigitalMode.Ft4);   // periodi da 7,5 s
var enc = new Ft8Encoder(DigitalMode.Ft4) { MyCall = "IU4QRW" };
var msg = enc.Encode("CQ IU4QRW JN54");                                    // 103 toni, msg.Mode = Ft4
await transmitter.TransmitAsync(msg, 1500, Ft8Slot.Even);                  // audio a 0,3 s
var seq = new Ft8QsoSequencer("IU4QRW", "JN54") { Mode = DigitalMode.Ft4 };
```

e da Ft8Listen con `--mode ft4` (`listen`, `play`, `tx`, `qso`). In `play` i nomi dei file
WSJT-X FT4 (`..._000007.wav` per il periodo delle 00:00:07,5) sono riportati al periodo giusto.

Prove (`Ft8Bench selftest --only ft4tx,ft4rx,ft4rt`):

- `ft4tx`: genft4 su 1096 messaggi, toni da 77 bit casuali, forme d'onda complesse a 12 kHz e
  reali a 48 kHz: 1376 casi, 0 differenze.
- `ft4rx`: periodi simulati con 1..12 segnali e rumore. Si confrontano getcandidates4 (savg,
  sbase, candidati), ft4_downsample, sync4d (anche ai bordi), bitmetrics, subtractft4 e la
  decodifica completa (messaggio, SNR, DT, frequenza, sync, qualità, tipo AP) con profondità,
  stato del QSO e AP diversi. Su 300 periodi (3 semi): circa 63.000 casi, 0 differenze,
  1762 decodifiche identiche.
- `ft4rt`: flusso continuo in `Ft8RealtimeDecoder` (stesse decodifiche della decodifica per
  periodi), calendario dei periodi da 7,5 s, onda di trasmissione uguale a WSJT-X e ricevuta
  con il DT atteso, e un QSO FT4 completo (CQ, chiamata, rapporti, RR73, 73, log) tra due stazioni
  simulate con audio, rumore e decoder veri.

## Q65

Q65 (periodi di 15, 30, 60, 120 e 300 s, sottomodi A..E, 85 simboli a 65 toni) è portato con
lo stesso metodo: `lib/qra/q65` (Fortran e C di Nico Palermo IV3NWV) e `lib/q65_decode.f90`
sono nella DLL (`q65_capi.f90`) e ogni stadio C# è confrontato con loro al bit.

| WSJT-X | C# |
|---|---|
| `qra15_65_64_irr_e23`, `q65.c`, `qracodes.c`, `pdmath.c`, `npfwht.c` | `Codec/Q65Codec.cs` (codice QRA(15,65) su GF(64) con CRC-12, decodifica a scambio di messaggi con AP, lista di parole note, metrica fast-fading gaussiana/lorentziana, Es/No) |
| tabelle del codice e dei profili di fading | `Codec/Q65Tables.g.cs` (generato dai sorgenti C) |
| `genq65` | `Codec/Q65Tones.cs` (22 simboli di sincronismo, tono = simbolo + 1) |
| `q65_set_list`, `q65_set_list2` | `Codec/Q65Lists.cs` (fino a 206 messaggi attesi per la decodifica "q3") |
| `genwave` | `Dsp/FskWave.cs` (FSK a fase continua) |
| `q65_decode`, modulo `q65` (`q65_dec0`, `ccf_85`, `ccf_22`, `q65_snr`, media, storico), `q65_loops`, `q65_ap`, `ana64`, `spec64`, `twkfreq` | `Dsp/Q65Decoder.cs` |

Il decoder conserva fra i periodi lo stesso stato di WSJT-X: spettri mediati delle sequenze
pari e dispari ("q3n", "q0n"...), storico delle decodifiche (decodifica manuale), lista dei
corrispondenti in modalità contest NA VHF, e anche le maschere AP rimaste dai passaggi
precedenti, che WSJT-X riusa quando `q65_ap` non le riassegna. Il port riproduce anche le
particolarità di WSJT-X che cambiano i risultati (la prima parola della lista azzerata da
`q65_enc`, le curve di sincronismo normalizzate due volte, `i0` modificato da `q65_snr`...).

Velocità: le operazioni elemento per elemento della decodifica QRA (WHT a 64 punti, prodotti,
scalature) e di `ccf_85` sono vettoriali (AVX); le somme restano sequenziali, quindi i risultati
non cambiano. Su 188 periodi simulati il port impiega 132 s contro i 240 s della DLL (1,8 volte
più veloce), con decodifiche identiche al bit.

Tempi come in WSJT-X: decodifica a 13,8 / 27,6 / 56,4 / 117,5 / 296,6 s dall'inizio del periodo
(15 / 30 / 60 / 120 / 300 s), audio di trasmissione a 0,5 s (periodi fino a 30 s) o a 1 s.

```csharp
var q65 = new Q65DecodeOptions { TrPeriod = 60, SubMode = 0, Ntol = 50, Depth = 16 | 128 };   // media + azzeramento automatico
using var rt = new Ft8RealtimeDecoder(options, mode: DigitalMode.Q65, q65: q65);
rt.Decoded += d => Console.WriteLine(d.Q65);            // SNR, DT, frequenza, messaggio, q0..q5 (+ periodi mediati)
var enc = new Ft8Encoder(DigitalMode.Q65, trPeriod: 60, subMode: 0) { MyCall = "IU4QRW" };
var msg = enc.Encode("CQ IU4QRW JN54");                 // 85 toni, msg.TrPeriod = 60
await transmitter.TransmitAsync(msg, 1000, Ft8Slot.Even); // audio a 1 s
var seq = new Ft8QsoSequencer("IU4QRW", "JN54") { Mode = DigitalMode.Q65, TrPeriod = 60 };
```

Da Ft8Listen: `--mode q65 [--period 60] [--submode A]` con `listen`, `play`, `tx`, `qso`; in
ricezione anche `--ntol`, `--avg` (media dei periodi) e `--drift` (ricerca della deriva).
Le righe di decodifica usano `:` e il tipo `q0`..`q5` come la Band Activity di WSJT-X.
In `play` si leggono anche i nomi `aammgg_hhmm.wav` dei periodi da 60 s in su.

Prove (`Ft8Bench selftest --only q65tx,q65rx,q65rt`):

- `q65tx`: genq65 su migliaia di messaggi, codifica QRA, genwave a 12 e 48 kHz, metrica
  fast-fading, decodifica con e senza AP, decodifica a lista con verosimiglianza e Es/No,
  `q65_set_list`: 0 differenze.
- `q65rx`: stadi (ana64, twkfreq, spec64) e decodifica completa di periodi simulati
  (15..120 s, sottomodi A..E, 1..3 segnali, AP con stato del QSO, lista "q3", deriva con
  `max_drift` 10 e 50, EME, decodifica singola e manuale, media di 5 periodi, contest NA VHF).
  Si confrontano messaggio, SNR, snr1, DT, frequenza, tipo, periodi mediati, candidati e
  contatori della media. Su 4 semi: 401 casi, 225 decodifiche (q0, q1, q2, q3 e mediate),
  0 differenze.
- `q65rt`: flusso continuo in `Ft8RealtimeDecoder` (Q65-30A e Q65-60B con la media: stesse
  decodifiche della decodifica dei periodi troncati all'istante di WSJT-X e della DLL),
  calendario, toni e onda a 48 kHz uguali a WSJT-X e ricevuti con DT 0, e un QSO Q65-15A
  completo tra due stazioni simulate con decoder veri.

Nota per le prove: `four2a` di WSJT-X pianifica le FFT sull'indirizzo del buffer; a un buffer
non allineato a 16 byte FFTW assegna un piano senza SIMD. Per confrontare uno stadio isolato
(`ana64`) la DLL va quindi chiamata con memoria allineata, come gli allocatable Fortran.

## FST4 e FST4W

FST4 (periodi di 15, 30, 60, 120, 300, 900 e 1800 s) e FST4W (da 120 s in su, messaggi WSPR) hanno
160 simboli 4-FSK GFSK con 5 blocchi di sincronismo da 8 simboli; FST4 porta 77 bit + CRC24 in un
LDPC(240,101), FST4W 50 bit + CRC24 in un LDPC(240,74). `lib/fst4` e `fst4_decode.f90` sono
nella DLL (`fst4_capi.f90`) e ogni stadio C# è confrontato con loro al bit.

| WSJT-X | C# |
|---|---|
| `get_crc24`, `encode240_101`, `encode240_74`, `decode240_101`, `decode240_74`, `bpdecode240_*`, `osd240_101`, `fastosd240_74` | `Codec/Ldpc240.cs` (BP + OSD; per il codice a 74 bit l'OSD veloce a due basi con sindrome parziale) |
| matrici dei due codici | `Codec/Ldpc240Tables.g.cs` (generato dai sorgenti Fortran) |
| `genfst4`, `get_fst4_tones_from_bits` | `Codec/Fst4Tones.cs` |
| `gen_fst4wave` | `Dsp/Fst4Wave.cs` (GFSK BT = 2, rampe di nsps/4) |
| `fst4_decode` (`blanker`, `get_candidates_fst4`, `fst4_baseline`, `fst4_downsample`, `get_fst4_bitmetrics`, `sync_fst4`, `fst4_sync_search`, ipotesi a priori, lista FST4W) | `Dsp/Fst4Decoder.cs` |

Lo stato fra i periodi è quello di WSJT-X: la lista dei nominativi FST4W già decodificati
(`fst4w_calls.txt` in WSJT-X, qui in memoria: `Fst4Decoder.WsprCalls`) permette le
decodifiche a 50 bit dei segnali più deboli. Il port riproduce anche le particolarità che
cambiano i risultati (il ciclo che toglie gli spazi iniziali in `genfst4` ne toglie troppi, la
matrice dell'OSD a 101 bit costruita solo alla prima chiamata, `unpack77` chiamato anche sulle
decodifiche scartate, l'ordine delle somme dello spettro...).

Velocità: su 141 casi simulati il port impiega 17,4 s contro i 27,1 s della DLL (1,6 volte più
veloce), con decodifiche identiche al bit.

Tempi come in WSJT-X: decodifica dopo 39 / 85 / 187 / 387 / 1003 / 3107 / 6232 blocchi da
0,288 s (11,2 / 24,5 / 53,9 / 111,5 / 288,9 / 894,8 / 1794,8 s per i periodi da 15 a 1800 s),
audio di trasmissione a 1 s (0,5 s in FST4-15), onda a 48 kHz con il tono 0 sulla frequenza TX.

```csharp
var fo = new Fst4DecodeOptions { TrPeriod = 60, Ntol = 100 };   // banda da Options.Min/MaxFrequencyHz
using var rt = new Ft8RealtimeDecoder(options, mode: DigitalMode.Fst4, fst4: fo);
rt.Decoded += d => Console.WriteLine(d.Fst4);            // SNR, DT, frequenza, messaggio, aN
var enc = new Ft8Encoder(DigitalMode.Fst4, trPeriod: 60) { MyCall = "IU4QRW" };
var msg = enc.Encode("CQ IU4QRW JN54");                 // 160 toni, msg.Bits = 101 bit
var w = new Ft8Encoder(DigitalMode.Fst4W, 120).Encode("IU4QRW JN54 30");   // FST4W: 74 bit
await transmitter.TransmitAsync(msg, 1000, Ft8Slot.Even);
```

Da Ft8Listen: `--mode fst4 [--period 60]` e `--mode fst4w [--period 120]` con `listen`, `play`,
`tx`, `qso`; in ricezione `--flow`/`--fhigh` (banda FST4, default 600..1400 Hz), `--ntol`,
`--nb` (soppressore di disturbi, -1 = automatico) e `--single`. Le righe usano "`" come WSJT-X
e "?" in colonna 37 per le decodifiche a priori di bassa qualità.

Prove (`Ft8Bench selftest --only fst4tx,fst4rx,fst4rt`):

- `fst4tx`: CRC24, codifica dei due codici, genfst4 su migliaia di messaggi FST4 e FST4W,
  gen_fst4wave reale a 48 kHz e complessa a 12 kHz, decodifica BP + OSD con e senza AP
  (Keff 91, 66, 50; maxosd e ordine variabili; anche LLR di solo rumore): 0 differenze.
- `fst4rx`: stadi (blanker + FFT, candidati, baseline, sottocampionamento, ricerca del
  sincronismo, metriche di bit) e decodifica completa di periodi simulati come `fst4sim`
  (15..900 s, 1..4 segnali, AP con stato del QSO, FST4W con la lista a 50 bit, soppressore di
  disturbi manuale e automatico, ritardo EME, decodifica singola). Su 3 semi: 297 casi,
  0 differenze.
- `fst4rt`: flusso continuo in `Ft8RealtimeDecoder` (FST4-15 e FST4-60 anche contro la DLL,
  FST4W-120), calendario, toni, bit e onda a 48 kHz uguali a WSJT-X e ricevuti con DT 0, e un
  QSO FST4-15 completo tra due stazioni simulate con decoder veri.

## WSPR

WSPR-2 (periodi di 120 s, 162 simboli a 4 toni da 8192/12000 s, codice convoluzionale K = 32
r = 1/2) in WSJT-X è decodificato da `wsprd`, un programma C separato che legge il WAV del periodo.
`wsprd.c` (con `wsprd_utils`, `wsprsim_utils`, `fano`, `jelinek`, `nhash`, `metric_tables` e
`osdwspr.f90`) è nella DLL senza modifiche: `capi/wspr_capi.c` lo include rinominando `main` e
intercetta la `fprintf` della riga di ALL_WSPR.TXT per avere i valori esatti di ogni decodifica.

| WSJT-X | C# |
|---|---|
| `genwspr`, `wqencode`, `encode232`, `inter_wspr` | `Codec/WsprMessage.cs` (`GenWspr`, `WqEncode`), `Codec/WsprCodec.cs` |
| `nhash`, `fano`, `metric_tables`, `deinterleave`, `unpk_`, `get_wspr_channel_symbols` | `Codec/WsprCodec.cs` (`WsprFano`), `Codec/WsprMessage.cs` (`Unpk`, `WsprHashTable`) |
| `osdwspr` | `Codec/WsprOsd.cs` |
| `wsprd.c` (`readwavfile`, ricerca dei candidati, `sync_and_demodulate`, `noncoherent_sequence_detection`, Fano/OSD con jitter, `subtract_signal2`, 3 passate) | `Dsp/WsprDecoder.cs` |
| `Modulator::readData` (WSPR non ha un'onda precalcolata) | `Ft8Encoder.SynthesizeWspr` / `SynthesizeWsprPcm16` |

Opzioni come le passa WSJT-X: Fast `-qB`, Normal `-C 500 -o 4`, Deep `-C 500 -o 4 -d`
(`WsprOptions.ForDepth`). La tabella dei nominativi (`hashtable.txt`) resta in memoria in
`WsprDecoder.HashTable` e si può caricare e salvare nello stesso formato. Le FFT sono quelle di
wsprd (FFTW_ESTIMATE, fuori posto); la wisdom di wsprd non cambia i piani in ESTIMATE ed è
disattivata nella DLL (la FFTW della distribuzione usa un'altra CRT per i `FILE*`).

Tempi come in WSJT-X: decodifica dopo 396 blocchi da 0,288 s (114,048 s; wsprd usa 114 s),
audio di trasmissione a 1 s dall'inizio dei minuti pari. In trasmissione la frequenza è il centro
del segnale (la "Tx" di WSJT-X, tono 0 a −2,197 Hz); l'onda riproduce riga per riga il Modulator
(FSK a fase continua in doppia precisione, `sin` della UCRT, `qRound`, chiusura esponenziale
finale). Il Modulator è C++/Qt e non è nella DLL, quindi l'onda è confrontata con una sintesi
indipendente e con le decodifiche, non al bit con WSJT-X.

```csharp
using var rt = new Ft8RealtimeDecoder(new Ft8DecodeOptions { Depth = 3 }, mode: DigitalMode.Wspr) { WsprDialMHz = 14.0956 };
rt.Decoded += d => Console.WriteLine(d.Wspr!.ConsoleLine());   // 1000 -26  0.0  14.097034  0  I6SPU EA44 40
var msg = new Ft8Encoder(DigitalMode.Wspr).Encode("IU4QRW JN54 30");   // 162 toni, msg.Bits = 50 bit
await transmitter.TransmitAsync(msg, 1500, Ft8Slot.Even);              // 1500 Hz = centro del segnale
```

Da Ft8Listen: `--mode wspr` con `listen`, `play` e `tx` (`--dial` in Hz per le frequenze RF; con
`-v` le righe nel formato di ALL_WSPR.TXT, che `--log` scrive sempre). Il QSO non c'è, come in WSPR.

Prove (`Ft8Bench selftest --only wsprtx,wsprrx,wsprrt`):

- `wsprtx`: nhash, codifica e interleaving, tabella delle metriche, Fano (successo e timeout),
  OSD, genwspr, unpk_ e get_wspr_channel_symbols con la tabella dei nominativi: 4745 casi,
  0 differenze.
- `wsprrx`: readwavfile, sincronismo (modi 0 e 1), rilevazione non coerente a blocchi,
  sottrazione, e decodifica completa di periodi simulati (fino a 8 stazioni, tipi 1/2/3 con hash,
  deriva, molti segnali vicino alla soglia, le tre profondità) contro `wsprd` della DLL, compresa
  la `hashtable.txt` finale. Su 6 semi e oltre 250 periodi: 0 differenze, incluse decodifiche
  OSD, di terza passata e a blocchi. Il port è circa 1,8 volte più veloce di wsprd.
- `wsprrt`: toni dell'encoder uguali a genwspr, onda del Modulator contro una sintesi
  indipendente, periodi trasmessi con `Ft8Encoder` e decodificati in flusso da
  `Ft8RealtimeDecoder`, periodo per periodo da `WsprDecoder` e da `wsprd`: risultati identici,
  frequenza = centro TX, DT ≈ 0, calendario dei periodi.

## JT65

JT65 (periodi di 60 s, 126 simboli da 4096/11025 s, 63 simboli dati a 64 livelli + sincronismo,
Reed-Solomon (63,12) su GF(64), messaggi da 72 bit di packjt) è il ramo 
mode = 65 di
decoder.f90. I sorgenti JT65 di WSJT-X 3.0.2 sono nella DLL senza modifiche (compreso il decoder
soft Reed-Solomon di Franke e Taylor trsdap.c con decode_rs.c di Karn, compilati con
-DBIGSYM=1 come in WSJT-X); capi/jt65_capi.f90 esporta jt65_decode e i singoli stadi.

| WSJT-X | C# |
|---|---|
| packmsg, unpackmsg, mtmsg, chkmsg (packjt) | Codec/Jt65Message.cs |
| s_encode (wrapkarn), decode_rs, graycode65, interleave63, gen65 | Codec/Jt65Codec.cs |
| jt65_decode, symspec65, lat65, sync65 (xcor, slope), decode65a (ilbig, il6521, fc65b, chisq65, ccf2, twkfreq65), decode65b, extract (demod64a, chkhist, getpp), trsdap.c, subtract65 | Dsp/Jt65Decoder.cs |
| Modulator::readData per JT65 (sync a Tx, spaziatura 11025/4096 × 1/2/4) | Ft8Encoder.SynthesizeJt65 / SynthesizeJt65Pcm16 |

Lo stato che il Fortran conserva fra le chiamate (SAVE e COMMON: chisq65 che riusa csx se i
parametri non cambiano, ccf2, xcor, la sindrome statica di decode_rs, i piani e il filtro di
ilbig, param/s3a di jt65_mod) è replicato per istanza, perché cambia i risultati. Il
generatore pseudo-casuale delle erasure di trsdap è lo stesso LCG di 32 bit. Le parti VHF/UHF
(
exp_decode +64: hint65, avg65, 
flip, larghezza) e la "deep search" con CALL3.TXT non sono
portate: il decoder segnala NotSupportedException.

Tempi come in WSJT-X: decodifica dopo 174 blocchi da 0,288 s (50,112 s), audio di trasmissione a
1 s dall'inizio del minuto; la frequenza di trasmissione è il tono di sincronismo. In HF i
parametri sono quelli di WSJT-X (profondità 3 con 4 passate e sottrazione, 1000 tentativi del
decoder soft, banda 200..2700 Hz, sottomodi A, B, C).

```csharp
using var rt = new Ft8RealtimeDecoder(new Ft8DecodeOptions { Depth = 3, MinFrequencyHz = 200, MaxFrequencyHz = 2700 },
                                      mode: DigitalMode.Jt65);
rt.Decoded += d => Console.WriteLine(d.Jt65!.Value.ConsoleLine(1200));   // 1200 -21  0.3 1214 #  CQ IU4QRW JN54
var msg = new Ft8Encoder(DigitalMode.Jt65, subMode: 0).Encode("CQ IU4QRW JN54");   // 126 toni, msg.Bits = 72 bit
await transmitter.TransmitAsync(msg, 1270, null);                                  // 1270 Hz = tono di sincronismo
```

Da Ft8Listen: `--mode jt65 [--submode A..C]` con `listen`, `play` e `tx` (`--flow`/`--fhigh` per la
banda, `--single` per la sola frequenza `--rx` ± `--ntol`). Il QSO automatico JT65 non c'è ancora.

Prove (`Ft8Bench selftest --only jt65tx,jt65rx,jt65rt`):

- jt65tx: packmsg, unpackmsg (anche su parole casuali di 72 bit), Reed-Solomon, interleaving,
  Gray e gen65 contro la DLL: oltre 800000 casi su 5 semi, 0 differenze.
- jt65rx: extract (demod64a + decoder soft RS, con "birdie") su spettri sintetici, symspec65,
  sync65 (normale e robusto) e jt65_decode completo su periodi simulati (fino a 6 stazioni,
  deriva, sottomodi A, B, C) contro la DLL: 0 differenze su 6 semi. Il port è circa 1,35 volte più
  veloce della DLL.
- jt65rt: toni dell'encoder uguali a gen65 (A, B, C e messaggi brevi), onda del Modulator contro
  una sintesi indipendente, periodi trasmessi con Ft8Encoder e decodificati in flusso da
  Ft8RealtimeDecoder, periodo per periodo da Jt65Decoder e dalla DLL: risultati identici,
  frequenza = tono di sync, DT ≈ 0, calendario dei periodi.

## JT9

JT9 (periodi di 60 s, 85 simboli da 6912/12000 s, 16 di sincronismo e 69 dati a 8 toni, codice
convoluzionale K = 32 r = 1/2 con decodifica di Fano, messaggi da 72 bit di packjt come JT65)
è il ramo mode = 9 di decoder.f90. Il decoder lavora sugli spettri ss che la GUI calcola con
symspec ogni mezzo simbolo durante la ricezione: capi/jt9_capi.f90 riproduce questa sequenza
(173 chiamate, finestra "Low sidelobes" come il default di WSJT-X) e poi chiama jt9_decode.

| WSJT-X | C# |
|---|---|
| gen9, entail, encode232, interleave9, jt9fano, ano232 | Codec/Jt9Codec.cs |
| symspec (parte per il decoder), jt9_decode, sync9, softsym (downsam9, peakdt9, fc9/shft, chisq, twkfreq, symspec2, chkss2) | Dsp/Jt9Decoder.cs |
| Modulator::readData per JT9A (sync a Tx, spaziatura 12000/6912) | Ft8Encoder.SynthesizeJt9 / SynthesizeJt9Pcm16 |

Come in WSJT-X, chisq riusa lo spettro corretto se i parametri non cambiano e shft non
azzera la coda per spostamenti negativi. Solo JT9A: i sottomodi larghi B..H (decode9w) e JT9 fast
non sono portati. Decodifica dopo 173 blocchi da 0,288 s (49,8 s), prima intorno alla frequenza RX
con soglie più basse, poi nella banda; audio di trasmissione a 1 s, frequenza = tono di sincronismo.

```csharp
using var rt = new Ft8RealtimeDecoder(new Ft8DecodeOptions { Depth = 3, RxFrequencyHz = 1500 }, mode: DigitalMode.Jt9);
rt.Decoded += d => Console.WriteLine(d.Jt9!.Value.ConsoleLine(1200));   // 1200 -24  0.4 1503 @  CQ IU4QRW JN54
var msg = new Ft8Encoder(DigitalMode.Jt9).Encode("CQ IU4QRW JN54");      // 85 toni, msg.Bits = 72 bit
```

Da Ft8Listen: `--mode jt9` con `listen`, `play` e `tx`. Prove (`Ft8Bench selftest --only jt9tx,jt9rx,jt9rt`):
gen9, interleave9 e jt9fano (anche a limite di cicli e su simboli nulli), symspec, sync9, softsym e
jt9_decode completo su periodi simulati (3 profondità, con e senza finestra), flusso in tempo reale,
onda del Modulator: 0 differenze su 4 semi. Il port è circa 1,4 volte più veloce della DLL.

## MSK144

MSK144 (meteor scatter: frame di 72 ms, 144 bit a 2000 baud con toni 1000/2000 Hz, LDPC (128,90)
con CRC13 sui messaggi da 77 bit di FT8; MSK40 per i messaggi brevi `<CALL1 CALL2> R+06` con
LDPC (32,16) e hash dei nominativi) è decodificato in continuo: la GUI chiama hspec ogni 3584
campioni (0,3 s) e hspec passa a mskrtd gli ultimi 7168. capi/msk_capi.f90 riproduce questa
sequenza (`mskw_period`) ed esporta anche mskrtd e i singoli stadi.

| WSJT-X | C# |
|---|---|
| genmsk_128_90, genmsk40, encode_128_90, encode_msk40, bpdecode128_90, bpdecode40, chkcrc13a | Codec/Msk144Codec.cs (`Msk144Codec`, `Ldpc128_90`, `Ldpc32_16`, `Crc13`) |
| mskrtd, analytic, msk144spd/msk40spd, msk144sync/msk40sync, tweak1, msk144decodeframe/msk40decodeframe, msk144signalquality (effetti), update_msk40_hasharray | Dsp/Msk144Decoder.cs |
| Modulator::readData in modo fast (m_nsps = 6) | Ft8Encoder.SynthesizeMsk144 / SynthesizeMsk144Pcm16 |

Dettagli che contano per l'identità al bit:

- In tempo reale hspec passa a mskrtd `id2(k-7167:k)`: l'ultimo campione non è ancora arrivato
  ed è 0. `Msk144Decoder.DecodeAt` e `mskw_period` fanno lo stesso.
- msk144sync/msk40sync passano `xccs(1,id)` a un argomento dichiarato `xccs(0:NSPM-1)`: i picchi
  risultano spostati di un campione e `xcc(0)` non è mai scritto. Il port replica lo spostamento.
- Divisioni complesse alla Smith (`-fcx-fortran-rules`), `pi` in singola precisione dove
  WSJT-X lo dichiara `real`, FFTW con `FFTW_ESTIMATE` (la GUI non imposta `/patience/`).
- Lo stato salvato (messaggi recenti per i duplicati, tabella hash MSK40, ricalcolo quando
  cambiano i nominativi) è per istanza; `Reset()` lo azzera.

Periodi T/R 5, 10, 15 (default) o 30 s; la trasmissione parte all'inizio del periodo e ripete il
frame fino a 0,5 s dalla fine. La frequenza audio è fissa (1000/2000 Hz), come in WSJT-X.

```csharp
using var rt = new Ft8RealtimeDecoder(new Ft8DecodeOptions { Depth = 3, RxFrequencyHz = 1500, MyCall = "IU4QRW" },
    mode: DigitalMode.Msk144, msk144: new Msk144Options { Ntol = 50, ShortMessages = true }, mskTrPeriod: 15);
rt.Decoded += d => Console.WriteLine(d.Msk144!.Value.ConsoleLine());    // 120015   3  4.2 1502 &  CQ IU4QRW JN54
var msg = new Ft8Encoder(DigitalMode.Msk144, 15).Encode("<IU4QRW K1ABC> R+06");   // MSK40: Tones[40] = -40
var wave = Ft8Encoder.Synthesize(msg, 0, 48000);                                    // periodo intero meno 0,5 s
```

Da Ft8Listen: `--mode msk144 [--period 5|10|15|30] [--short] [--swl]` con `listen`, `play` e `tx`.
Prove (`Ft8Bench selftest --only msk144tx,msk144rx,msk144rt`): codifica di 7763 messaggi e BP
contro genmsk_128_90/bpdecode; analytic, msk144spd, msk144sync, decodeframe e periodi interi con
ping meteorici simulati (T/R 15 e 30, profondità 1..3, Ntol 20..200, messaggi brevi, cambio di
nominativo); encoder, onda del Modulator e flusso in tempo reale contro i periodi e la DLL:
0 differenze. Il port è un po' più veloce della DLL (6,9 s contro 7,5 s su 6 periodi).

## JT4

JT4 (periodi di 60 s, 206 simboli a 4 toni da 2520/11025 s, codice convoluzionale K = 32 con
Fano sui messaggi da 72 bit di JT65/JT9, sottomodi A..G con spaziatura 4,375 Hz × 1, 2, 4, 9, 18,
36, 72) decodifica un solo segnale per periodo, entro ±Ftol dalla frequenza RX. decoder.f90
ricampiona a 11025 Hz (wav11) i primi 52 s e chiama `jt4_decoder%decode`; la GUI decodifica a
176 blocchi (50,7 s). capi/jt4_capi.f90 esporta la decodifica completa (con le righe della media
via callback) e i singoli stadi.

| WSJT-X | C# |
|---|---|
| gen4, encode4, interleave4, extract4, getmet4 (tabella di Fano) | Codec/Jt4Codec.cs |
| wav11, lpf1, wsjt4, sync4, ps4, xcor4, slope, peakup, decode4, avg4, deep4, getsnr, averms, smo121 | Dsp/Jt4Decoder.cs |
| Modulator::readData (206 simboli, nsps = 2520·12000/11025) | Ft8Encoder.SynthesizeJt4 / SynthesizeJt4Pcm16 |

Dettagli che contano per l'identità al bit:

- wav11 e lpf1 sono FFT reali di 768000/705600 e 705600/352800 punti (FFTW r2c/c2r, `FftwR2CC2R`).
- decode4 integra in doppia precisione con la fase azzerata a ogni chip; i quadrati si sommano
  in doppia e si arrotondano a `real` dopo ogni chip, come in gfortran.
- sync4 calcola la larghezza con `ccfred(j)` (j = distanza dal picco, non l'indice): è un difetto
  di WSJT-X e il port lo mantiene.
- Lo stato SAVE (media di 64 periodi `ppsave`, soglie e messaggi migliori di wsjt4, tabella di
  deep4 ricostruita quando cambiano i nominativi, `lagmin` di xcor4) è per istanza; `Reset()`
  lo azzera e `ClearAverage` (o `Ft8RealtimeDecoder.ClearJt4Average()`) fa il "Clear Avg".
- deep4 legge `CALL3.TXT` dalla cartella `DataDir` (la data_dir di WSJT-X): senza cartella usa
  solo HisCall/HisGrid con i rapporti -01..-30, R-01..R-30, RO, RRR e 73.

`Depth`: bit 0-2 profondità (≥ 2 abbassa la soglia della ricerca profonda), 16 = media dei
periodi, 32 = ricerca profonda. Le righe hanno il formato di WSJT-X: `hhmm dB DT Freq $* messaggio`
seguito da `f` (Fano) o `d` + qualità (ricerca profonda, `?` se < 3) e dal numero di periodi mediati.

```csharp
using var rt = new Ft8RealtimeDecoder(new Ft8DecodeOptions { Depth = 3, RxFrequencyHz = 1500, MyCall = "IU4QRW", HisCall = "K1ABC" },
    mode: DigitalMode.Jt4, jt4: new Jt4Options { SubMode = 1, Ntol = 50, Depth = 16 | 32 });
rt.Decoded += d => Console.WriteLine(d);              // 1200  -7 -0.1 1479 $* CQ IU4QRW JN54         f
var msg = new Ft8Encoder(DigitalMode.Jt4, 60, 1).Encode("CQ IU4QRW JN54");      // JT4B
var wave = Ft8Encoder.Synthesize(msg, 1480, 48000);   // tono 0 a 1480 Hz, 47,35 s; audio a 1 s dal minuto
```

Da Ft8Listen: `--mode jt4 [--submode A..G] [--avg] [--deep] [--datadir cartella]` con `listen`,
`play` e `tx`. Prove (`Ft8Bench selftest --only jt4tx,jt4rx,jt4rt`): gen4/encode4/extract4 su
22500 casi per seme; 100 periodi interi in sequenza per seme (sottomodi A..G, Ftol 20..200,
blocchi di segnali ripetuti sotto soglia per la media e la ricerca profonda con CALL3.TXT,
Clear Avg) e stadi wav11, lpf1, sync4, decode4, getsnr, deep4; encoder, onda del Modulator e
flusso in tempo reale contro i periodi e la DLL: 0 differenze su 4 semi. Il port è un po' più
veloce della DLL (8,3 s contro 9,6 s su 100 periodi).

## Prossimi passi

1. Tutti i modi di decodifica e trasmissione di WSJT-X 3.0.2 sono portati (FT8, FT4, Q65,
   FST4/FST4W, WSPR, JT65, JT9, MSK144, JT4); Echo e FreqCal sono misure, non modi digitali.
   Per JT65/JT9/MSK144/JT4 mancano il QSO automatico e alcune funzioni VHF/UHF
   (JT65 deep search e media, JT9 B..H, MSK144 con equalizzazione addestrata).
2. Prove con la radio reale. Fatte (20/12/2026, IC-7300MK2 e IC-9700): FT8 ricezione e QSO;
   FT4 ricezione (160 decodifiche in 2 minuti) e QSO automatico con LY4AB a 10 W; WSPR
   ricezione e trasmissione (2 periodi a 10 W: 119 spot su wsprnet.org da 89 stazioni, fino
   alla Nuova Zelanda, frequenza entro 4 Hz, drift 0). Da fare con attività in aria: JT65,
   JT9, FST4/FST4W, Q65, MSK144 (picco delle Ursidi), JT4.
   Opzioni CAT di Ft8Listen aggiunte per le prove: `--power PERCENTO` (potenza RF, CI-V 14 0A,
   rimessa com'era alla fine) e `--setmode MODO[-D][:filtro]` (es. `fm:2`, `usb-d`).
3. Facoltativo: un'FFT interamente in C#, per non dipendere da FFTW. Non sarebbe identica al
   bit, quindi andrebbe validata sulle decodifiche invece che al bit.
4. Facoltativo: interfaccia grafica (Band Activity, doppio clic per rispondere) sopra
   `Ft8RealtimeDecoder`, `Ft8QsoSequencer`, `Ft8Transmitter` e `IcomCiv`.

Ogni passo si valida con `Ft8Bench selftest --only decode` contro la DLL.

## Licenza

GPLv3, come WSJT-X (vedi `native/wsjtx/COPYING`). Qualunque programma che distribuisce
questa libreria deve essere distribuito sotto GPLv3.
