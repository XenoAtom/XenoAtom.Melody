# 06 — Build System, QEMU & MCP Dev Loop

Development and coding-agent iteration are first-class architectural requirements. Everything—from CPIO archives and GPT/FAT32 boot disks to QMP control and MCP tools—is written in **C#/.NET** with **zero manually pre-installed native toolchains assumed**.

## "Just `dotnet build`" Contract

To keep ordinary development fast and offline-friendly while automating the full OS image pipeline:

| Command | Network Required? | What It Does |
| :--- | :---: | :--- |
| `dotnet build src/XenoAtom.Melody.slnx` | No (standard NuGet restore only) | Compiles all managed libraries, tests, `XenoAtom.Qmp`, `XenoAtom.Qmp.McpServer`, and `XenoAtom.Melody.Builder` on Windows, macOS, and Linux. |
| `dotnet test src/XenoAtom.Melody.slnx` | No | Runs unit tests (UAPI struct layouts/ABI, capabilities, IPC rings, QMP framing, CPIO/FAT32 builders, plus live syscall tests on Linux hosts). |
| `dotnet run --project src/XenoAtom.Melody.Builder -- build` | First run only (cached in `.melody-cache/`) | Fetches & SHA256-verifies pinned upstream substrate + Zig + `.NET 11` Linux SDK, builds `libxenoatom_linux.so` and NativeAOT `/init`, packs `initramfs.cpio.zst` and optional UEFI GPT/FAT32 disk image. |
| `dotnet run --project src/XenoAtom.Melody.Builder -- run` | First run only (if fetching portable QEMU) | Boots Melody in QEMU with `virtio-gpu`, `virtio-tablet`, `virtio-blk`, QMP, serial, and `virtio-serial`. |

## Pure C# Image Builder (`XenoAtom.Melody.Builder`)

`XenoAtom.Melody.Builder` replaces Makefiles, shell scripts, Dockerfiles, and `mkisofs`/`cpio`/`dd` with deterministic, cross-platform C# code:

```mermaid
flowchart LR
    LOCK["substrate.lock.json (Pinned URLs + SHA256)"] --> FETCH["1. Fetch & Verify Cache (.melody-cache/)"]
    FETCH --> SHIM["2. Zig Cross-Compile libxenoatom_linux.so (-nostdlib)"]
    FETCH --> BOOT["3. dotnet publish + Zig Cross-Link Melody.Bootstrap (NativeAOT /init)"]
    FETCH --> FEED["4. Unpack Pinned Substrate (Alpine .apk or Arch/Void .tar.zst) + .NET 11 SDK"]
    SRC["Repo /src + Offline NuGet Cache"] --> PACK["5. Image Packer: XenoAtom.UnixTools (CPIO) + LTRData.DiscUtils (GPT/FAT32)"]
    SHIM --> PACK
    BOOT --> PACK
    FEED --> PACK
    PACK --> OUT["out/: vmlinuz, initramfs.cpio.zst, rootfs/disk.img"]
```

### Key C# Tooling Components

- **Archive & FS assembly:** `XenoAtom.UnixTools` (`UnixInMemoryFileSystem`, `CpioWriter` newc format) constructs `initramfs.cpio.zst` entirely in memory with exact Unix file modes, symlinks, and device nodes—even on Windows.
- **Bootable UEFI disk images:** `LTRData.DiscUtils.Core` + `LTRData.DiscUtils.Fat` creates GPT partition tables and FAT32 EFI System Partitions (`C12A7328-F81F-11D2-BA4B-00A0C93EC93B`) natively in C#.
- **Substrate package extractor:** Uses `System.Formats.Tar` + `GZipStream` (Alpine `.apk`) or Zstd decompression (Arch `.pkg.tar.zst` / Void `.xbps`) to extract **only** pinned runtime libraries (kernel, modules, firmware, libc, Mesa Vulkan, libdrm, libgbm, ICU, OpenSSL) while stripping `/usr/include`, docs, and man pages.
- **Zero-prereq cross-compilation via official Zig:** Downloads the SHA256-pinned official Zig archive for the host OS into `.melody-cache/zig/` and invokes `zig cc` directly (a) to build freestanding `libxenoatom_linux.so`, and (b) as `CppLinker` for `dotnet publish -r linux-musl-x64` / `linux-x64` NativeAOT `/init`—avoiding Docker, WSL2, or untrusted third-party cross-compile NuGet wrappers.
- **CLI & Logging:** Built with `XenoAtom.CommandLine` and `XenoAtom.Logging`.

