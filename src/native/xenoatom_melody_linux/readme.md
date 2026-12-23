# `libxenoatom_melody_linux.so` — Freestanding Native Linux Syscall & Spawn Shim

This directory contains the freestanding C + inline assembly shim used by `XenoAtom.Melody.Linux` on 64-bit little-endian Linux (`x86_64` and `aarch64`).

## Design Properties

- **Zero libc dependency:** Compiled with `-nostdlib -ffreestanding -fPIC -shared -fno-builtin -fno-stack-protector`. No `DT_NEEDED` entries, no undefined symbols, identical binary across `musl` and `glibc` images.
- **Hardening:** Non-executable stack (`-Wl,-z,noexecstack`), full RELRO (`-Wl,-z,relro -Wl,-z,now`), hidden default visibility with explicit linker version script (`xenoatom_melody_linux.map`).
- **Raw syscalls (`xenolinux_syscall0` .. `xenolinux_syscall6`):** Return the raw Linux kernel return value (`>= 0` or `-errno` in `[-4095..-1]`) without touching TLS `errno`.
- **Safe process spawn (`xenolinux_spawn`):** Allocation-free native state machine implementing `clone3` (`CLONE_PIDFD | CLONE_CLEAR_SIGHAND`), optional kill on pidfd close (`CLONE_AUTOREAP`, `CLONE_NNP`, `CLONE_PIDFD_AUTOKILL`), optional `CLONE_NEWUSER` mapping handshake over a `MSG_NOSIGNAL` socket barrier, `setns` into a prepared mount namespace, `prlimit64`, cycle-safe FD remapping + `close_range`, credential and capability drops, `chdir`, `PR_SET_NO_NEW_PRIVS`, Landlock, signal reset, seccomp, and `execveat`, with structured `(stage, errno)` reporting over an `O_CLOEXEC` error pipe.

## Launch contract

- The input specification and every referenced buffer must remain valid and immutable until the call returns. Hold leases for every input FD; raw numbers alone cannot prevent concurrent close/reuse.
- Only independent child processes, the flags of Linux 7.1 named above, and the documented namespace flags are accepted. The exit signal is `SIGCHLD`, or 0 with `CLONE_AUTOREAP`.
- `CLONE_PIDFD_AUTOKILL` requires `CLONE_AUTOREAP`, and `CLONE_NNP` or `CAP_SYS_ADMIN`. Last close of the returned pidfd sends `SIGKILL`. On setup failure the launcher waits up to three seconds for an auto-reaped child to hang up, closes the pidfd and returns the original setup error. `waitid` never returns an auto-reaped child: read its exit status with `PIDFD_GET_INFO`.
- Shared FD/filesystem tables, `CLONE_PARENT`, and `CLONE_NEWPID` are rejected; a PID-namespace reaper is not implemented.
- `mount_namespace_fd` names a complete mount namespace, for example from `open_tree(OPEN_TREE_NAMESPACE)`. The launcher only joins it and mounts nothing. `exec_path`, unless relative to `exec_dir_or_file_fd`, and `working_directory` are resolved in it. The working directory is entered with the credentials of the child, so a directory that it cannot search is a setup error.
- `CLOSE_OTHER_FDS` closes **all** ungranted descriptors, including stdio. Supply explicit mappings for inherited stdio. Source cycles, self-maps and executable/Landlock FD collisions use private CLOEXEC copies.
- With `keep_caps_mask`, a program that is not root has exactly these capabilities in its five sets: `PR_SET_KEEPCAPS` before `setresuid`, then `capset`, then `PR_CAP_AMBIENT_RAISE`, because `execve` only keeps ambient capabilities for such a user. The spawn fails when the caller does not have one of them.
- After `setgroups=deny`, inherited supplementary groups cannot be cleared. A requested group drop therefore fails unless the inherited set is already empty. Bounding-set drops also fail if the required authority is absent; they are not silently skipped.
- Parent-death signaling is rearmed and checked after credential changes. Linux ties it to the spawning **thread**, whose lifetime the supervisor must manage.
- The caller must authorize an ELF executable and environment and provide a seccomp policy permitting setup diagnostics (`write`, `close`, `exit_group`) and `execveat`. Error-pipe EOF is not proof of readiness or successful application initialization. The synchronous ABI has no timeout/cancellation parameter; readiness and supervision remain caller responsibilities.
- The 64-bit kernel `rt_sigaction` layout includes a restorer slot on both architectures, even though AArch64 does not use it for signal return. ABI size/offset assertions guard this distinction.

## Building & Verifying

Requires `clang`, `lld`, `readelf` and `nm`. The script selects the two target triples explicitly; it does not pin the installed toolchain version.

```sh
./build.sh
```

This builds and verifies both:
- `out/linux-x64/libxenoatom_melody_linux.so`
- `out/linux-arm64/libxenoatom_melody_linux.so`

Verification checks:
1. `readelf -d` reports zero `DT_NEEDED` entries.
2. `nm -u` reports zero undefined symbols.
3. `readelf -lW` confirms `GNU_STACK` is `RW` (non-executable).
4. `nm -D --defined-only` matches the exact public symbol allowlist.

Run the local x86_64 functional tests on Linux (the test executable uses libc; the shim does not):

```sh
bash ./build.sh /tmp/xenoatom_melody_linux_out
clang -std=c11 -O2 -Wall -Wextra -Werror test_native.c -o /tmp/xenoatom_melody_linux_out/test_native
timeout 15 /tmp/xenoatom_melody_linux_out/test_native
```

The syscall headers `arch_x86_64.g.h` and `arch_aarch64.g.h` are generated and checked in by `XenoAtom.Melody.Linux.CodeGen` from pinned Linux `v7.3` syscall tables (`src/XenoAtom.Melody.Linux.CodeGen/Specs/`). Regenerate in place via `dotnet run --project src/XenoAtom.Melody.Linux.CodeGen -- generate --specs src/XenoAtom.Melody.Linux.CodeGen/Specs --repo .`. Cross-compilation checks are not a substitute for native ARM64 runtime and sandbox-policy tests.
