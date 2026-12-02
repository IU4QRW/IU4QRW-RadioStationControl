# Firmware della manopola CrowPanel

Per il **CrowPanel 1.28" HMI ESP32 Rotary Display** di Elecrow (ESP32-S3, 16 MB di flash, schermo rotondo
240×240 touch, manopola premibile, 5 LED RGB). Per usarlo **non serve nulla di quanto segue**: il firmware è
dentro il programma, che lo carica dalla finestra **Manopola**.

| Cartella o file | Contenuto |
|---|---|
| `CrowPanelKnob/CrowPanelKnob.ino` | il sorgente |
| `CrowPanelKnob/EncoderDecoder.h` | la lettura dell'encoder |
| `CrowPanelKnob/StepTouch.h` | il gesto sullo schermo che cambia il passo |
| `pacchetto/` | il firmware compilato incluso nel programma, con indirizzi e impronte (`descrizione.json`) |
| `crea-pacchetto.ps1` | compila il sorgente e aggiorna `pacchetto/` |
| `LICENZE.txt` | le licenze delle librerie contenute |

## Come funziona

La manopola non decide nulla. Sulla porta USB manda righe come `K1 ENC 2 40` (due scatti, 40 ms l'uno),
`K1 BTN` (pressione), `K1 TAP L` (cambio del passo, metà sinistra), `K1 BEAT` (ogni 0,4 s) e
`K1 HELLO fw=1.5.0`; riceve `K1 SHOW` con ciò che deve disegnare e `K1 LANG IT|EN` con la lingua del programma. Tutte le protezioni del PTT stanno nel programma.

Con `K1 RECORD` la manopola annota per 15 s ogni cambio dei contatti A e B e ogni passo contato, poi manda le
righe `K1 RAW <microsecondi> <AB | S+ | S->` e `K1 RAW END <quante>` (poche per volta, solo se c'è posto).

Il tocco che cambia il passo (`StepTouch.h`) deve essere un gesto voluto: dito fermo da 0,7 a 3 s senza
premere né girare, inviato quando il dito si alza. Premendo la manopola il dito tocca per forza lo schermo.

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
