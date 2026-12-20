# 01 — System Architecture & Layers

## Ownership and Dependencies

```mermaid
flowchart BT
    K["Prebuilt Linux 6.12+ kernel + matching modules / firmware"]
    N["Native substrate: libc, .NET support libs, Vulkan / Mesa / DRM / GBM"]
    L["XenoAtom.Linux + freestanding syscall / spawn shim"]
    I["XenoAtom.Interop: native graphics APIs"]
    M["XenoAtom.Melody: capabilities, IPC, runtime, devices, graphics"]
    B["Melody.Bootstrap: permanent NativeAOT PID 1"]
    S["Melody.System: CoreCLR broker + initial service host"]
    A["Confined .NET applications"]
    K --> L --> M --> S
    K --> N --> I --> M
    N --> B
    L --> B
    N --> S
    B -->|"Spawn / supervise"| S
    S -->|"Explicit grants"| A
```

- **APIs do not enforce security:** Confinement must hold when apps bypass Melody and call BCL/native APIs.
- **Bootstrap stays small:** Boot, reaping, build/activation supervision, recovery. No graphics or embedded CoreCLR in PID 1.
- **System is initially trusted:** Broker, display and input share a process, not isolation. Split services when contracts stabilize.
- **Kernel UAPI is not libc ABI:** Use per-architecture kernel layouts, not POSIX/libc-private structs. The CLR/BCL still use libc.
- **Graphics bindings are separate:** Local Vulkan/DRM/GBM bindings have no `XenoAtom.Interop.musl` dependency; native libraries still need matching libc/architecture.

## Replaceable Native Substrate

V1 extracts **prebuilt distro packages**, not a distro installation. No install scripts or runtime package manager/`modprobe`/`systemd`. Kernel/module compilation is post-V1.

| Choice | What Changes | Constraint |
| :--- | :--- | :--- |
| Alpine (`musl`) | SDK/runtime `linux-musl-x64` or `linux-musl-arm64`; matching `/init`, loader, Mesa and support libraries | Qualify the exact package branch, architecture, and GPU stack |
| Arch/Void (`glibc`) | SDK/runtime `linux-x64` or `linux-arm64`; matching `/init` and native closure | Feed/architecture availability differs; Arch's primary feed is not an arm64 guarantee |
| Kernel flavor | Kernel image, entire matching module tree, firmware selection, boot metadata | Independent of libc; never mix module releases or flavors |

Keep one primary feed and an alternate-libc compatibility job. APIs/IL stay portable; native assets, paths and integration results must be requalified. Never mix libc families in one process.

### Distro Kernel Contract

- Prefer Alpine `linux-lts` for wider hardware coverage; permit `linux-virt` for a verified VM profile. A smaller virtual kernel is **not** evidence that DRM is absent or that physical GPU drivers are present; inspect the pinned flavor's config and module inventory.[^alpine-config]
- Lock kernel, architecture, release, modules, firmware, config and provenance together. Test updates explicitly.
- Verify initramfs decompression, boot/storage/input drivers, DRM/KMS, namespaces, cgroups v2, seccomp, and Landlock. EROFS and `io_uring` are probed, not assumed.
- If compiled-in Landlock is inactive, qualify an `lsm=` boot setting preserving the other required LSMs. Missing facilities require another **prebuilt** flavor/feed, not a custom rebuild or silent downgrade. See [boot probes](02-boot-and-self-hosting.md#kernel-and-early-system-contract).

## Proposed Projects

Extend the existing `.slnx` as milestones need projects; all target `net11.0`. Linux/QMP stay independent of Melody.

| Project / Area | Responsibility |
| :--- | :--- |
| `src/native/xenoatom_linux` | Freestanding C/assembly shim; stable versioned ABI; separately built |
| `XenoAtom.Linux` / `.Tests` | Linux UAPI, owned FDs, spawn, ABI tests and Linux integration tests |
| `XenoAtom.Melody` / `.Tests` | Core libraries; policy, protocol and generation tests |
| `XenoAtom.Melody.Bootstrap` | NativeAOT PID 1; IL build on any host, native publish in a qualified Linux environment |
| `XenoAtom.Melody.System` | CoreCLR executable; initial broker/display/dev UI host |
| `XenoAtom.Qmp` / `.Tests` | QMP framing, negotiation, commands, events; no Melody guest protocol |
| `XenoAtom.Qmp.McpServer` | Host MCP adapter; stdio first; AOT only after SDK compatibility is tested |
| `XenoAtom.Melody.Builder` | Host orchestration, archives/images, QEMU process, serial and Melody guest channel |

Do not put `QemuProcess`, source sync, or Melody telemetry in the protocol-only `XenoAtom.Qmp` library.

### Namespace Map

| Assembly          | Namespaces                                       |
| :---------------- | :----------------------------------------------- |
| `XenoAtom.Linux`  | Root: errors/FD ownership; `.FileSystem`, `.IO`, `.Process`, `.Security`, `.Net`, `.Devices` |
| `XenoAtom.Melody` | `.Capabilities`, `.Ipc`, `.Runtime`, `.Devices`, `.Graphics`, `.Input`, `.Diagnostics` |
| Host tools        | Match assembly names; keep image building, VM lifecycle, and transport adapters internal until reuse is proven |

Use JSON + source-generated `System.Text.Json` for manifests; no extra configuration parser. Defer `XenoAtom.Melody.Net` until external networking exists (`XenoAtom.Linux.Net` already covers Unix sockets, uevents, and loopback rtnetlink).

## Dependency and Trust Policy

| Scope | Policy |
| :--- | :--- |
| Managed OS runtime | Microsoft BCL and reviewed `xoofx`/`XenoAtom.*` code only; audit the **transitive runtime graph**, not package names |
| Guest build environment | Pinned official SDK, required targeting packs, approved build tasks/generators and first-party sources; run under a separate unprivileged build identity |
| Native substrate | Exact approved binaries and licenses: kernel/firmware, libc/loader, CLR support libraries, Vulkan loader/ICDs, Mesa, libdrm/GBM and selected shader compiler |
| Host tooling | `XenoAtom.UnixTools`, `LTRData.DiscUtils.Core`/`.Fat`, official `ModelContextProtocol`, test/versioning tools, approved compression/toolchain packages; never implicitly copied into OS services |

Select XenoAtom graphics, shader, collection, logging, CLI and terminal libraries as needed. Local `XenoAtom.ShaderCompiler.csproj` references `Silk.NET.Shaderc.Native`; replace that implicit native input with the approved substrate artifact. Graphics also needs a DRM adapter ([05](05-graphics-and-runtime.md)).

`substrate.lock.json` records hashes, authenticated origin, dependencies, licenses and build provenance. Hashes alone do not establish trust. Audit outputs and archive paths; downloaded code and guest build tasks are executable supply-chain inputs.

[^alpine-config]: Alpine's upstream flavor configs: [virtual](https://github.com/alpinelinux/aports/blob/master/main/linux-lts/virt.x86_64.config) and [LTS](https://github.com/alpinelinux/aports/blob/master/main/linux-lts/lts.x86_64.config). These moving references explain the distinction; image builds must use a pinned package revision.
