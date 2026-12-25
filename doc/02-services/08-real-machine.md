# 08 — Melody on a Real Machine

Melody starts on a PC from a USB stick. The PC needs nothing installed, and its disk stays as it is. Your own PC finds the machine by its name, and works with it like with the [virtual one](04-from-the-pc.md).

This page has two computers: **your PC**, with the sources of Melody, and **the machine**, which starts from the stick.

> [!NOTE]
> Melody has run on a real x64 PC. The [boot tests](../01-design/06-build-qemu-and-mcp.md#boot-tests) check all of this in QEMU, with machines that have the parts of a PC: see [Tested Machines](#tested-machines).

## What You Have to Do

**1. Get these things.**

| | |
| :--- | :--- |
| The machine | A PC with a 64-bit processor of Intel or AMD, UEFI, and 4 GB of memory or more |
| A USB stick | 8 GB or more. **Everything on it is lost** |
| A network cable | From the machine to the network of your PC. There is no driver for Wi-Fi |
| A screen and a USB keyboard at the machine | For the first start, and when something fails |

**2. Build the image of the stick,** on your PC, in the folder of Melody. The [command `melody`](04-from-the-pc.md#2-get-the-command) has to be installed. Choose a name for the machine:

```text
> melody usb --name lab-pc
```

It takes some minutes, and at the end it shows the file, such as `out/usb-x64/melody-lab-pc.img`.

**3. Write the file to the stick.** Melody has no command for it, because a mistake would cost you a disk.

- **Windows:** Start [Rufus](https://rufus.ie), choose the stick under *Device*, choose the file with *SELECT*, and press *START*. When it asks for the mode, take *DD image*. Windows may then offer to format a disk: say no.
- **Linux:** `lsblk` shows the name of the stick, such as `/dev/sdX`. Then `sudo dd if=out/usb-x64/melody-lab-pc.img of=/dev/sdX bs=4M conv=fsync`. **Look twice at the name:** `dd` does not ask.
- **macOS:** `diskutil list external` shows the name of the stick, such as `/dev/diskN`. `diskutil unmountDisk /dev/diskN` frees it, and then `sudo dd if=out/usb-x64/melody-lab-pc.img of=/dev/rdiskN bs=4m` writes it. **Look twice at the name** here too. macOS may then say that it cannot read the disk: choose *Eject*.

Delete the file afterwards. It has the key of the machine, so only your own account can read it. When Rufus cannot open it, Rufus runs with another account.

**4. Prepare the firmware of the machine,** which some call BIOS. Often F2 or Del opens it right after switching on.

- Switch **Secure Boot** off.
- When there is a choice between *UEFI* and *Legacy* or *CSM*, take UEFI.

**5. Start the machine from the stick.** Put the stick and the network cable in, switch the machine on, and open its boot menu, often with F12, F11 or F8. Choose the stick, with *UEFI* before its name when it is there twice.

**6. Wait for the dashboard.** The first start takes longer, because Melody checks and prepares its part of the stick: up to two minutes with a slow one. [The Screens](#the-screens) shows what you see.

**7. Look for the machine from your PC:**

```text
> melody devices
```

It shows `lab-pc` as `Online`. From now on, everything in [Developing From the PC](04-from-the-pc.md) works with `--device lab-pc`, also from [a second PC](04-from-the-pc.md#a-second-pc). Begin with these, and keep what they show:

```text
> melody hardware --device lab-pc
> melody logs --level warning --device lab-pc
> melody boot --device lab-pc
```

**8. Switch it off:** press its power button once, and wait until it is off. Pull the stick out only then.

When one of the steps does not work, go to [When Something Fails](#when-something-fails).

## Install It on a Disk

Until here, nothing was written to a disk of the machine. When Melody works well from the stick, you can put it on a disk, and then the machine starts without the stick. **Everything on this disk is lost.**

1. Start the machine from the stick, and wait for the dashboard.
2. Type this in a terminal of your PC:

   ```text
   > melody setup --device lab-pc
   ```

   It lists the disks of the machine, with their size and with what is on them.
3. Type the number of the disk, and then its name, exactly as the list shows it. **Anything else changes nothing.** Two disks of the same model have their serial number in the name, which is also printed on the disk. When you are not sure which disk it is, press Enter, switch the machine off, and unplug the disks that you want to keep.
4. When it is done, let it start the machine again. Pull the stick out as soon as the screen gets dark, and not before.

The machine now starts from its disk. It has the same name and the same [settings](09-settings.md), and your PC reaches it as before. [The First Installation](05-packages-and-updates.md#the-first-installation) shows the whole dialog, and what is left on the stick.

> [!WARNING]
> An agent that works on your PC has no command for this, but [it could get around that](../01-design/04-capabilities-and-security.md#only-a-person-erases-a-disk). Unplug disks with data that you need before you let an agent work with the machine.

Melody never erases a disk with its own system. To use such a disk for something else, erase it with another system.

## The Screens

**The start** shows the messages of the boot loader, which begin with `[melody_boot]`, and then those of the system. The screen can be black for some seconds between them, and also when the driver of the graphics card takes over. Only at the first start, lines with `[setup]` count up to 100 %:

![The messages of the first start, with the preparation of the stick](../../img/real-machine-start.png)

**The dashboard** means that Melody works. The upper right corner has the time in the [time zone of the machine](09-settings.md#the-machine-itself), the address of the machine, and the name of each PC that is connected. Services that are `Stopped` start when somebody needs them:

![The dashboard, with the address of the machine and the PC that controls it](../../img/real-machine-dashboard.png)

**The rescue mode** and **the console** come only [after several failures](#after-several-failures). Both say why, after `The normal system does not run` and `Reason`:

![The rescue mode, with the reason](../../img/real-machine-rescue.png)

![The console, with its commands](../../img/real-machine-console.png)

## When Something Fails

Go through this list from the top. The first line that fits is the one to follow.

| What you see | What it means, and what to do |
| :--- | :--- |
| The machine starts its own system, or says that it finds nothing to start | The firmware has not taken the stick. Choose it in the boot menu again, with *UEFI* before its name. Still nothing: write the stick again, in the mode *DD image* |
| A message with *Secure Boot*, *security violation* or *invalid signature* | Secure Boot is still on. Switch it off in the firmware |
| The screen stays black after the first messages | The driver of the graphics card may not work with this card, and the machine may run all the same. Look for it with `melody devices` first. If it answers, `melody logs --level warning` tells more. If not, [leave the driver out](#leave-a-driver-out) |
| Text with `RESCUE MODE` or `melody-rescue>` | [Melody helps itself](#after-several-failures), and says [why](#the-screens) |
| The dashboard, but your PC does not find the machine | Look at the address on the dashboard. **None:** the cable, or a network card without a driver. **An address:** both computers have to be in the same network, and the firewall of your PC has to let `melody` through. Then [read the report](#the-report-on-the-stick) |
| The touchpad of a laptop does nothing | `melody logs --device lab-pc` has a line `is the touchpad` when Melody uses it. Without one, no driver was found: use a USB mouse, and [read the report](#the-report-on-the-stick) |
| `Another disk is being prepared` from `melody setup` | The first start of a stick prepares the stick itself. Wait for the dashboard, and try it again. Nothing was changed |
| The list of `melody setup` does not have the disk | `melody hardware --device lab-pc` shows its controller, with the reason. When the firmware has a setting *RAID*, *RST* or *VMD*, choose *AHCI* or *NVMe*. Do not change it when another system on this machine needs it |
| `its partition table is damaged` from `melody setup` | Melody does not erase such a disk, because nobody knows what is on it. The power can also have failed while Melody wrote the table. When you do not need the disk any more, delete its partitions with another system, and try it again |
| After `melody setup`, the machine still starts its old system | Choose `Melody` in the boot menu, and put it first in the boot order of the firmware |
| Your PC finds the machine, and it does not let your PC in | The stick was made on another PC, or was made again since then. Build it again with `melody usb --name lab-pc --replace` |

### The Report on the Stick

When your PC has not connected within a minute, the machine writes down what it knows. Press its power button, wait until it is off, and put the stick into your PC. Windows shows a drive `MELODYEFI`. **Do not let Windows format another part of the stick** when it offers that. The file `melody\report.txt` has:

| Part | What to look for |
| :--- | :--- |
| Network | Whether a card has a cable and an address |
| Hardware | The lines with `!`: `no driver in this image` or `firmware is missing: …` |
| Services | Each one that is not `Ready` or `Stopped`, and its last failure |
| Warnings and errors | The last 200 since the start |

This file is what to send when you ask for help. It has the names of your hardware and the addresses of the machine, and no keys.

### Leave a Driver Out

The file `melody\machine.cfg` on the same drive has one line, `cmdline=console=tty0`. Every word that you add at its end is a parameter of the kernel. Windows can change the file, with Notepad for example:

| Word | Effect |
| :--- | :--- |
| `module_blacklist=amdgpu` | The driver is not loaded. The machine then uses the screen of the firmware: slower, but it works. For Intel it is `i915` or `xe`, for Nvidia `nouveau` |
| `i915.enable_psr=0` | An option for a driver, as `<module>.<option>=<value>`. This one is for an Intel screen that flickers. `melody logs` shows which driver got which option |
| `melody.recovery=1` | Starts the rescue mode, with the network but without the dashboard |
| `melody.recovery=console` | Starts only the console, with nothing else |
| `loglevel=7` | Shows all messages of the kernel, for a photo of the last ones |

### After Several Failures

Melody counts the starts that did not get to a working system. **A start that you end by pulling the stick, or by holding the power button, counts too.**

| Failed starts in a row | What the next start does |
| :---: | :--- |
| 1 or 2 | It tries again |
| 3 | The **rescue mode**, with few services. The screen shows the reason. Your PC still reaches the machine: `melody logs --boot -1 --device lab-pc` has the messages of the start before |
| 4 or more | The **console**, with the prompt `melody-rescue>` on the screen. From the fifth on it loads no driver, so a USB keyboard may not work |

**To come back:** In the rescue mode, press the power button and switch the machine on again: the next start is a normal one. In the console, type `retry`, which starts the normal system at once. Do not use `reboot` for this: after crashes of the kernel, the console would come again. `log` shows the last messages, `rollback` goes back to the version of the system from before, and `help` shows all commands.

## Tested Machines

Melody has run on a real x64 PC, whose parts are not listed yet. Each machine gets a line here.

| Machine | Processor | Graphics | Network | Starts from | What does not work | Version |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |

**ARM64** runs in the virtual machine of a Mac with Apple Silicon. `melody usb` builds only for x64.
