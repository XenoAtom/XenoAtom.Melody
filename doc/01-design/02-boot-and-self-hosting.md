# 02 — Boot Sequence, Shared Runtime & Optional Self-Hosting

By default, Melody ships **prebuilt, verified managed OS assemblies** (`/melody/bin/gen-<id>/`) and the layered `.NET 11` shared framework (`/usr/dotnet/shared/XenoAtom.Melody.App/<version>/` on top of `Microsoft.NETCore.App`) straight in the OS image — booting directly without compiling source code or bundling the `.NET SDK`. Each image carries its own generation, which starts from the read-only image. Readiness confirmation and rollback also govern the generations that are added to a running image. Opt-in boot-time self-hosting (`melody.mode=selfhost`) remains supported when a developer explicitly installs `/melody/src` and the optional `.NET SDK`.

## Two Stages, Not Fixed PIDs

| Stage | Role |
| :--- | :--- |
| **PID 1: `Melody.Bootstrap` (`/init`)** | NativeAOT; loads approved prebuilt modules, switches to the read-only root, mounts storage (or runs `MelodyInstaller` on first boot), activates the confirmed prebuilt generation (or runs opt-in self-host build in `melody.mode=selfhost`), reaps orphaned children, handles shutdown/recovery |
| **Stage 2: `Melody.System`** | CoreCLR child referencing `XenoAtom.Melody.App`; broker, service supervision, device/display/input host, confined app launcher (`/melody/apps/<id>/`), and development UI. Its PID is not necessarily 2 |

PID 1's exit panics Linux, which [keeps the kernel log](#failures-of-pid-1) and restarts. NativeAOT may create threads before `Main`; use the same native spawn boundary as CoreCLR.

