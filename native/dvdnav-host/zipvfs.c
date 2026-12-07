/* SPDX-License-Identifier: GPL-2.0-or-later
 * Minimal, defensive zip reader for .dvdmenu sidecars.
 * Only what the format allows: no zip64, no encryption, STORE only, flat ASCII names.
 * The file is treated as hostile: every offset and size is bounds-checked.
 */
#define _GNU_SOURCE
#include "zipvfs.h"

#include <errno.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/stat.h>
#include <unistd.h>

#include <dvdread/dvd_reader.h>
#include <dvdread/dvd_filesystem.h>

static uint16_t rd16(const unsigned char *p) { return (uint16_t)(p[0] | (p[1] << 8)); }
static uint32_t rd32(const unsigned char *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static int read_full(int fd, void *buf, size_t len, uint64_t off) {
    unsigned char *b = buf;
    while (len > 0) {
        ssize_t r = pread(fd, b, len, (off_t)off);
        if (r < 0 && errno == EINTR) continue;
        if (r <= 0) return -1;
        b += r; len -= (size_t)r; off += (uint64_t)r;
    }
    return 0;
}

int zv_name_ok(const char *name) {
    size_t n = strlen(name);
    if (n == 0 || n > ZV_MAX_NAME) return 0;
    if (name[0] == '/' || name[n - 1] == '/') return 0;
    for (size_t i = 0; i < n; i++) {
        char c = name[i];
        int ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                 c == '/' || c == '_' || c == '.' || c == '-';
        if (!ok) return 0;
        if (c == '/' && name[i + 1] == '/') return 0;
        if (c == '.' && (i == 0 || name[i - 1] == '/') && name[i + 1] == '.') return 0; /* ".." segment start */
    }
    if (strstr(name, "/../") || strncmp(name, "../", 3) == 0) return 0;
    if (n >= 3 && strcmp(name + n - 3, "/..") == 0) return 0;
    return 1;
}

/* "VIDEO_TS.IFO", "VTS_01_0.VOB", "VTS_01_1.VOB" ... strictly. */
static int dvd_file_name_ok(const char *v) {
    size_t n = strlen(v);
    if (n == 12 && strcmp(v, "VIDEO_TS.IFO") == 0) return 1;
    if (n == 12 && strcmp(v, "VIDEO_TS.BUP") == 0) return 1;
    if (n == 12 && strcmp(v, "VIDEO_TS.VOB") == 0) return 1;
    if (n != 12 || strncmp(v, "VTS_", 4) != 0) return 0;
    if (v[4] < '0' || v[4] > '9' || v[5] < '0' || v[5] > '9' || v[6] != '_') return 0;
    if (v[7] < '0' || v[7] > '9' || v[8] != '.') return 0;
    if (strcmp(v + 9, "IFO") && strcmp(v + 9, "BUP") && strcmp(v + 9, "VOB")) return 0;
    if (v[7] != '0' && strcmp(v + 9, "VOB")) return 0; /* only VOBs have parts 1..9 */
    return 1;
}

static void map_virtual(zv_entry *e) {
    const char *base = NULL;
    e->vname[0] = 0;
    if (strncmp(e->name, "ifo/", 4) == 0) base = e->name + 4;
    else if (strncmp(e->name, "vob/", 4) == 0) base = e->name + 4;
    if (!base || strchr(base, '/') || !dvd_file_name_ok(base)) return;
    if (strncmp(e->name, "ifo/", 4) == 0 && strcmp(base + 9, "VOB") == 0) return;
    if (strncmp(e->name, "vob/", 4) == 0 && strcmp(base + 9, "VOB") != 0) return;
    strcpy(e->vname, base);
}

static int cmp_name(const void *a, const void *b) {
    return strcmp(((const zv_entry *)a)->name, ((const zv_entry *)b)->name);
}

int zv_open_fd(zv_archive *z, int fd, const char **err) {
    struct stat st;
    memset(z, 0, sizeof(*z));
    z->fd = fd;
    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode)) { *err = "not a regular file"; return -1; }
    z->file_size = (uint64_t)st.st_size;
    if (z->file_size < 22) { *err = "too small"; return -1; }
    if (z->file_size > 0xFFFFFFFFull) { *err = "larger than 4 GiB (zip64 not allowed)"; return -1; }

    /* EOCD: no archive comment allowed, so it is exactly the last 22 bytes. */
    unsigned char eocd[22];
    if (read_full(fd, eocd, 22, z->file_size - 22)) { *err = "read EOCD"; return -1; }
    if (rd32(eocd) != 0x06054b50) { *err = "no end-of-central-directory (comments are not allowed)"; return -1; }
    if (rd16(eocd + 4) != 0 || rd16(eocd + 6) != 0) { *err = "multi-disk zip"; return -1; }
    uint16_t n_disk = rd16(eocd + 8), n_total = rd16(eocd + 10);
    uint32_t cd_size = rd32(eocd + 12), cd_off = rd32(eocd + 16);
    if (n_disk != n_total || n_total == 0 || n_total > ZV_MAX_ENTRIES) { *err = "bad entry count"; return -1; }
    if ((uint64_t)cd_off + cd_size != z->file_size - 22) { *err = "central directory not contiguous with EOCD"; return -1; }

    unsigned char *cd = malloc(cd_size ? cd_size : 1);
    if (!cd) { *err = "oom"; return -1; }
    if (read_full(fd, cd, cd_size, cd_off)) { free(cd); *err = "read central directory"; return -1; }

    z->entries = calloc(n_total, sizeof(zv_entry));
    if (!z->entries) { free(cd); *err = "oom"; return -1; }

    size_t p = 0;
    for (size_t i = 0; i < n_total; i++) {
        if (p + 46 > cd_size || rd32(cd + p) != 0x02014b50) { *err = "bad central header"; goto fail; }
        uint16_t flags = rd16(cd + p + 8), method = rd16(cd + p + 10);
        uint32_t csize = rd32(cd + p + 20), usize = rd32(cd + p + 24);
        uint16_t nlen = rd16(cd + p + 28), xlen = rd16(cd + p + 30), clen = rd16(cd + p + 32);
        uint32_t loff = rd32(cd + p + 42);
        if (flags & 0x0001) { *err = "encrypted entry"; goto fail; }
        if (method != 0 || csize != usize) { *err = "entry not STORE"; goto fail; }
        if (nlen == 0 || nlen > ZV_MAX_NAME) { *err = "bad name length"; goto fail; }
        if (p + 46 + (size_t)nlen + xlen + clen > cd_size) { *err = "central header overflow"; goto fail; }
        zv_entry *e = &z->entries[i];
        memcpy(e->name, cd + p + 46, nlen);
        e->name[nlen] = 0;
        if (memchr(e->name, 0, nlen) || !zv_name_ok(e->name)) { *err = "bad entry name"; goto fail; }

        unsigned char lh[30];
        if ((uint64_t)loff + 30 > cd_off || read_full(fd, lh, 30, loff) || rd32(lh) != 0x04034b50) {
            *err = "bad local header"; goto fail;
        }
        if (rd16(lh + 8) != 0) { *err = "local method mismatch"; goto fail; }
        uint16_t lnlen = rd16(lh + 26), lxlen = rd16(lh + 28);
        if (lnlen != nlen) { *err = "local name mismatch"; goto fail; }
        uint64_t data = (uint64_t)loff + 30 + lnlen + lxlen;
        if (data + usize > cd_off) { *err = "entry data out of bounds"; goto fail; }
        e->data_off = data;
        e->size = usize;
        map_virtual(e);
        p += 46 + (size_t)nlen + xlen + clen;
    }
    free(cd);
    z->count = n_total;
    qsort(z->entries, z->count, sizeof(zv_entry), cmp_name);
    for (size_t i = 1; i < z->count; i++)
        if (strcmp(z->entries[i - 1].name, z->entries[i].name) == 0) { *err = "duplicate entry"; goto fail2; }
    /* Overlapping data ranges would let one entry alias another. */
    {
        const zv_entry **byoff = malloc(z->count * sizeof *byoff);
        if (!byoff) { *err = "oom"; goto fail2; }
        for (size_t i = 0; i < z->count; i++) byoff[i] = &z->entries[i];
        for (size_t i = 1; i < z->count; i++) { /* insertion sort: entries are written in order */
            const zv_entry *k = byoff[i];
            size_t j = i;
            while (j > 0 && byoff[j - 1]->data_off > k->data_off) { byoff[j] = byoff[j - 1]; j--; }
            byoff[j] = k;
        }
        for (size_t i = 1; i < z->count; i++)
            if (byoff[i - 1]->data_off + byoff[i - 1]->size > byoff[i]->data_off) {
                free(byoff); *err = "overlapping entries"; goto fail2;
            }
        free(byoff);
    }
    return 0;
