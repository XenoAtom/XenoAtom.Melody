# 02 — Boot Sequence, Shared Runtime & Optional Self-Hosting

By default, Melody ships **prebuilt, verified managed OS assemblies** (`/melody/bin/gen-<id>/`) and the layered `.NET 11` shared framework (`/usr/dotnet/shared/XenoAtom.Melody.App/<version>/` on top of `Microsoft.NETCore.App`) straight in the OS image — booting directly without compiling source code or bundling the `.NET SDK`. Atomic generations, readiness confirmation, and crash rollback still govern OS updates and recovery. Opt-in boot-time self-hosting (`melody.mode=selfhost`) remains supported when a developer explicitly installs `/melody/src` and the optional `.NET SDK`.

## Two Stages, Not Fixed PIDs

| Stage | Role |
| :--- | :--- |
| **PID 1: `Melody.Bootstrap` (`/init`)** | NativeAOT; mounts storage (or runs `MelodyInstaller` on first boot), loads approved prebuilt modules, activates the confirmed prebuilt generation (or runs opt-in self-host build in `melody.mode=selfhost`), reaps orphaned children, handles shutdown/recovery |
| **Stage 2: `Melody.System`** | CoreCLR child referencing `XenoAtom.Melody.App`; broker, service supervision, device/display/input host, confined app launcher (`/melody/apps/<id>/`), and development UI. Its PID is not necessarily 2 |

PID 1's exit can panic Linux. NativeAOT may create threads before `Main`; use the same native spawn boundary as CoreCLR.

```mermaid
sequenceDiagram
    participant K as Prebuilt Linux kernel
    participant P as NativeAOT PID 1
    participant S as Melody.System
    participant A as Confined App (/melody/apps/id)
    K->>P: Execute /init from initramfs
    P->>P: Mount kernel FS, PnP coldplug modules, probe features
    P->>P: Mount persistent /melody (or run MelodyInstaller on blank disk)
    P->>S: Launch confirmed prebuilt generation (via XenoAtom.Melody.App)
    alt Ready and remains healthy through grace interval
        S-->>P: Generation-bound readiness + liveness
        P->>P: Confirm boot record durably
        S->>A: Spawn confined app reusing /usr/dotnet/shared/XenoAtom.Melody.App
    else Exit, timeout, or repeated failure
        P->>P: Stop generation cgroup, roll back to known-good or enter recovery
    end
```

## Kernel and Early System Contract

V1 uses a pinned distro kernel/module/firmware set. **No kernel/module compilation.** Inspect packages/config, then verify at boot:

| Area | Required Behavior |
| :--- | :--- |
| Kernel facilities | Include initial `/dev/console` and `/dev/null`; mount procfs, sysfs, devtmpfs, devpts, shm, run/private temp and cgroup v2; verify required controllers |
| Sandbox | Probe Landlock ABI (v6 minimum for the strict V1 profile), active LSM, seccomp, namespaces, `openat2`, and pidfds. Missing enforcement blocks untrusted apps; recovery may run trusted diagnostics only[^landlock] |
| Optional acceleration | Probe `io_uring` setup/opcodes and policy; use `epoll_pwait2` + ordinary I/O when unavailable. Probe EROFS only if the selected storage profile needs it |
| Storage and display | Validate actual mount support and DRM/KMS capabilities, not merely `uname`. Keep serial recovery if disks, firmware, or graphics fail |
| Clock | UTC RTC/virtual RTC initializes wall time; verify/report implausible time. Use monotonic clocks for deadlines. No NTP in V1 |
| Entropy | Provide kernel random devices; wait for initialized `getrandom` rather than inventing seeds. Include `virtio-rng` and its prebuilt driver in VM profiles |
| Network | Bring up loopback through rtnetlink in profiles that need it. External interfaces/DHCP/DNS management are deferred; QMP and virtio-serial do not require a guest network |

### Prebuilt Module Loading & Plug-and-Play Device Management

Initramfs images are assembled from declarative `mkinitfs`-style hardware and filesystem feature profiles (`base`, `virtio`, `nvme`, `ata`, `scsi`, `usb`, `hid`, `drm`, `network`, `ext4`, `vfat`, plus optional `drm-hw`, `btrfs`, `xfs`) defined in `InitramfsFeatureCatalog` and configured in `substrate.lock.json`.

