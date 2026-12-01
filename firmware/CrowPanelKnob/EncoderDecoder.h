// Lettura dell'encoder del CrowPanel (EC3501 C15H30P3). Dal suo datasheet:
//  - 30 scatti per giro e un impulso ogni 2 scatti: a ogni scatto il contatto A cambia una volta;
//  - sullo scatto il contatto A e' fermo (aperto o chiuso), mentre B non e' definito e puo' oscillare:
//    il riferimento e' A;
//  - ai cambi i contatti rimbalzano per pochi millisecondi.
// Percio' si conta un passo a ogni cambio (pulito) di A, e il verso si legge da B in quel momento, quando B
// e' a meta' del suo impulso e quindi fermo. I contatti si leggono a intervalli regolari (interrupt di un
// timer) e un cambio vale solo dopo alcune letture concordi.
// Girando in fretta, una sola lettura nel verso opposto si prende per una lettura sbagliata di B (la mano non
// puo' invertire la rotazione fra due scatti cosi' vicini): si conta nel verso in cui si sta girando. Se anche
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
  // Intervalli in letture (0,5 ms l'una). Sotto gli 8 ms due cambi di A sono un rimbalzo avanti e indietro, che
  // si lascia annullare da se'; fra 8 e 80 ms si sta girando in fretta.
  static constexpr uint32_t BOUNCE_SAMPLES = 16;
  static constexpr uint32_t FAST_SAMPLES = 160;
  static constexpr uint32_t QUIET_LIMIT = 1000000;

  ContactFilter a, b;
  bool lastA = false;
  uint32_t quiet = QUIET_LIMIT;  // letture passate dall'ultimo cambio di A
  int8_t run = 0;                // verso in cui si sta girando
  uint8_t runLength = 0;         // scatti di fila in quel verso
  bool doubted = false;          // l'ultima lettura era opposta ed e' stata corretta

  void begin(bool rawA, bool rawB) {
    a.begin(rawA);
    b.begin(rawB);
    lastA = rawA;
    quiet = QUIET_LIMIT;
    run = 0;
    runLength = 0;
    doubted = false;
  }

  // Da chiamare a intervalli regolari. Restituisce +1 (orario), -1 (antiorario) oppure 0.
  inline __attribute__((always_inline)) int sample(bool rawA, bool rawB) {
    const bool nowB = b.sample(rawB);
    const bool nowA = a.sample(rawA);
    if (quiet < QUIET_LIMIT) quiet++;
    if (nowA == lastA) return 0;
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
    return step;
  }
};
