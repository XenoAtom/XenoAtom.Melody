# 01 — System Architecture & Layers

## Ownership and Dependencies

```mermaid
flowchart BT
    K["Prebuilt Linux 7.3 kernel + matching modules / firmware"]
    N["Native substrate: libc, .NET support libs, Vulkan / Mesa / DRM"]
    L["XenoAtom.Melody.Linux + freestanding syscall / spawn shim"]
    I["XenoAtom.Interop: native graphics APIs"]
    M["XenoAtom.Melody: capabilities, IPC, runtime, devices"]
    G["XenoAtom.Melody.Graphics: DRM/KMS, composition"]
    B["Melody.Bootstrap: permanent NativeAOT PID 1"]
    S["Melody.System: CoreCLR service manager"]
    V["Services, one confined process each (log, crash, devices, storage, network, time, input)"]
    D["melody.display, a service too"]
    A["Apps, one confined process each (melody.dashboard, melody.demo, melody.settings-page)"]
    K --> L --> M --> S
    K --> N --> I --> G --> D
    L --> G
    N --> B
    L --> B
    N --> S
    B -->|"Spawn / supervise"| S
    S -->|"Start, connect, watch"| V
    S -->|"Start, connect, watch"| D
    S -->|"Start, connect, watch"| A
    V -->|"Events"| D
    A <-->|"Images and events"| D
```

