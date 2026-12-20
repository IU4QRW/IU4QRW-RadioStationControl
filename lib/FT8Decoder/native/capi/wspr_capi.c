/*
  wspr_capi.c - wsprd di WSJT-X 3.0.2 dentro la DLL di riferimento.

  wsprd.c (non modificato) viene incluso qui con main rinominato in wsprd_main e con printf
  e fprintf intercettati: la riga di ALL_WSPR.TXT riceve come argomenti variabili i valori
  esatti di ogni decodifica (snr, dt, freq, sync... in doppia precisione), che vengono
  conservati per il confronto al bit. Tutto il resto va nei file come in wsprd.
  Le funzioni interne di wsprd.c (readwavfile, sync_and_demodulate, ...) restano esportate.
*/
#include <stdio.h>
#include <stdarg.h>
#include <string.h>
#include <locale.h>
#include <unistd.h>
#include <getopt.h>

typedef struct {
    char message[24];
    double snr, dt, freq, sync;
    int drift, ipass, blocksize, jitter, decodetype, nhardmin;
    unsigned int cycles, metric;
} wsprw_rec;

#define WSPRW_MAXREC 64
static wsprw_rec g_rec[WSPRW_MAXREC];
static int g_nrec;

static int wsprw_fprintf(FILE *f, const char *fmt, ...)
{
    va_list ap;
    if (strncmp(fmt, "%6s %4s %3.0f %5.2f %11.7f", 26) == 0 && g_nrec < WSPRW_MAXREC) {
        wsprw_rec *r = &g_rec[g_nrec++];
        va_start(ap, fmt);
        (void)va_arg(ap, char *);           /* date */
        (void)va_arg(ap, char *);           /* time */
        r->snr = va_arg(ap, double);
        r->dt = va_arg(ap, double);
        r->freq = va_arg(ap, double);
        strncpy(r->message, va_arg(ap, char *), 23);
        r->message[23] = 0;
        r->drift = va_arg(ap, int);
        r->sync = va_arg(ap, double);
        r->ipass = va_arg(ap, int);
        r->blocksize = va_arg(ap, int);
        r->jitter = va_arg(ap, int);
        r->decodetype = va_arg(ap, int);
        r->nhardmin = va_arg(ap, int);
        r->cycles = va_arg(ap, unsigned int);
        r->metric = va_arg(ap, unsigned int);
        va_end(ap);
    }
    va_start(ap, fmt);
    int n = vfprintf(f, fmt, ap);
    va_end(ap);
    return n;
}

static int wsprw_printf(const char *fmt, ...)
{
    (void)fmt;      /* l'uscita su console di wsprd non serve */
    return 0;
}

/* La wisdom di FFTW passa per un FILE* della UCRT, ma libfftw3f-3.dll usa un'altra CRT (crash).
   Con FFTW_ESTIMATE la wisdom di wsprd non cambia i piani, quindi import ed export sono nulli. */
#include <fftw3.h>
#define fftwf_import_wisdom_from_file(f) 0
#define fftwf_export_wisdom_to_file(f) ((void)0)

#define main wsprd_main
#define fprintf wsprw_fprintf
#define printf wsprw_printf
#include "wsprd.c"
#undef printf
#undef fprintf
#undef main

/* Esegue wsprd con gli argomenti dati (argv[0] = nome del programma). */
int wsprw_run(int argc, char **argv)
{
    optind = 0;            /* getopt di mingw-w64: 0 = ricomincia da capo (optreset) */
    g_nrec = 0;
    /* wsprd in WSJT-X e' un processo a se', con il locale "C": qui il processo ospite potrebbe averne
       attivato un altro (virgola decimale) e strtod("14.0956") darebbe 14 */
    char *old = setlocale(LC_NUMERIC, NULL);
    char saved[64] = "C";
    if (old) { strncpy(saved, old, sizeof saved - 1); saved[sizeof saved - 1] = 0; }
    setlocale(LC_NUMERIC, "C");
    int rc = wsprd_main(argc, argv);
    setlocale(LC_NUMERIC, saved);
    return rc;
}

/* Decodifiche dell'ultima esecuzione, nell'ordine di stampa (frequenza crescente). */
int wsprw_results(wsprw_rec *out, int max)
{
    int n = g_nrec < max ? g_nrec : max;
    memcpy(out, g_rec, sizeof(wsprw_rec) * n);
    return g_nrec;
}

/* Tabella delle metriche di Fano come in wsprd (bias 0.45 di default). */
void wsprw_mettab(float bias, int mettab[2][256])
{
#include "metric_tables.c"
    for (int i = 0; i < 256; i++) {
        mettab[0][i] = round(10 * (metric_tables[2][i] - bias));
        mettab[1][i] = round(10 * (metric_tables[2][255 - i] - bias));
    }
}
