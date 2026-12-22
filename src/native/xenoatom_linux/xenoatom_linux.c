/*
 * XenoAtom.Linux freestanding native shim implementation.
 *
 * Built with: -nostdlib -ffreestanding -fPIC -shared -fno-stack-protector
 *             -Wl,-z,noexecstack -Wl,-z,relro -Wl,-z,now
 *             -Wl,--version-script=xenoatom_linux.map
 *
 * Zero libc imports; zero heap allocations; child path is 100% raw syscalls.
 */

#include "xenoatom_linux.h"

#if __BYTE_ORDER__ != __ORDER_LITTLE_ENDIAN__
#error "Only little-endian Linux targets are supported."
#endif

#if defined(__x86_64__)
#include "arch_x86_64.g.h"
#elif defined(__aarch64__)
#include "arch_aarch64.g.h"
#else
#error "Unsupported architecture: XenoAtom.Linux requires x86_64 or aarch64."
#endif

/* Static ABI layout assertions (identical across x86_64 and aarch64 LP64 LE) */
_Static_assert(sizeof(void*) == 8, "64-bit pointers required");
_Static_assert(sizeof(struct xl_kernel_sigaction) == 32, "kernel sigaction must be 32 bytes");
_Static_assert(offsetof(struct xl_kernel_sigaction, sa_mask) == 24, "kernel signal mask offset mismatch");
_Static_assert(sizeof(xenolinux_fd_map) == 16, "xenolinux_fd_map must be 16 bytes");
_Static_assert(sizeof(xenolinux_rlimit_entry) == 24, "xenolinux_rlimit_entry must be 24 bytes");
_Static_assert(sizeof(xenolinux_spawn_spec) == 176, "xenolinux_spawn_spec must be 176 bytes");
_Static_assert(sizeof(xenolinux_spawn_result) == 16, "xenolinux_spawn_result must be 16 bytes");
_Static_assert(offsetof(xenolinux_spawn_spec, flags) == 8, "flags offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, clone_flags) == 16, "clone_flags offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, exec_path) == 40, "exec_path offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, workdir_fd) == 64, "workdir_fd offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, fd_maps) == 88, "fd_maps offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, rlimits) == 104, "rlimits offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, uid) == 112, "uid offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, uid_map) == 120, "uid_map offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, keep_caps_mask) == 152, "keep_caps_mask offset mismatch");
_Static_assert(offsetof(xenolinux_spawn_spec, seccomp_insns) == 160, "seccomp_insns offset mismatch");

/* Linux kernel constants (architecture-identical across x86_64 and aarch64) */
#define XL_EPERM   1
#define XL_EINTR   4
#define XL_ESRCH   3
#define XL_ECHILD  10
#define XL_EIO     5
#define XL_EBADF   9
#define XL_EINVAL  22
#define XL_ENOSYS  38

#define XL_O_WRONLY   1
#define XL_O_CLOEXEC  02000000
#define XL_O_PATH     010000000

#define XL_AT_FDCWD      (-100)
#define XL_AT_EMPTY_PATH 0x1000

#define XL_F_DUPFD_CLOEXEC 1030
#define XL_F_GETFD 1

#define XL_CLOSE_RANGE_CLOEXEC 4u

#define XL_CLONE_PIDFD          0x00001000ULL
#define XL_CLONE_NEWUSER        0x10000000ULL
#define XL_CLONE_CLEAR_SIGHAND  0x100000000ULL
#define XL_CLONE_INTO_CGROUP    0x200000000ULL
#define XL_CLONE_AUTOREAP       0x400000000ULL
#define XL_CLONE_NNP            0x800000000ULL
#define XL_CLONE_PIDFD_AUTOKILL 0x1000000000ULL

/* Only independent processes in tested namespaces. In particular no CLONE_FILES,
 * CLONE_FS, CLONE_PARENT, or CLONE_NEWPID (no namespace-init/reaper contract). */
#define XL_CLONE_NEWNS 0x00020000ULL
#define XL_CLONE_ALLOWED_MASK (XL_CLONE_PIDFD | XL_CLONE_CLEAR_SIGHAND | \
    XL_CLONE_INTO_CGROUP | XL_CLONE_AUTOREAP | XL_CLONE_NNP | XL_CLONE_PIDFD_AUTOKILL | \
    XL_CLONE_NEWNS | XL_CLONE_NEWUSER | \
    0x02000000ULL | 0x04000000ULL | 0x08000000ULL | 0x40000000ULL)

#define XL_SIGKILL 9
#define XL_SIGCHLD 17
#define XL_SIGSTOP 19
#define XL_SIG_SETMASK 2

#define XL_P_PIDFD 3
#define XL_WEXITED 4

#define XL_MS_REC     0x4000UL
#define XL_MS_PRIVATE (1UL << 18)
#define XL_MNT_DETACH 2

#define XL_PR_SET_PDEATHSIG       1
#define XL_PR_CAPBSET_READ        23
#define XL_PR_CAPBSET_DROP        24
#define XL_PR_SET_NO_NEW_PRIVS    38
#define XL_PR_CAP_AMBIENT         47
#define XL_PR_CAP_AMBIENT_CLEAR_ALL 4

#define XL_CAP_VERSION_3 0x20080522u

#define XL_SECCOMP_SET_MODE_FILTER 1u
#define XL_BPF_MAXINSNS            4096u