```mermaid
sequenceDiagram
    participant K as Prebuilt Linux kernel
    participant P as NativeAOT PID 1
    participant S as Melody.System
    participant A as Confined App (/melody/apps/id)
    K->>P: Execute /init from initramfs
    P->>P: Mount kernel FS, PnP coldplug modules, probe features
    P->>P: Switch to the read-only image or seal the all-in-one initramfs
    P->>P: Mount persistent /melody (or run MelodyInstaller on blank disk)
    P->>S: Launch confirmed prebuilt generation (via XenoAtom.Melody.App)
    alt Ready before the grace deadline
        S-->>P: alive, every 5 seconds
        S-->>P: ready, when all required services have worked for 30 seconds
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
| Sandbox | Probe Landlock ABI (v10 minimum for confined components), active LSM, seccomp, namespaces, `openat2`, and [lifetimes bound to a pidfd](03-linux-uapi.md#process-lifetime). Missing enforcement blocks untrusted apps; recovery may run trusted diagnostics only[^landlock] |
| Optional acceleration | Probe `io_uring` setup/opcodes and policy; use `epoll_pwait2` + ordinary I/O when unavailable. Probe EROFS only if the selected storage profile needs it |
| Storage and display | Validate actual mount support and DRM/KMS capabilities, not merely `uname`. Keep serial recovery if disks, firmware, or graphics fail |
| Clock | UTC RTC/virtual RTC initializes wall time. [`melody.time`](../02-services/03-network-and-time.md#the-time) corrects it from the network, and never lets it be earlier than the build of the image. Use monotonic clocks for deadlines |
| Entropy | Provide kernel random devices; wait for initialized `getrandom` rather than inventing seeds. Include `virtio-rng` and its prebuilt driver in VM profiles |
| Network | Bring up loopback through rtnetlink in profiles that need it. [`melody.network`](../02-services/03-network-and-time.md#the-network) gives the network cards their addresses, and nothing waits for it at the boot. QMP and virtio-serial do not require a guest network |

### Prebuilt Module Loading & Plug-and-Play Device Management

The kernel modules of an image are chosen by declarative `mkinitfs`-style hardware and filesystem feature profiles, defined in `InitramfsFeatureCatalog` and configured in `substrate.lock.json`:

| Features | Where |
| :--- | :--- |
| `base`, `watchdog`, `virtio`, `nvme`, `ata`, `scsi`, `usb`, `erofs`, `ext4`, `vfat` | Initramfs and system image: what finds and mounts the system image |
| `virtio-devices` (GPU, input, network, memory balloon, `virtiofs`), `hid` (also the driver of the power button), `drm`, `network` | Only the system image |
| `drm-hw`, `btrfs`, `xfs` | Optional, only the system image |

PID 1 loads the drivers of the initramfs, mounts the system image as its root, and loads all others from there before it mounts `/melody`. So a recovery console that opens because the system image was not found has the serial port, but no driver for a USB keyboard.

- **Compressed modules preserved verbatim:** `KernelModulePlanner.BuildPackageSet` resolves feature globs plus transitive `modules.dep` hard dependencies and `modules.softdep` (`pre:`/`post:` via `modules.alias`) soft dependencies, packs the kernel's original compressed `.ko.gz`/`.ko.zst`/`.ko.xz` (or `.ko`) payloads without build-time decompression, and emits filtered `modules.dep`, `modules.alias`, `modules.softdep`, `modules.builtin`, and `modules.order` under `/lib/modules/<release>/`.
- **Kernel compression contract:** `ModuleLoader` first passes the compressed file to `finit_module(2)` with `MODULE_INIT_COMPRESSED_FILE`, which needs `CONFIG_MODULE_DECOMPRESS=y`. The pinned Alpine `linux-lts` kernels set `CONFIG_MODULE_COMPRESS_GZIP=y` without it and return `EOPNOTSUPP`/`EINVAL`. `ModuleLoader` then logs a one-time warning and streams `.ko.gz` or `.ko.zst` (using `.NET 11` `GZipStream`/`ZstandardStream` + `ArrayPool<byte>.Shared`) into a sealed read-only `memfd` before calling `finit_module(2)`. Release pairing, vermagic, and module signatures are always preserved (never force-loaded).
- **Plug-and-play coldplug & runtime hotplug (`DeviceManager`):** Stage 1 PID 1 subscribes to `NETLINK_KOBJECT_UEVENT` before performing a fast flat `/sys/bus/*/devices/*` and `/sys/class/*/*` coldplug pass, autoloading drivers via prefix-indexed `MODALIAS` matching (`KernelModuleDatabase`) across multi-wave bus convergence (e.g., `virtio_pci` / `xhci_pci` → child `virtio_*` / `usb` / `hid` drivers) and on-demand filesystem probing (`fs-<fstype>` + `softdep` such as `ext4` → `crc32c`). PID 1 keeps polling kernel uevents throughout its supervision loop so newly plugged PCIe/USB/HID/network/storage devices load their drivers automatically at runtime without `/sbin/modprobe`, `mdev`, or `udev`.
- **Lost hotplug events:** PID 1 and Stage 2 each request 8 MiB with `SO_RCVBUFFORCE` (the kernel doubles it to 16 MiB; without `CAP_NET_ADMIN` the default stays). An overrun (`ENOBUFS`), truncated datagram or unparseable kernel message marks a loss and reading continues. Other receive errors stop the drain and also count as a loss. A poll of PID 1 makes at most 32,768 receive attempts, enough for a full queue. Stage 2 polls in the loop that draws the frames, so it also stops after 4 ms and leaves the rest for the next frame.
  - Netlink can silently drop broadcasts until the queue empties. Only `EAGAIN` confirms it is empty. Each monitor coalesces losses, refreshes from sysfs after the drain at most once per second, and logs one warning per refresh. If a poll stops early, the refresh waits for the polls that empty the queue. When a flood does not let them within a second, it is done anyway and a final one stays pending.
  - PID 1 loads drivers, updates the inventory and reapplies rights and symlinks. Stage 2 tracks only input devices and reattaches readers when a replacement reuses a removed device’s node name.
- **Least-privilege `/dev` rights & symlinks (`DeviceNodeRules` / `DeviceNodePolicyApplier`):** Initramfs ships baseline `/etc/passwd`, `/etc/group` (`tty:5`, `disk:6`, `kmem:9`, `audio:18`, `video:27`, `input:97`, `render:98`, `kvm:99`, `plugdev:100`), and early `/dev` nodes. After `devtmpfs` mounts, `EarlySystemInit` and `DeviceManager` maintain `/dev/{fd,stdin,stdout,stderr}`, `/dev/virtio-ports/<name>`, `/dev/{char,block}/<M>:<m>`, sticky `1777` on `/tmp` and `/dev/shm`, and symlink-safe (`fchownat`/`fchmodat2` with `AT_SYMLINK_NOFOLLOW`) least-privilege node modes (`0666` for stateless pseudo-devices, `0660` for `video`/`render`/`input`/`audio`/`disk`/`plugdev`/`kvm`, fail-closed `0600 root:root` for `virtio-ports` and unrecognized nodes).

### Devices Service

The service `melody.devices` (`XenoAtom.Melody.DevicesService`) does the work of `DeviceManager` in a [sandbox](04-capabilities-and-security.md#kernel-rights), with the same classes, and offers the contract `IDevices`. It is not in the image yet: PID 1 still loads all drivers.

| Step | What it does |
| :--- | :--- |
| 1. Take over | Reads `/sys`, sets the owner, mode and links of all files that are already there, and removes the links to devices that are gone. It loads no driver, so nothing can hold this up |
| 2. Load drivers | Loads the drivers for all devices, and for those that appear behind them |
| 3. First pass ends | When no event came for 100 ms, or after 8 seconds: sets the condition `devices.ready` and answers its clients |
| 4. Events | Waits for the events of the kernel, handles them, and then shows the new state |

- **Events:** System opens the socket `uevents` before it starts the process, and a new one for each instance. So an instance misses nothing after its start, and step 1 finds what happened before.
- **A driver that hangs:** Nothing can end it. After 3 seconds the other devices go on without it, and the log has its name. When it ends later, its devices come as events. At the end of a first pass that took too long, the log names all drivers that have not started.
- **`WatchAsync`:** Every event of a subsystem gives a new state, also a `change` that alters no text, such as a monitor plugged into a card. After lost events, every subsystem with devices gives one. The files of the devices in a state already have their owner and mode.
- **Limits:** A message has at most 64 KiB, so a name is cut after 128 characters. When the devices of a subsystem still need more than 60 KiB, about 300 of them, `WatchAsync` fails with `Exhausted`, because a part of them would look like all. `ListAsync` gives them one by one.

### Input Service

The service `melody.input` (`XenoAtom.Melody.InputService`) reads all keyboards and pointers in its sandbox, and gives their events to the display with the contract `IInput`. It is not in the image yet: System still reads them.

- **Devices:** `melody.devices` tells which ones exist, also those that are plugged in later. The service takes each one for itself (`EVIOCGRAB`), so the text console of the kernel gets no key. It waits for the kernel and never polls. A device stays open when `melody.devices` starts again: only the kernel says that it is gone.
- **Kinds:** A relative device gives movements, a tablet and a touch screen give a place from 0 to 1, and a touch is the left button. Touchpads are not supported yet: the log has a warning. The service does not read game controllers.
- **No key stays down:** A device that is gone releases its keys and buttons. When the kernel has dropped events (`SYN_DROPPED`), the service reads the state of the device and sends only what has changed.
- **Readers:** Each one gets all events in the same order. Movements that wait become one. When more than 1,000 events wait, the stream of this reader ends with `Exhausted`, and it can begin again. A new reader is not told which keys are down, so a key that somebody holds does not act twice. The modifiers of the next event are still right.
- **Keyboards:** They work together, so shift on one of them changes what another one types. The locks and their lights are the same on all. The text is that of a US keyboard.
- **Calls for the PC:** `TypeTextAsync` and the others are a keyboard and a pointer of their own, device 0. What somebody holds on a real keyboard does not change their text. Each call releases its keys before it ends.
- **Power button:** A press asks System to switch the machine off, also when nobody reads the events. If that fails, the log has the error, and the next press tries again.
- **What is typed is a secret:** No key, text or name of a key is in the log, at no level.

## Optional Offline Self-Hosting Contract (`melody.mode=selfhost`)

Boot-time OS compilation is **not required** for standard Melody OS images (`melody.mode=standard` / `dev`). When a developer opts into on-device self-hosting (`melody.mode=selfhost`) by shipping the optional `.NET 11 SDK`, `/melody/src`, and `/melody/packages`, MSBuild `Exec` uses `sh` on Unix[^exec], so the build graph remains audited and shell-free:

1. Ship first-party/generated sources, SDK/targeting packs for every TFM, build imports, generators, locked packages, assets and licenses. No sibling-checkout dependency.
2. Use a guest entry graph excluding host tools, native publishes, packaging and external-tool workloads. Skip the repository's MinVer task and inject recorded versions; no Git lookup.[^minver]
3. Ship a **`.nupkg` feed**, separate from writable expanded packages. Use locked restore, explicit config, no remote sources/plugins/credentials and guest `NuGetAudit=false`; audit during image construction. Qualify offline signature checks/trust stores rather than bypassing verification.
4. Invoke `/usr/dotnet/dotnet` directly for restore, build and framework-dependent staging. Keep RID/properties/artifacts paths consistent; build/publish use `--no-restore`. No solution-wide output-directory collision.[^restore]
5. Set `DOTNET_ROOT`, narrow `PATH`, writable `HOME`/`DOTNET_CLI_HOME`, `TMPDIR`, `NUGET_PACKAGES`, `NUGET_SCRATCH`. Disable telemetry, advertising updates, interactive first-run work and persistent build servers. Temp must support locks/Unix sockets.
6. Build tasks/generators execute code: use a worker with no network/device/admin grants, **not PID 1's authority**. Stop its descendants, validate outputs, then install into supervisor-owned generations.
7. The worker compiles System, but no services: a generation without `boot-plan.json` starts the services of the image, with the rights that the image grants. When the image has none either, System goes on without services and says so in the kernel log.

Pin the image SDK despite repository `latestMinor` roll-forward. `InvariantGlobalization=true` belongs to `/init`; do not export invariant mode to SDK/apps. See [runtime requirements](05-graphics-and-runtime.md).

**Acceptance:** Empty guest cache, no shell/Git/network/native compiler: restore/build/run the managed generation and a user app, then repeat warm. Capture process launches to expose hidden tools.

## Generations and Recovery

- **Identity & integrity:** Prebuilt OS generations use content-addressed generation IDs (`dev-<hash8>` / `os-<hash8>`) and immutable content-addressed shared framework versions (`XenoAtom.Melody.App/0.1.0-g<hash8>/`). Each generation carries `generation-manifest.json` recording SHA-256 digests of every host file and every pinned shared framework assembly, verified by `GenerationStore.ValidateStagedTree` before launch (`System` uses `rollForward: "Disable"` to pin to its exact framework version). Opt-in self-host builds hash a frozen source snapshot plus options, manifests, SDK/RID, package/native locks, and generated inputs.
- **A generation belongs to its image:** The generation of an image starts from `/mnt/os/melody/bin/gen-<id>`, and nothing of it is copied to the disk. `/melody/bin` only has generations that were added to a running image, such as one compiled there. Each image has a record of its own, `boot-record.<id of its generation>.json`, so one image never starts the System of another one on its own runtime.
- **Durability:** Stage on the destination filesystem, validate, flush files/directories, then rename into `gen-<id>`. The record of the image tracks pending/confirmed/previous/attempts; two symlinks are not a transaction.
- **Activation:** Launch the resolved immutable generation, not mutable `current`. PID 1 confirms it when Stage 2 [says that it is ready](#link-between-pid-1-and-stage-2): the display and the required services have then worked for 30 seconds.
- **Rollback:** Retain the confirmed generation, bound retries and handle later crashes. A generation that fails `melody.max_attempts` times in a row (3 by default, for this boot) gives way to the previous one of the same image, and at last to the one inside the image. When that one fails too, PID 1 opens the recovery console with the reason. A copy of the system [on trial](#a-copy-on-trial) gets one attempt instead. Before a restart, PID 1 [kills and removes the cgroups](03-linux-uapi.md#process-lifetime) of Stage 2 and of its components, which releases their devices. Test power loss during activation.
- **Failures in a row:** Stage 2 fails when it is not ready in time, hangs, or ends without being asked to. The next failure continues the row, also after a restart. The row ends when Stage 2 has run for 10 minutes, when it runs while the machine is asked to stop, when somebody types `retry` in the recovery console, or when somebody asks for this generation with `StartGenerationAsync` of the contract `IServices`. To be ready is not enough: a Stage 2 that ends one minute after each start would start for ever.
- **Limits:** Code/config rollback does not undo user state; avoid incompatible migrations. The commands of the immutable serial recovery console are `status`, `logs`, `crashes`, `disks`, `retry`, `install <dev>`, `rebuild`, `rollback`, `reboot` and `poweroff`. `install` needs the mounted image as its source and explicit confirmation. After success, Stage 1 launches from the newly installed disk without mounting the configured target over it.
- **PID 1 duties:** Watch Stage 2 through its pidfd and its [link](#link-between-pid-1-and-stage-2), reap orphans, [log](#logs), receive [crash reports](#crash-reports), sync on shutdown, and use runtime-compatible signal handling. The kernel reaps the processes that Melody starts, so `waitid(P_ALL)` only returns orphans.
- **Prebuilt default & production split rootfs:** Standard and dev images split early boot from the OS payload: a tiny **~8 MiB** `zstd`-compressed boot initramfs (`initramfs.cpio.zst`, produced with `.NET 11` `ZstandardStream`, unpacking in ~200 ms) starts NativeAOT PID 1 `/init` in under 1 s, and switches to the pure-C#-built read-only **EROFS** OS image (`melody-os.erofs`, `melody.os=auto`) as its root, so `.NET 11`, `XenoAtom.Melody.App`, and Mesa/LLVM demand-page directly from block storage instead of copying hundreds of megabytes into tmpfs RAM. Prebuilt generations boot to `DemoApp PASS` in ~3.5 s on QEMU WHPX without compiling on boot. Opt-in cold/warm offline self-hosting (`melody.mode=selfhost`, `IsolatedBuildWorker` with `-m:1`, `NUGET_CERT_REVOCATION_MODE=offline`) also remains verified when sources and SDK are explicitly installed.

Build diagnostics are serial-first; a framebuffer banner cannot require Vulkan to report a broken build.

## Link Between PID 1 and Stage 2

Stage 2 decides when it works and when the machine ends. PID 1 only watches it. Both talk over one `SOCK_SEQPACKET` socket, descriptor 3 of Stage 2 (`SystemLink`). A message is a short ASCII text, so that PID 1 needs neither JSON nor RPC. PID 1 ignores a text that it does not know.

| Message | From | Meaning |
| :--- | :--- | :--- |
| `alive` | Stage 2 | It works. It says so every 5 seconds, from the loop that also manages the [services](../02-services/02-service-manager.md) |
| `ready <generation>` | Stage 2 | Everything works. PID 1 confirms the generation, and the copy on trial |
| `restart <generation>` | Stage 2 | It has ended everything, and PID 1 starts this generation. With `melody.mode=selfhost`, PID 1 builds first |
| `reboot`, `poweroff` | Stage 2 | It has ended everything, and PID 1 restarts the machine or switches it off |
| `reboot`, `poweroff`, `stop` | PID 1 | Stage 2 has to end, because the machine or only Stage 2 ends |

- **Ready:** The display, the input and all required services have worked for `melody.confirm_sec` without a break. A service that needs a new start in this time starts the count again. An orderly end confirms at once when everything works at that moment, so that a short session is no failure.
- **A required service that has failed for good** ends Stage 2 with an error, and the rules for its [failures](#generations-and-recovery) decide what starts next.
- **Hangs:** After the first `alive`, PID 1 waits at most 30 seconds for the next message. Then it aborts Stage 2, which leaves a [crash report](#crash-reports) with what each thread did, and starts it again. It only counts the time in which it ran itself, so that a virtual machine that was paused does not lose its Stage 2.
- **End:** After its message, PID 1 gives Stage 2 15 seconds: 4 for the display and the input, 10 for the services. Then it kills what still runs.
- **Another generation:** `StartGenerationAsync` of `IServices` leads to `restart`. PID 1 first shows the shared frameworks that were added to `/melody/shared` meanwhile, because the generation can need one of them. Then it gives the generation all its attempts. When it finds the generation missing or incomplete, it logs a warning and starts the same one again.
- **Power button:** Stage 2 reads it as a key, ends everything and sends `poweroff`.

## Logs

PID 1 and Stage 2 log with `XenoAtom.Logging`. `SystemLog.Start` configures the writers of a process:

| Writer | Process | Content | Purpose |
| :--- | :--- | :--- | :--- |
| Console | Both | Every message | Serial output |
| Memory | Both | The latest 512 KiB | `logs` in the recovery console shows those of PID 1 when the kernel log cannot be read |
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

- **Start:** Stage 2 starts it with the other services, before the display and the devices. If it ends, Stage 2 starts it again as any other service. Stage 2 never waits for it to start, and goes on without it.
- **Sources:** Each process of a service gets a `SOCK_SEQPACKET` pair of its own. Stage 2 creates the pair and tells the log service which process has it, so a source cannot claim to be another one. Stage 2 also keeps the receiving end until the process has ended and the log service has stored everything: messages wait there before the log service starts and while it restarts.
- **No loss after a crash:** The service only peeks at the packets of a source, commits their messages, and then removes them from the socket. If it ends in between, the next process finds them again, and at most stores a few hundred messages twice. Its clients wait after each start until Stage 2 has given it all sources again, so that no query misses what still waits in a socket. It commits after 256 waiting messages of a source or 128 KiB, so that the socket does not fill up.
- **Never blocks:** A source does not wait for the service. When its socket is full, the next packet that fits reports how many messages were lost. A source may store 10,000 messages in 30 seconds. The service reports losses and skipped messages at the end of the window, when the source closes or at shutdown.
- **Threads:** The loop of the service only waits for messages and clients. All work with SQLite, which waits for the disk, runs on another thread in small steps, one at a time: a turn reads up to 256 messages of each source, so none of them delays the others.
- **Clients:** A query gives the latest messages of each source in the order of their time, at most 1,000, and with all that were written before the call. A client gets them in small parts, and only as fast as it asks. Between two parts, new messages are stored. A client that follows the log and is so slow that its next messages were removed gets an error. A client can have 8 streams open, and all together 64. A text that does not fit into a message of the connection is cut, and its end says so.
- **Own messages:** What the service itself logs goes directly to its store. Why the store does not work, such as a full disk, goes to the kernel log, and so do the last words of .NET when the service crashes: Stage 2 connects its error output to `/dev/kmsg`, which no other service gets. The same reason comes again only after 10 minutes, because the service stores the kernel log too, and a message about each failure would cause the next one.
- **Kernel log:** Stage 2 passes `/dev/kmsg` open for reading. The service stores the messages of the kernel, of PID 1 and of Stage 2 from `Info`, each with a limit of its own. It decodes the bytes that `/dev/kmsg` escapes and joins the lines of one message: a message of a process is complete when its next one begins, or 200 ms after its last line. It commits the kernel sequence number with the messages, and never a number inside a message, so a restart neither loses nor repeats one, even after trimming.
- **Stop:** When the machine stops, Stage 2 ends the log service after all others. It stores what is left, for at most 1 second, and marks the boot as ended. A boot without that mark did not end normally, or never started the service. When the service starts again in the same boot, it removes the mark.
- **Stage 2 ends first:** When Stage 2 crashes, or ends although the boot goes on, such as for a rebuild, the service sees that its connection is closed. It reads until every source is closed, for at most 1 second, commits and ends. It runs in a cgroup of its own, `/sys/fs/cgroup/melody-last`: the kernel does not kill it with Stage 2, and PID 1 gives the processes there 2 seconds before it kills them and starts Stage 2 again. The next service continues after the last number.
- **Copy of PID 1:** No service stores what PID 1 says while Stage 2 does not run. So PID 1 copies the kernel log to `/melody/early-log/<boot id>.txt` when it has mounted `/melody`, each time Stage 2 has ended, before each prompt of the recovery console, and just before a reboot. It does so every 10 seconds too while it waits for a build, for Stage 2 to be ready, or for a command, and when it cannot continue. After the first copy it only adds the new records, so the file keeps those that the kernel overwrites, and it writes nothing if there are none. A write that fails is done again the next time, without touching the records before. Past 8 MiB PID 1 starts the file again with what the kernel still has. It keeps the latest four boots. The first line has the version of the format, the boot, the kernel and the start in Unix milliseconds. The records follow as `/dev/kmsg` gives them.
- **Import:** After its start, the service adds the records of these copies that it does not have, in parts. A query waits for them. The copy of the running boot comes last: after a long stay in the recovery console, it has what the kernel log lost. The service then continues in the kernel log. It keeps the row of a boot as long as its copy exists, so that a copy whose messages were removed does not come back.
- **Confinement:** It runs as user 901 in the sandbox of all services, without network and with 96 MiB of memory. It can write only in its state directory, which no app can read. The right `ReadKernelLog` gives it the kernel log and `/melody/early-log`, where only PID 1 writes.

| Property of the database | Choice | Reason |
| :--- | :--- | :--- |
| Journal | Write-ahead log, exclusive lock | Few flushes, and no shared memory: only the service opens the file |
| Flushes | `synchronous=NORMAL`, and `FULL` for the start of a boot and for errors. A checkpoint flushes outstanding commits after 10 seconds, even if logging goes quiet | A power failure or a panic can undo the commits since the last flush, but does not damage the database |
| Transactions | At most one per second, at once after an error or 256 messages of a source | Each message on its own would wear the disk |
| Size | 256 MiB on a disk, 16 MiB in memory, and at most a tenth of the file system. The oldest messages go first | Freed pages are used again, so the file needs no vacuum |
| Damage | The file is renamed to `system.db.damaged` and a new one starts | A log must not stop the logging |

In a stateless boot the database is in memory, and lost at the restart. A first boot from a USB stick with a data partition stores the log there, including the messages from before the partition was formatted. An installation starts a new database on the new disk, with all messages of this boot that the kernel log still has.

In the recovery console, `logs` reads the kernel log and works without the service. It shows the last 100 messages of this boot: what PID 1, Stage 2 and the kernel said before the failure. `logs warnings` shows only warnings and errors. The console has no access to the boots before: Stage 2 answers for them with the operation `logs` of the development channel, which is the tool [`guest_logs`](06-build-qemu-and-mcp.md#qmp-and-mcp).

### Failures of PID 1

When PID 1 ends, the kernel panics, saves the end of its log and restarts after 10 seconds:

1. PID 1 writes an unhandled exception to `/dev/kmsg` before it ends. For a native fault, the kernel logs the address and the offset in `init`.
2. On UEFI machines, the kernel writes the last 10 KiB or more of its log to the firmware variables (`efi-pstore`). PID 1 loads that module first, because Alpine leaves it disabled.
3. The next boot reads the records from `/sys/fs/pstore` and shows them with `crashes`. It logs PID 1's fatal message or fault, falling back to the kernel panic line rather than a fault from another process or a previous boot.
4. When Stage 2 is ready, PID 1 moves the reports to `/melody/crash` and erases only the boot-time records. Without a disk or on a disk write failure it keeps the reports in `/run/melody-crash` instead, so they are lost at reboot. If neither copy could be made, the firmware records remain.

Until Stage 2 is ready, PID 1 counts panics, not individual records or oopses. Parts with the same header can belong to different boots; PID 1 separates them at part 1 or a gap of at least the 10-second restart delay.

| Failures in a row | What PID 1 does |
| :--- | :--- |
| 1 | Boots normally |
| 2 | Stops after mounting `/melody`, before building or spending a generation launch attempt |
| 3 or more | Stops in the recovery console before loading other drivers |

`retry` in the console continues the boot, and gives the generation all its attempts again. A copy of the system on trial ignores the count, because the panics before it are those of the other copy.

| Kernel parameter | Effect |
| :--- | :--- |
| `panic=10 printk.devkmsg=on log_buf_len=2M` | Set by the builder: restart after a panic, do not limit the rate of `/dev/kmsg`, and keep 2 MiB of the kernel log for the log service. The kernel needs 10.5 MiB of memory for it, because it reserves descriptions for many short records |
| `module.sig_enforce=1` | Set by the builder: the kernel loads only [modules that its own package has signed](04-capabilities-and-security.md#kernel-rights). It refuses all others with `EKEYREJECTED`, also from PID 1 |
| `watchdog.stop_on_reboot=0` | Set by the builder: the [watchdog](#hangs) also covers a restart that hangs. The drivers for Intel and AMD would stop it when the restart begins |
| `efi_pstore.pstore_disable=1` | Never write to the firmware variables, for a machine whose firmware does not support it. A failure then leaves no record, and the machine keeps restarting |
| `melody.grace_sec=N` | How long Stage 2 may take until it is [ready](#link-between-pid-1-and-stage-2) (90 seconds by default) |
| `melody.confirm_sec=N` | How long everything has to work before Stage 2 is ready (30 seconds by default). It is at most half of `melody.grace_sec` |
| `melody.target=<name>` | The [target](../02-services/02-service-manager.md#targets) whose services start, instead of the default one of the image |
| `melody.name=<name>` | The name of the machine, which its DHCP server shows: up to 63 letters, digits and hyphens (`melody` by default). System gives it to the kernel before the first service starts |
| `melody.set=<service>:<name>=<value>` | The value of a [setting](../02-services/02-service-manager.md#settings) of a service, once for each setting |
| `melody.max_attempts=N` | How often this boot starts a generation that fails, 1 to 10 (3 by default). The [failures in a row](#generations-and-recovery) are counted across boots, the limit is not stored |
| `melody.recovery=1` | Open the recovery console after mounting `/melody`, before starting a generation. It opens at most once per boot, and `retry` continues |
| `melody.watchdog_sec=N` | How long PID 1 may stay silent before the [watchdog](#hangs) resets the machine, 5 to 600 seconds (20 by default). `0` leaves the watchdog off |
| `melody.test_crash=managed` or `native` | Crash PID 1 on purpose instead of starting Stage 2, to test all this |
| `melody.test_crash=hang` | Stop PID 1 for ever instead of starting Stage 2, to test the watchdog |
| `melody.test_crash=kernel` | Make the kernel panic one second after Stage 2 is ready, once per boot |
| `melody.test_crash=system-start` | Crash Stage 2 on purpose before it is ready, each time, to test the [recovery](#generations-and-recovery) |
| `melody.test_crash=system-hang` | Stage 2 never gets ready, to test that PID 1 stops it after `melody.grace_sec` |
| `melody.test_crash=system-freeze` | Block the loop of Stage 2 one second after it is ready, once per boot, to test that PID 1 aborts it |
| `melody.test_crash=system-ready` | Crash Stage 2 on purpose one second after it is ready, once per boot, to test its restart and the [crash reports](#crash-reports) |
| `melody.test_crash=update-N` | Stop an [update](#writing-the-other-copy) for ever after its step N, or after the order with `update-6`, to cut the power there |
| `melody.test_crash=log-service` | Kill the [log service](#log-service) one second after Stage 2 is ready, once per boot, to test its restart |
| `melody.test_crash=service-signals` | Let a boot test choose which service dies or hangs, and when: the service `test.granted` of the test image creates a file such as `melody.time.kill` or `melody.network.stop` in its state directory, and Stage 2 sends `SIGKILL` or `SIGSTOP` to that service |

With `,<generation>` after `system-start`, `system-ready`, `system-freeze`, `log-service` or `kernel`, only the Stage 2 of that generation follows it. `melody-builder dev --append` sets these switches, and the [boot tests](06-build-qemu-and-mcp.md#boot-tests) use them.

In these switches, Stage 2 is ready when it has told PID 1 so.

Without UEFI, such as with the direct boot of QEMU, only the console shows the panic.

### Hangs

A kernel or a PID 1 that hangs leaves no panic. The hardware watchdog then resets the machine, which also ends a [trial](#a-copy-on-trial). PID 1 watches Stage 2 over their [link](#link-between-pid-1-and-stage-2).

```mermaid
flowchart LR
    H["Hardware watchdog"] -->|"watches"| K["Kernel and PID 1"] -->|"watches"| S["Stage 2"]
