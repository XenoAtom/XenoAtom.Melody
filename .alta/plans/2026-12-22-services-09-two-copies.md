---
title: "Services 9: two copies of the system, a broken one is abandoned"
status: done
created: 2026-12-22
summary: The disk holds two copies of the system. An update writes the one that does not run and tries it once. When it panics, hangs or fails, the machine comes back alone with the old one. A hardware watchdog covers a hang.
---

# Services 9: two copies of the system, a broken one is abandoned

The disk of a machine contains one system today. Replacing it is a risk: when the new one does not start, somebody has to come with a USB stick. After this plan the disk has two copies, A and B. An update writes the copy that does not run, and the machine tries it **once**. Only a copy that has worked becomes the default.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 2](2026-12-22-services-02-log-service-leaves-pid1.md). It is done before plan 5, because both change PID 1.

```mermaid
flowchart TB
    W["A runs. It writes copy B<br/>and reads it back"] --> V["It stores in the firmware:<br/><b>start B once</b>"]
    V --> L["Restart. The boot loader deletes<br/>this order, then starts B"]
    L --> T["B runs, on trial"]
    T -->|"System is ready"| D["B becomes the default"]
    T -->|"panic, hang, power cut,<br/>System fails"| R["Restart. The order is gone,<br/>so A starts"]
```

**The order is deleted before B starts.** So any reset, for any reason, brings A back, and nobody has to detect that B is broken.

## What changes

### The disk

| # | Partition | Size | Content |
| :---: | :--- | ---: | :--- |
| 1 | `MelodyEFI`, FAT32 | 256 MiB | Boot loader, and for each copy its kernel, its initramfs and its settings |
| 2 | `MelodyOS-A` | 1 GiB | The read-only image (EROFS, 396 MiB today) |
| 3 | `MelodyOS-B` | 1 GiB | Empty on a new disk. The first update fills it. |
| 4 | `MelodyData`, ext4 | the rest | `/melody`: state, logs, apps. Both copies use it. |

```text
EFI/BOOT/BOOTX64.EFI          the boot loader. An update never touches it.
melody/default                512 bytes. The first letter is A or B.
melody/machine.cfg            optional, one line: cmdline=…   What belongs to this machine, not to an image.
melody/a/boot.cfg             kernel=, initrd=, cmdline=      Without this file the copy does not exist.
melody/a/image.json           version, generation, length and SHA-256 of the three files below
melody/a/vmlinuz
melody/a/initramfs.cpio.zst
melody/b/…
```

- `melody/default` is exactly one sector, and it is overwritten in place. A power cut leaves the old letter or the new one, never half of it.
- `DiskImageBuildOptions` gets `OsPartitionSizeBytes` (1 GiB, at least the length of the image), and `EspSizeBytes` becomes 256 MiB. `GptInspectionResult.HasStandaloneMelodyOsLayout` describes the four partitions, and `GetOsPartition(char copy)` replaces `MelodyOsPartition`.
- Disks with the old layout are written again. There is no conversion.

`image.json` is written by the builder. It also lies beside `melody-os.erofs` in the output folder, because plan 10 signs it:

```json
{ "format": 1, "version": "0.1.0-dev", "generation": "dev-68a00699", "architecture": "x64",
  "os":        { "length": 415547392, "sha256": "…" },
  "kernel":    { "length": 15386112,  "sha256": "…" },
  "initramfs": { "length": 11083038,  "sha256": "…" } }
```

### The boot loader

`src/native/melody_boot/melody_boot.c`, function `EfiMain`:

```c
CHAR16 first = read_default(root);             /* 'A' when the file is missing or wrong */
CHAR16 once  = take_boot_once(st, esp_guid);   /* deletes the variable; 0: no order */

if (once && once != first) start_copy(once, ",trial");
start_copy(first, once && once != first ? ",fallback" : "");
start_copy(first == 'A' ? 'B' : 'A', ",only"); /* the files of the default are missing or damaged */
```

