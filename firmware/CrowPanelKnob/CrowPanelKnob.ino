// Firmware della manopola VFO per i CrowPanel HMI Rotary Display di Elecrow (ESP32-S3): 1.28" (240x240) e 1.46" (360x360).
// Il modello si sceglie in Board.h. Le due schede hanno gli stessi collegamenti; cambiano lo schermo e il numero di LED.
// La manopola non decide nulla: segnala scatti, pressioni e tocchi al programma sul PC e mostra
// cio' che il programma le manda. In questo modo le protezioni del PTT stanno tutte nel programma.
//
// Protocollo (righe ASCII sulla porta USB, campi di SHOW separati da tabulazioni):
//   manopola -> PC : "K1 HELLO fw=<versione>", "K1 BOARD <128|146>" (il modello), "K1 ENC <scatti> <ms>", "K1 BTN", "K1 TAP L|R", "K1 BEAT"
//   PC -> manopola : "K1 HELLO?", "K1 SHOW\t<14 campi>", "K1 LANG IT|EN", "K1 SELFTEST?" (risposta "K1 SELFTEST ok")
//   "K1 LANG" e' la lingua scelta nel programma sul PC: i testi che disegna la manopola stessa cambiano lingua e la
//   scelta resta in memoria (anche a manopola scollegata). Il programma la manda a ogni collegamento.
//   Registrazione dell'encoder, per capire una lettura irregolare: il PC manda "K1 RECORD"; per 15 secondi la
//   manopola annota ogni cambio dei contatti A e B e ogni passo contato, poi manda una riga "K1 RAW <us> <AB>"
//   (oppure "S+" / "S-" per un passo) per ognuno e infine "K1 RAW END <quante>".
//
// Collegamenti della scheda (dallo schema pubblico di Elecrow).
// Si compila con: Arduino ESP32 3.3.8, LovyanGFX 1.3.1, USB "Hardware CDC and JTAG", CDC all'avvio.

#include <Arduino.h>
#include <Wire.h>
#include <LovyanGFX.hpp>
#include <esp_timer.h>
#include <Preferences.h>
#include <soc/gpio_reg.h>
// I testi disegnati dalla manopola, per lingua (la tabella e' piu' sotto). Il tipo e' definito qui in alto perche'
// il preprocessore di Arduino mette i prototipi delle funzioni prima del primo codice.
struct Texts {
  const char *title;     // schermata d'attesa
  const char *waiting1;
  const char *waiting2;
  const char *liftFinger;
  const char *transmit;
  const char *power;
  const char *swr;
};

#include "Board.h"

// Lo schermo e' sempre quadrato: tutte le misure del disegno sono pensate per 240 punti e si scalano.
#if defined(BOARD_CROWPANEL_146)
static constexpr int SCREEN = 360;
static constexpr int RGB_COUNT = 8;
#define BOARD_ID "146"
#else
static constexpr int SCREEN = 240;
static constexpr int RGB_COUNT = 5;
#define BOARD_ID "128"
#endif
static constexpr float TEXT_SCALE = SCREEN / 240.0f;
static inline int S(int value) { return value * SCREEN / 240; }
#define TOUCH_HALF (SCREEN / 2)

#include "EncoderDecoder.h"
#include "StepTouch.h"

#define FIRMWARE_VERSION "1.6.2"

static constexpr int PIN_ENCODER_A = 45;
static constexpr int PIN_ENCODER_B = 42;
static constexpr int PIN_BUTTON = 41;
static constexpr int PIN_BACKLIGHT = 46;
static constexpr int PIN_POWER_1 = 1;
static constexpr int PIN_POWER_2 = 2;
static constexpr int PIN_POWER_LIGHT = 40;
static constexpr int PIN_RGB = 48;
static constexpr int PIN_TOUCH_SDA = 6;
static constexpr int PIN_TOUCH_SCL = 7;
static constexpr int PIN_TOUCH_RESET = 13;
static constexpr uint8_t TOUCH_ADDRESS = 0x15;

// Senza notizie dal programma per questo tempo, lo schermo lo dice e i LED si spengono.
static constexpr uint32_t OFFLINE_AFTER_MS = 2000;
static constexpr uint32_t BEAT_EVERY_MS = 400;
static constexpr uint32_t BUTTON_DEBOUNCE_MS = 30;
static constexpr uint32_t ENCODER_SAMPLE_MICROS = 500;

#if defined(BOARD_CROWPANEL_146)
// Lo schermo del CrowPanel 1.46" (360x360). La sequenza di avvio NON e' quella di Panel_ST77961 della libreria
// LovyanGFX pubblica (per un altro controller: con quella lo schermo resta scuro): sono i valori che Elecrow usa
// nel suo progetto per questa scheda (repository CrowPanel-1.46inch-HMI-ESP32-Rotary-Display).
struct Panel_CrowPanel146 : public lgfx::Panel_LCD {
  Panel_CrowPanel146() {
    _cfg.panel_width = _cfg.memory_width = 360;
    _cfg.panel_height = _cfg.memory_height = 360;
    _cfg.dummy_read_pixel = 8;
  }

