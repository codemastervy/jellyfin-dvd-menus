/* SPDX-License-Identifier: GPL-2.0-or-later
 * Unit tests for the .dvdmenu zip VFS. Build: see native/build.sh (runs on every build). */
#define _GNU_SOURCE
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#include "../dvdnav-host/zipvfs.h"

static int failures, checks;
#define CHECK(c) do { checks++; if (!(c)) { failures++; fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); } } while (0)

/* ---- tiny zip writer (STORE) ---- */
typedef struct { const char *name; const unsigned char *data; uint32_t len; uint16_t method; } ent;

static void w16(FILE *f, uint16_t v) { fputc(v & 0xff, f); fputc(v >> 8, f); }
static void w32(FILE *f, uint32_t v) { w16(f, v & 0xffff); w16(f, v >> 16); }

static char *write_zip(const ent *e, int n, const char *trailer) {
    static char path[64];
    strcpy(path, "/tmp/zvtestXXXXXX");
    int fd = mkstemp(path);
    FILE *f = fdopen(fd, "wb");
    uint32_t offs[32];
    for (int i = 0; i < n; i++) {
        offs[i] = (uint32_t)ftell(f);
        w32(f, 0x04034b50); w16(f, 10); w16(f, 0); w16(f, e[i].method); w16(f, 0); w16(f, 0);
        w32(f, 0); w32(f, e[i].len); w32(f, e[i].len); w16(f, (uint16_t)strlen(e[i].name)); w16(f, 0);
        fwrite(e[i].name, 1, strlen(e[i].name), f);
        fwrite(e[i].data, 1, e[i].len, f);
    }
    uint32_t cd = (uint32_t)ftell(f);
    for (int i = 0; i < n; i++) {
        w32(f, 0x02014b50); w16(f, 20); w16(f, 10); w16(f, 0); w16(f, e[i].method); w16(f, 0); w16(f, 0);
        w32(f, 0); w32(f, e[i].len); w32(f, e[i].len); w16(f, (uint16_t)strlen(e[i].name)); w16(f, 0); w16(f, 0);
        w16(f, 0); w16(f, 0); w32(f, 0); w32(f, offs[i]);
        fwrite(e[i].name, 1, strlen(e[i].name), f);
    }
    uint32_t cdsize = (uint32_t)ftell(f) - cd;
    w32(f, 0x06054b50); w16(f, 0); w16(f, 0); w16(f, (uint16_t)n); w16(f, (uint16_t)n); w32(f, cdsize); w32(f, cd);
    w16(f, trailer ? (uint16_t)strlen(trailer) : 0);
    if (trailer) fwrite(trailer, 1, strlen(trailer), f);
    fclose(f);
    return path;
}

static int try_open(const char *path, const char **err, zv_archive *z) {
    int fd = open(path, O_RDONLY);
    int r = zv_open_fd(z, fd, err);
    return r;
}

static unsigned char *skeleton(uint32_t sectors, const uint32_t *lbas, uint32_t n, uint32_t *len) {
    *len = 32 + n * (4 + 2048);
    unsigned char *b = calloc(1, *len);
    memcpy(b, "DVDSKEL1", 8);
    b[8] = 1;
    memcpy(b + 12, &sectors, 4);
    memcpy(b + 16, &n, 4);
    for (uint32_t i = 0; i < n; i++) {
        unsigned char *r = b + 32 + i * (4 + 2048);
        memcpy(r, &lbas[i], 4);
        memset(r + 4, (int)(0x10 + i), 2048);
    }
    return b;
}

