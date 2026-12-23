/* SPDX-License-Identifier: GPL-2.0-or-later */
#define _GNU_SOURCE
#include "engine.h"

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { STOP_FRESH_NAV = 1, STOP_TARGET = 2 };

static int cur_domain(dvdnav_t *nav) {
    if (dvdnav_is_domain_fp(nav)) return 1;
    if (dvdnav_is_domain_vmgm(nav)) return 2;
    if (dvdnav_is_domain_vtsm(nav)) return 3;
    if (dvdnav_is_domain_vts(nav)) return 4;
    return 0;
}

/* VM position in every domain (patch 0003); vts is 0 in VMGM/first play. */
static void position(dvdnav_t *nav, int32_t *vts, int32_t *pgcn, int32_t *pgn, int32_t *cell) {
    int32_t dom = 0;
    *vts = *pgcn = *pgn = *cell = 0;
    if (dvdnav_get_position_info(nav, &dom, vts, pgcn, pgn, cell) != DVDNAV_STATUS_OK) return;
    if (dom == DVD_DOMAIN_FirstPlay || dom == DVD_DOMAIN_VMGM) *vts = 0;
}

static const char *domain_name(int d) {
    static const char *n[] = { "?", "FP", "VMGM", "VTSM", "VTS" };
    return (d >= 0 && d <= 4) ? n[d] : "?";
}

static void begin(engine *e) {
    e->start_domain = e->domain;
    e->start_vts = e->vts;
    e->start_pgcn = e->pgcn;
    e->pgc_changed = 0;
    e->hop = 0;
    e->error[0] = 0;
}

void eng_json_safe(char *s) {
    for (; *s; s++) {
        if (*s == '"') *s = '\'';
        else if (*s == '\\') *s = '/';
        else if ((unsigned char)*s < 0x20 || (unsigned char)*s > 0x7e) *s = ' ';
    }
}

static void set_error(engine *e, const char *msg) {
    snprintf(e->error, sizeof e->error, "%s", msg);
    eng_json_safe(e->error);
    e->phase = PH_ERROR;
}

static void settle_phase(engine *e) {
    if (e->phase == PH_ERROR || e->phase == PH_STOP || e->phase == PH_STILL) return;
    e->phase = cur_domain(e->nav) == 4 ? PH_PLAY : PH_MENU;
}

/* Core loop. Returns 0 when it stopped normally, -1 on error. */
static int pump(engine *e, int mode, int64_t target) {
    long budget = e->block_budget;
    for (;;) {
        int ev = 0, len = 0;
        uint8_t *b = e->buf;
        if (budget-- <= 0) { set_error(e, "block budget exceeded (looping disc?)"); return -1; }
        e->blocks_total++;
        if (dvdnav_get_next_block(e->nav, b, &ev, &len) != DVDNAV_STATUS_OK) {
            set_error(e, dvdnav_err_to_string(e->nav));
            return -1;
        }
        switch (ev) {
        case DVDNAV_BLOCK_OK:
        case DVDNAV_NOP:
        case DVDNAV_SPU_CLUT_CHANGE:
        case DVDNAV_SPU_STREAM_CHANGE:
        case DVDNAV_AUDIO_STREAM_CHANGE:
        case DVDNAV_HIGHLIGHT:
            break;
        case DVDNAV_VTS_CHANGE:
            e->vts = ((dvdnav_vts_change_event_t *)b)->new_vtsN;
            break;
        case DVDNAV_HOP_CHANNEL:
            /* a jump (button, link, post command): whatever comes next is a new position */
            e->hop = 1;
            e->pgc_changed = 1;
            break;
        case DVDNAV_WAIT:
            /* no decoder FIFO to drain */
            dvdnav_wait_skip(e->nav);
            break;
        case DVDNAV_CELL_CHANGE: {
            int32_t vts = 0, pgcn = 0, pgn = 0, celln = 0;
            dvdnav_cell_change_event_t *c = (dvdnav_cell_change_event_t *)b;
            position(e->nav, &vts, &pgcn, &pgn, &celln);
            e->vts = vts;
            int d = cur_domain(e->nav);
            if (d != e->start_domain || pgcn != e->start_pgcn || e->vts != e->start_vts) e->pgc_changed = 1;
            if (d == e->domain && pgcn == e->pgcn && c->cellN <= e->cell) e->pgc_changed = 1; /* restart */
            e->domain = d;
            e->pgcn = pgcn;
            e->cell = c->cellN;
            e->fresh = 1;
            e->phase = PH_MENU; /* settled at the stop */
            break;
        }
        case DVDNAV_NAV_PACKET: {
            int was_fresh = e->fresh;
            e->fresh = 0;
            e->phase = PH_MENU;
            if (mode == STOP_FRESH_NAV && was_fresh) { settle_phase(e); return 0; }
            if (mode == STOP_TARGET) {
                if (e->pgc_changed && was_fresh) { settle_phase(e); return 0; }
                if (dvdnav_get_current_time(e->nav) >= target) { settle_phase(e); return 0; }
            }
            break;
        }
        case DVDNAV_STILL_FRAME: {
            dvdnav_still_event_t *s = (dvdnav_still_event_t *)b;
            e->still_len = s->length;
            e->phase = PH_STILL;
            return 0;
        }
        case DVDNAV_STOP:
            e->phase = PH_STOP;
            return 0;
        default:
            break;
        }
    }
}