 protected:
  const uint8_t *getInitCommands(uint8_t listno) const override {
    static constexpr uint8_t list0[] = {
        0xDE, 1, 0x00,
        0xDF, 2, 0x98, 0x55,
        0xB2, 1, 0x1F,
        0xB7, 4, 0x00, 0x1D, 0x00, 0x45,
        0xBB, 6, 0x1B, 0x64, 0xC4, 0x1E, 0x3E, 0xF5,
        0xBC, 4, 0x03, 0x20, 0xF3, 0xC0,
        0xC0, 2, 0x22, 0xA1,
        0xC3, 11, 0x00, 0x02, 0x2A, 0x0B, 0x08, 0x48, 0x08, 0x04, 0x62, 0x30, 0x30,
        0xC4, 11, 0x40, 0x00, 0xAD, 0x68, 0x43, 0x07, 0x04, 0x16, 0x43, 0x07, 0x04,
        0xC8, 32,
        0x3F, 0x36, 0x30, 0x2D, 0x2F, 0x31, 0x2B, 0x2A, 0x27, 0x25, 0x1F, 0x14, 0x10, 0x09, 0x04, 0x00,
        0x3F, 0x36, 0x30, 0x2D, 0x2F, 0x31, 0x2B, 0x2A, 0x27, 0x25, 0x1F, 0x14, 0x10, 0x09, 0x04, 0x00,
        0xD3, 2, 0x28, 0x13,
        0xD9, 6, 0x00, 0x00, 0xFF, 0x00, 0xF0, 0x00,
        0xDE, 1, 0x01,
        0xB7, 8, 0x13, 0xE7, 0x64, 0x39, 0x06, 0x36, 0x19, 0x1C,
        0xBE, 1, 0x00,
        0xC1, 3, 0x00, 0x4A, 0x80,
        0xC2, 4, 0x00, 0x16, 0xDA, 0xE7,
        0xC7, 8, 0x00, 0x00, 0x00, 0x38, 0x08, 0x08, 0x00, 0x01,
        0xC8, 6, 0x00, 0x00, 0x00, 0x00, 0x15, 0x3B,
        0xC9, 5, 0x00, 0x16, 0x06, 0x04, 0x0A,
        0xCA, 5, 0x08, 0x35, 0x16, 0x1F, 0x1F,
        0xCB, 5, 0x01, 0x16, 0x07, 0x05, 0x0B,
        0xCC, 5, 0x09, 0x35, 0x16, 0x1F, 0x1F,
        0xCD, 5, 0x01, 0x16, 0x09, 0x0B, 0x05,
        0xCE, 5, 0x07, 0x15, 0x1F, 0x16, 0x1F,
        0xCF, 5, 0x00, 0x16, 0x08, 0x0A, 0x04,
        0xD0, 5, 0x06, 0x15, 0x1F, 0x16, 0x1F,
        0xD1, 2, 0x02, 0x30,
        0xD2, 5, 0x02, 0x03, 0x52, 0xDF, 0xDD,
        0xD3, 3, 0x3B, 0x04, 0x48,
        0xD5, 7, 0x10, 0x10, 0x07, 0x07, 0x0F, 0x94, 0x26,
        0xD6, 3, 0x00, 0x00, 0x40,
        0xD7, 3, 0x00, 0x00, 0x20,
        0xDE, 1, 0x02,
        0xB6, 1, 0x1C,
        0xDE, 1, 0x00,
        0x4D, 1, 0x00,
        0x4E, 1, 0x00,
        0x4F, 1, 0x00,
        0x4C, 1 + CMD_INIT_DELAY, 0x01, 10,
        0x4C, 1, 0x00,
        0x35, 0,
        0x3A, 1, 0x05,
        0x2A, 4, 0x00, 0x00, 0x01, 0x67,
        0x2B, 4, 0x00, 0x00, 0x01, 0x67,
        CMD_SLPOUT, CMD_INIT_DELAY, 120,
        CMD_DISPON, 0,
        0xFF, 0xFF,
    };
    return listno == 0 ? list0 : nullptr;
  }

  void setColorDepth_impl(lgfx::color_depth_t depth) override {
    _write_depth = ((int)depth & lgfx::color_depth_t::bit_mask) > 16 ? lgfx::rgb888_3Byte : lgfx::rgb565_2Byte;
    _read_depth = _write_depth;
  }
};
#endif

class Display : public lgfx::LGFX_Device {
#if defined(BOARD_CROWPANEL_146)
  Panel_CrowPanel146 panel;
#else
  lgfx::Panel_GC9A01 panel;
#endif
  lgfx::Bus_SPI bus;

 public:
  Display() {
    auto b = bus.config();
    b.spi_host = SPI2_HOST;
    b.spi_mode = 0;
    b.freq_write = 80000000;
    b.freq_read = 20000000;
    b.spi_3wire = true;
    b.use_lock = true;
    b.dma_channel = SPI_DMA_CH_AUTO;
    b.pin_sclk = 10;
    b.pin_mosi = 11;
    b.pin_miso = -1;
    b.pin_dc = 3;
    bus.config(b);
    panel.setBus(&bus);

    auto p = panel.config();
    p.pin_cs = 9;
    p.pin_rst = 14;
    p.pin_busy = -1;
    p.memory_width = SCREEN;
    p.memory_height = SCREEN;
    p.panel_width = SCREEN;
    p.panel_height = SCREEN;
#if defined(BOARD_CROWPANEL_146)
    p.invert = false;
    p.rgb_order = true;
#else
    p.invert = true;
#endif
    p.readable = false;
    p.bus_shared = false;
    panel.config(p);
    setPanel(&panel);
  }
};