int main(void) {
    /* names */
    CHECK(zv_name_ok("ifo/VIDEO_TS.IFO"));
    CHECK(zv_name_ok("clips/h/vmgm-0-1-1.mp4"));
    CHECK(!zv_name_ok("../etc/passwd"));
    CHECK(!zv_name_ok("ifo/../../x"));
    CHECK(!zv_name_ok("/abs"));
    CHECK(!zv_name_ok("a//b"));
    CHECK(!zv_name_ok("a/.."));
    CHECK(!zv_name_ok("sp ace"));
    CHECK(!zv_name_ok("dir/"));
    CHECK(!zv_name_ok(""));

    /* virtual paths */
    char v[32];
    CHECK(zv_split_virtual("dvd", v, sizeof v) == 0);
    CHECK(zv_split_virtual("dvd/VIDEO_TS", v, sizeof v) == 1);
    CHECK(zv_split_virtual("dvd//video_ts/", v, sizeof v) == 1);
    CHECK(zv_split_virtual("dvd/VIDEO_TS/VTS_01_1.VOB", v, sizeof v) == 2 && !strcmp(v, "VTS_01_1.VOB"));
    CHECK(zv_split_virtual("dvd/./VIDEO_TS//X.IFO", v, sizeof v) == 2);
    CHECK(zv_split_virtual("other/VIDEO_TS", v, sizeof v) == -1);
    CHECK(zv_split_virtual("dvd/AUDIO_TS", v, sizeof v) == -1);
    CHECK(zv_split_virtual("dvd/VIDEO_TS/a/b", v, sizeof v) == -1);

    /* padding pack */
    const unsigned char *p = zv_padding_pack();
    CHECK(p[0] == 0 && p[1] == 0 && p[2] == 1 && p[3] == 0xBA);
    CHECK(p[17] == 0xBE && ((p[18] << 8) | p[19]) == 2028);

    unsigned char ifo[64] = "DVDVIDEO-VMG";
    const char *err = NULL;
    zv_archive z;

    /* good archive, virtual mapping */
    uint32_t lbas[3] = { 0, 5, 9 }, sk_len;
    unsigned char *sk = skeleton(12, lbas, 3, &sk_len);
    ent good[] = { { "ifo/VIDEO_TS.IFO", ifo, 64, 0 }, { "skel/VTS_01_1.SKL", sk, sk_len, 0 },
                   { "manifest.json", (const unsigned char *)"{}", 2, 0 } };
    CHECK(try_open(write_zip(good, 3, NULL), &err, &z) == 0);
    const zv_entry *e = zv_find_virtual(&z, "video_ts.ifo");
    CHECK(e && e->size == 64);
    e = zv_find_virtual(&z, "VTS_01_1.VOB");
    CHECK(e && e->skel && zv_virtual_size(e) == 12 * 2048);
    CHECK(zv_find_virtual(&z, "manifest.json") == NULL);
    unsigned char buf[4096];
    CHECK(zv_read(&z, e, 5 * 2048, buf, 2048) == 0 && buf[0] == 0x11 && buf[2047] == 0x11);
    CHECK(zv_read(&z, e, 6 * 2048, buf, 2048) == 0 && !memcmp(buf, p, 2048));
    CHECK(zv_read(&z, e, 5 * 2048 + 2000, buf, 100) == 0 && buf[0] == 0x11 && !memcmp(buf + 48, p, 52));
    CHECK(zv_read(&z, e, 12 * 2048 - 10, buf, 20) != 0);
    zv_close(&z);

    /* rejections */
    ent deflated[] = { { "ifo/VIDEO_TS.IFO", ifo, 64, 8 } };
    CHECK(try_open(write_zip(deflated, 1, NULL), &err, &z) != 0);
    ent slip[] = { { "../evil", ifo, 64, 0 } };
    CHECK(try_open(write_zip(slip, 1, NULL), &err, &z) != 0);
    ent dup[] = { { "a", ifo, 4, 0 }, { "a", ifo, 4, 0 } };
    CHECK(try_open(write_zip(dup, 2, NULL), &err, &z) != 0);
    ent twice[] = { { "vob/VTS_01_1.VOB", ifo, 64, 0 }, { "skel/VTS_01_1.SKL", sk, sk_len, 0 } };
    CHECK(try_open(write_zip(twice, 2, NULL), &err, &z) != 0);
    CHECK(try_open(write_zip(good, 3, "comment"), &err, &z) != 0);
    uint32_t bad_order[2] = { 5, 5 }, bl;
    unsigned char *sk2 = skeleton(12, bad_order, 2, &bl);
    ent badsk[] = { { "skel/VTS_01_1.SKL", sk2, bl, 0 } };
    CHECK(try_open(write_zip(badsk, 1, NULL), &err, &z) != 0);
    uint32_t oob[1] = { 12 };
    unsigned char *sk3 = skeleton(12, oob, 1, &bl);
    ent badsk3[] = { { "skel/VTS_01_1.SKL", sk3, bl, 0 } };
    CHECK(try_open(write_zip(badsk3, 1, NULL), &err, &z) != 0);
    ent menuskel[] = { { "skel/VTS_01_0.SKL", sk, sk_len, 0 } };
    CHECK(try_open(write_zip(menuskel, 1, NULL), &err, &z) == 0 && zv_find_virtual(&z, "VTS_01_0.VOB") == NULL);

    /* entries stored in another order than listed are fine */
    {
        char *path = write_zip(good, 3, NULL);
        int fd = open(path, O_RDWR);
        off_t size = lseek(fd, 0, SEEK_END);
        unsigned char eo[22];
        CHECK(pread(fd, eo, 22, size - 22) == 22);
        uint32_t cdsize, cdoff;
        memcpy(&cdsize, eo + 12, 4);
        memcpy(&cdoff, eo + 16, 4);
        unsigned char *cd = malloc(cdsize), *sw = malloc(cdsize);
        CHECK(pread(fd, cd, cdsize, cdoff) == (ssize_t)cdsize);
        size_t first = 46 + strlen(good[0].name);
        memcpy(sw, cd + first, cdsize - first);
        memcpy(sw + cdsize - first, cd, first);
        CHECK(pwrite(fd, sw, cdsize, cdoff) == (ssize_t)cdsize);
        CHECK(zv_open_fd(&z, fd, &err) == 0 && z.count == 3);
        zv_close(&z);
        /* a directory larger than any real one is refused before it is read */
        uint32_t huge = ZV_MAX_CD + 1, off = 0;
        CHECK(ftruncate(fd, (off_t)huge + 22) == 0);
        memcpy(eo + 12, &huge, 4);
        memcpy(eo + 16, &off, 4);
        CHECK(pwrite(fd, eo, 22, (off_t)huge) == 22);
        CHECK(zv_open_fd(&z, fd, &err) != 0 && strstr(err, "too large"));
        free(cd);
        free(sw);
        close(fd);
        unlink(path);
    }

    printf("%d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
