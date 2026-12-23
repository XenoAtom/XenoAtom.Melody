# 03 — Modern Linux UAPI (`XenoAtom.Melody.Linux`)

`XenoAtom.Melody.Linux` exposes Linux kernel UAPI, inspired by rustix's raw-Linux backend. V1 supports **64-bit little-endian x86_64 and aarch64**. Its definitions come from Linux 7.3, the kernel Melody ships, and it probes features at runtime. “Modern” means FD-oriented APIs where available, not banning essential stable calls such as `read`, `write`, `mmap`, `futex`, or `ioctl`.

## ABI, Code Generation, and Ownership Rules

- `XenoAtom.Melody.Linux.CodeGen` pins upstream Linux `v7.3` kernel syscall tables (`src/XenoAtom.Melody.Linux.CodeGen/Specs/syscall_64.tbl`, `syscall_generic.tbl`) and `uapi-spec.json` (156 managed syscalls, three of them `x86_64` only, 33 native shim syscalls, per-arch `O_*` flags, 15 `_IOC` ioctl encodings, and 59 UAPI struct layouts/alignments/field offsets for `x86_64` and `aarch64`). Checked-in generated sources carry explicit `.g.*` filenames and top-of-file provenance headers (`src/XenoAtom.Melody.Linux/SyscallNumbers.g.cs`, `src/native/xenoatom_melody_linux/arch_x86_64.g.h`, `src/native/xenoatom_melody_linux/arch_aarch64.g.h`). Regenerate in place via `dotnet run --project src/XenoAtom.Melody.Linux.CodeGen -- generate --specs src/XenoAtom.Melody.Linux.CodeGen/Specs --repo .` and verify zero drift via `verify` / `XenoAtom.Melody.Linux.CodeGen.Tests`.
- Zero-initialize extensible structs; pass supported sizes and inspect returned masks. Query page size rather than assuming 4 KiB, especially on arm64.
- Raw calls return a value or negative errno; recognize the kernel error range, not every pointer with its high bit set. `LinuxResult<T>` is a value type; throwing is opt-in.
- Use a reference-owned FD (`OwnedFd`, `SafeHandle`-style lifetime), not a copyable owning struct. Borrowed FDs carry a scoped `FdLease`; prevent disposal/FD-number reuse while calls or async operations are active. Steady-state I/O and streaming paths pool buffers via `ArrayPool<byte>.Shared` to avoid large-object-heap allocations.
- Use `[LibraryImport]`, explicit unmanaged layouts and bounded UTF-8 paths. Reject embedded NULs and provide a terminator at the syscall boundary. Do not suppress GC transitions on potentially blocking calls.

## Freestanding Native Shim

`src/native/xenoatom_melody_linux` builds `libxenoatom_melody_linux.so` per CPU architecture (`-ffreestanding -nostdlib -fPIC -shared`, zero `DT_NEEDED`, versioned `XENOLINUX_1.0` symbol script). Because it imports no libc symbols, the same architecture binary works across musl and glibc images.

| Export | Contract |
| :--- | :--- |
| `xenolinux_abi_version` | Returns the version of this interface, which goes up with each change of a function or a structure. The managed library refuses a library with another version when it loads it |
| `xenolinux_syscall0` … `xenolinux_syscall6` | Architecture-specific raw trampolines, Linux return convention; no `errno` TLS |
| `xenolinux_spawn` | Versioned native launch specification, explicit input lifetime, child PID/pidfd and bounded setup-error reporting |

`-nostdlib -ffreestanding` is verified by `ElfInspector.AuditFreestandingShim` (zero `DT_NEEDED`, non-executable `PT_GNU_STACK`, `RELRO` + `BIND_NOW`, exact `XENOLINUX_1.0` exports).

On Linux hosts, `XenoAtom.Melody.Linux.csproj` compiles `libxenoatom_melody_linux.so` incrementally via its `BuildNativeLinuxShim` MSBuild target and copies/packs it under `runtimes/linux-<arch>/native/libxenoatom_melody_linux.so` so `dotnet test` and NuGet consumers work with zero manual `LD_LIBRARY_PATH` setup. On Windows, macOS, and cross-arch image builds, `XenoAtom.Melody.Builder` cross-compiles the shim via cached Zig (`NativeShimBuilder`) and places it in `/lib/libxenoatom_melody_linux.so` (with SONAME symlink `libxenoatom_melody_linux.so.1`) inside the initramfs before disk mounts.

