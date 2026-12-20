# 03 — Modern Linux Kernel API (`XenoAtom.Linux`)

`XenoAtom.Linux` is a modern, zero-allocation, libc-independent Linux kernel UAPI library for .NET—inspired by Rust's [`rustix`](https://github.com/bytecodealliance/rustix) (`linux_raw` backend). It exposes **only modern, architecture-universal Linux 6.12+ syscalls** and omits deprecated legacy POSIX/x86 calls.

## Core Design Principles

1. **Kernel UAPI only, zero `libc` coupling:** Uses Linux UAPI structs (`statx`, `open_how`, `io_uring_sqe`, `clone_args`, `landlock_ruleset_attr`, `drm_mode_*`, `input_event`) whose layouts are guaranteed stable forever by Linux's userspace ABI contract and identical on `musl` and `glibc`.
2. **Modern Linux 6.12+ only:** No `open`, `stat`, `fork`, `vfork`, `select`, `poll`, `epoll_wait`, `chmod`, `unlink`, or `mount(2)` string-soup wrappers. Only universal `*at`/FD-oriented APIs (`openat2`, `statx`, `epoll_pwait2`, `io_uring_*`, `clone3`, `pidfd_*`, `fsopen`/`fsmount`/`move_mount`).
3. **Zero-allocation, exception-free hot paths:** Syscalls return `LinuxResult` / `LinuxResult<T>` (`readonly struct`) carrying a strongly typed `LinuxError` (`int`) without allocating exceptions or touching thread-local `errno`. Throwing helpers (`ThrowIfError()`) are opt-in.
4. **Type-safe file descriptors:** Distinguishes owning (`OwnedFd : IDisposable`) from non-owning (`BorrowedFd` `readonly struct`) descriptors to prevent double-close and use-after-close bugs.
5. **NativeAOT & trimming clean:** `[LibraryImport]` everywhere, unmanaged function pointers, `Span<byte>` / `ReadOnlySpan<byte>` buffers, zero reflection.

## Freestanding Native Shim (`libxenoatom_linux.so`)

`src/native/xenoatom_linux/` is a tiny (~200 LOC total) **freestanding** C + inline assembly library compiled separately with `-nostdlib -ffreestanding` for `linux-x64` and `linux-arm64` (and later `linux-riscv64`). Because it imports **zero symbols from `libc`**, one ~16 KB binary per CPU architecture works identically on both `musl` and `glibc`.

### Exported Native Surface

```c
// 1. Raw syscall trampolines (returns >= 0 on success, -errno in [-4095..-1] on error)
intptr_t xenolinux_syscall0(intptr_t nr);
intptr_t xenolinux_syscall1(intptr_t nr, intptr_t a0);
intptr_t xenolinux_syscall2(intptr_t nr, intptr_t a0, intptr_t a1);
intptr_t xenolinux_syscall3(intptr_t nr, intptr_t a0, intptr_t a1, intptr_t a2);
intptr_t xenolinux_syscall4(intptr_t nr, intptr_t a0, intptr_t a1, intptr_t a2, intptr_t a3);
intptr_t xenolinux_syscall5(intptr_t nr, intptr_t a0, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4);
intptr_t xenolinux_syscall6(intptr_t nr, intptr_t a0, intptr_t a1, intptr_t a2, intptr_t a3, intptr_t a4, intptr_t a5);

// 2. Async-signal-safe capability-scoped process launcher (clone3 + sandbox setup + execveat)
intptr_t xenolinux_spawn(const struct xenolinux_spawn_spec* spec, int32_t* out_pidfd);
```

### Why `xenolinux_spawn` Lives in the Native Shim

In a multi-threaded CoreCLR process, executing managed C# code between `clone3` and `execveat` is **unsafe** (other threads may hold GC, JIT, or `libc` allocator locks). Putting a small, audited, allocation-free `xenolinux_spawn` routine inside the freestanding shim solves this cleanly:

1. Invokes `clone3` with `CLONE_PIDFD | CLONE_CLEAR_SIGHAND` (plus optional namespace flags: `CLONE_NEWUSER`, `CLONE_NEWNS`, `CLONE_NEWPID`, `CLONE_NEWNET`, `CLONE_NEWIPC`, `CLONE_INTO_CGROUP`).
2. Inside the child (pure raw syscalls, zero heap allocations, zero `libc` calls):
   - Remaps explicitly granted capability FDs to target slots (`dup3`), then closes all other FDs in one call (`close_range(..., CLOSE_RANGE_UNSHARE)`).
   - Sets working directory via `fchdir(dir_fd)` and applies `uid`/`gid` maps if requested.
   - Enforces `prctl(PR_SET_NO_NEW_PRIVS, 1)`, drops Linux ambient/bounding caps, applies a pre-built **Landlock ruleset FD** (`landlock_restrict_self`), and optionally attaches a **seccomp-bpf** filter.
   - Calls `execveat` on an executable FD (or path relative to an executable dir FD).
3. On failure before `execveat`, writes the exact negative `errno` back over a `CLOEXEC` error pipe and calls `_exit` (`SYS_exit_group`).

Result: **race-free, GC-safe, capability-confined process creation** in one syscall wrapper.

## CoreCLR / `libc` Coexistence Rules

Because Melody runs inside CoreCLR (which uses `libc` internally), `XenoAtom.Linux` enforces five strict boundaries:

