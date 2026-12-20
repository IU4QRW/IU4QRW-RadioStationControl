/* crc_c.c - CRC "augmented" compatibili con boost::augmented_crc usato da WSJT-X
 * (lib/crc10.cpp, crc13.cpp, crc14.cpp), senza dipendenza da Boost.
 * Registro inizializzato a 0, nessuna riflessione, nessun XOR finale; il
 * messaggio contiene gia' i bit di CRC (azzerati per il calcolo) in coda.
 * GPLv3, come WSJT-X. */
#include <stdbool.h>

static unsigned augmented_crc(const unsigned char *data, int length,
                              int width, unsigned poly)
{
    unsigned reg = 0, top = 1u << (width - 1), mask = (1u << width) - 1;
    for (int i = 0; i < length; i++) {
        for (int b = 7; b >= 0; b--) {
            unsigned msb = reg & top;
            reg = ((reg << 1) | ((data[i] >> b) & 1u)) & mask;
            if (msb) reg ^= poly;
        }
    }
    return reg;
}

#define POLY14 0x2757u
#define POLY13 0x15D7u
#define POLY10 0x08Fu

short crc14(unsigned char const *data, int length) { return (short)augmented_crc(data, length, 14, POLY14); }
bool crc14_check(unsigned char const *data, int length) { return augmented_crc(data, length, 14, POLY14) == 0; }
short crc13(unsigned char const *data, int length) { return (short)augmented_crc(data, length, 13, POLY13); }
bool crc13_check(unsigned char const *data, int length) { return augmented_crc(data, length, 13, POLY13) == 0; }
short crc10(unsigned char const *data, int length) { return (short)augmented_crc(data, length, 10, POLY10); }
bool crc10_check(unsigned char const *data, int length) { return augmented_crc(data, length, 10, POLY10) == 0; }
