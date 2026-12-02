// Sceglie per quale modello si compila il firmware. Il file qui e' quello del CrowPanel 1.28": lo script
// firmware\crea-pacchetto.ps1 lo sostituisce, nella copia di lavoro, con il modello da compilare.
//   BOARD_CROWPANEL_128 : CrowPanel 1.28" HMI ESP32 Rotary Display (schermo 240x240, GC9A01, 5 LED)
//   BOARD_CROWPANEL_146 : CrowPanel 1.46" HMI ESP32 Rotary Display (schermo 360x360, ST77961, 8 LED)
#pragma once
#define BOARD_CROWPANEL_128
