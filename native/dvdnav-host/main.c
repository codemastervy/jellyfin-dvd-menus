/* SPDX-License-Identifier: GPL-2.0-or-later
 * dvdnav-host — runs the real libdvdnav VM over a .dvdmenu sidecar, sandboxed.
 * Built on libdvdnav and libdvdread (VideoLAN, GPL-2.0-or-later).
 *
 *   dvdnav-host trace <file.dvdmenu> [--keys k1,k2,...] [--max-blocks N] [--no-sandbox]
 *   dvdnav-host trace --dir <path-containing-VIDEO_TS> [...]          (reference: plain dvdnav_open)
 *   dvdnav-host selftest <file.dvdmenu> socket|open|ok                 (sandbox check; socket/open must be killed)
 *
 * Keys: up down left right enter  menu:root menu:title menu:audio menu:sub menu:chapter  btn:N
 */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

#include <dvdnav/dvdnav.h>

#include "sandbox.h"
#include "zipvfs.h"

#define HOST_VERSION "0.0.1-spike"

static void out(const char *fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(buf, sizeof buf - 1, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > (int)sizeof buf - 2) n = (int)sizeof buf - 2;
    buf[n++] = '\n';
    const char *p = buf;
    while (n > 0) {
        ssize_t w = write(1, p, (size_t)n);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) _exit(3);
        p += w; n -= (int)w;
    }
}

static void die(const char *what, const char *detail) {
    out("{\"ev\":\"error\",\"what\":\"%s\",\"detail\":\"%s\"}", what, detail ? detail : "");
    exit(2);
}

static const char *domain_name(dvdnav_t *nav) {
    if (dvdnav_is_domain_fp(nav)) return "FP";
    if (dvdnav_is_domain_vmgm(nav)) return "VMGM";
    if (dvdnav_is_domain_vtsm(nav)) return "VTSM";
    if (dvdnav_is_domain_vts(nav)) return "VTS";
    return "?";
}

typedef struct {
    char **keys;
    int nkeys, next;
} keyscript;

static int apply_key(dvdnav_t *nav, const char *k) {
    pci_t *pci = dvdnav_get_current_nav_pci(nav);
    if (!strcmp(k, "up")) return dvdnav_upper_button_select(nav, pci);
    if (!strcmp(k, "down")) return dvdnav_lower_button_select(nav, pci);
    if (!strcmp(k, "left")) return dvdnav_left_button_select(nav, pci);
    if (!strcmp(k, "right")) return dvdnav_right_button_select(nav, pci);
    if (!strcmp(k, "enter")) return dvdnav_button_activate(nav, pci);
    if (!strncmp(k, "btn:", 4)) return dvdnav_button_select_and_activate(nav, pci, atoi(k + 4));
    if (!strcmp(k, "menu:root")) return dvdnav_menu_call(nav, DVD_MENU_Root);
    if (!strcmp(k, "menu:title")) return dvdnav_menu_call(nav, DVD_MENU_Title);
    if (!strcmp(k, "menu:audio")) return dvdnav_menu_call(nav, DVD_MENU_Audio);
    if (!strcmp(k, "menu:sub")) return dvdnav_menu_call(nav, DVD_MENU_Subpicture);
    if (!strcmp(k, "menu:chapter")) return dvdnav_menu_call(nav, DVD_MENU_Part);
    return DVDNAV_STATUS_ERR;
}

static void emit_pos(dvdnav_t *nav, const char *ev) {
    int32_t title = 0, pgcn = 0, pgn = 0, part = 0;
    dvdnav_current_title_program(nav, &title, &pgcn, &pgn);
    int32_t t2 = 0;
    dvdnav_current_title_info(nav, &t2, &part);
    out("{\"ev\":\"%s\",\"domain\":\"%s\",\"title\":%d,\"part\":%d,\"pgcn\":%d,\"pgn\":%d,"
        "\"audio\":%d,\"spu\":%d,\"angle\":%d}",
        ev, domain_name(nav), title, part, pgcn, pgn,
        dvdnav_get_active_audio_stream(nav), dvdnav_get_active_spu_stream(nav), 0);
}

