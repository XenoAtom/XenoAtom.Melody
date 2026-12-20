/*
 * x86_64 Linux syscall inline assembly and syscall numbers for xenoatom_linux.
 */

#ifndef XENOATOM_LINUX_ARCH_X86_64_H
#define XENOATOM_LINUX_ARCH_X86_64_H

#include <stdint.h>

#define XL_SYS_read                   0
#define XL_SYS_write                  1
#define XL_SYS_close                  3
#define XL_SYS_rt_sigaction           13
#define XL_SYS_rt_sigprocmask         14
#define XL_SYS_getpid                 39
#define XL_SYS_sendto                 44
#define XL_SYS_socketpair             53
#define XL_SYS_fcntl                  72
#define XL_SYS_chdir                  80
#define XL_SYS_fchdir                 81
#define XL_SYS_getppid                110
#define XL_SYS_setsid                 112
#define XL_SYS_getgroups              115
#define XL_SYS_setgroups              116
#define XL_SYS_setresuid              117
#define XL_SYS_setresgid              119
#define XL_SYS_capget                 125
#define XL_SYS_capset                 126
#define XL_SYS_pivot_root             155
#define XL_SYS_prctl                  157
#define XL_SYS_mount                  165
#define XL_SYS_umount2                166
#define XL_SYS_exit_group             231
#define XL_SYS_waitid                 247
#define XL_SYS_openat                 257
#define XL_SYS_dup3                   292
#define XL_SYS_pipe2                  293
#define XL_SYS_prlimit64              302
#define XL_SYS_seccomp                317
#define XL_SYS_execveat               322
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
    intptr_t ret;
    __asm__ volatile (
        "syscall"
        : "=a"(ret)
        : "a"(nr)
        : "rcx", "r11", "memory"
    );
    return ret;
}

static inline intptr_t xl_raw_syscall1(intptr_t nr, intptr_t a1) {
    intptr_t ret;
    __asm__ volatile (
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a1)
        : "rcx", "r11", "memory"
    );
    return ret;
}

static inline intptr_t xl_raw_syscall2(intptr_t nr, intptr_t a1, intptr_t a2) {
    intptr_t ret;
    __asm__ volatile (
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a1), "S"(a2)
        : "rcx", "r11", "memory"
    );
    return ret;
}

static inline intptr_t xl_raw_syscall3(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3) {
    intptr_t ret;
    __asm__ volatile (
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a1), "S"(a2), "d"(a3)
        : "rcx", "r11", "memory"
    );
    return ret;
}

static inline intptr_t xl_raw_syscall4(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4) {
    intptr_t ret;
    register intptr_t r10 __asm__("r10") = a4;
    __asm__ volatile (
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a1), "S"(a2), "d"(a3), "r"(r10)
        : "rcx", "r11", "memory"
    );
    return ret;
}

static inline intptr_t xl_raw_syscall5(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5) {
    intptr_t ret;
    register intptr_t r10 __asm__("r10") = a4;
    register intptr_t r8 __asm__("r8") = a5;
    __asm__ volatile (
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a1), "S"(a2), "d"(a3), "r"(r10), "r"(r8)
        : "rcx", "r11", "memory"
    );
    return ret;
}

static inline intptr_t xl_raw_syscall6(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5, intptr_t a6) {
    intptr_t ret;
    register intptr_t r10 __asm__("r10") = a4;
    register intptr_t r8 __asm__("r8") = a5;
    register intptr_t r9 __asm__("r9") = a6;
    __asm__ volatile (
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a1), "S"(a2), "d"(a3), "r"(r10), "r"(r8), "r"(r9)
        : "rcx", "r11", "memory"
    );
    return ret;
}

#endif /* XENOATOM_LINUX_ARCH_X86_64_H */
