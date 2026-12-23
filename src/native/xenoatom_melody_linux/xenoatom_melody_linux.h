/*
 * XenoAtom.Melody.Linux freestanding native syscall and safe-spawn shim.
 *
 * Stable C ABI for 64-bit little-endian Linux (x86_64 and aarch64).
 * Zero libc symbols imported; zero DT_NEEDED dependencies.
 */

#ifndef XENOATOM_MELODY_LINUX_H
#define XENOATOM_MELODY_LINUX_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define XENOLINUX_ABI_VERSION 4u
#define XENOLINUX_MAX_FD_MAPS 256u
#define XENOLINUX_MAX_TARGET_FD 65535
#define XENOLINUX_MAX_RLIMITS 32u
#define XENOLINUX_MAX_GROUPS 32u

/**
 * Stage at which xenolinux_spawn failed.
 */
typedef enum xenolinux_spawn_stage {
    XENOLINUX_STAGE_NONE = 0,
    XENOLINUX_STAGE_VALIDATE = 1,
    XENOLINUX_STAGE_PIPE = 2,
    XENOLINUX_STAGE_CLONE3 = 3,
    XENOLINUX_STAGE_USERNS_MAP = 4,
    XENOLINUX_STAGE_USERNS_BARRIER = 5,
    XENOLINUX_STAGE_MOUNT = 6,
    XENOLINUX_STAGE_CHDIR = 7,
    XENOLINUX_STAGE_RLIMIT = 8,
    XENOLINUX_STAGE_FD_MAP = 9,
    XENOLINUX_STAGE_CREDENTIALS = 10,
    XENOLINUX_STAGE_CAPABILITIES = 11,
    XENOLINUX_STAGE_NO_NEW_PRIVS = 12,
    XENOLINUX_STAGE_LANDLOCK = 13,
    XENOLINUX_STAGE_SECCOMP = 14,
    XENOLINUX_STAGE_SIGNALS = 15,
    XENOLINUX_STAGE_EXEC = 16
} xenolinux_spawn_stage;

/**
 * Flags for xenolinux_spawn_spec.flags.
 */
#define XENOLINUX_SPAWN_FLAG_NONE                     0ULL
#define XENOLINUX_SPAWN_FLAG_CLOSE_OTHER_FDS          (1ULL << 0)
#define XENOLINUX_SPAWN_FLAG_SET_NO_NEW_PRIVS         (1ULL << 1)
#define XENOLINUX_SPAWN_FLAG_RESET_SIGNALS            (1ULL << 2)
#define XENOLINUX_SPAWN_FLAG_SET_UID_GID              (1ULL << 3)
#define XENOLINUX_SPAWN_FLAG_DROP_CAPS                (1ULL << 4)
#define XENOLINUX_SPAWN_FLAG_EXEC_EMPTY_PATH          (1ULL << 5)
#define XENOLINUX_SPAWN_FLAG_NEW_SESSION              (1ULL << 6)
#define XENOLINUX_SPAWN_FLAG_SET_PDEATHSIG            (1ULL << 7)
#define XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY     (1ULL << 8)
#define XENOLINUX_SPAWN_FLAG_DROP_SUPPLEMENTARY_GROUPS (1ULL << 9)

/**
 * Flags for xenolinux_fd_map.flags.
 */
#define XENOLINUX_FDMAP_INHERIT      0u
#define XENOLINUX_FDMAP_KEEP_CLOEXEC (1u << 0)

/**
 * Single file-descriptor remapping entry for child setup.
 * Size: 16 bytes, 4-byte aligned.
 */
typedef struct xenolinux_fd_map {
    int32_t source_fd;
    int32_t target_fd;
    uint32_t flags;
    uint32_t reserved;
} xenolinux_fd_map;

/**
 * Resource limit entry applied via prlimit64 in the child.
 * Size: 24 bytes, 8-byte aligned.
 */
typedef struct xenolinux_rlimit_entry {
    uint32_t resource;
    uint32_t reserved;
    uint64_t soft_limit;
    uint64_t hard_limit;
} xenolinux_rlimit_entry;

