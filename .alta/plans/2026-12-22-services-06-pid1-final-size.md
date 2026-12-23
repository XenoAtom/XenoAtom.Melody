---
title: "Services 6: PID 1 keeps only what nobody else can do"
status: done
created: 2026-12-22
summary: Crash reports, devices and disks become services. PID 1 mounts the disk, starts System, watches it and stops the machine. When no system starts, a rescue mode does, with the same services and tools.
---

# Services 6: PID 1 keeps only what nobody else can do

PID 1 is the one program that cannot be replaced while the machine runs, and when it ends, the kernel panics. Today it also receives crash dumps, loads all drivers, formats disks and compiles the system. After this plan these are services that can crash and restart. No change of a service ever needs a change of PID 1 again.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 5](2026-12-22-services-05-service-manager.md).

## What changes

### What leaves PID 1

| Today in PID 1 | Goes to |
| :--- | :--- |
| Core dumps and crash reports, reading the log of a kernel panic | `melody.crash` |
| All drivers and rights in `/dev`, except what the disk needs | `melody.devices` |
| Partitions and formatting | `melody.storage` |
| Compiling the system on the machine (`melody.mode=selfhost`) | System |
| Recovery console with 11 commands | Rescue mode, and a console with 6 commands |

What stays: the first mounts, the drivers for the disk, the read-only root, `/melody`, the choice of a generation, watching System, the copy of the kernel log, and the end of the machine.

### How a boot goes now

```mermaid
flowchart TB
    A["PID 1: first mounts, drivers of the disk,<br/>read-only root"] --> B{"/melody?"}
    B -->|"mounted"| N["System with its normal target"]
    B -->|"not prepared yet"| S["System with the target <b>setup</b>"]
    S -->|"disk prepared: restart"| B
    B -->|"cannot be mounted"| T{"Copy on trial?<br/>(plan 9)"}
    N -->|"every generation<br/>has failed"| T
    T -->|"yes"| O["Restart. The other copy starts."]
    T -->|"no"| R["System with the target <b>rescue</b>"]
    R -->|"has ended 3 times"| X["Console of PID 1"]
```

- **The normal target** tries the generations of this image as in [plan 9](2026-12-22-services-09-two-copies.md): first one that was added on the machine, at last the one inside the read-only image.
- **`setup` and `rescue` always use the one inside the image** (`RootFileSystem.ImagePath` + `/melody/bin`). Nothing on the machine can change it. They start only a few services, so they work in most cases where the normal target does not.

### `melody.crash`

```csharp
[MelodyContract("melody.crash", 1, Json = typeof(CrashJson), MaxAttachments = 1)]
public interface ICrash
{
    [RequiresPermission("read", PermissionLevel.Sensitive), Idempotent] Task<CrashInfo[]> ListAsync(CancellationToken cancellationToken = default);
    [RequiresPermission("read", PermissionLevel.Sensitive)] IAsyncEnumerable<string> ReadReportAsync(string id, CancellationToken cancellationToken = default);   // Its text, in parts of 16 KiB
    [RequiresPermission("read", PermissionLevel.Sensitive), Idempotent] IAsyncEnumerable<CrashInfo[]> WatchAsync(CancellationToken cancellationToken = default);

    // Only System has this permission
    [RequiresPermission("system", PermissionLevel.Restricted)] Task AddFileAsync(CrashFile kind, string component, int processId, OwnedFd file, CancellationToken cancellationToken = default);
    [RequiresPermission("system", PermissionLevel.Restricted)] Task AddExitAsync(string component, int processId, int signal, DateTimeOffset time, CancellationToken cancellationToken = default);
    [RequiresPermission("system", PermissionLevel.Restricted)] Task BootConfirmedAsync(CancellationToken cancellationToken = default);
}

public sealed record CrashInfo(string Id, DateTimeOffset Time, Guid Boot, string Component, int ProcessId, string Signal, string? Exception, string? Method);
public enum CrashFile { RuntimeReport, CoreDump }
```

