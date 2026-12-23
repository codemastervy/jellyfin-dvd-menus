/* SPDX-License-Identifier: GPL-2.0-or-later
 * dvdnav-host — runs the real libdvdnav VM over a .dvdmenu sidecar, sandboxed.
 * Built on libdvdnav and libdvdread (VideoLAN, GPL-2.0-or-later).
 *
 *   dvdnav-host serve <file.dvdmenu>      sandboxed; line protocol on stdin/stdout (docs/VM.md)
 *   dvdnav-host serve --dir <dir>         reference mode: stock dvdnav_open on a VIDEO_TS folder, no sandbox
 *   dvdnav-host selftest <file> socket|open|ok
 *   dvdnav-host --version
 *
 * Commands (one per line, ASCII, max 255 chars); each gets exactly one JSON line back:
 *   INIT [menu=xx] [audio=xx] [sub=xx] [region=mask]   RUN   ADVANCE <pts90k>   SEEK <pts90k>
 *   KEY up|down|left|right|enter   SELECT <n>   ACTIVATE <n>
 *   MENU root|title|audio|sub|chapter|angle|escape   STILLDONE   STATE   QUIT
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

#include "engine.h"
#include "sandbox.h"
#include "zipvfs.h"

#define HOST_VERSION "1.0.0"
#define OUT_CAP 16384

static void write_all(int fd, const char *p, size_t n) {
    while (n > 0) {
        ssize_t w = write(fd, p, n);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) _exit(3);
        p += w;
        n -= (size_t)w;
    }
}

static void out(const char *fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(buf, sizeof buf - 1, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > (int)sizeof buf - 2) n = (int)sizeof buf - 2;
    buf[n++] = '\n';
    write_all(1, buf, (size_t)n);
}

/* Error texts can quote names from the disc: keep them from breaking the JSON line. */
static void die(const char *what, const char *detail) {
    char d[256];
    snprintf(d, sizeof d, "%s", detail ? detail : "");
    eng_json_safe(d);
    out("{\"r\":-1,\"fatal\":\"%s\",\"detail\":\"%s\"}", what, d);
    exit(2);
}

/* libdvdnav/libdvdread log lines go to stderr (never /dev/tty), capped. */
static int g_log_lines;
static void host_log(void *priv, dvdnav_logger_level_t level, const char *fmt, va_list ap) {
    (void)priv;
    if (++g_log_lines > 500) return;
    char buf[512];
    int n = snprintf(buf, sizeof buf, "dvdnav[%d]: ", (int)level);
    int m = vsnprintf(buf + n, sizeof buf - (size_t)n - 1, fmt, ap);
    if (m < 0) return;
    n += m;
    if (n > (int)sizeof buf - 2) n = (int)sizeof buf - 2;
    buf[n++] = '\n';
    write_all(2, buf, (size_t)n);
}
static const dvdnav_logger_cb g_logcb = { host_log };

static zv_archive g_zip;

static dvdnav_t *open_sidecar(const char *path, int sandbox) {
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0) die("open", strerror(errno));
    const char *err = NULL;
    /* The file is hostile: from here on nothing of it is parsed outside the sandbox and its memory/CPU limits. */
    if (sandbox) {
        sandbox_opts o = { .mem_bytes = 256ull << 20, .cpu_seconds = 600,
                           .debug_trap = getenv("DVDNAV_HOST_DEBUG_SECCOMP") != NULL,
#if defined(__linux__)
                           .require_seccomp = 1
#endif
        };
        if (sandbox_enter(&o, &err) != 0) die("sandbox", err);
    }
    if (zv_open_fd(&g_zip, fd, &err) != 0) die("zip", err);
    void *fs = zv_make_filesystem(&g_zip);
    if (!fs) die("oom", NULL);
    dvdnav_t *nav = NULL;
    if (dvdnav_open_files(&nav, NULL, &g_logcb, ZV_ROOT, fs) != DVDNAV_STATUS_OK) die("dvdnav_open_files", "not a DVD-Video structure");
    return nav;
}

static int read_line(char *buf, int cap) {
    int n = 0;
    for (;;) {
        char c;
        ssize_t r = read(0, &c, 1);
        if (r < 0 && errno == EINTR) continue;
        if (r <= 0) return n > 0 ? n : -1;
        if (c == '\n') { buf[n] = 0; return n; }
        if (n >= cap - 1) { /* overlong: drain the rest of the line, report as bad */
            while ((r = read(0, &c, 1)) > 0 && c != '\n') {}
            buf[0] = 0;
            return 0;
        }
        if (c == '\r') continue;
        if ((unsigned char)c < 0x20 || (unsigned char)c > 0x7e) { buf[0] = 0; n = 0; continue; }
        buf[n++] = c;
    }
}

static int parse_i64(const char *s, int64_t *v) {
    char *end = NULL;
    if (!s || !*s) return -1;
    errno = 0;
    long long x = strtoll(s, &end, 10);
    if (errno || *end) return -1;
    *v = x;
    return 0;
}