- **Compressed modules preserved verbatim:** `KernelModulePlanner.BuildPackageSet` resolves feature globs plus transitive `modules.dep` hard dependencies and `modules.softdep` (`pre:`/`post:` via `modules.alias`) soft dependencies, packs the kernel's original compressed `.ko.gz`/`.ko.zst`/`.ko.xz` (or `.ko`) payloads without build-time decompression, and emits filtered `modules.dep`, `modules.alias`, `modules.softdep`, `modules.builtin`, and `modules.order` under `/lib/modules/<release>/`.
- **Kernel compression contract:** Melody targets Linux 6.12+ kernels with in-kernel module decompression (`CONFIG_MODULE_DECOMPRESS=y`), passing `MODULE_INIT_COMPRESSED_FILE` directly to `finit_module(2)`. If a prebuilt distro kernel (such as Alpine `v3.25` `linux-lts` `7.3.10-0-lts`, which sets `CONFIG_MODULE_COMPRESS_GZIP=y` without `CONFIG_MODULE_DECOMPRESS`) returns `EOPNOTSUPP`/`EINVAL`, `ModuleLoader` logs a one-time warning and streams `.ko.gz` or `.ko.zst` (using `.NET 11` `GZipStream`/`ZstandardStream` + `ArrayPool<byte>.Shared`) into a sealed read-only `memfd` before calling `finit_module(2)`. Release pairing, vermagic, and module signatures are always preserved (never force-loaded).
- **Plug-and-play coldplug & runtime hotplug (`DeviceManager`):** Stage 1 PID 1 subscribes to `NETLINK_KOBJECT_UEVENT` before performing a fast flat `/sys/bus/*/devices/*`, `/sys/class/*/*`, and `/sys/block/*` coldplug pass, autoloading drivers via prefix-indexed `MODALIAS` matching (`KernelModuleDatabase`) across multi-wave bus convergence (e.g., `virtio_pci` / `xhci_pci` → child `virtio_*` / `usb` / `hid` drivers) and on-demand filesystem probing (`fs-<fstype>` + `softdep` such as `ext4` → `crc32c`). PID 1 keeps polling kernel uevents throughout its supervision loop so newly plugged PCIe/USB/HID/network/storage devices load their drivers automatically at runtime without `/sbin/modprobe`, `mdev`, or `udev`.
- **Least-privilege `/dev` rights & symlinks (`DeviceNodeRules` / `DeviceNodePolicyApplier`):** Initramfs ships baseline `/etc/passwd`, `/etc/group` (`tty:5`, `disk:6`, `kmem:9`, `audio:18`, `video:27`, `input:97`, `render:98`, `kvm:99`, `plugdev:100`), and early `/dev` nodes. After `devtmpfs` mounts, `EarlySystemInit` and `DeviceManager` maintain `/dev/{fd,stdin,stdout,stderr}`, `/dev/virtio-ports/<name>`, `/dev/{char,block}/<M>:<m>`, sticky `1777` on `/tmp` and `/dev/shm`, and symlink-safe (`fchownat`/`fchmodat2` with `AT_SYMLINK_NOFOLLOW`) least-privilege node modes (`0666` for stateless pseudo-devices, `0660` for `video`/`render`/`input`/`audio`/`disk`/`plugdev`/`kvm`, fail-closed `0600 root:root` for `virtio-ports` and unrecognized nodes).

## Optional Offline Self-Hosting Contract (`melody.mode=selfhost`)

Boot-time OS compilation is **not required** for standard Melody OS images (`melody.mode=standard` / `dev`). When a developer opts into on-device self-hosting (`melody.mode=selfhost`) by shipping the optional `.NET 11 SDK`, `/melody/src`, and `/melody/packages`, MSBuild `Exec` uses `sh` on Unix[^exec], so the build graph remains audited and shell-free:

