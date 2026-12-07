/* SPDX-License-Identifier: GPL-2.0-or-later
 * Process sandbox for dvdnav-host: rlimits + no_new_privs + seccomp allowlist.
 * After sandbox_enter() the process can only read from fds it already holds,
 * write to stdout/stderr, manage memory and exit. Anything else kills it.
 */
#define _GNU_SOURCE
#include "sandbox.h"

#include <errno.h>
#include <signal.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <unistd.h>

#if defined(__linux__)
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <sys/prctl.h>
#include <sys/syscall.h>

#if defined(__x86_64__)
#define SB_ARCH AUDIT_ARCH_X86_64
#elif defined(__aarch64__)
#define SB_ARCH AUDIT_ARCH_AARCH64
#else
#error "unsupported architecture for the seccomp filter"
#endif

static const int allowed[] = {
    SYS_read, SYS_readv, SYS_pread64, SYS_lseek,
    SYS_write, SYS_writev,
    SYS_brk, SYS_mmap, SYS_munmap, SYS_mremap, SYS_madvise, SYS_mprotect,
    SYS_futex, SYS_clock_gettime, SYS_gettimeofday, SYS_clock_nanosleep,
    SYS_rt_sigreturn, SYS_rt_sigprocmask, SYS_exit, SYS_exit_group,
    SYS_close, SYS_fstat, SYS_getpid, SYS_gettid, SYS_tkill,
#ifdef SYS_newfstatat
    SYS_newfstatat,
#endif
#ifdef SYS_nanosleep
    SYS_nanosleep,
#endif
};

static void sigsys_report(int sig, siginfo_t *si, void *ctx) {
    (void)sig; (void)ctx;
    char msg[64] = "dvdnav-host: blocked syscall ";
    char num[16];
    int n = si->si_syscall, i = 0;
    if (n == 0) num[i++] = '0';
    while (n > 0 && i < 15) { num[i++] = (char)('0' + n % 10); n /= 10; }
    size_t l = strlen(msg);
    while (i > 0 && l < sizeof(msg) - 2) msg[l++] = num[--i];
    msg[l++] = '\n';
    (void)!write(2, msg, l);
    _exit(97);
}

static int install_filter(int debug) {
    enum { N = sizeof(allowed) / sizeof(allowed[0]) };
    struct sock_filter f[4 + 2 * N + 1];
    size_t k = 0;
    f[k++] = (struct sock_filter)BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch));
    f[k++] = (struct sock_filter)BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SB_ARCH, 1, 0);
    f[k++] = (struct sock_filter)BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS);
    f[k++] = (struct sock_filter)BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr));
    for (size_t i = 0; i < N; i++) {
        f[k++] = (struct sock_filter)BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)allowed[i], 0, 1);
        f[k++] = (struct sock_filter)BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW);
    }
    f[k++] = (struct sock_filter)BPF_STMT(BPF_RET | BPF_K, debug ? SECCOMP_RET_TRAP : SECCOMP_RET_KILL_PROCESS);
    struct sock_fprog prog = { .len = (unsigned short)k, .filter = f };
    if (debug) {
        struct sigaction sa;
        memset(&sa, 0, sizeof sa);
        sa.sa_sigaction = sigsys_report;
        sa.sa_flags = SA_SIGINFO;
        sigaction(SIGSYS, &sa, NULL);
    }
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0) return -1;
    if (syscall(SYS_seccomp, SECCOMP_SET_MODE_FILTER, 0, &prog) != 0) return -1;
    return 0;
}
#endif

static int set_limit(int res, rlim_t v) {
    struct rlimit r = { v, v };
    return setrlimit(res, &r);
}

int sandbox_enter(const sandbox_opts *o, const char **err) {
    if (set_limit(RLIMIT_AS, (rlim_t)o->mem_bytes)) { *err = "RLIMIT_AS"; return -1; }
    if (set_limit(RLIMIT_CPU, (rlim_t)o->cpu_seconds)) { *err = "RLIMIT_CPU"; return -1; }
    /* No RLIMIT_FSIZE: stdout may be a file in tests; seccomp already forbids opening anything. */
    if (set_limit(RLIMIT_CORE, 0)) { *err = "RLIMIT_CORE"; return -1; }
    if (set_limit(RLIMIT_NOFILE, 8)) { *err = "RLIMIT_NOFILE"; return -1; }
#ifdef RLIMIT_NPROC
    /* NPROC counts the whole uid; 0 cannot fail open but blocks fork if seccomp were bypassed. */
    set_limit(RLIMIT_NPROC, 0);
#endif
#if defined(__linux__)
    if (install_filter(o->debug_trap)) { *err = "seccomp"; return -1; }
    return 0;
#else
    if (o->require_seccomp) { *err = "seccomp is Linux-only"; return -1; }
    return 0;
#endif
}
