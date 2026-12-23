# 07 — Open Questions & Gate Status

Tracks V1 architecture decisions, what has been **resolved and implemented**, and which delivery gates remain **open**.

**Fixed:** The OS is **Melody**. No traditional runtime userland. Use **prebuilt distro kernel + matching modules + firmware**; no kernel/module compilation. Ship prebuilt managed OS assemblies and the layered `XenoAtom.Melody.App` `.NET 11` shared framework directly in the OS image (no mandatory boot-time OS compilation; self-hosting is opt-in via `melody.mode=selfhost`).

## Delivery Gates at a Glance

| Gate | Topic | Status | Current Implementation / Remaining Work |
| :--- | :--- | :--- | :--- |
| **[Q1](#q1-initial-feed-and-kernel-flavor)** | Primary substrate & kernel | **Implemented** | Alpine Linux `v3.25` (`musl 1.2.6`, `linux-lts` / `linux-virt` `7.3.10-r0`, `Mesa 26.3.2`, `Vulkan 1.4.360`) pinned in `substrate.lock.json` for `x86_64` & `aarch64`; alternate `glibc` smoke test deferred |
| **[Q2](#q2-prebuilt-os-shared-framework-and-optional-self-hosting)** | Prebuilt OS, shared framework & apps | **Implemented** | Production split boot (~8 MiB `initramfs.cpio.zst` + pure-C# demand-paged `melody-os.erofs`, the read-only root after early boot) starts PID 1 in `< 1 s` and boots prebuilt OS assemblies to `DemoApp PASS` in **~3.5 s** using content-addressed `/usr/dotnet/shared/XenoAtom.Melody.App/0.1.0-g<hash8>` over `Microsoft.NETCore.App`, SHA-256 verified via `generation-manifest.json`, all started from the read-only image; distributed apps (`/melody/apps/<id>/`) ship `.dll` + `.runtimeconfig.json` + trimmed `.deps.json` + `melody-app.json` with zero OS DLL duplication; opt-in `melody.mode=selfhost` remains available |
| **[Q3](#q3-nativeaot-seed-on-windowsmacos)** | NativeAOT `/init` on Win/Linux/macOS | **Implemented** | `NativeAotCrossBuilder` cross-builds dynamic musl PIE `/init` directly from Windows, Linux, or macOS using cached Zig `0.14.0` + Alpine `musl`/`libgcc` APKs (zero WSL/Docker); verified live on Windows & Linux |
| **[Q4](#q4-pid-1-and-stage-2-hosting)** | PID 1 & Stage 2 hosting | **Implemented** | Permanent NativeAOT PID 1 (`XenoAtom.Melody.Bootstrap`) supervises Stage 2 CoreCLR (`XenoAtom.Melody.System`), reaps orphans, manages atomic generations and starts the [rescue mode](02-boot-and-self-hosting.md#setup-and-rescue-mode) |
| **[Q5](#q5-persistent-storage-with-a-managed-builder)** | Durable V1 filesystem | **Implemented** | Pure-C# GPT partitioning (`GptDiskFormatter`, `BlockDeviceDiscovery`, `LinuxBlockDevice` ioctls) + pinned Alpine `v3.25` `mke2fs` (`e2fsprogs`) & `mkfs.fat` (`dosfstools`) started by the service [`melody.storage`](02-boot-and-self-hosting.md#preparing-a-disk) without a shell; `melody.install=<disk>` or `auto` chooses the disk, and `melody-builder dev --persistent` creates one |
| **[Q6](#q6-prebuilt-modules-and-discovery)** | Prebuilt modules & PnP | **Implemented** | `InitramfsFeatureCatalog` + `KernelModulePlanner` pack compressed `.ko.*` + filtered `modules.{dep,alias,softdep,builtin,order}`; `DeviceManager`, in PID 1 and then in the [devices service](02-boot-and-self-hosting.md#devices-service), performs coldplug + live `NETLINK_KOBJECT_UEVENT` hotplug and least-privilege `/dev` policy; `ModuleLoader` tries `MODULE_INIT_COMPRESSED_FILE` with pooled `memfd` `.ko.gz` fallback |
| **[Q7](#q7-graphics-scope-and-host-acceleration)** | Graphics & GPU acceleration | **Implemented** | Full HW + Venus + SW graphics stack: `GbmVulkanSwapchain` (zero-copy `dma-buf` + `IN_FENCE_FD` or fence-synchronized fallback + automatic linear modifier fallback for complex CCS/DCC GPUs + `virtio-gpu` dirty-FB flush), `DmaBufSurfaceImporter` (V1b client `dma-buf`), `LavapipeDrmSwapchain` baseline, Alpine `v3.25` `mesa-dri-gallium` + `mesa-vulkan-{virtio,intel,ati,nouveau,panfrost,freedreno,broadcom,swrast}`, `drm-hw` (`i915`/`xe`/`amdgpu`/`nouveau`/ARM64) + pinned `gpu-firmware` (`--hw-gpu`), and QEMU `--gpu sw\|venus\|auto` with host capability probing |
| **[Q8](#q8-project-boundaries)** | Project boundaries | **Implemented** | Monorepo `src/XenoAtom.Melody.slnx`; `XenoAtom.Linux` (+ `CodeGen`) and `XenoAtom.Qmp` remain independent of Melody |
| **[Q9](#q9-qemu-acquisition)** | QEMU acquisition | **Implemented** | `QemuProvisioner` locates existing QEMU or auto-installs via `winget` (Windows), `brew` (macOS), or `apt-get`/`apk`/`dnf`/`pacman` (Linux); `MELODY_QEMU_PATH` and `--qemu` supported |
| **[Q10](#q10-sandbox-baseline-and-io_uring)** | Sandbox baseline & `io_uring` | **Implemented** | A mount namespace with only the granted files, Landlock ABI v10+ (verified ABI v11 on Linux `7.3.10`), seccomp, `no_new_privs`, `rlimits`, FD allowlist, and denied app `io_uring` verified live with `DemoApp`; user/PID namespaces remain optional |
| **[Q11](#q11-offline-sdk-and-trust-closure)** | Offline SDK & trust closure | **Implemented** | `GuestSourcePacker` + `IsolatedBuildWorker` run shell-free offline restore/build with local `.nupkg` feed, `MinVerSkip`, ICU for Stage 2/SDK, invariant globalization for `/init`, and zero `Silk.NET.Shaderc.Native` |
| **[Q12](#q12-standalone-uefi-boot)** | Standalone UEFI disk boot | **Implemented** | Freestanding UEFI chainloader (`src/native/melody_boot/melody_boot.c`, ~24 KiB `BOOTX64.EFI`/`BOOTAA64.EFI` built with pinned Zig `0.14.0` and audited via `LibObjectFile.PE`), single-disk GPT (`MelodyEFI` FAT32 + `MelodyOS-A` and `MelodyOS-B` EROFS + optional `MelodyData` ext4) with UEFI 2.10 Protective MBR, automatic Stage 1 GPT/EROFS partition discovery, first-boot ext4 formatting of `MelodyData` by `melody.storage`, `QemuFirmwareLocator`, and `melody-builder dev --uefi` verified live under blank-NVRAM OVMF (cold + warm reboot to `DemoApp PASS`) |
| **[Q13](#q13-ipc-complexity-and-revocation)** | IPC & shared rings | **Implemented** | Bounded `SOCK_SEQPACKET` + `SCM_RIGHTS` (`SeqPacketChannel`) plus sealed `memfd` SPSC ring (`SharedRingChannel`) with `ArrayPool<byte>.Shared` pooling and full teardown on peer death |
| **[Q14](#q14-network-time-and-diagnostics)** | Network, time, diagnostics | **Implemented** | [Address and clock from the network](../02-services/03-network-and-time.md), [network card of a VM](06-build-qemu-and-mcp.md#network-of-a-vm), `virtio-rng` entropy check, monotonic deadlines, bounded serial logs, and the access from the PC with the command `melody` |

---

## Q1. Initial Feed and Kernel Flavor

- **Status:** Implemented (`x86_64` verified live; `aarch64` locked; alternate `glibc` smoke test deferred).
- **Implementation:** Pinned Alpine Linux `v3.25` (`substrate.lock.json`) with stock `musl 1.2.6`, `linux-lts` (default) and `linux-virt` `7.3.10-r0`, `Mesa 26.3.2`, `LLVM 23.1.6`, and `Vulkan Loader 1.4.360` for `x86_64` and `aarch64`. `SubstrateLockManager.UpdateAsync` re-resolves transitive closures from root packages cleanly across Alpine branch upgrades.

## Q2. Prebuilt OS, Shared Framework, and Optional Self-Hosting

- **Status:** Implemented.
- **Decision & Implementation:** Compiling the entire OS on first boot is unnecessary overhead for standard images. Melody now ships **prebuilt OS runtime assemblies** directly (no source tree or `.NET SDK` required at boot; `MelodyBootMode.Standard` and `Dev` default to `Prebuilt = true`):
  - **Shared framework (`MelodySharedFrameworkPacker`):** `/usr/dotnet/shared/XenoAtom.Melody.App/0.1.0-g<hash8>/` provides the Melody OS assemblies (`XenoAtom.Melody`, `XenoAtom.Melody.Graphics`, `XenoAtom.Linux`, `XenoAtom.Interop.*`, `XenoAtom.Collections`, `XenoAtom.Allocators`) layered on `Microsoft.NETCore.App` via standard `.NET` `hostfxr` `.runtimeconfig.json` and `.deps.json`. Each content-addressed OS generation (`gen-<prefix>-<hash8>`) pins `rollForward: "Disable"`, and carries `generation-manifest.json` verified at boot by `GenerationStore.ValidateStagedTree`. [A generation belongs to its image](02-boot-and-self-hosting.md#generations-and-recovery) and starts with the framework of that image; `/melody/shared/XenoAtom.Melody.App/` only has the frameworks of generations that were added to a running image.
  - **Distributed apps (`/melody/apps/<id>/`):** User apps (such as `melody.demo`) ship only their entry `.dll`, `.runtimeconfig.json` (targeting `XenoAtom.Melody.App`), trimmed `.deps.json` (retaining app-private dependencies and `runtimeTargets`), and `melody-app.json` (`MelodyAppManifest`, enforced authoritatively by `DemoAppLauncher`). `MelodySharedFrameworkPacker` verifies SHA-256 parity before stripping any shared DLL so version conflicts fail deterministically at pack time. The [file view](04-capabilities-and-security.md#component-file-view) of an app contains `/usr/dotnet`, `/melody/shared` and its own `/melody/apps/<id>/` directory, read-only — never `/melody/bin/`.
  - **Optional self-hosting:** Opt-in `melody.mode=selfhost` (with an optional `.NET SDK`, `/melody/src`, and `/melody/packages`) lets Stage 2 [compile itself on the machine](02-boot-and-self-hosting.md#optional-offline-self-hosting-contract-melodymodeselfhost).

## Q3. NativeAOT Seed on Windows/macOS

- **Status:** Implemented (Windows, Linux, and macOS).
- **Implementation:** `NativeAotCrossBuilder` extracts `ld-musl-<arch>.so.1` and `libgcc_s.so.1` from the cached Alpine `.apk` files and compiles a host-native Zig linker wrapper (`melody-zig-cc-<arch>`), cross-publishing a ~5.5 MiB dynamically linked musl PIE `/init` directly from Windows, Linux, or macOS without WSL or Docker. Verified end-to-end on both Windows and Linux hosts.
- **Remaining:** Live `aarch64` cross-link + QEMU boot test; optional Linux-CI pinned release seed artifacts.

## Q4. PID 1 and Stage 2 Hosting

- **Status:** Implemented.
- **Implementation:** Permanent NativeAOT PID 1 (`XenoAtom.Melody.Bootstrap`) mounts virtual filesystems, loads the drivers of the disk, launches Stage 2 CoreCLR (`XenoAtom.Melody.System`), watches it over a [link](02-boot-and-self-hosting.md#link-between-pid-1-and-stage-2), confirms boot records durably, reaps all orphans, and starts the [rescue mode](02-boot-and-self-hosting.md#setup-and-rescue-mode) or opens its own console on failure. Stage 2 is the only process that it starts and watches. The [log](02-boot-and-self-hosting.md#log-service), the [crashes](02-boot-and-self-hosting.md#crash-reports), the [devices](02-boot-and-self-hosting.md#devices-service), the [disks](02-boot-and-self-hosting.md#preparing-a-disk) and the [build on the machine](02-boot-and-self-hosting.md#optional-offline-self-hosting-contract-melodymodeselfhost) belong to Stage 2 and its services.

## Q5. Persistent Storage with a Managed Builder

- **Status:** Implemented.
- **Implementation:** The service [`melody.storage`](02-boot-and-self-hosting.md#preparing-a-disk) prepares the disk at the first start, in the [setup mode](02-boot-and-self-hosting.md#setup-and-rescue-mode) and without a shell:
  - **Partitioning in pure C#:** `GptDiskFormatter` writes a UEFI 2.10 GPT layout (Protective MBR + Primary/Backup GPT headers with IEEE CRC32, 1 MiB alignment, Partition 1 `MelodyEFI` FAT32 ESP + Partition 2 `MelodyData` Linux Filesystem Data) and inspects disks (`Blank`/`Gpt`/`Mbr`/`RawData` + `HasMelodyLayout`). `BlockDeviceDiscovery` enumerates candidate disks from `/sys/block` and `LinuxBlockDevice` exposes `BLKGETSIZE64`, `BLKSSZGET`, `BLKFLSBUF`, and `BLKRRPART`.
  - **Formatting via pinned native commands (zero `/bin/sh`):** `substrate.lock.json` pins Alpine `v3.25` `e2fsprogs` (`/sbin/mke2fs`, `/sbin/e2fsck`, `/etc/mke2fs.conf`) and `dosfstools` (`/sbin/mkfs.fat`, `/sbin/fsck.fat`) plus their minimal shared libraries (`libblkid`, `libuuid`, `libcom_err`, `e2fsprogs-libs`, `libeconf`). The service may start only these two programs, `mkfs.fat` and `mke2fs`, preserving Linux's canonical ext4 formatter instead of reimplementing ext4 in C#.
  - **Safety & UX:** Direct-boot `melody.install=auto` requires one writable target distinct from the raw OS device. Overwriting foreign data requires a named whole disk plus `melody.install_force=1`, or `EraseExisting` of the contract `IStorage`. Standalone disks use the separate [Q12](#q12-standalone-uefi-boot) data-only path.
  - **Dev workflow:** `melody-builder dev --persistent` (or `--disk <path> --disk-size <MiB>`) attaches a sparse disk via `virtio-blk` and passes `melody.install=auto` alongside the raw EROFS drive.

## Q6. Prebuilt Modules and Discovery

- **Status:** Implemented.
- **Implementation:** Declarative `mkinitfs`-style feature profiles (`InitramfsFeatureCatalog`) + `KernelModulePlanner` pack compressed `.ko.*` payloads verbatim with filtered `modules.{dep,alias,softdep,builtin,order}`. `DeviceManager`, in PID 1 until Stage 2 starts and then in the [devices service](02-boot-and-self-hosting.md#devices-service), subscribes to `NETLINK_KOBJECT_UEVENT`, runs multi-wave coldplug + runtime hotplug via `KernelModuleDatabase` `MODALIAS` matching, and enforces symlink-safe least-privilege `/dev` rules (`DeviceNodeRules`/`DeviceNodePolicyApplier`). `ModuleLoader` uses `MODULE_INIT_COMPRESSED_FILE` with a pooled `ArrayPool<byte>.Shared` sealed-`memfd` fallback when the kernel omits `CONFIG_MODULE_DECOMPRESS`.

## Q7. Graphics Scope and Host Acceleration

- **Status:** Implemented.
- **Implementation:**
  - **Swapchain & zero-copy scanout (`XenoAtom.Melody.Graphics`):** `DisplaySwapchainFactory` probes hardware/Venus zero-copy `GbmVulkanSwapchain` (strict `IN_FENCE_FD`/`SYNC_FD` first, then render-fence-synchronized GBM fallback if a driver lacks explicit fences, plus automatic `DRM_FORMAT_MOD_LINEAR` retry when complex CCS/DCC modifiers fail single-BO import or `TEST_ONLY`, and `virtio-gpu` dirty-FB flushing) before falling back cleanly to `LavapipeDrmSwapchain` (`1280×720`). `DmaBufSurfaceImporter` provides audited zero-copy V1b `dma-buf` client surface import, and `DisplaySwapchainFactory.ProbeHardwareCapabilities()` exposes discovered DRM nodes and Vulkan physical devices.
  - **Drivers & firmware (`substrate.lock.json` + `InitramfsFeatureCatalog`):** Base Alpine `v3.25` rootfs pins `mesa-gbm`, `mesa-dri-gallium` (GBM DRI backend), `mesa-vulkan-virtio` (Mesa Venus), `mesa-vulkan-intel` (ANV), `mesa-vulkan-ati` (RADV), `mesa-vulkan-nouveau` (NVK), `mesa-vulkan-swrast` (Lavapipe), and on `aarch64` `mesa-vulkan-{panfrost,freedreno,broadcom}`. Passing `--hw-gpu` on `melody-builder dev` / `build` enables the expanded `drm-hw` kernel module feature (`i915`, `xe`, `amdgpu`, `nouveau`, and ARM64 SoC DRM drivers) and extracts the pinned `optionalPackages["gpu-firmware"]` blobs (`linux-firmware-{i915,xe,amdgpu,nvidia}`) into `/lib/firmware/`.
  - **QEMU GPU profiles (`QemuProfileBuilder`):** `--gpu sw|venus|auto` configures `virtio-gpu-pci` (portable baseline) or Linux `virtio-gpu-gl-pci,blob=on,venus=on,hostmem=256M` with `memory-backend-memfd` shared RAM and GL display (`egl-headless,gl=on` / `gtk,gl=on`), guarded by `ProbeVenusHostSupport` (reporting clearly when non-Linux hosts lack POSIX `virglrenderer` render-server support).

## Q8. Project Boundaries

- **Status:** Implemented.
- **Implementation:** Monorepo (`src/XenoAtom.Melody.slnx`) with independent `XenoAtom.Linux` (+ `XenoAtom.Linux.CodeGen`), `XenoAtom.Qmp`, `XenoAtom.Melody`, `XenoAtom.Melody.Graphics`, `XenoAtom.Melody.Bootstrap`, `XenoAtom.Melody.System`, `XenoAtom.Melody.DemoApp`, and `XenoAtom.Melody.Builder`.

## Q9. QEMU Acquisition

- **Status:** Implemented.
- **Implementation:** `QemuProvisioner` locates existing QEMU (`MELODY_QEMU_PATH`, `PATH`, standard Windows/macOS/Linux locations) or installs via `winget`, `brew`, `apt-get`, `apk`, `dnf`, or `pacman` during `melody-builder dev`. `QemuProfileBuilder.DetectHostAccelerationAvailable` probes `/dev/kvm` on Linux for automatic KVM→TCG fallback.

## Q10. Sandbox Baseline and `io_uring`

- **Status:** Implemented.
- **Implementation:** Strict confinement via `xenolinux_spawn` (own mount namespace, Landlock ABI v10+, seccomp, `no_new_privs`, `rlimits`, private data, explicit FD allowlist, app `io_uring` denied) verified live with `XenoAtom.Melody.DemoApp`. User/PID namespaces remain optional future work.

## Q11. Offline SDK and Trust Closure

- **Status:** Implemented.
- **Implementation:** `GuestSourcePacker` + `IsolatedBuildWorker` build the managed OS graph offline without a shell, Git, or network (`MinVerSkip=true`, `-m:1`, `NUGET_CERT_REVOCATION_MODE=offline`). Full ICU is included for Stage 2/SDK while `/init` uses invariant globalization. `XenoAtom.Melody.Graphics` uses `XenoAtom.Interop.*` with zero `Silk.NET.Shaderc.Native` dependency.

## Q12. Standalone UEFI Boot

- **Status:** x64 OVMF verified through `DemoApp PASS` on first and subsequent launches with a fresh variable store each time. ARM64 AAVMF/TCG verified through the pinned Alpine Linux EFI stub to a minimal test `/init`; the full ARM64 Melody guest remains an acceptance gate.
- **Loader:** `NativeUefiBootBuilder` cross-compiles `src/native/melody_boot/melody_boot.c` with pinned Zig and audits both PE32+ targets. The loader exposes the initramfs through Linux's `EFI_LOAD_FILE2_PROTOCOL` (`LINUX_EFI_INITRD_MEDIA_GUID`) and starts the EFI stub using `LoadImage` and `StartImage`.
- **Configuration:** `boot.cfg` of a copy and `machine.cfg` are ASCII without a BOM (maximum 16 KiB). Use one `key=value` per line, LF or CRLF, and optional whole-line `#` comments. The final newline is optional. `boot.cfg` has `kernel` and `initrd` as absolute ESP paths (up to 255 characters) and a printable `cmdline` ([limits](02-boot-and-self-hosting.md#which-copy-starts)). `machine.cfg` has only `cmdline`. Empty, duplicate or unknown settings, invalid paths and oversized inputs fail rather than being truncated.
- **Choice and fallback:** The disk has [two copies of the system](02-boot-and-self-hosting.md#two-copies-of-the-system). When one cannot be started, or its EFI stub returns, the loader starts the other one. After the kernel took control, only a reset brings the other copy back, and the [hardware watchdog](02-boot-and-self-hosting.md#hangs) does one when the kernel or PID 1 hangs.
- **Updates:** Each one [writes the copy that does not run](02-boot-and-self-hosting.md#writing-the-other-copy) and tries it once. An update never replaces the loader, because it is the only part without a second copy.
- **Storage and firmware:** See the [standalone disk workflow](06-build-qemu-and-mcp.md#storage-and-uefi) for GPT discovery, data-only initialization, firmware pairing and disk reuse.

## Q13. IPC Complexity and Revocation

- **Status:** Implemented.
- **Implementation:** Bounded `SOCK_SEQPACKET` + `SCM_RIGHTS` (`SeqPacketChannel`, rejecting `MSG_TRUNC`/`MSG_CTRUNC` and closing all FDs on rejection) plus sealed `memfd` SPSC ring (`SharedRingChannel`) with `ArrayPool<byte>.Shared` buffer pooling and clean peer-death teardown.

## Q14. Network, Time and Diagnostics

- **Status:** Implemented.
- **Implementation:** Two services [give the network cards an address and set the clock](../02-services/03-network-and-time.md), with DHCP and SNTP. A [network card in QEMU](06-build-qemu-and-mcp.md#network-of-a-vm), `virtio-rng` entropy readiness, monotonic deadlines, and bounded serial console streaming. The command `melody` and its MCP server show the services, the messages and the crashes of a machine over its [network](06-build-qemu-and-mcp.md#the-vm-of-dev-and-the-command-melody). PID 1 and Stage 2 [log](02-boot-and-self-hosting.md#logs) with `XenoAtom.Logging`, a [service](02-boot-and-self-hosting.md#log-service) stores the messages in SQLite, another one keeps a [report of each crash](02-boot-and-self-hosting.md#crash-reports), and the cause of a kernel panic [survives the restart](02-boot-and-self-hosting.md#failures-of-pid-1) on UEFI machines. Wi-Fi, a firewall, signed time (NTS) and the name servers that a router names for IPv6 are not there yet.
