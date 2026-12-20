/*
 * aarch64 Linux syscall inline assembly and syscall numbers for xenoatom_linux.
 */

#ifndef XENOATOM_LINUX_ARCH_AARCH64_H
#define XENOATOM_LINUX_ARCH_AARCH64_H

#include <stdint.h>

#define XL_SYS_dup3                   24
#define XL_SYS_fcntl                  25
#define XL_SYS_umount2                39
#define XL_SYS_mount                  40
#define XL_SYS_pivot_root             41
#define XL_SYS_chdir                  49
#define XL_SYS_fchdir                 50
#define XL_SYS_openat                 56
#define XL_SYS_close                  57
#define XL_SYS_pipe2                  59
#define XL_SYS_read                   63
#define XL_SYS_write                  64
#define XL_SYS_capget                 90
#define XL_SYS_capset                 91
#define XL_SYS_exit_group             94
#define XL_SYS_waitid                 95
#define XL_SYS_rt_sigaction           134
#define XL_SYS_rt_sigprocmask         135
#define XL_SYS_setresuid              147
#define XL_SYS_setresgid              149
#define XL_SYS_setsid                 157
#define XL_SYS_getgroups              158
#define XL_SYS_setgroups              159
#define XL_SYS_prctl                  167
#define XL_SYS_getpid                 172
#define XL_SYS_getppid                173
#define XL_SYS_socketpair             199
#define XL_SYS_sendto                 206
#define XL_SYS_prlimit64              261
#define XL_SYS_seccomp                277
#define XL_SYS_execveat               281
#define XL_SYS_pidfd_send_signal      424
#define XL_SYS_clone3                 435
#define XL_SYS_close_range            436
#define XL_SYS_landlock_restrict_self 446

struct xl_kernel_sigaction {
    uint64_t sa_handler;
    uint64_t sa_flags;
    uint64_t sa_restorer;
    uint64_t sa_mask;
};

static inline intptr_t xl_raw_syscall0(intptr_t nr) {
    register intptr_t x8 __asm__("x8") = nr;
    register intptr_t x0 __asm__("x0");
    __asm__ volatile (
        "svc #0"
        : "=r"(x0)
        : "r"(x8)
        : "memory"
    );
    return x0;
}

static inline intptr_t xl_raw_syscall1(intptr_t nr, intptr_t a1) {
    register intptr_t x8 __asm__("x8") = nr;
    register intptr_t x0 __asm__("x0") = a1;
    __asm__ volatile (
        "svc #0"
        : "+r"(x0)
        : "r"(x8)
        : "memory"
    );
    return x0;
}

static inline intptr_t xl_raw_syscall2(intptr_t nr, intptr_t a1, intptr_t a2) {
    register intptr_t x8 __asm__("x8") = nr;
    register intptr_t x0 __asm__("x0") = a1;
    register intptr_t x1 __asm__("x1") = a2;
    __asm__ volatile (
        "svc #0"
        : "+r"(x0)
        : "r"(x8), "r"(x1)
        : "memory"
    );
    return x0;
}

static inline intptr_t xl_raw_syscall3(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3) {
    register intptr_t x8 __asm__("x8") = nr;
    register intptr_t x0 __asm__("x0") = a1;
    register intptr_t x1 __asm__("x1") = a2;
    register intptr_t x2 __asm__("x2") = a3;
    __asm__ volatile (
        "svc #0"
        : "+r"(x0)
        : "r"(x8), "r"(x1), "r"(x2)
        : "memory"
    );
    return x0;
}

static inline intptr_t xl_raw_syscall4(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4) {
    register intptr_t x8 __asm__("x8") = nr;
    register intptr_t x0 __asm__("x0") = a1;
    register intptr_t x1 __asm__("x1") = a2;
    register intptr_t x2 __asm__("x2") = a3;
    register intptr_t x3 __asm__("x3") = a4;
    __asm__ volatile (
        "svc #0"
        : "+r"(x0)
        : "r"(x8), "r"(x1), "r"(x2), "r"(x3)
        : "memory"
    );
    return x0;
}

static inline intptr_t xl_raw_syscall5(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5) {
    register intptr_t x8 __asm__("x8") = nr;
    register intptr_t x0 __asm__("x0") = a1;
    register intptr_t x1 __asm__("x1") = a2;
    register intptr_t x2 __asm__("x2") = a3;
    register intptr_t x3 __asm__("x3") = a4;
    register intptr_t x4 __asm__("x4") = a5;
    __asm__ volatile (
        "svc #0"
        : "+r"(x0)
        : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4)
        : "memory"
    );
    return x0;
}

static inline intptr_t xl_raw_syscall6(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5, intptr_t a6) {
    register intptr_t x8 __asm__("x8") = nr;
    register intptr_t x0 __asm__("x0") = a1;
    register intptr_t x1 __asm__("x1") = a2;
    register intptr_t x2 __asm__("x2") = a3;
    register intptr_t x3 __asm__("x3") = a4;
    register intptr_t x4 __asm__("x4") = a5;
    register intptr_t x5 __asm__("x5") = a6;
    __asm__ volatile (
        "svc #0"
        : "+r"(x0)
        : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5)
        : "memory"
    );
    return x0;
}

#endif /* XENOATOM_LINUX_ARCH_AARCH64_H */