struct xl_clone_args {
    uint64_t flags;
    uint64_t pidfd;
    uint64_t child_tid;
    uint64_t parent_tid;
    uint64_t exit_signal;
    uint64_t stack;
    uint64_t stack_size;
    uint64_t tls;
    uint64_t set_tid;
    uint64_t set_tid_size;
    uint64_t cgroup;
};

_Static_assert(sizeof(struct xl_clone_args) == 88, "clone_args must be 88 bytes");

struct xl_rlimit64 {
    uint64_t rlim_cur;
    uint64_t rlim_max;
};

struct xl_cap_header {
    uint32_t version;
    int32_t pid;
};

struct xl_cap_data {
    uint32_t effective;
    uint32_t permitted;
    uint32_t inheritable;
};

struct xl_sock_fprog {
    uint16_t len;
    uint16_t pad0;
    uint32_t pad1;
    const void* filter;
};

struct xl_pollfd {
    int32_t fd;
    int16_t events;
    int16_t revents;
};

_Static_assert(sizeof(struct xl_pollfd) == 8, "pollfd must be 8 bytes");

struct xl_err_packet {
    uint32_t stage;
    int32_t error_number;
};

/* Freestanding memory helper; volatile prevents compiler from lowering into libc memset. */
static void xl_memzero(void* dst, size_t n) {
    volatile uint8_t* p = (volatile uint8_t*)dst;
    for (size_t i = 0; i < n; i++) {
        p[i] = 0;
    }
}

static inline int xl_is_err(intptr_t r) {
    return (uintptr_t)r >= (uintptr_t)(-4095);
}

static inline int32_t xl_to_errno(intptr_t r) {
    return (int32_t)(-r);
}

static void xl_close_quiet(int32_t fd) {
    if (fd >= 0) {
        (void)xl_raw_syscall1(XL_SYS_close, (intptr_t)fd);
    }
}

static int32_t xl_write_all(int32_t fd, const void* buf, size_t len) {
    const uint8_t* p = (const uint8_t*)buf;
    size_t remaining = len;
    while (remaining > 0) {
        intptr_t r = xl_raw_syscall3(XL_SYS_write, (intptr_t)fd, (intptr_t)p, (intptr_t)remaining);
        if (xl_is_err(r)) {
            int32_t e = xl_to_errno(r);
            if (e == XL_EINTR) {
                continue;
            }
            return e;
        }
        if (r == 0) {
            return XL_EIO;
        }
        p += (size_t)r;
        remaining -= (size_t)r;
    }
    return 0;
}

static int32_t xl_read_exact_or_eof(int32_t fd, void* buf, size_t len, size_t* out_read) {
    uint8_t* p = (uint8_t*)buf;
    size_t total = 0;
    while (total < len) {
        intptr_t r = xl_raw_syscall3(XL_SYS_read, (intptr_t)fd, (intptr_t)(p + total), (intptr_t)(len - total));
        if (xl_is_err(r)) {
            int32_t e = xl_to_errno(r);
            if (e == XL_EINTR) {
                continue;
            }
            *out_read = total;
            return e;
        }
        if (r == 0) {
            break;
        }
        total += (size_t)r;
    }
    *out_read = total;
    return 0;
}

static void xl_format_proc_path(char* dst, size_t dst_cap, int32_t pid, const char* leaf) {
    /* Formats "/proc/<pid>/<leaf>" without libc. */
    size_t pos = 0;
    const char* prefix = "/proc/";
    while (*prefix && pos + 1 < dst_cap) {
        dst[pos++] = *prefix++;
    }

    char digits[16];
    size_t dcount = 0;
    uint32_t u = (uint32_t)pid;
    if (u == 0) {
        digits[dcount++] = '0';
    } else {
        while (u > 0 && dcount < sizeof(digits)) {
            digits[dcount++] = (char)('0' + (u % 10u));
            u /= 10u;
        }
    }
    while (dcount > 0 && pos + 1 < dst_cap) {
        dst[pos++] = digits[--dcount];
    }

    if (pos + 1 < dst_cap) {
        dst[pos++] = '/';
    }
    while (*leaf && pos + 1 < dst_cap) {
        dst[pos++] = *leaf++;
    }
    dst[pos] = '\0';
}

static int32_t xl_write_proc_file(int32_t proc_fd, const char* leaf, const char* data, size_t len) {
    intptr_t fd_ret = xl_raw_syscall4(
        XL_SYS_openat,
        (intptr_t)proc_fd,
        (intptr_t)leaf,
        (intptr_t)(XL_O_WRONLY | XL_O_CLOEXEC),
        0);
    if (xl_is_err(fd_ret)) {
        return xl_to_errno(fd_ret);
    }

    int32_t fd = (int32_t)fd_ret;
    int32_t err = xl_write_all(fd, data, len);
    xl_close_quiet(fd);
    return err;
}

/* Returns once the killed child is gone, so the caller can remove its cgroup. */
static void xl_reap_pidfd(int32_t pidfd) {
    uint8_t siginfo[128];
    xl_memzero(siginfo, sizeof(siginfo));
    for (;;) {
        intptr_t r = xl_raw_syscall5(
            XL_SYS_waitid,
            (intptr_t)XL_P_PIDFD,
            (intptr_t)pidfd,
            (intptr_t)siginfo,
            (intptr_t)XL_WEXITED,
            0);
        if (xl_is_err(r) && xl_to_errno(r) == XL_EINTR) {
            continue;
        }
        if (!xl_is_err(r) || xl_to_errno(r) != XL_ECHILD) {
            return;
        }
        break;
    }

    /* waitid never returns a CLONE_AUTOREAP child. POLLHUP, reported without being
     * requested, tells that the kernel released it. */
    struct xl_pollfd pfd = { pidfd, 0, 0 };
    while (xl_to_errno(xl_raw_syscall5(XL_SYS_ppoll, (intptr_t)&pfd, 1, 0, 0, 0)) == XL_EINTR) {
    }
}

