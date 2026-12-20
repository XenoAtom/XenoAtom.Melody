# 04 — Capabilities, Security & Zero-Copy IPC

Melody adopts a **capability-based security model** inspired by **Fuchsia/Zircon**, **Redox OS**, and **Talos Linux**, enforced directly by modern **Linux 6.12+ kernel primitives**—with zero interactive shell and zero ambient `root` authority for services or apps.

## Capability Model on Linux 6.12+

In Melody, a process starts with **zero ambient access** to the filesystem, devices, network, or other processes. Authority comes strictly from **explicit capabilities** minted by the Melody Capability Broker (`Melody.System`) and delivered as inherited FDs (at spawn) or via `SCM_RIGHTS` (at runtime).

| Melody Capability | Linux Kernel Backing Primitive | Enforced Guarantee |
| :--- | :--- | :--- |
| **`DirectoryCapability`** | Directory `O_PATH` / `O_DIRECTORY` FD + `openat2(RESOLVE_BENEATH \| RESOLVE_NO_SYMLINKS \| RESOLVE_NO_XDEV)` + Landlock FS rule | Process can access only the granted subtree; path traversal (`../`) and symlink escapes are blocked by the kernel. |
| **`ProcessCapability`** | `pidfd` (`CLONE_PIDFD`) | Unforgeable, race-free handle to monitor (`epoll`/`io_uring`), wait (`waitid`), or signal (`pidfd_send_signal`) one specific process. |
| **`MemoryCapability`** | `memfd_create(MFD_NOEXEC_SEAL)` + `F_SEAL_SHRINK \| F_SEAL_GROW \| F_SEAL_SEAL` | Shared zero-copy memory buffer guaranteed non-executable and non-truncatable (prevents `SIGBUS` attacks across IPC peers). |
| **`GpuSurfaceCapability`** | `dma-buf` FD + `sync_file` fence FD | Zero-copy GPU buffer sharing between app, compositor, and DRM/KMS without granting access to `/dev/dri/card0`. |
| **`ServiceEndpoint`** | Pre-connected `AF_UNIX` `SOCK_SEQPACKET` FD | Typed IPC channel to a specific service; no global socket directory discovery needed. |
| **`DeviceCapability`** | Pre-opened device FD (`/dev/dri/renderD128`, `/dev/input/event*`) + Landlock ABI v5 `IOCTL_DEV` | Only the Display or Input service receives raw device FDs; apps never see `/dev`. |
| **`NetCapability`** | Dedicated network namespace or Landlock TCP port rules | Network-disabled components receive an empty `CLONE_NEWNET` namespace (zero sockets out). |

### Defense-in-Depth Kernel Confinement (At Spawn)

Every service and application launched via `xenolinux_spawn` receives a tight confinement stack before `execveat`:

```mermaid
flowchart LR
    M["Component Manifest (TOML)"] --> B["Melody Capability Broker"]
    B --> S["xenolinux_spawn (native shim)"]
    S --> NS["1. Namespaces: mount, PID, IPC, optional empty net"]
    NS --> FD["2. FD Whitelist: dup3 granted caps + close_range all others"]
    FD --> PR["3. PR_SET_NO_NEW_PRIVS + drop Linux caps + cgroup v2 limits"]
    PR --> LL["4. Landlock ABI v6: FS + device ioctl + TCP + abstract socket & signal scoping"]
    LL --> SC["5. Optional seccomp-bpf syscall filter"]
    SC --> EX["6. execveat -> Sandboxed .NET Component"]
```

- **Landlock ABI v6 (`LANDLOCK_SCOPE_ABSTRACT_UNIX_SOCKET | LANDLOCK_SCOPE_SIGNAL`):** Prevents sandboxed components from connecting to host/parent abstract sockets or sending signals outside their own domain—even if sharing a UID.
- **No `setuid` binaries, no `/bin/sh`, no SSH daemon:** System administration occurs strictly through typed, capability-gated OS APIs (the Talos model).

## Component Manifests

