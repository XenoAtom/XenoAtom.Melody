# 01 — System Architecture & Layers

## Layered Architecture

Melody separates **hardware/kernel**, **replaceable native substrate**, **libc-independent kernel UAPI**, and the **managed C# OS layer** into strict dependency tiers.

```mermaid
flowchart BT
    L0["L0: Linux Kernel 6.12+ (DRM/KMS, io_uring, Landlock v6, Netlink, VirtIO)"]
    L1["L1: Minimal Native Substrate (libc, libgcc_s/libstdc++, Mesa Vulkan, libdrm/gbm, ICU, OpenSSL, CoreCLR/SDK)"]
    L2["L2: XenoAtom.Linux + libxenoatom_linux.so (Freestanding UAPI syscalls & spawn)"]
    L3["L3: Native Interop (XenoAtom.Interop.vulkan, libdrm, libgbm, libshaderc)"]
    L4["L4: XenoAtom.Melody Core OS Libraries (Capabilities, IPC, Storage, Devices, Graphics, Input, Net, Diagnostics)"]
    L5["L5: Executables — Melody.Bootstrap (PID 1 NativeAOT) & Melody.System (PID 2+ CoreCLR Core)"]
    L6["L6: OS Services & Capability-Sandboxed .NET Apps"]

    L0 --> L1
    L0 --> L2
    L1 --> L3
    L2 --> L4
    L3 --> L4
    L4 --> L5
    L5 --> L6
```

### Layer Rules

- **Strict downward dependencies:** Higher layers never bypass `XenoAtom.Melody` to issue raw syscalls unless explicitly privileged.
- **No `libc` structs in C#:** `XenoAtom.Linux` binds exclusively to Linux kernel UAPI (`linux/*.h`) and fixed-width ABI types, never `musl` or `glibc` POSIX structs (`stat`, `dirent`, `termios`, `pthread_mutex_t`).
- **Existing graphics bindings are already libc-agnostic:** `XenoAtom.Interop.vulkan`, `XenoAtom.Interop.libdrm`, and `XenoAtom.Interop.libgbm` depend only on `XenoAtom.Interop.common` and C fixed-width types—not on `XenoAtom.Interop.musl`.

## `musl` vs `glibc` Substrate Decoupling

Melody does **not** maintain two OS variants in parallel. Instead, the upstream Linux distribution acts strictly as an **offline build-time binary feed** that populates the immutable native substrate:

| Aspect | Alpine (`musl`) Feed | Arch / Void (`glibc >= 2.34`) Feed |
| :--- | :--- | :--- |
| **Core libc size** | ~1.0 MB (`libc.musl-*.so.1`) | ~3.2 MB (`ld-linux` + `libc.so.6` + `libm.so.6`) |
| **Package extraction** | `APKINDEX.tar.gz` + `.apk` (HTTP tar.gz) | `core.db`/`extra.db` + `.pkg.tar.zst` (Arch Archive) or `.xbps` (Void) |
| **Allocator tuning** | `mimalloc` preload/override (fixes `mallocng` lock contention for Mesa/LLVM) | Standard `ptmalloc` (or optional `mimalloc`) |
| **GPU drivers** | AMD (`RADV`), Intel (`ANV`), NVIDIA (`NVK`), ARM, Lavapipe, Venus | Same + proprietary NVIDIA / CUDA |
| **Impact on C# OS code** | **None** (`linux-musl-x64/arm64` CoreCLR + identical IL) | **None** (`linux-x64/arm64` CoreCLR + identical IL) |

