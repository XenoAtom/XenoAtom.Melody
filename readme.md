# XenoAtom.Melody [![ci](https://github.com/XenoAtom/XenoAtom.Melody/actions/workflows/ci.yml/badge.svg)](https://github.com/XenoAtom/XenoAtom.Melody/actions/workflows/ci.yml)

<img align="right" width="160px" height="160px" src="https://raw.githubusercontent.com/XenoAtom/XenoAtom.Melody/main/img/XenoAtom.Melody.png">

**Melody** (`XenoAtom.Melody`) is an experimental modern operating system built with C# and .NET 11 on top of a prebuilt Linux 7.3 kernel (Alpine `linux-lts`).

![The dashboard of Melody, with its services and their last messages](https://raw.githubusercontent.com/XenoAtom/XenoAtom.Melody/main/img/dashboard.png)

The dashboard and the cube of `melody.demo` are two apps, each in a sandbox. The CPU has drawn the first picture and Vulkan the second one.

![The cube of the demo app](https://raw.githubusercontent.com/XenoAtom/XenoAtom.Melody/main/img/demo.png)

## ✨ Architecture & Projects

- **`src/native/melody_boot/`** — Freestanding UEFI chainloader (~24 KiB `BOOTX64.EFI` / `BOOTAA64.EFI` compiled via pinned Zig `0.14.0`, PE-audited via `LibObjectFile.PE`) handing `initramfs.cpio.zst` to Linux's `CONFIG_EFI_STUB` via `EFI_LOAD_FILE2_PROTOCOL`. It chooses between [two copies of the system](doc/01-design/02-boot-and-self-hosting.md#two-copies-of-the-system) and tries a new one only once.
- **`src/native/xenoatom_melody_linux/`** — Freestanding (`-nostdlib`, zero `DT_NEEDED`) C/assembly Linux syscall & safe `clone3`+`execveat` spawn shim (`libxenoatom_melody_linux.so`) for `x86_64` and `aarch64`.
- **`XenoAtom.Melody.Linux`** (+ `XenoAtom.Melody.Linux.CodeGen`) — Linux kernel UAPI bindings (libc-independent, `XenoAtom.Melody.Linux.IO` / `.FileSystem` / `.Process` / `.Security` / `.Net` / `.Devices`, `io_uring`, Landlock ABI v1–v11, seccomp, `openat2`, `pidfd`, `memfd`, `SCM_RIGHTS`), verified against pinned Linux `v7.3` `.tbl` syscall tables (`src/XenoAtom.Melody.Linux.CodeGen/Specs/`) with zero drift.
- **`XenoAtom.Melody`** — Core OS libraries: start of confined processes, boot plan with its checks, sealed `memfd` SPSC ring, atomic generation store & rollback, isolated offline build worker, prebuilt module loader & PnP `DeviceManager` with sysfs recovery after lost hotplug events, and pure-C# GPT.
- **`XenoAtom.Melody.Bootstrap`** — Permanent NativeAOT PID 1 (`/init`) [switches to the read-only root](doc/01-design/02-boot-and-self-hosting.md#switch-to-the-read-only-root), mounts writable `/melody`, supervises Stage 2, [finds out why an earlier boot failed](doc/01-design/02-boot-and-self-hosting.md#failures-of-pid-1), goes back to the other copy of the system when [an update fails](doc/01-design/02-boot-and-self-hosting.md#a-copy-on-trial), feeds the [hardware watchdog](doc/01-design/02-boot-and-self-hosting.md#hangs), reaps orphans, and starts a [rescue mode or a console](doc/01-design/02-boot-and-self-hosting.md#setup-and-rescue-mode) when the normal system does not work.
- **`XenoAtom.Melody.Services`** (+ `.Generators`, `.Testing`) & **`XenoAtom.Melody.Sdk`** — [Services in C#](doc/02-services/01-writing-a-service.md): an interface is the contract, a class is the service, the build writes its manifest, and a normal test runs it, also on Windows. The calls use `XenoAtom.JsonRpc`. `samples/Clock` is an example. `XenoAtom.Melody.Image` says which services an image has and [what each one can get](doc/02-services/02-service-manager.md).
- **`XenoAtom.Melody.CrashService`** — Service that [receives and keeps the crashes](doc/01-design/02-boot-and-self-hosting.md#crash-reports) of all processes and of the kernel.
- **`XenoAtom.Melody.LogService`** — The service `melody.log`, which [stores the log](doc/01-design/02-boot-and-self-hosting.md#log-service) of PID 1, Stage 2 and the kernel in SQLite, across restarts.
- **`XenoAtom.Melody.NetworkService`** & **`XenoAtom.Melody.TimeService`** — Services that [give the network cards an address and set the clock](doc/02-services/03-network-and-time.md), with DHCP and SNTP clients of their own.
- **`XenoAtom.Melody.StorageService`** — Service that [prepares the disk of Melody](doc/01-design/02-boot-and-self-hosting.md#preparing-a-disk) at the first start, and never erases data without permission.
- **`XenoAtom.Melody.DevicesService`** — Service that [finds the devices, loads their drivers and decides who can open them](doc/01-design/02-boot-and-self-hosting.md#devices-service).
- **`XenoAtom.Melody.Tool`**, **`XenoAtom.Melody.Remote`** & **`XenoAtom.Melody.DevlinkService`** — The command `melody` and its MCP server, the library behind both, and the service that lets the paired PC in: [develop from the PC](doc/02-services/04-from-the-pc.md) on a running machine.
- **`XenoAtom.Melody.UpdateService`** — The service `melody.update`, which [installs, updates and takes back packages](doc/02-services/05-packages-and-updates.md) of nuget.org or of the PC, and writes a new image into the other copy of the system. It checks the signature before it reads anything else, and runs without root.
- **`XenoAtom.Melody.DisplayService`** — The service `melody.display`, which [shows the surfaces of all apps](doc/02-services/06-display-and-input.md). It never trusts what an app sends, and a crash is only a pause for the apps.
- **`XenoAtom.Melody.InputService`** — The service `melody.input`, which [reads all keyboards and pointers](doc/02-services/06-display-and-input.md#the-input) for the display, and the power button.
- **`XenoAtom.Melody.Surfaces`** — Library for [apps on the screen](doc/02-services/01-writing-a-service.md#apps-on-the-screen), which draw with the CPU or with `XenoAtom.Graphics`. `XenoAtom.Melody.Dashboard`, which the image starts, and `XenoAtom.Melody.DemoApp`, a cube, use it.
- **`XenoAtom.Melody.SettingsApp`** — The [settings page](doc/02-services/09-settings.md#the-settings-page) shows what the machine uses. A person at the screen can change settings, allow or refuse a proposed change, and confirm a trial.
- **`XenoAtom.Melody.Graphics`** — What the display [builds on](doc/01-design/05-graphics-and-runtime.md): it finds the cards, checks the images of the apps, and shows them with atomic DRM/KMS: without a copy, with Vulkan or with the CPU.
- **`XenoAtom.Melody.System`** — Stage 2, the [service manager](doc/02-services/02-service-manager.md): starts, connects and watches all services and apps, each in a [sandbox](doc/01-design/04-capabilities-and-security.md#sandbox-of-a-service) that shows it only what it was granted.
- **`XenoAtom.Melody.Builder`** — Pure C# image builder, SHA-256 verified substrate fetcher (`substrate.lock.json`), Alpine `.apk` extractor, ELF64 auditor (`LibObjectFile`), `modules.dep` planner, Zstd CPIO initramfs & deterministic EROFS OS image packer (`XenoAtom.UnixTools` 2.0.0 + `.NET 11` `ZstandardStream`), GPT/FAT32 UEFI disk builder (`LTRData.DiscUtils`), Zig shim cross-builder, and cross-host QEMU runner.

## 🚀 Quick Start (Run Melody OS in QEMU)

Boot Melody OS in a single command on **Windows, Linux (Ubuntu/Debian/Alpine/Fedora), or macOS** — no WSL, Docker, or manual native toolchain required:

```sh
dotnet run --project src/XenoAtom.Melody.Builder -- dev
```

This automatically fetches the pinned Alpine `v3.25` kernel/packages, `.NET 11` runtime, and Zig toolchain into `.melody-cache/`, cross-builds Stage 1 NativeAOT `/init` and `libxenoatom_melody_linux.so`, builds the layered `XenoAtom.Melody.App` `.NET 11` shared framework, and Stage 2 (`Melody.System`) with its services and apps, emits a production split image (`out/dev-<arch>/{vmlinuz,initramfs.cpio.zst,melody-os.erofs}` — ~8 MiB zstd boot initramfs + demand-paged read-only EROFS OS rootfs), ensures QEMU is installed (`winget` / `apt-get` / `apk` / `dnf` / `brew`), and opens a `1280×720` QEMU display window with live serial output in your terminal.

In another terminal, the command `melody` works with this machine. It shows its services and messages, and runs a new version of a service or of System without a new image:

```sh
dotnet run --project src/XenoAtom.Melody.Tool -- services
```

[Developing From the PC](doc/02-services/04-from-the-pc.md) leads from an empty folder to a service of your own on the machine. `melody install` keeps it there, and `melody update` brings a new image: see [Packages and Updates](doc/02-services/05-packages-and-updates.md).

Useful flags:
- `--uefi` — create a new standalone GPT disk (`melody-uefi.img`) and boot it via OVMF/AAVMF, without QEMU kernel arguments. **Existing images are never replaced by this command**: use `dev --uefi --no-build` to boot again or choose a new `--out` or `--disk` path.
- `--firmware-code <path> --firmware-vars <template>` — override automatic discovery for `dev --uefi`. Each launch starts with a private copy of the template.
- `--no-build` — re-launch the previously built image immediately
- `--no-run` — build `out/dev-<arch>/` without launching QEMU
- `--persistent` / `--disk <path>` — attach a persistent disk. With `--uefi`, these add a blank `MelodyData` partition on the boot disk, formatted as ext4 on first boot. `--disk-size <MiB>` sets the new data partition size (minimum 128; direct boot: whole disk, minimum 130), default 1024. It does not resize existing images.
- `--gpu sw|venus|auto` — select portable `virtio-gpu-pci` + Lavapipe (`sw`, default), Linux QEMU `virtio-gpu-gl-pci` + Mesa Venus (`venus`), or host-probed `auto`
- `--hardware` — an image for a real machine: the drivers and the firmware of its graphics and network cards, their Vulkan drivers, and the updates for its processor. A VM needs none of them
- `--verbose-kernel` — print full Linux kernel `dmesg` boot output to serial instead of `loglevel=3`
- `--network none|pc|full` — what the VM reaches: nothing (no network card), only the PC reaches the VM, or everything that the PC reaches (`full`, default). See [Network of a VM](doc/01-design/06-build-qemu-and-mcp.md#network-of-a-vm)
- `--name <name>` — the name of the VM for the command `melody`, which reaches it without any setup (default `melody-vm`). See [The VM of `dev`](doc/01-design/06-build-qemu-and-mcp.md#the-vm-of-dev-and-the-command-melody)
- `--headless` — run without a GUI window (also auto-enabled on Linux when `DISPLAY`/`WAYLAND_DISPLAY` are unset)
- `--arch x86_64|aarch64` — the architecture of the VM. The default is that of your computer, which runs it at full speed: `aarch64` on a Mac with Apple Silicon. The other one is emulated, many times slower

For a build-only image, run `dev --uefi --persistent --no-run`, then `dev --uefi --no-build` to start it. To start a **real machine from a USB stick**, build the content of the stick:

```sh
# A machine for development, which this PC can reach. It has the name lab-pc.
melody usb --name lab-pc
# Or the image of a release, which nobody can reach. The second command starts it in QEMU.
dotnet run --project src/XenoAtom.Melody.Builder -- usb
dotnet run --project src/XenoAtom.Melody.Builder -- usb --no-build --test-qemu
```

[Melody on a Real Machine](doc/02-services/08-real-machine.md) leads through all of it, step by step: write the `.img` file to a USB drive (Rufus in its DD mode, BalenaEtcher or `dd`), and start the machine from it with UEFI, without Secure Boot. The file has the private key of the machine, so only you can read it: delete it when the stick is written. The disk of the machine stays as it is. The [UEFI & USB workflow](doc/01-design/06-build-qemu-and-mcp.md#storage-and-uefi) covers firmware, architecture selection, oversized USB flashing, and disk reuse.

You can also set `XenoAtom.Melody.Builder` as your startup project and press **F5** in Visual Studio or Rider.

## 🛠️ Build & Test

```sh
cd src
dotnet build -c Release -warnaserror
dotnet test -c Release --no-build
```

With QEMU installed, this also [boots Melody in virtual machines](doc/01-design/06-build-qemu-and-mcp.md#boot-tests). Add `--filter "TestCategory!=VM"` to skip that.

Verify Linux `v7.3` syscall specs and pinned Alpine `v3.25` substrate hashes:

```sh
dotnet run --project src/XenoAtom.Melody.Linux.CodeGen -c Release -- verify --specs src/XenoAtom.Melody.Linux.CodeGen/Specs --repo .
dotnet run --project src/XenoAtom.Melody.Builder -c Release -- verify-lock
```

## 📖 User Guide & Design Docs

- [User Guide](doc/readme.md)
- [V1 Architecture & Design](doc/01-design/readme.md)
- [Writing a Service in C#](doc/02-services/01-writing-a-service.md)
- [Developing From the PC](doc/02-services/04-from-the-pc.md)
- [Packages and Updates](doc/02-services/05-packages-and-updates.md)
- [Hot Reload and Profilers](doc/02-services/07-hot-reload-and-profilers.md)
- [Melody on a Real Machine](doc/02-services/08-real-machine.md)

## 🪪 License

This software is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause).

## 🤗 Author

Alexandre Mutel aka [xoofx](https://xoofx.github.io).