/**
 * Versioned native spawn specification passed to xenolinux_spawn.
 * Fixed layout on 64-bit little-endian x86_64 and aarch64 (184 bytes).
 *
 * mount_namespace_fd names the mount namespace that the child joins, or -1 to stay in the one of the
 * parent. Every path is resolved after that: exec_path, and working_directory (NULL to keep the root of the
 * joined namespace, or the inherited directory), which must be reachable with the credentials of the child.
 *
 * With XENOLINUX_SPAWN_FLAG_DROP_SUPPLEMENTARY_GROUPS the child has exactly the supplementary groups of
 * groups, which are none when group_count is 0. Without the flag group_count must be 0.
 *
 * With XENOLINUX_SPAWN_FLAG_DROP_CAPS the program has exactly the capabilities of keep_caps_mask in its five
 * sets, also as another user than root: they pass the change of the user and execve as ambient capabilities.
 * The spawn fails with EPERM when the parent does not have one of them.
 */
typedef struct xenolinux_spawn_spec {
    uint32_t struct_size;
    uint32_t abi_version;
    uint64_t flags;
    uint64_t clone_flags;
    int32_t exit_signal;
    int32_t pdeath_signal;
    int32_t cgroup_fd;
    int32_t exec_dir_or_file_fd;
    const char* exec_path;
    const char* const* argv;
    const char* const* envp;
    int32_t mount_namespace_fd;
    int32_t landlock_ruleset_fd;
    const char* working_directory;
    const xenolinux_fd_map* fd_maps;
    uint32_t fd_map_count;
    uint32_t rlimit_count;
    const xenolinux_rlimit_entry* rlimits;
    uint32_t uid;
    uint32_t gid;
    const char* uid_map;
    uint64_t uid_map_len;
    const char* gid_map;
    uint64_t gid_map_len;
    uint64_t keep_caps_mask;
    const void* seccomp_insns;
    uint32_t seccomp_insn_count;
    uint32_t seccomp_flags;
    const uint32_t* groups;
    uint32_t group_count;
    uint32_t reserved;
} xenolinux_spawn_spec;

/**
 * Output of xenolinux_spawn.
 * Size: 16 bytes, 4-byte aligned.
 */
typedef struct xenolinux_spawn_result {
    int32_t pid;
    int32_t pidfd;
    uint32_t failed_stage;
    int32_t error_number;
} xenolinux_spawn_result;

#if defined(__GNUC__) || defined(__clang__)
#define XENOLINUX_EXPORT __attribute__((visibility("default")))
#else
#define XENOLINUX_EXPORT
#endif

/**
 * Returns the ABI version implemented by this shared library.
 */
XENOLINUX_EXPORT uint32_t xenolinux_abi_version(void);

/**
 * Raw Linux kernel syscall trampolines (0 to 6 arguments).
 * Return raw kernel return values (>= 0 or -errno in [-4095..-1]); never touch TLS errno.
 */
XENOLINUX_EXPORT intptr_t xenolinux_syscall0(intptr_t nr);
XENOLINUX_EXPORT intptr_t xenolinux_syscall1(intptr_t nr, intptr_t a1);
XENOLINUX_EXPORT intptr_t xenolinux_syscall2(intptr_t nr, intptr_t a1, intptr_t a2);
XENOLINUX_EXPORT intptr_t xenolinux_syscall3(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3);
XENOLINUX_EXPORT intptr_t xenolinux_syscall4(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4);
XENOLINUX_EXPORT intptr_t xenolinux_syscall5(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5);
XENOLINUX_EXPORT intptr_t xenolinux_syscall6(intptr_t nr, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5, intptr_t a6);

/**
 * Safe, allocation-free, async-signal-safe process launcher implementing
 * clone3 + optional userns handshake + mount/fd/cred/cap/landlock/seccomp confinement + execveat.
 *
 * Returns 0 on success (with out_result->pid and out_result->pidfd populated),
 * or -errno on failure (with out_result->failed_stage and out_result->error_number populated).
 *
 * clone_flags may hold CLONE_AUTOREAP, CLONE_NNP and CLONE_PIDFD_AUTOKILL (Linux 7.1). CLONE_AUTOREAP
 * requires exit_signal 0, every other child SIGCHLD. CLONE_PIDFD_AUTOKILL requires CLONE_AUTOREAP: the
 * kernel then kills the child when the last reference to the returned pidfd is closed.
 */
XENOLINUX_EXPORT int32_t xenolinux_spawn(const xenolinux_spawn_spec* spec, xenolinux_spawn_result* out_result);

#ifdef __cplusplus
}
#endif

#endif /* XENOATOM_MELODY_LINUX_H */