- `start_copy` returns only when a file is missing or the firmware refuses the kernel. PID 1 learns why its copy was chosen: `trial` (ordered once), `fallback` (the ordered copy could not be started), `only` (the default cannot be started) or nothing. A failure of a copy with `only` must not restart, because the loader would choose the same copy for ever.
- The timer of the firmware is set to 300 s before the kernel starts, instead of switched off. The kernel stops it when it takes over, so it covers a hang between the two.
- **The variable** is `MelodyBootOnce-6d656c6f-6479-4f53-9b1e-5a2c7e8f9a01`: one letter, then the 16 bytes of the partition GUID of this ESP. The loader finds its own GUID in the device path of its partition (type 4, subtype 1). An order for another disk is left alone: a USB stick and an internal disk can both contain Melody.
- **When the variable cannot be deleted, the order is ignored.** Otherwise a broken copy would start for ever. The loader reads it again after the deletion, because some firmware answers with success and keeps it.
- `RuntimeServices` is a `void *` in `EFI_SYSTEM_TABLE` today. It gets its type, with `GetVariable` at offset 72 and `SetVariable` at 88, checked by `_Static_assert` as the other tables.
- `parse_boot_config` stays, without the three `*.fallback` keys: the other copy is the fallback now. `EFI/BOOT/melody-boot.cfg` disappears.
- The command line is that of `boot.cfg`, then of `machine.cfg`, then what PID 1 needs to know: `melody.esp=<guid> melody.copy=B,trial`. The kernel reads 2,047 characters. `boot.cfg` and `machine.cfg` together leave room for the longest text that the loader adds, otherwise `machine.cfg` is ignored: whether a copy starts must not depend on the reason of its start.

### PID 1 starts what the loader chose

- `BootConfig` reads `melody.esp` and `melody.copy` into `Copy` (`Letter`, `Reason`, `EspPartition`). The reason is `Default`, `Trial`, `Fallback` or `Only`.
- `ResolveOsImageDevice("auto")` waits up to 10 s, as today, for the disk with this ESP, and takes `MelodyOS-<letter>` and `MelodyData` of the same disk. A second disk with Melody no longer matters.
- Without `melody.esp`, QEMU has started the kernel directly. Then the read-only drive with the serial number `OsDeviceSerial` is the image, as today.

**A generation belongs to its image.** Today PID 1 copies System from each new image to `/melody/bin` and mixes it with the older ones. With two copies, A would start the System of B on the runtime of A. So:

| | Today | After this plan |
| :--- | :--- | :--- |
| System of an image | Copied to `/melody/bin/gen-<id>`, first as pending | Started from the read-only image. Nothing is copied. |
| Generations in `/melody/bin` | From images, or compiled on the machine | Only those added to a running image: compiled there, or deployed (plan 8) |
| `boot-record.json` | One for all images | `boot-record.<generation of the image>.json`. Those of images that no copy contains any more are deleted. The limit of attempts is that of the command line, and no longer a part of the record. |
| Apps of an image | Copied once to `/melody/apps`, and never replaced | Mounted read-only from the image on `/melody/apps/<id>`, because an app needs the framework of its image |
| A generation fails | Back to the previous one, also of an older image | Back to the previous one of this image, at last the one inside the image |
| The one inside the image fails | Recovery | On trial: restart. Otherwise recovery, with the reason. |

`StageBootImageUpgradeIfNewer` is deleted, and so is the copying of the frameworks of an image to `/melody/shared`. `SyncSharedFrameworks` still shows the framework of a generation that was compiled on the machine.

### On trial

```csharp
// BootstrapController: the only addition to its flow
private bool LeaveTrial(string reason)
{
    if (!_onTrial) return false;   // Until System is ready
    SupervisorLog.Error($"Copy {_config.Copy.Letter} failed its trial: {reason} Restarting with the other copy.");
    RequestShutdown(RebootCommand.Restart);
    return true;
}
```

It is called where PID 1 would record a failed launch or enter recovery: the root or the disk is unavailable, System ends or is not ready in time. The copy of the kernel log (plan 2) then carries the reason into the logs of A. When `/melody` is not mounted yet, PID 1 mounts it for that. The panics that the firmware has stored do not stop a trial: they are those of the other copy, and `rollback` must lead out of them.

