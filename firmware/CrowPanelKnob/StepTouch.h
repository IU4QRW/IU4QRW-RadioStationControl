// Il tocco che cambia il passo di sintonia. Lo schermo e' la faccia superiore della manopola: premendo per
// trasmettere il dito lo tocca per forza, e anche girando puo' sfiorarlo. Percio' il passo cambia solo con un
// gesto che una pressione non puo' fare: dito fermo sullo schermo per circa un secondo, senza premere e senza
// girare, e il cambio avviene quando il dito si alza (cosi' una pressione fatta in qualunque momento del tocco
// lo annulla).
#pragma once
#include <stdint.h>

// Meta' dello schermo, per dire sinistra o destra (il programma principale la definisce secondo il modello).
#ifndef TOUCH_HALF
#define TOUCH_HALF 120
#endif

struct StepTouch {
  static constexpr uint32_t HOLD_MIN_MS = 700;      // piu' breve: tocco involontario
  static constexpr uint32_t HOLD_MAX_MS = 3000;     // piu' lungo: dito appoggiato
  static constexpr uint32_t AFTER_BUTTON_MS = 800;  // tocchi appena dopo la pressione: ignorati
  static constexpr uint8_t MISSES_TO_RELEASE = 3;   // letture senza dito (una ogni 25 ms) per dire "alzato"

  bool active = false;
  bool spoiled = false;
  bool buttonSeen = false;
  uint32_t buttonAt = 0;
  uint32_t startedAt = 0;
  uint32_t lastSeenAt = 0;
  uint8_t misses = 0;
  int x = 0;

  // Da chiamare ogni volta che il pulsante risulta premuto.
  void button(uint32_t now) {
    buttonSeen = true;
    buttonAt = now;
    if (active) spoiled = true;
  }

  // Da chiamare quando la manopola viene girata.
  void turned() {
    if (active) spoiled = true;
  }

  // Vero quando il dito e' rimasto abbastanza: alzandolo ora il passo cambia.
  bool ready(uint32_t now) const {
    return active && !spoiled && now - startedAt >= HOLD_MIN_MS && now - startedAt <= HOLD_MAX_MS;
  }

  // Una lettura del touch. Restituisce -1 (meta' sinistra), +1 (meta' destra) oppure 0.
  int update(bool finger, int fingerX, uint32_t now) {
    if (finger) {
      if (!active) {
        active = true;
        spoiled = buttonSeen && now - buttonAt < AFTER_BUTTON_MS;
        startedAt = now;
        x = fingerX;
      }
      misses = 0;
      lastSeenAt = now;
      return 0;
    }
    if (!active || ++misses < MISSES_TO_RELEASE) return 0;
    active = false;
    const uint32_t held = lastSeenAt - startedAt;
    if (spoiled || held < HOLD_MIN_MS || held > HOLD_MAX_MS) return 0;
    return x < TOUCH_HALF ? -1 : 1;
  }
};
