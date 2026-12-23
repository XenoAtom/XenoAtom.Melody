# Melody — V1 Architecture & Design

**Melody** is an experimental C#/.NET 11 OS on a prebuilt Linux 7.3 kernel. `XenoAtom.Melody` is the project/library name. The V1 architecture documented here is implemented across the 19-project solution (`XenoAtom.Linux`, `XenoAtom.Linux.CodeGen`, `XenoAtom.Melody`, `XenoAtom.Melody.Bootstrap`, `XenoAtom.Melody.Graphics`, `XenoAtom.Melody.System`, `XenoAtom.Melody.DemoApp`, `XenoAtom.Melody.Builder`, `XenoAtom.Qmp`, `XenoAtom.Qmp.McpServer`, and their 9 test suites), passes CI on `ubuntu-latest`, and is verified live on Alpine Linux `v3.25` (`7.3.10-0-lts`, `Mesa 26.3.2`, `LLVM 23.1.6`, `Vulkan 1.4.360`) under QEMU 11.2.0 (`Lavapipe/DRM` 1280×720 scanout, plug-and-play coldplug + QMP hotplug, Melody Installer GPT + ext4, layered `XenoAtom.Melody.App` shared framework, and confined `DemoApp` execution). Remaining open gates and future enhancements are tracked in [07](07-open-questions.md).

## Design Contract

- **No traditional userland:** No `/bin/sh`, coreutils, `systemd`, or runtime distro package manager. Native dependencies are limited to the pinned kernel/firmware, .NET runtime support libraries, pinned disk formatters (`mke2fs`/`mkfs.fat`), and graphics stack.
- **Prebuilt kernel only:** V1 extracts a distribution's kernel, matching modules, and firmware. It does **not** compile or customize the kernel or modules.
- **Replaceable libc:** Keep C# OS code independent of `musl`/`glibc`. Changing substrate still requires matching native artifacts, runtime RIDs, and integration tests.
- **Prebuilt OS runtime + layered shared framework:** Ship prebuilt, verified managed OS assemblies (`/melody/bin/gen-<id>/`) and the layered `.NET 11` shared framework (`/usr/dotnet/shared/XenoAtom.Melody.App/<version>/` on top of `Microsoft.NETCore.App`) straight in the OS image — no boot-time OS compilation or mandatory `.NET SDK` on first boot. Distributed user apps live under `/melody/apps/<id>/` with `.runtimeconfig.json`, trimmed `.deps.json`, and `melody-app.json`, reusing the OS runtime and Melody assemblies with zero duplication. (Opt-in `melody.mode=selfhost` with an optional `.NET SDK` remains supported for developer/self-hosting builds.)
- **Explicit authority:** Brokered services, FD grants, and kernel confinement; privileged boot/broker code remains part of the trusted computing base.
- **Measured performance:** Allocation-free steady-state paths and zero-copy where ownership permits it. Use bounded copies at untrusted boundaries and for software scanout.
- **Agent-first development:** C# tooling orchestrates verified downloads and QEMU. No manually installed native toolchain; first use needs network or an imported cache.

```mermaid
flowchart TB
    FEED["Pinned distro kernel, modules, firmware and native libraries"]
    RT["Pinned .NET 11 Runtime + XenoAtom.Melody.App shared framework"]
    BOOT["NativeAOT /init: boot, installer, generation supervision, recovery"]
    CORE["Melody.System: broker, services, display, input (/melody/bin/gen-id)"]
    APPS["Confined framework-dependent .NET apps (/melody/apps/id)"]
    HOST["C# Builder + QMP/MCP on dev host"]
    FEED --> BOOT
    RT --> CORE
    RT --> APPS
    BOOT --> CORE --> APPS
    HOST -->|"QEMU / serial / dev channel"| BOOT
    HOST <-->|"Screenshots, input, telemetry"| CORE
```

## V1 Scope

| Required | Deferred / Not Promised |
| :--- | :--- |
| QEMU boot on Windows, macOS, Linux; x64 and arm64 profiles | Custom kernel/module builds; broad bare-metal certification |
| NativeAOT PID 1; prebuilt OS generations with atomic activation, rollback, and recovery | Mandatory boot-time OS source compilation (now optional `melody.mode=selfhost`) |
| Layered `XenoAtom.Melody.App` shared framework over `.NET 11`; framework-dependent `/melody/apps/<id>/` apps | Global third-party app store / remote package registry |
| DRM/KMS + Vulkan + keyboard/pointer; software baseline + HW/Venus zero-copy scanout | Universal host-GPU acceleration on Windows/macOS; full desktop/Wayland/X11 |
| Capability broker, enforced sandbox, bounded IPC; measured shared-memory prototype | Claims of complete Linux object-capability isolation or revocable raw FDs |
| Standalone UEFI disk boot (x64 verified; full ARM64 guest pending) | Secure Boot chain, automatic kernel updates, proprietary GPU support |
| Ethernet with DHCP, the time of the network, and offline operation; QMP/MCP development tools | Wi-Fi, VPN, firewall, audio, Bluetooth |

Kernel version alone is insufficient. The selected distro artifact must pass the feature checks in [02](02-boot-and-self-hosting.md). Unresolved delivery gates are tracked in [07](07-open-questions.md); they cannot be hidden behind fallback claims.

## Document Map

1. [Architecture & layers](01-architecture.md) — Ownership, native substrate, projects, namespaces, trust.
2. [Boot, filesystem layout & self-hosting](02-boot-and-self-hosting.md) — Kernel probes, PnP modules, [mounted filesystem layout](02-boot-and-self-hosting.md#filesystem-and-persistence), persistence, rollback, and optional self-hosting.
3. [Linux UAPI](03-linux-uapi.md) — ABI, native spawn boundary, FD lifetime, asynchronous I/O.
4. [Capabilities & security](04-capabilities-and-security.md) — Broker policy, confinement, IPC contracts.
5. [Graphics & runtime](05-graphics-and-runtime.md) — Software/hardware presentation, input, .NET requirements.
6. [Build, QEMU & MCP](06-build-qemu-and-mcp.md) — Tool acquisition, image construction, host profiles, acceptance gates.
7. [Open questions](07-open-questions.md) — Decisions and concrete recommendations.