int eng_init(engine *e, dvdnav_t *nav, const char *menu_lang, const char *audio_lang, const char *spu_lang,
             int region_mask, int wide_tv, int letterbox) {
    memset(e, 0, sizeof *e);
    e->nav = nav;
    e->still_len = -1;
    e->block_budget = 400000;
    e->domain = 1;
    dvdnav_set_PGC_positioning_flag(nav, 1);
    dvdnav_set_readahead_flag(nav, 0);
    if (menu_lang && *menu_lang) dvdnav_menu_language_select(nav, (char *)menu_lang);
    if (audio_lang && *audio_lang) dvdnav_audio_language_select(nav, (char *)audio_lang);
    if (spu_lang && *spu_lang) dvdnav_spu_language_select(nav, (char *)spu_lang);
    if (region_mask > 0) dvdnav_set_region_mask(nav, region_mask);
    /* SPRM14 player config: 4:3 TV (pan&scan) or 16:9 TV; letterbox preference */
    (void)wide_tv; (void)letterbox; /* libdvdnav exposes no setter; it defaults to pan&scan on 4:3 */
    return 0;
}

int eng_run(engine *e) {
    if (e->phase == PH_STOP) return 0;
    begin(e);
    int r = pump(e, STOP_FRESH_NAV, 0);
    e->version++;
    return r;
}

int eng_advance(engine *e, int64_t target) {
    if (e->phase == PH_STOP || e->phase == PH_STILL) { e->version++; return 0; }
    begin(e);
    int r = pump(e, STOP_TARGET, target);
    e->version++;
    return r;
}

int eng_seek(engine *e, int64_t target) {
    if (cur_domain(e->nav) != 4) { e->version++; return eng_advance(e, target); }
    begin(e);
    if (target < 0) target = 0;
    if (dvdnav_time_search(e->nav, (uint64_t)target) != DVDNAV_STATUS_OK) {
        set_error(e, "time search failed");
        e->version++;
        return -1;
    }
    e->phase = PH_PLAY;
    int r = pump(e, STOP_TARGET, target);
    e->version++;
    return r;
}

/* After an action that may jump: if the first event is a hop, run to the new position;
   otherwise stay (no jump happened). */
static int after_action(engine *e) {
    int ev = 0, len = 0;
    uint8_t *b = e->buf;
    begin(e);
    if (dvdnav_get_next_block(e->nav, b, &ev, &len) != DVDNAV_STATUS_OK) {
        set_error(e, dvdnav_err_to_string(e->nav));
        return -1;
    }
    e->blocks_total++;
    if (ev == DVDNAV_HOP_CHANNEL) {
        e->hop = 1;
        e->phase = PH_MENU;
        e->still_len = -1;
        return pump(e, STOP_FRESH_NAV, 0);
    }
    if (ev == DVDNAV_STILL_FRAME) {
        e->still_len = ((dvdnav_still_event_t *)b)->length;
        e->phase = PH_STILL;
        return 0;
    }
    if (ev == DVDNAV_STOP) { e->phase = PH_STOP; return 0; }
    if (ev == DVDNAV_CELL_CHANGE || ev == DVDNAV_NAV_PACKET) {
        /* rare: the data moved on by itself; let the normal pump account for it */
        return pump(e, STOP_FRESH_NAV, 0);
    }
    settle_phase(e);
    return 0;
}

