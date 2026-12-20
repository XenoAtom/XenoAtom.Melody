# 02 — Boot Sequence & Self-Hosting Model

Melody is **self-hosting from source**: the OS ships its own C# source code, `.NET` SDK, and offline NuGet cache so it builds itself on first boot and can be modified locally without an external host.

## Two-Stage PID 1 / PID 2 Architecture

Running a full JIT-compiled OS directly in PID 1 is dangerous: any unhandled crash in PID 1 triggers an immediate Linux kernel panic. Melody splits boot into a **minimal, immutable NativeAOT PID 1 supervisor** and a **self-built CoreCLR PID 2 OS Core**.

| Stage | Process | Runtime | Purpose |
| :--- | :--- | :--- | :--- |
| **Stage 1** | PID 1 (`/init`) — `XenoAtom.Melody.Bootstrap` | **NativeAOT** (~3–5 MB, invariant globalization) | Mounts kernel FS & storage, loads essential modules, verifies/builds `/melody/src`, switches generations, supervises PID 2, and performs automatic crash rollback. |
| **Stage 2** | PID 2 — `XenoAtom.Melody.System` | **CoreCLR JIT** (shared `libcoreclr.so` + R2R) | Capability broker, service supervisor, device manager, DRM/Vulkan display & compositor, input, dev shell, and guest telemetry bridge. |

## Boot & Self-Build Flow

```mermaid
sequenceDiagram
    participant K as Linux Kernel
    participant P1 as PID 1: Melody.Bootstrap (NativeAOT)
    participant SDK as Offline .NET 11 SDK
    participant P2 as PID 2: Melody.System (CoreCLR)

    K->>P1: exec /init (from initramfs)
    P1->>K: Mount /proc, /sys, /dev, /run, /tmp (modern mount API)
    P1->>K: Load essential modules via finit_module (virtio, nvme, drm)
    P1->>K: Mount system & state storage (virtio-blk disk / dev overlay)
    P1->>P1: Compute source tree hash of /melody/src

    alt First boot OR source hash changed
        P1->>SDK: Spawn offline dotnet build /melody/src -> /melody/bin/gen-(N+1)
        alt Build succeeds
            P1->>P1: Atomically switch /melody/bin/current -> gen-(N+1)
        else Build fails
            P1->>P1: Log error to serial + keep /melody/bin/current (or recovery mode)
        end
    end

    P1->>P2: xenolinux_spawn(dotnet /melody/bin/current/XenoAtom.Melody.System.dll)
    P2-->>P1: Ready heartbeat via inherited IPC pipe/eventfd (within 15s)

    alt P2 crashes before Ready heartbeat
        P1->>P1: Roll back /melody/bin/current -> /melody/bin/previous
        P1->>P2: Respawn known-good generation
    end
```

### Offline First-Boot Self-Compilation

First boot may happen **without networking**. To guarantee `dotnet build` succeeds completely offline:

1. `/usr/dotnet/` ships the pinned official `.NET 11` Linux SDK (`linux-musl-*` or `linux-*`).
2. `/melody/packages/` ships a verified **offline NuGet package cache** containing only the trusted runtime packages (`XenoAtom.*`, Microsoft targeting/runtime packs).
3. `/melody/src/NuGet.Config` clears all remote sources and points strictly to `/melody/packages`.
4. Bootstrap invokes `dotnet build /melody/src/XenoAtom.Melody.System/XenoAtom.Melody.System.csproj -c Release --source /melody/packages --artifacts-path /melody/obj -o /melody/bin/gen-<N>` with `DOTNET_CLI_TELEMETRY_OPTOUT=1` and `DOTNET_NOLOGO=1`.
5. Build output streams live to the serial console (`ttyS0`) and early DRM framebuffer text banner so both humans and coding agents see exact compiler diagnostics.

### Generations, Rollback & Live Reload

- **Versioned outputs:** Every successful build writes to an immutable `/melody/bin/gen-<N>/` directory alongside a `manifest.json` (source SHA256, build timestamp, SDK version).
- **Atomic switch:** `/melody/bin/current` symlink points to the active generation; `/melody/bin/previous` points to the last confirmed healthy generation.
- **Health confirmation:** `Melody.System` must signal its inherited `ready` capability FD (after initializing core broker + display/console) within a configurable boot grace window (default 15 s).
- **Automatic rollback:** If `Melody.System` exits or hangs before signaling `ready`, PID 1 logs the crash and automatically boots `previous`—zero kernel panic, zero bricked installs.
- **Live OS rebuild (no kernel reboot):** After editing `/melody/src/` inside Melody, requesting a rebuild asks PID 1 to compile `gen-(N+1)` and cleanly restart `Melody.System` (~1–3 s incremental build + <200 ms restart).
- **Emergency recovery:** If neither `current` nor `previous` exists (e.g., broken first boot), PID 1 enters a minimal built-in NativeAOT serial/console recovery prompt (`rebuild`, `logs`, `reboot`, `poweroff`).