**The crash of System itself is received by the same service, its child.** This was tested on Melody's kernel: a process that crashes keeps all its descriptors until its dump is taken, so its children still live. The kernel ended the receiver 2 ms after the crashed process, and that one waited until the receiver had written its report and closed the connection.

```mermaid
sequenceDiagram
    participant S as System
    participant K as Kernel
    participant C as melody.crash
    participant I as PID 1
    Note over S: crashes
    K->>C: connection to coredump.sock
    C->>K: accept, and wait for me (COREDUMP_WAIT)
    K->>C: the dump
    C->>C: writes the report
    C->>K: closes
    K->>I: System has ended
    I->>I: ends the rest, starts System again
```

- **System creates the socket** `/run/melody-crash/coredump.sock`, keeps it for its whole life, and gives a copy to each instance of the service. A crash while the service restarts waits in the queue.
- **`core_pattern` names the socket only while the service is `Ready`.** Nobody else would accept the connection, and a crashed process then hangs until it gets `SIGKILL` (also tested). At all other times the pattern is the file `/melody/crash-early/core.%p`. The kernel looks for it in the mount namespace of the crashed process, and services do not see this folder, so only System leaves such a file, and a service that crashes then ends at once. All components have a limit of 16 MiB for it (`RLIMIT_CORE`): the notes come first, and nobody reads the memory after them. With a limit of 0 there is no file. When the service has failed too often or was stopped, System itself accepts the connections that wait and closes them.
- **The service gives no dump of itself** (`PR_SET_DUMPABLE`, first statement of its program). It would wait for itself. Its crash is not lost: System waits for the end of the process, and gives the next one the report of .NET, or with `AddExitAsync` only the signal. After a wrong memory access in native code there is no usable report, because the reporter of .NET crashes itself on musl.
- **The kernel says which component crashed, not the process.** In `/proc` a service sees only itself. But the connection gives a descriptor of the crashed process (`SO_PEERPIDFD`), and `PidFd.GetInfo` the id of its cgroup. This is the inode number of a folder in `/sys/fs/cgroup`, whose name only the supervisor gives: `melody/system/<service>`, or `melody-last/<service>-<number>` for the log. Name, arguments and number of threads come from the notes of the dump.
- When System starts, it passes the files in `crash-early` to the service with `AddFileAsync` and deletes them.

**.NET's own report** shows the C# methods, which a core dump does not. .NET 11 writes one before the process ends (tested, 13 KB, with exceptions, `Environment.FailFast` and `SIGABRT`). After a wrong memory access in native code, its reporter crashes itself on musl, so there is only the dump. System sets three variables for each service, and for itself through PID 1:

```text
DOTNET_EnableCrashReportOnly=1
DOTNET_CrashReportRootPath=/run/melody/crash        a folder that exists: a small tmpfs of its own for each process, and /run/melody-crash for System
DOTNET_CrashReportTimeoutSeconds=5                  less than the 10 s after which System kills a process that it has aborted
```

- The file is `<folder>/.dotnet/crash-reports/report-<time>-<process>.crashreport.json`, and only its owner may read it. So System keeps the tmpfs of a service open, looks for the file when a signal has ended the process, and passes it on. It deletes its own files when they are stored or refused as `Exhausted`, and a `*.crashreport.json.tmp` without reading it. The service wrote the folder: open it without links (`RESOLVE_NO_SYMLINKS`), accept a regular file of 256 KiB at most, and escape its text as `SystemLog.CleanLines` does.
- `melody.crash` joins both by the process id: exception and C# stacks of all threads, then signal, registers and modules.

**Kernel panics:** PID 1 still mounts `pstore` and loads `efi-pstore` before any other driver, and counts the records whose first line starts with `Panic#`. Reading, joining and erasing them moves to the service. It erases them in `BootConfirmedAsync`, because the count of PID 1 means "boots in a row that failed".