When System is ready, PID 1 confirms the generation as today, and then the copy: it writes the letter to `melody/default`. The ESP is mounted without a directory (`fsmount`), so nothing else can keep it in use, and it is unmounted with its descriptor, also when PID 1 or System crashes.

`/melody/bin/trial.json` (`copy`, `generation`, `time`, `failed`) is written before the restart and deleted by the confirmation. When A starts and finds it, PID 1 logs that the trial has failed and sets `failed`. Plan 10 shows it to the user.

`rollback` in the recovery console goes back to the previous generation of this image. When there is none, it orders the other copy once and restarts. PID 1 mounts `efivarfs` before it loads the drivers, so this also works when one of them brings the kernel down.

### Somebody watches everybody

```mermaid
flowchart LR
    H["Hardware watchdog"] -->|"watches"| K["Kernel and PID 1"] -->|"watches"| S["System"] -->|"watches (plan 5)"| V["Services"]
```

A hang of the kernel or of PID 1 is the case that nothing covers today. PID 1 opens `/dev/watchdog0` after the first coldplug, sets 20 s, and feeds it every 5 s **from its loops**, not from a timer: a timer would go on when a loop hangs.

- At the last sync the time becomes 2 minutes, because a slow disk is no hang. Before power off PID 1 writes `V`, which stops the timer. Before a restart it does not, so that a hang there is covered too. `watchdog.stop_on_reboot=0` on the kernel command line keeps the drivers for Intel and AMD from stopping it there.
- PID 1 stops System on another thread and feeds the watchdog for at most 60 s meanwhile.
- `melody.watchdog_sec` changes the time, with 5 seconds as the minimum, and `0` switches it off. Without a driver there is one warning in the log.

| Driver | Machine | |
| :--- | :--- | :--- |
| `iTCO_wdt` | Intel, and QEMU (`q35`) | Needs `intel_pmc_bxt`, and `lpc_ich` or `i2c-i801`, which create its device. **Resets after the second period**, so after 40 s. |
| `sp5100_tco` | AMD | |
| `wdat_wdt` | Any, described by ACPI | |

They become the feature `watchdog` of `InitramfsFeatureCatalog`. `efivarfs` goes into `base`. All are loaded by their aliases.

> [!NOTE]
> This was tried on Melody's kernel in QEMU, with the firmware edk2. The watchdog resets the machine without any option for QEMU. The variable is written in 7 ms and survives that reset. The log of a kernel panic (10 KiB) is there after the next start.

### Writing the other copy

```csharp
// XenoAtom.Melody/Storage/SystemCopies.cs
public sealed class SystemCopies
{
    /// <summary>Opens the copies on the disk that was started, and keeps its ESP mounted until it is disposed.</summary>
    public static SystemCopies Open(BootCopy current, IReadOnlyList<BlockDeviceInfo> disks, GenerationStore generations);

    public SystemCopy Current { get; }
    public SystemCopy Other { get; }
    public char Default { get; }

    public void ConfirmCurrent();                       // PID 1
    public void StartOtherOnce();                       // Writes trial.json, then the firmware variable
    public Task WriteOtherAsync(ISystemImageSource source, Func<SystemCopyStep, Task>? onStep, CancellationToken cancellationToken);
}

public sealed record SystemCopy(char Letter, string OsDevicePath, bool CanStart, SystemImageInfo? Image);   // CanStart: boot.cfg is there and readable. Image: its image.json
```

`WriteOtherAsync` has five steps, each one finished on the disk (`fsync`, `syncfs`) before the next:

1. Check that the image fits and has the right architecture. Nothing is changed yet.
2. Write zeros over the first sector of `boot.cfg`. From now on this copy cannot start. A deletion alone is not enough: after a power cut, FAT can still have the file, in space that the next update gives to another one. Then delete it and the other files of the copy, because a power cut can leave files on FAT that nobody can write to, and the boot records of all images but the running one, so that an image that failed before gets a real trial when it is written again.
3. Write the image to the partition, then kernel, initramfs and `image.json`.
4. Read all of it back from the disk, not from the cache (`BLKFLSBUF`, `POSIX_FADV_DONTNEED`), and compare the hashes.
5. Write `boot.cfg.new` and rename it to `boot.cfg`.