static Display display;
static LGFX_Sprite canvas(&display);

// ---------- Cio' che il programma ha chiesto di mostrare ----------

struct Screen {
  bool tx = false;
  bool online = false;
  String name;
  long long hz = 0;
  String mode;
  String step;
  int sPercent = 0;
  String sText;
  int powerPercent = 0;
  String powerText;
  int swrPercent = 0;
  String swrText;
  bool swrHigh = false;
  String note;
};

static Screen shown;
static String lastShowLine;
static uint32_t lastShowAt = 0;
static bool connected = false;
static bool redraw = true;

// ---------- Lingua dei testi disegnati dalla manopola ----------

// Si aggiunge una lingua aggiungendo una riga qui e un codice in "languageCodes". Solo caratteri ASCII.
static const Texts TEXTS[] = {
    {"Manopola VFO", "In attesa del", "programma sul PC", "ALZA IL DITO", "TX", "PO", "ROS"},
    {"VFO knob", "Waiting for the", "program on the PC", "LIFT FINGER", "TX", "PWR", "SWR"},
};
static const char *const languageCodes[] = {"IT", "EN"};
static constexpr int LANGUAGE_COUNT = sizeof(languageCodes) / sizeof(languageCodes[0]);
static int language = 0;
static Preferences storage;

static const Texts &T() { return TEXTS[language]; }

static void loadLanguage() {
  if (!storage.begin("knob", true)) return;
  const int saved = storage.getUChar("lang", 0);
  storage.end();
  if (saved >= 0 && saved < LANGUAGE_COUNT) language = saved;
}

// Dal PC: "K1 LANG IT" o "K1 LANG EN". Codici sconosciuti si ignorano.
static void setLanguage(const String &code) {
  for (int i = 0; i < LANGUAGE_COUNT; i++) {
    if (code != languageCodes[i]) continue;
    if (i == language) return;
    language = i;
    if (storage.begin("knob", false)) {
      storage.putUChar("lang", (uint8_t)i);
      storage.end();
    }
    redraw = true;
    return;
  }
}

// ---------- Encoder (letto con l'interrupt di un timer, vedi EncoderDecoder.h) ----------

static EncoderDecoder encoder;
static hw_timer_t *encoderTimer = nullptr;
static portMUX_TYPE encoderLock = portMUX_INITIALIZER_UNLOCKED;
// Scatti non ancora mandati al PC, e il tempo impiegato per farli (per riconoscere se si gira veloce).
static volatile int32_t pendingSteps = 0;
static volatile uint32_t pendingCount = 0;
static volatile uint32_t pendingMicros = 0;
static volatile uint32_t lastStepMicros = 0;

// Lettura diretta dei registri (i due contatti sono sui GPIO dal 32 in su): e' rapida e va bene in interrupt.
static inline bool IRAM_ATTR contact(int pin) { return (REG_READ(GPIO_IN1_REG) >> (pin - 32)) & 1; }

// ---------- Registrazione dei contatti ("K1 RECORD") ----------

static constexpr uint16_t RECORD_MAX = 3000;
static constexpr uint32_t RECORD_MS = 15000;
static constexpr uint8_t RECORD_STEP_UP = 4;
static constexpr uint8_t RECORD_STEP_DOWN = 5;
struct RecordEntry {
  uint32_t micros;
  uint8_t code;  // 0..3 = contatti A e B; 4 e 5 = passo contato
};
static RecordEntry recorded[RECORD_MAX];
static volatile uint16_t recordedCount = 0;
static volatile bool recording = false;
static volatile uint8_t recordedLevels = 0;
static uint32_t recordStartMicros = 0;
static uint32_t recordStartedAt = 0;
static bool dumping = false;
static uint16_t dumpIndex = 0;

static inline void IRAM_ATTR record(uint8_t code) {
  if (recordedCount >= RECORD_MAX) return;
  recorded[recordedCount].micros = (uint32_t)esp_timer_get_time() - recordStartMicros;
  recorded[recordedCount].code = code;
  recordedCount = recordedCount + 1;
}

static void IRAM_ATTR onEncoderTimer() {
  const bool rawA = contact(PIN_ENCODER_A);
  const bool rawB = contact(PIN_ENCODER_B);
  const uint8_t levels = (rawA ? 2 : 0) | (rawB ? 1 : 0);
  if (recording && levels != recordedLevels) record(levels);
  recordedLevels = levels;
  const int step = encoder.sample(rawA, rawB);
  if (step == 0) return;
  if (recording) record(step > 0 ? RECORD_STEP_UP : RECORD_STEP_DOWN);
  const uint32_t now = (uint32_t)esp_timer_get_time();
  portENTER_CRITICAL_ISR(&encoderLock);
  uint32_t since = now - lastStepMicros;
  if (since > 1000000) since = 1000000;
  lastStepMicros = now;
  pendingSteps = pendingSteps + step;
  pendingCount = pendingCount + 1;
  pendingMicros = pendingMicros + since;
  portEXIT_CRITICAL_ISR(&encoderLock);
}

