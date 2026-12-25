# 06 — Build, QEMU & MCP Dev Loop

Only the selected .NET 11 SDK is preinstalled. Pure C# tooling (`XenoAtom.Melody.Builder`) acquires pinned artifacts, cross-compiles native binaries via cached Zig, and launches QEMU directly on **Windows, Linux, and macOS** — no shell, Docker, WSL, or manual native compiler prerequisite. First use needs network or an imported `.melody-cache/`.

## Build Contract

Run ordinary solution commands from `src` (or pass `src/XenoAtom.Melody.slnx`) so `src/global.json` participates in SDK selection.

| Command | Contract |
| :--- | :--- |
| `dotnet build -c Release -warnaserror` | Managed projects (plus incremental Linux `libxenoatom_melody_linux.so` shim build on Linux hosts); no hidden OS-image/QEMU download or NativeAOT publish |
| `dotnet test -c Release --no-build` | Cross-host tests and, with QEMU, the [boot tests](#boot-tests), whose first run downloads the pinned artifacts like `dev`; skips Linux-only or missing-ICD/QEMU tests cleanly on hosts that lack them; full Linux suite runs in `ubuntu-latest` CI |
| `dotnet run --project src/XenoAtom.Melody.Builder -- dev` | End-to-end single command on Windows, Linux, and macOS: fetches pinned Alpine `v3.25` substrate, `.NET 11` runtime, and Zig `0.14.0`, cross-builds Stage 1 NativeAOT `/init` + `libxenoatom_melody_linux.so` + Stage 2, emits a production split image (`out/dev-<arch>/{vmlinuz,initramfs.cpio.zst,melody-os.erofs}` — ~8 MiB zstd boot initramfs + demand-paged read-only EROFS OS image), ensures QEMU (`winget`/`apt-get`/`apk`/`dnf`/`pacman`/`brew`), probes `/dev/kvm`/WHPX/HVF with TCG fallback (`+rdrand`, `sata=off`, `loglevel=3`, `--verbose-kernel` opt-in), and boots windowed (or auto-headless on Linux without `DISPLAY`/`WAYLAND_DISPLAY`) with live serial streaming. Pass `--persistent` (or `--disk <path> --disk-size <MiB>`) to attach a persistent `virtio-blk` disk that the [setup mode](02-boot-and-self-hosting.md#setup-and-rescue-mode) prepares at the first start (`melody.install=auto`). `--append "<arguments>"` adds to the end of the kernel command line. `--network none\|pc\|full` chooses [what the VM reaches](#network-of-a-vm), and `--name` its name for the [command `melody`](#the-vm-of-dev-and-the-command-melody). Also wired as default F5 profile in `Properties/launchSettings.json` |
| `dotnet run --project src/XenoAtom.Melody.Builder -- generation` | Build only System and the services of an image, for a machine that already runs: `bin/gen-<id>/` and `shared/XenoAtom.Melody.App/<version>/` in `out/generation-<arch>/` or `--out`, about 5 MiB, in place of the generation of the last run. It uses the code of `dev`, so sources without a change have the id of the generation in the image |
| `dotnet run --project src/XenoAtom.Melody.Builder -- usb` | Build the image of a USB stick for a real machine, with the drivers and the firmware for it. `--test-qemu` starts it in QEMU. The command `melody usb` uses it to build a stick for a machine that this PC can reach. See [Storage and UEFI](#storage-and-uefi) |
| `dotnet run --project src/XenoAtom.Melody.Builder -- sign <folder> --key <file>` | Sign the image in the output folder of `dev` or `usb`. See [Signing an Image](#signing-an-image) |
| `dotnet run --project src/XenoAtom.Melody.Builder -- build` | Fetch/verify pinned packages, assemble compressed module tree + Alpine rootfs + shim + supplied `/init`, audit ELF64 closure, emit `vmlinuz` + `initramfs.cpio.gz` (and optional UEFI GPT/FAT32 disk); pass `--with-managed-os` to also pack the prebuilt `.NET 11` runtime, content-addressed `XenoAtom.Melody.App`, and the generation: Stage 2 with the services and apps of the image + `generation-manifest.json` |
| `dotnet run --project src/XenoAtom.Melody.Builder -- run` | Launch an explicit kernel/initrd or UEFI disk using a typed cross-platform QEMU profile |
| `dotnet run --project src/XenoAtom.Melody.Builder -- settings-page` | Write [the page with all settings](../02-services/10-all-settings.md) again from the published schemas of the projects. A test fails while the page has other settings than the image |
| `dotnet run --project src/XenoAtom.Melody.Builder -- lock --update` / `verify-lock` / `fetch` | Refresh or validate `substrate.lock.json` (root-seeded transitive closure) and populate `.melody-cache/`. `verify-lock --check-urls` also asks the servers whether they still have each file. See [Pinned Files That Are Gone](#pinned-files-that-are-gone) |

Place global `--offline`, `--arch x86_64|aarch64`, `--lock` and `--cache` options before the command. `dev`, `usb` and `generation` also accept `--arch` after the command name. Its default is the architecture of this computer, which a VM needs for KVM, WHPX or HVF. For `usb` it is `x86_64`, because the drive is for another computer. `melody deploy --system` and `melody update` pass that of the machine.

`dev`, `generation` and `usb --pairing` build the services of `XenoAtom.Melody.Image.Development`, which this PC can reach. `usb` without a pairing and `build --with-managed-os` build those of `XenoAtom.Melody.Image`, which has no such door. `--image-project <project>` builds those of [another image](../02-services/02-service-manager.md#the-services-of-an-image). It cannot be used with `--no-build`, which starts what is there.

## Image Pipeline

```mermaid
flowchart LR
    L["Locked substrate & package manifests"] --> F["Fetch + authenticate + hash-check"]
    F --> K["Extract prebuilt distro kernel, modules, firmware"]
    F --> N["Resolve native & .NET 11 runtime closure"]
    F --> B["Verified NativeAOT /init + shim"]
    S["Prebuilt XenoAtom.Melody.App + System + services and apps (or opt-in self-host sources)"] --> P["Managed CPIO / GPT / FAT32 packer"]
    I["Image project: services, targets, grants"] -->|"boot-plan.json, policy.json, services"| P
    K --> P
    N --> P
    B --> P
    P --> V["Boot / runtime / sandbox acceptance"]
```

**No V1 Linux/module compilation.** Extract Alpine `linux-lts`/qualified `linux-virt`, or an approved Arch/Void kernel, preserving compressed `.ko.*` modules and filtered `modules.{dep,alias,softdep,builtin,order}` indexes selected via `mkinitfs`-style feature profiles (`substrate.lock.json` `features` or `--features=...`); no install hooks. See [02](02-boot-and-self-hosting.md#prebuilt-module-loading--plug-and-play-device-management).

### Tooling and Artifact Rules

- `XenoAtom.UnixTools` 2.0.0: in-memory Unix filesystem (`UnixInMemoryFileSystem`), deterministic newc CPIO (`XenoAtom.UnixTools.Cpio` with `CpioWriteOptions` + `.NET 11` built-in `ZstandardStream` for `initramfs.cpio.zst`), deterministic Linux **EROFS** (`XenoAtom.UnixTools.Erofs` with `ErofsImageBuilder` for demand-paged read-only `melody-os.erofs`), and Tar import (`XenoAtom.UnixTools.Tar` for `.NET` SDK runtime extraction).
- `LibObjectFile` 2.4.0: fail-closed loader-authoritative ELF64 inspection (`ElfReadMode.MetadataOnly` for native closure auditing across rootfs binaries; `ElfReadMode.MetadataAndDynamicSymbols` for freestanding shim and Stage 1 `/init` verification).
- `LTRData.DiscUtils.Core`/`.Fat`: host-side GPT/FAT32 ESP builder for prebuilt disk images; the ext4 of the data partition is created in the machine by [`melody.storage`](02-boot-and-self-hosting.md#preparing-a-disk) (see [Q5](07-open-questions.md#q5-persistent-storage-with-a-managed-builder)).
- Decode the **pinned package format**: APK streams/versions and Arch/Void compression differ. Reject traversal/link escapes and conflicting entries; preserve Unix metadata. Never run package scripts.
- Audit ELF and runtime-loaded plugins, loader/ICD/firmware paths and license/source obligations without executing extracted programs.
- Lock headers, compiler flags and ABI data; normalize ordering/timestamps/ownership/compression/build paths. Compare output before claiming reproducibility.
- Match initramfs compression to the kernel; `initramfs.cpio.zst` needs `CONFIG_RD_ZSTD=y`, which the pinned Alpine `linux-lts` kernels set.

### Pinned Files That Are Gone

Alpine keeps only the latest revision of a package in a branch. When it has a newer one, the pinned file is gone, and a checkout without a filled `.melody-cache/` cannot build an image. A checkout that has the file does not notice this.

- **The CI tells it.** Each Monday, `.github/workflows/pinned-files.yml` runs `verify-lock --check-urls`, which downloads nothing and fails when a file is gone.
- **`lock --update` pins the present packages.** This is a change of the image, and can bring a newer kernel. Run all tests with the VM before you commit it.
- **Until then, copy the files** of another checkout: its folder `.melody-cache/blobs`. The builder checks the hash of each one.

Melody has no mirror of its own for these files. So an old commit builds only on a computer that still has them.

### Cross-OS NativeAOT & Native Shim Builds

`XenoAtom.Melody.Builder` cross-builds native guest artifacts directly from Windows, Linux, or macOS using the pinned Zig `0.14.0` toolchain (`.zip` on Windows; `.tar.xz` with `tar -xJf` → `tar -I unxz` → `busybox tar -xJf` extraction on Unix):

- **Freestanding shim (`NativeShimBuilder`):** Compiles `src/native/xenoatom_melody_linux/` with `zig cc -target <arch>-linux-musl -nostdlib -ffreestanding -fPIC -shared` and verifies zero `DT_NEEDED`, non-executable stack, RELRO+NOW, and `XENOLINUX_1.0` exports via `ElfInspector.AuditFreestandingShim`.
- **Freestanding UEFI loader (`NativeUefiBootBuilder`):** Compiles `src/native/melody_boot/melody_boot.c` with `zig cc -target x86_64-uefi|aarch64-uefi -ffreestanding -nostdlib` into ~24 KiB `BOOTX64.EFI` / `BOOTAA64.EFI` and verifies PE32+, machine, `Subsystem.EfiApplication`, a file-backed executable entry point, a `DIR64` relocation and zero DLL imports via `LibObjectFile.PE`. The dev build checks the kernel's EFI subsystem, architecture and entry point separately.
- **NativeAOT `/init` (`NativeAotCrossBuilder`):** Extracts `ld-musl-<arch>.so.1` and `libgcc_s.so.1` directly from the cached Alpine `musl` and `libgcc` `.apk` packages, compiles a host-native Zig linker wrapper (`melody-zig-cc-<arch>`; on macOS with an explicit `-target`, so that Zig links with its own `libSystem` and not with that of the installed Xcode, which it may not be able to read), and invokes `dotnet publish -r linux-musl-<arch> -p:PublishAot=true -p:DisableUnsupportedError=true -p:LinkerFlavor=lld` with `-nodefaultlibs -Wl,-dynamic-linker,/lib/ld-musl-<arch>.so.1`. `ValidateNativeProgramElf` verifies that each resulting ELF64 PIE carries the exact `PT_INTERP` and `DT_NEEDED: libc.musl-<arch>.so.1` required for `dlopen(libxenoatom_melody_linux.so)` at runtime (verified on Windows, Linux and macOS hosts, booting live in QEMU).[^aot]
- **Release seeds:** For CI reproducibility and immutable release builds, Linux CI can still publish and pin verified `/init` seeds alongside `substrate.lock.json`.

## Storage and UEFI

Direct kernel/initramfs + tmpfs is nonpersistent bring-up. Two disk workflows are supported:

- **Direct-boot persistent disk (`melody-builder dev --persistent`):** Creates a blank raw disk image and boots with `melody.install=auto`: at the first start, the [setup mode](02-boot-and-self-hosting.md#setup-and-rescue-mode) partitions the disk (GPT: FAT32 `MelodyEFI` + ext4 `MelodyData`) and formats it, and the normal system starts after it. Later starts mount `MelodyData` at once.
- **Standalone UEFI disk boot (`dev --uefi`):** A single GPT disk has a protective MBR starting at LBA 1, an ESP, room for [two copies of the system](02-boot-and-self-hosting.md#two-copies-of-the-system), and `MelodyData`. The new disk contains copy A. Firmware starts `/EFI/BOOT/BOOTX64.EFI` or `BOOTAA64.EFI`, which loads the kernel and the initramfs of one copy from the ESP.[^efi] Without `MelodyData`, state lives in RAM.

```sh
# Create once; --disk-size is the size of MelodyData, not of the whole UEFI disk (2.3 GiB more).
melody-builder dev --uefi --persistent --disk-size 1024 --no-run
# Boot repeatedly, preserving the disk but resetting firmware variables.
melody-builder dev --uefi --no-build
# Example custom ARM64 disk; supply the same --arch and --disk for reuse.
melody-builder dev --arch aarch64 --uefi --disk ./arm64.img --no-run
melody-builder dev --arch aarch64 --uefi --disk ./arm64.img --no-build
```

- **Disk ownership:** A UEFI build refuses to replace *any* existing image, including `out/dev-<arch>/melody-uefi.img`. Use a new path to rebuild. A custom `--disk` implies persistence on creation. The minimum `--disk-size` is 128 MiB for UEFI data (130 MiB for a direct-boot disk including the ESP and GPT margins). `--no-build` checks the existing GPT, target architecture and fallback loader; it cannot change the ESP command line (so it rejects `--append`), resize the disk or add a partition. `--persistent` then requires an existing `MelodyData`.
- **First boot:** With `melody.install=auto`, PID 1 selects the disk of the copy that runs, not another one. The [setup mode](02-boot-and-self-hosting.md#setup-and-rescue-mode) verifies both GPT copies and reads the entire data partition before it formats a blank `MelodyData`. This one-time check scales with partition size. A later boot mounts ext4 directly. Also with `melody.install_force=1`, a recognized standalone disk is never partitioned.
- **Firmware:** Auto-discovery looks for matching raw split OVMF/AAVMF files beside QEMU and in system firmware directories. To override, use `--firmware-code <path> --firmware-vars <clean-template>`; known code names can infer a sibling template. ARM64 `virt` needs **two 64 MiB** pflash files and uses `ttyAMA0` (x64: `ttyS0`). Under the VM lock the runner refreshes `vm/uefi-vars.fd` from the template, then boots `virtio-blk` with `bootindex=1` and no `-kernel`, `-initrd` or `-append`. Use a clean template without custom boot entries. This unsigned loader does not implement Secure Boot.
- **Messages of the Arm firmware:** The edk2 of QEMU writes a few errors to the serial port before the kernel starts, also in a VM without any device of Melody: `ArmTrngLib could not be correctly initialized.`, `Error: Image at … start failed` and `Tpm2SubmitCommand - Tcg2 - Not Found`. They are about optional hardware that the `virt` machine does not have, such as a TPM, and are harmless.
- **USB stick (`melody-builder usb`):** Writes `out/usb-<arch>/melody-usb-<arch>.img`, the content of a [stick for a real machine](02-boot-and-self-hosting.md#a-stick-for-a-real-machine): with [`--hardware`](02-boot-and-self-hosting.md#real-machines) (leave it out with `--no-hardware`), `melody.mode=standard` (no access from a PC), the console on the screen, and a blank `MelodyData` of 512 MiB (none with `--stateless`, another size with `--disk-size <MiB>`). With `--pairing <file>`, it is the development image in the mode `dev`, the file is `melody-<name>.img`, and `MelodyData` has 2 GiB, because an update sends 700 MB. `melody usb` creates the pairing and calls it. Write the `.img` directly to a USB drive (`dd`, Rufus in its DD mode, or BalenaEtcher) and start it with UEFI, without Secure Boot. `GptDiskFormatter.Inspect` validates both primary and image-end backup GPT copies even when flashed onto a larger physical USB stick (`Primary.AlternateLBA < lastLba`), while still rejecting truncated images; Stage 1 waits up to 10 s for slower USB `xhci -> usb-storage -> sd_mod` enumeration and binds `melody.install=auto` strictly to the USB drive's own `MelodyData` partition without touching internal host disks. Pass `--test-qemu` (or `--no-build --test-qemu`) to verify booting off emulated xHCI USB 3.0 (`qemu-xhci` + `usb-storage`) under blank-NVRAM OVMF/AAVMF.
- **CLI scope:** `--uefi` belongs to `dev`, and `usb` provides the flashable bare-metal UEFI USB preset. The lower-level `build` command accepts `--efi-loader`; there is no `image` command. `run --disk … --firmware-code … --firmware-vars …` expects a **private writable copy**, not the system template. See [Q12](07-open-questions.md#q12-standalone-uefi-boot) for the loader contract.

## Signing an Image

A machine takes a new image over the network when a key has signed it that the running image trusts. A development image also takes one without a signature from its PC. [`melody update`](../02-services/05-packages-and-updates.md#a-new-image) sends it.

```sh
# Once: create the key, and show its public part.
melody-builder sign --key ~/melody-image.pem --new-key
# After each build: write image.sig beside image.json.
melody-builder sign out/usb-x86_64 --key ~/melody-image.pem
```

Both commands show the line for the [project of the image](../02-services/02-service-manager.md#the-services-of-an-image). A machine only trusts the key when the image that it runs already has this line:

```csharp
[assembly: ImageKey("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE…")]
```

- **The key** is a private key for ECDSA with the curve P-256, as PEM (PKCS #8) without a password. Whoever has it can replace the system of each machine that trusts it, so keep it outside of the repository. On Linux and macOS, only you can read a new key. On Windows, the folder decides who can.
- **A lost key** cannot be replaced over the network when the image trusts no other one. An image can trust several keys: add the new one with an update that the old one has signed.
- **What is signed** are the exact bytes of [`image.json`](02-boot-and-self-hosting.md#the-signature-of-an-image). The command shows its kernel command line: look at it, because arguments of `--append` are part of it. The next build deletes `image.sig`.
- **OpenSSL does the same,** for example where a build server keeps the key:

```sh
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out melody-image.pem
openssl dgst -sha256 -sign melody-image.pem image.json | openssl base64 -A > image.sig
openssl pkey -in melody-image.pem -pubout -outform DER | openssl base64 -A   # The public key for ImageKey
```

## QEMU Profiles

CPU virtualization and Vulkan forwarding are separate capabilities.

| Host | Baseline | Optional / Constraint |
| :--- | :--- | :--- |
| Windows x64 | x64 guest, WHPX if enabled; otherwise TCG; virtio-gpu 2D + Lavapipe | No WSL requirement. WHPX may need host configuration/admin action; builder must not silently change it |
| macOS arm64 | arm64 `virt` machine, HVF if usable; otherwise TCG; Lavapipe | x64 guest requires emulation. Match serial console, CPU, firmware and PCI/MMIO devices to the machine |
| Linux x64/arm64 | Same-architecture KVM when permitted; otherwise TCG; Lavapipe | Venus only with qualified QEMU/virglrenderer, host Vulkan and blob/host-memory support |
| Windows WSL2 | Optional separately detected environment | Do not assume `/dev/kvm`, nested acceleration or Venus-compatible Vulkan external-memory support |

Venus needs renderer support and `blob`/`hostmem`, not just `venus=on`.[^qemu-gpu] Mesa's requirements for the host kernel and drivers are separate from the guest kernel.[^venus] `QemuProfileBuilder` exposes `--gpu sw|venus|auto` (with `ProbeVenusHostSupport` checking Linux `/dev/dri/renderD*` and QEMU `virtio-gpu-gl-pci` `venus`/`blob`/`hostmem` support, configuring `memory-backend-memfd` shared RAM and GL displays when Venus is enabled) and `--hardware` (the drivers and the firmware of [real machines](02-boot-and-self-hosting.md#real-machines), which the devices service loads). Keep GPU acceleration opt-in for trusted dev guests; it expands the host attack surface. Windows/macOS software Vulkan remains the portable baseline.

The builder generates a typed argument vector, not one “universal” command:

| Profile Item | Required Selection |
| :--- | :--- |
| Machine/CPU | x64 `q35` versus arm64 `virt`; accelerator-compatible CPU with the features of x86-64-v3, for which the libraries of .NET 11 are compiled; TCG fallback |
| Firmware | A direct boot of an arm64 guest also goes through AAVMF, with new variables at each start: the `virt` machine describes its clock and its power button with ACPI, which only the firmware gives to the kernel. Without AAVMF, `dev` shows a warning and the guest has neither |
| Boot | Correct kernel format, initramfs compression, `rdinit=/init`, [`panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1`](02-boot-and-self-hosting.md#failures-of-pid-1); `ttyS0` on the x64 profile versus the actual arm64 UART (commonly `ttyAMA0`) |
| Devices | virtio block, one selected GPU, keyboard/tablet, virtio-rng; verify guest modules before launch |
| State | Read-only substrate where applicable; private writable data/firmware state per VM; no shared writable image between runs |
| Network | [One `virtio-net` card](#network-of-a-vm), or `-nic none` |
| Control | Private QMP endpoint (`-object monitor-qmp` when probed via `qemu -object help` on QEMU 11.2+, falling back to `-mon chardev=qmp0,mode=control` on QEMU 8–10), and serial transport; unique addresses, bounded logs, teardown on failure |
| Display | Tested windowed/headless backend; software scanout screenshot test first |

Require TCG correctness; measure fast-cycle timing.

### Network of a VM

QEMU is the DHCP server, the router and the name server of a small network of its own (`-netdev user`). It needs no rights on the PC, and nobody else in the network of the PC sees the VM.

| `dev --network` | `VmNetwork` | What the VM reaches | Default of |
| :--- | :--- | :--- | :--- |
| `none` | `None` | Nothing: it has no network card | `run` |
| `pc` | `PcOnly` | Nothing outside, but it gets an address (without a router and a name server), and the PC reaches its forwarded ports | The [boot tests](#boot-tests) |
| `full` | `Full` | What the PC reaches | `dev` and `usb --test-qemu` |

- **The PC is `10.0.2.2`** for a VM with `full`. This is also the way to a program that listens only on `127.0.0.1` of the PC, so use `pc` or `none` for a VM that you do not trust.
- **Forwarded ports** (`QemuProfileOptions.ForwardedPorts`) are open on `127.0.0.1` of the PC, never on another address. QEMU accepts each connection, also when nothing in the VM listens. On Windows, it serves 64 of them at the same time, and all others wait.
- **No boot ROM:** a PCI card has an empty `romfile`. The ROMs of QEMU start a PC from the network, and only have code for x64 PCs: the firmware for Arm would say `Image type X64 can't be loaded on AARCH64 UEFI system.`

### The VM of `dev` and the command `melody`

`dev` pairs its VM with this PC (`DevMachine`): the VM gets the public key of the PC and a key of its own over `fw_cfg`, a free port of `127.0.0.1` leads to its port 7700, and the VM is saved in the list of machines that `melody devices` shows. So `melody` reaches it as soon as `melody.devlink` answers, without any setup.

- **Name:** `melody-vm`. While another running VM has it, the next one is `melody-vm-2`, and so on. `dev --name <name>` chooses another one, and fails when another machine uses it. The name belongs to `dev` from the moment it starts the VM, so two of them at the same time get two names. The VM reads the name from its pairing, so its [settings](../02-services/09-settings.md#the-machine-itself) can give it another one. Two VMs cannot run in the same folder.
- **The key** stays the same as long as the VM keeps its folder and its name.
- **Its end:** Ctrl+C presses the power button of the VM and waits at most 20 seconds until all services have ended and the machine is off. A second Ctrl+C cuts the power at once, and so does closing the window of QEMU. With `--persistent`, a power cut before the system has worked for 30 seconds counts as a [failed boot](02-boot-and-self-hosting.md#failures-of-pid-1): after three in a row, the VM starts the rescue mode.
- **After its end**, the VM stays in the list, and `melody vm start` starts it again as `dev` did.
- **Not paired:** a VM with `--network none`, whose `melody.devlink` listens nowhere, and one in standard mode, whose image does not have this service. Such a VM gets a name only from `--name`, as `melody.name` on its kernel command line.

### Tool Acquisition and Control Security

Upstream QEMU has no uniform official portable bundle across all hosts.[^qemu-download] `QemuProvisioner` locates an existing install (`MELODY_QEMU_PATH`, `PATH`, `C:\Program Files\qemu`, `/opt/homebrew/bin`, `/usr/bin`, `/usr/local/bin`, `/usr/libexec`) and, in `melody-builder dev` (when online and unless `--no-install-qemu` is passed), automatically installs QEMU via the host's official package manager (`winget` on Windows, `brew` on macOS, or `apt-get`/`apk`/`dnf`/`pacman` on Linux).

`QemuProfileBuilder.DetectHostAccelerationAvailable` probes `/dev/kvm` read/write access on Linux so `accel=auto` selects KVM when permitted and falls back cleanly to TCG otherwise. On Unix hosts, `MelodyDevOrchestrator` keeps per-VM `AF_UNIX` socket directories under the 108-byte `sun_path` limit (shortening to `/tmp/melody-vm-<hash>` when workspace paths are deep) and falls back to headless mode if neither `DISPLAY` nor `WAYLAND_DISPLAY` is set. On Windows, control channels bind strictly to loopback `127.0.0.1` (`QmpClient` also guards against peer EOF racing an already-received reply such as `quit`). Keep control channels private and restrict output paths to runner-owned locations.

## Boot Tests

`XenoAtom.Melody.VmTests` builds an image of the current sources, starts it in QEMU exactly like `dev`, and checks a boot from a blank disk, a power cut, a crash of Stage 2, a System that never starts, an update of the system that works, breaks or loses the power, a hang, a kernel panic, and that the log has each message once after all of this. It checks the screen too: the picture of the dashboard, who gets the keys, and a crash of the display. It also runs the tests that need Linux and root on the kernel of Melody. The VMs have the architecture of this computer, so a Mac with Apple Silicon tests the arm64 image. All of it is part of `dotnet test`:

```sh
cd src
dotnet test -c Release                               # everything
dotnet test XenoAtom.Melody.VmTests -c Release       # only the boot tests
dotnet test -c Release --filter "TestCategory!=VM"   # everything else
```

| Variable | Effect |
| :--- | :--- |
| `MELODY_VM_TESTS=0` | The boot tests are inconclusive, as without QEMU |
| `MELODY_VM_IMAGE=<folder>` | Use the image in the output folder of `dev` instead of building one. The tests that need an update still build it |
| `MELODY_LINUX_TESTS=<project>,…` | The [Linux tests](#boot-tests) run only these test projects, such as `XenoAtom.Melody.Graphics.Tests`, while you work on them |
| `MELODY_VM_COUNT=<n>` | How many VMs run at the same time. The default is one for every 5 logical processors, but at least 3 and at most 6. Three need up to 7 GiB of memory, six up to 11.5 GiB. |
| `MELODY_VM_TIMEOUT_FACTOR=<n>` | Multiplies the limits of the waits (60 seconds) and of the build of an image (10 minutes), for a slow PC or a slow first download |

A test is a method in a class that derives from `VmTest`:

```csharp
using VmDisk disk = VmDisk.CreateBlank();
await using (MelodyVm vm = await MelodyVm.StartAsync(new() { Disk = disk }))
{
    await vm.Console.WaitForAsync("Confirmed active generation");
} // Ends QEMU at once, like a power cut

await using MelodyVm again = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.recovery=console"] });
await again.Console.WaitForAsync(VmConsole.Prompt);
string status = await again.Console.RunAsync("status");
```

- **Disks:** Melody prepares a disk of `CreateBlank` in its setup mode, which takes some seconds. `VmDisk.CreatePreparedAsync()` gives one on which Melody has run once. The first test that asks for it starts a VM for that.
- **Services:** The tests start the image of `XenoAtom.Melody.TestImage`, which has services for tests besides those of Melody. `vm.Open<IServices>()` gives the client of a contract, as a service gets one, and it goes on when `melody.devlink` or System starts again:

  ```csharp
  IServices services = vm.Open<IServices>();
  ServiceStatus log = (await services.ListAsync()).Single(static service => service.Id == "melody.log");
  ```

  It is short for `vm.Device.Open<IServices>()`: the calls go through [`melody.devlink`](04-capabilities-and-security.md#access-from-the-pc), like those of the command `melody`. So a machine without a network card, or whose network does not work, is only reachable over its console.
- **Probes:** `test.probe` does on request what a bad service does: it opens a path, connects to an address, uses a capability, takes memory, hangs, crashes, or sends nonsense to System. `test.granted` is the same program with grants, and can call a contract without reading the answers. So a test sees that something is refused, and that it is not only a mistake of the probe. `test.failing` never starts. It belongs to the target `broken`, for a version of the system that does not work.
- **Passwords:** `test.vault` is the only service with a [password](../02-services/09-settings.md#passwords), and tells only its hash. `PasswordTests` set a text that nothing else has, and look for it everywhere else. `VmDisk.FindAsync` finds each copy of a text on a whole disk, also in space that is free.
- **Times:** `MelodyVm.StartAsync` sets `melody.confirm_sec=1`, so that `Confirmed active generation` comes one second after everything works, and not after 30. `PressPowerButtonAsync()` presses the power button, and `WaitForPowerOffAsync(limit)` waits until the machine is off.
- **Screen and keys:** `vm.ScreenshotAsync()` is what QEMU shows, and `IDisplay.CaptureAsync` what the display shows. Both have to be the same, except for the cursor: a virtual card gives it to QEMU apart from the picture, and only `CaptureAsync` draws it. With `HasVnc = true`, `vm.ReadCursorAsync()` gets the cursor of the card, with its hotspot. `vm.PressKeysAsync("alt", "tab")` presses keys on the keyboard of the machine. `test.probe` shows a surface of one color with `ShowAsync`, changes its cursor with `SetCursorAsync` and `SetCursorImageAsync`, and tells its events with `GetEventsAsync`. `HasGraphicsCard = false` is a machine without a screen.
- **UEFI:** The default is a direct start: QEMU starts the kernel itself. `VmDisk.FromImageAsync()` creates a disk with the boot loader and the image as copy A, and `Firmware = VmFirmware.Uefi` starts it like a real machine, about 2 seconds slower. The disk of an image is written once per run, and each `VmDisk` stores only its changes to it (qcow2). It also keeps the variables of the firmware until `ForgetFirmware()`. `EditEspAsync` changes files on its EFI system partition while no VM uses it, and `SecondDisk` attaches another disk. `MelodyVm.UpdateAsync(image)` installs an image over the network as `melody update` does: it [writes the other copy](02-boot-and-self-hosting.md#writing-the-other-copy), restarts to try it, confirms it, and waits until it is the default. Its second argument adds kernel parameters to the `image.json` of a copy without signature, which makes a broken copy out of a good image. `ConfirmCopyAsync()` confirms a copy on trial that the test has ordered otherwise. `VmFirmware.DirectWithVariables` starts the kernel through the firmware, for a test that needs its variables and no disk.
- **A PC:** `RealMachineTests` start machines like a real one. `VmImage.Hardware` is the image with [all drivers](02-boot-and-self-hosting.md#real-machines), and `VmDisk.CreateStickAsync()` makes a stick with it like `melody usb`. `VmImage.HardwareWithTestServices` is the same with the services of the tests. The machine takes its pairing from the stick, and not from QEMU. On an Arm computer, these images have only what a VM needs, because QEMU has no parts of an Arm PC. The [installation on a disk](02-boot-and-self-hosting.md#installing-on-another-disk) is tested there too. The tests that need the cards of a PC are inconclusive. `ReadEspFileAsync` reads a file of its first partition, also while a VM uses it. `VmDisk.Bus` puts a disk at `Usb`, `Nvme` or `Sata`, and `VmDisk.Speed` makes it as slow as a cheap stick, for example to cut the power at a certain step. `Cards` has the names of the network cards in QEMU, such as `igb`, `HasUsbInput` puts the keyboard and the pointer at USB, and `VgaCard = "VGA"` is a card on which the firmware shows a picture. The images have no driver for `vmware-svga` and `vmxnet3`, so these two show what a card does that Melody does not know. QEMU makes the firmware start `Disk` first. With `FirmwareChoosesDisk`, the variables of the firmware decide, as on a real PC. `VmDisk.CreateForSetupAsync()` gives a disk on which `melody setup` can install the system, and `TakePlaceOf(stick)` gives it the variables of the firmware, as when the stick is pulled out. With `HasSerialPort = false` the console stays empty: a test asks the services, or counts the lines of `vm.ScreenshotAsync()`.
- **The other end of the cable:** With `Network = VmNetwork.Wire`, `VmWire` gets each Ethernet frame that the machine sends, and sends its own. With another network and two `Cards`, the cable is at the second one, so the test still reaches `vm.Device`.
- **Waits:** Wait for a text, never for a time. `WaitForAsync` continues after its last match, so a second wait for the same text means its next occurrence. It fails after 60 seconds (six times longer with TCG), or at once when QEMU ends or the kernel panics, and shows the last 60 lines of the console. `RunAsync` uses one deadline for connecting to the serial input, typing the command and waiting for its reply; its timeout shows the console too.
- **Typing:** `RunAsync` sends a command at once. QEMU leaves in the socket what the serial port cannot take yet, so nothing is lost on the way. A script that starts QEMU itself should use a socket too: with `-serial stdio` on Windows, QEMU drops these characters without an error, so another command can run than the one that was sent.[^stdio]
- **Long tests:** A test that takes about a minute or more sets `IsLongTest`. Its VMs get a free place first, so that the run does not end with this test alone.
- **Failures:** A test that fails leaves `serial.log` and `screenshot.png` of each VM in `out/vm-tests/tests/<class>.<test>/` until the next run, and attaches them to its result.
- **Faults:** The [kernel parameters for tests](02-boot-and-self-hosting.md#failures-of-pid-1) crash Stage 2, or open the [rescue mode or the console of PID 1](02-boot-and-self-hosting.md#setup-and-rescue-mode). `VmImage.BuildAsync("label")` builds the image of Melody, without the services for tests, as another generation.
- **The paired PC:** Each machine is paired with the test that starts it. `vm.Device` is the [`MelodyDevice`](../02-services/04-from-the-pc.md#from-a-test-or-a-program) of the machine, with which `melody` and the MCP server work too, over the same connection with the same keys. The key of the PC and the known machines are in the folder of the test and not in the one of the user.
- **Network:** `Network` is `VmNetwork.PcOnly` by default, so no test depends on the internet. With `ForwardedPorts = [7700]`, `vm.GetPort(7700)` is the port on the PC that leads to port 7700 of the machine. `vm.SetCableAsync(false)` pulls the cable. A test that needs a server on the PC uses `VmNetwork.Full` and reaches it as `10.0.2.2`.
- **Clock:** `StartTime` is what the hardware clock of the machine shows at its start, and `vm.GetHardwareClockAsync()` reads it.
- **`dotnet watch`:** `WatchedProject` starts the real one for a project outside of the repository, changes its source and tells when a line came. So a test sees at once when another SDK does something else.
- **Isolation:** Each VM has its own ports, disk and folder. A checkout runs the boot tests once at a time: a second run waits. The image is built in `out/vm-tests/artifacts` and not in `obj/` of the projects, which `dotnet test` uses at the same time.
- **Interrupted runs:** `QemuRunner` writes the process id and start time of QEMU to `qemu.pid`. The next run ends the QEMU processes that are still there, and no others.
- **Linux tests:** `LinuxTestImage` packs the kernel of the image, BusyBox, a reduced .NET SDK and the output of the test projects into one initramfs, which runs them as PID 1. BusyBox is in the `linux-tests` package group of `substrate.lock.json`, which no image of Melody contains. The projects are the `LinuxTestProject` items of `XenoAtom.Melody.VmTests.csproj`. A test that needs a disk makes one with the driver `scsi_debug`, also one with bad sectors, and one that needs network cards makes a pair with `veth` in a network namespace of its own. `modprobe vgem` gives buffers like those of a GPU, with fences, and `modprobe vkms` a screen whose picture can be read back. `UinputDevice` plugs in a keyboard, a tablet, a touchpad or a button. The Vulkan driver is llvmpipe. A test that is inconclusive there for an unexpected reason is a failure.

## QMP and MCP

[`XenoAtom.Qmp`](https://github.com/XenoAtom/XenoAtom.Qmp), a package with its own repository, speaks the machine protocol of QEMU: commands, events, pictures of the screen, keys and the pointer.

`melody mcp` is the MCP server for agents, over its standard input and output. It is a part of the command `melody`, so an agent does with the same code what a person does with a command. It uses the official package `ModelContextProtocol.Core`.[^mcp]

| Tools | What they are for |
| :--- | :--- |
| `device_list`, `device_status`, `device_claim`, `device_release`, `device_power`, `device_console` | The machines that this PC knows, and who changes something on them. `device_console` also works when a VM does not answer |
| `hardware_list` | The cards and the USB devices, and why one does not work |
| `service_list`, `service_why`, `service_log`, `service_restart`, `service_deploy`, `service_undeploy` | The services, and new versions of them and of System |
| `settings_search`, `settings_get`, `settings_change`, `settings_undo`, `settings_confirm` | The [settings](../02-services/09-settings.md) of the services. A change goes back when it does not work. When it needs the answer of a person first, the error names the command that asks for it |
| `package_list`, `package_install`, `package_remove`, `package_undo` | The [installed packages](../02-services/05-packages-and-updates.md). An agent gets the rights that a package asks for as an error, so that a person sees them first |
| `image_deploy`, `image_rollback` | A [new image](../02-services/05-packages-and-updates.md#a-new-image) for the whole system, and the way back. Both restart the machine |
| `contract_list`, `contract_describe`, `contract_call` | Any contract of a machine, so a new service needs no new tool |
| `crash_list`, `crash_get`, `boot_trace` | Why something has failed, and when each service has started |
| `service_trace` | The functions in which a service spends its time, with the `dotnet-trace` of the PC |
| `screen_capture`, `screen_key`, `screen_type`, `screen_pointer` | The screen, the keyboard and the pointer |

- **What a tool offers:** [`McpTools.txt`](../../src/XenoAtom.Melody.Tool.Tests/McpTools.txt) has each tool with its description and parameters. A test compares it with the server, so that a change of them is seen.
- **Answers:** A tool gives the same data as the command with `--json`. A tool that changes something also gives the messages that it has caused, and an error names the tool that helps. Each answer says that its texts come from the machine, so that an agent does not take a message of a service for an instruction.
- **Who does it:** `melody.display` makes the picture, and `melody.input` has the keyboard and the pointer, so these tools work with every machine. QEMU does it over QMP only for a VM that does not answer: when `melody.devlink` gives no answer within a second, or one of the two services fails at the first question. The answer then has the reason in `whyQemu`. Once a service has begun to type, nobody else does it again.
- **Keys:** They are those of a US keyboard, so `screen_type` is no way to enter any Unicode text. A key that `screen_key` holds with `down` stays down until `up`, or until `melody.input` starts again. Melody and QEMU have a keyboard and a pointer each, so the one that has pressed a key or a button also releases it. `up` fails when that is Melody and it does not answer.
- **Pictures:** `GET /screen.png?surface=<number>&quiet=<milliseconds>` of `melody.devlink` gives the picture as a PNG file. The next picture waits until this one is sent, and only a small part of it is in memory at a time. The machine waits 10 seconds at most until the screen is quiet, and takes the picture anyway, with the header `Melody-Quiet: false`. `screendump` of QEMU shows what the graphics card shows.[^qmp] A boot test compares both, pixel by pixel.

## Milestones and Acceptance Gates

| Phase | Status | Exit Evidence |
| :--- | :--- | :--- |
| **M1 — Foundations** | **Implemented & verified** | 19-project `-warnaserror` build on Windows & Linux CI (`ubuntu-latest`); `XenoAtom.Melody.Linux.CodeGen` zero-drift syscall/struct checks; `XenoAtom.Melody.Linux.Tests` (52/52 on Linux without `LD_LIBRARY_PATH`); `NativeAotCrossBuilder` + `QemuProvisioner` |
| **M2 — Boot & PnP** | **Implemented & verified** | Alpine `v3.25` (`Linux 7.3.10-0-lts`, Landlock ABI v11) boots NativeAOT PID 1; ~260 compressed `.ko.gz` modules packed; `DeviceManager` coldplug + live QMP `device_add` hotplug (`virtio-net-pci`, `usb-kbd`); least-privilege `/dev` rules; rescue console, orphan reaping, entropy, and shutdown |
| **M3 — Runtime & Shared Framework** | **Implemented & verified (x64, arm64)** | Production split rootfs (~8 MiB `initramfs.cpio.zst` + pure-C# read-only `melody-os.erofs` demand-paged `/usr`) boots NativeAOT PID 1 in `< 1 s` and prebuilt Stage 2 with its services; layered `/usr/dotnet/shared/XenoAtom.Melody.App/0.1.0-g<hash8>` over `Microsoft.NETCore.App` verified live with `.NET 11` `hostfxr` + `generation-manifest.json`; opt-in `melody.mode=selfhost` cold/warm offline build also verified on ext4 |
| **M4 — Graphics/input** | **Implemented & verified (x64, arm64)** | Apps draw with Vulkan (`Mesa 26.3.2`, `llvmpipe LLVM 23.1.6`) or the CPU, and [`melody.display`](../02-services/06-display-and-input.md) shows them with atomic KMS at `1280×720`, also after a crash of its own; keyboards and pointers through `melody.input`, with hotplug; `--gpu sw\|venus\|auto` and `--hardware`. **Remaining:** Venus has not been tried, and the way that a real graphics card uses is not checked yet |
| **M5 — Isolation/persistence** | **Implemented & verified (x64, arm64)** | Strict Landlock/seccomp confinement, `SOCK_SEQPACKET` + `SCM_RIGHTS`, sealed `memfd` SPSC ring, [preparing a disk](02-boot-and-self-hosting.md#preparing-a-disk) (pure-C# GPT + pinned `mke2fs`/`mkfs.fat`), and standalone blank-NVRAM OVMF UEFI disk boot ([Q12](07-open-questions.md#q12-standalone-uefi-boot), `melody_boot` + GPT disk cold & warm reboot verified live in ~3.6 s), with [two copies of the system](02-boot-and-self-hosting.md#two-copies-of-the-system), a trial for each update and a hardware watchdog |

[^aot]: [Microsoft NativeAOT cross-compilation support](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile).
[^efi]: [Linux EFI stub and initrd/load options](https://www.kernel.org/doc/html/latest/admin-guide/efi-stub.html).
[^qemu-gpu]: [QEMU virtio-gpu profiles and requirements](https://www.qemu.org/docs/master/system/devices/virtio/virtio-gpu.html).
[^venus]: [Mesa Venus host/guest requirements](https://docs.mesa3d.org/drivers/venus.html).
[^qemu-download]: [QEMU platform download policy](https://www.qemu.org/download/).
[^mcp]: [Official ModelContextProtocol package/version history](https://www.nuget.org/packages/ModelContextProtocol/).
[^qmp]: [QMP display schema: `screendump` and image formats](https://github.com/qemu/qemu/blob/master/qapi/ui.json).
[^stdio]: [`win_stdio_thread_wait_func` in QEMU 11.2](https://github.com/qemu/qemu/blob/v11.2.0/chardev/char-win-stdio.c).