int eng_key(engine *e, const char *k) {
    pci_t *pci = dvdnav_get_current_nav_pci(e->nav);
    dvdnav_status_t st;
    int activates = 0;
    if (!strcmp(k, "up")) st = dvdnav_upper_button_select(e->nav, pci);
    else if (!strcmp(k, "down")) st = dvdnav_lower_button_select(e->nav, pci);
    else if (!strcmp(k, "left")) st = dvdnav_left_button_select(e->nav, pci);
    else if (!strcmp(k, "right")) st = dvdnav_right_button_select(e->nav, pci);
    else if (!strcmp(k, "enter")) { st = dvdnav_button_activate(e->nav, pci); activates = 1; }
    else { e->version++; return -2; }
    (void)st;
    int r = 0;
    /* select may trigger an auto-action button, which jumps like an activate */
    if (activates || (pci && pci->hli.hl_gi.btn_ns > 0)) r = after_action(e);
    e->version++;
    return r;
}

int eng_button(engine *e, int n, int activate) {
    pci_t *pci = dvdnav_get_current_nav_pci(e->nav);
    if (!pci || n < 1 || n > pci->hli.hl_gi.btn_ns) { e->version++; return -2; }
    if (activate) dvdnav_button_select_and_activate(e->nav, pci, n);
    else dvdnav_button_select(e->nav, pci, n);
    int r = after_action(e);
    e->version++;
    return r;
}

int eng_menu(engine *e, const char *which) {
    DVDMenuID_t m;
    if (!strcmp(which, "root")) m = DVD_MENU_Root;
    else if (!strcmp(which, "title")) m = DVD_MENU_Title;
    else if (!strcmp(which, "audio")) m = DVD_MENU_Audio;
    else if (!strcmp(which, "sub")) m = DVD_MENU_Subpicture;
    else if (!strcmp(which, "chapter")) m = DVD_MENU_Part;
    else if (!strcmp(which, "angle")) m = DVD_MENU_Angle;
    else if (!strcmp(which, "escape")) m = DVD_MENU_Escape;
    else { e->version++; return -2; }
    if (dvdnav_menu_call(e->nav, m) != DVDNAV_STATUS_OK) { e->version++; return 1; /* no such menu */ }
    e->still_len = -1;
    if (e->phase == PH_STILL) e->phase = PH_MENU;
    int r = after_action(e);
    e->version++;
    return r;
}

int eng_still_done(engine *e) {
    if (e->phase != PH_STILL) { e->version++; return 0; }
    dvdnav_still_skip(e->nav);
    e->still_len = -1;
    e->phase = PH_MENU;
    begin(e);
    /* continue like an advance to the end: the next stop is a new PGC, still or stop */
    int r = pump(e, STOP_FRESH_NAV, 0);
    e->version++;
    return r;
}

/* ---------------------------------------------------------------- JSON state */

typedef struct { char *p; int left; int len; } sb;