The classes `CrashReporter`, `CrashReport`, `CrashReportStore`, `ElfCoreSummary` and the reader of `KernelCrashLog` move to `XenoAtom.Melody.CrashService`. Reports are in the state directory of the service. Old ones in `/melody/crash` are not moved.

### `melody.devices`

It does what PID 1 does today with `DeviceManager`: listen for new devices, load the driver of each one, set the rights in `/dev`. Then it sets the condition `devices.ready`. Its contract only reads:

```csharp
[MelodyContract("melody.devices", 1, Json = typeof(DevicesJson))]
public interface IDevices
{
    IAsyncEnumerable<DeviceEntry> ListAsync(CancellationToken cancellationToken = default);   // A PC has hundreds. Not [Idempotent]: asked again, it would give each device twice.

    /// <summary>The devices of one subsystem, such as "input" or "drm". Again after each event of one of them, also when a monitor is plugged into a card.</summary>
    [Idempotent]
    IAsyncEnumerable<DeviceEntry[]> WatchAsync(string subsystem, CancellationToken cancellationToken = default);
}

// Path: its folder in /sys, which names the device. Id: such as "pci:8086:15f3". File: such as "input/event3".
public sealed record DeviceEntry(string Path, string Subsystem, string? Name, string? Id, string? Driver, string? File);
```


- **PID 1 loads only the drivers of the initramfs, and this now contains only those of the disk and of the watchdog.** `MelodyDevOrchestrator.PartitionModuleFeatures` puts `base`, `watchdog`, `virtio`, `nvme`, `ata`, `scsi`, `usb`, `erofs`, `ext4` and `vfat` there, and everything in the image. PID 1 needs `vfat` for the partition of the boot loader, and it opens the watchdog before System starts. The feature `virtio` is split: graphics, input, network and `virtiofs` become `virtio-devices`.
- PID 1 closes its connection for hotplug events before it starts System.
- After a restart the service reads all devices again from `/sys`. That is the same code as after lost events (`ReconcileAfterLoss`).
- `MelodySystemHost`, which owns display and input until plan 11, waits for `devices.ready`, 10 s at most.

> [!IMPORTANT]
> Whoever may load a module controls the kernel. So the kernel command line gets `module.sig_enforce=1`: only modules with the signature of the kernel package load. This was tested on Melody's kernel with user id 903 and no other right: the original module loads, and one with a changed byte is refused (`Key was rejected by service`).

### `melody.storage`

```csharp
[MelodyContract("melody.storage", 1, Json = typeof(StorageJson))]
public interface IStorage
{
    [Idempotent] Task<DiskInfo[]> ListDisksAsync(CancellationToken cancellationToken = default);
    [Idempotent] IAsyncEnumerable<DiskInfo[]> WatchDisksAsync(CancellationToken cancellationToken = default);

    /// <summary>Partitions and formats a disk for Melody. The last item has the step <c>done</c>.</summary>
    [RequiresPermission("prepare", PermissionLevel.Restricted)]
    IAsyncEnumerable<PrepareProgress> PrepareDiskAsync(string disk, PrepareOptions options, CancellationToken cancellationToken = default);
}

public sealed record DiskInfo(string Path, string Model, long Bytes, bool IsReadOnly, bool IsBootDisk, string Content);
public static class DiskContent { /* The texts "blank", "melody", "other", "damaged". An enum in an answer could never get a new value. */ }
public sealed record PrepareOptions(bool EraseExisting);
public sealed record PrepareProgress(string Step, int Percent);   // "checking", "partitioning", "formatting", "done"
```

**It needs no administrator right.** It opens the whole disk as a member of the group `disk`, and formats each partition through its offset. The kernel does not need to know the partitions yet: PID 1 reads the table again before it mounts. These two commands were tested as a normal user, and both file systems are correct:

```sh
mkfs.fat -F 32 -s 1 -n MELODYEFI --offset 2048 /dev/vda 65536
mke2fs -t ext4 -F -L MelodyData -q -E offset=68157440,nodiscard /dev/vda 980992k
```

