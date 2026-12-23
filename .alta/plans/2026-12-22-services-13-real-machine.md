---
title: "Services 13: the real machine"
status: blocked
created: 2026-12-22
summary: "Melody starts from a USB stick on a PC with a network cable, is found in the network by its name, installs itself on the disk of the PC, and is developed with the same tools as the VM. All of it is prepared and tested in QEMU first. Melody has already run on a real x64 PC, but the second part, with its checks and measurements, is not done yet."
---

# Services 13: the real machine

Until now everything runs in QEMU. After this plan, a PC starts Melody from a USB stick, appears in `melody devices`, and is used with the same commands as the VM.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs all the others.

> [!IMPORTANT]
> **This plan has two parts. Part 1 needs no machine and is tested in QEMU. Part 2 needs [the machine](#what-the-person-prepares).** It is not done yet: Melody has already run on a real x64 PC, but without these steps.

```mermaid
flowchart LR
    A["melody usb<br/>on the PC"] --> B["Start from the stick.<br/>The disk of the machine<br/>is not touched."]
    B --> C["melody devices<br/>finds it"]
    C --> D["The five points<br/>of the milestone"]
    D --> E["melody setup<br/>installs on the disk"]
```

## What changes

### Drivers and firmware

The kernel package has the drivers, but the image takes only those of a VM. A real machine needs more, so there are three new features in `InitramfsFeatureCatalog`:

| Feature | Modules | Firmware (Alpine package, size) |
| :--- | :--- | :--- |
| `network-hw` | `igc`, `igb`, `r8169` with `realtek`, `atlantic`, `tg3`, `alx`, and for USB `r8152`, `ax88179_178a`, `cdc_ether`, `cdc_ncm`. Also the cards `8139cp` and `8139too`, which QEMU has | `linux-firmware-rtl_nic` (0.1 MB), `linux-firmware-tigon` |
| `nvme-vmd` | `vmd` (NVMe disks behind Intel VMD). Also in the initramfs, which has to find an installed system there | |
| `machine` | `thermal`, `fan`, `processor_thermal_device`, `battery`, `ac`, `i2c-hid-acpi`, the `pinctrl` modules | `intel-ucode` (16.8 MB), `amd-ucode` (0.3 MB) |

- **One option turns on all of it: `--hardware`**, with the graphics drivers and their firmware that `--hw-gpu` adds today (`--hw-gpu` disappears). `melody usb` sets it. `image.json` of such an image has `"hasHardware": true`, and `melody update` without a folder builds the next one like the one that runs. So nothing asks whether a machine is a VM.
- **Processor updates:** `boot/intel-ucode.img` and `boot/amd-ucode.img` in these packages are small archives without compression. The kernel reads them when they come first in the initramfs, so the builder writes them before the compressed part.
- The new packages go into `substrate.lock.json` as `hardware`, beside `gpu-firmware`.

**A device without a driver must be visible.** `melody hardware` lists the devices from `IDevices.ListAsync`. For this, `DeviceEntry` gets `Problem`: "no driver in this image" or "firmware is missing: rtl_nic/rtl8125b-2.fw".

```text
> melody hardware --device lab-pc
  8086:15f3  Ethernet Controller I225-V        igc
  10de:2684  AD102 [GeForce RTX 4090]          nouveau
! 8086:7a70  Wi-Fi 6 AX201                     no driver in this image
```

The names come from the package `hwdata-pci`, which the image has already.

### A PC has no serial port

- The image has `console=ttyS0,115200`, and the stick adds `cmdline=console=tty0 melody.name=lab-pc` in `melody/machine.cfg` (plan 9): the kernel ignores the options of a console that is named twice. The last console is `/dev/console`, so progress and the rescue console are on the screen, with a USB keyboard. On x64 the kernel has all it needs for the screen (`simpledrm`, `FRAMEBUFFER_CONSOLE`), and the initramfs has the driver of the keyboard. On ARM64 `simpledrm` is a module that no coldplug finds: only the console of PID 1 loads it, so the progress before that is not on the screen, and nobody has tried it.
- **A report that Windows can read.** When no PC could connect 60 s after the start (`melody.report_sec`), System writes `melody/report.txt` on the first partition of the stick, which is FAT: the list of `melody hardware`, the addresses, the services, and the last 200 warnings. `IDevlink.WatchSessionsAsync` tells it who has connected. So a machine without a working network card can be diagnosed by putting the stick back into the PC.

### The stick

```text
> melody usb --name lab-pc
out/usb-x64/melody-lab-pc.img    2.8 GB
  Contains the key of lab-pc. Delete the file when the stick is written.
  Windows: Rufus, "DD image".   Linux: dd if=<file> of=/dev/sdX bs=4M
```

- **The first partition has the type Basic Data**, because Windows does not show an EFI system partition, and nobody could read the report there.
- It is the development image with `--hardware`, in the layout of plan 9 with both copies. **So the whole system can run and be updated from the stick**, and the disk of the machine stays as it is.
- **This is the pairing.** The command creates the key of the machine and `devices/lab-pc.json` on the PC, and puts `melody/pairing.json` on the first partition. At its first start, System moves the file to `/melody/pairing.json` with mode 0600, and deletes it from the partition.
- It replaces `melody-builder usb`. That command stays for a release image without pairing.

### Finding the machine

The address comes from the router and can change. So a machine says its name in the local network, with mDNS and DNS-SD ([RFC 6762](https://www.rfc-editor.org/rfc/rfc6762), [RFC 6763](https://www.rfc-editor.org/rfc/rfc6763)):

| Record | Content |
| :--- | :--- |
| `PTR _melody._tcp.local` | `lab-pc._melody._tcp.local` |
| `SRV lab-pc._melody._tcp.local` | Port 7700, host `melody-<8 characters of the key>.local` |
| `TXT` | `key=<SHA-256 of the public key>`, `version=…` |
| `A`, `AAAA` | The addresses of the network card that was asked, with the link-local one |

- **`melody.devlink` answers**, so a release image says nothing in the network. It uses `MdnsResponder` of the library [`XenoAtom.Mdns`](https://github.com/XenoAtom/XenoAtom.Mdns), with the cards that `melody.network` names, on UDP port 5353: `[UseNetwork(Listen = [7700, 5353])]`, and the same in its grant.
- The host name contains a part of the key, so two machines with the same name do not collide. The library gives the second one another name in the network, such as `lab-pc (2)`, and the key tells which one is meant.
- **On the PC**, `DeviceFinder` in `XenoAtom.Melody.Remote` asks with `MdnsBrowser` of the same library, on each network card and from a free port. It needs no service and no open port. Names from the network are cleaned before they are shown.
- `MelodyDevice.ConnectAsync("lab-pc")` tries the last known address, and asks the network when there is no answer after 300 ms. **The key decides, not the name:** TLS refuses a machine with another key, as before.
- Without a DHCP server, or with a cable directly between both, the link-local IPv6 address works.

`melody devices` shows known machines with their state, and others as `not paired`.

### Installing on the disk

```text
> melody setup --device lab-pc
  1  Samsung SSD 990 PRO 1TB    1000 GB   contains other data
  2  SanDisk Ultra                31 GB   started from here
Disk: 1
Everything on "Samsung SSD 990 PRO 1TB" will be lost. Type this name to go on: ▏
```

```mermaid
sequenceDiagram
    participant P as melody setup
    participant T as melody.storage
    participant U as melody.update
    participant S as System
    P->>T: PrepareDiskAsync(disk, EraseExisting, WithSystem)
    P->>U: InstallToDiskAsync(disk)
    U->>S: install the running system on this disk
    Note over S: writes copy A from the running copy,<br/>the boot loader, machine.cfg and the pairing
    Note over S: adds the entry "Melody" to the firmware
    P->>P: restart, "Remove the stick as soon as the machine starts again"
```

- `PrepareOptions` of plan 6 gets `bool WithSystem`, for the four partitions of plan 9. The disk of a VM has only the first and the last one, because QEMU brings the image.
- `SystemInstaller` has the running copy as its source, and the new disk as its target. It shares `SystemCopyWriter` with `SystemCopies` of plan 9. The disk starts only after everything on it was read and compared, and an interrupted installation goes on without erasing the disk again.
- `InstallToDiskAsync(string disk)`, in `IUpdate` for the tool and in `IPackages` for System, does for a new disk what `InstallImageAsync` and `WriteOtherCopyAsync` do for the other copy.
- **The firmware gets an entry**, because many PCs start the loader at the default path only from a stick. `EfiBootEntry` in `XenoAtom.Melody.Linux/Firmware/` writes `Boot####` and puts it first in `BootOrder`, both with the vendor GUID `8be4df61-93ca-11d2-aa0d-00e098032b8c`:

| Bytes | Content of `Boot####` |
| :--- | :--- |
| 4 | `1`, active |
| 2 | Length of the device path |
| n | `Melody` in UTF-16 with a zero at the end |
| 42 | Partition (type 4, subtype 1): number, first sector, length, GUID, `2`, `2` |
| n | File (type 4, subtype 4): `\EFI\BOOT\BOOTX64.EFI` in UTF-16 |
| 4 | End: `7F FF 04 00` |

> [!WARNING]
> **Only a person erases a disk.** There is no MCP tool for it, and `contract_call` and `melody call` refuse `melody.storage/prepareDisk` and `installToDisk`. The command needs a terminal and the name of the disk, and has no option that skips the question. An agent that wants to get around it still can, with a terminal or a program of its own: it has the key of the PC. [The document](../../doc/01-design/04-capabilities-and-security.md#only-a-person-erases-a-disk) says how.

### Who is connected

- `IDevlink.WatchSessionsAsync` gives the connected PCs with their name, address and start. The name of a PC that was added is the one that it got then, and the first PC has the one in its certificate. The dashboard shows `● controlled by <name>` in a corner as long as there is one.
- **A second PC** is added by the first one, without a code to compare: `melody pair show` prints the public key of the second PC, and `melody pair add <key> --name laptop --device lab-pc` on the first one sends it. The answer is the line to type on the second PC (`melody pair join <key of the machine> --name lab-pc`). `melody pair list` and `melody pair remove` complete it. `/melody/pairing.json` stays as it is, with the first PC, so the older copy of the system can still read it. The PCs that were added are in `pcs.json` in the state directory of `melody.devlink`.

## What the person prepares

| | |
| :--- | :--- |
| A PC, 64 bits, with UEFI | Secure Boot off. 4 GB of memory or more. |
| A network cable | To the same network as the development PC |
| A USB stick | 8 GB or more, because the image has 4.6 GB. Everything on it is lost. |
| A screen and a USB keyboard | For the first start, and when something fails |
| A disk without important data | Only for `melody setup`. All other points work from the stick. |

A graphics card of Intel or AMD tests the most: images in the layout of the GPU, shown without a copy.

## Steps

### Part 1: in QEMU

- [x] 1. **Drivers and firmware.** The three features, the packages in the lock file, the processor updates, `--hardware`, `Problem` of a device, `melody hardware`.
- [x] 2. **A VM like a PC.** In `XenoAtom.Melody.VmTests`: `VmOptions.Cards` (`igb`, `e1000e`, `rtl8139`, `usb-net`, `vmxnet3`), `VmDisk.Bus` (`Usb`, `Nvme`, `Sata`) and `VmDisk.Speed`, `VmOptions.HasSerialPort = false`, and `VmNetwork.Wire`: with `-netdev dgram` the test itself is the other end of the cable, and reads and writes the packets.
- [x] 3. **The stick:** `melody usb`, the pairing on the first partition, `machine.cfg`, `report.txt`.
- [x] 4. **Finding,** with `XenoAtom.Mdns`: the answer of `melody.devlink`, `DeviceFinder`, `melody devices`. The library has its own repository. `XenoAtomMdnsPath` in `Local.props` uses it from a folder instead of from NuGet, as `XenoAtomJsonRpcPath` does for `XenoAtom.JsonRpc`.
- [x] 5. **Installing:** `EfiBootEntry`, `SystemInstaller`, the two methods, `melody setup`, the refusal in `contract_call` and `melody call`.
- [x] 6. **Who is connected**, and the second PC.
- [x] 7. **Documents.** New: `doc/02-services/08-real-machine.md`: what to prepare, the first start with a picture of each screen, what to do when something fails, and a table of tested machines, still empty. Changed: `06-build-qemu-and-mcp.md` (the stick), `02-boot-and-self-hosting.md` (initramfs), `04-capabilities-and-security.md` (what is visible in the network), `readme.md`.

**Stop here.** Report what was tested, and ask the person for the machine.

### Part 2: with the machine

- [ ] 8. **First start from the stick.** Then `melody hardware`, `melody logs --level warning`, `melody boot`. Every line that is not right gets a correction, with a test in QEMU where it is possible.
- [ ] 9. **The five points** of the milestone, in the table below.
- [ ] 10. **Graphics:** which way each screen uses (plan 11), a video of the demo without torn images, and `way=copy` as a comparison.
- [ ] 11. **Measurements,** and the first line of the table of tested machines.
- [ ] 12. **`melody setup`**, only on a disk that the person has named. Then the points 1, 3 and 4 again, without the stick.

## How it is verified

### Part 1

**On Windows:** `EfiBootEntry` compared with the bytes that `efibootmgr` writes for the same partition. The initramfs with the processor updates is read back, and both parts are found.

**In QEMU:**

| Test | What it must see |
| :--- | :--- |
| `Starts_from_a_stick_on_a_PC` | Firmware edk2, a stick at `qemu-xhci`, an NVMe disk with other data, a card `igb`, no serial port: `melody devices` shows it. The NVMe disk has the same content afterwards, byte for byte. |
| `Each_network_card_gets_an_address` | `igb`, `e1000e`, `rtl8139`, `usb-net`. One VM with all four. |
| `The_rescue_console_works_on_the_screen` | No serial port, `melody.recovery=console`: the screenshot shows it, and it takes keys |
| `A_machine_without_a_driver_says_so` | A card `vmxnet3`, which the image does not know: `report.txt` names it |
| `The_machine_answers_by_its_name` | With `VmNetwork.Wire`: a question for `_melody._tcp.local`, the answer with its four records, the goodbye at the end. Broken packets are ignored. **Without a router** first (no DHCP): the answer has the link-local IPv6 address, and port 7700 answers there. Then with one: the answer has both addresses. One VM for all of it, because each start costs time |
| `Installs_on_the_disk` | `melody setup`, the stick is pulled out, a restart: the entry `Melody` starts copy A from the NVMe disk, with the same pairing |
| `An_agent_cannot_erase_a_disk` | `contract_call` is refused. Without a terminal, `melody setup` ends with an error. |
| `A_second_PC` | Refused, then added, then removed |

- [x] All tests pass, with those of the earlier plans, and the initramfs of a VM has not become larger. With the corrections for macOS of `main`, and with the code of `XenoAtom.Mdns` 1.0.0: 8 min 7 s in all, with 104 boot tests. The initramfs of a VM has 7.67 MB, and the same 252 entries as before beside `i6300esb` of `main`. Its system image has 419.0 MB instead of 418.2.

### Part 2

| | The five points | Limit |
| :---: | :--- | ---: |
| 1 | The machine starts from the stick and appears in `melody devices` | |
| 2 | `dotnet run --device lab-pc` starts a changed service | 2 s after the build |
| 3 | `melody update` sends a new image, and the machine confirms it by itself | |
| 4 | An image that crashes, one that hangs, and one without network: each time the machine is back alone | |
| 5 | An agent over MCP takes a screenshot, types a text, and reads the logs and crashes of the boot before | |

Also: the power button, a crash of the kernel (its log is there after the restart), the watchdog, the cable pulled out and put back, and one night without a restart.

**What is measured,** beside the same figures in QEMU, in `08-real-machine.md`:

- 30 restarts, and 3 starts after the power was off: from the firmware to the kernel, to `ready`, to the first connection of the PC
- Memory of each process, shared and private (`PSS` in `smaps_rollup`)
- One call between two services, on one CPU and on two
- From the saved file to the running service, and to the changed method (plan 12)

## Parts for sub-sessions

After step 2, the steps 3, 4 and 5 are independent. The library of step 4 is written at the same time, in a session of its own. `XenoAtom.Melody.Tool` is touched by all three, each in a file of its own under `Commands/`. Part 2 is one session, together with the person.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Who writes the stick | A tool made for it (Rufus, `dd`) | Writing to a raw disk of the development PC needs administrator rights, and an error there costs a disk. It is done once: later images come over the network. |
| First tests | From the stick, with both copies | Nothing on the machine changes until the person wants it |
| Who answers with mDNS | `melody.devlink` | Only a development machine wants to be found |
| Second PC | Added by the first | No new way to pair, and no code to compare |
| Drivers | All of the table in one image | One image for every PC. They are 3 MB, and only those that are needed are loaded. |

## Risks

- **A network card that is newer than the kernel.** `report.txt` names it, and a USB adapter with `r8152` or `ax88179_178a` works on almost every PC.
- **The firmware of some PCs forgets or ignores entries.** The loader is also at the default path, and the menu of the firmware can start it.
- **A graphics driver that fails on real hardware.** `melody.display` falls back to the way that copies, and the machine can be reached without a screen.
- **Processor updates cannot be tested in QEMU**: the kernel does not load them in a VM. Only the file is checked there.

## Out of scope

- Wi-Fi, Bluetooth, sound, suspend, laptops with their lid and battery, Secure Boot.
- ARM64 machines.
- Two systems on one disk.