- **APIs do not enforce security:** Confinement must hold when apps bypass Melody and call BCL/native APIs.
- **Bootstrap stays small:** Boot, reaping, activation and supervision of Stage 2 (it talks with System over a [link](02-boot-and-self-hosting.md#link-between-pid-1-and-stage-2) of short texts, without JSON), the choice of the [setup or rescue mode](02-boot-and-self-hosting.md#setup-and-rescue-mode) and a console for the case that nothing else runs, the [trial of an update](02-boot-and-self-hosting.md#a-copy-on-trial) and the hardware watchdog. No graphics or embedded CoreCLR in PID 1. Crashes, disks, the drivers that the start does not need, and the build on the machine belong to System and its services.
- **System is trusted, its services are not:** System only [starts, connects and watches](../02-services/02-service-manager.md) them. Each service and each app is a process with a user and a sandbox of its own. The [display and the input](../02-services/06-display-and-input.md) are services too, so a fault of a graphics driver does not reach System.
- **Kernel UAPI is not libc ABI:** Use per-architecture kernel layouts, not POSIX/libc-private structs. The CLR/BCL still use libc.
- **Graphics bindings are separate:** Local Vulkan and DRM bindings have no `XenoAtom.Interop.musl` dependency; native libraries still need matching libc/architecture.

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

## Implemented Projects

All projects in `src/XenoAtom.Melody.slnx` target `net11.0` with `<IsAotCompatible>true</IsAotCompatible>` on libraries and zero warnings (`-warnaserror`). `XenoAtom.Melody.Linux` does not depend on the rest of Melody.

| Project / Area | Responsibility |
| :--- | :--- |
| `src/native/xenoatom_melody_linux` | Freestanding (`-nostdlib`, zero `DT_NEEDED`) C/assembly syscall & safe-spawn shim (`libxenoatom_melody_linux.so`) for `x86_64` and `aarch64`; compiled incrementally by `XenoAtom.Melody.Linux.csproj` on Linux and cross-compiled via cached Zig in `XenoAtom.Melody.Builder` |
| `XenoAtom.Melody.Linux` / `.Tests` | Linux UAPI with runtime feature probing, owned FDs (`OwnedFd`), safe spawn, `io_uring`, Landlock, seccomp, netlink, DRM/evdev bindings, ABI and Linux integration tests |
| `XenoAtom.Melody.Linux.CodeGen` / `.Tests` | Spec-driven generator & drift verifier (`src/XenoAtom.Melody.Linux.CodeGen/Specs/syscall_64.tbl`, `syscall_generic.tbl`, `uapi-spec.json` pinned to Linux `v7.3`) validating managed and native syscalls, ioctls, and UAPI struct layouts |
| `XenoAtom.Melody` / `.Tests` | Core OS libraries: the start of confined processes, the boot plan with its checks, sealed `memfd` SPSC ring, atomic generation store, [the two copies of the system](02-boot-and-self-hosting.md#two-copies-of-the-system) on a disk, offline build worker, and `DeviceManager` / `ModuleLoader` |
| `XenoAtom.Melody.Services` / `.Tests` | What the author of a service uses: attributes, `ServiceContext`, `MelodyHost`, the event loop, and contracts over `SOCK_SEQPACKET` with `XenoAtom.JsonRpc`. See [Writing a Service](../02-services/01-writing-a-service.md). `samples/Clock` is an example. |
| `XenoAtom.Melody.Sdk` / `.Tests` | MSBuild SDK of a service: the settings, the references, the task that writes `service.json` from the compiled assembly, the two targets with which `dotnet run` finds the machines and starts `melody run`, and what [`dotnet pack`](../02-services/01-writing-a-service.md#7-as-a-package) puts into the package of a service. `samples/Clock` uses it. |
| `XenoAtom.Melody.Contracts` | The contracts of System and of the services that every Melody has, such as `IServices` and `ILog` |
| `XenoAtom.Melody.Image` | What the image contains: the list of its services, its targets, and what each service can get at most, as attributes. `BootPlanBuilder` in `XenoAtom.Melody` checks them and makes `boot-plan.json` and `policy.json`. |
| `XenoAtom.Melody.Image.Development` | The image for the work on Melody. It adds `melody.devlink`, which a release must not have, and is marked with `[DevelopmentImage]`. |
| `XenoAtom.Melody.DevlinkService` | The service `melody.devlink`: lets the paired PCs in, with TLS 1.3 and the keys of both sides. It passes the messages of each contract on, stores files, connects the PC with the process of a service, and gives pictures of the screen. |
| `XenoAtom.Melody.Remote` / `.Tests` | The PC side: `MelodyDevice` calls the contracts of a machine and sends files to it. It also has the key of the PC and the machines that it knows. The builder pairs the VM of `dev` with it. The tests run it against `melody.devlink`. |
| `XenoAtom.Melody.Tool` | The [command `melody`](../02-services/04-from-the-pc.md): the actions of `XenoAtom.Melody.Remote` for a person, as text, for a script, with `--json`, and for an agent, with `melody mcp`: an MCP server on the standard input and output, whose answers have the same data, marked as data of the machine. It starts a virtual machine again without the builder, with the command that started it the last time. |
| `XenoAtom.Melody.TestImage`, `.ProbeService`, `.FailingService`, `.SampleNetworkService`, `.VaultService` | The image of the [boot tests](06-build-qemu-and-mcp.md#boot-tests) and its services, which do on request what a bad service does. The vault is the only service with a [password](../02-services/09-settings.md#passwords). No image of Melody contains them |
| `XenoAtom.Melody.Services.Testing` | `TestMachine`: runs a service in a normal test, on Windows too, with the real host and event loop and the connections in memory |
| `XenoAtom.Melody.Surfaces` / `.Tests` | What an [app on the screen](../02-services/01-writing-a-service.md#apps-on-the-screen) uses: its surface and events, and the swapchains for the CPU and for `XenoAtom.Graphics` |
| `XenoAtom.Melody.DemoApp` / `.Tests` | The app `melody.demo`: a cube, as the example of an app that draws with the GPU |
| `XenoAtom.Melody.Dashboard` / `.Tests` | The app `melody.dashboard`: the services, the last messages, the PCs that are connected, and buttons that start the demo and the settings page |
| `XenoAtom.Melody.SettingsApp` / `.Tests` | The app `melody.settings-page`: [the settings on the machine itself](../02-services/09-settings.md#the-settings-page), and the questions that only a person can answer. The `SettingsPage` of `XenoAtom.Melody.Builder` is something else: it writes the page of the docs with all settings. |
| `XenoAtom.Melody.Services.Generators` / `.Tests` | Roslyn generator that writes the code that creates a service and connects it with its clients, without reflection, and the analyzers `MEL001` to `MEL012` |
| `XenoAtom.Melody.Bootstrap` / `.Tests` | Permanent Stage 1 NativeAOT PID 1 (`/init`); cross-published directly from Windows, Linux, or macOS via cached Zig + Alpine `musl`/`libgcc` |
| `XenoAtom.Melody.CrashService` / `.Tests` | [Crash service](02-boot-and-self-hosting.md#crash-reports): receives the dumps of all processes from the kernel, and keeps the crash reports |
| `XenoAtom.Melody.LogService` / `.Tests` | The service `melody.log`, the [log service](02-boot-and-self-hosting.md#log-service): stores the messages of all processes with `XenoAtom.Interop.sqlite` and the SQLite library of Alpine |
| `XenoAtom.Melody.NetworkService` / `.Tests` | The service `melody.network`, which [gives the network cards their addresses](../02-services/03-network-and-time.md#the-network), with a DHCP client of its own |
| `XenoAtom.Melody.UpdateService` / `.Tests` | The service `melody.update`, which [checks and installs packages](../02-services/05-packages-and-updates.md): the zip file, the signature of nuget.org, and the sets of installed packages |
| `XenoAtom.Melody.TimeService` / `.Tests` | The service `melody.time`, which [sets the clock from the network](../02-services/03-network-and-time.md#the-time) with SNTP |
| `XenoAtom.Melody.StorageService` / `.Tests` | The service `melody.storage`: knows the disks, and [prepares one for Melody](02-boot-and-self-hosting.md#preparing-a-disk) |
| `XenoAtom.Melody.DevicesService` / `.Tests` | [Devices service](02-boot-and-self-hosting.md#devices-service): loads the drivers of the devices and sets who can open them, with the classes of `XenoAtom.Melody/Devices` |
| `XenoAtom.Melody.DisplayService` / `.Tests` | The service `melody.display`, which [shows the surfaces of all apps](../02-services/06-display-and-input.md#the-display) |
| `XenoAtom.Melody.InputService` / `.Tests` | The service `melody.input`, which [reads all keyboards and pointers](../02-services/06-display-and-input.md#the-input) for the display, and handles the power button |
| `XenoAtom.Melody.Graphics` / `.Tests` | What `melody.display` [builds on](05-graphics-and-runtime.md#from-an-app-to-the-screen): the cards and their modes, the checks of the images, their order, and the ways to the screen |
| `XenoAtom.Melody.System` / `.Tests` | Stage 2, the [service manager](../02-services/02-service-manager.md): starts, connects and watches all services and apps. It also compiles itself on a machine that has an SDK |
| `XenoAtom.Melody.Builder` / `.Tests` | Pure C# CLI (`dev`, `usb`, `build`, `run`, `fetch`, `lock`, `verify-lock`, `build-shim`, `settings-page`, `pack`), SHA-256 cache, Alpine `.apk` extractor, `mkinitfs`-style module planner, ELF64 auditor, Zig cross-builder (`NativeAotCrossBuilder` + `NativeShimBuilder`), CPIO/GPT/FAT32 packers, and cross-host QEMU runner/provisioner |

### Namespace Map

| Assembly | Namespaces |
| :--- | :--- |
| `XenoAtom.Melody.Linux` | Root: errors/FD ownership; `.FileSystem`, `.IO`, `.Process`, `.Security`, `.Net`, `.Devices` |
| `XenoAtom.Melody.Linux.CodeGen` | Root: spec models, syscall `.tbl` parser, C#/C emitters, drift verifier |
| `XenoAtom.Melody` | `.Capabilities`, `.Ipc`, `.Runtime`, `.Devices`, `.Storage`, `.Diagnostics`, `.Services` (also what the image declares, `boot-plan.json` and `policy.json`) |
| `XenoAtom.Melody.Services` | Root: what a service uses; `.Control`: the contracts between System and the process of a service; `.Generated`: for generated code |
| `XenoAtom.Melody.Contracts` | Root: all contracts and their types |
| `XenoAtom.Melody.Surfaces` | Root: everything |
| `XenoAtom.Melody.Graphics` | Root: pixel formats; `.Drm`: cards and modes; `.Surfaces`: images of apps; `.Screens`: ways to the screen |
| Host tools (`Builder`, `Qmp`) | Match assembly names (`XenoAtom.Melody.Builder.{Alpine,Cache,Dev,Disk,Elf,Image,Initramfs,Kernel,Native,Packaging,Qemu,Runtime,Substrate}`) |

Use JSON + source-generated `System.Text.Json` for manifests; no extra configuration parser. There is no library for the network: programs use the sockets of .NET, and `XenoAtom.Melody.Linux.Net` covers Unix sockets, uevents and rtnetlink.

## Dependency and Trust Policy

| Scope | Policy |
| :--- | :--- |
| Managed OS runtime | Microsoft BCL (`Microsoft.NETCore.App`) + layered `XenoAtom.Melody.App` shared framework (`XenoAtom.Melody.Linux`, `XenoAtom.Melody`, `XenoAtom.Melody.Services`, `XenoAtom.Melody.Contracts`, `XenoAtom.JsonRpc`, `XenoAtom.Logging`). The libraries for graphics belong to the services and apps that draw. No unreviewed third-party dependencies |
| Services and apps | Part of a generation, in `services/<id>/`: only their entry `.dll`, `service.json`, `.runtimeconfig.json` (referencing `XenoAtom.Melody.App`), trimmed `.deps.json`, and the libraries that the shared framework does not have. Installing one on a running system has no plan yet |
| Optional guest SDK | Pinned `.NET 11.0.101` Linux musl SDK (optional developer workload for opt-in `melody.mode=selfhost` builds; omitted from standard runtime-only OS images) |
| Native substrate | Pinned Alpine Linux `v3.25` packages (`substrate.lock.json`): `linux-lts` / `linux-virt` `7.3.11-r0`, `musl 1.2.6`, `libgcc`/`libstdc++ 15.2.0`, `icu 78.3`, `openssl 3.5.10`, `sqlite-libs 3.54.1`, `mesa 26.3.2`, `llvm23-libs 23.1.6`, `libdrm 2.4.134`, `vulkan-loader 1.4.360` |
| Host tooling | `XenoAtom.UnixTools` 2.0.0 (`Cpio`, `Erofs`, `Tar`), `LibObjectFile` 2.4.0 (ELF64 inspection), `XenoAtom.CommandLine`, `LTRData.DiscUtils.Core`/`.Fat`, official `ModelContextProtocol.Core` 2.5.0, Zig `0.14.0`; never implicitly copied into OS services |

`substrate.lock.json` records SHA-256/SHA-512 hashes, authenticated HTTPS origins, transitive dependency closures, licenses, and provenance. `SubstrateLockManager.UpdateAsync` re-resolves closures strictly from root packages so obsolete transitive packages are dropped cleanly across Alpine release upgrades.

[^alpine-config]: Alpine's upstream flavor configs: [virtual](https://github.com/alpinelinux/aports/blob/master/main/linux-lts/virt.x86_64.config) and [LTS](https://github.com/alpinelinux/aports/blob/master/main/linux-lts/lts.x86_64.config). These moving references explain the distinction; image builds must use a pinned package revision.