`-s 1` corrects a fault of today. Without it, a partition of 64 MiB gets 16,344 clusters, and FAT32 needs at least 65,525. Some firmware then reads it as FAT16. Without `nodiscard`, `mke2fs` first tells the disk to forget its content, and a wrong offset would take the partition table with it.

**The safety rules of `MelodyInstaller` stay, and move with it:**

1. A disk that is not blank is only erased with `EraseExisting`. `SetupRunner` sets it only when the kernel command line has `melody.install_force=1` and the exact name of the disk, never for `auto`.
2. Blank means that every byte is zero. This reads the whole disk once.
3. The disk that contains the running image is never partitioned. When its data partition is blank, only that one is formatted.
4. A damaged partition table, or a file system that cannot be mounted, is never a reason to format.

### The targets `setup` and `rescue`

```csharp
[assembly: Target("rescue", "melody.log", "melody.crash", "melody.devices", "melody.storage", "melody.network")]
[assembly: Target("setup", Includes = ["rescue"])]
```

PID 1 passes the target in the variable `MELODY_TARGET`, and in `rescue` also the reason (`MELODY_RESCUE_REASON`). In `setup`, `MELODY_SETUP_DISK` names the disk. Plan 8 adds the access from the PC to `rescue`.

**`setup`** is the first boot. PID 1 mounts a `tmpfs` on `/melody`. `SetupRunner` in System calls `PrepareDiskAsync` with the disk that PID 1 has found for `melody.install`, logs the progress, and System sends `restart` without a generation to PID 1. PID 1 ends System, mounts the new partition, creates its folders, and starts System with its normal target. When the disk must not be touched, System says why and stays as it is.

**`rescue`** replaces the console. System writes the reason and what to do on `/dev/console`. The screen has no other program then. It does not start `MelodySystemHost`. When the disk cannot be mounted, `/melody` is a `tmpfs`. PID 1 confirms nothing and counts no failure of a generation in this mode, and a restart tries the normal target again. "Has ended 3 times" means three failures in a row, by the rule of plan 9 (`02-boot-and-self-hosting.md`, "Generations and Recovery").

To leave it, `melody.services` gets one more method. PID 1 then forgets the failures of this generation and tries it again:

```csharp
/// <summary>Starts a generation of this image, by default the last one that worked.</summary>
[RequiresPermission("power", PermissionLevel.Restricted)]
Task StartGenerationAsync(string? generation, CancellationToken cancellationToken = default);
```

**After failed boots:** three boots in a row that ended with a kernel panic lead to `rescue`. A fourth one leads to the console, before any other driver is loaded, because the panic may come from a driver. A hang, or a panic that the firmware cannot store, leaves no trace. So the boot record counts each start until the system works, and the same limits hold for this number.

### The console of PID 1

`RecoveryConsole` becomes `RescueConsole`, for the case that nothing else runs: `status`, `log`, `rollback`, `retry`, `reboot`, `poweroff`. `log` shows the kernel log as in plan 2, and `rollback` does the same as in plan 9. `melody.recovery=1` now asks for the target `rescue`, and `melody.recovery=console` for this console.

### Rights that are new

| `KernelRight` | Capability | Allowed again | What System adds |
| :--- | :--- | :--- | :--- |
| `ReceiveCrashDumps` | | | Descriptor `coredump-socket`, `/sys/fs/cgroup` read-only |
| `ReadKernelCrashes` | | | `/sys/fs/pstore`, group of the service, mode 0770 |
| `LoadModules` | `CAP_SYS_MODULE` | `init_module`, `finit_module`, `delete_module` | Nothing: every service sees `/lib`, and so `/lib/modules` |
| `ManageDevices` | `CAP_CHOWN`, `CAP_FOWNER`, `CAP_DAC_OVERRIDE` | | `/dev` writable but `nodev`, `/sys` read-only, descriptor `uevents` (the netlink socket with its buffer of 8 MiB) |

