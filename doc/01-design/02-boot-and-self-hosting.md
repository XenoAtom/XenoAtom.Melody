# 02 — Boot Sequence & Self-Hosting

Ship Melody/first-party library C# sources, a pinned SDK, and the offline build closure. First boot builds the **managed OS generation** before launching it. The NativeAOT seed, shim, SDK, and native substrate are fixed inputs, not rebuilt by this step; include bootstrap source and native artifact provenance.

## Two Stages, Not Fixed PIDs

| Stage | Role |
| :--- | :--- |
| **PID 1: `Melody.Bootstrap` (`/init`)** | NativeAOT; mounts storage, loads approved prebuilt modules, supervises the build worker and System, reaps orphaned children, handles shutdown/recovery |
| **Stage 2: `Melody.System`** | CoreCLR child; broker, service supervision, device/display/input host and development UI. Its PID is not necessarily 2 |

PID 1's exit can panic Linux. NativeAOT may create threads before `Main`; use the same native spawn boundary as CoreCLR.

```mermaid
sequenceDiagram
    participant K as Prebuilt Linux kernel
    participant P as NativeAOT PID 1
    participant W as Isolated SDK build worker
    participant S as Melody.System
    K->>P: Execute /init from initramfs
    P->>P: Mount kernel FS, load prebuilt modules, probe features
    P->>P: Mount state, validate source snapshot and build identity
    alt No matching healthy generation
        P->>W: Offline restore + managed build + stage output
        W-->>P: Exit status, manifest, diagnostics
        P->>P: Validate and freeze candidate, persist pending activation
    end
    P->>S: Launch exact generation with readiness endpoint
    alt Ready and remains healthy through grace interval
        S-->>P: Generation-bound readiness + liveness
        P->>P: Confirm boot record durably
    else Exit, timeout, or repeated failure
        P->>P: Stop generation cgroup, select known-good or recovery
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
- **Kernel compression contract:** Melody targets Linux 6.12+ kernels with in-kernel module decompression (`CONFIG_MODULE_DECOMPRESS=y`), passing `MODULE_INIT_COMPRESSED_FILE` directly to `finit_module(2)`. If a prebuilt distro kernel (such as Alpine `v3.25` `linux-lts` `7.3.10-0-lts`, which sets `CONFIG_MODULE_COMPRESS_GZIP=y` without `CONFIG_MODULE_DECOMPRESS`) returns `EOPNOTSUPP`/`EINVAL`, `ModuleLoader` logs a one-time warning and streams `.ko.gz` using `ArrayPool<byte>.Shared` buffers into a sealed read-only `memfd` before calling `finit_module(2)`. Release pairing, vermagic, and module signatures are always preserved (never force-loaded).
- **Plug-and-play coldplug & runtime hotplug (`DeviceManager`):** Stage 1 PID 1 subscribes to `NETLINK_KOBJECT_UEVENT` before performing a fast flat `/sys/bus/*/devices/*`, `/sys/class/*/*`, and `/sys/block/*` coldplug pass, autoloading drivers via prefix-indexed `MODALIAS` matching (`KernelModuleDatabase`) across multi-wave bus convergence (e.g., `virtio_pci` / `xhci_pci` → child `virtio_*` / `usb` / `hid` drivers) and on-demand filesystem probing (`fs-<fstype>` + `softdep` such as `ext4` → `crc32c`). PID 1 keeps polling kernel uevents throughout its supervision loop so newly plugged PCIe/USB/HID/network/storage devices load their drivers automatically at runtime without `/sbin/modprobe`, `mdev`, or `udev`.
- **Least-privilege `/dev` rights & symlinks (`DeviceNodeRules` / `DeviceNodePolicyApplier`):** Initramfs ships baseline `/etc/passwd`, `/etc/group` (`tty:5`, `disk:6`, `kmem:9`, `audio:18`, `video:27`, `input:97`, `render:98`, `kvm:99`, `plugdev:100`), and early `/dev` nodes. After `devtmpfs` mounts, `EarlySystemInit` and `DeviceManager` maintain `/dev/{fd,stdin,stdout,stderr}`, `/dev/virtio-ports/<name>`, `/dev/{char,block}/<M>:<m>`, sticky `1777` on `/tmp` and `/dev/shm`, and symlink-safe (`fchownat`/`fchmodat2` with `AT_SYMLINK_NOFOLLOW`) least-privilege node modes (`0666` for stateless pseudo-devices, `0660` for `video`/`render`/`input`/`audio`/`disk`/`plugdev`/`kvm`, fail-closed `0600 root:root` for `virtio-ports` and unrecognized nodes).

## Offline, Shell-Free Build Contract

A working SDK does not make arbitrary projects shell-free: MSBuild `Exec` uses `sh` on Unix.[^exec] Support an audited managed graph:

1. Ship first-party/generated sources, SDK/targeting packs for every TFM, build imports, generators, locked packages, assets and licenses. No sibling-checkout dependency.
2. Use a guest entry graph excluding host tools, native publishes, packaging and external-tool workloads. Skip the repository's MinVer task and inject recorded versions; no Git lookup.[^minver]
3. Ship a **`.nupkg` feed**, separate from writable expanded packages. Use locked restore, explicit config, no remote sources/plugins/credentials and guest `NuGetAudit=false`; audit during image construction. Qualify offline signature checks/trust stores rather than bypassing verification.
4. Invoke `/usr/dotnet/dotnet` directly for restore, build and framework-dependent staging. Keep RID/properties/artifacts paths consistent; build/publish use `--no-restore`. No solution-wide output-directory collision.[^restore]
5. Set `DOTNET_ROOT`, narrow `PATH`, writable `HOME`/`DOTNET_CLI_HOME`, `TMPDIR`, `NUGET_PACKAGES`, `NUGET_SCRATCH`. Disable telemetry, advertising updates, interactive first-run work and persistent build servers. Temp must support locks/Unix sockets.
6. Build tasks/generators execute code: use a worker with no network/device/admin grants, **not PID 1's authority**. Stop its descendants, validate outputs, then install into supervisor-owned generations.

Pin the image SDK despite repository `latestMinor` roll-forward. `InvariantGlobalization=true` belongs to `/init`; do not export invariant mode to SDK/apps. See [runtime requirements](05-graphics-and-runtime.md).

**Acceptance:** Empty guest cache, no shell/Git/network/native compiler: restore/build/run the managed generation and a user app, then repeat warm. Capture process launches to expose hidden tools.

## Generations and Recovery

- **Identity:** Hash a frozen source snapshot plus options, manifests, SDK/RID, package/native locks and generated inputs. Concurrent edits belong to the next build.
- **Durability:** Stage on the destination filesystem, validate, flush files/directories, then rename into `gen-<id>`. One atomic record tracks pending/confirmed/previous/attempts; two symlinks are not a transaction.
- **Activation:** Launch the resolved immutable generation, not mutable `current`. Confirm the inherited generation-bound readiness endpoint after required broker/display checks; deadlines account for cold/TCG boots.
- **Rollback:** Retain the confirmed generation, bound retries and handle later crashes. Stop/reap the old cgroup and release devices before restart. Test power loss during activation.
- **Limits:** Code/config rollback does not undo user state; avoid incompatible migrations. First-boot failure has no predecessor: enter immutable serial recovery (`status`, `logs`, `disks`, `install <dev>`, `rebuild`, `rollback`, `reboot`, `poweroff`).
- **PID 1 duties:** Reap all children/orphans, reset `SIGCHLD` to `SIG_DFL` before launching managed children (so musl/CoreCLR `Process.WaitForExit` does not fail with `ECHILD`), bound early logs, sync on shutdown, and use runtime-compatible signal handling. Watching System's pidfd alone is insufficient.
- **Offline self-hosting verified:** Cold first-boot offline build (`OfflineBuildWorker` with `-m:1`, `NUGET_CERT_REVOCATION_MODE=offline`, no shell/Git/network/native compiler) builds, stages, and activates a confirmed generation on ext4, and warm reboot skips rebuilding when the confirmed generation matches source identity. Prebuilt fast-dev mode (`melody.prebuilt=1`, used by `melody-builder dev`) boots directly into a pre-staged generation for rapid iteration.

Build diagnostics are serial-first; a framebuffer banner cannot require Vulkan to report a broken build.

## Filesystem and Persistence

| Path | Ownership / Purpose |
| :--- | :--- |
| `/init`, `/lib*` | Bootstrap, its complete ELF loader/dependency closure, and boot modules in initramfs before disk mounts; preserve `/lib/modules/<release>` and `/lib/firmware` (directly or via usr-merge symlinks) |
| `/usr/dotnet`, `/usr/lib` | Read-only SDK/runtime and native libraries; preserve loader, Vulkan ICD, firmware, and module lookup paths |
| `/melody/src`, `/melody/obj` | Editable source and disposable build caches; isolated worker output |
| `/melody/packages` | Read-only local package feed; expanded packages live in the worker's writable cache |
| `/melody/bin`, `/melody/config` | Supervisor-owned immutable generations, boot record, approved policies |
| `/melody/state` | Persistent user data and bounded logs/dumps; private per component |
| `/run`, `/tmp`, `/dev/shm` | Volatile/private mounts with explicit quotas and permissions |
| `/etc` | Minimal libc/runtime data as needed: passwd/group, hosts/NSS, CA certificates, timezone and loader configuration |

Initially retain the initramfs root with payload mounts beneath it; `pivot_root` is not available on initial rootfs. Tmpfs payload profiles are explicitly **nonpersistent**.

Durable V1 needs ownership, symlinks, case sensitivity, atomic rename and `fsync`. FAT32 is an ESP/archive carrier, not the build filesystem. First-boot installation is handled by `MelodyInstaller` (resolved in [Q5](07-open-questions.md#q5-persistent-storage-with-a-managed-builder)): `GptDiskFormatter` writes a pure-C# GPT table (`MelodyEFI` + `MelodyData`), triggers `BLKFLSBUF`+`BLKRRPART` via `LinuxBlockDevice`, invokes pinned Alpine `v3.25` `/sbin/mkfs.fat` and `/sbin/mke2fs` directly through `xenolinux_spawn` (zero `/bin/sh`), mounts Partition 2 onto `/melody`, migrates staged generations/symlinks, and writes `/melody/config/install-manifest.json`. Non-blank foreign disks are refused unless explicitly confirmed (`melody.install_force=1` or interactive `YES` in the recovery console); subsequent boots detect the Melody GPT layout and mount persistent storage directly without reformatting. Never auto-format state after a mount failure.

[^landlock]: [Linux 6.12 Landlock configuration and ABI probing](https://docs.kernel.org/6.12/userspace-api/landlock.html#kernel-support).
[^modules]: [Linux `finit_module` compression and version checks](https://man7.org/linux/man-pages/man2/finit_module.2.html).
[^exec]: [MSBuild `Exec` implementation](https://github.com/dotnet/msbuild/blob/main/src/Tasks/Exec.cs).
[^minver]: [MinVer's `MinVerSkip` setting](https://github.com/adamralph/minver#can-i-disable-minver).
[^restore]: [.NET restore configuration, caches, locks, audit, and artifact paths](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-restore).