__attribute__((noreturn))
static void xl_child_fail(int32_t err_fd, uint32_t stage, int32_t err_num) {
    struct xl_err_packet pkt;
    pkt.stage = stage;
    pkt.error_number = err_num > 0 ? err_num : XL_EINVAL;
    if (err_fd >= 0) {
        (void)xl_write_all(err_fd, &pkt, sizeof(pkt));
        xl_close_quiet(err_fd);
    }
    /* A caller-supplied filter may deny exit_group. Never return into the CLR;
     * the parent kills the pidfd after receiving our setup-error packet. */
    for (;;) (void)xl_raw_syscall1(XL_SYS_exit_group, 127);
}

static int32_t xl_validate_spec(const xenolinux_spawn_spec* spec) {
    if (!spec) {
        return XL_EINVAL;
    }
    if (spec->struct_size != sizeof(xenolinux_spawn_spec)) {
        return XL_EINVAL;
    }
    if (spec->abi_version != XENOLINUX_ABI_VERSION) {
        return XL_EINVAL;
    }
    if ((spec->clone_flags & ~XL_CLONE_ALLOWED_MASK) != 0 ||
        (spec->flags & ~0xFFFULL) != 0) {
        return XL_EINVAL;
    }
    /* An auto-reaped child reports to nobody; any other child must be waitable. */
    int autoreap = (spec->clone_flags & XL_CLONE_AUTOREAP) != 0;
    if (spec->exit_signal != (autoreap ? 0 : XL_SIGCHLD)) {
        return XL_EINVAL;
    }
    if ((spec->clone_flags & XL_CLONE_PIDFD_AUTOKILL) != 0 && !autoreap) {
        return XL_EINVAL;
    }
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_SET_PDEATHSIG) != 0 &&
        (spec->pdeath_signal < 1 || spec->pdeath_signal > 64)) {
        return XL_EINVAL;
    }
    if ((spec->flags & (XENOLINUX_SPAWN_FLAG_MOUNT_PRIVATE_ROOT | XENOLINUX_SPAWN_FLAG_PIVOT_ROOT)) != 0 &&
        (spec->clone_flags & XL_CLONE_NEWNS) == 0) {
        return XL_EINVAL;
    }
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY) != 0 &&
        (spec->clone_flags & XL_CLONE_NEWUSER) == 0) {
        return XL_EINVAL;
    }
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_SET_UID_GID) != 0 &&
        (spec->uid == UINT32_MAX || spec->gid == UINT32_MAX)) {
        return XL_EINVAL;
    }
    if ((spec->clone_flags & XL_CLONE_INTO_CGROUP) != 0 && spec->cgroup_fd < 0) {
        return XL_EINVAL;
    }
    if (!spec->exec_path || !spec->argv || !spec->envp) {
        return XL_EINVAL;
    }
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_EXEC_EMPTY_PATH) != 0 &&
        (spec->exec_dir_or_file_fd < 0 || spec->exec_path[0] != '\0')) {
        return XL_EINVAL;
    }
    if ((spec->uid_map_len != 0 && !spec->uid_map) ||
        (spec->gid_map_len != 0 && !spec->gid_map)) {
        return XL_EINVAL;
    }
    /* Check supplied FDs before creating setup channels, which might otherwise
     * reuse an invalid input number and accidentally make it valid. */
    int32_t inputs[] = { spec->exec_dir_or_file_fd, spec->workdir_fd, spec->landlock_ruleset_fd, spec->cgroup_fd };
    for (size_t i = 0; i < sizeof(inputs) / sizeof(inputs[0]); i++) {
        if (inputs[i] >= 0 && xl_is_err(xl_raw_syscall3(XL_SYS_fcntl, inputs[i], XL_F_GETFD, 0))) {
            return XL_EBADF;
        }
    }
    if (spec->fd_map_count > XENOLINUX_MAX_FD_MAPS) {
        return XL_EINVAL;
    }
    if (spec->fd_map_count > 0 && !spec->fd_maps) {
        return XL_EINVAL;
    }
    if (spec->rlimit_count > XENOLINUX_MAX_RLIMITS) {
        return XL_EINVAL;
    }
    if (spec->rlimit_count > 0 && !spec->rlimits) {
        return XL_EINVAL;
    }
    if (spec->seccomp_insn_count > XL_BPF_MAXINSNS || (spec->seccomp_flags & ~7u) != 0) {
        return XL_EINVAL;
    }
    if (spec->seccomp_insn_count > 0 && !spec->seccomp_insns) {
        return XL_EINVAL;
    }
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_PIVOT_ROOT) != 0 && !spec->new_root_path) {
        return XL_EINVAL;
    }

    for (uint32_t i = 0; i < spec->fd_map_count; i++) {
        if (spec->fd_maps[i].reserved != 0 ||
            (spec->fd_maps[i].flags & ~XENOLINUX_FDMAP_KEEP_CLOEXEC) != 0) {
            return XL_EINVAL;
        }
        if (spec->fd_maps[i].source_fd < 0 ||
            spec->fd_maps[i].target_fd < 0 ||
            spec->fd_maps[i].target_fd > XENOLINUX_MAX_TARGET_FD) {
            return XL_EBADF;
        }
        if (xl_is_err(xl_raw_syscall3(XL_SYS_fcntl, spec->fd_maps[i].source_fd, XL_F_GETFD, 0))) {
            return XL_EBADF;
        }
        for (uint32_t j = 0; j < i; j++) {
            if (spec->fd_maps[j].target_fd == spec->fd_maps[i].target_fd) {
                return XL_EINVAL;
            }
        }
    }

    return 0;
}