- **Device class `disks`:** `/dev` with the group `disk` (6). The other devices in it belong to other groups, so the service cannot open them.
- **`[UseProgram("mke2fs")]`** is new: a program of the image that a service may start, visible as `/sbin/<name>`. `service.json` has `use.programs`, and `[Grant]` has `Programs`. A service starts it with `System.Diagnostics.Process`.
- User ids: `melody.crash` 902, `melody.devices` 903, `melody.storage` 904.

### Runtime async for PID 1

The last step. The property `MelodyRuntimeAsync=false` disappears from `XenoAtom.Melody.Linux`, `XenoAtom.Melody` and `XenoAtom.Melody.Bootstrap`. The main thread of PID 1 only starts a thread for `BootstrapController.RunAsync` and waits (see rule 3 of the overview).

## Steps

The steps 1 to 4 have two parts, because PID 1 does the work until System starts the services of plan 5.

- [x] 1. **Rights and targets.**
  - [x] The four kernel rights, the class `disks`, `[UseProgram]`. The contracts `Crashes/ICrash.cs`, `Devices/IDevices.cs` and `Storage/IStorage.cs` in `XenoAtom.Melody.Contracts`.
  - [x] `MELODY_TARGET`, and `StartGenerationAsync`. The switch `melody.test_crash=system-start-normal`: System crashes only with its normal target.
- [x] 2. **`melody.crash`.**
  - [x] The service, with `CoreDumpMode.Kernel | CoreDumpMode.Wait`, and joining both reports.
  - [x] First the test `A_crash_of_System_is_reported`, then System starts the service and the classes move. The variables for .NET's report. PID 1 keeps only the count of panics.
- [x] 3. **`melody.devices`.**
  - [x] The service. The features of the initramfs are split. `module.sig_enforce=1` in `KernelCommandLine`.
  - [x] System starts it, and PID 1 loads only the drivers of the initramfs.
- [x] 4. **`melody.storage`.**
  - [x] The service: `DiskPreparer` does the work of `MelodyInstaller`, without mounting and copying.
  - [x] System starts it, and `MelodyInstaller` disappears. `GptDiskFormatter` and `BlockDeviceDiscovery` stay in `XenoAtom.Melody`, because the builder and PID 1 use them.
- [x] 5. **`setup` and `rescue`.** `SetupRunner` in System. In PID 1: the decisions of the first diagram, the System of the image, the three failures in a row before the console. `RescueConsole`.
- [x] 6. **Compiling on the machine** moves to System: `HandleGuestRebuildAsync` runs `IsolatedBuildWorker` itself (`SystemCompiler`) and then starts the new generation. With `melody.mode=selfhost`, System compares the sources with its own generation when it starts, compiles in the background, and starts the result when its own generation is confirmed. The boot record keeps the generation that the machine has left last, so that a build that does not work is not started for ever. The exit code 42 disappeared with plan 5.
- [x] 7. **Runtime async** for PID 1 and the two libraries. The main thread of PID 1 only starts a thread and waits.
- [x] 8. **Documents.** `02-boot-and-self-hosting.md`: the first diagram of this plan, crash reports, devices, installation, rescue mode, kernel parameters. `04-capabilities-and-security.md`: the new rights, signed modules. `01-architecture.md`, `07-open-questions.md` (Q4, Q12, Q14), `readme.md`.

## How it is verified

**On Windows:** the tests of `BootstrapController` for each arrow of the first diagram, with a fake platform. `DiskPreparer` with a disk in memory: blank, one byte in the middle, a foreign partition table, a damaged one, the boot disk. Joining a report of .NET with a dump, and with an untrusted text in it.

**In QEMU:**

