# Firmware della manopola CrowPanel

Per i **CrowPanel HMI ESP32 Rotary Display** di Elecrow (ESP32-S3, 16 MB di flash, schermo rotondo touch, manopola
premibile): il **1.28"** (240×240, GC9A01, 5 LED RGB) e il **1.46"** (360×360, ST77961, 8 LED RGB, ESP32-S3R8).
Le due schede hanno gli stessi collegamenti; il sorgente è uno solo e `Board.h` sceglie il modello. Per usarlo **non serve nulla di quanto segue**: il firmware è
dentro il programma, che lo carica dalla finestra **Manopola**.

| Cartella o file | Contenuto |
|---|---|
| `CrowPanelKnob/CrowPanelKnob.ino` | il sorgente |
| `CrowPanelKnob/EncoderDecoder.h` | la lettura dell'encoder |
| `CrowPanelKnob/StepTouch.h` | il gesto sullo schermo che cambia il passo |
| `CrowPanelKnob/Board.h` | il modello per cui si compila (`BOARD_CROWPANEL_128` o `_146`) |
| `pacchetto/` | il firmware compilato del 1.28" incluso nel programma, con indirizzi e impronte (`descrizione.json`) |
| `pacchetto-146/` | lo stesso per il 1.46" |
| `crea-pacchetto.ps1` | compila il sorgente per i due modelli e aggiorna `pacchetto/` e `pacchetto-146/` (`-Modelli 146` per uno solo) |
| `LICENZE.txt` | le licenze delle librerie contenute |

## Come funziona