## Ground-Up Filesystem Layout

Melody discards FHS clutter (`/bin`, `/sbin`, `/usr/bin`, `/var/log`, `/etc/init.d`) while preserving only the minimal paths Linux and the ELF dynamic loader require.

```text
/
├── init                        # Stage 1 NativeAOT PID 1 (in initramfs)
├── dev/                        # devtmpfs (+ pts, shm)
├── proc/                       # procfs (restricted/hidden from sandboxed apps)
├── sys/                        # sysfs (hardware/DRM/net discovery)
├── run/                        # tmpfs (volatile IPC sockets, PID/state)
├── tmp/                        # tmpfs (CoreCLR W^X & compiler scratch)
├── lib/ & lib64/               # Minimal ELF PT_INTERP symlink (ld-musl or ld-linux)
├── usr/
│   ├── dotnet/                 # Read-only .NET 11 Linux SDK & shared CoreCLR runtime
│   └── lib/                    # Immutable native substrate: libc, libgcc_s, libstdc++,
│                               # libxenoatom_linux.so, Mesa Vulkan/DRM/GBM, ICU, OpenSSL,
│                               # kernel modules & firmware
├── melody/
│   ├── src/                    # Full C# source of Melody OS + libraries (editable)
│   ├── packages/               # Offline SHA256-verified NuGet cache
│   ├── obj/                    # Incremental MSBuild intermediates (fast rebuilds)
│   ├── bin/
│   │   ├── gen-0001/           # Immutable compiled OS generation
│   │   ├── current -> gen-0001 # Active generation symlink
│   │   └── previous            # Last known-good generation symlink
│   ├── config/                 # Declarative system & component manifests (TOML/JSON)
│   └── state/                  # Persistent app/user state & structured crash logs
└── etc/                        # Minimal kernel/glibc compat files only (ld.so.cache, resolv.conf, ssl/certs)
```

> [!NOTE]
> `initramfs` stays small: `/init`, dynamic loader + `libc`, `libxenoatom_linux.so`, and minimal boot storage/virtio kernel modules. The larger substrate (`/usr/lib`, `/usr/dotnet`, `/melody`) mounts from disk (or a `virtio-blk` / `virtio-9p` dev image).

## Boot Modes

| Mode | Kernel / Storage | Self-Build Behavior | Target Use |
| :--- | :--- | :--- | :--- |
| **First-Boot Self-Host** | Direct QEMU `-kernel`/`-initrd` or UEFI FAT32 disk + data partition | Compiles `/melody/src` on first boot into `gen-0001` | Validating true self-hosting and V1 exit criteria |
| **Warm Boot** | Same disk image on subsequent boots | Source hash matches `current`; skips build (~<1 s to graphics) | Normal local usage |
| **Fast Agent Dev Loop** | QEMU `-kernel`/`-initrd` + `virtio-blk` substrate + live `virtio-serial` sync (or `virtio-9p` on Linux/macOS) | Pushes changed `/src` (or `--prebuilt` DLLs) over `virtio-serial` and triggers incremental rebuild + PID 2 restart (~1–3 s, no kernel reboot) | Rapid coding-agent edit-test cycles |

### Pure-C# Storage Note (Cross-Platform Disk Creation)

`LTRData.DiscUtils.Fat` creates GPT + FAT32 EFI System Partitions natively in pure C# on Windows, macOS, and Linux, whereas `DiscUtils.Ext` is read-only. For V1 disk images built purely in C#:
- **Boot partition (ESP):** GPT FAT32 created with `LTRData.DiscUtils` holding kernel, `initramfs.cpio.zst` (`XenoAtom.UnixTools`), and UEFI stub/config.
- **System/data storage:** Either (a) read-only **EROFS** substrate image (simple format, writeable in pure C# with zero external tools) + writable state partition, or (b) initial payload unpacked from a verified archive onto a writable partition during Stage 1 first boot. See [07 — Open Questions](07-open-questions.md#q5-v1-disk-root-and-writable-partition-format-pure-c-creation).