fail:
    free(cd);
fail2:
    free(z->entries);
    z->entries = NULL;
    z->count = 0;
    return -1;
}

void zv_close(zv_archive *z) {
    free(z->entries);
    z->entries = NULL;
    z->count = 0;
}

const zv_entry *zv_find(const zv_archive *z, const char *name) {
    zv_entry key;
    if (strlen(name) > ZV_MAX_NAME) return NULL;
    strcpy(key.name, name);
    return bsearch(&key, z->entries, z->count, sizeof(zv_entry), cmp_name);
}

const zv_entry *zv_find_virtual(const zv_archive *z, const char *vname) {
    for (size_t i = 0; i < z->count; i++)
        if (z->entries[i].vname[0] && strcasecmp(z->entries[i].vname, vname) == 0) return &z->entries[i];
    return NULL;
}

int zv_split_virtual(const char *path, char *vname_out, size_t cap) {
    char comp[3][64];
    int n = 0;
    const char *s = path;
    if (vname_out && cap) vname_out[0] = 0;
    while (*s) {
        while (*s == '/') s++;
        if (!*s) break;
        const char *e = s;
        while (*e && *e != '/') e++;
        size_t len = (size_t)(e - s);
        if (!(len == 1 && s[0] == '.')) {
            if (n >= 3 || len >= sizeof(comp[0])) return -1;
            memcpy(comp[n], s, len);
            comp[n][len] = 0;
            n++;
        }
        s = e;
    }
    if (n == 0 || strcmp(comp[0], ZV_ROOT) != 0) return -1;
    if (n == 1) return 0;
    if (strcasecmp(comp[1], "VIDEO_TS") != 0) return -1;
    if (n == 2) return 1;
    if (!vname_out || strlen(comp[2]) >= cap) return -1;
    strcpy(vname_out, comp[2]);
    return 2;
}