Because CoreCLR adds ~70 MB and Mesa/firmware add ~150+ MB, the libc disk delta is negligible (<1%). Decoupling lets V1 start on **one** feed (see [07 — Open Questions](07-open-questions.md#q1-initial-build-time-substrate-alpine-musl-vs-archvoid-glibc)) and switch later by changing only the builder manifest.

## Solution & Project Organization

All V1 projects live in a single `.slnx` monorepo with clean, NuGet-ready boundaries so independent libraries (`XenoAtom.Linux`, `XenoAtom.Qmp`) can be published or split later.

```text
src/
├── native/
│   └── xenoatom_linux/                 # Freestanding C/asm syscall & spawn shim (-nostdlib)
├── XenoAtom.Linux/                     # Modern Linux 6.12+ UAPI bindings (no legacy syscalls)
├── XenoAtom.Linux.Tests/               # ABI layout, struct size, and Linux syscall tests
├── XenoAtom.Melody/                    # Core OS library (capabilities, IPC, devices, graphics, runtime)
├── XenoAtom.Melody.Tests/              # Unit tests for capabilities, manifests, IPC, codecs
├── XenoAtom.Melody.Bootstrap/          # Stage 1 PID 1 NativeAOT executable (/init)
├── XenoAtom.Melody.System/             # Stage 2 CoreCLR OS Core (broker, supervisor, compositor, shell)
├── XenoAtom.Qmp/                       # Pure C# QEMU Machine Protocol (QMP) + console client
├── XenoAtom.Qmp.Tests/                 # Protocol framing, parser, and mock-socket tests
├── XenoAtom.Qmp.McpServer/             # MCP server (ModelContextProtocol SDK) for coding agents
└── XenoAtom.Melody.Builder/            # Pure C# OS builder, toolchain cache, image packer, QEMU runner
```

### Target Frameworks & Compilation Modes

| Project | Target | Build Mode | Runs Where |
| :--- | :--- | :--- | :--- |
| `XenoAtom.Linux` | `net11.0` | AOT-compatible library | Inside Melody (NativeAOT & CoreCLR) + Linux hosts |
| `XenoAtom.Melody` | `net11.0` | AOT-compatible library | Inside Melody (CoreCLR; core subset in NativeAOT) |
| `XenoAtom.Melody.Bootstrap` | `net11.0` | **NativeAOT** (`linux-musl-x64`/`linux-x64`/`arm64`) | PID 1 inside Melody |
| `XenoAtom.Melody.System` | `net11.0` | CoreCLR JIT (R2R optional) | PID 2+ inside Melody (self-built on first boot) |
| `XenoAtom.Qmp` | `net11.0` | AOT-compatible library | Dev host (Windows / macOS / Linux) |
| `XenoAtom.Qmp.McpServer` | `net11.0` | Console app (AOT-ready) | Dev host (MCP stdio/HTTP) |
| `XenoAtom.Melody.Builder` | `net11.0` | Console app | Dev host (Windows / macOS / Linux) |

## Namespace Map

Namespaces stay shallow, predictable, and aligned with architectural ownership:

| Assembly | Namespace | Responsibility |
| :--- | :--- | :--- |
| `XenoAtom.Linux` | `XenoAtom.Linux` | `LinuxError`, `LinuxResult<T>`, `Fd`, `OwnedFd`, `BorrowedFd`, raw syscall helpers |
| | `XenoAtom.Linux.FileSystem` | `openat2`, `statx`, `getdents64`, `fsopen`/`fsconfig`/`fsmount`/`move_mount`, `pivot_root` |
| | `XenoAtom.Linux.Io` | `IoUring`, `epoll_pwait2`, `eventfd2`, `timerfd`, `signalfd4`, `memfd_create`, `splice` |
| | `XenoAtom.Linux.Process` | `PidFd`, `SpawnOptions`, `xenolinux_spawn`, `waitid`, `prctl`, `unshare`, `setns`, `reboot` |
| | `XenoAtom.Linux.Security` | `Landlock`, `Seccomp`, `Capabilities` (Linux `capset`), `FileSeals` (`F_SEAL_EXEC`) |
| | `XenoAtom.Linux.Net` | `NetlinkSocket`, `RouteNetlink`, `UeventNetlink`, `UnixSocket` (`SCM_RIGHTS`) |
| | `XenoAtom.Linux.Devices` | `Ioctl`, `DrmIoctl`, `Evdev`, `DmaBuf`, `SyncFile`, `Kmod` (`finit_module`) |
| `XenoAtom.Melody` | `XenoAtom.Melody.Capabilities` | `CapabilityHandle`, `DirectoryCapability`, `ProcessCapability`, `ServiceEndpoint`, `CapabilityManifest` |
| | `XenoAtom.Melody.Ipc` | Zero-copy `SharedRingChannel`, `IpcMessageHeader`, `IpcDispatcher`, `FdPassing` |
| | `XenoAtom.Melody.Runtime` | `ComponentHost`, `ServiceSupervisor`, `GenerationStore`, `BootConfig` |
| | `XenoAtom.Melody.Devices` | `DeviceRegistry`, `UeventWatcher`, `ModuleLoader` |
| | `XenoAtom.Melody.Graphics` | `DrmDevice`, `KmsOutput`, `IDisplaySwapchain`, `GbmVulkanSwapchain`, `LavapipeDrmSwapchain`, `SurfaceBuffer` |
| | `XenoAtom.Melody.Input` | `InputManager`, `EvdevReader`, `KeyEvent`, `PointerEvent` |
| | `XenoAtom.Melody.Diagnostics` | `GuestTelemetryChannel` (`virtio-serial`), structured log sink, crash dump writer |
| `XenoAtom.Qmp` | `XenoAtom.Qmp` | `QmpClient`, `QmpEvent`, `QmpInput`, `QmpScreendump`, `SerialConsoleClient`, `QemuProcess` |
| `XenoAtom.Qmp.McpServer` | `XenoAtom.Qmp.McpServer` | MCP tools (`vm_*`, `guest_*`), session manager, PNG/log adapters |
| `XenoAtom.Melody.Builder` | `XenoAtom.Melody.Builder` | Substrate fetchers (Alpine/Arch/Void), Zig cross-build, CPIO/GPT/FAT32 packers, QEMU launcher |

## Dependency & Supply-Chain Trust Policy

Runtime security strictly separates **OS runtime dependencies** from **host build-time dependencies**.

| Scope | Allowed Packages / Artifacts | Trust Basis |
| :--- | :--- | :--- |
| **OS Runtime (inside Melody)** | .NET 11 BCL, `XenoAtom.Linux`, `XenoAtom.Melody`, `XenoAtom.Interop` (`common`, `vulkan`, `libdrm`, `libgbm`, `libshaderc`), `XenoAtom.Graphics`, `XenoAtom.ShaderCompiler`, `XenoAtom.Allocators`, `XenoAtom.Collections`, `XenoAtom.Logging`, `XenoAtom.CommandLine`, `XenoAtom.Ansi`, `XenoAtom.Terminal`, `XenoAtom.Terminal.UI` | First-party (`xoofx` / `XenoAtom`) and Microsoft BCL only. **Zero third-party managed dependencies at runtime.** |
| **Native Substrate (inside Melody)** | Linux kernel + firmware, `musl`/`glibc`, `libgcc_s`/`libstdc++`, `mimalloc`, Mesa Vulkan/DRM/GBM, ICU, OpenSSL, Microsoft `.NET 11` SDK/Runtime | Official upstream releases, version-locked and SHA256-verified in `substrate.lock.json`. |
| **Host Build & Dev Tooling (never shipped in OS runtime)** | `XenoAtom.UnixTools` (CPIO + in-memory FS), `LTRData.DiscUtils.Core` + `.Fat` (GPT/FAT32), `ModelContextProtocol` (official Microsoft/MCP SDK), Zig toolchain (cross-linker/C compiler), `System.Formats.Tar` + `ZstdSharp.Port` (or native zstd), `MinVer`, `MSTest` | Trusted first-party (`xoofx`), contributed (`LTRData/DiscUtils`), Microsoft/MCP, and SHA256-pinned official tools. |