static int run_trace(dvdnav_t *nav, keyscript *ks, long max_blocks) {
    static uint8_t buf[DVD_VIDEO_LB_LEN];
    long blocks = 0, data_blocks = 0;
    int last_btn_ns = -1;
    uint32_t last_hli_ss = 0xFFFFFFFF;
    int menu_ready = 0;

    dvdnav_set_PGC_positioning_flag(nav, 1);
    dvdnav_set_readahead_flag(nav, 0);
    dvdnav_menu_language_select(nav, "en");
    dvdnav_audio_language_select(nav, "en");
    dvdnav_spu_language_select(nav, "en");

    for (;;) {
        int ev = 0, len = 0;
        uint8_t *b = buf;
        if (++blocks > max_blocks) { out("{\"ev\":\"end\",\"reason\":\"block-limit\"}"); return 4; }
        if (dvdnav_get_next_block(nav, b, &ev, &len) != DVDNAV_STATUS_OK)
            die("get_next_block", dvdnav_err_to_string(nav));
        switch (ev) {
        case DVDNAV_BLOCK_OK:
            data_blocks++;
            break;
        case DVDNAV_NOP:
            break;
        case DVDNAV_STILL_FRAME: {
            dvdnav_still_event_t *s = (dvdnav_still_event_t *)b;
            pci_t *pci = dvdnav_get_current_nav_pci(nav);
            int buttons = pci ? pci->hli.hl_gi.btn_ns : 0;
            out("{\"ev\":\"still\",\"len\":%d,\"buttons\":%d}", s->length, buttons);
            if (buttons > 0 && ks->next < ks->nkeys) {
                const char *k = ks->keys[ks->next++];
                int r = apply_key(nav, k);
                out("{\"ev\":\"key\",\"key\":\"%s\",\"ok\":%d,\"at\":\"still\"}", k, r == DVDNAV_STATUS_OK);
                if (r == DVDNAV_STATUS_OK && strncmp(k, "enter", 5) && strncmp(k, "btn:", 4) && strncmp(k, "menu:", 5)) {
                    int32_t cur = 0;
                    dvdnav_get_current_highlight(nav, &cur);
                    out("{\"ev\":\"highlight\",\"btn\":%d}", cur);
                }
                break; /* stay in the still; libdvdnav jumps on activate */
            }
            if (s->length == 0xff) { out("{\"ev\":\"end\",\"reason\":\"idle-still\",\"data\":%ld}", data_blocks); return 0; }
            dvdnav_still_skip(nav);
            break;
        }
        case DVDNAV_WAIT:
            dvdnav_wait_skip(nav);
            break;
        case DVDNAV_SPU_CLUT_CHANGE:
            out("{\"ev\":\"clut\"}");
            break;
        case DVDNAV_SPU_STREAM_CHANGE: {
            dvdnav_spu_stream_change_event_t *e = (dvdnav_spu_stream_change_event_t *)b;
            out("{\"ev\":\"spu\",\"wide\":%d,\"letterbox\":%d,\"panscan\":%d,\"logical\":%d}",
                e->physical_wide, e->physical_letterbox, e->physical_pan_scan, e->logical);
            break;
        }
        case DVDNAV_AUDIO_STREAM_CHANGE: {
            dvdnav_audio_stream_change_event_t *e = (dvdnav_audio_stream_change_event_t *)b;
            out("{\"ev\":\"audio\",\"physical\":%d,\"logical\":%d}", e->physical, e->logical);
            break;
        }
        case DVDNAV_VTS_CHANGE: {
            dvdnav_vts_change_event_t *e = (dvdnav_vts_change_event_t *)b;
            out("{\"ev\":\"vts\",\"old\":%d,\"new\":%d,\"oldDomain\":%d,\"newDomain\":%d}",
                e->old_vtsN, e->new_vtsN, e->old_domain, e->new_domain);
            break;
        }
        case DVDNAV_CELL_CHANGE: {
            dvdnav_cell_change_event_t *e = (dvdnav_cell_change_event_t *)b;
            emit_pos(nav, "cell");
            out("{\"ev\":\"cellinfo\",\"cellN\":%d,\"pgN\":%d,\"cellLen\":%lld,\"pgLen\":%lld,\"pgcLen\":%lld,"
                "\"cellStart\":%lld,\"pgStart\":%lld}",
                e->cellN, e->pgN, (long long)e->cell_length, (long long)e->pg_length, (long long)e->pgc_length,
                (long long)e->cell_start, (long long)e->pg_start);
            menu_ready = 0;
            last_btn_ns = -1;
            last_hli_ss = 0xFFFFFFFF;
            break;
        }
        case DVDNAV_NAV_PACKET: {
            pci_t *pci = dvdnav_get_current_nav_pci(nav);
            int ns = pci->hli.hl_gi.btn_ns;
            if (ns != last_btn_ns || pci->hli.hl_gi.hli_ss != last_hli_ss) {
                int32_t cur = 0;
                dvdnav_get_current_highlight(nav, &cur);
                out("{\"ev\":\"buttons\",\"n\":%d,\"hli_ss\":%u,\"cur\":%d}", ns, pci->hli.hl_gi.hli_ss, cur);
                last_btn_ns = ns;
                last_hli_ss = pci->hli.hl_gi.hli_ss;
                menu_ready = ns > 0 && (pci->hli.hl_gi.hli_ss & 0x03) != 0;
            }
            if (menu_ready && !dvdnav_is_domain_vts(nav) && ks->next < ks->nkeys) {
                const char *k = ks->keys[ks->next++];
                int r = apply_key(nav, k);
                out("{\"ev\":\"key\",\"key\":\"%s\",\"ok\":%d,\"at\":\"nav\"}", k, r == DVDNAV_STATUS_OK);
                int32_t cur = 0;
                dvdnav_get_current_highlight(nav, &cur);
                out("{\"ev\":\"highlight\",\"btn\":%d}", cur);
            } else if (menu_ready && ks->next >= ks->nkeys && !dvdnav_is_domain_vts(nav)) {
                out("{\"ev\":\"end\",\"reason\":\"idle-menu\",\"data\":%ld}", data_blocks);
                return 0;
            }
            break;
        }
        case DVDNAV_HIGHLIGHT: {
            dvdnav_highlight_event_t *e = (dvdnav_highlight_event_t *)b;
            out("{\"ev\":\"hl\",\"display\":%d,\"btn\":%d,\"rect\":[%d,%d,%d,%d]}",
                e->display, e->buttonN, e->sx, e->sy, e->ex, e->ey);
            break;
        }
        case DVDNAV_HOP_CHANNEL:
            out("{\"ev\":\"hop\"}");
            break;
        case DVDNAV_STOP:
            out("{\"ev\":\"end\",\"reason\":\"stop\",\"data\":%ld}", data_blocks);
            return 0;
        default:
            out("{\"ev\":\"unknown\",\"code\":%d}", ev);
            break;
        }
    }
}

