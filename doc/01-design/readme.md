# Melody — V1 Architecture & Design

**Melody** is an experimental C#/.NET 11 OS on Linux 6.12+. `XenoAtom.Melody` is the project/library name. The V1 architecture documented here is implemented across the 19-project solution (`XenoAtom.Linux`, `XenoAtom.Linux.CodeGen`, `XenoAtom.Melody`, `XenoAtom.Melody.Bootstrap`, `XenoAtom.Melody.Graphics`, `XenoAtom.Melody.System`, `XenoAtom.Melody.DemoApp`, `XenoAtom.Melody.Builder`, `XenoAtom.Qmp`, `XenoAtom.Qmp.McpServer`, and their 9 test suites), passes CI on `ubuntu-latest`, and is verified live on Alpine Linux `v3.25` (`7.3.10-0-lts`, `Mesa 26.3.2`, `LLVM 23.1.6`, `Vulkan 1.4.360`) under QEMU 11.0.0 (`Lavapipe/DRM` 1280×720 scanout, plug-and-play coldplug + QMP hotplug, offline self-hosting cold/warm boot, and confined `DemoApp` execution). Remaining open gates and future enhancements are tracked in [07](07-open-questions.md).

## Design Contract

- **No traditional userland:** No `/bin/sh`, coreutils, `systemd`, or runtime distro package manager. Native dependencies are limited to the pinned kernel/firmware, .NET support libraries, and graphics stack.
- **Prebuilt kernel only:** V1 extracts a distribution's kernel, matching modules, and firmware. It does **not** compile or customize the kernel or modules.
- **Replaceable libc:** Keep C# OS code independent of `musl`/`glibc`. Changing substrate still requires matching native artifacts, runtime RIDs, and integration tests.
- **Self-hosting:** Ship all OS/first-party library C# sources, a complete offline build closure, and the SDK. An immutable NativeAOT seed builds the managed OS before its first launch.
- **Explicit authority:** Brokered services, FD grants, and kernel confinement; privileged boot/broker code remains part of the trusted computing base.
- **Measured performance:** Allocation-free steady-state paths and zero-copy where ownership permits it. Use bounded copies at untrusted boundaries and for software scanout.
- **Agent-first development:** C# tooling orchestrates verified downloads and QEMU. No manually installed native toolchain; first use needs network or an imported cache.

```mermaid
flowchart TB
    FEED["Pinned distro kernel, modules, firmware and native libraries"]
    SDK["Pinned .NET 11 SDK / runtime"]
    BOOT["NativeAOT /init: boot, build supervision, recovery"]
    BUILD["Isolated offline managed build"]
    CORE["Melody.System: broker, services, display, input"]
    APPS["Confined .NET apps"]
    HOST["C# Builder + QMP/MCP on dev host"]
    FEED --> BOOT
    SDK --> BUILD
    BOOT --> BUILD --> CORE --> APPS
    HOST -->|"QEMU / serial / dev channel"| BOOT
    HOST <-->|"Screenshots, input, telemetry"| CORE
```

## V1 Scope

| Required | Deferred / Not Promised |
| :--- | :--- |
| QEMU boot on Windows, macOS, Linux; x64 and arm64 profiles | Custom kernel/module builds; broad bare-metal certification |
| NativeAOT PID 1; offline source build; durable generations and recovery | Rebuilding the immutable native seed in the first-boot managed build |
| DRM/KMS + Vulkan + keyboard/pointer; software rendering baseline | Universal host-GPU acceleration on Windows/macOS; full desktop/Wayland/X11 |
| Working SDK: build/run supported C# projects without a shell | Arbitrary MSBuild projects, native workloads, POSIX CLI compatibility |
| Capability broker, enforced sandbox, bounded IPC; measured shared-memory prototype | Claims of complete Linux object-capability isolation or revocable raw FDs |
| Standalone UEFI disk boot, after storage/loader gates are resolved | Secure Boot chain, automatic kernel updates, proprietary GPU support |
| Loopback and offline operation; QMP/MCP development tools | DHCP/DNS management, external networking, Wi-Fi, audio, Bluetooth |

Kernel version alone is insufficient. The selected distro artifact must pass the feature checks in [02](02-boot-and-self-hosting.md). Unresolved delivery gates are tracked in [07](07-open-questions.md); they cannot be hidden behind fallback claims.

## Document Map

1. [Architecture & layers](01-architecture.md) — Ownership, native substrate, projects, namespaces, trust.
2. [Boot & self-hosting](02-boot-and-self-hosting.md) — Kernel probes, offline build, persistence, rollback.
3. [Linux UAPI](03-linux-uapi.md) — ABI, native spawn boundary, FD lifetime, asynchronous I/O.
4. [Capabilities & security](04-capabilities-and-security.md) — Broker policy, confinement, IPC contracts.
5. [Graphics & runtime](05-graphics-and-runtime.md) — Software/hardware presentation, input, .NET requirements.
6. [Build, QEMU & MCP](06-build-qemu-and-mcp.md) — Tool acquisition, image construction, host profiles, acceptance gates.
7. [Open questions](07-open-questions.md) — Decisions and concrete recommendations.