Each OS service and app declares its exact required and exposed capabilities in a small declarative manifest (e.g., `component.toml`), verified by the Broker before spawn:

```toml
[component]
id = "melody.compositor"
entry = "XenoAtom.Melody.Compositor.dll"
runtime = "coreclr"

[capabilities.use]
devices = ["drm:primary", "input:evdev"]
directories = [
  { name = "shaders", path = "/melody/bin/current/shaders", rights = "read" }
]
services = ["melody.diagnostics.telemetry"]

[capabilities.expose]
services = ["melody.graphics.compositor"]

[isolation]
network = "none"
landlock = "strict"
memory_max_mb = 512
```

## Zero-Copy Typed IPC (`XenoAtom.Melody.Ipc`)

Classic Unix text pipes (`stdout` parsing) and byte-copying sockets create serialization and GC overhead. Melody uses a **dual-plane zero-copy IPC channel**:

```mermaid
flowchart LR
    subgraph A["Producer Component"]
        WA["Write struct / Span directly into shared ring"]
    end

    subgraph SHM["Kernel Shared Objects (Zero-Copy)"]
        RING["Sealed memfd Ring Buffer (SPSC lock-free head/tail)"]
        EVT["eventfd (wakeup) / io_uring poll"]
        CTRL["AF_UNIX SOCK_SEQPACKET (control + SCM_RIGHTS FDs)"]
    end

    subgraph B["Consumer Component"]
        RB["Read ReadOnlySpan directly from ring (zero alloc)"]
    end

    WA -->|"Atomic release store"| RING
    RING -->|"Atomic acquire load"| RB
    A <-->|"Rare wake when idle"| EVT <--> B
    A <-->|"Handle/FD transfer (dma-buf, memfd, pidfd)"| CTRL <--> B
```

### IPC Design Rules

- **Control plane (`SOCK_SEQPACKET`):** Used for connection setup, capability attenuation, and passing kernel FDs via `SCM_RIGHTS` (`dma-buf`, `memfd`, `pidfd`, sub-endpoints).
- **Data plane (sealed `memfd` SPSC lock-free ring):** Two lock-free single-producer/single-consumer rings (TX + RX) mapped in both processes via `mmap` over `MFD_NOEXEC_SEAL` + `F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_SEAL` memory.
- **Adaptive wakeup:** Spin briefly on atomic tail/head when active; fall back to `eventfd` waited inside `io_uring` when idle—zero syscalls under steady load.
- **Blittable binary framing:** Messages use fixed 16-byte headers (`MessageType`, `Flags`, `PayloadLength`, `CorrelationId`) followed by `unmanaged` structs or length-prefixed UTF-8 spans. Zero reflection, zero JSON on hot paths, zero per-message heap allocation.
- **Security against malicious peers:** Rings are sealed against shrinking (`F_SEAL_SHRINK`) so a hostile peer cannot trigger `SIGBUS`. Consumers always read header fields into local stack variables once (preventing TOCTOU double-fetch bugs) and validate bounds strictly.

## Security & Trust Boundaries

| Boundary | Enforcement Mechanism |
| :--- | :--- |
| **Supply Chain (Runtime)** | Only .NET BCL + `XenoAtom.*` (`xoofx`) managed assemblies; offline `/melody/packages` verified by SHA256 lockfile. |
| **Supply Chain (Substrate)** | Upstream kernel, firmware, libc, Mesa, and `.NET` SDK pinned by exact version + SHA256 in `substrate.lock.json`. |
| **PID 1 ↔ PID 2** | NativeAOT PID 1 holds minimal boot/supervision logic only; PID 2 crashes cannot panic the kernel and auto-rollback. |
| **OS Core ↔ Apps** | Process isolation + Landlock ABI v6 + namespaces + capability FDs + sealed `memfd` IPC. |
| **W^X Memory** | All IPC `memfd` buffers use `MFD_NOEXEC_SEAL`. CoreCLR JIT uses dual-mapped `W^X` (`DOTNET_EnableWriteXorExecute=1`); NativeAOT processes disallow JIT completely. |