It refuses to begin when the running copy is not the default one: then the other copy is the one that the machine needs. `onStep` runs after each step, where the boot tests stop an update (`melody.test_crash=update-1` to `update-6`, the last one after the order).

`ISystemImageSource` (the description, the command line and three streams) has one implementation in this plan, `SystemDiskSource`: **another disk with Melody**, read-only. It takes the files and the partition of its default copy. That is what the tests use, and later also a USB stick with a new version. Plan 10 adds the network.

The operation `update` of the development channel (`MelodyGuestChannelClient.UpdateAsync(disk, extraArguments)`) writes the other copy, orders it once, and restarts: System ends with the code 76, and PID 1 stops everything and resets the machine. `extraArguments` are added to the `cmdline` of the new copy: with them a test makes a broken copy out of a good image. Plan 10 replaces this operation by a service.

The variable needs one new class:

```csharp
// XenoAtom.Melody.Linux/Firmware/EfiVariables.cs, on /sys/firmware/efi/efivars
public static LinuxResult<byte[]> Read(string name, Guid vendor);
public static LinuxResult Write(string name, Guid vendor, ReadOnlySpan<byte> value);   // Attributes 7: kept, visible to the loader
public static LinuxResult Delete(string name, Guid vendor);
```

`efivarfs` protects every variable that it does not know: `unlink` answers `EPERM` until `FS_IOC_SETFLAGS` has cleared `FS_IMMUTABLE_FL` (tried).

### Boot tests start with UEFI

- `VmOptions.Firmware = VmFirmware.Uefi` starts from the disk through the firmware and the loader. The default stays the direct start, which is 2 s faster.
- `VmDisk.FromImageAsync(image)` creates an overlay with `qemu-img create -f qcow2 -b <path> -F raw`. The disk image of 1.4 GiB is written once for all tests (`OsPartitionSizeBytes` = 512 MiB, an ESP of 128 MiB).
- `VmDisk` also owns the file with the firmware variables, so they survive a restart of QEMU. `QemuRunner` writes a fresh one at every start of `dev`.
- `VmDisk.EditEspAsync` changes files on the ESP from the PC, for a damaged kernel. The kernel arguments of a UEFI test are written to `melody/machine.cfg` the same way.
- `VmOptions.SecondDisk` attaches the disk with the new version.

## Steps

- [x] 1. **The loader**, as above. `tests/test_boot.c` gets a fake `GetVariable` and `SetVariable`, and one case for each line of the first table below.
- [x] 2. **The disk.** `DiskImageBuilder`, `GptInspectionResult`, `image.json` (`SystemImageInfo`), both callers (`MelodyDevOrchestrator`, `Program.cs`), and their tests.
- [x] 3. **The harness.** `VmFirmware`, overlays, kept variables, a second disk. First test: `Starts_from_its_own_disk`.
- [x] 4. **A generation belongs to its image.** `GenerationStore` gets the id and the folder of the image. Delete what the table names. The test `Goes_back_when_a_new_generation_fails` of plan 1 becomes `A_failing_System_ends_in_recovery`: the console shows the reason.
- [x] 5. **PID 1 chooses, tries and confirms.** `BootConfig.Copy`, `ResolveOsImageDevice`, `LeaveTrial`, `ConfirmCurrent`, `trial.json`, `rollback`. `EfiVariables` with a test on Melody's kernel.
- [x] 6. **The watchdog.** `XenoAtom.Melody.Linux/Devices/Watchdog.cs`, the modules, the loop of PID 1. New values of `melody.test_crash`: `hang` (the loop of PID 1 stops) and `kernel` (a kernel panic after System is ready).
- [x] 7. **Writing a copy.** `SystemCopies.WriteOtherAsync`, the source "another disk", the operation `update`. Then the other boot tests.
- [x] 8. **Documents.** `02-boot-and-self-hosting.md`: disk, loader, trial, watchdog, kernel parameters. `01-architecture.md`: the sentence on generations. `06-build-qemu-and-mcp.md`: UEFI in the boot tests. `07-open-questions.md`: what is answered.

