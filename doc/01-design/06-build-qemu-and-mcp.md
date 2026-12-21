# 06 — Build, QEMU & MCP Dev Loop

Only the selected .NET SDK is preinstalled. C# tooling acquires pinned artifacts and invokes tools directly; no shell/Docker/WSL/native compiler prerequisite. First use needs network or an imported cache. These are **planned commands**, not existing scaffold features.

## Build Contract

Run ordinary solution commands from `src` so its `global.json` participates in SDK selection.

| Command | Contract |
| :--- | :--- |
| `dotnet build -c Release` | Managed projects only; NuGet access needed unless dependencies are cached. No hidden OS-image/QEMU download or NativeAOT publish |
| `dotnet test -c Release` | Host-safe tests; clearly skip Linux-only integration tests and run them in Linux/QEMU CI |
| `dotnet run --project XenoAtom.Melody.Builder -- dev` | End-to-end single command on Windows, Linux, and macOS: fetch pinned substrate/SDK/Zig, cross-build Stage 1 NativeAOT `/init` + `libxenoatom_linux.so` + Stage 2, pack self-contained `vmlinuz` + `initramfs.cpio.gz`, ensure QEMU (`winget`/`apt-get`/`apk`/`dnf`/`brew`), probe KVM/WHPX/HVF with TCG fallback, and boot windowed (or auto-headless when Linux has no display) with live serial output |
| `dotnet run --project XenoAtom.Melody.Builder -- build` | Fetch/verify artifacts, assemble source/build closure, build shim if requested, pack image with supplied `/init` |
| `dotnet run --project XenoAtom.Melody.Builder -- run` | Launch an explicit kernel/initrd or UEFI disk using a typed cross-platform QEMU profile |

Provide `fetch`, `--offline`, `--profile` and seed-rebuild modes. Fail offline cache misses without network retries. Record exact SDK/tool versions.

## Image Pipeline

```mermaid
flowchart LR
    L["Locked artifact / source manifests"] --> F["Fetch + authenticate + hash-check"]
    F --> K["Extract prebuilt distro kernel, modules, firmware"]
    F --> N["Resolve native / SDK closure"]
    F --> B["Verified NativeAOT seed + shim"]
    S["First-party source graph + offline packages"] --> P["Managed CPIO / GPT / FAT32 packer"]
    K --> P
    N --> P
    B --> P
    P --> V["Boot / runtime / sandbox acceptance"]
```

