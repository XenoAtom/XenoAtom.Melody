# XenoAtom.Melody — V1 Architecture & Design

**XenoAtom.Melody** is an experimental, ground-up operating system written in C#/.NET on top of a modern Linux kernel (6.12+). It replaces traditional POSIX userland (`sh`, GNU coreutils, `systemd`, runtime distro package managers) with a capability-oriented, zero-copy, self-hosting managed OS layer.

## Core Design Pillars

- **Ground-up .NET OS, zero legacy userland:** No `/bin/sh`, `cp`, `ls`, `systemd`, or `apk`/`apt` at runtime. Only the Linux kernel, hardware firmware, minimal libc (`musl` or `glibc`), GPU/Vulkan drivers, and `.NET` live beneath Melody.
- **Libc-agnostic OS layer:** `XenoAtom.Linux` speaks Linux kernel UAPI directly via a tiny freestanding native shim (`-nostdlib`). Switching the build-time substrate between `musl` (Alpine) and `glibc` (Arch/Void) changes only the image builder, never C# OS code.
- **Self-hosting from source:** The OS image ships its own C# source (`/melody/src`), offline trusted NuGet cache, and `.NET` SDK. On first boot (or local edits), a minimal NativeAOT PID 1 bootstrapper builds the OS into a versioned generation with automatic rollback.
- **Capability-based security:** No ambient `root` authority for services or apps. Resources are explicit kernel file descriptors (`openat2`, `pidfd`, `memfd`, `dma-buf`) routed over `SCM_RIGHTS` and confined with Landlock ABI v6, `seccomp`, namespaces, and cgroups v2.
- **Zero-copy, low-allocation performance:** `io_uring`, shared `memfd` ring buffers, `dma-buf` GPU surfaces, `Span<T>`/`Memory<T>`, `XenoAtom.Allocators`, `XenoAtom.Collections`, and `XenoAtom.Logging`.
- **Trusted supply chain:** Runtime OS assemblies depend strictly on .NET BCL and first-party `XenoAtom.*` (`xoofx`) libraries. Native substrate artifacts are SHA256-pinned from official sources.
- **Agent-first QEMU/MCP dev loop:** Pure C#/.NET build tooling (`dotnet build`), fast QEMU direct-kernel boot with Vulkan (`virtio-gpu` Lavapipe/Venus), and an MCP server over QMP + serial + `virtio-serial`.

## High-Level System Overview

```mermaid
flowchart TB
    subgraph HW["Hardware or QEMU VM"]
        CPU["CPU / NVMe / Input / VirtIO"]
        GPU["GPU: AMD RADV, Intel ANV, NVK, VirtIO-GPU"]
    end

    subgraph KERNEL["Linux Kernel 6.12+"]
        KAPI["Modern UAPI: io_uring, openat2, pidfd, memfd, Landlock v6, DRM/KMS, Netlink"]
    end

    subgraph SUB["Minimal Native Substrate (Offline Build-Time Feed)"]
        LIBC["libc (musl or glibc) + libgcc_s + libstdc++"]
        NATIVE["Mesa Vulkan / libdrm / libgbm / ICU / OpenSSL"]
        DOTNET[".NET 11 CoreCLR + SDK"]
    end

    subgraph BOOT["Stage 1: PID 1 (NativeAOT)"]
        INIT["XenoAtom.Melody.Bootstrap (/init): Mount, Self-Build, Supervise, Rollback"]
    end

    subgraph OS["Stage 2: Managed OS Core (CoreCLR JIT)"]
        LINUX["XenoAtom.Linux + libxenoatom_linux.so (-nostdlib)"]
        MELODY["XenoAtom.Melody: Capabilities, Zero-Copy IPC, Devices, DRM/Vulkan, Storage, Net"]
        SYS["XenoAtom.Melody.System: Broker, Supervisor, Compositor, Dev Shell, Guest Agent"]
    end

    HW --> KERNEL --> SUB
    SUB --> BOOT
    BOOT -->|"Spawns & supervises (pidfd)"| OS
    LINUX --> MELODY --> SYS
```

## V1 Scope & Non-Goals

| In Scope (V1) | Out of Scope (V1) |
| :--- | :--- |
| Full boot in QEMU (Windows, macOS, Linux) and UEFI/FAT32 disk images | POSIX shell compatibility (`sh`, coreutils) or Linux distro CLI emulation |
| NativeAOT PID 1 bootstrapper with offline first-boot `dotnet build` + rollback | Full desktop environment, web browser, or Wayland/X11 compatibility layer |
| `XenoAtom.Linux` modern UAPI + freestanding syscall/spawn shim | Proprietary NVIDIA host driver support (handled later if switching to `glibc`) |
| DRM/KMS + Vulkan scanout (Lavapipe + hardware/Venus) + `evdev` input | Audio stack (PipeWire), Bluetooth, Wi-Fi management UI, printing |
| Working `.NET 11` SDK/runtime inside the OS (build & run C#/Vulkan apps) | Multi-user accounts, remote app store, or legacy Linux container runtime |
| Capability broker, Landlock v6 sandboxing, and zero-copy IPC prototype | Dual-libc maintenance (one active build-time feed at a time) |
| `XenoAtom.Qmp` + `XenoAtom.Qmp.McpServer` for agent-driven iteration | Bare-metal hardware certification matrix beyond standard x86_64/arm64 |

## Document Map

1. [01 — System Architecture & Layers](01-architecture.md) — Stack layers, `musl`/`glibc` substrate decoupling, solution layout, namespaces, and dependency trust policy.
2. [02 — Boot Sequence & Self-Hosting](02-boot-and-self-hosting.md) — Stage 1 NativeAOT PID 1, Stage 2 CoreCLR OS Core, offline self-build, generations, rollback, and filesystem layout.
3. [03 — Modern Linux Kernel API (`XenoAtom.Linux`)](03-linux-uapi.md) — Freestanding native shim (`libxenoatom_linux.so`), modern Linux 6.12+ syscall surface, CoreCLR safety rules, and zero-alloc C# design.
4. [04 — Capabilities, Security & Zero-Copy IPC](04-capabilities-and-security.md) — Capability model, kernel enforcement (Landlock v6, `openat2`, `pidfd`, `seccomp`), component manifests, and `memfd` ring-buffer IPC.
5. [05 — V1 Graphics (DRM/Vulkan) & .NET Runtime](05-graphics-and-runtime.md) — Direct DRM/KMS + Vulkan scanout (hardware/Venus and Lavapipe), `XenoAtom.Graphics`, input, CoreCLR sharing, and performance rules.
6. [06 — Build System, QEMU & MCP Dev Loop](06-build-qemu-and-mcp.md) — Pure C# image builder (`XenoAtom.UnixTools`, `LTRData.DiscUtils`), zero-prereq cross-compilation, QEMU profiles, `XenoAtom.Qmp`, MCP server, and V1 milestones.
7. [07 — Open Questions & Recommendations](07-open-questions.md) — Explicit architectural decisions pending review, each with a concrete recommendation.
