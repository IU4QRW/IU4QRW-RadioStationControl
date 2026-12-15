// Lettura dell'encoder del CrowPanel (EC3501 C15H30P3). Dal suo datasheet:
//  - il contatto A cambia a ogni mezzo impulso; sul riposo A e' fermo (aperto o chiuso), mentre B non e'
//    definito e puo' oscillare: il riferimento e' A;
//  - ai cambi i contatti rimbalzano per pochi millisecondi.
// Misura sul pezzo vero (la persona, 1/12/2026, firmware 1.3.0): UNO scatto fisico fa cambiare A DUE volte
// (200 Hz con il passo da 100 Hz) e a mezzo scatto la manopola puo' restare ferma. Quindi i cambi di A si
// contano a coppie: un passo solo quando A torna al livello che ha a riposo, dopo essere partito da li' nello
// stesso verso. Mezzo scatto e ritorno non contano nulla. Il livello di riposo si impara: e' quello in cui
// A resta fermo per piu' tempo dopo i movimenti.
// Il verso si legge da B nel momento in cui A cambia, quando B e' a meta' del suo impulso e quindi fermo. I
// contatti si leggono a intervalli regolari (interrupt di un timer) e un cambio vale solo dopo alcune letture
// concordi.
// Girando in fretta, una sola lettura nel verso opposto si prende per una lettura sbagliata di B (la mano non
// puo' invertire la rotazione fra due cambi cosi' vicini): si conta nel verso in cui si sta girando. Se anche
// la lettura successiva e' opposta, si e' invertito davvero.
#pragma once
#include <stdint.h>

struct ContactFilter {
  static constexpr uint8_t DEPTH = 5;  // letture concordi necessarie (a 0,5 ms: 2,5 ms)
  uint8_t level = 0;
  bool value = false;

  void begin(bool raw) {
    value = raw;
    level = raw ? DEPTH : 0;
  }

  // Un contatore che sale e scende: i rimbalzi non bastano a farlo arrivare in fondo.
  inline __attribute__((always_inline)) bool sample(bool raw) {
    if (raw) {
      if (level < DEPTH) level++;
      if (level == DEPTH) value = true;
    } else {
      if (level > 0) level--;
      if (level == 0) value = false;
    }
    return value;
  }
};

struct EncoderDecoder {
  // Intervalli in letture (0,5 ms l'una). Sotto i 4 ms due cambi di A sono un rimbalzo avanti e indietro, che
  // si lascia annullare da se'; fra 4 e 50 ms si sta girando in fretta; dopo 300 ms la manopola e' ferma.
  static constexpr uint32_t BOUNCE_SAMPLES = 8;
  static constexpr uint32_t FAST_SAMPLES = 100;
  static constexpr uint32_t REST_SAMPLES = 600;
  static constexpr uint32_t QUIET_LIMIT = 1000000;
  static constexpr uint8_t MAX_VOTES = 6;

  ContactFilter a, b;
  bool lastA = false;
  uint32_t quiet = QUIET_LIMIT;  // letture passate dall'ultimo cambio di A
  int8_t run = 0;                // verso in cui si sta girando
  uint8_t runLength = 0;         // cambi di fila in quel verso
  bool doubted = false;          // l'ultima lettura era opposta ed e' stata corretta
  bool restLevel = false;        // livello di A a riposo (imparato)
  uint8_t votes[2] = {0, 0};     // quante volte la manopola si e' fermata con A a 0 e a 1
  int8_t half = 0;               // verso del primo cambio dello scatto in corso (0 = a riposo)
  // Vero (CrowPanel 1.28"): uno scatto fisico fa cambiare A due volte e si conta a coppie. Falso (CrowPanel
  // 1.46", segnalato il 15/12/2026): uno scatto fisico fa cambiare A una volta sola, quindi ogni cambio e' un passo.
  bool pairs = true;

  void begin(bool rawA, bool rawB) {
    a.begin(rawA);
    b.begin(rawB);
    lastA = rawA;
    quiet = QUIET_LIMIT;
    run = 0;
    runLength = 0;
    doubted = false;
    restLevel = rawA;  // all'avvio la manopola si suppone a riposo
    votes[0] = votes[1] = 0;
    votes[rawA ? 1 : 0] = 1;
    half = 0;
  }

  // La manopola e' ferma da un po' con A a questo livello: e' un voto per il suo livello di riposo.
  void learnRest(bool level) {
    const int own = level ? 1 : 0;
    if (votes[own] < MAX_VOTES) votes[own]++;
    if (votes[1 - own] > 0) votes[1 - own]--;
    if (votes[1] > votes[0]) restLevel = true;
    else if (votes[0] > votes[1]) restLevel = false;
  }

  // Da chiamare a intervalli regolari. Restituisce +1 (orario), -1 (antiorario) oppure 0.
  inline __attribute__((always_inline)) int sample(bool rawA, bool rawB) {
    const bool nowB = b.sample(rawB);
    const bool nowA = a.sample(rawA);
    if (quiet < QUIET_LIMIT) quiet++;
    if (nowA == lastA) {
      if (quiet == REST_SAMPLES) learnRest(nowA);
      return 0;
    }
    lastA = nowA;
    // Orario: B diverso da A nel momento in cui A cambia (stesso verso degli esempi di Elecrow).
    int step = nowB != nowA ? 1 : -1;
    const uint32_t gap = quiet;
    quiet = 0;
    if (run != 0 && step != run && runLength >= 2 && gap >= BOUNCE_SAMPLES && gap < FAST_SAMPLES && !doubted) {
      step = run;
      doubted = true;
    } else {
      doubted = false;
    }
    if (step == run) {
      if (runLength < 100) runLength++;
    } else {
      run = (int8_t)step;
      runLength = 1;
    }
    if (!pairs) return step;
    // A coppie: il primo cambio lascia il riposo, il secondo lo ritrova.
    if (nowA != restLevel) {
      half = (int8_t)step;
      return 0;
    }
    const int8_t from = half;
    half = 0;
    if (from != 0 && from != step) return 0;  // mezzo scatto e ritorno: nulla
    return step;
  }
};