| Test | What it must see |
| :--- | :--- |
| `The_first_boot_prepares_a_blank_disk` | `setup`, then the normal target. The next boot goes there at once. |
| `Starts_from_its_own_disk` | The blank data partition of the boot disk is formatted beside the copy that runs, and no other part of the disk changes except the partition of the boot loader. The next boot uses it. |
| `A_disk_with_data_is_never_touched` | One byte in the middle of the disk is not zero. `PrepareDiskAsync` refuses it, `ListDisksAsync` then says `other`, and the file of the disk has the same hash after the test. With its name and `melody.install_force=1`, it is erased. |
| `A_crash_of_System_is_reported` | `melody.test_crash=system-ready`: after the restart, `ICrash` has a report of `melody.system` with `SIGABRT` and the C# method |
| `A_crash_shows_both_stacks` | `test.probe` crashes once with an exception: the C# stacks and the dump are one report. Once in native code: the report has the dump. |
| `A_broken_system_ends_in_rescue_mode` | `system-start-normal`: `ILog` answers, `ICrash` shows the three crashes that happened before its service ran, the machine has its address, and `StartGenerationAsync` tries the normal target again. A start without the switch is normal. |
| `A_broken_rescue_ends_in_the_console` | `system-start` for all: the prompt `melody-rescue> `, then `status`, `log` and `poweroff` |
| `A_machine_that_never_starts_does_not_restart_for_ever` | PID 1 hangs, or ends, in each start, and the firmware keeps nothing: twice more, then `rescue`, then the console |
| `The_console_works_on_a_PC_with_a_USB_keyboard` | UEFI, a VGA card and `console=tty0`: the console is on the screen and takes the keys of a USB keyboard that is plugged in later. Once without a system image, and once after four kernel panics, the last one in the rescue mode |
| `A_new_device_gets_its_rights` | A USB mouse is added over QMP (`device_add`): `IDevices` reports it, and its file has the group `input` and mode 0660 |
| `Crash_and_device_services_can_restart` | Both are killed. A crash and a new device right after that are not lost. |

The boot tests of the plans 1 and 2 that called `vm.LogsAsync` or typed `crashes` in the console call `ILog` and `ICrash`.

- [x] All tests pass, on Windows, on Melody's kernel and in QEMU.
- [x] `XenoAtom.Melody.Bootstrap` contains none of these names: `CrashReporter`, `MelodyInstaller`, `IsolatedBuildWorker`, `LogService`.
- [x] The size of `init` (6,428,080 bytes when this plan was written) and the lines of `XenoAtom.Melody.Bootstrap` (2,524) are in the document, before and after.
- [x] A normal boot in QEMU is not slower than before. A first boot may take one more start of System, about 3 s.

## Parts for sub-sessions

After step 1, which the owner of the plan does:

| Part | Steps | Files |
| :--- | :---: | :--- |
| Crashes | 2 | `XenoAtom.Melody.CrashService`, `XenoAtom.Melody/Diagnostics/{Crash*,ElfCoreSummary,KernelCrashLog}.cs` and tests |
| Devices | 3 | `XenoAtom.Melody.DevicesService`, `XenoAtom.Melody/Devices`, `XenoAtom.Melody.Builder/Kernel` |
| Disks | 4 | `XenoAtom.Melody.StorageService`, `XenoAtom.Melody/Storage` and tests |

All of them remove code from `LinuxBootstrapPlatform.cs`. The owner merges them one after the other, then does the steps 5 to 8.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Who receives the crash of System | Its child `melody.crash` | Tested. The alternative was a receiver in PID 1. |
| Long actions such as formatting | A method that returns its progress | No second kind of service, no new states |
| First installation | The same mode as the rescue | One path that is tested often, instead of two |
| Disk of the first boot | Still read completely | It is the only proof that nobody loses data. It happens once. |
| Who mounts `/melody` | PID 1 | System itself is on it |

## Risks

- **A driver of the disk is missing in the initramfs**, and the machine does not find its disk. The console says which disks exist. Plan 13 adds more drivers.
- **`setup` and `rescue` are rarely used**, so a fault in them would be found late. The tests start both in every run.

## Out of scope

- USB sticks and other disks for users. Encryption.
- Installing the whole system on a disk: [plan 13](2026-12-22-services-13-real-machine.md). A VM gets its image from QEMU, so its disk has only the first and the last partition of plan 9.