static void startEncoder() {
  // Come negli esempi di Elecrow: i resistori di richiamo sono sulla scheda.
  pinMode(PIN_ENCODER_A, INPUT);
  pinMode(PIN_ENCODER_B, INPUT);
  delay(5);
#if defined(BOARD_CROWPANEL_146)
  encoder.pairs = false;  // sul 1.46" uno scatto fisico = un cambio di A = un passo
#endif
  encoder.begin(contact(PIN_ENCODER_A), contact(PIN_ENCODER_B));
  encoderTimer = timerBegin(1000000);  // un conteggio al microsecondo
  timerAttachInterrupt(encoderTimer, &onEncoderTimer);
  timerAlarm(encoderTimer, ENCODER_SAMPLE_MICROS, true, 0);
}

// Il gesto sullo schermo che cambia il passo (vedi StepTouch.h).
static StepTouch stepTouch;

static void reportEncoder() {
  portENTER_CRITICAL(&encoderLock);
  const int32_t steps = pendingSteps;
  const uint32_t count = pendingCount;
  const uint32_t micros = pendingMicros;
  pendingSteps = 0;
  pendingCount = 0;
  pendingMicros = 0;
  portEXIT_CRITICAL(&encoderLock);
  if (count > 0) stepTouch.turned();  // girando non si cambia passo
  if (steps == 0) return;
  // Tempo medio per scatto: serve al programma per i passi piu' rapidi quando si gira veloce.
  uint32_t each = micros / count / 1000;
  if (each > 9999) each = 9999;
  Serial.printf("K1 ENC %ld %lu\n", (long)steps, (unsigned long)each);
}

static void startRecording() {
  recording = false;
  dumping = false;
  recordedCount = 0;
  recordStartMicros = (uint32_t)esp_timer_get_time();
  record(recordedLevels);  // i contatti all'inizio
  recordStartedAt = millis();
  recording = true;
}

// Finita la registrazione si manda poche righe per volta, e solo se c'e' posto: nessuna va persa.
static void sendRecording() {
  if (recording && (millis() - recordStartedAt >= RECORD_MS || recordedCount >= RECORD_MAX)) {
    recording = false;
    dumping = true;
    dumpIndex = 0;
  }
  static const char *names[] = {"00", "01", "10", "11", "S+", "S-"};
  for (int i = 0; dumping && i < 8; i++) {
    if (Serial.availableForWrite() < 48) return;
    if (dumpIndex < recordedCount) {
      Serial.printf("K1 RAW %lu %s\n", (unsigned long)recorded[dumpIndex].micros, names[recorded[dumpIndex].code]);
      dumpIndex++;
    } else {
      Serial.printf("K1 RAW END %u\n", (unsigned)recordedCount);
      dumping = false;
    }
  }
}

// ---------- Prova della lettura dell'encoder ("K1 SELFTEST?") ----------

// Un encoder finto, come misurato sul pezzo vero: la posizione e' in scatti interi (a riposo). A e' chiuso
// fra 0,25 e 0,75 di ogni scatto (due cambi per scatto), B cambia a 0 (dove oscilla a caso) e a 0,5, e ai
// cambi A rimbalza per qualche millisecondo.
struct SimulatedEncoder {
  EncoderDecoder decoder;
  uint32_t noise = 0x5A5A1234;
  float position = 0;
  bool idealA = false;
  int bouncing = 0;
  int ups = 0, downs = 0;
  // Scatti in cui B si legge al contrario (una lettura sbagliata); -1 = nessuno.
  int wrongEdges[2] = {-1, -1};

  bool randomBit() {
    noise ^= noise << 13;
    noise ^= noise >> 17;
    noise ^= noise << 5;
    return noise & 1;
  }

  // Vero: un solo cambio di A per scatto (come il 1.46"); B cambia un quarto di scatto prima.
  bool single = false;

  void feed() {
    const float fraction = position - floorf(position);
    bool a = fraction >= 0.25f && fraction < 0.75f;
    bool b = fraction >= 0.5f;
    if (single) {
      a = ((int)floorf(position + 0.5f)) & 1;
      b = ((int)floorf(position - 0.25f)) & 1;
    }
    if (a != idealA) {
      idealA = a;
      bouncing = 4;  // 4 letture da 0,5 ms: 2 ms di rimbalzi
    }
    bool rawA = a;
    if (bouncing > 0) {
      bouncing--;
      rawA = randomBit();
    }
    if (!single && fabsf(position - roundf(position)) < 0.15f) b = randomBit();  // a riposo B non e' definito
    for (int edge : wrongEdges)
      if (edge >= 0 && fabsf(position - (edge + 0.25f)) < 0.1f) b = !b;
    const int step = decoder.sample(rawA, b);
    if (step > 0) ups++;
    if (step < 0) downs++;
  }

