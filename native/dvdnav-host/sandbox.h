/* SPDX-License-Identifier: GPL-2.0-or-later */
#ifndef DVDMENU_SANDBOX_H
#define DVDMENU_SANDBOX_H

typedef struct {
    unsigned long long mem_bytes;   /* RLIMIT_AS */
    unsigned long cpu_seconds;      /* RLIMIT_CPU (cumulative) */
    int debug_trap;                 /* report the blocked syscall number instead of a silent kill */
    int require_seccomp;            /* fail if seccomp is unavailable (always on Linux release builds) */
} sandbox_opts;

int sandbox_enter(const sandbox_opts *o, const char **err);

#endif