## Cross-Platform QEMU Matrix

| Host Platform | Hypervisor Accelerator | Guest Vulkan Driver | Host Code Sync (Dev Loop) | Notes |
| :--- | :--- | :--- | :--- | :--- |
| **Windows (Native)** | `-accel whpx` (Hyper-V WHPX) | `virtio-gpu-pci` + **Lavapipe** | `virtio-blk` + `virtio-serial` live sync *(note: Windows QEMU omits `-virtfs`)* | Zero WSL setup; same DRM/KMS + Vulkan code path |
| **Windows (WSL2)** | `-accel kvm` | `virtio-gpu-pci` + Lavapipe **or** `virtio-vga-gl` **Venus** (`venus=on`) | `virtio-serial` sync / `virtiofs` / `virtio-9p` | Fastest hardware-accelerated Vulkan on Windows |
| **macOS (Apple Silicon)** | `-accel hvf` (Hypervisor.framework) | `virtio-gpu-pci` (`aarch64` guest) + **Lavapipe** | `virtio-serial` sync / `virtio-9p` | Native ARM64 speed |
| **Linux / CI** | `-accel kvm` (or `tcg` headless fallback) | `virtio-gpu-pci` + Lavapipe **or** **Venus** (`venus=on`, QEMU 9.2+) | `virtio-serial` sync / `virtiofs` / `virtio-9p` | Headless `-display none` supported for automated tests |

### Reference QEMU Launch Profile (Universal Dev Loop)

```text
qemu-system-x86_64
  -accel whpx|hvf|kvm -m 4G -smp 4
  -kernel out/vmlinuz -initrd out/initramfs.cpio.zst
  -append "console=ttyS0 init=/init melody.mode=dev quiet"
  -drive file=out/substrate.img,format=raw,if=virtio,readonly=on    # Immutable /usr/lib, /usr/dotnet, packages
  -drive file=out/melody-data.img,format=raw,if=virtio             # Writable /melody/src, /melody/obj, /melody/bin
  -device virtio-gpu-pci,xres=1280,yres=720
  -device virtio-keyboard-pci
  -device virtio-tablet-pci                                        # Absolute 0..32767 pointer for exact MCP clicks
  -chardev socket,id=qmp0,host=127.0.0.1,port=4444,server=on,wait=off -mon chardev=qmp0,mode=control
  -serial tcp:127.0.0.1:4445,server,nowait                         # Kernel dmesg + PID 1/CoreCLR logs
  -device virtio-serial-pci -chardev socket,id=vs0,host=127.0.0.1,port=4446,server=on,wait=off
  -device virtserialport,chardev=vs0,name=org.xenoatom.melody.dev  # Live file sync, rebuild & telemetry
```

## `XenoAtom.Qmp` & `XenoAtom.Qmp.McpServer`

```mermaid
flowchart LR
    AGENT["Coding Agent / MCP Client"]
    MCP["XenoAtom.Qmp.McpServer (Official .NET ModelContextProtocol v2 SDK)"]
    QMP["XenoAtom.Qmp (Pure C# Async Client)"]
    S1["QMP Socket (:4444): screendump, input-send-event, lifecycle"]
    S2["Serial Socket (:4445): dmesg, PID 1 & dotnet build logs"]
    S3["VirtIO-Serial (:4446): Structured guest telemetry & UI tree"]
    VM["QEMU VM running XenoAtom.Melody"]

    AGENT <-->|"MCP stdio / HTTP + PNG ImageContent"| MCP
    MCP --> QMP
    QMP <--> S1 --> VM
    QMP <--> S2 <--> VM
    QMP <--> S3 <--> VM
```

### `XenoAtom.Qmp` Library