static void ap(sb *s, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static void ap(sb *s, const char *fmt, ...) {
    va_list ap_;
    va_start(ap_, fmt);
    int n = vsnprintf(s->p, s->left > 0 ? (size_t)s->left : 0, fmt, ap_);
    va_end(ap_);
    if (n < 0) return;
    if (n >= s->left) { s->left = 0; s->len += n; return; }
    s->p += n; s->left -= n; s->len += n;
}

int eng_state_json(engine *e, char *out, int cap) {
    sb s = { out, cap, 0 };
    static const char *ph[] = { "menu", "play", "still", "stop", "error" };
    int32_t title = 0, pgcn = 0, pgn = 0, t2 = 0, part = 0, vts = 0, celln = 0;
    dvdnav_current_title_program(e->nav, &title, &pgcn, &pgn);
    dvdnav_current_title_info(e->nav, &t2, &part);
    position(e->nav, &vts, &pgcn, &pgn, &celln);
    int d = cur_domain(e->nav);
    ap(&s, "{\"v\":%ld,\"phase\":\"%s\",\"domain\":\"%s\",\"vts\":%d,\"title\":%d,\"part\":%d,\"pgcn\":%d,\"pgn\":%d,\"cell\":%d",
       e->version, ph[e->phase], domain_name(d), vts, title, part, pgcn, pgn, e->cell);
    ap(&s, ",\"time\":%lld,\"still\":%d,\"hop\":%d,\"aspect\":%d",
       (long long)dvdnav_get_current_time(e->nav), e->phase == PH_STILL ? e->still_len : -1, e->hop,
       dvdnav_get_video_aspect(e->nav));
    ap(&s, ",\"audio\":%d,\"spu\":%d", dvdnav_get_active_audio_stream(e->nav), dvdnav_get_active_spu_stream(e->nav));
    int32_t cur_angle = 0, n_angles = 0;
    if (d == 4) dvdnav_get_angle_info(e->nav, &cur_angle, &n_angles);
    ap(&s, ",\"angle\":%d,\"angles\":%d", cur_angle, n_angles);
    uint16_t sprm[24], gprm[16];
    if (dvdnav_get_registers(e->nav, sprm, gprm) == DVDNAV_STATUS_OK) {
        ap(&s, ",\"sprm\":[");
        for (int i = 0; i < 24; i++) ap(&s, "%s%u", i ? "," : "", sprm[i]);
        ap(&s, "],\"gprm\":[");
        for (int i = 0; i < 16; i++) ap(&s, "%s%u", i ? "," : "", gprm[i]);
        ap(&s, "]");
    }
    pci_t *pci = dvdnav_get_current_nav_pci(e->nav);
    if (pci) {
        ap(&s, ",\"vobu\":[%u,%u]", pci->pci_gi.vobu_s_ptm, pci->pci_gi.vobu_e_ptm);
        hl_gi_t *g = &pci->hli.hl_gi;
        if (g->hli_ss && g->btn_ns > 0 && d != 4) {
            int32_t cur = 0;
            dvdnav_get_current_highlight(e->nav, &cur);
            ap(&s, ",\"buttons\":{\"n\":%d,\"cur\":%d,\"hli_ss\":%d,\"s_ptm\":%u,\"e_ptm\":%u,\"se_e_ptm\":%u,"
                   "\"groups\":%d,\"fosl\":%d,\"foac\":%d,\"colit\":[",
               g->btn_ns, cur, g->hli_ss, g->hli_s_ptm, g->hli_e_ptm, g->btn_se_e_ptm, g->btngr_ns,
               g->fosl_btnn, g->foac_btnn);
            for (int i = 0; i < 3; i++)
                ap(&s, "%s[%u,%u]", i ? "," : "", pci->hli.btn_colit.btn_coli[i][0], pci->hli.btn_colit.btn_coli[i][1]);
            ap(&s, "],\"list\":[");
            int n = g->btn_ns > 36 ? 36 : g->btn_ns;
            for (int i = 0; i < n; i++) {
                btni_t *bt = &pci->hli.btnit[i];
                ap(&s, "%s{\"x0\":%u,\"y0\":%u,\"x1\":%u,\"y1\":%u,\"up\":%u,\"down\":%u,\"left\":%u,\"right\":%u,"
                       "\"auto\":%u,\"coln\":%u}",
                   i ? "," : "", bt->x_start, bt->y_start, bt->x_end, bt->y_end, bt->up, bt->down, bt->left,
                   bt->right, bt->auto_action_mode, bt->btn_coln);
            }
            ap(&s, "]}");
        }
    }
    if (e->error[0]) ap(&s, ",\"error\":\"%s\"", e->error);
    ap(&s, "}");
    return s.len;
}