## How it is verified

**On Windows**, the loader with a fake firmware:

| Case | Starts |
| :--- | :--- |
| `default` missing, empty, or `X` | A, then B |
| `default` = B, and `b/boot.cfg` is missing | A, as `only` |
| Order for B | B on trial. The variable was deleted before. |
| Order for B with the GUID of another disk | The default. The variable is still there. |
| Order for B, and deleting fails | The default |
| Order for B, and its kernel is damaged | The default, as `fallback` |

Also on Windows: `SystemCopies` with a disk in a file, stopped after each write. After every stop, the loader's rules must find a complete copy.

**In QEMU with UEFI:**

| Test | What it must see |
| :--- | :--- |
| `Starts_from_its_own_disk` | Copy A, also with a second disk that contains Melody |
| `An_update_becomes_the_default` | B on trial, then confirmed. After a reset B again, with the data and logs of A. With a blank file of firmware variables: still B. |
| `A_broken_copy_is_abandoned` | Four times A again, and its log says why: `rdinit=/missing` (kernel panic), `melody.test_crash=system-start`, `melody.test_crash=hang melody.watchdog_sec=5`, and a kernel file cut in the middle |
| `A_power_cut_during_an_update` | Cut after each of the five steps, and right after the order: a working copy starts every time |
| `A_kernel_panic_leaves_its_log` | `melody.test_crash=kernel`: `crashes` shows the panic after the next start |

- [x] All tests pass, and the whole run is not longer than 4 minutes: 40 boot tests in 3 min 23 s, everything with the build in 3 min 39 s.
- [x] A direct start takes as long as before: nothing is copied to the disk any more, and the drivers of the watchdog take about 40 ms. Medians of four pairs: the first start 4,504 ms before and 4,441 ms after, without the check of the blank disk; the second one 3,785 ms and 3,836 ms.
- [x] By hand: `dev --uefi` starts, and `rollback` in the recovery console changes the copy.

## Parts for sub-sessions

| Part | Steps | Files |
| :--- | :---: | :--- |
| Loader | 1 | `src/native/melody_boot` |
| Disk and harness | 2, 3 | `XenoAtom.Melody.Builder/Disk`, `Qemu`, `XenoAtom.Melody.VmTests` |
| PID 1 | 4, 5, 6 | `XenoAtom.Melody/Runtime`, `XenoAtom.Melody.Bootstrap`, `XenoAtom.Melody.Linux` |

`SystemImageInfo` and the names on the disk come first. Step 7 needs all three parts.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Where the default is stored | A file on the ESP | It belongs to the disk. A stick that moves to another PC, or a firmware that forgets its variables, starts the right copy. |
| Where the order "once" is stored | A firmware variable | It must be deleted before the start, and writing to FAT is not reliable in every firmware |
| Who proves a new copy | PID 1, when System is ready | One place and one moment for the generation and for the copy |
| The boot loader | Never replaced by an update | It is the one part without a second copy. That is why it is small and knows `machine.cfg` already. |
| Data | Not rolled back | See the first risk |
| Who feeds the watchdog | Only the loop of PID 1 | PID 1 already restarts a System that hangs |

## Risks

- **The old version may find data of the new one.** A service may change its files only in a way that the version before still reads. Plan 10 writes this rule in its guide.
- **A machine without a watchdog** needs somebody to press the button when the new copy hangs. Then A starts.
- **Bad firmware.** When the variable cannot be written, the update ends with an error, and the default stays.
- **Two disks with the same GUIDs** (a cloned disk): PID 1 takes the first one and logs an error, and an update refuses, because it could write to the wrong one.
- **A disk that damages more than the sector it writes** when it loses its power can damage the running copy too, because both copies share the allocation table of the ESP. No order of the writes helps there.

## Out of scope

- Signatures, updates over the network, and a service for them: [plan 10](2026-12-22-services-10-packages-and-updates.md).
- Secure Boot, and choosing a copy with a key at the start.
- Writing a USB stick: [plan 13](2026-12-22-services-13-real-machine.md).