static int32_t xl_dup_above(int32_t fd, int32_t min_fd, int32_t* out_fd) {
    intptr_t r = xl_raw_syscall3(XL_SYS_fcntl, (intptr_t)fd, (intptr_t)XL_F_DUPFD_CLOEXEC, (intptr_t)min_fd);
    if (xl_is_err(r)) {
        return xl_to_errno(r);
    }
    *out_fd = (int32_t)r;
    return 0;
}

__attribute__((noreturn))
static void xl_child_main(
    const xenolinux_spawn_spec* spec,
    int32_t parent_pid,
    int32_t err_fd,
    int32_t barrier_read_fd) {
    intptr_t r;

    /* Arm before waiting for mappings: a dead parent must not strand this child
     * behind a barrier writer inherited by another concurrent child. */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_SET_PDEATHSIG) != 0) {
        r = xl_raw_syscall5(XL_SYS_prctl, (intptr_t)XL_PR_SET_PDEATHSIG, (intptr_t)spec->pdeath_signal, 0, 0, 0);
        if (xl_is_err(r)) xl_child_fail(err_fd, XENOLINUX_STAGE_SIGNALS, xl_to_errno(r));
        if (xl_raw_syscall0(XL_SYS_getppid) != parent_pid) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_SIGNALS, XL_ESRCH);
        }
    }

    /* Step 3 (child side): User namespace barrier handshake */
    if (barrier_read_fd >= 0) {
        uint8_t status = 1;
        size_t got = 0;
        int32_t rerr = xl_read_exact_or_eof(barrier_read_fd, &status, 1, &got);
        xl_close_quiet(barrier_read_fd);
        if (rerr != 0 || got != 1 || status != 0) {
            /* Parent already recorded mapping failure or aborted; exit quietly. */
            (void)xl_raw_syscall1(XL_SYS_exit_group, 127);
            __builtin_unreachable();
        }
    }

    /* Optional new session */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_NEW_SESSION) != 0) {
        r = xl_raw_syscall0(XL_SYS_setsid);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_SIGNALS, xl_to_errno(r));
        }
    }

    /* Step 4: Mount propagation / root confinement */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_MOUNT_PRIVATE_ROOT) != 0) {
        r = xl_raw_syscall5(
            XL_SYS_mount,
            0,
            (intptr_t)"/",
            0,
            (intptr_t)(XL_MS_REC | XL_MS_PRIVATE),
            0);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
        }
    }

    if ((spec->flags & XENOLINUX_SPAWN_FLAG_PIVOT_ROOT) != 0) {
        if (spec->put_old_path != NULL && spec->put_old_path[0] != '\0') {
            /* Anchor the old root before pivoting: put_old_path is expressed in
             * the original namespace and need not resolve after the pivot. */
            intptr_t old_root = xl_raw_syscall4(XL_SYS_openat, XL_AT_FDCWD, (intptr_t)"/", XL_O_PATH | XL_O_CLOEXEC, 0);
            if (xl_is_err(old_root)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(old_root));
            }
            r = xl_raw_syscall2(XL_SYS_pivot_root, (intptr_t)spec->new_root_path, (intptr_t)spec->put_old_path);
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
            }
            r = xl_raw_syscall1(XL_SYS_fchdir, old_root);
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
            }
            r = xl_raw_syscall2(XL_SYS_umount2, (intptr_t)".", (intptr_t)XL_MNT_DETACH);
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
            }
            xl_close_quiet((int32_t)old_root);
            r = xl_raw_syscall1(XL_SYS_chdir, (intptr_t)"/");
            if (xl_is_err(r)) xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
        } else {
            /* Standard containerless pivot_root(".", ".") pattern */
            r = xl_raw_syscall1(XL_SYS_chdir, (intptr_t)spec->new_root_path);
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
            }
            r = xl_raw_syscall2(XL_SYS_pivot_root, (intptr_t)".", (intptr_t)".");
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
            }
            r = xl_raw_syscall2(XL_SYS_umount2, (intptr_t)".", (intptr_t)XL_MNT_DETACH);
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
            }
            r = xl_raw_syscall1(XL_SYS_chdir, (intptr_t)"/");
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_MOUNT, xl_to_errno(r));
            }
        }
    }

    /* Apply resource limits */
    for (uint32_t i = 0; i < spec->rlimit_count; i++) {
        struct xl_rlimit64 rl;
        rl.rlim_cur = spec->rlimits[i].soft_limit;
        rl.rlim_max = spec->rlimits[i].hard_limit;
        r = xl_raw_syscall4(
            XL_SYS_prlimit64,
            0,
            (intptr_t)spec->rlimits[i].resource,
            (intptr_t)&rl,
            0);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_RLIMIT, xl_to_errno(r));
        }
    }

    /* Change working directory before FD remapping closes workdir_fd */
    if (spec->workdir_fd >= 0) {
        r = xl_raw_syscall1(XL_SYS_fchdir, (intptr_t)spec->workdir_fd);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_CHDIR, xl_to_errno(r));
        }
    }

    /* Step 5: Cycle-safe FD remapping + closing non-granted FDs */
    int32_t max_target_fd = 2;
    for (uint32_t i = 0; i < spec->fd_map_count; i++) {
        if (spec->fd_maps[i].target_fd > max_target_fd) {
            max_target_fd = spec->fd_maps[i].target_fd;
        }
    }
    int32_t scratch_base = max_target_fd + 1;

    /* Move err_fd above max_target_fd so remapping/close_range cannot clobber it */
    if (err_fd <= max_target_fd) {
        int32_t new_err_fd = -1;
        int32_t derr = xl_dup_above(err_fd, scratch_base, &new_err_fd);
        if (derr != 0) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_FD_MAP, derr);
        }
        xl_close_quiet(err_fd);
        err_fd = new_err_fd;
    }

    /* Preserve private CLOEXEC copies of exec_dir_or_file_fd and landlock_ruleset_fd above scratch_base */
    int32_t priv_exec_fd = spec->exec_dir_or_file_fd;
    if (priv_exec_fd >= 0) {
        int32_t dup_fd = -1;
        int32_t derr = xl_dup_above(priv_exec_fd, scratch_base, &dup_fd);
        if (derr != 0) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_FD_MAP, derr);
        }
        priv_exec_fd = dup_fd;
    }

    int32_t priv_landlock_fd = spec->landlock_ruleset_fd;
    if (priv_landlock_fd >= 0) {
        int32_t dup_fd = -1;
        int32_t derr = xl_dup_above(priv_landlock_fd, scratch_base, &dup_fd);
        if (derr != 0) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_FD_MAP, derr);
        }
        priv_landlock_fd = dup_fd;
    }

    /* Duplicate every source_fd into temporary slots >= scratch_base to eliminate all cycles */
    int32_t temp_fds[XENOLINUX_MAX_FD_MAPS];
    for (uint32_t i = 0; i < spec->fd_map_count; i++) {
        int32_t derr = xl_dup_above(spec->fd_maps[i].source_fd, scratch_base, &temp_fds[i]);
        if (derr != 0) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_FD_MAP, derr);
        }
    }

    /* Close all descriptors in [0, max_target_fd] when closing non-granted FDs */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_CLOSE_OTHER_FDS) != 0) {
        r = xl_raw_syscall3(XL_SYS_close_range, 0, (intptr_t)(uint32_t)max_target_fd, 0);
        if (xl_is_err(r)) {
            int32_t e = xl_to_errno(r);
            if (e == XL_ENOSYS) {
                for (int32_t fd = 0; fd <= max_target_fd; fd++) {
                    xl_close_quiet(fd);
                }
            } else {
                xl_child_fail(err_fd, XENOLINUX_STAGE_FD_MAP, e);
            }
        }
    }

    /* Install every target_fd from its private temp slot (guaranteed temp_fds[i] != target_fd) */
    for (uint32_t i = 0; i < spec->fd_map_count; i++) {
        int32_t dup_flags = (spec->fd_maps[i].flags & XENOLINUX_FDMAP_KEEP_CLOEXEC) != 0 ? XL_O_CLOEXEC : 0;
        r = xl_raw_syscall3(
            XL_SYS_dup3,
            (intptr_t)temp_fds[i],
            (intptr_t)spec->fd_maps[i].target_fd,
            (intptr_t)dup_flags);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_FD_MAP, xl_to_errno(r));
        }
        xl_close_quiet(temp_fds[i]);
    }

    /* Mark every FD >= scratch_base as O_CLOEXEC so no ungranted parent FDs survive execveat */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_CLOSE_OTHER_FDS) != 0) {
        r = xl_raw_syscall3(
            XL_SYS_close_range,
            (intptr_t)(uint32_t)scratch_base,
            (intptr_t)(uint32_t)(~0u),
            (intptr_t)XL_CLOSE_RANGE_CLOEXEC);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_FD_MAP, xl_to_errno(r));
        }
    }

    /* Step 6a: Drop bounding capabilities BEFORE setresuid (while CAP_SETPCAP may still exist) */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_DROP_CAPS) != 0) {
        for (uint32_t cap = 0; cap < 64u; cap++) {
            if ((spec->keep_caps_mask & (1ULL << cap)) != 0) {
                continue;
            }
            r = xl_raw_syscall5(XL_SYS_prctl, (intptr_t)XL_PR_CAPBSET_READ, (intptr_t)cap, 0, 0, 0);
            if (r == 0) continue;
            if (xl_is_err(r) && xl_to_errno(r) == XL_EINVAL) break;
            if (xl_is_err(r)) xl_child_fail(err_fd, XENOLINUX_STAGE_CAPABILITIES, xl_to_errno(r));
            r = xl_raw_syscall5(XL_SYS_prctl, (intptr_t)XL_PR_CAPBSET_DROP, (intptr_t)cap, 0, 0, 0);
            if (xl_is_err(r)) {
                int32_t e = xl_to_errno(r);
                if (e == XL_EINVAL) {
                    /* Reached past kernel CAP_LAST_CAP */
                    break;
                }
                xl_child_fail(err_fd, XENOLINUX_STAGE_CAPABILITIES, e);
            }
        }
    }

    /* Step 6b: Credentials (supplementary groups, GID, UID) */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_DROP_SUPPLEMENTARY_GROUPS) != 0) {
        if ((spec->flags & XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY) != 0) {
            /* Denial cannot remove inherited groups. Only accept an already-empty set. */
            r = xl_raw_syscall2(XL_SYS_getgroups, 0, 0);
            if (r > 0) xl_child_fail(err_fd, XENOLINUX_STAGE_CREDENTIALS, XL_EPERM);
        } else {
            r = xl_raw_syscall2(XL_SYS_setgroups, 0, 0);
        }
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_CREDENTIALS, xl_to_errno(r));
        }
    }

    if ((spec->flags & XENOLINUX_SPAWN_FLAG_SET_UID_GID) != 0) {
        r = xl_raw_syscall3(
            XL_SYS_setresgid,
            (intptr_t)spec->gid,
            (intptr_t)spec->gid,
            (intptr_t)spec->gid);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_CREDENTIALS, xl_to_errno(r));
        }
        r = xl_raw_syscall3(
            XL_SYS_setresuid,
            (intptr_t)spec->uid,
            (intptr_t)spec->uid,
            (intptr_t)spec->uid);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_CREDENTIALS, xl_to_errno(r));
        }
        /* Re-arm PDEATHSIG after credential transition since UID/GID changes clear dumpable/pdeathsig */
        if ((spec->flags & XENOLINUX_SPAWN_FLAG_SET_PDEATHSIG) != 0) {
            r = xl_raw_syscall5(XL_SYS_prctl, (intptr_t)XL_PR_SET_PDEATHSIG, (intptr_t)spec->pdeath_signal, 0, 0, 0);
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_SIGNALS, xl_to_errno(r));
            }
            if (xl_raw_syscall0(XL_SYS_getppid) != parent_pid) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_SIGNALS, XL_ESRCH);
            }
        }
    }

    /* Step 6c: Clear ambient caps and set effective/permitted/inheritable to keep_caps_mask */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_DROP_CAPS) != 0) {
        r = xl_raw_syscall5(
            XL_SYS_prctl,
            (intptr_t)XL_PR_CAP_AMBIENT,
            (intptr_t)XL_PR_CAP_AMBIENT_CLEAR_ALL,
            0,
            0,
            0);
        if (xl_is_err(r) && xl_to_errno(r) != XL_EINVAL) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_CAPABILITIES, xl_to_errno(r));
        }

        struct xl_cap_header hdr;
        struct xl_cap_data cur[2];
        struct xl_cap_data next[2];
        hdr.version = XL_CAP_VERSION_3;
        hdr.pid = 0;
        xl_memzero(cur, sizeof(cur));
        xl_memzero(next, sizeof(next));

        if (spec->keep_caps_mask != 0) {
            r = xl_raw_syscall2(XL_SYS_capget, (intptr_t)&hdr, (intptr_t)cur);
            if (xl_is_err(r)) {
                xl_child_fail(err_fd, XENOLINUX_STAGE_CAPABILITIES, xl_to_errno(r));
            }
            uint32_t keep_lo = (uint32_t)(spec->keep_caps_mask & 0xFFFFFFFFULL);
            uint32_t keep_hi = (uint32_t)(spec->keep_caps_mask >> 32);
            next[0].effective = cur[0].effective & keep_lo;
            next[0].permitted = cur[0].permitted & keep_lo;
            next[0].inheritable = cur[0].inheritable & keep_lo;
            next[1].effective = cur[1].effective & keep_hi;
            next[1].permitted = cur[1].permitted & keep_hi;
            next[1].inheritable = cur[1].inheritable & keep_hi;
        }

        r = xl_raw_syscall2(XL_SYS_capset, (intptr_t)&hdr, (intptr_t)next);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_CAPABILITIES, xl_to_errno(r));
        }
    }

    /* Step 6d: PR_SET_NO_NEW_PRIVS (required before unprivileged Landlock/seccomp) */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_SET_NO_NEW_PRIVS) != 0) {
        r = xl_raw_syscall5(XL_SYS_prctl, (intptr_t)XL_PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_NO_NEW_PRIVS, xl_to_errno(r));
        }
    }

    /* Step 6e: Landlock restriction */
    if (priv_landlock_fd >= 0) {
        r = xl_raw_syscall2(XL_SYS_landlock_restrict_self, (intptr_t)priv_landlock_fd, 0);
        xl_close_quiet(priv_landlock_fd);
        priv_landlock_fd = -1;
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_LANDLOCK, xl_to_errno(r));
        }
    }

    /* Step 6f: Signal mask and disposition reset */
    if ((spec->flags & XENOLINUX_SPAWN_FLAG_RESET_SIGNALS) != 0) {
        struct xl_kernel_sigaction dfl;
        xl_memzero(&dfl, sizeof(dfl));
        for (int32_t sig = 1; sig <= 64; sig++) {
            if (sig == XL_SIGKILL || sig == XL_SIGSTOP) {
                continue;
            }
            /* Raw kernel signals include the numbers reserved by libc/NPTL. */
            r = xl_raw_syscall4(XL_SYS_rt_sigaction, (intptr_t)sig, (intptr_t)&dfl, 0, 8);
            if (xl_is_err(r)) xl_child_fail(err_fd, XENOLINUX_STAGE_SIGNALS, xl_to_errno(r));
        }

        uint64_t empty_mask = 0;
        r = xl_raw_syscall4(XL_SYS_rt_sigprocmask, (intptr_t)XL_SIG_SETMASK, (intptr_t)&empty_mask, 0, 8);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_SIGNALS, xl_to_errno(r));
        }
    }

    /* Step 6g: Seccomp BPF filter (applied last before execveat) */
    if (spec->seccomp_insn_count > 0) {
        struct xl_sock_fprog prog;
        prog.len = (uint16_t)spec->seccomp_insn_count;
        prog.pad0 = 0;
        prog.pad1 = 0;
        prog.filter = spec->seccomp_insns;
        r = xl_raw_syscall3(
            XL_SYS_seccomp,
            (intptr_t)XL_SECCOMP_SET_MODE_FILTER,
            (intptr_t)spec->seccomp_flags,
            (intptr_t)&prog);
        if (xl_is_err(r)) {
            xl_child_fail(err_fd, XENOLINUX_STAGE_SECCOMP, xl_to_errno(r));
        }
        if (r != 0) xl_child_fail(err_fd, XENOLINUX_STAGE_SECCOMP, XL_EINVAL);
    }

    /* Step 6h: Execute approved ELF via execveat */
    int32_t exec_flags = (spec->flags & XENOLINUX_SPAWN_FLAG_EXEC_EMPTY_PATH) != 0 ? XL_AT_EMPTY_PATH : 0;
    r = xl_raw_syscall5(
        XL_SYS_execveat,
        (intptr_t)priv_exec_fd,
        (intptr_t)spec->exec_path,
        (intptr_t)spec->argv,
        (intptr_t)spec->envp,
        (intptr_t)exec_flags);

    xl_child_fail(err_fd, XENOLINUX_STAGE_EXEC, xl_is_err(r) ? xl_to_errno(r) : XL_EIO);
}