La manopola non decide nulla. Sulla porta USB manda righe come `K1 ENC 2 40` (due scatti, 40 ms l'uno),
`K1 BTN` (pressione), `K1 TAP L` (cambio del passo, metà sinistra), `K1 BEAT` (ogni 0,4 s) e
`K1 HELLO fw=1.6.0` e `K1 BOARD 128|146` (il modello); riceve `K1 SHOW` con ciò che deve disegnare e `K1 LANG IT|EN` con la lingua del programma. Tutte le protezioni del PTT stanno nel programma.

Con `K1 RECORD` la manopola annota per 15 s ogni cambio dei contatti A e B e ogni passo contato, poi manda le
righe `K1 RAW <microsecondi> <AB | S+ | S->` e `K1 RAW END <quante>` (poche per volta, solo se c'è posto).

Il tocco che cambia il passo (`StepTouch.h`) deve essere un gesto voluto: dito fermo da 0,7 a 3 s senza
premere né girare, inviato quando il dito si alza. Premendo la manopola il dito tocca per forza lo schermo.

## Il CrowPanel 1.46"

I dati vengono dal repository pubblico di Elecrow (`CrowPanel-1.46inch-HMI-ESP32-Rotary-Display`): stessi GPIO del 1.28"
(schermo SPI 10/11/3/9/14, tocco I2C 6/7 con reset 13, retroilluminazione 46, encoder 45/42 e pulsante 41, LED 48),
ma schermo da 360×360 (senza inversione, ordine RGB) e otto LED. **Dalla 1.6.1** il firmware ha un pilota proprio
per questo schermo (`Panel_CrowPanel146` nel sorgente): la sequenza di avvio è quella del progetto di Elecrow, NON
quella di `Panel_ST77961` della libreria LovyanGFX pubblica (con quella, segnalato il 15/12/2026 su un 1.46" vero,
lo schermo restava scuro). Il pin 17 va portato alto, come fa Elecrow. Il disegno è
pensato per 240 punti e per il 1.46" si scala di 1,5 (misure e testi). Elecrow indica per il suo firmware flash DIO
a 80 MHz: il pacchetto 1.46" si compila così. **Non è stato provato con la scheda vera**: l'encoder, il tocco
e il disegno sono quelli del 1.28" adattati. Il programma legge il modello dalla riga `K1 BOARD`.

## La lingua

Dalla 1.5.0 i testi che disegna la manopola stessa (schermata d'attesa, «alza il dito», TX, PO/ROS o PWR/SWR)
sono in italiano o in inglese, secondo la riga `K1 LANG IT|EN` che il programma manda a ogni collegamento. La scelta
resta nella memoria della manopola (NVS), così la schermata d'attesa è già nella lingua giusta anche dopo un
riavvio. Un firmware precedente alla 1.5.0 ignora la riga. Per aggiungere una lingua: una riga in `TEXTS[]` e un
codice in `languageCodes[]` nel sorgente.

## L'encoder

È un EC3501 C15H30P3. Dal datasheet: 15 impulsi per giro, e sul riposo il contatto **A** è fermo mentre **B**
non è definito e può oscillare. **Sul pezzo vero** (segnalazione del 1/12/2026 con il firmware 1.3.0) uno scatto
fisico fa cambiare A **due volte**: con il passo da 100 Hz la frequenza saliva di 200 Hz a scatto e di 100 Hz a
mezzo scatto, con la manopola ferma in posizione incerta.

Dalla 1.4.0 il firmware legge i due contatti ogni 0,5 ms con l'interrupt di un timer, accetta un cambio dopo 5
letture concordi (2,5 ms) e conta i cambi di A **a coppie**: un passo solo quando A torna al livello che ha a
riposo dopo esserne partito nello stesso verso. Mezzo scatto e ritorno non contano nulla. Il livello di riposo
si impara: è quello in cui A resta fermo 300 ms dopo i movimenti. Il verso si ricava da B nel momento in cui A
cambia. Girando in fretta (cambi di A fra 4 e 50 ms, dopo almeno 2 cambi nello stesso verso) una **singola**
lettura nel verso opposto si conta nel verso in corso; se anche la successiva è opposta, si è invertito. Con
`K1 SELFTEST?` il firmware prova questa lettura su un encoder finto con due cambi di A per scatto (rimbalzi, B
che oscilla, lento, veloce, mezzo scatto, avanti e indietro, letture sbagliate di B, inversione senza fermarsi,
livello di riposo da imparare) e il gesto sullo schermo su un dito finto, e risponde `K1 SELFTEST ok`; lo fa
anche `--manopola prova`. `--manopola registra` controlla che la registrazione arrivi intera.

**CrowPanel 1.46"** (segnalazione del 15/12/2026): sul pezzo vero uno scatto fisico fa cambiare A **una** volta
sola, quindi dalla 1.6.2 il firmware compilato per il 1.46" conta **ogni cambio di A** come un passo
(`EncoderDecoder::pairs = false`); il 1.28" resta a coppie. Le prove di `K1 SELFTEST?` coprono anche questo caso.

La versione 1.0.0 aspettava 4 variazioni per scatto contando anche B; dalla 1.1.0 alla 1.3.0 si contava un passo
a ogni cambio di A, cioè due per scatto sul pezzo vero.

## Ricompilare (solo per chi modifica il firmware)

1. Scarica **Arduino CLI** in `C:\ESP32-strumenti\arduino-cli` e crea `C:\ESP32-strumenti\arduino-cli.yaml`
   con le cartelle dei dati dentro `C:\ESP32-strumenti` e l'indirizzo dei pacchetti di Espressif
   (`https://espressif.github.io/arduino-esp32/package_esp32_index.json`).
2. Installa `esp32:esp32@3.3.8` e la libreria `LovyanGFX` (1.3.1).
3. Se cambi qualcosa, aumenta `FIRMWARE_VERSION` nel sorgente: il programma proporrà l'aggiornamento.
4. Esegui `powershell -ExecutionPolicy Bypass -File firmware\crea-pacchetto.ps1`, poi ricompila il programma.

Impostazioni della scheda: *ESP32S3 Dev Module*, USB «Hardware CDC and JTAG», *USB CDC On Boot* attivo,
flash 16 MB QIO, PSRAM OPI.

## Collegamenti usati (dallo schema pubblico di Elecrow)

| Funzione | GPIO |
|---|---|
| Encoder A / B, pulsante | 45 / 42, 41 |
| Schermo GC9A01: SCLK / MOSI / DC / CS / RST, retroilluminazione | 10 / 11 / 3 / 9 / 14, 46 |
| Touch CST816D: SDA / SCL / RST | 6 / 7 / 13 |
| LED RGB (5) | 48 |
| Alimentazione schermo, spia | 1 e 2, 40 |
| USB nativa D− / D+ | 19 / 20 |