1. Ship first-party/generated sources, SDK/targeting packs for every TFM, build imports, generators, locked packages, assets and licenses. No sibling-checkout dependency.
2. Use a guest entry graph excluding host tools, native publishes, packaging and external-tool workloads. Skip the repository's MinVer task and inject recorded versions; no Git lookup.[^minver]
3. Ship a **`.nupkg` feed**, separate from writable expanded packages. Use locked restore, explicit config, no remote sources/plugins/credentials and guest `NuGetAudit=false`; audit during image construction. Qualify offline signature checks/trust stores rather than bypassing verification.
4. Invoke `/usr/dotnet/dotnet` directly for restore, build and framework-dependent staging. Keep RID/properties/artifacts paths consistent; build/publish use `--no-restore`. No solution-wide output-directory collision.[^restore]
5. Set `DOTNET_ROOT`, narrow `PATH`, writable `HOME`/`DOTNET_CLI_HOME`, `TMPDIR`, `NUGET_PACKAGES`, `NUGET_SCRATCH`. Disable telemetry, advertising updates, interactive first-run work and persistent build servers. Temp must support locks/Unix sockets.
6. Build tasks/generators execute code: use a worker with no network/device/admin grants, **not PID 1's authority**. Stop its descendants, validate outputs, then install into supervisor-owned generations.

Pin the image SDK despite repository `latestMinor` roll-forward. `InvariantGlobalization=true` belongs to `/init`; do not export invariant mode to SDK/apps. See [runtime requirements](05-graphics-and-runtime.md).

**Acceptance:** Empty guest cache, no shell/Git/network/native compiler: restore/build/run the managed generation and a user app, then repeat warm. Capture process launches to expose hidden tools.

## Generations and Recovery

- **Identity & integrity:** Prebuilt OS generations use content-addressed generation IDs (`dev-<hash8>` / `os-<hash8>`) and immutable content-addressed shared framework versions (`XenoAtom.Melody.App/0.1.0-g<hash8>/`). Each generation carries `generation-manifest.json` recording SHA-256 digests of every host file and every pinned shared framework assembly, verified by `GenerationStore.ValidateStagedTree` before launch (`System` uses `rollForward: "Disable"` to pin to its exact framework version). On persistent disks, `/melody/shared/XenoAtom.Melody.App/` mirrors every booted framework version without overwriting prior versions and symlinks them back into `/usr/dotnet/shared/XenoAtom.Melody.App/`, while newer boot images stage into `/melody/bin/gen-<newId>` as `pending` so rollback always runs the previous confirmed generation against its exact original framework closure. Opt-in self-host builds hash a frozen source snapshot plus options, manifests, SDK/RID, package/native locks, and generated inputs.
- **Durability:** Stage on the destination filesystem, validate, flush files/directories, then rename into `gen-<id>`. One atomic record tracks pending/confirmed/previous/attempts; two symlinks are not a transaction.
- **Activation:** Launch the resolved immutable generation, not mutable `current`. Confirm the inherited generation-bound readiness endpoint after required broker/display checks; deadlines account for cold/TCG boots.
- **Rollback:** Retain the confirmed generation, bound retries and handle later crashes. Stop/reap the old cgroup and release devices before restart. Test power loss during activation.
- **Limits:** Code/config rollback does not undo user state; avoid incompatible migrations. First-boot failure has no predecessor: enter immutable serial recovery (`status`, `logs`, `disks`, `install <dev>`, `rebuild`, `rollback`, `reboot`, `poweroff`).
- **PID 1 duties:** Reap all children/orphans, reset `SIGCHLD` to `SIG_DFL` before launching managed children (so musl/CoreCLR `Process.WaitForExit` does not fail with `ECHILD`), bound early logs, sync on shutdown, and use runtime-compatible signal handling. Watching System's pidfd alone is insufficient.
- **Prebuilt default & production split rootfs:** Standard and dev images split early boot from the OS payload: a tiny **~10 MiB** `zstd`-compressed boot initramfs (`initramfs.cpio.zst`, produced with `.NET 11` `ZstandardStream`, unpacking in ~200 ms) starts NativeAOT PID 1 `/init` in under 1 s, mounts the pure-C#-built read-only **EROFS** OS image (`melody-os.erofs`, `melody.os=auto`) at `/mnt/os`, and bind-mounts `/usr` read-only via `open_tree`/`mount_setattr`/`move_mount` so `.NET 11`, `XenoAtom.Melody.App`, and Mesa/LLVM demand-page directly from block storage instead of copying hundreds of megabytes into tmpfs RAM. Prebuilt generations boot to `DemoApp PASS` in ~3.5 s on QEMU WHPX without compiling on boot. Opt-in cold/warm offline self-hosting (`melody.mode=selfhost`, `OfflineBuildWorker` with `-m:1`, `NUGET_CERT_REVOCATION_MODE=offline`) also remains verified when sources and SDK are explicitly installed.