  // Va fino alla posizione indicata, di "speed" scatti a ogni lettura, e poi resta ferma.
  void turnTo(float target, float speed, bool rest = true) {
    while (fabsf(target - position) > speed) {
      position += target > position ? speed : -speed;
      feed();
    }
    position = target;
    if (rest)
      for (int i = 0; i < 800; i++) feed();  // 400 ms fermo
  }

  bool counted(int expectedUps, int expectedDowns) {
    const bool ok = ups == expectedUps && downs == expectedDowns;
    ups = downs = 0;
    return ok;
  }
};

static const char *encoderSelfTest() {
  SimulatedEncoder knob;
  knob.decoder.begin(false, false);
  for (int i = 0; i < 4000; i++) knob.feed();
  if (!knob.counted(0, 0)) return "fermo";
  knob.turnTo(10, 0.002f);  // lento: uno scatto ogni 250 ms
  if (!knob.counted(10, 0)) return "lento-orario";
  knob.turnTo(0, 0.002f);
  if (!knob.counted(0, 10)) return "lento-antiorario";
  knob.turnTo(0.5f, 0.002f);  // mezzo scatto e la manopola resta li': nessun passo
  if (!knob.counted(0, 0)) return "mezzo-scatto";
  knob.turnTo(1, 0.002f);  // poi lo scatto si completa: un passo
  if (!knob.counted(1, 0)) return "mezzo-poi-intero";
  knob.turnTo(0.5f, 0.002f);  // indietro di mezzo scatto: ancora nulla
  if (!knob.counted(0, 0)) return "mezzo-indietro";
  knob.turnTo(0, 0.002f);  // e fino al riposo di prima: un passo indietro
  if (!knob.counted(0, 1)) return "intero-indietro";
  knob.turnTo(30, 0.03f);  // un giro in mezzo secondo
  if (!knob.counted(30, 0)) return "veloce-orario";
  knob.turnTo(0, 0.03f);
  if (!knob.counted(0, 30)) return "veloce-antiorario";
  knob.turnTo(0.3f, 0.002f);  // mosso appena, senza arrivare allo scatto successivo
  knob.turnTo(0, 0.002f);
  if (!knob.counted(0, 0)) return "mosso-appena";
  knob.turnTo(0.9f, 0.002f);  // oltre la meta' e di nuovo indietro: un passo avanti e uno indietro
  knob.turnTo(0, 0.002f);
  if (!knob.counted(1, 1)) return "avanti-e-indietro";
  knob.wrongEdges[0] = 10;  // girando in fretta, due letture sbagliate di B non invertono nulla
  knob.wrongEdges[1] = 20;
  knob.turnTo(30, 0.03f);
  knob.wrongEdges[0] = knob.wrongEdges[1] = -1;
  if (!knob.counted(30, 0)) return "lettura-sbagliata";
  knob.turnTo(0, 0.03f);
  knob.counted(0, 0);
  // Invertendo senza fermarsi, si perde al massimo il primo scatto del nuovo verso.
  knob.turnTo(10, 0.03f, false);
  knob.turnTo(0, 0.03f);
  if (!knob.counted(10, 9)) return "inversione-rapida";
  // All'accensione la manopola era a mezzo scatto: il livello di riposo si impara fermandosi sugli scatti.
  SimulatedEncoder halfway;
  halfway.position = 0.5f;
  halfway.decoder.begin(true, true);
  for (int i = 0; i < 400; i++) halfway.feed();
  halfway.turnTo(1, 0.002f);
  if (!halfway.counted(0, 0)) return "fase-iniziale";
  halfway.turnTo(2, 0.002f);
  if (!halfway.counted(1, 0)) return "fase-imparata";
  // Encoder con un solo cambio di A per scatto (1.46"): ogni scatto e' un passo, lento, veloce e a inversione.
  SimulatedEncoder single;
  single.single = true;
  single.decoder.pairs = false;
  single.decoder.begin(false, true);
  for (int i = 0; i < 4000; i++) single.feed();
  if (!single.counted(0, 0)) return "singolo-fermo";
  single.turnTo(10, 0.002f);
  if (!single.counted(10, 0)) return "singolo-orario";
  single.turnTo(0, 0.002f);
  if (!single.counted(0, 10)) return "singolo-antiorario";
  single.turnTo(30, 0.03f);
  if (!single.counted(30, 0)) return "singolo-veloce";
  return nullptr;
}

// Un dito finto sullo schermo: letture ogni 25 ms, e conta i cambi di passo chiesti.
struct SimulatedFinger {
  StepTouch touch;
  uint32_t time = 10000;
  int result = 0, changes = 0;

  void feed(bool finger, int x) {
    time += 25;
    const int step = touch.update(finger, x, time);
    if (step != 0) {
      result = step;
      changes++;
    }
  }

  void hold(uint32_t ms, int x) {
    for (uint32_t t = 0; t < ms; t += 25) feed(true, x);
  }

  void lift() {
    for (int i = 0; i < 8; i++) feed(false, 0);
  }

  // Quanti cambi dall'ultima domanda e in che verso: poi si ricomincia dopo una lunga pausa.
  bool changed(int expected, int direction) {
    const bool ok = changes == expected && (expected == 0 || result == direction);
    changes = result = 0;
    time += 5000;
    return ok;
  }
};

