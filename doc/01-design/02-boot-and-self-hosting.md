# 02 — Boot Sequence, Shared Runtime & Optional Self-Hosting

By default, Melody ships **prebuilt, verified managed OS assemblies** (`/melody/bin/gen-<id>/`) and the layered `.NET 11` shared framework (`/usr/dotnet/shared/XenoAtom.Melody.App/<version>/` on top of `Microsoft.NETCore.App`) straight in the OS image — booting directly without compiling source code or bundling the `.NET SDK`. Each image carries its own generation, which starts from the read-only image. Readiness confirmation and rollback also govern the generations that are added to a running image. With `melody.mode=selfhost`, `/melody/src` and the optional `.NET SDK`, the machine also [compiles Stage 2 itself](#optional-offline-self-hosting-contract-melodymodeselfhost).

## Two Stages, Not Fixed PIDs

| Stage | Role |
| :--- | :--- |
| **PID 1: `Melody.Bootstrap` (`/init`)** | NativeAOT; loads approved prebuilt modules, switches to the read-only root, mounts storage, activates the confirmed generation or [the setup or rescue mode](#setup-and-rescue-mode), reaps orphaned children, handles shutdown |
| **Stage 2: `Melody.System`** | CoreCLR child referencing `XenoAtom.Melody.App`: starts, connects and watches the [services and apps](../02-services/02-service-manager.md), each a confined process, and decides when the machine works and when it ends. It also does the opt-in build on the machine. It draws nothing and reads no device. Its PID is not necessarily 2 |

PID 1's exit panics Linux, which [keeps the kernel log](#failures-of-pid-1) and restarts. NativeAOT may create threads before `Main`; use the same native spawn boundary as CoreCLR.

```mermaid
sequenceDiagram
    participant K as Prebuilt Linux kernel
    participant P as NativeAOT PID 1
    participant S as Melody.System
    participant A as Services and apps
    K->>P: Execute /init from initramfs
    P->>P: Mount kernel FS, PnP coldplug modules, probe features
    P->>P: Switch to the read-only image or seal the all-in-one initramfs
    P->>P: Mount persistent /melody
    opt The disk is blank
        P->>S: Launch the setup mode, which prepares the disk
        S-->>P: restart
        P->>P: Mount persistent /melody
    end
    P->>S: Launch confirmed prebuilt generation (via XenoAtom.Melody.App)
    alt Ready before the grace deadline
        S->>A: Start each one in its sandbox
        S-->>P: alive, every 5 seconds
        S-->>P: ready, when all required services have worked for 30 seconds
        P->>P: Confirm boot record durably
    else Exit, timeout, or repeated failure
        P->>P: Stop generation cgroup, roll back to known-good or start the rescue mode
    end
```

## Kernel and Early System Contract

V1 uses a pinned distro kernel/module/firmware set. **No kernel/module compilation.** Inspect packages/config, then verify at boot:

| Area | Required Behavior |
| :--- | :--- |
| Kernel facilities | Include initial `/dev/console` and `/dev/null`; mount procfs, sysfs, devtmpfs, devpts, shm, run/private temp and cgroup v2; verify required controllers |
| Sandbox | Probe Landlock ABI (v10 minimum for confined components), active LSM, seccomp, namespaces, `openat2`, and [lifetimes bound to a pidfd](03-linux-uapi.md#process-lifetime). Missing enforcement blocks untrusted apps; recovery may run trusted diagnostics only[^landlock] |
| Optional acceleration | Probe `io_uring` setup/opcodes and policy; use `epoll_pwait2` + ordinary I/O when unavailable. Probe EROFS only if the selected storage profile needs it |
| Storage and display | Validate actual mount support and DRM/KMS capabilities, not merely `uname`. Keep serial recovery if disks, firmware, or graphics fail |
| Clock | UTC RTC/virtual RTC initializes wall time. [`melody.time`](../02-services/03-network-and-time.md#the-time) corrects it from the network, and never lets it be earlier than the build of the image. Use monotonic clocks for deadlines |
| Entropy | Provide kernel random devices; wait for initialized `getrandom` rather than inventing seeds. Include `virtio-rng` and its prebuilt driver in VM profiles |
| Network | Bring up loopback through rtnetlink in profiles that need it. [`melody.network`](../02-services/03-network-and-time.md#the-network) gives the network cards their addresses, and nothing waits for it at the boot. QMP and the serial console work without a network |

### Prebuilt Module Loading & Plug-and-Play Device Management

The kernel modules of an image are chosen by declarative `mkinitfs`-style hardware and filesystem feature profiles, defined in `InitramfsFeatureCatalog` and configured in `substrate.lock.json`:

| Features | Where |
| :--- | :--- |
| `base`, `watchdog`, `virtio`, `nvme`, `ata`, `scsi`, `usb`, `erofs`, `ext4`, `vfat` | Initramfs and system image: what finds and mounts the system image |
| `console` (USB keyboards, and the screen that the firmware has set up) | Initramfs and system image: for the [console of PID 1](#setup-and-rescue-mode) when there is no system image |
| `virtio-devices` (GPU, input, network, memory balloon, `virtiofs`), `hid` (also the driver of the power button), `drm`, `network` | Only the system image |
| `nvme-vmd` (disks behind a controller of Intel) | Only with [`--hardware`](#real-machines): initramfs and system image |
| `drm-hw` (graphics cards), `network-hw` (network cards, also at USB), `machine` (temperature, fans, battery, touchpads at I2C and SMBus) | Only with `--hardware`: the system image |
| `btrfs`, `xfs` | Optional, only the system image |

PID 1 only loads drivers of the initramfs, and mounts the system image as its root. All others are loaded by the [devices service](#devices-service).

- **Compressed modules preserved verbatim:** `KernelModulePlanner.BuildPackageSet` resolves feature globs plus transitive `modules.dep` hard dependencies and `modules.softdep` (`pre:`/`post:` via `modules.alias`) soft dependencies, packs the kernel's original compressed `.ko.gz`/`.ko.zst`/`.ko.xz` (or `.ko`) payloads without build-time decompression, and emits filtered `modules.dep`, `modules.alias`, `modules.softdep`, `modules.builtin`, and `modules.order` under `/lib/modules/<release>/`.
- **Kernel compression contract:** `ModuleLoader` first passes the compressed file to `finit_module(2)` with `MODULE_INIT_COMPRESSED_FILE`, which needs `CONFIG_MODULE_DECOMPRESS=y`. The pinned Alpine `linux-lts` kernels set `CONFIG_MODULE_COMPRESS_GZIP=y` without it and return `EOPNOTSUPP`/`EINVAL`. `ModuleLoader` then logs a one-time warning and streams `.ko.gz` or `.ko.zst` (using `.NET 11` `GZipStream`/`ZstandardStream` + `ArrayPool<byte>.Shared`) into a sealed read-only `memfd` before calling `finit_module(2)`. Release pairing, vermagic, and module signatures are always preserved (never force-loaded).
- **Plug-and-play coldplug & runtime hotplug (`DeviceManager`):** PID 1, and later the devices service, subscribes to `NETLINK_KOBJECT_UEVENT` before performing a fast flat `/sys/bus/*/devices/*` and `/sys/class/*/*` coldplug pass, autoloading drivers via prefix-indexed `MODALIAS` matching (`KernelModuleDatabase`) across multi-wave bus convergence (e.g., `virtio_pci` / `xhci_pci` → child `virtio_*` / `usb` / `hid` drivers) and on-demand filesystem probing (`fs-<fstype>` + `softdep` such as `ext4` → `crc32c`). So newly plugged PCIe/USB/HID/network/storage devices load their drivers at runtime without `/sbin/modprobe`, `mdev`, or `udev`. PID 1 closes its socket before it starts Stage 2. When it waits for a disk or a key after that, it opens a new one and reads `/sys` again.
- **Lost hotplug events:** PID 1 and the devices service each request 8 MiB with `SO_RCVBUFFORCE` (the kernel doubles it to 16 MiB; without `CAP_NET_ADMIN` the default stays). An overrun (`ENOBUFS`), truncated datagram or unparseable kernel message marks a loss and reading continues. Other receive errors stop the drain and also count as a loss. A poll makes at most 32,768 receive attempts, enough for a full queue.
  - Netlink can silently drop broadcasts until the queue empties. Only `EAGAIN` confirms it is empty. Each monitor coalesces losses, refreshes from sysfs after the drain at most once per second, and logs one warning per refresh. If a poll stops early, the refresh waits for the polls that empty the queue. When a flood does not let them within a second, it is done anyway and a final one stays pending.
  - A refresh loads drivers, updates the inventory and reapplies rights and symlinks.
- **Least-privilege `/dev` rights & symlinks (`DeviceNodeRules` / `DeviceNodePolicyApplier`):** Initramfs ships baseline `/etc/passwd`, `/etc/group` (`tty:5`, `disk:6`, `kmem:9`, `audio:18`, `video:27`, `input:97`, `render:98`, `kvm:99`, `plugdev:100`), and early `/dev` nodes. After `devtmpfs` mounts, `EarlySystemInit` and `DeviceManager` maintain `/dev/{fd,stdin,stdout,stderr}`, `/dev/virtio-ports/<name>`, `/dev/{char,block}/<M>:<m>`, sticky `1777` on `/tmp` and `/dev/shm`, and symlink-safe (`fchownat`/`fchmodat2` with `AT_SYMLINK_NOFOLLOW`) least-privilege node modes (`0666` for stateless pseudo-devices, `0660` for `video`/`render`/`input`/`audio`/`disk`/`plugdev`/`kvm`, fail-closed `0600 root:root` for `virtio-ports` and unrecognized nodes).

### Real Machines

`melody-builder` builds an image for a real machine with `--hardware`. An image for a VM has none of this, and its initramfs stays the same:

| Part | Where | Size |
| :--- | :--- | ---: |
| The features `nvme-vmd`, `drm-hw`, `network-hw` and `machine` | See the table above | 80 modules |
| The firmware of graphics and network cards: the groups `gpu-firmware` and `hardware` of `substrate.lock.json` | `/lib/firmware` of the system image | 245 MiB more than for a VM, with the modules and the Vulkan drivers |
| The updates for processors (`intel-ucode`, `amd-ucode`) | Only in the initramfs | 16 MiB |

**The updates for the processor come first in the initramfs**, and are not compressed: the kernel reads them before it can decompress anything. They are archives of their own (`InitramfsBuildOptions.ProcessorUpdates`). In a VM, the kernel does not load them.

#### A Stick for a Real Machine

`melody usb --name lab-pc` builds the development image for a real machine, as the file of a whole USB stick with both [copies of the system](#two-copies-of-the-system) and a data partition of 2 GiB. `melody-builder usb` does the same for the image of a release, which no PC can reach. The machine uses only the stick, and leaves its own disk as it is. Three things differ from the disk of a VM:

- **The first partition has the type Basic Data** (`EBD0A0A2-B9E5-4433-87C0-68B6B72699C7`), because Windows does not show an EFI system partition. Firmware starts the loader from both. `HasMelodyEsp` accepts both types.
- **`melody/machine.cfg` has `cmdline=console=tty0`.** The image itself has `console=ttyS0,115200` (ARM64: `ttyAMA0`). The last console is the one of PID 1, so its progress and its console are on the screen, and the messages of the kernel are also on a serial port, if there is one.
- **`melody/pairing.json` is the [pairing](04-capabilities-and-security.md#access-from-the-pc)** of the machine with the PC. It also has the name of the machine, which counts until somebody [sets another one](../02-services/09-settings.md#the-machine-itself). System moves it to `/melody/pairing.json` before the services start (`PairingImport`), where only root can read it. It writes zeros over the file on the stick before it deletes it. A new file on the partition replaces the pairing, so whoever has the stick can also pair the machine again. When `/melody` is only in memory, the file stays on the stick for the next start.

**The report:** The machine writes `melody/report.txt` to the first partition when no PC has connected for `melody.report_sec`, 60 seconds by default, after the start of the services (`MachineReport`). It has the network cards with their addresses, all hardware with [what is wrong with it](#devices-service), the services, and the last 200 warnings. So a machine without a network can be understood by putting its stick into a PC. The rescue mode writes it too, and it says there why the normal system does not run. A disk that is no stick gets none, because Windows would not show it, and neither does an image without `melody.devlink`.

### Devices Service

The service `melody.devices` (`XenoAtom.Melody.DevicesService`) does the work of `DeviceManager` in a [sandbox](04-capabilities-and-security.md#kernel-rights), with the same classes, and offers the contract `IDevices`. It is in the target `headless`. The services that open a device, such as [`melody.display` and `melody.input`](../02-services/06-display-and-input.md), wait for its condition `devices.ready`.

| Step | What it does |
| :--- | :--- |
| 1. Take over | Reads `/sys`, sets the owner, mode and links of all files that are already there, and removes the links to devices that are gone. It loads no driver, so nothing can hold this up |
| 2. Load drivers | Loads the drivers for all devices, and for those that appear behind them |
| 3. First pass ends | When no event came for 100 ms, or after 8 seconds: sets the condition `devices.ready` and answers its clients |
| 4. Events | Waits for the events of the kernel, handles them, and then shows the new state |

- **Events:** System opens the socket `uevents` before it starts the process, and a new one for each instance. So an instance misses nothing after its start, and step 1 finds what happened before.
- **A driver that hangs:** Nothing can end it. After 3 seconds the other devices go on without it, and the log has its name. When it ends later, its devices come as events. At the end of a first pass that took too long, the log names all drivers that have not started.
- **`WatchAsync`:** Every event of a subsystem gives a new state, also a `change` that alters no text, such as a monitor plugged into a card. After lost events, every subsystem with devices gives one. The files of the devices in a state already have their owner and mode.
- **Why a device does not work:** A card or a USB device can have a `Problem`: `no driver in this image`, `firmware is missing: rtl_nic/rtl8125b-2.fw`, or `the driver igb has failed: ETIMEDOUT (110)`. The last two come from the warnings of the kernel, which the service reads from `melody.log`. It does this, and looks up the names of PCI cards in `/usr/share/hwdata/pci.ids`, only when a client asks for `pci` or `usb`, so the start of the machine does not wait for it. Bridges and other devices that need no driver have no problem. `melody hardware` [shows all of them](../02-services/04-from-the-pc.md#look-at-the-machine).
- **Limits:** A message has at most 64 KiB, so a name is cut after 128 characters. When the devices of a subsystem still need more than 60 KiB, about 300 of them, `WatchAsync` fails with `Exhausted`, because a part of them would look like all. `ListAsync` gives them one by one.

## Optional Offline Self-Hosting Contract (`melody.mode=selfhost`)

Boot-time OS compilation is **not required** for standard Melody OS images (`melody.mode=standard` / `dev`). When a developer opts into on-device self-hosting (`melody.mode=selfhost`) by shipping the optional `.NET 11 SDK`, `/melody/src`, and `/melody/packages`, Stage 2 (`SystemCompiler`) compiles these sources while it works:

- **At its start,** it compares the sources with its own generation. When they differ, it compiles them in the background and starts the result as soon as its own generation is confirmed, so that there is always one to come back to.
- **On request,** `RebuildAsync` of the contract `ISelfHost` does the same at once. Only one build runs at a time. The answer has the last 16 KiB of what the build has written, or less when they do not fit into one message.
- **`TestSdkAsync`** of the same contract compiles a small program with the SDK and runs it, in the sandbox of a build. It needs neither sources nor packages, so it tells whether a build fails because of the SDK.
- **Its sources come from the paired PC:** System offers `ISelfHost` only in a development image. `WriteFilesAsync` takes what the PC has sent, and writes all files or none: into a copy of `/melody/src`, which then takes the place of the folder. A machine without the folder gets it. While a build runs, nothing is written. `MelodyDevice.SendSourcesAsync` of `XenoAtom.Melody.Remote` compares a folder of the PC with the machine and sends what is new or different, but nothing that a build has written, such as `bin` and `obj`. A file that the PC has deleted stays on the machine.
- **No loop:** The [record](#generations-and-recovery) keeps the generation that the machine has left last, because it failed or because somebody went back. It only starts again when somebody asks for it.
- **The sources decide:** A generation that `StartGenerationAsync` starts runs until its Stage 2 has compiled the sources.
- **The image needs a compiled Stage 2,** because nothing else can compile the first one.
- **How long it takes:** In a VM with 4 processors, a build takes about 40 seconds, and its result runs 2 seconds later. To send one changed file takes 2 seconds. The feed has 25 packages (42 MiB). While it works, the build needs about 200 MiB of the disk.
- **No option of the builder makes such an image yet.** The SDK has to be in `/usr/dotnet` of the image, and the packages on the data partition.

MSBuild `Exec` uses `sh` on Unix[^exec], so the build graph remains audited and shell-free:

1. Ship first-party/generated sources, SDK/targeting packs for every TFM, build imports, generators, locked packages, assets and licenses. No sibling-checkout dependency.
2. Use a guest entry graph excluding host tools, native publishes, packaging and external-tool workloads. Skip the repository's MinVer task and inject recorded versions; no Git lookup.[^minver]
3. Ship a **`.nupkg` feed**, separate from writable expanded packages. Use locked restore, explicit config, no remote sources/plugins/credentials and guest `NuGetAudit=false`; audit during image construction. Qualify offline signature checks/trust stores rather than bypassing verification.
4. Invoke `/usr/dotnet/dotnet` directly for restore, build and framework-dependent staging. Keep RID/properties/artifacts paths consistent; build/publish use `--no-restore`. No solution-wide output-directory collision.[^restore]
5. Set `DOTNET_ROOT`, narrow `PATH`, writable `HOME`/`DOTNET_CLI_HOME`, `TMPDIR`, `NUGET_PACKAGES`, `NUGET_SCRATCH`. Disable telemetry, advertising updates, interactive first-run work and persistent build servers. Temp must support locks/Unix sockets.
6. Build tasks/generators execute code: use a worker (`IsolatedBuildWorker`) with no network/device/admin grants, **not the authority of Stage 2**. Stop its descendants, validate outputs, then install into supervisor-owned generations. When the sources have changed during the build, nothing is installed.
7. The worker compiles System, but no services: a generation without `boot-plan.json` starts the services of the image, with the rights that the image grants. When the image has none either, System goes on without services and says so in the kernel log.

Pin the image SDK despite repository `latestMinor` roll-forward. `InvariantGlobalization=true` belongs to `/init`; do not export invariant mode to SDK/apps. See [runtime requirements](05-graphics-and-runtime.md).

**Acceptance:** Empty guest cache, no shell/Git/network/native compiler: restore/build/run the managed generation and a user app, then repeat warm. Capture process launches to expose hidden tools.

## Generations and Recovery

- **Identity & integrity:** Prebuilt OS generations use content-addressed generation IDs (`dev-<hash8>` / `os-<hash8>`) and immutable content-addressed shared framework versions (`XenoAtom.Melody.App/0.1.0-g<hash8>/`). Each generation carries `generation-manifest.json` recording its architecture and SHA-256 digests of every host file and every pinned shared framework assembly, verified by `GenerationStore.ValidateStagedTree` before launch (`System` uses `rollForward: "Disable"` to pin to its exact framework version). Opt-in self-host builds hash a frozen source snapshot plus options, manifests, SDK/RID, package/native locks, and generated inputs.
- **A generation belongs to its image:** The generation of an image starts from `/mnt/os/melody/bin/gen-<id>`, and nothing of it is copied to the disk. `/melody/bin` only has generations that were added to a running image, such as one compiled there. Each image has a record of its own, `boot-record.<id of its generation>.json`, so one image never starts the System of another one on its own runtime.
- **A deployed generation comes from the PC:** System writes it below `/melody/bin` and `/melody/shared`, first as `.deploy-*`, which PID 1 never starts, and renames it when it is complete and its manifest is right. The empty file `.deployed` in its folder says so. System refuses a generation whose image is not [for development](../02-services/04-from-the-pc.md#who-gets-in), because no PC could reach the machine after it, and one for another architecture. Before the next one is written, System deletes the folders that have this file, except those that run or that a boot record can start. 32 MiB of the disk stay free, and when the copy fails, nothing of it stays. The state of the deployment is in `/run/melody/deployment.json`, because the System that starts it is not the one that ends it.
- **An unconfirmed deployed generation ends with the boot:** Only the PC can confirm it, and `/run/melody/deployment.json` is in memory. So after a power cut or a restart by the watchdog, PID 1 does not start it again, but the confirmed one. This also holds for the first 30 seconds after the PC has confirmed it, because PID 1 stores it only when Stage 2 [says that it is ready](#link-between-pid-1-and-stage-2). A new System that finds no such file, or one about another deployment, goes back as well. For the same reason, `StartGenerationAsync` refuses a deployed generation that no PC has confirmed. When the generation from before does not start any more either, the new one stays, and its deployment counts as undone.
- **Durability:** Stage on the destination filesystem, validate, flush files/directories, then rename into `gen-<id>`. The record of the image tracks pending/confirmed/previous/rejected/attempts; two symlinks are not a transaction.
- **Activation:** Launch the resolved immutable generation, not mutable `current`. PID 1 confirms it when Stage 2 [says that it is ready](#link-between-pid-1-and-stage-2): the required services have then worked for 30 seconds.
- **Rollback:** Retain the confirmed generation, bound retries and handle later crashes. A generation that fails `melody.max_attempts` times in a row (3 by default, for this boot) gives way to the previous one of the same image, and at last to the one inside the image. When that one fails too, PID 1 starts the [rescue mode](#setup-and-rescue-mode) with the reason. A copy of the system [on trial](#a-copy-on-trial) gets one attempt instead. Before a restart, PID 1 [kills and removes the cgroups](03-linux-uapi.md#process-lifetime) of Stage 2 and of its components, which releases their devices. Test power loss during activation.
- **Failures in a row:** Stage 2 fails when it is not ready in time, hangs, or ends without being asked to. The next failure continues the row, also after a restart. The row ends when Stage 2 has run for 10 minutes, when it runs while the machine is asked to stop, or when somebody asks for this generation with `StartGenerationAsync` of the contract `IServices`. It also ends when somebody leaves the rescue mode or the [console of PID 1](#setup-and-rescue-mode), because they have seen what is wrong. To be ready is not enough: a Stage 2 that ends one minute after each start would start for ever.
- **Limits:** Code/config rollback does not undo user state; avoid incompatible migrations.
- **PID 1 duties:** Watch Stage 2 through its pidfd and its [link](#link-between-pid-1-and-stage-2), reap orphans, [log](#logs), count [boots that failed](#failures-of-pid-1), sync on shutdown, and use runtime-compatible signal handling. The kernel reaps the processes that Melody starts, so `waitid(P_ALL)` only returns orphans.
- **Size of PID 1:** `init` has 6,009,104 bytes on x64, from 2,856 lines of C# in `XenoAtom.Melody.Bootstrap`. It had 6,428,080 bytes and 2,524 lines when it still received crashes, prepared disks, loaded all drivers and compiled Stage 2. Code that came after that is for the [link](#link-between-pid-1-and-stage-2), the [trial of an update](#a-copy-on-trial), the [watchdog](#hangs), the [two modes](#setup-and-rescue-mode) and the [count of failed boots](#failures-of-pid-1).
- **Prebuilt default & production split rootfs:** Standard and dev images split early boot from the OS payload: a tiny **~8 MiB** `zstd`-compressed boot initramfs (`initramfs.cpio.zst`, produced with `.NET 11` `ZstandardStream`, unpacking in ~200 ms) starts NativeAOT PID 1 `/init` in under 1 s, and switches to the pure-C#-built read-only **EROFS** OS image (`melody-os.erofs`, `melody.os=auto`) as its root, so `.NET 11`, `XenoAtom.Melody.App`, and Mesa/LLVM demand-page directly from block storage instead of copying hundreds of megabytes into tmpfs RAM. A prebuilt generation starts without compiling anything. Opt-in cold/warm offline self-hosting (`melody.mode=selfhost`, `IsolatedBuildWorker` with `-m:1`, `NUGET_CERT_REVOCATION_MODE=offline`) also remains verified when sources and SDK are explicitly installed.

Build diagnostics are serial-first; a framebuffer banner cannot require Vulkan to report a broken build.

## Setup and Rescue Mode

The normal system needs a prepared disk and a generation that works. Without them, Stage 2 starts with fewer services, and PID 1 has a console for the case that nothing else runs.

```mermaid
flowchart TB
    A["PID 1: first mounts, drivers of the disk,<br/>read-only root"] --> B{"/melody?"}
    B -->|"mounted"| N["Normal system"]
    B -->|"not prepared yet"| S["<b>Setup mode</b>"]
    S -->|"disk prepared: restart"| B
    B -->|"cannot be mounted"| T{"Copy on trial?"}
    N -->|"every generation<br/>has failed"| T
    T -->|"yes"| O["Restart with the other copy"]
    T -->|"no"| R["<b>Rescue mode</b>"]
    R -->|"asks for the normal system"| B
    R -->|"has failed 3 times in a row"| X["<b>Console of PID 1</b>"]
    S -->|"has failed 3 times in a row"| X
```

- **Both modes are [targets](../02-services/02-service-manager.md#targets) of the image,** `setup` and `rescue`, with only the services for the log, the crashes, the devices, the disks, the network and the input, which reads the power button. They have neither display nor apps. They always run the generation inside the read-only image, which nothing on the machine can change. PID 1 says so with `MELODY_TARGET`, which wins over `melody.target`, and gives the disk in `MELODY_SETUP_DISK` or the reason in `MELODY_RESCUE_REASON`.
- **Setup mode:** The disk of `melody.install` has no file system of Melody. `/melody` is in memory. Stage 2 asks `melody.storage` to [prepare the disk](#preparing-a-disk), and PID 1 then mounts it and starts the normal system. When the disk has to stay as it is, or the preparation has not gone on for 10 minutes, Stage 2 writes the reason on the console and waits for somebody. PID 1 lets it prepare the disk once: when the disk still has no file system of Melody after that, the rescue mode starts.
- **Rescue mode:** Every generation has failed, the disk cannot be used, the last [3 boots failed](#failures-of-pid-1), or somebody asks for it with `melody.recovery=1`. Stage 2 writes the reason on the console, and again when a driver of a graphics card has taken the screen over, because then only the last lines stay (`MaintenanceHost`). The services run, so a PC can still read the log and the crashes: in a development image, `melody.devlink` runs in both modes too. Nothing can be deployed there, because the generation inside the read-only image always runs. When the disk cannot be mounted, `/melody` is in memory.
- **Back to the normal system:** `StartGenerationAsync` starts it at once. After a restart (also with Ctrl+Alt+Del) or the power button, the next start is a normal one with all attempts. Only [kernel panics](#failures-of-pid-1) still count when `/melody` is in memory, because their records would be lost. `retry` in the console of PID 1 then starts the normal system.
- **Console of PID 1:** Stage 2 has failed 3 times in a row in one of these modes, the read-only root is not available, the last [4 boots failed](#failures-of-pid-1), or somebody asks for it with `melody.recovery=console`. It needs no other process, and nothing on the disk can change it. It uses `/dev/console`, which is the last `console=` of the kernel command line. For `console=tty0`, PID 1 first loads the drivers for a USB keyboard and for the screen of the UEFI firmware (built into the kernel for x64). One that hangs delays the console by 5 seconds at most. The commands:

| Command | What it does |
| :--- | :--- |
| `status` | Shows the mode, the generations with their failures, the copy of the system and the drivers |
| `log`, `log warnings` | Shows the [latest messages](#log-service) of this boot |
| `rollback` | Starts the previous generation, or [the other copy](#a-copy-on-trial) of the system |
| `retry` | Tries the normal system again |
| `reboot`, `poweroff` | Ends the machine. The failures of the generations do not count any more, but kernel panics do |

## Link Between PID 1 and Stage 2

Stage 2 decides when it works and when the machine ends. PID 1 only watches it. Both talk over one `SOCK_SEQPACKET` socket, descriptor 3 of Stage 2 (`SystemLink`). A message is a short ASCII text, so that PID 1 needs neither JSON nor RPC. PID 1 ignores a text that it does not know.

| Message | From | Meaning |
| :--- | :--- | :--- |
| `alive` | Stage 2 | It works. It says so every 5 seconds, from the loop that also manages the [services](../02-services/02-service-manager.md) |
| `ready <generation>` | Stage 2 | Everything works. PID 1 confirms the generation, and the copy on trial |
| `restart <generation>` | Stage 2 | It has ended everything, and PID 1 starts this generation |
| `restart` | Stage 2 | It has ended the [setup or rescue mode](#setup-and-rescue-mode), and PID 1 chooses as at the start of the machine |
| `reboot`, `poweroff` | Stage 2 | It has ended everything, and PID 1 restarts the machine or switches it off |
| `reboot`, `poweroff`, `stop` | PID 1 | Stage 2 has to end, because the machine or only Stage 2 ends |

- **Ready:** All [required services](../02-services/02-service-manager.md#targets) have worked for `melody.confirm_sec` without a break. In the target `desktop`, these are the display and the input. A service that needs a new start in this time starts the count again. An orderly end confirms at once when everything works at that moment, whoever asks for it, so that a short session is no failure. PID 1 reads this message also when it has asked for the end itself. In the setup and rescue mode, PID 1 confirms no generation.
- **A required service that has failed for good** ends Stage 2 with an error, and the rules for its [failures](#generations-and-recovery) decide what starts next.
- **Hangs:** After the first `alive`, PID 1 waits at most 30 seconds for the next message. Then it aborts Stage 2, which leaves a [crash report](#crash-reports) with what each thread did, and starts it again. It only counts the time in which it ran itself, so that a virtual machine that was paused does not lose its Stage 2.
- **End:** After its message, PID 1 gives Stage 2 15 seconds: 10 of them for the services. Then it kills what still runs.
- **Another generation:** `StartGenerationAsync` of `IServices` and a [build on the machine](#optional-offline-self-hosting-contract-melodymodeselfhost) lead to `restart`. PID 1 first shows the shared frameworks that were added to `/melody/shared` meanwhile, because the generation can need one of them. Then it gives the generation all its attempts. A new one that asks for itself before it was ready gets no more of them, because it could do so for ever. When it finds the generation missing or incomplete, it logs a warning and starts the same one again.
- **Power button and Ctrl+Alt+Del:** [`melody.input`](../02-services/06-display-and-input.md#the-input) reads both and asks Stage 2 to end everything, which then sends `poweroff` or `reboot`. While this service does not have the keyboard, the kernel tells PID 1 about Ctrl+Alt+Del.

## Logs

PID 1 and Stage 2 log with `XenoAtom.Logging`. `SystemLog.Start` configures the writers of a process:

| Writer | Process | Content | Purpose |
| :--- | :--- | :--- | :--- |
| Console | Both | Every message | Serial output |
| Memory | Both | The latest 512 KiB | `log` in the [console of PID 1](#setup-and-rescue-mode) shows those of PID 1 when the kernel log cannot be read |
| `/dev/kmsg` | Both | `Info` and above; up to 5 KiB per message, continuations indented | One log with the messages of the kernel, which the [log service](#log-service) stores. Its end survives a panic |

- **Synchronous:** A message is with every writer when the call returns, so the last one before a crash is not lost in a queue. It stays in the kernel log until the log service stores it, now or from a copy in the next boot.
- **Name:** The kernel log shows `melody-init` for PID 1 and `melody-system[604]` for Stage 2, with its process id, because it can start several times in one boot.
- **Never required:** A writer that cannot be opened is left out. A writer that fails does not stop the others, and no failure of the log reaches the boot.
- **Steps:** `BootEvents` numbers the steps of a boot. The number follows the category (for example, `[bootstrap] #4`) on the console and in the kernel log, so a crash report shows how far the boot came.

### Log Service

The service `melody.log` (`XenoAtom.Melody.LogService`) stores the messages of PID 1, Stage 2, the kernel and the services in one SQLite database, `system.db` in its state directory `/melody/state/melody.log`. It is a [service](../02-services/01-writing-a-service.md) as any other, in a process of its own, so that no fault of the storage or of SQLite reaches Stage 2. It offers the contract `ILog`. PID 1 does not know that it exists.

```mermaid
flowchart LR
    I["PID 1"] -->|"messages"| K["Kernel: /dev/kmsg"]
    S["Stage 2"] -->|"messages"| K
    K --> L["melody.log"]
    S -->|"starts, asks, stops"| L
    L --> D[("/melody/state/melody.log/system.db")]
    I -.->|"copy, while Stage 2 does not run"| E["/melody/early-log"]
    E -.->|"read at the next boot"| L
```

- **Start:** Stage 2 starts it with the other services. If it ends, Stage 2 starts it again as any other service. Stage 2 never waits for it to start, and goes on without it.
- **Sources:** Each process of a service gets a `SOCK_SEQPACKET` pair of its own. Stage 2 creates the pair and tells the log service which process has it, so a source cannot claim to be another one. Stage 2 also keeps the receiving end until the process has ended and the log service has stored everything: messages wait there before the log service starts and while it restarts.
- **No loss after a crash:** The service only peeks at the packets of a source, commits their messages, and then removes them from the socket. If it ends in between, the next process finds them again, and at most stores a few hundred messages twice. Its clients wait after each start until Stage 2 has given it all sources again, so that no query misses what still waits in a socket. It commits after 256 waiting messages of a source or 128 KiB, so that the socket does not fill up.
- **Never blocks:** A source does not wait for the service. When its socket is full, the next packet that fits reports how many messages were lost. A source may store 10,000 messages in 30 seconds. The service reports losses and skipped messages at the end of the window, when the source closes or at shutdown.
- **Threads:** The loop of the service only waits for messages and clients. All work with SQLite, which waits for the disk, runs on another thread in small steps, one at a time: a turn reads up to 256 messages of each source, so none of them delays the others.
- **Clients:** A query gives the latest messages of each source in the order of their time, at most 1,000, and with all that were written before the call. A client gets them in small parts, and only as fast as it asks. Between two parts, new messages are stored. A client that follows the log and is so slow that its next messages were removed gets an error. A client can have 8 streams open, and all together 64. A text that does not fit into a message of the connection is cut, and its end says so.
- **Own messages:** What the service itself logs goes directly to its store. Why the store does not work, such as a full disk, goes to the kernel log, and so do the last words of .NET when the service crashes: Stage 2 connects its error output to `/dev/kmsg`, which no other service gets. The same reason comes again only after 10 minutes, because the service stores the kernel log too, and a message about each failure would cause the next one.
- **Kernel log:** Stage 2 passes `/dev/kmsg` open for reading. The service stores the messages of the kernel, of PID 1 and of Stage 2 from `Info`, each with a limit of its own. It decodes the bytes that `/dev/kmsg` escapes and joins the lines of one message: a message of a process is complete when its next one begins, or 200 ms after its last line. It commits the kernel sequence number with the messages, and never a number inside a message, so a restart neither loses nor repeats one, even after trimming.
- **Stop:** When the machine stops, Stage 2 ends the log service after all others. It stores what is left, for at most 1 second, and marks the boot as ended. A boot without that mark did not end normally, or never started the service. When the service starts again in the same boot, it removes the mark.
- **Stage 2 ends first:** When Stage 2 crashes, or ends although the boot goes on, such as for a rebuild, the service sees that its connection is closed. It reads until every source is closed, for at most 1 second, commits and ends. It runs in a cgroup of its own, `/sys/fs/cgroup/melody-last`: the kernel does not kill it with Stage 2, and PID 1 gives the processes there 2 seconds before it kills them and starts Stage 2 again. The next service continues after the last number.
- **Copy of PID 1:** No service stores what PID 1 says while Stage 2 does not run. So PID 1 copies the kernel log to `/melody/early-log/<boot id>.txt` when it has mounted `/melody`, each time Stage 2 has ended, before each prompt of its console, and just before a reboot. It does so every 10 seconds too while it waits for a build, for Stage 2 to be ready, or for a command, and when it cannot continue. After the first copy it only adds the new records, so the file keeps those that the kernel overwrites, and it writes nothing if there are none. A write that fails is done again the next time, without touching the records before. Past 8 MiB PID 1 starts the file again with what the kernel still has. It keeps the latest four boots. The first line has the version of the format, the boot, the kernel and the start in Unix milliseconds. The records follow as `/dev/kmsg` gives them.
- **Import:** After its start, the service adds the records of these copies that it does not have, in parts. A query waits for them. The copy of the running boot comes last: after a long stay in the console of PID 1, it has what the kernel log lost. The service then continues in the kernel log. It keeps the row of a boot as long as its copy exists, so that a copy whose messages were removed does not come back.
- **Confinement:** It runs as user 901 in the sandbox of all services, without network and with 96 MiB of memory. It can write only in its state directory, which no app can read. The right `ReadKernelLog` gives it the kernel log and `/melody/early-log`, where only PID 1 writes.

| Property of the database | Choice | Reason |
| :--- | :--- | :--- |
| Journal | Write-ahead log, exclusive lock | Few flushes, and no shared memory: only the service opens the file |
| Flushes | `synchronous=NORMAL`, and `FULL` for the start of a boot and for errors. A checkpoint flushes outstanding commits after 10 seconds, even if logging goes quiet | A power failure or a panic can undo the commits since the last flush, but does not damage the database |
| Transactions | At most one per second, at once after an error or 256 messages of a source. Ten per second while somebody follows the log | Each message on its own would wear the disk. A follower gets a message after its commit |
| Size | 256 MiB on a disk, 16 MiB in memory, and at most a tenth of the file system. The oldest messages go first | Freed pages are used again, so the file needs no vacuum |
| Damage | The file is renamed to `system.db.damaged` and a new one starts | A log must not stop the logging |

In a stateless boot the database is in memory, and lost at the restart. So is it in the setup mode. The normal system then starts a new database on the new disk, with all messages of this boot that the kernel log still has, also those of the setup mode.

In the [console of PID 1](#setup-and-rescue-mode), `log` reads the kernel log and works without the service. It shows the last 100 messages of this boot: what PID 1, Stage 2 and the kernel said before the failure. `log warnings` shows only warnings and errors. The console has no access to the boots before. The rescue mode and the normal system have it with the contract `ILog`: on the PC, `melody logs --boot -1` shows the boot before this one, and the tool `service_log` does the same [for an agent](06-build-qemu-and-mcp.md#qmp-and-mcp).

### Failures of PID 1

When PID 1 ends, the kernel panics, saves the end of its log and restarts after 10 seconds:

1. PID 1 writes an unhandled exception to `/dev/kmsg` before it ends. It never stays without something that runs: only when nobody can type in its console, it waits for Ctrl+Alt+Del or the power button. For a native fault, the kernel logs the address and the offset in `init`.
2. On UEFI machines, the kernel writes the last 10 KiB or more of its log to the firmware variables (`efi-pstore`). PID 1 loads that module first, because Alpine leaves it disabled.
3. PID 1 of the next boot counts the panics in `/sys/fs/pstore`. The kernel cuts its log into records, and exactly one record of each panic begins with `Panic#<n> Part1`. An oops does not count, because the boot can go on after it.
4. The [crash service](#kernel-panics) makes a report of each panic, and erases the records when a boot has succeeded. So their number is the number of boots in a row that failed. In an image without this service nobody erases them, and after four panics each start ends in the console of PID 1.
5. A [hang](#hangs), and a panic that the firmware cannot store, leave no trace. So PID 1 also counts each start in the [boot record](#generations-and-recovery), before anything of the normal system runs, and sets the number back when the system works. A power cut in this time counts too. The start does not count when the rescue mode or the console is ready, or when somebody ends the machine. This needs `/melody` on a disk, and the drivers of the disk are loaded before PID 1 can read the number. The larger of both numbers decides:

| Failed boots in a row | What PID 1 does |
| :--- | :--- |
| 1 or 2 | Boots normally |
| 3 | Starts the [rescue mode](#setup-and-rescue-mode), without spending an attempt of a generation |
| 4 | Opens its console with only the drivers for a USB keyboard and the screen, because another driver may be the reason |
| 5 or more | Opens its console without any driver, because one of these may be the reason too. A serial port and a built-in keyboard work |

They count until a system works. An orderly end of the rescue mode also erases them, if `/melody` is on a disk: somebody has seen what is wrong. `retry` in the console continues the boot with all drivers. A copy of the system on trial ignores the count, because the failures before it are those of the other copy.

| Kernel parameter | Effect |
| :--- | :--- |
| `panic=10 printk.devkmsg=on log_buf_len=2M` | Set by the builder: restart after a panic, do not limit the rate of `/dev/kmsg`, and keep 2 MiB of the kernel log for the log service. The kernel needs 10.5 MiB of memory for it, because it reserves descriptions for many short records |
| `module.sig_enforce=1` | Set by the builder: the kernel loads only [modules that its own package has signed](04-capabilities-and-security.md#kernel-rights). It refuses all others with `EKEYREJECTED`, also from PID 1 |
| `watchdog.stop_on_reboot=0` | Set by the builder: the [watchdog](#hangs) also covers a restart that hangs. The drivers for Intel and AMD would stop it when the restart begins |
| `<module>.<option>=<value>` | An option for a driver, such as `usbcore.autosuspend=-1`. The kernel gives it to a driver that is built in, and whoever loads a module, PID 1 or `melody.devices`, passes it on and writes it into the log. As with `modprobe`, `-` and `_` are the same in the name of the module, quotes keep a value with spaces together, and a module does not start with a value that it refuses |
| `efi_pstore.pstore_disable=1` | Never write to the firmware variables, for a machine whose firmware does not support it. A panic then leaves no record there, and only the boot record counts it |
| `melody.grace_sec=N` | How long Stage 2 may take until it is [ready](#link-between-pid-1-and-stage-2) (90 seconds by default) |
| `melody.confirm_sec=N` | How long everything has to work before Stage 2 is ready (30 seconds by default). It is at most half of `melody.grace_sec` |
| `melody.report_sec=N` | How long a PC has time to connect before a machine that runs from a stick writes its [report](#a-stick-for-a-real-machine) (60 seconds by default) |
| `melody.target=<name>` | The [target](../02-services/02-service-manager.md#targets) whose services start, instead of the default one of the image |
| `melody.name=<name>` | This [machine name](../02-services/09-settings.md#the-machine-itself) overrides the setting and the pairing for this boot. A change to the saved name takes effect at the next start without the parameter. |
| `melody.set=<group>:<path>=<value>` | The value of a [setting](../02-services/09-settings.md) of a service, once for each setting, such as `melody.set=melody.time:servers=10.0.2.2:1123` |
| `melody.strict=1` | A development image treats [packages](../02-services/05-packages-and-updates.md#who-may-install-what) as a release image does: it runs none from the paired PC |
| `melody.max_attempts=N` | How often this boot starts a generation that fails, 1 to 10 (3 by default). The [failures in a row](#generations-and-recovery) are counted across boots, the limit is not stored |
| `melody.recovery=1` | Start the [rescue mode](#setup-and-rescue-mode) once per boot instead of the normal system |
| `melody.recovery=console` | Open the console of PID 1 once per boot, after mounting `/melody` and before starting Stage 2. `retry` continues |
| `melody.install=<disk>` | The disk for `/melody`, such as `/dev/vda`. The setup mode [prepares](#preparing-a-disk) it when it is blank. With `auto`, it is the disk of the copy that runs, or otherwise the only other one that can be written |
| `melody.install_force=1` | With the exact name of the disk in `melody.install`, the setup mode may erase its data. It has no effect with `auto`, and none on a disk that has the partitions of Melody or cannot be read |
| `melody.watchdog_sec=N` | How long PID 1 may stay silent before the [watchdog](#hangs) resets the machine, 5 to 600 seconds (20 by default). `0` leaves the watchdog off |
| `melody.test_crash=managed` or `native` | Crash PID 1 on purpose instead of starting Stage 2, to test all this |
| `melody.test_crash=hang` | Stop PID 1 for ever instead of starting Stage 2, to test the watchdog |
| `melody.test_crash=kernel` | Make the kernel panic one second after Stage 2 is ready, once per boot |
| `melody.test_crash=kernel-start` | Make the kernel panic before Stage 2 is ready, in each mode, to test what [several panics in a row](#failures-of-pid-1) lead to |
| `melody.test_crash=system-start` | Crash Stage 2 on purpose before it is ready, each time, to test the [console of PID 1](#setup-and-rescue-mode) |
| `melody.test_crash=system-start-normal` | The same, but the setup and the rescue mode work |
| `melody.test_crash=system-hang` | Stage 2 never gets ready, to test that PID 1 stops it after `melody.grace_sec` |
| `melody.test_crash=system-freeze` | Block the loop of Stage 2 one second after it is ready, once per boot, to test that PID 1 aborts it |
| `melody.test_crash=system-ready` | Crash Stage 2 on purpose one second after it is ready, once per boot, to test its restart and the [crash reports](#crash-reports) |
| `melody.test_crash=system-ready-always` | The same after each start, also in the rescue mode |
| `melody.test_crash=update-N` | Stop an [update](#writing-the-other-copy) for ever after its step N, or after the order with `update-6`, to cut the power there |
| `melody.test_crash=package-<step>` | In a development image, hold each change of the [installed packages](../02-services/05-packages-and-updates.md#who-may-install-what) after the step `extracted`, `stored`, `applied` or `named`, to cut the power there |
| `melody.test_crash=services` | Kill the [log](#log-service), [crash](#crash-reports) and [devices](#devices-service) services one second after Stage 2 is ready, once per boot, to test that nothing is lost until they run again |
| `melody.test_crash=service-signals` | Let a boot test choose which service dies or hangs, and when: the service `test.granted` of the test image creates a file such as `melody.time.kill` or `melody.network.stop` in its state directory, and Stage 2 sends `SIGKILL` or `SIGSTOP` to that service. For `melody.time.usage`, it logs how much processor time and memory the service has used, with the peak that counts for its memory limit, and for `melody.system.usage` its own |

With `,<generation>` after `system-start`, `system-start-normal`, `system-ready`, `system-ready-always`, `system-freeze`, `package-<step>`, `services`, `kernel` or `kernel-start`, only the Stage 2 of that generation follows it. `melody-builder dev --append` sets these switches, and the [boot tests](06-build-qemu-and-mcp.md#boot-tests) use them.

In these switches, Stage 2 is ready when it has told PID 1 so. The setup mode only follows `system-start`, `system-hang` and `kernel-start`, because it ends by itself.

Without UEFI, such as with the direct boot of QEMU, only the console shows the panic.

### Hangs

A kernel or a PID 1 that hangs leaves no panic. The hardware watchdog then resets the machine, which also ends a [trial](#a-copy-on-trial). PID 1 watches Stage 2 over their [link](#link-between-pid-1-and-stage-2).

```mermaid
flowchart LR
    H["Hardware watchdog"] -->|"watches"| K["Kernel and PID 1"] -->|"watches"| S["Stage 2"]
```

- **Start:** PID 1 opens `/dev/watchdog0` after the first coldplug, which loads its driver, and sets the time of `melody.watchdog_sec`. A hang before that is not covered: the timer of the firmware [ends with the start of the kernel](#which-copy-starts).
- **Feeding:** Only the loops of PID 1 feed the watchdog, never a timer, which would go on when a loop hangs. Each wait of PID 1 does it, and work that takes long runs beside such a wait. The mount of `/melody` may take 5 minutes, because the kernel replays the journal after a power cut. In the console, a driver that hangs holds up only the other new devices. The hardware gets it four times per period.
- **Stopping Stage 2:** This takes at most 15 seconds and the time to kill what is left. PID 1 feeds the watchdog for at most 60 seconds meanwhile. When a process still exists then, the kernel cannot end it, and the watchdog resets the machine.
- **Preparing a disk:** The first start reads a whole disk to prove that it is blank, which can take long. PID 1 only sees that Stage 2 still says `alive`. Stage 2 gives up after 10 minutes in which nothing happens, and says so on the console.
- **Shutdown:** Writing everything to a slow disk is no hang, so PID 1 then allows 2 minutes. It stops the watchdog before power off, but not before a restart, and `watchdog.stop_on_reboot=0` keeps the drivers from doing that.
- **Report:** A reset leaves no record in the firmware, but it [counts like a panic](#failures-of-pid-1) when the system did not work yet. The log has what PID 1 [copied](#log-service) before, and the next boot logs an error when the hardware knows that the watchdog ended the one before.

| Driver | Machine | Resets |
| :--- | :--- | :--- |
| `iTCO_wdt`, with `lpc_ich` or `i2c-i801`, which create its device | Intel, and QEMU with `q35` | After the second period: 40 seconds by default |
| `sp5100_tco` | AMD | After one period |
| `wdat_wdt` | Any that describes its watchdog in ACPI | After one period |
| `i6300esb` | QEMU with the Arm machine `virt`, to which the builder adds this card | After one period |

They are the feature `watchdog` of the initramfs. Without a watchdog, PID 1 logs one warning, and somebody has to switch a machine that hangs off and on.

## Crash Reports

The service `melody.crash` (`XenoAtom.Melody.CrashService`) keeps a report of each process that crashes, Stage 2 included, and of each kernel panic. Clients read them with the contract `ICrash`. When PID 1 itself ends, [the kernel panics and keeps its log](#failures-of-pid-1).

A report has up to two parts, which become one file, whichever comes first:

| Part | From | Content |
| :--- | :--- | :--- |
| .NET | The JSON file that .NET writes when it crashes | The type of the exception, the C# stacks of all threads |
| Dump | The kernel, over [the coredump socket](03-linux-uapi.md#core-dumps) or from a file | Component, process, signal and address, registers of the crashed thread, mapped files |

- **Native crashes have only the dump on x64.** After a wrong memory access in native code (`SIGSEGV`), the crash reporter of .NET 11.0.1 crashes itself there, because it needs more than the 16 KB stack that .NET gives to its signal handlers ([dotnet/runtime#139803](https://github.com/dotnet/runtime/issues/139803)). On arm64, it works. It leaves an empty `*.crashreport.json.tmp`, and the address in the dump is then the one in `libcoreclr.so`, not the first one. Exceptions, `Environment.FailFast` and `SIGABRT` give both parts.
- **C# stacks are those of the threads at the end.** After an `await`, and on a thread that `Thread.Start` has started, .NET catches an exception and throws it again. The report then shows the second place, and the log the first one.
- **Joining:** Both parts have the same boot and process id, a time less than 5 minutes apart, and the same component. So a process id that is used again gives a new report, and of two crashes that match, the part joins the one closest in time. A file from before this boot is never joined. A part that comes again, because System got no answer, is stored once.
- **Waiting:** The crashed process stays until its report is on the disk, but at most 8 seconds. Stage 2 stays up to 20 seconds, because the kernel kills the service when Stage 2 ends. The kernel has 3 seconds to send the notes. The service never reads the memory of the process.
- **Threads:** Each dump has a thread of its own, at most 16 at the same time. The loop only accepts connections, so a slow dump holds up neither other crashes nor clients.
- **Trust:** The kernel says who crashed: it gives the cgroup of the process. The JSON file and the names in a dump come from the process. The service reads at most 256 KiB of JSON, 16 levels deep, and keeps what is readable of a damaged file. Control characters and line breaks in it become spaces.
- **Limits:** 5 crashes per component in 60 seconds, 5 reports per component and 50 in total, and 64 Ki characters per report. The two parts of a crash count once.
- **Disk errors:** Up to 16 reports of dumps stay in memory. The service writes them again each minute and when it stops. `AddFileAsync` and `AddExitAsync` fail instead, so that System tries again.
- **Files:** `<number>-<component>-<pid>.txt` in the state directory of the service. The first line is what `ListAsync` shows, in JSON. They hold data of the process, so no other service can read them.
- **Passwords:** A report has no memory of the process, so it does not have the text of a [password](../02-services/09-settings.md#where-the-text-can-be). The registers of the crashed thread can have a few characters of one. The files in `/melody/crash-early` are complete dumps of Stage 2, and System has a password in its memory during a change and at a start of its service.

### No Crash Is Lost

While `core_pattern` names a socket that nobody serves, each process that crashes hangs until it is killed. So System changes this setting with the state of the service, and gives it the rest itself:

| Time | Where a dump goes |
| :--- | :--- |
| Until `melody.crash` is ready, and in an image without it | Into `/melody/crash-early`, but only for Stage 2: the kernel looks for this directory as the crashed process does, and a service does not see it. The latest 4 files stay, with 16 MiB each at most: the three crashes that lead to the rescue mode, and one of its own |
| While it is ready | To the socket, which System creates and keeps |
| After it has ended | Into the files again. A crash that already waits in the socket is for its next process. When none is ready after 15 seconds, or none comes because the service has failed too often or was stopped, System closes these connections, and their processes end without a dump |

- **Stage 2 itself:** The service is its child and receives the dump: a process that crashes keeps its children until its dump is taken. PID 1 sets the variables for the report of .NET, whose folder is `/run/melody-crash`. The next Stage 2 finds that report and the files of `/melody/crash-early`, and deletes each one when the service has it. If the service hangs just then, nobody takes the dump, and PID 1 kills Stage 2 after about 55 seconds of silence. The report of .NET exists by then.
- **Services:** Each process has its own small file system in memory at `/run/melody/crash` for the report of .NET. System keeps it open, reads it when a signal has ended the process, and follows no link in it. Then it also tells the service the signal with `AddExitAsync`, which makes a report only if there is none yet. A file or a dump that comes later takes the place of such a report. That is how a crash of the service itself gets one: the service is not dumpable, because it would wait for itself.
- **Nothing is dropped early:** What the service cannot store now, it gets again every 10 seconds. A file of an earlier System that cannot be read stays for the next one, and holds up nothing. While the service does not run, System keeps the last 16 ended processes. A crash that three processes of the service could not store is left out, because it may be the reason why they ended.

### Kernel Panics

The service makes a report of each record in `pstore`, for the latest 5 panics. It erases the records only when System tells it that this boot works, which is when Stage 2 [says that it is ready](#link-between-pid-1-and-stage-2), and only when the reports are on the disk. If a deletion fails, System asks again, and no newer record of this boot is erased.

## Two Copies of the System

A disk that a machine starts from has two copies of the system, A and B. An update writes the copy that does not run, and the machine tries it once. Only a copy that has worked becomes the default.

| # | Partition | Size | Content |
| :---: | :--- | ---: | :--- |
| 1 | `MelodyEFI`, FAT32 | 256 MiB | The boot loader, and for each copy its kernel, its initramfs and its settings. On a [stick](#a-stick-for-a-real-machine) it has another type |
| 2 | `MelodyOS-A` | 1 GiB | The read-only image of copy A |
| 3 | `MelodyOS-B` | 1 GiB | The read-only image of copy B. Empty on a new disk. |
| 4 | `MelodyData`, ext4 | the rest | `/melody`. Both copies use it. |

The builder makes the first three larger when the image needs it. The disk of a machine that QEMU starts directly has only the first and the last one.

```text
EFI/BOOT/BOOTX64.EFI          the boot loader. An update never touches it.
melody/default                512 bytes. The first letter is A or B.
melody/machine.cfg            optional, one line: cmdline=…   What belongs to this machine, not to an image.
melody/pairing.json           only until the first start of a real machine
melody/settings.json          only until the first start of a disk that melody setup has written
melody/secrets.json           the passwords of these settings, also only until then
melody/report.txt             only on a stick, when no PC has connected
melody/a/boot.cfg             kernel=, initrd=, cmdline=      Without this file the copy does not exist.
melody/a/image.json           version, generation, architecture, kernel command line, length and SHA-256 of the image, the kernel and the initramfs
melody/a/vmlinuz
melody/a/initramfs.cpio.zst
melody/b/…
```

`melody/default` is one sector and is overwritten in place, so a power cut leaves the old letter or the new one.

The builder also writes `image.json` beside `melody-os.erofs`. It describes the whole image:

```json
{
  "format": 1,
  "version": "0.1.0-g1a2b3c4d",
  "generation": "os-68a00699",
  "architecture": "x64",
  "commandLine": "console=ttyS0,115200 rdinit=/init … melody.os=auto melody.install=auto",
  "os": { "length": 412876800, "sha256": "…" },
  "kernel": { "length": 13107200, "sha256": "…" },
  "initramfs": { "length": 8388608, "sha256": "…" }
}
```

- **The command line belongs to the image,** because it switches protections on, such as `module.sig_enforce=1`. `boot.cfg` is always made from it. What belongs to a machine is in `machine.cfg`.
- **`"hasHardware": true`** is only in the description of an image with the drivers of [real machines](#real-machines). `melody update` then builds the next one with them too.
- **`melody.install=auto` is part of it,** so that the image also finds the data on the disk of another machine that gets it with an update. Only an image of `usb --stateless` does not have it, and keeps nothing.
- **A description is refused** when a part is missing or not possible, or when the boot loader would not accept the command line: it has one line of at most 1,976 printable ASCII characters, and closes its quotes.

### The Signature of an Image

`image.sig` beside `image.json` is the signature over its exact bytes: ECDSA with the curve P-256 and SHA-256, in the format of OpenSSL (DER), as one line of Base64. Because `image.json` has the command line and the hashes of the three files, it covers the whole image. [`melody-builder sign`](06-build-qemu-and-mcp.md#signing-an-image) writes it.

- **`ImageSignature.Verify` checks it** with the keys that the running image trusts, those of `[assembly: ImageKey("…")]` in its project. It never throws for a wrong signature or a wrong key, but says why the image is refused and what to do.
- **The build checks each key completely.** At its start, System checks only the form of a key, because the first import with OpenSSL costs some 30 ms on musl. It imports the key when it checks a signature.
- **The check comes first.** Until then, nobody reads `image.json`, because its content can come from anybody. After it, the hashes decide whether the three files are right.
- **The copy on the disk has no signature.** It protects the way to the machine, and not a disk that somebody else can write.

### Which Copy Starts

`melody_boot.c` decides in this order. It goes on to the next line only when files are missing or damaged, the firmware refuses the kernel, or the kernel returns.

| | Copy | `melody.copy=` |
| :---: | :--- | :--- |
| 1 | The one that the firmware variable `MelodyBootOnce` orders, when it is not the default | `B,trial` |
| 2 | The default: the letter in `melody/default`, or A | `A`, or `A,fallback` after a failure of line 1 |
| 3 | The other one | `B,only` |

- **The order is deleted before the copy starts.** So any reset, for any reason, brings the default back. When the variable cannot be deleted, the order does not count: a broken copy would start for ever.
- The variable `MelodyBootOnce-6d656c6f-6479-4f53-9b1e-5a2c7e8f9a01` has the letter, then the 16 bytes of the partition GUID of the ESP. An order for another disk is left alone, because a USB stick and an internal disk can both contain Melody.
- The kernel command line is that of `boot.cfg`, then of `machine.cfg`, then `melody.esp=<partition GUID of the ESP> melody.copy=…`. Each of the two files must close its quotes, because an open one would hide what comes after it.
- Both files together have at most 1,976 characters for the command line. The kernel reads 2,047, and the loader needs the rest. `machine.cfg` is ignored, with a message on the screen, when it is damaged or does not fit: it must never keep both copies from starting.
- When a copy hangs before its kernel has taken control, the timer of the firmware resets the machine after 5 minutes. Each copy gets the whole time.

PID 1 reads both parameters. `melody.os=auto` then means the partition of this copy on the disk with this ESP, and nothing else: another disk with Melody does not matter. When two disks have the same GUIDs, because one is a copy of the other, PID 1 takes the first one and logs an error. An update refuses then, because it could write to the wrong disk.

### Writing the Other Copy

`SystemCopies.WriteOtherAsync` replaces the copy that does not run. Each step is on the disk before the next one begins, so after an interruption at any moment the copy that runs starts again, and the next update begins from the start.

| | Step | The other copy |
| :---: | :--- | :--- |
| 1 | Check the architecture, the command line of `image.json` and the sizes | As before |
| 2 | Write zeros over `boot.cfg`, then delete it and all its other files | Does not exist |
| 3 | Write the image to its partition, then the kernel, the initramfs and `image.json` | Does not exist |
| 4 | Read all of it from the disk, not from the memory of the kernel, and compare the SHA-256 | Does not exist |
| 5 | Write `boot.cfg.new` with the command line of `image.json`, and rename it to `boot.cfg` | Can start |

- **Only the default copy can write the other one.** While the default does not start, the other copy is the one that the machine needs. The kernel also refuses to open the partition of the running image for writing, because it is mounted.
- **A new start for the image:** Step 2 also deletes the [boot records](#generations-and-recovery) of the other images. An image that failed before and is written again gets all its attempts.
- **Files whose space is marked as free** can be on the EFI system partition after an interruption, because FAT writes the name of a file and its space separately. All of them are deleted before the first new file gets space, and none is written over. A `boot.cfg` in this state would be dangerous: the copy would still start and become the default, and the next update would write over its settings. That is why step 2 makes it unusable before it deletes it.
- **`errors=continue`** is an option of the mount: without it, Linux makes the partition read-only at the first such file. The builder creates the folders of both copies, and an update never changes them.
- **Space that is marked as used and belongs to no file** is the opposite, and rarer. Nothing frees it, so after many such power cuts an update can report that the space is missing.
- **What no order of writes covers:** Both copies share the allocation table of the EFI system partition. A disk that damages more than the sector it writes, when it loses its power, can damage the copy that runs. Flash without protection against power loss can do this, and disks that emulate sectors of 512 bytes on larger ones.
- **The source** is an `ISystemImageSource`: an `image.json` and its three contents.
  - `SystemDiskSource` is the default copy of another disk with Melody, which is opened read-only.
  - `SystemFileSource` is three open files that another process has sent. That process can still change them, so neither their length nor their position counts. A file that is too short, or that is not what `image.json` describes, ends the update in step 3 or 4, and what is behind the length in `image.json` is not read.
- **The order for the trial comes last.** When the firmware refuses it, the update ends with an error and the default stays.

`melody update <folder>` does all of this over the network: `melody.update` checks the image and passes its three files to `IPackages.WriteOtherCopyAsync` of System, which checks the signature again, and `IPackages.TryOtherCopyAsync` restarts the machine with a trial that waits for the PC ([packages and updates](../02-services/05-packages-and-updates.md)). The [boot tests](06-build-qemu-and-mcp.md#boot-tests) use it too.

### Installing on Another Disk

`SystemInstaller` writes the copy that runs, for example from a USB stick, as copy A of another disk. It neither partitions nor formats: [`melody.storage` has prepared the disk](#preparing-a-disk) before, and only a person at a terminal can order that, with [`melody setup`](../02-services/05-packages-and-updates.md#the-first-installation). `IUpdate.InstallToDiskAsync` starts it as an operation of `melody.update`, and `IPackages.InstallToDiskAsync` is the side of System, which checks everything itself.

| | Step | The new disk |
| :---: | :--- | :--- |
| 1 | Check the disk, the files of the running copy and the sizes | Does not start |
| 2 | Delete what an interrupted installation has left | Does not start |
| 3 | Write the image, the kernel, the initramfs, `image.json`, the boot loader, `melody/default`, `melody/pairing.json`, `melody/settings.json`, `melody/secrets.json` and `melody/machine.cfg` | Does not start |
| 4 | Read all of it from the disk, and compare the SHA-256 | Does not start |
| 5 | Add the entry `Melody` to the boot menu of the firmware, as its first one | Does not start: the boot loader finds no copy, and the firmware goes on with the stick |
| 6 | Write `boot.cfg` of copy A | Starts |

- **Refused disks:** the one that Melody runs from, also under another name; one that shares a partition GUID with another disk; one without the four partitions of a system; one that has a `boot.cfg`, or anything on its first partition that an interrupted installation does not leave.
- **The disk stays open** from the check to the end, and its table is compared once more after it was opened. So another disk that is plugged in meanwhile cannot get its name.
- **After an interruption** before step 6, the disk does not start, and the next installation begins again on it without erasing it a second time.
- **The running copy has to be the default one.** A copy on trial has not proved yet that it works.
- **The entry of the firmware** (`EfiBootEntry`) names the partition by its GUID. It replaces the entry of an earlier installation on the same partition, and leaves all others as they are. A firmware that refuses it causes only a warning, because the boot loader is also where every firmware looks for one.
- **The pairing** is on the first partition, because the new `/melody` is empty. The first start moves it there, as [that of a stick](#a-stick-for-a-real-machine).
- **The settings** travel in `melody/settings.json` on the same partition. The installer copies [the saved overrides](../02-services/09-settings.md#files) for System and the services in the image. It preserves old setting names and removed entries. Package settings and history stay on the stick. If there are no overrides, the installer writes no file.
- **The passwords** travel in a file of their own, `melody/secrets.json`. The settings have only a number for each password. `melody settings apply` refuses both a file with such a number and the file with the passwords. Until the first start of the new disk, whoever has the disk can read both files.
- **Before it writes to the disk**, the installer checks that it can read each group and all its passwords. It checks that each known password still matches the settings it belongs to, with and without the kernel parameters. The first revision of the group must fit on the new disk. If any check fails, the installer refuses the installation and names the group. If installation fails or is cancelled before the disk can start, the installer tries to overwrite and delete all private files. If the disk refuses, retry the installation before giving anyone the disk.
- **Two disks with Melody:** the boot loader passes the GUID of the partition that it was loaded from, and PID 1 uses this disk only. So it does not matter whether the stick is still there.

**The first normal start with `/melody` on disk imports the settings** (`SettingsTransfer`). System does this before starting services, including on release images. If it cannot find the boot plan, it leaves the file for the next normal start. It saves the first revision of each group that has no file yet. An existing file always wins, even an empty group saved by a reset. In each group, the passwords are on the disk before the settings that name them. They get new numbers there, because an interrupted start can have used some already. Once the disk confirms all the files and their directories, System overwrites the transfer files with zeros and deletes them, the passwords first. The power can fail at any point:

| The power fails | What is on the new disk | What happens next |
| :--- | :--- | :--- |
| Before the installer writes `boot.cfg` | No system that can start, and perhaps the transfer files | `melody setup` runs again. It erases these files first, and writes what the stick has then |
| After `boot.cfg`, before the first start | The whole system and the transfer files | The first start takes the settings and the passwords |
| After the passwords of a group, before its settings | Passwords that no group names | The next start replaces them, and takes the group |
| Between two groups, or while one is saved | Some groups have their file | The next start takes only the others |
| After the last group, before a file is erased | All groups have their file, and somebody may have changed them | The next start takes nothing, and erases the transfer files |
| While System erases the passwords | Both transfer files, the one with the passwords with zeros in a part of it or everywhere | The next start takes nothing, and finishes erasing both |
| After the passwords are erased, before the settings are | `melody/settings.json`, which has only the numbers of the passwords | The next start takes nothing, and erases the file |
| While System erases the settings | The same file, with zeros in a part of it or everywhere | The next start takes nothing, and finishes erasing the file |

- **When a group cannot be saved,** or the disk does not confirm it, the transfer files stay and the log says why. The other groups count, and the next start tries it again.
- **If a disk read fails**, the files stay for the next start. If System can read a file but it is malformed or too large, System logs the problem and erases the file. Anyone with the disk can read this partition. Without a usable password file, the settings still count. System reserves new numbers for [the lost passwords](../02-services/09-settings.md#a-lost-password) so that a later password cannot get one of those numbers.
- **System does not judge the values here.** A service that does not accept one leaves it out at its start, as with [each other file](../02-services/09-settings.md#files).

### A Copy on Trial

```mermaid
flowchart TB
    O["Copy A writes <code>trial.json</code>, then<br/>orders copy B from the firmware"] --> T["Copy B runs, on trial"]
    T -->|"System says that it is ready,<br/>after the PC when it waits for it"| D["B is the default,<br/><code>trial.json</code> is deleted"]
    T -->|"System fails, or the root or<br/>the disk is unavailable"| L["PID 1 logs the reason<br/>and restarts"]
    T -->|"Panic, reset or power cut"| A["Copy A runs. It finds <code>trial.json</code><br/>and logs that the trial has failed"]
    L --> A
```

- **One attempt:** On trial, PID 1 neither tries a generation again nor starts the [setup or rescue mode](#setup-and-rescue-mode), and the failure does not count for the generation. It does so only when `melody.recovery` asks for it.
- **The reason is in the log of the other copy:** Both copies have the same `/melody`. Before the restart, PID 1 [copies the kernel log](#log-service) to it, and mounts it for that when the trial fails earlier. After a panic, the [record of the firmware](#failures-of-pid-1) has the reason.
- **Confirmation:** When System is ready, PID 1 confirms the generation, then the copy: it writes `melody/default`, and deletes `trial.json` last. A power cut between these steps leaves one of two copies that both work. It then deletes the boot records of images that no copy contains any more.
- **The PC confirms too:** On a trial that `melody update` has ordered (`waitForPc` in `trial.json`), System is ready only after the PC has said that it reaches the copy. So an image whose network does not work goes back like one that crashes.
- **Only a trial restarts by itself.** When the default copy fails, or the one that runs because the default is damaged (`only`), PID 1 starts the rescue mode: the boot loader would choose the same copy again.
- **`rollback`** in the [console of PID 1](#setup-and-rescue-mode) goes back to the previous generation of this image. When there is none, it orders the other copy once and restarts. Before trial confirmation, a reset alone returns to the default; after confirmation, rollback uses the default now on disk, not the reason recorded at boot. This also works in a machine whose drivers bring the kernel down, because PID 1 mounts the variables of the firmware before it loads them.
- `/melody/bin/trial.json` has the letter of the copy, its generation, the time of the order, `waitForPc`, and `failed` as soon as another copy has started after it.

## Filesystem and Persistence

In every boot mode Stage 1 makes the system image the **read-only root** before it starts Stage 2. Only the filesystems mounted over it are writable: the **kernel virtual filesystems**, the **tmpfs mounts** and the **Melody state** (`/melody`).

```mermaid
flowchart TD
    Root["/ (read-only EROFS: raw melody-os or GPT MelodyOS-A/B)"]
    Root --> Lib["/lib (ld-musl, libxenoatom_melody_linux.so, modules/, firmware/ with --hardware)"]
    Root --> Etc["/etc, /sbin/mke2fs+mkfs.fat"]
    Root --> Usr["/usr"]
    Root --> MntOs["/mnt/os (the same image, without the mounts that cover it)"]
    Root --> KernelFS["/proc, /sys, /sys/fs/cgroup, /dev, /dev/pts"]
    Root --> Tmpfs["/run, /tmp, /dev/shm (tmpfs RW)"]
    Root --> Melody["/melody (ext4 RW on MelodyData, or tmpfs RW when stateless)"]

    Usr --> UsrLib["/usr/lib (Mesa/LLVM, ICU, OpenSSL, libdrm, vulkan)"]
    Usr --> UsrShare["/usr/share (icu, vulkan/icd.d, zoneinfo, hwdata)"]
    Usr --> Dotnet["/usr/dotnet (dotnet, host/fxr, Microsoft.NETCore.App, XenoAtom.Melody.App)"]

    Melody --> Bin["/melody/bin (boot-record.*.json, gen-*/ added on this machine)"]
    Melody --> Shared["/melody/shared/XenoAtom.Melody.App/ver/ (frameworks of added generations)"]
    Melody --> State["/melody/state (per-app private RW data)"]
```

### Switch to the Read-Only Root

Stage 1 reads the command line from procfs, completes the early mounts and subscribes to uevents before coldplug. Once the boot disk is available:

1. Mount the EROFS image at `/mnt/os` (`ro,nosuid,nodev`).
2. Check the image directories relative to its root with `openat2`, refusing symlinks and mount crossings. Clone a **nonrecursive** view of the image onto its own `/mnt/os`, then **recursively** clone `/proc`, `/sys`, `/dev`, `/run` and `/tmp` into it with `open_tree` and `move_mount`. This includes devpts, shared memory and cgroup v2.
3. From the image, call `pivot_root(".", ".")` then `umount2(".", MNT_DETACH)`. Linux 7.3 mounts the initramfs over the immutable `nullfs`, so the old root can be detached.[^nullfs] Firmware lookups follow PID 1's new root.
4. Unlink the old files through the retained initramfs directory descriptor, never following links or crossing mounts (including bind mounts). PID 1 stays alive with its original console descriptors and mapped `/init`, musl and native shim. Detachment alone would not reclaim the other files. The reported saving (about 9 MiB) estimates the change in system-wide `Shmem`. Cleanup errors are warnings, not a reason to pivot again.
5. Mount `/melody` and create its directories, then prepare the generation. For each Stage 2 launch, map a fresh devtmpfs `/dev/console` onto its three standard streams, or use `/dev/null` if opening the console failed. This never replaces the streams of PID 1's own console.

A failed switch detaches the image and its clones, leaving the early mounts in the writable initramfs. PID 1 then opens [its console](#setup-and-rescue-mode), and `retry` resumes at the failed step, without repeating completed mounts. After a storage failure, the rescue mode starts on the read-only root, with a tmpfs on `/melody`. Before PID 1 mounts the disk again, it detaches that one.

With no separate OS image, a complete initramfs (`melody-builder build --with-managed-os`) instead gets the same nonrecursive `/mnt/os` view and is sealed read-only in place with `mount_setattr`. Its files stay in memory. The same storage selection applies: persistent if configured, otherwise tmpfs.

### Mounted Filesystem Layout

| Mountpoint | Source / Backing | FS Type | Flags / Size | Ownership & Purpose |
| :--- | :--- | :--- | :--- | :--- |
| `/` | raw `melody-os.erofs`, or GPT `MelodyOS-A` or `MelodyOS-B` | `erofs` | `ro,nosuid,nodev` (~392 MiB on disk) | Immutable OS image, demand-paged from block storage: `/usr` (native libraries, shared data, pinned `.NET 11` runtime, content-addressed `XenoAtom.Melody.App/0.1.0-g<hash8>/`), `/lib` (`ld-musl`, `libxenoatom_melody_linux.so`, every packed kernel module for hotplug, and `firmware/` with `--hardware`), pinned `/sbin/{mke2fs,e2fsck,mkfs.fat,fsck.fat}`, and `/etc/{passwd,group,ssl,mke2fs.conf}` (zero `/bin/sh`) |
| `/proc` | kernel | `proc` | `nodev,nosuid,noexec` | Process & kernel status, `/proc/cmdline` |
| `/sys` | kernel | `sysfs` | `nodev,nosuid,noexec` | Hardware topology, `MODALIAS`, `/sys/block/*/serial` |
| `/sys/firmware/efi/efivars` *(started by the boot loader)* | firmware | `efivarfs` | `nodev,nosuid,noexec` | Variables of the firmware, with the order to [start the other copy once](#which-copy-starts) |
| `/sys/fs/cgroup` | kernel | `cgroup2` | `nodev,nosuid,noexec` | Per-generation and per-app cgroup v2 resource quotas and reliable teardown |
| `/dev` | kernel | `devtmpfs` | `nosuid,noexec` | Least-privilege device nodes (`0666` pseudo, `0660` `video`/`render`/`input`/`audio`/`disk`/`kvm`/`plugdev`, `0600` `virtio-ports`) plus `/dev/{fd,stdin,stdout,stderr,virtio-ports/*,char/*,block/*}` |
| `/dev/pts` | kernel | `devpts` | `nosuid,noexec` | Pseudo-terminal devices |
| `/dev/shm` | RAM | `tmpfs` | `size=128m,nodev,nosuid,noexec` (`1777`) | POSIX shared memory |
| `/run` | RAM | `tmpfs` | `size=64m,nodev,nosuid,noexec` | Volatile Stage 1/2 runtime state (`/run/melody-system`), the coredump socket and the .NET crash report of Stage 2 (`/run/melody-crash`, `0700`) |
| `/tmp` | RAM | `tmpfs` | `size=256m,nodev,nosuid,noexec` (`1777`) | Volatile temporary files |
| `/mnt/os` | same as `/` | `erofs` | `ro,nosuid,nodev` | The image without the filesystems that cover it: its generation (`/mnt/os/melody/bin`) with the services and apps, and its shared framework. It is the same inode as `/`: the supervisor refuses to grant either one to a component |
| `/usr/dotnet/shared/XenoAtom.Melody.App` *(only with an added generation)* | RAM mountpoints and symlinks | `tmpfs` | `ro,size=1m,nodev,nosuid,noexec` after populating | Mounted only when `/melody/shared/` has framework versions that the image does not have; bind mounts `/mnt/os/.../<version of the image>` and links `/melody/shared/.../<added version>`, both visible to confined components, so that an added generation finds its exact framework |
| `/melody` | `MelodyData` (direct: partition 2, UEFI: partition 4) or RAM (stateless) | `ext4` (persistent) / `tmpfs` (stateless) | `nosuid,nodev` | Supervisor-owned `bin/` (`boot-record.<generation of the image>.json`, `trial.json`, and `gen-<id>/` with `XenoAtom.Melody.System.*` + `generation-manifest.json` for added generations), `shared/XenoAtom.Melody.App/<ver>/`, `config/` (`install-manifest.json`, policies), `crash-early/` (`0700`, dumps of System that the [crash service](#crash-reports) has not received yet), `early-log/` (`0750`, [copies of the kernel log](#log-service) that PID 1 writes and the log service reads), and `state/` with a directory for each service (`0700`, owned by its user), such as the one of the [log service](#log-service) *(optional `src/`, `obj/`, `packages/` only when `melody.mode=selfhost` is used; GPT Partition 1 is the FAT32 `MelodyEFI` ESP. It is mounted only while it is used, and no directory shows it)* |

### What a Service Sees

A service or an app starts in a mount namespace of its own, which contains only what it was granted. System builds it from the policy of the image, and [the same list gives the Landlock rules](04-capabilities-and-security.md#component-file-view). For example, the demo (`melody.demo`, user 912) draws with the GPU and sees:

| Path | Content | Mount |
| :--- | :--- | :--- |
| `/` | Only the directories that lead to the paths below | `tmpfs`, `ro,nosuid,nodev,noexec` |
| `/melody/services/melody.demo` | Its folder, with the same path in every generation | `ro,nosuid,nodev` |
| `/usr/dotnet`, `/usr/lib`, `/lib`, `/usr/share/icu`, `/etc` | .NET with its libraries and data | `ro,nosuid,nodev` |
| `/sys/devices/system/cpu` | Topology of the CPUs | `ro,nosuid,nodev,noexec` |
| `/sys/fs/cgroup` | The cgroup of the app, with its limits | `ro,nosuid,nodev,noexec` |
| `/proc` | An instance of its own: its processes, without the global files | `ro,nosuid,nodev,noexec` |
| `/dev/null`, `/dev/zero`, `/dev/urandom` | The devices; only `/dev/null` can be written | `ro,nosuid,noexec` |
| `/tmp` | Files in memory, only for this process | `rw,nosuid,nodev,noexec` |
| `/dev/dri`, `/usr/share/vulkan`, `/sys/dev/char`, the directory of each GPU in `/sys/devices` | Because of the grant `gpu:write` | `/dev/dri`: `rw,nosuid,noexec`, the others `ro,nosuid,nodev,noexec` |

It finds no other path (`ENOENT`), such as the state of other services, `/run`, the [crash reports](#crash-reports), `/sbin`, `/mnt/os` and all other devices. The kernel still [reports a crash of the app](03-linux-uapi.md#core-dumps), because it does not look for the socket in the namespace of the app.

The build worker sees its configured SDK and runtime dependencies. Its sources, package feed and NuGet configuration are read-only; only its work and staging directories are writable. Stage 2 keeps the system view. In a stateless boot the data is on a tmpfs and **not persistent**.

Durable V1 needs ownership, symlinks, case sensitivity, atomic rename and `fsync`. FAT32 is an ESP/archive carrier, not the build filesystem. PID 1 mounts the data partition, creates its directories, and never writes a file system. A file system that cannot be mounted leads to the [rescue mode](#setup-and-rescue-mode), never to a new one.

### Preparing a Disk

The service `melody.storage` (`XenoAtom.Melody.StorageService`) is the only one that can partition and format a disk, with a GPT that `GptDiskFormatter` writes and the pinned `mkfs.fat` and `mke2fs` of Alpine. The [setup mode](#setup-and-rescue-mode) asks it for that. On a [standalone UEFI disk](06-build-qemu-and-mcp.md#storage-and-uefi), the builder has already written everything but the file system of the data partition. Four rules protect the data of a person, and in doubt the disk stays as it is:

1. **Data is only erased with permission.** A disk that is not blank stays as it is without `EraseExisting`, which only a person can give, for one disk: with the exact name of the disk and `melody.install_force=1` on the kernel command line, or by typing it for [`melody setup`](../02-services/05-packages-and-updates.md#the-first-installation), the client of the contract `IStorage`. Also with it, a disk with a system of Melody on it stays.
2. **Blank means that every byte is zero.** The service reads the whole disk once, from the disk itself and not from a cache, and meanwhile nobody can mount a part of it. A disk with a sector that cannot be read is not blank.
3. **The disk that Melody runs from is never partitioned.** Only its data partition is formatted, when that one is blank. When the service cannot find out which disk it is, it partitions none.
4. **Damage is no reason to format.** A disk with a damaged GPT stays as it is, also with `EraseExisting`. So does one with only the protective MBR of a GPT. A partition whose file system cannot be mounted has data like any other.

The service first writes the partition table, then creates each file system on a partition that is still blank. So a preparation that ended between two steps goes on the next time, when the table is exactly one that Melody writes and the rest of the disk is blank. One that ended in the middle of a file system has left data, and only a client that sets `EraseExisting` starts it again: the kernel command line never erases a disk that has the partitions of Melody, or one whose partition table cannot be read, because a machine that keeps the option would lose its data after the first damaged sector. One that ended in the middle of the partition table, which takes a moment, has left a damaged GPT. By rule 4 Melody never touches that disk again, and a person has to erase its first and last MiB on another computer.

**With `WithSystem`**, a client gets a disk with [two copies of the system](#two-copies-of-the-system), which are still empty, instead of only the data partition. It is another shape of the table, and the four rules are the same:

- **The client names the disk by its `Id`,** which `ListDisksAsync` gives: it covers the path, the model, the size, the partition table and the number that the kernel has counted the disk as. No other disk ever has it. So when a disk is pulled out, or another one plugged in, between the question to a person and the call, nothing is erased.
- **The boot partition has at least 256 MiB, each copy 1 GiB and the data 1 GiB.** Both are larger when the running system needs it: each copy has room for twice the running image, and the boot partition is never smaller than the running one.
- **The partitions get their final names last.** Until both file systems are there, they are called `New MelodyEFI` and so on. An interrupted preparation therefore leaves a disk with other data, which nothing takes for one of Melody, and which a person can erase again. With the final names, rule 1 would protect a half prepared disk for ever.
- **A disk with the final names is never prepared again,** also when both copies are still empty.

The kernel does not know the new partitions before it reads the table again, which only root can ask for. So `mkfs.fat` and `mke2fs` get the whole disk with the offset of the partition. `mke2fs` runs with `nodiscard`: otherwise it first tells the disk to forget its content, and a wrong offset would take the partition table with it. The service never ends one of these programs early, also when nobody waits for the answer any more: half a file system is not blank, and could then only be replaced with `EraseExisting`.

A disk that is pulled out can leave its name to the next one. So the service keeps the disk open from the first check to the end, and the kernel gives the name to nobody else meanwhile. Before each program, it compares the number, the size and the table of the disk with those that it has checked.

One disk can also have two names, for example with two cables, and the kernel does not know that both are the same. So a disk with the partition table of another one stays as it is. Two names of a disk without a GPT are not recognized.

[^landlock]: [Linux Landlock configuration and ABI probing](https://docs.kernel.org/7.3/userspace-api/landlock.html#kernel-support).
[^modules]: [Linux `finit_module` compression and version checks](https://man7.org/linux/man-pages/man2/finit_module.2.html).
[^nullfs]: [`pivot_root` from the initramfs over `nullfs`](https://docs.kernel.org/7.3/filesystems/ramfs-rootfs-initramfs.html#what-is-initramfs), added by [this series](https://lkml.iu.edu/hypermail/linux/kernel/2602.0/09476.html).
[^exec]: [MSBuild `Exec` implementation](https://github.com/dotnet/msbuild/blob/main/src/Tasks/Exec.cs).
[^minver]: [MinVer's `MinVerSkip` setting](https://github.com/adamralph/minver#can-i-disable-minver).
[^restore]: [.NET restore configuration, caches, locks, audit, and artifact paths](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-restore).