static const char *kv(char **toks, int n, const char *key) {
    size_t kl = strlen(key);
    for (int i = 1; i < n; i++)
        if (!strncmp(toks[i], key, kl) && toks[i][kl] == '=') return toks[i] + kl + 1;
    return NULL;
}

static void reply(engine *e, int r) {
    static char st[OUT_CAP];
    int n = eng_state_json(e, st, sizeof st);
    if (n >= (int)sizeof st) { out("{\"r\":-1,\"error\":\"state too large\"}"); return; }
    char *line = malloc((size_t)n + 32);
    if (!line) _exit(4);
    int m = snprintf(line, (size_t)n + 32, "{\"r\":%d,\"state\":%s}\n", r, st);
    write_all(1, line, (size_t)m);
    free(line);
}

static int serve(dvdnav_t *nav) {
    engine *e = calloc(1, sizeof *e);
    if (!e) die("oom", NULL);
    eng_init(e, nav, "en", "en", "en", 0, 0, 0);
    char line[256];
    int initialised = 0;
    for (;;) {
        int n = read_line(line, sizeof line);
        if (n < 0) return 0; /* EOF: plugin went away */
        char *toks[8];
        int nt = 0;
        char *save = NULL;
        for (char *t = strtok_r(line, " ", &save); t && nt < 8; t = strtok_r(NULL, " ", &save)) toks[nt++] = t;
        if (nt == 0) { out("{\"r\":-2,\"error\":\"empty or invalid command\"}"); continue; }
        const char *c = toks[0];
        int64_t v = 0;
        int r;
        if (!strcmp(c, "QUIT")) return 0;
        if (!strcmp(c, "INIT")) {
            if (initialised) { out("{\"r\":-2,\"error\":\"already initialised\"}"); continue; }
            const char *ml = kv(toks, nt, "menu"), *al = kv(toks, nt, "audio"), *sl = kv(toks, nt, "sub");
            const char *rg = kv(toks, nt, "region");
            int64_t region = 0;
            if ((ml && strlen(ml) != 2) || (al && strlen(al) != 2) || (sl && strlen(sl) != 2) ||
                (rg && (parse_i64(rg, &region) || region < 0 || region > 255))) {
                out("{\"r\":-2,\"error\":\"bad INIT arguments\"}");
                continue;
            }
            eng_init(e, nav, ml ? ml : "en", al ? al : "en", sl ? sl : "en", (int)region, 0, 0);
            initialised = 1;
            reply(e, 0);
            continue;
        }
        if (!initialised) { out("{\"r\":-2,\"error\":\"INIT first\"}"); continue; }
        if (!strcmp(c, "RUN")) r = eng_run(e);
        else if (!strcmp(c, "ADVANCE") && nt == 2 && !parse_i64(toks[1], &v) && v >= 0) r = eng_advance(e, v);
        else if (!strcmp(c, "SEEK") && nt == 2 && !parse_i64(toks[1], &v) && v >= 0) r = eng_seek(e, v);
        else if (!strcmp(c, "KEY") && nt == 2) r = eng_key(e, toks[1]);
        else if (!strcmp(c, "SELECT") && nt == 2 && !parse_i64(toks[1], &v) && v >= 0 && v <= 36) r = eng_button(e, (int)v, 0);
        else if (!strcmp(c, "ACTIVATE") && nt == 2 && !parse_i64(toks[1], &v) && v >= 0 && v <= 36) r = eng_button(e, (int)v, 1);
        else if (!strcmp(c, "MENU") && nt == 2) r = eng_menu(e, toks[1]);
        else if (!strcmp(c, "STILLDONE")) r = eng_still_done(e);
        else if (!strcmp(c, "STATE")) r = 0;
        else { out("{\"r\":-2,\"error\":\"bad command\"}"); continue; }
        reply(e, r);
        if (e->phase == PH_ERROR && strstr(e->error, "budget")) return 5; /* looping disc: end the session */
    }
}

int main(int argc, char **argv) {
    if (argc >= 2 && !strcmp(argv[1], "--version")) {
        out("{\"host\":\"%s\",\"libdvdnav\":\"%s\"}", HOST_VERSION, dvdnav_version());
        return 0;
    }
    if (argc >= 4 && !strcmp(argv[1], "selftest")) {
        dvdnav_t *nav = open_sidecar(argv[2], 1);
        out("{\"ev\":\"sandboxed\"}");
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
    if (argc >= 3 && !strcmp(argv[1], "serve")) {
        dvdnav_t *nav = NULL;
        if (!strcmp(argv[2], "--dir") && argc >= 4) {
            if (dvdnav_open2(&nav, NULL, &g_logcb, argv[3]) != DVDNAV_STATUS_OK) die("dvdnav_open", argv[3]);
        } else {
            nav = open_sidecar(argv[2], !(argc >= 4 && !strcmp(argv[3], "--no-sandbox")));
        }
        int rc = serve(nav);
        dvdnav_close(nav);
        return rc;
    }
    fprintf(stderr, "usage: dvdnav-host serve <file.dvdmenu> | serve --dir <dir> | selftest <file> socket|open|ok | --version\n");
    return 64;
}