static const char *touchSelfTest() {
  SimulatedFinger finger;
  finger.hold(200, 60);
  finger.lift();
  if (!finger.changed(0, 0)) return "tocco-breve";
  finger.hold(100, 60);  // il dito arriva, poi si preme
  finger.touch.button(finger.time);
  finger.hold(900, 60);
  finger.lift();
  if (!finger.changed(0, 0)) return "pressione";
  finger.hold(1200, 180);  // premuto dopo aver tenuto il dito a lungo
  finger.touch.button(finger.time);
  finger.lift();
  if (!finger.changed(0, 0)) return "pressione-in-ritardo";
  finger.touch.button(finger.time);
  finger.time += 300;
  finger.hold(1000, 60);
  finger.lift();
  if (!finger.changed(0, 0)) return "dopo-pressione";
  finger.hold(500, 60);
  finger.touch.turned();
  finger.hold(500, 60);
  finger.lift();
  if (!finger.changed(0, 0)) return "mentre-gira";
  finger.hold(5000, 180);
  finger.lift();
  if (!finger.changed(0, 0)) return "dito-appoggiato";
  finger.hold(1000, 60);
  finger.lift();
  if (!finger.changed(1, -1)) return "gesto-sinistra";
  finger.hold(500, 180);
  finger.feed(false, 0);  // una lettura persa non alza il dito
  finger.hold(500, 180);
  finger.lift();
  if (!finger.changed(1, 1)) return "gesto-destra";
  return nullptr;
}

// ---------- Pulsante della manopola ----------

static bool buttonStable = HIGH;
static bool buttonLast = HIGH;
static uint32_t buttonChangedAt = 0;

static void readButton() {
  const bool now = digitalRead(PIN_BUTTON);
  if (now != buttonLast) {
    buttonLast = now;
    buttonChangedAt = millis();
  }
  if (now != buttonStable && millis() - buttonChangedAt >= BUTTON_DEBOUNCE_MS) {
    buttonStable = now;
    // Si segnala solo la pressione, non il rilascio.
    if (now == LOW) Serial.println("K1 BTN");
  }
}

// ---------- Touch (CST816D) ----------

static uint32_t lastTouchPoll = 0;
static bool stepReady = false;  // il dito e' rimasto abbastanza: lo schermo dice di alzarlo

static void writeTouch(uint8_t reg, uint8_t value) {
  Wire.beginTransmission(TOUCH_ADDRESS);
  Wire.write(reg);
  Wire.write(value);
  Wire.endTransmission();
}

static void startTouch() {
  Wire.begin(PIN_TOUCH_SDA, PIN_TOUCH_SCL, 400000);
  Wire.setTimeOut(10);
  pinMode(PIN_TOUCH_RESET, OUTPUT);
  digitalWrite(PIN_TOUCH_RESET, LOW);
  delay(10);
  digitalWrite(PIN_TOUCH_RESET, HIGH);
  delay(60);
  writeTouch(0xFE, 0x01);  // niente sospensione automatica
}

static void readTouch() {
  if (millis() - lastTouchPoll < 25) return;
  lastTouchPoll = millis();
  Wire.beginTransmission(TOUCH_ADDRESS);
  Wire.write(0x02);
  bool finger = false;
  int x = 0;
  if (Wire.endTransmission(false) == 0 && Wire.requestFrom(TOUCH_ADDRESS, (uint8_t)5) == 5) {
    uint8_t data[5];
    for (uint8_t &value : data) value = Wire.read();
    finger = (data[0] & 0x0F) > 0 && (data[0] & 0x0F) < 3;
    x = ((data[1] & 0x0F) << 8) | data[2];
  }
  const int step = stepTouch.update(finger, x, millis());
  if (step != 0) Serial.println(step < 0 ? "K1 TAP L" : "K1 TAP R");
}

// ---------- LED RGB attorno allo schermo (WS2812) ----------

static rmt_data_t ledBits[RGB_COUNT * 24];
static int ledColor = -1;

static void setLeds(uint8_t red, uint8_t green, uint8_t blue) {
  const int color = (red << 16) | (green << 8) | blue;
  if (color == ledColor) return;
  ledColor = color;
  const uint8_t grb[3] = {green, red, blue};
  int index = 0;
  for (int led = 0; led < RGB_COUNT; led++) {
    for (int channel = 0; channel < 3; channel++) {
      for (int bit = 7; bit >= 0; bit--) {
        const bool one = grb[channel] & (1 << bit);
        ledBits[index].level0 = 1;
        ledBits[index].duration0 = one ? 8 : 4;  // passi di 0,1 us
        ledBits[index].level1 = 0;
        ledBits[index].duration1 = one ? 4 : 8;
        index++;
      }
    }
  }
  rmtWrite(PIN_RGB, ledBits, RGB_COUNT * 24, 10);
}

// ---------- Disegno ----------

static const uint32_t COLOR_GRAY = 0x8A96A8U;
static const uint32_t COLOR_DIM = 0x262E3AU;
static const uint32_t COLOR_WHITE = 0xFFFFFFU;
static const uint32_t COLOR_CYAN = 0x4FC3F7U;
static const uint32_t COLOR_GREEN = 0x3DDC84U;
static const uint32_t COLOR_ORANGE = 0xFFA726U;
static const uint32_t COLOR_RED = 0xFF4D4DU;
static const uint32_t COLOR_YELLOW = 0xFFE066U;
static const uint32_t BACKGROUND_TX = 0x3A0507U;

