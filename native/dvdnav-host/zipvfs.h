/* SPDX-License-Identifier: GPL-2.0-or-later
 * Read-only view of a .dvdmenu zip (STORE entries only) as a libdvdread filesystem.
 */
#ifndef DVDMENU_ZIPVFS_H
#define DVDMENU_ZIPVFS_H

#include <stdint.h>
#include <stddef.h>

#define ZV_MAX_ENTRIES   20000
#define ZV_MAX_NAME      128
#define ZV_ROOT          "dvd"

typedef struct {
    char     name[ZV_MAX_NAME + 1];   /* name inside the zip, e.g. "ifo/VIDEO_TS.IFO" */
    char     vname[16];               /* virtual name under VIDEO_TS/ or "" if not exposed */
    uint64_t data_off;                /* absolute offset of the stored bytes */
    uint64_t size;                    /* stored size (for a skeleton: the .SKL entry size) */
    /* skeleton title VOB (skel/VTS_nn_k.SKL): virtual size = sectors * 2048 */
    int       skel;
    uint32_t  sectors;
    uint32_t  nav_count;
    uint32_t *nav_lba;                /* sorted, strictly increasing, < sectors */
} zv_entry;

#define ZV_SKEL_MAGIC     "DVDSKEL1"
#define ZV_SKEL_HEADER    32
#define ZV_SKEL_RECORD    (4 + 2048)
#define ZV_SKEL_MAX_NAVS  2000000u
#define ZV_SKEL_MAX_TOTAL 4000000u              /* NAV packs in all skeletons of one archive (16 MB of tables) */
#define ZV_MAX_CD         (64u * 1024 * 1024)   /* central directory size (as in SidecarArchive.cs) */

typedef struct {
    int       fd;
    uint64_t  file_size;
    zv_entry *entries;
    size_t    count;
} zv_archive;

/* Returns 0 on success, otherwise a negative code and fills err (static string). */
int  zv_open_fd(zv_archive *z, int fd, const char **err);
void zv_close(zv_archive *z);
const zv_entry *zv_find(const zv_archive *z, const char *name);

/* Virtual VIDEO_TS lookup (case-insensitive), NULL if absent. */
const zv_entry *zv_find_virtual(const zv_archive *z, const char *vname);

/* Builds a dvd_reader_filesystem_h (opaque here to keep the header free of libdvdread). */
void *zv_make_filesystem(zv_archive *z);

/* Virtual size of an exposed entry (skeleton: sectors * 2048). */
uint64_t zv_virtual_size(const zv_entry *e);
/* Reads len bytes at virtual offset off of an entry (skeletons synthesize padding packs). */
int zv_read(const zv_archive *z, const zv_entry *e, uint64_t off, void *buf, size_t len);
/* The padding pack served for non-NAV sectors of a skeleton (exposed for tests). */
const unsigned char *zv_padding_pack(void);

/* Exposed for unit tests. */
int zv_name_ok(const char *name);
int zv_split_virtual(const char *path, char *vname_out, size_t cap); /* 0 root,1 VIDEO_TS dir,2 file,-1 bad */

#endif
