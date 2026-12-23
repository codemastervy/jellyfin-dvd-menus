/* SPDX-License-Identifier: GPL-2.0-or-later
 * Engine: drives libdvdnav without a clock of its own. It only reads data when told to
 * (RUN/ADVANCE), so the disc timeline follows the client's real playback position.
 */
#ifndef DVDMENU_ENGINE_H
#define DVDMENU_ENGINE_H

#include <stdint.h>
#include <dvdnav/dvdnav.h>

typedef enum { PH_MENU = 0, PH_PLAY, PH_STILL, PH_STOP, PH_ERROR } eng_phase;

typedef struct {
    dvdnav_t *nav;
    eng_phase phase;
    int still_len;          /* seconds; 255 = infinite; -1 none */
    long version;
    long blocks_total;
    long block_budget;      /* per request */
    int fresh;              /* a cell change happened since the last NAV packet */
    int domain, vts, pgcn, cell;   /* at last cell change */
    int pgc_changed;        /* domain/vts/pgc differs from the start of the request */
    int start_domain, start_vts, start_pgcn;
    int hop;                /* a jump happened during the request */
    char error[96];
    uint8_t buf[2048];
} engine;

int  eng_init(engine *e, dvdnav_t *nav, const char *menu_lang, const char *audio_lang, const char *spu_lang,
              int region_mask, int wide_tv, int letterbox);
/* RUN: read until the first NAV packet after a cell change, a still, or stop. */
int  eng_run(engine *e);
/* ADVANCE: read until PGC time >= target (90 kHz), or an earlier still / PGC change / stop. */
int  eng_advance(engine *e, int64_t target);
/* SEEK: hardware-player style jump inside the current title PGC (time search), then RUN. */
int  eng_seek(engine *e, int64_t target);
int  eng_key(engine *e, const char *key);         /* up/down/left/right/enter */
int  eng_button(engine *e, int n, int activate);  /* select (and activate) button n */
int  eng_menu(engine *e, const char *which);      /* root/title/audio/sub/chapter/angle/escape */
int  eng_still_done(engine *e);
/* Writes the state as one JSON line into out (cap bytes). Returns length. */
int  eng_state_json(engine *e, char *out, int cap);
/* Makes a string safe to put between quotes in a JSON line (in place). */
void eng_json_safe(char *s);

#endif