```

- **Start:** PID 1 opens `/dev/watchdog0` after the first coldplug, which loads its driver, and sets the time of `melody.watchdog_sec`. A hang before that is not covered: the timer of the firmware [ends with the start of the kernel](#which-copy-starts).
- **Feeding:** Only the loops of PID 1 feed the watchdog, never a timer, which would go on when a loop hangs. Each wait of PID 1 does it, and work that takes long runs beside such a wait. The hardware gets it four times per period.
- **Stopping Stage 2:** This takes at most 15 seconds and the time to kill what is left. PID 1 feeds the watchdog for at most 60 seconds meanwhile. When a process still exists then, the kernel cannot end it, and the watchdog resets the machine.
- **Installation:** The first start reads a whole partition to prove that it is blank, which can take long. PID 1 feeds the watchdog as long as this goes on, and stops after 10 minutes in which nothing happens. It has no such limit for `install` in the recovery console, where somebody watches.
- **Shutdown:** Writing everything to a slow disk is no hang, so PID 1 then allows 2 minutes. It stops the watchdog before power off, but not before a restart, and `watchdog.stop_on_reboot=0` keeps the drivers from doing that.
- **Report:** A reset leaves no record in the firmware. The log has what PID 1 [copied](#log-service) before, and the next boot logs an error when the hardware knows that the watchdog ended the one before.

| Driver | Machine | Resets |
| :--- | :--- | :--- |
| `iTCO_wdt`, with `lpc_ich` or `i2c-i801`, which create its device | Intel, and QEMU with `q35` | After the second period: 40 seconds by default |
| `sp5100_tco` | AMD | After one period |
| `wdat_wdt` | Any that describes its watchdog in ACPI | After one period |

They are the feature `watchdog` of the initramfs. Without a watchdog, PID 1 logs one warning, and somebody has to switch a machine that hangs off and on.

## Crash Reports

`CrashReporter` in PID 1 receives core dumps [from the kernel](03-linux-uapi.md#core-dumps) without starting a helper. It logs and reports crashes of Stage 2 as well as those of apps. For PID 1 itself, [the kernel keeps the log](#failures-of-pid-1).

| | Report | Full dump |
| :--- | :--- | :--- |
| Kept | For each accepted crash | With `melody.crash_dumps=1` on the kernel command line, and only when `/melody` is on a disk |
| Content | Component, generation, process, signal and address, time, registers of the crashed thread, mapped files | The core dump, compressed with Zstandard |
| Place | `/melody/crash` on a mounted disk; before the mount, without a disk or on a write failure, `/run/melody-crash` (lost at reboot) | `/melody/crash` |
| Name | `<number>-<component>-<pid>.txt`; the number grows with each report | The same with `.core.zst` |
| Size | At most 64 Ki characters | At most 256 MiB and a quarter of the free space |
| Kept per directory | 5 per component, 50 in total | 2 |
| Socket read deadline | 3 seconds | 10 seconds |

- **Admission:** One background thread receives one crash at a time. It accepts up to five per component in any 60 seconds and tracks up to 256 active components. It rejects the rest. The supervisor chooses the component's cgroup, not the process.
- **Time:** The deadline starts at acceptance. It cannot interrupt filesystem operations or bound the wait in the queue. The reporter closes the socket before flushing files. Supervision never joins the reporter, but shutdown still syncs the disk and can lose a report in progress.
- **Cut dumps:** Small mappings come first. The reporter saves whole Zstandard frames up to the compressed size limit. If a limit cuts the dump or the kernel stops early, the report marks it incomplete.
- **Failures:** Boot continues if reporting cannot start. A failed dump does not prevent a short report. Files are flushed before publication. The kernel log and process dump writers can run at the same time, so each removes only its own interrupted `.partial` files.
- **Reading:** `crashes` in the recovery console lists the reports, those of the kernel included, and shows the newest one even if the process dump listener could not start. Reports and dumps hold data of the process: [only root can read them](04-capabilities-and-security.md#spawn-confinement).

### Crash Service

The service `melody.crash` (`XenoAtom.Melody.CrashService`) replaces `CrashReporter`. It is ready, but the image does not start it yet. Clients read the reports with `ICrash`.

A report has up to two parts, which become one file, whichever comes first:

| Part | From | Content |
| :--- | :--- | :--- |
| .NET | The JSON file that .NET writes when it crashes. System gives it to the service with `AddFileAsync`. | The type of the exception, the C# stacks of all threads |
| Dump | The kernel, over [the coredump socket](03-linux-uapi.md#core-dumps), or a file `core.<pid>` from the time before the service | Component, process, signal and address, registers of the crashed thread, mapped files |

- **Native crashes have only the dump.** After a wrong memory access in native code (`SIGSEGV`), the crash reporter of .NET 11.0.1 crashes itself on musl. It leaves an empty `*.crashreport.json.tmp`, and the address in the dump is then the one in `libcoreclr.so`, not the first one. Exceptions, `Environment.FailFast` and `SIGABRT` give both parts.
- **C# stacks are those of the threads at the end.** An exception that nobody catches after an `await` shows the method that waited, not the one that failed first.
- **Joining:** Both parts have the same boot and process id, a time less than 5 minutes apart, and the same component. So a process id that is used again gives a new report, and of two crashes that match, the part joins the one closest in time. A file from before this boot is never joined.
- **Waiting:** The crashed process stays until its report is on the disk, but at most 8 seconds. The kernel has 3 seconds to send the notes. The service never reads the memory of the process.
- **Threads:** Each dump has a thread of its own, at most 16 at the same time. The loop only accepts connections, so a slow dump holds up neither other crashes nor clients.
- **Restart:** System keeps the socket. A crash waits in its queue for the next process of the service. When the service itself crashes, it ends at once, because it is not dumpable. Nobody receives its dump, so System then gives the report of .NET to the next process of the service, or only the signal with `AddExitAsync` when there is none.
- **Trust:** The kernel says who crashed: it gives the cgroup of the process. The JSON file and the names in a dump come from the process. The service reads at most 256 KiB of JSON, 16 levels deep, and keeps what is readable of a damaged file. Control characters and line breaks in it become spaces.
- **Limits:** As in the table above: 5 crashes per component in 60 seconds, 5 reports per component and 50 in total. The two parts of a crash count once.
- **Disk errors:** Up to 16 reports of dumps stay in memory. The service writes them again each minute and when it stops. `AddFileAsync` and `AddExitAsync` fail instead, so that System tries again.
- **Crashes of the kernel:** The service copies the records of [`pstore`](#failures-of-pid-1) when it starts, the latest 5. Only `BootConfirmedAsync` erases them, and only when their reports are on the disk. If a deletion fails, the call fails with `Unavailable`; a later call retries the failed records without erasing any new ones from this boot.
- **Files:** `<number>-<component>-<pid>.txt` in the state directory. The first line is what `ListAsync` shows, in JSON.

## Two Copies of the System

A disk that a machine starts from has two copies of the system, A and B. An update writes the copy that does not run, and the machine tries it once. Only a copy that has worked becomes the default.

| # | Partition | Size | Content |
| :---: | :--- | ---: | :--- |
| 1 | `MelodyEFI`, FAT32 | 256 MiB | The boot loader, and for each copy its kernel, its initramfs and its settings |
| 2 | `MelodyOS-A` | 1 GiB | The read-only image of copy A |
| 3 | `MelodyOS-B` | 1 GiB | The read-only image of copy B. Empty on a new disk. |
| 4 | `MelodyData`, ext4 | the rest | `/melody`. Both copies use it. |

The builder makes the first three larger when the image needs it. The disk of a machine that QEMU starts directly has only the first and the last one.

```text
EFI/BOOT/BOOTX64.EFI          the boot loader. An update never touches it.
melody/default                512 bytes. The first letter is A or B.
melody/machine.cfg            optional, one line: cmdline=…   What belongs to this machine, not to an image.
melody/a/boot.cfg             kernel=, initrd=, cmdline=      Without this file the copy does not exist.
melody/a/image.json           version, generation, architecture, length and SHA-256 of the image, the kernel and the initramfs
melody/a/vmlinuz
melody/a/initramfs.cpio.zst
melody/b/…
```

`melody/default` is one sector and is overwritten in place, so a power cut leaves the old letter or the new one. The builder also writes `image.json` beside `melody-os.erofs`.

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
| 1 | Check the architecture, the command line and the sizes | As before |
| 2 | Write zeros over `boot.cfg`, then delete it and all its other files | Does not exist |
| 3 | Write the image to its partition, then the kernel, the initramfs and `image.json` | Does not exist |
| 4 | Read all of it from the disk, not from the memory of the kernel, and compare the SHA-256 | Does not exist |
| 5 | Write `boot.cfg.new`, and rename it to `boot.cfg` | Can start |

- **Only the default copy can write the other one.** While the default does not start, the other copy is the one that the machine needs. The kernel also refuses to open the partition of the running image for writing, because it is mounted.
- **A new start for the image:** Step 2 also deletes the [boot records](#generations-and-recovery) of the other images. An image that failed before and is written again gets all its attempts.
- **Files whose space is marked as free** can be on the EFI system partition after an interruption, because FAT writes the name of a file and its space separately. All of them are deleted before the first new file gets space, and none is written over. A `boot.cfg` in this state would be dangerous: the copy would still start and become the default, and the next update would write over its settings. That is why step 2 makes it unusable before it deletes it.
- **`errors=continue`** is an option of the mount: without it, Linux makes the partition read-only at the first such file. The builder creates the folders of both copies, and an update never changes them.
- **Space that is marked as used and belongs to no file** is the opposite, and rarer. Nothing frees it, so after many such power cuts an update can report that the space is missing.
- **What no order of writes covers:** Both copies share the allocation table of the EFI system partition. A disk that damages more than the sector it writes, when it loses its power, can damage the copy that runs. Flash without protection against power loss can do this, and disks that emulate sectors of 512 bytes on larger ones.
- **The source** is an `ISystemImageSource`. The only one is `SystemDiskSource`: the default copy of another disk with Melody, which is opened read-only.
- **The order for the trial comes last.** When the firmware refuses it, the update ends with an error and the default stays.

The operation `update` of the development channel does all of this and restarts the machine. The [boot tests](06-build-qemu-and-mcp.md#boot-tests) use it.

### A Copy on Trial

```mermaid
flowchart TB
    O["Copy A writes <code>trial.json</code>, then<br/>orders copy B from the firmware"] --> T["Copy B runs, on trial"]
    T -->|"System says that it is ready"| D["B is the default,<br/><code>trial.json</code> is deleted"]
    T -->|"System fails, or the root or<br/>the disk is unavailable"| L["PID 1 logs the reason<br/>and restarts"]
    T -->|"Panic, reset or power cut"| A["Copy A runs. It finds <code>trial.json</code><br/>and logs that the trial has failed"]
    L --> A