| Area | Rule in `XenoAtom.Linux` | Reason |
| :--- | :--- | :--- |
| **Threads & Heap** | Never wrap raw thread `clone` or `brk`/`sbrk` | CoreCLR & `libc` own TLS, pthread lists, GC threads, and native heap metadata. Use .NET threads and `mmap`. |
| **CoreCLR Signals** | Never overwrite `SIGSEGV`, `SIGUSR1`, `SIGUSR2` via `rt_sigaction` | CoreCLR relies on them for null checks, GC write barriers, and thread suspension. Use `signalfd4` only for app/lifecycle signals (`SIGTERM`, `SIGINT`, `SIGCHLD`). |
| **Process Credentials** | Never call raw `setuid`/`setgid` in a live multi-threaded process | Raw Linux `setuid` changes only the calling thread; set credentials only in single-threaded PID 1 or inside `xenolinux_spawn` pre-`execveat`. |
| **Clocks & Randomness** | Do not reimplement `clock_gettime` / `getrandom` via raw traps | Kernel vDSO accelerates these in userspace without a syscall trap; use .NET `Stopwatch`, `TimeProvider`, and `RandomNumberGenerator`. |
| **Per-Arch Syscall Tables** | Generate syscall number constants per arch (`x86_64`, `aarch64`) | `x86_64` and `asm-generic` (`aarch64`/`riscv64`) have distinct syscall numbers; dispatch via JIT constant-folded `RuntimeInformation.ProcessArchitecture` or arch-specific static tables. |

## Modern Linux 6.12+ Syscall Domains

| Namespace | Key Syscalls & UAPI Primitives | Replaces (Excluded) |
| :--- | :--- | :--- |
| `XenoAtom.Linux.FileSystem` | `openat2` (`RESOLVE_BENEATH`, `RESOLVE_NO_SYMLINKS`), `statx`, `getdents64`, `faccessat2`, `renameat2`, `fsopen`, `fsconfig`, `fsmount`, `move_mount`, `open_tree`, `mount_setattr`, `pivot_root`, `umount2` | `open`, `stat`, `lstat`, `readdir`, legacy `mount` |
| `XenoAtom.Linux.Io` | `io_uring_setup`, `io_uring_enter`, `io_uring_register`, `epoll_create1`, `epoll_ctl`, `epoll_pwait2`, `eventfd2`, `timerfd_create`/`settime`, `signalfd4`, `memfd_create` (`MFD_NOEXEC_SEAL`), `fcntl` seals, `mmap`/`munmap`, `splice`, `copy_file_range`, `close_range` | `select`, `poll`, `epoll_wait`, `shm_open` |
| `XenoAtom.Linux.Process` | `xenolinux_spawn` (`clone3` + `execveat`), `pidfd_open`, `pidfd_send_signal`, `pidfd_getfd`, `waitid(P_PIDFD)`, `prctl`, `unshare`, `setns`, `reboot`, `uname`, `sysinfo` | `fork`, `vfork`, `kill(pid)`, `waitpid` |
| `XenoAtom.Linux.Security` | `landlock_create_ruleset`, `landlock_add_rule`, `landlock_restrict_self` (ABI v1–v6: FS, device ioctl, TCP, abstract socket & signal scoping), `seccomp`, `capget`/`capset` | Ambient `chmod`/`chown`/root-only models |
| `XenoAtom.Linux.Net` | `socket`, `socketpair`, `bind`, `connect`, `sendmsg`/`recvmsg` (`SCM_RIGHTS`, `SCM_CREDENTIALS`), `AF_NETLINK` (`NETLINK_ROUTE`, `NETLINK_KOBJECT_UEVENT`) | `ifconfig`/`ioctl` legacy net config |
| `XenoAtom.Linux.Devices` | Typed `ioctl<T>` helpers, DRM/KMS & `dma-buf` ioctls, `sync_file` fences, `evdev` (`/dev/input/event*`), `finit_module`/`delete_module` | `init_module` (memory-copy), legacy `fbdev` |

## C# API Ergonomics (Sketch)

```csharp
namespace XenoAtom.Linux;

public readonly record struct LinuxError(int Code);

public readonly struct LinuxResult<T>
{
    public bool IsSuccess { get; }
    public T Value { get; }          // valid when IsSuccess
    public LinuxError Error { get; } // valid when !IsSuccess
    public T ThrowIfError();
}

// Zero-alloc path open strictly confined beneath a directory capability FD
LinuxResult<OwnedFd> result = LinuxFs.OpenAt2(
    dirFd: appDataDir.AsBorrowed(),
    pathUtf8: "config.toml"u8,
    new OpenHow(OpenFlags.ReadOnly | OpenFlags.CloseOnExec, ResolveFlags.Beneath | ResolveFlags.NoSymlinks));
```

## Pure C# `IoUring` Engine

Because `io_uring` exposes its Submission Queue (SQ) and Completion Queue (CQ) via `mmap` over the ring FD returned by `io_uring_setup`, `XenoAtom.Linux.Io.IoUring` requires **no `liburing.so` dependency**:
- Supports batched submissions, single-syscall `submit_and_wait`, registered fixed buffers (`IORING_REGISTER_BUFFERS`) and fixed files (`IORING_REGISTER_FILES`), and direct `Memory<byte>` / pinned buffer operations with zero per-op allocations.
- Used by `XenoAtom.Melody` for storage I/O, IPC wakeups, socket/netlink loops, and compositor event multiplexing.
