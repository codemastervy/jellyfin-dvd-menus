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
    uint64_t size;
} zv_entry;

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

/* Exposed for unit tests. */
int zv_name_ok(const char *name);
int zv_split_virtual(const char *path, char *vname_out, size_t cap); /* 0 root,1 VIDEO_TS dir,2 file,-1 bad */

#endif