static void centred(const String &text, int y, const lgfx::IFont *font, uint32_t color) {
  canvas.setFont(font);
  canvas.setTextDatum(textdatum_t::middle_center);
  canvas.setTextColor(color);
  canvas.setTextSize(TEXT_SCALE);
  canvas.drawString(text, S(120), S(y));
}

static void ring(int percent, uint32_t color) {
  canvas.fillArc(S(120), S(120), S(119), S(110), 135, 45, COLOR_DIM);
  if (percent <= 0) return;
  const float end = 135.0f + 2.7f * (percent > 100 ? 100 : percent);
  canvas.fillArc(S(120), S(120), S(119), S(110), 135.0f, end >= 360.0f ? end - 360.0f : end, color);
}

// "14.200" grande e ".000" piu' piccolo.
static void frequency(long long hz, int y) {
  char big[16], small[8];
  snprintf(big, sizeof(big), "%lld.%03lld", hz / 1000000, (hz / 1000) % 1000);
  snprintf(small, sizeof(small), ".%03lld", hz % 1000);
  const lgfx::IFont *bigFont = &fonts::FreeSansBold24pt7b;
  const lgfx::IFont *smallFont = &fonts::FreeSansBold12pt7b;
  canvas.setTextSize(TEXT_SCALE);
  canvas.setFont(bigFont);
  int bigWidth = canvas.textWidth(big);
  canvas.setFont(smallFont);
  const int smallWidth = canvas.textWidth(small);
  if (bigWidth + smallWidth > S(208)) {
    bigFont = &fonts::FreeSansBold18pt7b;
    canvas.setFont(bigFont);
    bigWidth = canvas.textWidth(big);
  }
  const int left = S(120) - (bigWidth + smallWidth) / 2;
  canvas.setTextDatum(textdatum_t::baseline_left);
  canvas.setTextColor(COLOR_WHITE);
  canvas.setFont(bigFont);
  canvas.drawString(big, left, S(y + 14));
  canvas.setFont(smallFont);
  canvas.drawString(small, left + bigWidth, S(y + 14));
}

static void drawOffline() {
  canvas.fillScreen(TFT_BLACK);
  ring(0, COLOR_DIM);
  centred("IU4QRW", 68, &fonts::FreeSansBold18pt7b, COLOR_CYAN);
  centred(T().title, 105, &fonts::FreeSans12pt7b, COLOR_WHITE);
  centred(T().waiting1, 143, &fonts::FreeSans9pt7b, COLOR_GRAY);
  centred(T().waiting2, 163, &fonts::FreeSans9pt7b, COLOR_GRAY);
  centred("firmware " FIRMWARE_VERSION, 200, &fonts::Font2, COLOR_GRAY);
}

static void drawRadio() {
  canvas.fillScreen(shown.tx ? canvas.color888(0x3A, 0x05, 0x07) : TFT_BLACK);
  if (shown.tx) ring(shown.powerPercent, COLOR_ORANGE);
  else ring(shown.sPercent, COLOR_GREEN);

  centred(shown.name, 40, &fonts::FreeSans9pt7b, COLOR_GRAY);
  centred(shown.tx ? String(T().transmit) + "  " + shown.mode : shown.mode, 66, &fonts::FreeSansBold12pt7b,
          shown.tx ? COLOR_RED : COLOR_CYAN);
  if (shown.online && shown.hz > 0) frequency(shown.hz, 105);
  else centred("---", 105, &fonts::FreeSansBold24pt7b, COLOR_GRAY);
  if (stepReady) centred(T().liftFinger, 140, &fonts::FreeSansBold9pt7b, COLOR_WHITE);
  else if (shown.step.length() > 0) centred("<  " + shown.step + "  >", 140, &fonts::FreeSans9pt7b, COLOR_YELLOW);

  if (shown.tx) {
    centred(String(T().power) + "  " + shown.powerText, 167, &fonts::FreeSansBold9pt7b, COLOR_ORANGE);
    centred(String(T().swr) + "  " + shown.swrText, 188, &fonts::FreeSansBold9pt7b, shown.swrHigh ? COLOR_RED : COLOR_WHITE);
    canvas.fillRect(S(70), S(199), S(100), S(5), COLOR_DIM);
    canvas.fillRect(S(70), S(199), S(constrain(shown.swrPercent, 0, 100)), S(5), shown.swrHigh ? COLOR_RED : COLOR_GREEN);
  } else if (shown.online) {
    centred(shown.sText, 176, &fonts::FreeSansBold12pt7b, COLOR_GREEN);
  }
  if (shown.note.length() > 0) centred(shown.note, 216, &fonts::Font2, COLOR_YELLOW);
}

static void draw() {
  if (connected) drawRadio();
  else drawOffline();
  canvas.pushSprite(0, 0);
}

// ---------- Righe dal PC ----------