**No V1 Linux/module compilation.** Extract Alpine `linux-lts`/qualified `linux-virt`, or an approved Arch/Void kernel, preserving compressed `.ko.*` modules and filtered `modules.{dep,alias,softdep,builtin,order}` indexes selected via `mkinitfs`-style feature profiles (`substrate.lock.json` `features` or `--features=...`); no install hooks. See [02](02-boot-and-self-hosting.md#prebuilt-module-loading--plug-and-play-device-management).

### Tooling and Artifact Rules

- `XenoAtom.UnixTools`: in-memory Unix metadata + `CpioWriter` newc. Stream large SDK/firmware payloads.
- `LTRData.DiscUtils.Core`/`.Fat`: GPT/FAT32 ESP, not a complete Linux-filesystem writer. Resolve [Q5](07-open-questions.md#q5-persistent-storage-with-a-managed-builder).
- Decode the **pinned package format**: APK streams/versions and Arch/Void compression differ. Reject traversal/link escapes and conflicting entries; preserve Unix metadata. Never run package scripts.
- Audit ELF and runtime-loaded plugins, loader/ICD/firmware paths and license/source obligations without executing extracted programs.
- Lock headers, compiler flags and ABI data; normalize ordering/timestamps/ownership/compression/build paths. Compare output before claiming reproducibility.
- Match initramfs compression to the kernel; uncompressed/gzip may be needed. Kernel 6.12 alone does not guarantee `.cpio.zst`.

### NativeAOT Is a Delivery Gate

Official NativeAOT does **not** support general Windows/macOS-to-Linux publishing. Setting `CppLinker=zig` supplies neither a supported cross-OS compiler pack nor a complete target sysroot.[^aot]

- **Shim:** Pinned Zig/Clang cross-build, with ABI/binary checks.
- **`/init`:** Recommended default: verified first-party Linux-CI seed per RID/libc, with source/build recipe.
- **Local seed rebuild:** Builder-managed Linux QEMU appliance containing SDK/compiler/sysroot. Larger/slower, but no manual prerequisites or native tools inside Melody.
- **Direct cross-link:** Experimental until compiler packs, libraries, linker/debug tools and both architectures pass clean-host tests.

Approve seed delivery in [Q3](07-open-questions.md#q3-nativeaot-seed-on-windowsmacos); it is separate from first-boot managed self-hosting.

## Storage and UEFI

Direct kernel/initramfs + tmpfs is nonpersistent bring-up. Durable V1 needs Q5; FAT32 cannot substitute for Unix metadata/generation storage.

Kernel/initrd files alone do not make a bootable ESP. Select EFI loading of initrd/command line, verify the kernel stub, and test `BOOTX64.EFI`/`BOOTAA64.EFI` with clean firmware variables.[^efi]

Pin OVMF/AAVMF and use a private variable store. A configured Boot entry does not prove standalone disk portability. Loader/Secure Boot scope is in [Q12](07-open-questions.md#q12-standalone-uefi-boot).

## QEMU Profiles

CPU virtualization and Vulkan forwarding are separate capabilities.

| Host | Baseline | Optional / Constraint |
| :--- | :--- | :--- |
| Windows x64 | x64 guest, WHPX if enabled; otherwise TCG; virtio-gpu 2D + Lavapipe | No WSL requirement. WHPX may need host configuration/admin action; builder must not silently change it |
| macOS arm64 | arm64 `virt` machine, HVF if usable; otherwise TCG; Lavapipe | x64 guest requires emulation. Match serial console, CPU, firmware and PCI/MMIO devices to the machine |
| Linux x64/arm64 | Same-architecture KVM when permitted; otherwise TCG; Lavapipe | Venus only with qualified QEMU/virglrenderer, host Vulkan and blob/host-memory support |
| Windows WSL2 | Optional separately detected environment | Do not assume `/dev/kvm`, nested acceleration or Venus-compatible Vulkan external-memory support |

Venus needs renderer support and `blob`/`hostmem`, not just `venus=on`.[^qemu-gpu] Mesa's host requirements can exceed the Linux 6.12 guest floor.[^venus] Keep GPU acceleration opt-in for trusted dev guests; it expands the host attack surface. Windows/macOS software Vulkan is the proposed baseline, not a promise of host acceleration.

The builder generates a typed argument vector, not one “universal” command:

| Profile Item | Required Selection |
| :--- | :--- |
| Machine/CPU | x64 `q35` versus arm64 `virt`; accelerator-compatible CPU; TCG fallback |
| Boot | Correct kernel format, initramfs compression, `rdinit=/init`; `ttyS0` on the x64 profile versus the actual arm64 UART (commonly `ttyAMA0`) |
| Devices | virtio block, one selected GPU, keyboard/tablet, virtio-serial, virtio-rng; verify guest modules before launch |
| State | Read-only substrate where applicable; private writable data/firmware state per VM; no shared writable image between runs |
| Network | `-nic none` for the offline acceptance profile |
| Control | Private QMP endpoint, serial transport and guest channel; unique addresses, bounded logs, teardown on failure |
| Display | Tested windowed/headless backend; software scanout screenshot test first |

Use virtio-serial for portable sync; 9p/virtiofs are optional. Require TCG correctness; measure fast-cycle timing.

### Tool Acquisition and Control Security

QEMU has no uniform official portable bundle across hosts.[^qemu-download] Lock approved platform builds/dependencies/firmware/licenses, or produce first-party bundles. System QEMU is an explicit unverified override.

Prefer protected local/inherited IPC. Loopback TCP is not authentication; QMP can control the VM and write host files. Keep control channels private and restrict output paths to runner-owned locations.

## QMP and MCP

`XenoAtom.Qmp`: source-generated JSON, negotiation, command IDs, interleaved events, bounded framing, cancellation/timeouts, disconnect and schema discovery. Stream reads may split/combine messages.

Use official `ModelContextProtocol`: **2.5.0**, published **2026-12-18**, verified **2026-12-20**.[^mcp] Recheck at implementation and pin, never float. Start with stdio/stderr-only logs; authenticated HTTP is optional.

| Tools | Behavior |
| :--- | :--- |
| `vm_start`, `vm_stop`, `vm_reset` | Typed VM profile/lifecycle; no arbitrary host command execution |
| `vm_screenshot` | QMP `screendump` to a runner-owned file; PNG when supported, otherwise PPM conversion; return MCP image |
| `vm_key`, `vm_type`, `vm_pointer` | Key/button state and display-aware coordinates; text typing is layout-dependent, not arbitrary Unicode injection |
| `vm_console_read` | Bounded serial log with cursor/truncation reporting |
| `guest_inspect` | Versioned telemetry, generation, service/graphics state and optional UI tree |
| `guest_sync`, `guest_rebuild` | Dev-only bounded file transfer into a staging tree, hash/commit acknowledgement, then isolated rebuild/restart |

Qualify `screendump` for each display/headless backend; success alone is not proof of scanout.[^qmp] Test changing pixels/input and distinguish guest readback from display capture.

The dev channel is admin-equivalent: enable explicitly, bind to the VM session, reject path/link escapes and oversized transfers, snapshot updates atomically. Non-dev images expose neither source sync nor unauthenticated rebuild.

## Milestones and Acceptance Gates

| Phase | Exit Evidence |
| :--- | :--- |
| **M1 — Foundations** | Managed build on each host; ABI tests in Linux x64/arm64; QMP negotiation/events/disconnect tests; approved QEMU/seed acquisition path |
| **M2 — Boot** | Prebuilt kernel boots NativeAOT PID 1; modules/firmware and feature probes pass; serial recovery, child reaping, entropy and shutdown work |
| **M3 — Self-host** | No shell/network/Git/native compiler: cold offline source build and app compile/run; failed build and power-loss-safe generation recovery tested |
| **M4 — Graphics/input** | Lavapipe → dumb-buffer KMS → visible QMP capture on all host profiles; key/pointer/hotplug/restart tests; hardware/Venus separately qualified |
| **M5 — Isolation/persistence** | Strict sandbox/IPC denial and quota tests; measured shared-memory path; durable storage and clean-firmware standalone UEFI boot; repeated reboot/rollback |

No V1 sign-off while native-seed delivery, persistent storage, shell-free guest build, or standalone UEFI remains unproven.

[^aot]: [Microsoft NativeAOT cross-compilation support](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile).
[^efi]: [Linux EFI stub and initrd/load options](https://www.kernel.org/doc/html/latest/admin-guide/efi-stub.html).
[^qemu-gpu]: [QEMU virtio-gpu profiles and requirements](https://www.qemu.org/docs/master/system/devices/virtio/virtio-gpu.html).
[^venus]: [Mesa Venus host/guest requirements](https://docs.mesa3d.org/drivers/venus.html).
[^qemu-download]: [QEMU platform download policy](https://www.qemu.org/download/).
[^mcp]: [Official ModelContextProtocol package/version history](https://www.nuget.org/packages/ModelContextProtocol/).
[^qmp]: [QMP display schema: `screendump` and image formats](https://github.com/qemu/qemu/blob/master/qapi/ui.json).