static keyscript parse_keys(char *s) {
    keyscript k = { 0 };
    if (!s || !*s) return k;
    int n = 1;
    for (char *p = s; *p; p++) if (*p == ',') n++;
    k.keys = calloc((size_t)n, sizeof(char *));
    char *save = NULL;
    for (char *t = strtok_r(s, ",", &save); t; t = strtok_r(NULL, ",", &save)) k.keys[k.nkeys++] = t;
    return k;
}

static zv_archive g_zip;

static dvdnav_t *open_sidecar(const char *path, int sandbox, int debug_trap) {
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0) die("open", strerror(errno));
    const char *err = NULL;
    if (zv_open_fd(&g_zip, fd, &err) != 0) die("zip", err);
    void *fs = zv_make_filesystem(&g_zip);
    if (!fs) die("oom", NULL);
    if (sandbox) {
        sandbox_opts o = { .mem_bytes = 256ull << 20, .cpu_seconds = 30, .debug_trap = debug_trap,
#if defined(__linux__)
                           .require_seccomp = 1
#endif
        };
        if (sandbox_enter(&o, &err) != 0) die("sandbox", err);
    }
    dvdnav_t *nav = NULL;
    if (dvdnav_open_files(&nav, NULL, NULL, ZV_ROOT, fs) != DVDNAV_STATUS_OK) die("dvdnav_open_files", "");
    return nav;
}

int main(int argc, char **argv) {
    if (argc >= 2 && !strcmp(argv[1], "--version")) {
        out("{\"host\":\"%s\",\"libdvdnav\":\"%s\"}", HOST_VERSION, dvdnav_version());
        return 0;
    }
    if (argc >= 4 && !strcmp(argv[1], "selftest")) {
        int debug = getenv("DVDNAV_HOST_DEBUG_SECCOMP") != NULL;
        dvdnav_t *nav = open_sidecar(argv[2], 1, debug);
        out("{\"ev\":\"sandboxed\",\"title\":\"%s\"}", "");
        if (!strcmp(argv[3], "socket")) {
            int s = socket(AF_INET, SOCK_STREAM, 0);
            out("{\"ev\":\"selftest\",\"socket\":%d}", s);
            return 1; /* reaching here means the sandbox failed */
        }
        if (!strcmp(argv[3], "open")) {
            int f = open("/etc/hostname", O_RDONLY);
            out("{\"ev\":\"selftest\",\"open\":%d}", f);
            return 1;
        }
        dvdnav_close(nav);
        out("{\"ev\":\"selftest\",\"ok\":1}");
        return 0;
    }
    if (argc >= 3 && !strcmp(argv[1], "trace")) {
        const char *dir = NULL, *file = NULL;
        char *keys = NULL;
        long max_blocks = 2000000;
        int sandbox = 1;
        for (int i = 2; i < argc; i++) {
            if (!strcmp(argv[i], "--dir") && i + 1 < argc) dir = argv[++i];
            else if (!strcmp(argv[i], "--keys") && i + 1 < argc) keys = argv[++i];
            else if (!strcmp(argv[i], "--max-blocks") && i + 1 < argc) max_blocks = atol(argv[++i]);
            else if (!strcmp(argv[i], "--no-sandbox")) sandbox = 0;
            else file = argv[i];
        }
        keyscript ks = parse_keys(keys);
        dvdnav_t *nav = NULL;
        if (dir) {
            if (dvdnav_open(&nav, dir) != DVDNAV_STATUS_OK) die("dvdnav_open", dir);
        } else if (file) {
            nav = open_sidecar(file, sandbox, getenv("DVDNAV_HOST_DEBUG_SECCOMP") != NULL);
        } else {
            die("usage", "trace needs a file or --dir");
        }
        int rc = run_trace(nav, &ks, max_blocks);
        dvdnav_close(nav);
        return rc;
    }
    fprintf(stderr, "usage: dvdnav-host trace <file.dvdmenu>|--dir <dir> [--keys k,...] | selftest <file> socket|open|ok | --version\n");
    return 64;
}