static void applyShow(const String &line) {
  String field[14];
  int count = 0;
  int from = line.indexOf('\t') + 1;
  while (from > 0 && count < 14) {
    const int to = line.indexOf('\t', from);
    field[count++] = to < 0 ? line.substring(from) : line.substring(from, to);
    from = to + 1;
  }
  if (count != 14) return;  // riga incompleta: si ignora
  shown.tx = field[0] == "1";
  shown.online = field[1] == "1";
  shown.name = field[2];
  shown.hz = atoll(field[3].c_str());
  shown.mode = field[4];
  shown.step = field[5];
  shown.sPercent = field[6].toInt();
  shown.sText = field[7];
  shown.powerPercent = field[8].toInt();
  shown.powerText = field[9];
  shown.swrPercent = field[10].toInt();
  shown.swrText = field[11];
  shown.swrHigh = field[12] == "1";
  shown.note = field[13];
}

static void sayHello() {
  Serial.println("K1 HELLO fw=" FIRMWARE_VERSION);
  // Il modello, in una riga a parte: i programmi che non la conoscono la ignorano.
  Serial.println("K1 BOARD " BOARD_ID);
}

static String incoming;

static void handleLine(const String &line) {
  if (line == "K1 HELLO?") {
    sayHello();
    return;
  }
  if (line == "K1 SELFTEST?") {
    const char *failed = encoderSelfTest();
    if (failed == nullptr) failed = touchSelfTest();
    if (failed == nullptr) Serial.println("K1 SELFTEST ok");
    else Serial.printf("K1 SELFTEST errore %s\n", failed);
    return;
  }
  if (line.startsWith("K1 LANG ")) {
    String code = line.substring(8);
    code.trim();
    code.toUpperCase();
    setLanguage(code);
    return;
  }
  if (line == "K1 RECORD") {
    startRecording();
    return;
  }
  if (!line.startsWith("K1 SHOW\t")) return;
  lastShowAt = millis();
  if (!connected) {
    connected = true;
    redraw = true;
  }
  if (line != lastShowLine) {
    lastShowLine = line;
    applyShow(line);
    redraw = true;
  }
}

static void readSerial() {
  int budget = 512;
  while (budget-- > 0 && Serial.available() > 0) {
    const char c = (char)Serial.read();
    if (c == '\n') {
      handleLine(incoming);
      incoming = "";
    } else if (c != '\r') {
      if (incoming.length() < 400) incoming += c;
      else incoming = "";
    }
  }
}

// ---------- Avvio e ciclo ----------

void setup() {
  Serial.setRxBufferSize(1024);
  Serial.begin(115200);
  // Se il PC non legge, non ci si ferma ad aspettare.
  Serial.setTxTimeoutMs(0);

  pinMode(PIN_POWER_LIGHT, OUTPUT);
  digitalWrite(PIN_POWER_LIGHT, LOW);
  pinMode(PIN_POWER_1, OUTPUT);
  digitalWrite(PIN_POWER_1, HIGH);
  pinMode(PIN_POWER_2, OUTPUT);
  digitalWrite(PIN_POWER_2, HIGH);
#if defined(BOARD_CROWPANEL_146)
  // Come nel progetto di Elecrow: alimentazione dei LED (e della scheda) del 1.46".
  pinMode(17, OUTPUT);
  digitalWrite(17, HIGH);
#endif
  delay(50);

  rmtInit(PIN_RGB, RMT_TX_MODE, RMT_MEM_NUM_BLOCKS_1, 10000000);
  setLeds(0, 0, 0);

  display.init();
  display.fillScreen(TFT_BLACK);
  canvas.setColorDepth(16);
  canvas.setPsram(true);
  if (canvas.createSprite(SCREEN, SCREEN) == nullptr) {
    canvas.setPsram(false);
    canvas.createSprite(SCREEN, SCREEN);
  }
  ledcAttach(PIN_BACKLIGHT, 5000, 8);
  ledcWrite(PIN_BACKLIGHT, 190);

  loadLanguage();
  startTouch();

  startEncoder();
  pinMode(PIN_BUTTON, INPUT_PULLUP);
  // Un pulsante gia' premuto all'accensione non conta.
  buttonStable = buttonLast = digitalRead(PIN_BUTTON);

  sayHello();
}

static uint32_t lastBeatAt = 0;
static uint32_t lastDrawAt = 0;

void loop() {
  readSerial();
  reportEncoder();
  sendRecording();
  readButton();
  // Anche un attimo di pressione annulla il tocco in corso.
  if (digitalRead(PIN_BUTTON) == LOW) stepTouch.button(millis());
  readTouch();

  const uint32_t now = millis();
  const bool ready = connected && stepTouch.ready(now);
  if (ready != stepReady) {
    stepReady = ready;
    redraw = true;
  }
  if (now - lastBeatAt >= BEAT_EVERY_MS) {
    lastBeatAt = now;
    Serial.println("K1 BEAT");
  }
  if (connected && now - lastShowAt > OFFLINE_AFTER_MS) {
    connected = false;
    lastShowLine = "";
    redraw = true;
  }
  if (connected && shown.tx) setLeds(70, 0, 0);
  else setLeds(0, 0, 0);

  if (redraw && now - lastDrawAt >= 30) {
    redraw = false;
    lastDrawAt = now;
    draw();
  }
  delay(1);
}