```

- **One attempt:** On trial, PID 1 neither tries a generation again nor waits in the recovery console, and the failure does not count for the generation. It opens the console only with `melody.recovery=1`.
- **The reason is in the log of the other copy:** Both copies have the same `/melody`. Before the restart, PID 1 [copies the kernel log](#log-service) to it, and mounts it for that when the trial fails earlier. After a panic, the [record of the firmware](#failures-of-pid-1) has the reason.
- **Confirmation:** When System is ready, PID 1 confirms the generation, then the copy: it writes `melody/default`, and deletes `trial.json` last. A power cut between these steps leaves one of two copies that both work. It then deletes the boot records of images that no copy contains any more.
- **Only a trial restarts by itself.** When the default copy fails, or the one that runs because the default is damaged (`only`), PID 1 opens the recovery console: the boot loader would choose the same copy again.
- **`rollback`** in the recovery console goes back to the previous generation of this image. When there is none, it orders the other copy once and restarts. Before trial confirmation, a reset alone returns to the default; after confirmation, rollback uses the default now on disk, not the reason recorded at boot. This also works in a machine whose drivers bring the kernel down, because PID 1 mounts the variables of the firmware before it loads them.
- `/melody/bin/trial.json` has the letter of the copy, its generation, the time of the order, and `failed` as soon as another copy has started after it.

## Filesystem and Persistence

In every boot mode Stage 1 makes the system image the **read-only root** before it starts Stage 2. Only the filesystems mounted over it are writable: the **kernel virtual filesystems**, the **tmpfs mounts** and the **Melody state** (`/melody`).

```mermaid
flowchart TD
    Root["/ (read-only EROFS: raw melody-os or GPT MelodyOS-A/B)"]
    Root --> Lib["/lib (ld-musl, libxenoatom_linux.so, modules/, firmware/ with --hw-gpu)"]
    Root --> Etc["/etc, /sbin/mke2fs+mkfs.fat"]
    Root --> Usr["/usr"]
    Root --> MntOs["/mnt/os (the same image, without the mounts that cover it)"]
    Root --> KernelFS["/proc, /sys, /sys/fs/cgroup, /dev, /dev/pts"]
    Root --> Tmpfs["/run, /tmp, /dev/shm (tmpfs RW)"]
    Root --> Melody["/melody (ext4 RW on MelodyData, or tmpfs RW when stateless)"]

    MntOs -. "apps of the image, mounted read-only" .-> Apps
    Usr --> UsrLib["/usr/lib (Mesa/LLVM, ICU, OpenSSL, libdrm, vulkan)"]
    Usr --> UsrShare["/usr/share (icu, vulkan/icd.d, zoneinfo, hwdata)"]
    Usr --> Dotnet["/usr/dotnet (dotnet, host/fxr, Microsoft.NETCore.App, XenoAtom.Melody.App)"]

    Melody --> Bin["/melody/bin (boot-record.*.json, gen-*/ added on this machine)"]
    Melody --> Apps["/melody/apps/id/ (Entry.dll, .runtimeconfig, .deps, melody-app.json)"]
    Melody --> Shared["/melody/shared/XenoAtom.Melody.App/ver/ (frameworks of added generations)"]
    Melody --> Config["/melody/config (install-manifest.json, policies)"]
    Melody --> State["/melody/state (per-app private RW data)"]