## Safe Spawn Boundary

No managed callback, allocation, libc call, or runtime lock may occur in the child between `clone3` and `execveat`. The native child path remains native even when setup fails. A raw `clone3` trampoline callable from ordinary C# is **not** a safe process-launch API.

The launcher is an audited state machine, not a single “race-free syscall”:

1. **Prepare:** Validate/pin or copy argv, environment, paths, FD actions and policy into native-owned storage. Set CLOEXEC at FD creation. Prepare the error pipe and any required barrier, cgroup, mount namespace and ruleset. Coordinate signal masks/dispositions without changing live runtime handlers.
2. **Clone:** Use `CLONE_PIDFD`, the flags of the [process lifetime](#process-lifetime), and tested namespace flags; no `CLONE_VM`/`CLONE_VFORK` shortcut. The parent retains managed execution; only native code continues in the child.
3. **Map identities:** If using `CLONE_NEWUSER`, the child waits at the barrier while the authorized parent writes `uid_map`/`gid_map` and the required `setgroups` policy. Drop supplementary groups in a valid order; a denied `setgroups` cannot later clear them. Any mapping failure terminates/reaps the child.[^userns]
4. **Set up:** For a confined child, join the prepared mount namespace with `setns(2)`, which resets both root and working directory. Apply resource limits before dropping privileges.
5. **Remap FDs:** Handle source/target cycles and reserved descriptors. Close everything except granted slots, stdio and setup channels; one indiscriminate `close_range` would close the grants too. Mark only intended inherited slots non-CLOEXEC.
6. **Confine and exec:** Drop groups, credentials and capabilities in the tested order. Enter the working directory with the final credentials. Ensure `no_new_privs`, apply Landlock, reset child signals and apply seccomp. `execveat` the approved ELF, never a shell script. Report stage + errno on setup failure and exit natively.
7. **Complete:** Error-pipe closure is not app readiness: observe pidfd/exit status and what the program says over its own connection. Kill on cancellation or timeout; release every temporary FD.

Prefer distinct host UIDs plus mount/IPC/network isolation for the first profile. User namespaces are optional after the handshake is tested. A child created with `CLONE_NEWPID` becomes its namespace's PID 1 and needs signal/reaping semantics; do not enable it for ordinary apps without a reaper design.

### Process Lifetime

`ComponentSupervisor` and `IsolatedBuildWorker` start every process (Stage 2, services, apps, build workers) with three `clone3` flags of Linux 7.1, and fail with a clear error on an older kernel:[^autokill]

| Flag | Effect |
| :--- | :--- |
| `CLONE_PIDFD_AUTOKILL` | The kernel sends `SIGKILL` to the process when the last reference to the pidfd returned by `clone3` is closed, thus also when the supervisor crashes. A pidfd from `pidfd_open` neither causes nor delays the kill. `ComponentLaunchSpec.OutlivesParent` leaves this flag out, for the [log service](02-boot-and-self-hosting.md#log-service) only |
| `CLONE_AUTOREAP` | The kernel reaps the process, which `CLONE_PIDFD_AUTOKILL` requires. It sends no `SIGCHLD`, leaves no zombie, and `waitid` never returns it |
| `CLONE_NNP` | `no_new_privs` is set from the start, including for Stage 2 |

- **Exit status:** `PidFd.WaitForExit` waits for `POLLHUP` on the pidfd, which tells that the kernel reaped the process, and reads the status with `PIDFD_GET_INFO`. The status stays readable as long as the pidfd is open.
- **Ownership:** The supervisor holds the only lasting reference to the pidfd: it is `CLOEXEC`, and Melody neither duplicates nor sends it. A process spawned at the same time holds a copy until its `execveat`. Disposing or finalizing `SupervisedProcess` closes the pidfd once its leases end, so keep the handle referenced.
- **Stopping:** After `SIGKILL`, a supervisor waits at most three seconds, because a process stuck in the kernel cannot end. It is an error when the end of a build worker or a formatter is not confirmed, so nothing uses a disk or an output that is still being written.
- **Descendants:** The kill reaches the threads of the process, not the processes it started. Those stay in the cgroup of the component, which its supervisor kills. When Stage 2 ends, PID 1 kills every cgroup beneath `/sys/fs/cgroup/melody`, waits at most three seconds for all of them together, and removes them. Then it waits up to two seconds until the processes beneath `/sys/fs/cgroup/melody-last` have ended by themselves, and kills those that have not. It logs a failure and restarts Stage 2 anyway.
- **`PR_SET_PDEATHSIG` is not used:** it follows the thread that spawned the child, and the .NET thread pool retires its threads.

`XenoAtom.Melody.Linux` leaves these flags to the caller; without them, a child is a normal one that its parent reaps with `PidFd.WaitId`.

### Core Dumps

While the [crash service](02-boot-and-self-hosting.md#crash-reports) is ready, System has `@@/run/melody-crash/coredump.sock` in `/proc/sys/kernel/core_pattern`. For each crash, the kernel then connects to that `AF_UNIX` socket itself:[^coredump]

1. The kernel sends a `coredump_req` with the modes it supports. The crashed process waits for the answer.
2. The service checks the peer and sends a `coredump_ack`: `COREDUMP_KERNEL` to receive the dump, with `COREDUMP_WAIT`, or `COREDUMP_REJECT` to refuse it.
3. The kernel sends a four-byte mark. After a successful acknowledgment requesting a dump, the kernel writes the ELF core. The service reads only the headers and the notes, writes its report, then closes the connection.

- **Path:** The kernel resolves it from the root of PID 1 with its own credentials and follows no symlink. The mount namespace, network namespace and Landlock rules of the crashed process do not apply, so a component that cannot see the socket is reported too. The kernel accepts the setting only from the mount namespace of PID 1.
- **Peer check:** `SO_PEERCRED` and `SO_PEERPIDFD` identify the same process. The service requires `PIDFD_COREDUMPED` from `PIDFD_GET_INFO`. It keeps the generation and `/proc/<pid>` data only if that pidfd still identifies the same PID after the reads. Otherwise the component is unknown.
- **`RLIMIT_CORE`** has no effect in this mode. It limits a dump that the kernel writes into a file, and with 0 there is no file. So each component has a limit of 16 MiB.
- **Lifetime:** With `COREDUMP_WAIT`, the process stays until the service has closed the connection. A parent that crashes keeps its children until then, so the service can receive the crash of System, which has started it. `SIGKILL` and `cgroup.kill` interrupt a dump. `SIGTERM` does not, so a stop first waits its whole grace period.
- **Losses:** The listener requests a backlog of 16. The kernel connects without blocking; if the queue is full or nothing listens, the process ends without a dump. While a connection waits and nobody accepts it, its process hangs.
- **Files:** The kernel looks for the path of a file in the mount namespace of the crashed process, unlike the path of the socket. So a confined component leaves none.
- **PID 1 is not dumpable** (`PR_SET_DUMPABLE`): it would wait for itself instead of ending with a kernel panic. `execve` resets this for its children.

## Runtime Coexistence

| Area | Rule |
| :--- | :--- |
| Threads/heap | CoreCLR/NativeAOT and libc own threading, TLS and allocator state. No raw thread clone, `brk`, or managed work in a post-clone child |
| Signals | Do not hard-code a “safe” SIGUSR list or replace runtime handlers. Use supported .NET lifecycle hooks; `signalfd` needs a process-wide masking plan established before runtime threads |
| Credentials/namespaces | Never mutate these with raw per-thread syscalls in a running managed service. Use the pre-exec launcher; NativeAOT `Main` is not guaranteed single-threaded |
| Clock/random | Prefer BCL `Stopwatch`/`TimeProvider` and `RandomNumberGenerator`; do not promise they use a particular vDSO path. Early bootstrap may need direct kernel readiness/probing |
| Seccomp | Profile the actual CLR/libc/driver syscall set. The “modern” public API does not mean the runtime avoids older syscalls |

## UAPI Surface

| Namespace     | Initial Surface                                  |
| :------------ | :----------------------------------------------- |
| `.FileSystem` | `openat2`, `statx`, `getdents64`, `renameat2`, `unlinkat`, `fchmod`/`fchown`/`fchmodat`/`fchmodat2`/`fchownat` (with `AT_SYMLINK_NOFOLLOW`), modern mount API, `mount_setattr`, sync primitives |
| `.IO`         | Ordinary I/O, `ppoll`, `epoll_pwait2`, `eventfd`, timers, `memfd`, seals, mappings, `io_uring` |
| `.Process`    | Native spawn, pidfd signaling/polling, `PIDFD_GET_INFO`, `waitid`, coredump socket protocol, limits, child setup, shutdown |
| `.Security`   | Landlock, seccomp, Linux credential/capability setup; distinct from Melody capabilities |
| `.Net`        | Unix sockets/ancillary FDs, peer credentials and pidfd, rtnetlink (cards, addresses, routes and their events), network namespaces and TCP sockets on the loopback device, uevents; bounded multipart parsing and resynchronization |
| `.Devices`    | Typed/versioned DRM, evdev, dma-buf/fence and module-loading ioctls; no generic unchecked struct casts |

Use `openat2` resolution flags in the caller's policy; the Linux layer must not invent authority. Exclude legacy convenience APIs where a better interface exists, not necessary kernel functionality.

### C# API Shape (Illustrative)

```csharp
namespace XenoAtom.Melody.Linux;

public readonly record struct LinuxError(int Code);
public readonly struct LinuxResult<T> { public bool IsSuccess { get; } public T Value { get; } public LinuxError Error { get; } public T ThrowIfError(); }
public sealed class OwnedFd : SafeHandle { public FdLease Borrow(); /* prevents disposal/reuse while leased */ }

// Zero-alloc steady-state open confined beneath a leased directory FD
using var dirLease = appDirFd.Borrow();
LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(dirLease.Fd, "config.json"u8, OpenHow.ReadOnlyBeneath);
```

## `io_uring`: Optional Performance, Explicit Authority

No `liburing` dependency is required to map SQ/CQ rings, but correctness is a substantial component:

- Probe features/opcodes; support queue saturation, CQ overflow, partial submission, cancellation races and shutdown. Acquire/release ordering must work on arm64, not just x64.
- Keep registered buffers pinned/native and FD leases alive until **terminal completion**, including cancellation completion races. A `Span<T>` cannot outlive a call; arbitrary `Memory<T>` is not inherently pinned.
- Charge rings, registered buffers, pending operations and locked memory to component quotas. Benchmark against the simpler epoll path before enabling polling threads.
- Seccomp sees `io_uring` syscalls, not each SQE as its equivalent syscall. Untrusted apps use brokered I/O, with `io_uring_*` denied and no inherited ring FD. Linux 7.0 added BPF filters on ring operations and restrictions that a task's new rings inherit; a later direct profile can build on them, but Melody does not use them yet.[^uring]

## Verification

Windows/macOS can build managed code and the shim and run codec/layout tests, but cannot validate Linux semantics. Run native ABI comparison and integration suites in Linux/QEMU on both architectures and both libc substrates. Cover spawn failure cleanup, inheritance, concurrent FD disposal, sandbox denial, async cancellation, and kernel-feature absence. Record skipped host-only tests distinctly.

Many of these tests need root, a cgroup to write to and Linux 7.1 or later. The [boot tests](06-build-qemu-and-mcp.md#boot-tests) run them in a disposable VM with the x86_64 kernel of Melody, on every host with QEMU. To run them on another machine that can be thrown away, set `MELODY_TEST_CGROUP_ROOT=/sys/fs/cgroup`.

[^autokill]: [`CLONE_AUTOREAP`, `CLONE_NNP` and `CLONE_PIDFD_AUTOKILL`](https://lwn.net/Articles/1059673/); [checks in `kernel/fork.c`](https://github.com/torvalds/linux/blob/v7.3/kernel/fork.c).
[^coredump]: [`core_pattern` in the sysctl documentation](https://docs.kernel.org/7.3/admin-guide/sysctl/kernel.html#core-pattern), [`include/uapi/linux/coredump.h`](https://github.com/torvalds/linux/blob/v7.3/include/uapi/linux/coredump.h) and [`fs/coredump.c`](https://github.com/torvalds/linux/blob/v7.3/fs/coredump.c).
[^userns]: [Linux user namespace mapping and synchronization rules](https://man7.org/linux/man-pages/man7/user_namespaces.7.html).
[^uring]: [`io_uring_register` restrictions](https://man7.org/linux/man-pages/man2/io_uring_register.2.html), [seccomp filter scope](https://docs.kernel.org/7.3/userspace-api/seccomp_filter.html), and [task-level `io_uring` restrictions](https://lwn.net/Articles/1054225/).