/* ==================== Exported ABI ==================== */

uint32_t xenolinux_abi_version(void) {
    return XENOLINUX_ABI_VERSION;
}

intptr_t xenolinux_syscall0(intptr_t nr) {
    return xl_raw_syscall0(nr);
}

intptr_t xenolinux_syscall1(intptr_t nr, intptr_t a1) {
    return xl_raw_syscall1(nr, a1);
}

intptr_t xenolinux_syscall2(intptr_t nr, intptr_t a1, intptr_t a2) {
    return xl_raw_syscall2(nr, a1, a2);
}

intptr_t xenolinux_syscall3(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3) {
    return xl_raw_syscall3(nr, a1, a2, a3);
}

intptr_t xenolinux_syscall4(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4) {
    return xl_raw_syscall4(nr, a1, a2, a3, a4);
}

intptr_t xenolinux_syscall5(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5) {
    return xl_raw_syscall5(nr, a1, a2, a3, a4, a5);
}

intptr_t xenolinux_syscall6(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5, intptr_t a6) {
    return xl_raw_syscall6(nr, a1, a2, a3, a4, a5, a6);
}

int32_t xenolinux_spawn(const xenolinux_spawn_spec* spec, xenolinux_spawn_result* out_result) {
    if (!out_result) {
        return -XL_EINVAL;
    }

    out_result->pid = -1;
    out_result->pidfd = -1;
    out_result->failed_stage = XENOLINUX_STAGE_NONE;
    out_result->error_number = 0;

    int32_t verr = xl_validate_spec(spec);
    if (verr != 0) {
        out_result->failed_stage = XENOLINUX_STAGE_VALIDATE;
        out_result->error_number = verr;
        return -verr;
    }

    int32_t err_pipe[2] = { -1, -1 };
    intptr_t r = xl_raw_syscall2(XL_SYS_pipe2, (intptr_t)err_pipe, (intptr_t)XL_O_CLOEXEC);
    if (xl_is_err(r)) {
        int32_t e = xl_to_errno(r);
        out_result->failed_stage = XENOLINUX_STAGE_PIPE;
        out_result->error_number = e;
        return -e;
    }

    int use_userns = (spec->clone_flags & XL_CLONE_NEWUSER) != 0;
    int32_t barrier_pipe[2] = { -1, -1 };
    if (use_userns) {
        /* A socket barrier permits MSG_NOSIGNAL: a dead child must never deliver
         * SIGPIPE to the managed parent's calling thread. */
        r = xl_raw_syscall4(XL_SYS_socketpair, 1, 1 | XL_O_CLOEXEC, 0, (intptr_t)barrier_pipe);
        if (xl_is_err(r)) {
            int32_t e = xl_to_errno(r);
            xl_close_quiet(err_pipe[0]);
            xl_close_quiet(err_pipe[1]);
            out_result->failed_stage = XENOLINUX_STAGE_PIPE;
            out_result->error_number = e;
            return -e;
        }
    }

    int32_t parent_pid = (int32_t)xl_raw_syscall0(XL_SYS_getpid);
    int32_t pidfd = -1;

    struct xl_clone_args cargs;
    xl_memzero(&cargs, sizeof(cargs));
    cargs.flags = spec->clone_flags | XL_CLONE_PIDFD | XL_CLONE_CLEAR_SIGHAND;
    cargs.pidfd = (uint64_t)(uintptr_t)&pidfd;
    cargs.exit_signal = (uint64_t)(uint32_t)spec->exit_signal;
    if ((spec->clone_flags & XL_CLONE_INTO_CGROUP) != 0) {
        cargs.cgroup = (uint64_t)(uint32_t)spec->cgroup_fd;
    }

    intptr_t clone_ret = xl_raw_syscall2(XL_SYS_clone3, (intptr_t)&cargs, (intptr_t)sizeof(cargs));
    if (xl_is_err(clone_ret)) {
        int32_t e = xl_to_errno(clone_ret);
        xl_close_quiet(err_pipe[0]);
        xl_close_quiet(err_pipe[1]);
        xl_close_quiet(barrier_pipe[0]);
        xl_close_quiet(barrier_pipe[1]);
        out_result->failed_stage = XENOLINUX_STAGE_CLONE3;
        out_result->error_number = e;
        return -e;
    }

    if (clone_ret == 0) {
        /* Child process: close parent ends and execute pure-syscall confinement state machine */
        xl_close_quiet(err_pipe[0]);
        xl_close_quiet(barrier_pipe[1]);
        xl_child_main(spec, parent_pid, err_pipe[1], barrier_pipe[0]);
    }

    /* Parent process */
    int32_t child_pid = (int32_t)clone_ret;
    xl_close_quiet(err_pipe[1]);

    if (use_userns) {
        xl_close_quiet(barrier_pipe[0]);
        int32_t map_err = 0;
        char proc_path[64];
        xl_format_proc_path(proc_path, sizeof(proc_path), child_pid, "");
        intptr_t proc_ret = xl_raw_syscall4(XL_SYS_openat, XL_AT_FDCWD, (intptr_t)proc_path, XL_O_PATH | XL_O_CLOEXEC, 0);
        int32_t proc_fd = -1;
        if (xl_is_err(proc_ret)) {
            map_err = xl_to_errno(proc_ret);
        } else {
            proc_fd = (int32_t)proc_ret;
            /* The pinned proc directory must still name this live child, not a reused PID. */
            r = xl_raw_syscall4(XL_SYS_pidfd_send_signal, pidfd, 0, 0, 0);
            if (xl_is_err(r)) map_err = xl_to_errno(r);
        }

        if (map_err == 0 && (spec->flags & XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY) != 0) {
            static const char deny_str[] = "deny\n";
            map_err = xl_write_proc_file(proc_fd, "setgroups", deny_str, sizeof(deny_str) - 1);
        }
        if (map_err == 0 && spec->uid_map != NULL && spec->uid_map_len > 0) {
            map_err = xl_write_proc_file(proc_fd, "uid_map", spec->uid_map, (size_t)spec->uid_map_len);
        }
        if (map_err == 0 && spec->gid_map != NULL && spec->gid_map_len > 0) {
            map_err = xl_write_proc_file(proc_fd, "gid_map", spec->gid_map, (size_t)spec->gid_map_len);
        }
        xl_close_quiet(proc_fd);

        uint8_t status = (map_err == 0) ? 0u : 1u;
        do {
            r = xl_raw_syscall6(XL_SYS_sendto, barrier_pipe[1], (intptr_t)&status, 1, 0x4000, 0, 0);
        } while (xl_is_err(r) && xl_to_errno(r) == XL_EINTR);
        int32_t werr = xl_is_err(r) ? xl_to_errno(r) : (r == 1 ? 0 : XL_EIO);
        xl_close_quiet(barrier_pipe[1]);

        if (map_err != 0 || werr != 0) {
            int32_t final_err = (map_err != 0) ? map_err : werr;
            uint32_t stage = (map_err != 0) ? XENOLINUX_STAGE_USERNS_MAP : XENOLINUX_STAGE_USERNS_BARRIER;
            xl_close_quiet(err_pipe[0]);
            (void)xl_raw_syscall4(XL_SYS_pidfd_send_signal, (intptr_t)pidfd, (intptr_t)XL_SIGKILL, 0, 0);
            xl_reap_pidfd(pidfd);
            xl_close_quiet(pidfd);
            out_result->failed_stage = stage;
            out_result->error_number = final_err;
            return -final_err;
        }
    }

    /* Wait for child execveat (EOF on O_CLOEXEC err_pipe) or structured stage+errno packet */
    struct xl_err_packet pkt;
    xl_memzero(&pkt, sizeof(pkt));
    size_t got = 0;
    int32_t rerr = xl_read_exact_or_eof(err_pipe[0], &pkt, sizeof(pkt), &got);
    xl_close_quiet(err_pipe[0]);

    if (rerr != 0) {
        (void)xl_raw_syscall4(XL_SYS_pidfd_send_signal, (intptr_t)pidfd, (intptr_t)XL_SIGKILL, 0, 0);
        xl_reap_pidfd(pidfd);
        xl_close_quiet(pidfd);
        out_result->failed_stage = XENOLINUX_STAGE_PIPE;
        out_result->error_number = rerr;
        return -rerr;
    }

    if (got > 0) {
        /* Child failed during setup or execveat; wait and reap it cleanly */
        (void)xl_raw_syscall4(XL_SYS_pidfd_send_signal, (intptr_t)pidfd, (intptr_t)XL_SIGKILL, 0, 0);
        xl_reap_pidfd(pidfd);
        xl_close_quiet(pidfd);
        if (got == sizeof(pkt)) {
            out_result->failed_stage = pkt.stage;
            out_result->error_number = pkt.error_number;
            return -pkt.error_number;
        }
        out_result->failed_stage = XENOLINUX_STAGE_EXEC;
        out_result->error_number = XL_EIO;
        return -XL_EIO;
    }

    /* Success: err_pipe closed on execveat */
    out_result->pid = child_pid;
    out_result->pidfd = pidfd;
    out_result->failed_stage = XENOLINUX_STAGE_NONE;
    out_result->error_number = 0;
    return 0;
}