Build diagnostics are serial-first; a framebuffer banner cannot require Vulkan to report a broken build.

## Filesystem and Persistence

| Path | Ownership / Purpose |
| :--- | :--- |
| `/init`, `/lib*` | Bootstrap, its complete ELF loader/dependency closure, and boot modules in initramfs before disk mounts; preserve `/lib/modules/<release>` and `/lib/firmware` (directly or via usr-merge symlinks) |
| `/usr/dotnet/shared/Microsoft.NETCore.App` | Read-only pinned `.NET 11` base runtime (`host/` + `shared/Microsoft.NETCore.App/11.0.x/`) |
| `/usr/dotnet/shared/XenoAtom.Melody.App` | Read-only layered Melody OS shared framework (`0.1.0-g<hash8>/`: `XenoAtom.Melody`, `XenoAtom.Melody.Graphics`, `XenoAtom.Linux`, `XenoAtom.Interop.*`, `.runtimeconfig.json`, `.deps.json`) reused by `Melody.System` and all distributed user apps; mirrored immutably under `/melody/shared/XenoAtom.Melody.App/` on persistent installs so rollback always retains prior framework versions |
| `/usr/lib` | Read-only native libraries; preserve loader, Vulkan ICD, firmware, and module lookup paths |
| `/melody/bin`, `/melody/config`, `/melody/shared` | Supervisor-owned immutable OS generations (`gen-<id>/XenoAtom.Melody.System.dll` + `generation-manifest.json`), `boot-record.json`, approved policies, `install-manifest.json`, and persisted immutable `XenoAtom.Melody.App/<ver>/` copies |
| `/melody/apps/<id>` | Installed distributed user applications (`<Entry>.dll`, `.runtimeconfig.json`, trimmed `.deps.json`, app-private dependencies, and `melody-app.json`); isolated per app under Landlock |
| `/melody/state` | Persistent user/app data and bounded logs/dumps; private per component |
| `/melody/src`, `/melody/obj`, `/melody/packages` | Optional developer workspace directories used only when opt-in `melody.mode=selfhost` and the optional `.NET SDK` are installed |
| `/run`, `/tmp`, `/dev/shm` | Volatile/private mounts with explicit quotas and permissions |
| `/etc` | Minimal libc/runtime data as needed: passwd/group, hosts/NSS, CA certificates, timezone, `mke2fs.conf`, and loader configuration |

Initially retain the initramfs root with payload mounts beneath it; `pivot_root` is not available on initial rootfs. Tmpfs payload profiles are explicitly **nonpersistent**.

Durable V1 needs ownership, symlinks, case sensitivity, atomic rename and `fsync`. FAT32 is an ESP/archive carrier, not the build filesystem. First-boot installation is handled by `MelodyInstaller` (resolved in [Q5](07-open-questions.md#q5-persistent-storage-with-a-managed-builder)): `GptDiskFormatter` writes a pure-C# GPT table (`MelodyEFI` + `MelodyData`), triggers `BLKFLSBUF`+`BLKRRPART` via `LinuxBlockDevice`, invokes pinned Alpine `v3.25` `/sbin/mkfs.fat` and `/sbin/mke2fs` directly through `xenolinux_spawn` (zero `/bin/sh`), mounts Partition 2 onto `/melody`, migrates staged generations/symlinks, and writes `/melody/config/install-manifest.json`. Non-blank foreign disks are refused unless explicitly confirmed (`melody.install_force=1` or interactive `YES` in the recovery console); subsequent boots detect the Melody GPT layout and mount persistent storage directly without reformatting. Never auto-format state after a mount failure.

[^landlock]: [Linux 6.12 Landlock configuration and ABI probing](https://docs.kernel.org/6.12/userspace-api/landlock.html#kernel-support).
[^modules]: [Linux `finit_module` compression and version checks](https://man7.org/linux/man-pages/man2/finit_module.2.html).
[^exec]: [MSBuild `Exec` implementation](https://github.com/dotnet/msbuild/blob/main/src/Tasks/Exec.cs).
[^minver]: [MinVer's `MinVerSkip` setting](https://github.com/adamralph/minver#can-i-disable-minver).
[^restore]: [.NET restore configuration, caches, locks, audit, and artifact paths](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-restore).