- Pure C#, AOT-compatible (`System.Text.Json` source generation), zero external dependencies.
- Implements QMP greeting/capability negotiation (`qmp_capabilities`), correlated command execution, async event stream (`RESET`, `SHUTDOWN`, `STOP`, `RTC_CHANGE`), PNG/PPM `screendump`, `input-send-event` (QKeyCode + absolute pointer + buttons), VM lifecycle (`system_reset`, `stop`, `cont`, `quit`), plus ring-buffered `SerialConsoleClient` and framed `VirtioSerialClient`.

### `XenoAtom.Qmp.McpServer` Tool Catalog

Built with the official Microsoft/MCP `ModelContextProtocol` NuGet package (v2.x), logging exclusively to `stderr` so `stdio` transport stays clean:

| MCP Tool | Transport | Purpose for Coding Agent |
| :--- | :--- | :--- |
| `vm_start` / `vm_stop` / `vm_reset` | `QemuProcess` + QMP | Boot, reboot (~2 s), pause, or tear down a Melody VM instance. |
| `vm_screenshot` | QMP `screendump` (PNG) | Captures the live DRM/Vulkan display framebuffer (even headless) and returns an MCP `ImageContent` block. |
| `vm_key` / `vm_type` | QMP `input-send-event` (`key`) | Sends key combos or types text into Melody. |
| `vm_pointer` | QMP `input-send-event` (`abs` + `btn`) | Moves to exact pixel `(x, y)` (scaled to `0..32767` via `virtio-tablet`) and clicks/drags. |
| `vm_console_read` | Serial ring buffer (`:4445`) | Reads kernel `dmesg`, PID 1 self-build compiler errors, and CoreCLR exceptions. |
| `guest_inspect` | `virtio-serial` (`:4446`) | Queries live Melody telemetry: active generation, DRM/Vulkan device & FPS, capabilities, service states, and UI layout tree. |
| `guest_sync` | `virtio-serial` (`:4446`) | Pushes modified host `/src` files (or `--prebuilt` DLLs) directly into the running VM on Windows/macOS/Linux. |
| `guest_rebuild` | `virtio-serial` (`:4446`) | Triggers an in-guest incremental OS rebuild + PID 2 restart without rebooting the kernel. |

## V1 Phased Execution Roadmap

| Phase | Milestone | Concrete Verification / Exit Criteria |
| :--- | :--- | :--- |
| **M1** | **Foundations (`XenoAtom.Linux` + `XenoAtom.Qmp` + MCP)** | Freestanding `libxenoatom_linux.so` builds via Zig; `XenoAtom.Linux` unit tests pass; `XenoAtom.Qmp` & `XenoAtom.Qmp.McpServer` control a smoke QEMU VM (screenshot + serial + input). |
| **M2** | **Stage 1 Boot (NativeAOT PID 1)** | `XenoAtom.Melody.Builder` builds `initramfs.cpio.zst` via `XenoAtom.UnixTools`; QEMU boots Linux kernel → NativeAOT `/init` mounts `/proc`, `/sys`, `/dev`, loads VirtIO modules, prints clean boot telemetry on serial. |
| **M3** | **Self-Hosting (Offline First-Boot `dotnet build`)** | Stage 1 mounts `/melody/src` + offline `/melody/packages` + `.NET 11` SDK, builds `XenoAtom.Melody.System` into `gen-0001`, launches CoreCLR PID 2, and passes an automated bad-build/crash rollback test. |
| **M4** | **V1 Graphics & Input (DRM/KMS + Vulkan)** | `Melody.System` initializes DRM Atomic KMS + Vulkan (`LavapipeDrmSwapchain` on Windows/macOS QEMU, `GbmVulkanSwapchain` on Venus/hardware), renders a `XenoAtom.Graphics` diagnostic/dev UI, responds to keyboard & `virtio-tablet` clicks verified via `vm_screenshot` MCP tool. |
| **M5** | **Capabilities, Zero-Copy IPC & UEFI Disk Boot** | Capability broker launches a Landlock ABI v6 + namespace-confined test app speaking sealed-`memfd` IPC (and V1b `dma-buf` surface handoff); `LTRData.DiscUtils` generates a standalone bootable GPT/FAT32 disk image passing full first-boot self-host + Vulkan + `.NET` app compile-and-run inside the OS. |