/* ---- libdvdread filesystem callbacks ---- */

typedef struct { zv_archive *z; int kind; size_t idx; } zv_dir;      /* kind 0 root, 1 VIDEO_TS */
typedef struct { zv_archive *z; const zv_entry *e; uint64_t pos; } zv_file;

static void fs_close(dvd_reader_filesystem_h *fs) { (void)fs; /* caller owns everything */ }

static int fs_stat(dvd_reader_filesystem_h *fs, const char *path, dvdstat_t *st) {
    zv_archive *z = fs->internal;
    char v[64];
    int k = zv_split_virtual(path, v, sizeof v);
    if (k == 0 || k == 1) { st->size = 0; st->st_mode = DVD_S_IFDIR; return 0; }
    if (k == 2) {
        const zv_entry *e = zv_find_virtual(z, v);
        if (!e) return -1;
        st->size = e->size;
        st->st_mode = DVD_S_IFREG;
        return 0;
    }
    return -1;
}

static void *fs_dir_open(dvd_reader_filesystem_h *fs, const char *dirname) {
    char v[64];
    int k = zv_split_virtual(dirname, v, sizeof v);
    if (k != 0 && k != 1) return NULL;
    zv_dir *d = calloc(1, sizeof *d);
    if (!d) return NULL;
    d->z = fs->internal;
    d->kind = k;
    return d;
}

static int fs_dir_read(void *dir, dvd_dirent_t *entry) {
    zv_dir *d = dir;
    if (d->kind == 0) {
        if (d->idx++ > 0) return 1;
        strcpy(entry->d_name, "VIDEO_TS");
        return 0;
    }
    while (d->idx < d->z->count) {
        const zv_entry *e = &d->z->entries[d->idx++];
        if (e->vname[0]) { strcpy(entry->d_name, e->vname); return 0; }
    }
    return 1;
}

static void fs_dir_close(void *dir) { free(dir); }

static void *fs_file_open(dvd_reader_filesystem_h *fs, const char *filename) {
    zv_archive *z = fs->internal;
    char v[64];
    if (zv_split_virtual(filename, v, sizeof v) != 2) return NULL;
    const zv_entry *e = zv_find_virtual(z, v);
    if (!e) return NULL;
    zv_file *f = calloc(1, sizeof *f);
    if (!f) return NULL;
    f->z = z;
    f->e = e;
    return f;
}

static ssize_t fs_file_read(void *file, char *buf, size_t size) {
    zv_file *f = file;
    if (f->pos >= f->e->size) return 0;
    uint64_t left = f->e->size - f->pos;
    if (size > left) size = (size_t)left;
    if (read_full(f->z->fd, buf, size, f->e->data_off + f->pos)) return -1;
    f->pos += size;
    return (ssize_t)size;
}

static off64_t fs_file_seek(void *file, off64_t offset, int whence) {
    zv_file *f = file;
    int64_t base = whence == SEEK_SET ? 0 : whence == SEEK_CUR ? (int64_t)f->pos : (int64_t)f->e->size;
    int64_t np = base + (int64_t)offset;
    if (np < 0 || (uint64_t)np > f->e->size) return -1;
    f->pos = (uint64_t)np;
    return (off64_t)np;
}

static int fs_file_close(void *file) { free(file); return 0; }

void *zv_make_filesystem(zv_archive *z) {
    dvd_reader_filesystem_h *fs = calloc(1, sizeof *fs);
    if (!fs) return NULL;
    fs->internal = z;
    fs->close = fs_close;
    fs->stat = fs_stat;
    fs->dir_open = fs_dir_open;
    fs->dir_read = fs_dir_read;
    fs->dir_close = fs_dir_close;
    fs->file_open = fs_file_open;
    fs->file_read = fs_file_read;
    fs->file_seek = fs_file_seek;
    fs->file_close = fs_file_close;
    return fs;
}