```

### Switch to the Read-Only Root

Stage 1 reads the command line from procfs, completes the early mounts and subscribes to uevents before coldplug. Once the boot disk is available:

1. Mount the EROFS image at `/mnt/os` (`ro,nosuid,nodev`). Read both `modules.dep` files for the running release. The builder writes a sorted dependency list from the same kernel package, so an identical list means no new drivers. A missing or unreadable list fails the switch.
2. Check the image directories relative to its root with `openat2`, refusing symlinks and mount crossings. Clone a **nonrecursive** view of the image onto its own `/mnt/os`, then **recursively** clone `/proc`, `/sys`, `/dev`, `/run` and `/tmp` into it with `open_tree` and `move_mount`. This includes devpts, shared memory and cgroup v2.
3. From the image, call `pivot_root(".", ".")` then `umount2(".", MNT_DETACH)`. Linux 7.3 mounts the initramfs over the immutable `nullfs`, so the old root can be detached.[^nullfs] Firmware lookups follow PID 1's new root.
4. Unlink the old files through the retained initramfs directory descriptor, never following links or crossing mounts (including bind mounts). PID 1 stays alive with its original console descriptors and mapped `/init`, musl and native shim. Detachment alone would not reclaim the other files. The reported saving (about 9 MiB) estimates the change in system-wide `Shmem`. Cleanup errors are warnings, not a reason to pivot again.
5. If the module lists differ, reload the database and coldplug with the image's modules and firmware. The same netlink subscription remains open throughout the switch. Stage 1 drains queued events synchronously, not from a concurrent loader.
6. Mount `/melody`, create its directories and mount the apps of the image in it, then prepare the generation. For each Stage 2 launch, map a fresh devtmpfs `/dev/console` onto its three standard streams, or use `/dev/null` if opening the console failed. This never replaces PID 1's recovery streams.

A failed switch detaches the image and its clones, leaving the early mounts in the writable initramfs. A later storage failure opens the same recovery console on the read-only root. `retry` resumes at the failed step, without repeating completed mounts or the pivot. If this preparation fails, Stage 1 detaches the new mount before retrying; it does not undo writes to a persistent disk.

With no separate OS image, a complete initramfs (`melody-builder build --with-managed-os`) instead gets the same nonrecursive `/mnt/os` view and is sealed read-only in place with `mount_setattr`. Its files stay in memory. The same storage selection applies: persistent if configured, otherwise tmpfs.

### Mounted Filesystem Layout

| Mountpoint | Source / Backing | FS Type | Flags / Size | Ownership & Purpose |
| :--- | :--- | :--- | :--- | :--- |
| `/` | raw `melody-os.erofs`, or GPT `MelodyOS-A` or `MelodyOS-B` | `erofs` | `ro,nosuid,nodev` (~392 MiB on disk) | Immutable OS image, demand-paged from block storage: `/usr` (native libraries, shared data, pinned `.NET 11` runtime, content-addressed `XenoAtom.Melody.App/0.1.0-g<hash8>/`), `/lib` (`ld-musl`, `libxenoatom_linux.so`, every packed kernel module for hotplug, and `firmware/` with `--hw-gpu`), pinned `/sbin/{mke2fs,e2fsck,mkfs.fat,fsck.fat}`, and `/etc/{passwd,group,ssl,mke2fs.conf}` (zero `/bin/sh`) |
| `/proc` | kernel | `proc` | `nodev,nosuid,noexec` | Process & kernel status, `/proc/cmdline` |
| `/sys` | kernel | `sysfs` | `nodev,nosuid,noexec` | Hardware topology, `MODALIAS`, `/sys/block/*/serial` |
| `/sys/firmware/efi/efivars` *(started by the boot loader)* | firmware | `efivarfs` | `nodev,nosuid,noexec` | Variables of the firmware, with the order to [start the other copy once](#which-copy-starts) |
| `/sys/fs/cgroup` | kernel | `cgroup2` | `nodev,nosuid,noexec` | Per-generation and per-app cgroup v2 resource quotas and reliable teardown |
| `/dev` | kernel | `devtmpfs` | `nosuid,noexec` | Least-privilege device nodes (`0666` pseudo, `0660` `video`/`render`/`input`/`audio`/`disk`/`kvm`/`plugdev`, `0600` `virtio-ports`) plus `/dev/{fd,stdin,stdout,stderr,virtio-ports/*,char/*,block/*}` |
| `/dev/pts` | kernel | `devpts` | `nosuid,noexec` | Pseudo-terminal devices |
| `/dev/shm` | RAM | `tmpfs` | `size=128m,nodev,nosuid,noexec` (`1777`) | POSIX shared memory |
| `/run` | RAM | `tmpfs` | `size=64m,nodev,nosuid,noexec` | Volatile Stage 1/2 runtime state (`/run/melody-system`), the coredump socket and volatile crash reports (`/run/melody-crash`, `0700`) |
| `/tmp` | RAM | `tmpfs` | `size=256m,nodev,nosuid,noexec` (`1777`) | Volatile temporary files |
| `/mnt/os` | same as `/` | `erofs` | `ro,nosuid,nodev` | The image without the filesystems that cover it: its generation (`/mnt/os/melody/bin`), its apps (`/mnt/os/melody/apps`) and its shared framework. It is the same inode as `/`: the supervisor refuses to grant either one to a component |
| `/usr/dotnet/shared/XenoAtom.Melody.App` *(only with an added generation)* | RAM mountpoints and symlinks | `tmpfs` | `ro,size=1m,nodev,nosuid,noexec` after populating | Mounted only when `/melody/shared/` has framework versions that the image does not have; bind mounts `/mnt/os/.../<version of the image>` and links `/melody/shared/.../<added version>`, both visible to confined components, so that an added generation finds its exact framework |
| `/melody/apps/<id>` *(apps of the image)* | `/mnt/os/melody/apps/<id>` | `erofs` | `ro,nosuid,nodev` | An app of the image, always in the version that its framework belongs to |
| `/melody` | `MelodyData` (direct: partition 2, UEFI: partition 4) or RAM (stateless) | `ext4` (persistent) / `tmpfs` (stateless) | `nosuid,nodev` | Supervisor-owned `bin/` (`boot-record.<generation of the image>.json`, `trial.json`, and `gen-<id>/` with `XenoAtom.Melody.System.*` + `generation-manifest.json` for added generations), `apps/<id>/` (`<Entry>.dll`, `.runtimeconfig.json`, trimmed `.deps.json`, `melody-app.json`), `shared/XenoAtom.Melody.App/<ver>/`, `config/` (`install-manifest.json`, policies), `crash/` (`0700`, [crash reports](#crash-reports), persistent disk only), `early-log/` (`0750`, [copies of the kernel log](#log-service) that PID 1 writes and the log service reads), and `state/` with a directory for each service (`0700`, owned by its user), such as the one of the [log service](#log-service) *(optional `src/`, `obj/`, `packages/` only when `melody.mode=selfhost` is used; GPT Partition 1 is the FAT32 `MelodyEFI` ESP. It is mounted only while it is used, and no directory shows it)* |

### Confined App Filesystem View

A confined component starts in a mount namespace of its own, which contains only what it was granted. The supervisor builds it from the launch specification, and [the same list gives the Landlock rules](04-capabilities-and-security.md#component-file-view). The demo app (`melody.demo`, UID/GID `65534`) sees:

| Path | Content | Mount |
| :--- | :--- | :--- |
| `/` | Only the directories that lead to the paths below | `tmpfs`, `ro,nosuid,nodev,noexec` |
| `/usr/dotnet`, `/usr/lib`, `/lib`, `/usr/share/icu`, `/usr/share/vulkan`, `/etc`, `/melody/shared` when present, `/melody/apps/melody.demo` | The runtime, its libraries and data, and the app | `ro,nosuid,nodev` |
| `/sys/devices/system/cpu` | Topology of the CPUs | `ro,nosuid,nodev,noexec` |
| `/sys/fs/cgroup` | The cgroup of the app, with its limits | `ro,nosuid,nodev,noexec` |
| `/proc` | An instance of its own: its processes, without the global files | `ro,nosuid,nodev,noexec` |
| `/dev/null`, `/dev/zero`, `/dev/urandom` | The devices; only `/dev/null` can be written | `ro,nosuid,noexec` |
| `/melody/state/melody.demo` | Its private data, and its working directory | `rw,nosuid,nodev,noexec` |
| `/run/melody-demo-probe-*.sock` | One socket for the Landlock check; the listener closes before the live session | `ro,nosuid,nodev,noexec` |

The app finds no other path (`ENOENT`), such as the directories of other apps, the rest of `/run`, the [crash reports](#crash-reports) and their socket, `/sbin`, `/mnt/os` and all other devices. The kernel still [reports a crash of the app](03-linux-uapi.md#core-dumps), because it does not look for the socket in the namespace of the app. [04](04-capabilities-and-security.md#component-file-view) lists what the app checks at startup, and which layer refuses it.

The build worker sees its configured SDK and runtime dependencies, not the demo, Vulkan manifests or probe socket. Its sources, package feed and NuGet configuration are read-only; only its work and staging directories are writable. Stage 2 keeps the system view. In a stateless boot the data is on a tmpfs and **not persistent**.

Durable V1 needs ownership, symlinks, case sensitivity, atomic rename and `fsync`. FAT32 is an ESP/archive carrier, not the build filesystem. First-boot installation is handled by `MelodyInstaller` (resolved in [Q5](07-open-questions.md#q5-persistent-storage-with-a-managed-builder)): `GptDiskFormatter` writes a pure-C# GPT table (`MelodyEFI` + `MelodyData`), triggers `BLKFLSBUF`+`BLKRRPART` via `LinuxBlockDevice`, invokes pinned Alpine `v3.25` `/sbin/mkfs.fat` and `/sbin/mke2fs` directly through `xenolinux_spawn` (zero `/bin/sh`), mounts Partition 2 onto `/melody`, creates its directories, and writes `/melody/config/install-manifest.json`. For a [standalone UEFI disk](06-build-qemu-and-mcp.md#storage-and-uefi), the host has already written the GPT, ESP and OS. Stage 1 initializes only a verified blank `MelodyData` partition, with the same directories and manifest. Never auto-format state after a mount failure.

### Preparing a Disk

The service `melody.storage` (`XenoAtom.Melody.StorageService`) is the only one that can partition and format a disk. No image starts it yet: PID 1 still does this work with `MelodyInstaller`. Four rules protect the data of a person, and in doubt the disk stays as it is:

1. **Data is only erased with permission.** A disk that is not blank stays as it is without `EraseExisting`, which only a person can give, for one disk. Also with it, a disk with a system of Melody on it stays.
2. **Blank means that every byte is zero.** The service reads the whole disk once, from the disk itself and not from a cache, and meanwhile nobody can mount a part of it. A disk with a sector that cannot be read is not blank.
3. **The disk that Melody runs from is never partitioned.** Only its data partition is formatted, when that one is blank. When the service cannot find out which disk it is, it partitions none.
4. **Damage is no reason to format.** A disk with a damaged GPT stays as it is, also with `EraseExisting`. So does one with only the protective MBR of a GPT. A partition whose file system cannot be mounted has data like any other.

The service first writes the partition table, then creates each file system on a partition that is still blank. So a preparation that ended between two steps goes on the next time, when the table is exactly one that Melody writes and the rest of the disk is blank. One that ended in the middle of a file system has left data, and only `EraseExisting` starts it again. One that ended in the middle of the partition table, which takes a moment, has left a damaged GPT. By rule 4 Melody never touches that disk again, and a person has to erase its first and last MiB on another computer.

The kernel does not know the new partitions before it reads the table again, which only root can ask for. So `mkfs.fat` and `mke2fs` get the whole disk with the offset of the partition. `mke2fs` runs with `nodiscard`: otherwise it first tells the disk to forget its content, and a wrong offset would take the partition table with it. 
A disk that is pulled out can leave its name to the next one. So the service keeps the disk open from the first check to the end, and the kernel gives the name to nobody else meanwhile. Before each program, it compares the number, the size and the table of the disk with those that it has checked.

One disk can also have two names, for example with two cables, and the kernel does not know that both are the same. So a disk with the partition table of another one stays as it is. Two names of a disk without a GPT are not recognized.

[^landlock]: [Linux Landlock configuration and ABI probing](https://docs.kernel.org/7.3/userspace-api/landlock.html#kernel-support).
[^modules]: [Linux `finit_module` compression and version checks](https://man7.org/linux/man-pages/man2/finit_module.2.html).
[^nullfs]: [`pivot_root` from the initramfs over `nullfs`](https://docs.kernel.org/7.3/filesystems/ramfs-rootfs-initramfs.html#what-is-initramfs), added by [this series](https://lkml.iu.edu/hypermail/linux/kernel/2602.0/09476.html).
[^exec]: [MSBuild `Exec` implementation](https://github.com/dotnet/msbuild/blob/main/src/Tasks/Exec.cs).
[^minver]: [MinVer's `MinVerSkip` setting](https://github.com/adamralph/minver#can-i-disable-minver).
[^restore]: [.NET restore configuration, caches, locks, audit, and artifact paths](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-restore).
