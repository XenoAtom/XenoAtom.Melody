# 05 — Packages and Updates

A service that is not part of the image is installed as a package. It stays through restarts and through updates of the image, a newer version replaces it, and `undo` takes the last change back. The service `melody.update` reads each package, and it is not root: a package comes from outside, so nothing in it is believed before its signature has been checked.

```mermaid
flowchart LR
    PC["PC"] -->|"files, by their hash"| D["melody.devlink"]
    D -->|"one opened file"| U["<b>melody.update</b>, not root<br/>checks the signature,<br/>extracts the package"]
    U -->|"set of packages"| S["<b>System</b><br/>computes the plan,<br/>starts and stops services"]
```

## The Tools

| Command | MCP tool | Does |
| :--- | :--- | :--- |
| `melody packages` | `package_list` | Shows the installed packages, and why one does not run |
| `melody install <package> [--accept <right>]...` | `package_install` | Installs a package, or another version of it |
| `melody remove <id> [--delete-state]` | `package_remove` | Removes a package. Its data stays, except with `--delete-state` |
| `melody undo` | `package_undo` | Takes the last installation or removal back, and the next time the one before |
| `melody update [<folder>]` | `image_deploy` | Replaces the whole system with [another image](#a-new-image), and restarts the machine |
| `melody rollback` | `image_rollback` | Restarts the machine with the system from before the last update |
| `melody setup` | none | [Installs the system](#the-first-installation) that runs from a USB stick on a disk of the machine. It erases the disk, so only a person can do it |
| `melody status` | `device_status` | Shows whether the machine answers, what does not work, and the two copies of its system |

```
> melody install Sample.Clock@1.2.0
  downloading Sample.Clock 1.2.0
sample.clock 1.2.0, from nuget.org/XenoAtom, asks for these rights:
RIGHT        LEVEL                 WHAT IT CAN DO
network      Normal                Connects to other machines
listen:7000  Sensitive  to accept  Other machines can connect to the port 7000
Do you accept listen:7000, and install it? [y/N] y
  checking
  applying
Done: install sample.clock 1.2.0.
```

**The PC gets the package**, never the machine, which knows neither a feed nor an account. `<package>` is one of these, and the first one that exists counts:

| `<package>` | Where the file comes from |
| :--- | :--- |
| The folder of a project, or its project file | `dotnet pack` with the configuration `Release` |
| A `.nupkg` file | |
| `Sample.Clock@1.2.0` | The packages that NuGet has on the PC (`~/.nuget/packages`, or `NUGET_PACKAGES`). When it is not there, NuGet downloads it, with the sources of the `NuGet.Config` of the user |
| `Sample.Clock` | The highest version that is on the PC. Nothing is downloaded |

**A person accepts the rights.** `melody install` shows [what the package asks for](#what-a-package-may-do), and asks when somebody has to accept something. A script gets an error with the list and with the command that accepts it: `melody install Sample.Clock@1.2.0 --accept listen:7000`. An agent also gets the list as an error, which tells it to ask its person before it calls `package_install` with `accept`.

**The tool follows the change until its end**, also when the connection breaks. When a package changes what connects both sides, the tool confirms over a new connection that the PC still reaches the machine.

### A New Image

`melody update` in the sources of Melody builds the image for the processor of the machine, x64 or ARM64, and with the drivers of real machines when the image that runs there has them (`hasHardware` in `image.json`). `melody update <folder>` takes the output folder of the builder instead, such as `out/usb-x86_64`. The image needs a [signature](../01-design/06-build-qemu-and-mcp.md#signing-an-image), except on a development image.

```mermaid
sequenceDiagram
    participant PC
    participant A as Copy A, which runs
    participant B as Copy B
    PC->>A: The files that the machine does not have
    A->>B: Checks the image, writes it, reads it back
    A->>B: Restarts the machine with copy B, on trial
    PC->>B: Reaches it over a new connection, and confirms it
    Note over B: The default, when everything<br/>has also worked for 30 s
```

- **Before it sends anything**, the tool compares the three files with `image.json`. `image.json` and `image.sig` go to the machine byte for byte, because the signature covers them.
- **The tool waits until copy B is the default**, after [its trial](../01-design/02-boot-and-self-hosting.md#a-copy-on-trial): all of it has to work for 30 seconds after the confirmation.
- **When copy B does not work**, or the PC does not reach it, the machine goes back to copy A by itself, also after the confirmation, for example when a service that the target requires never starts. The tool then ends with an error that names the command for the messages of the failed start. It waits at most 3 minutes for the machine.
- **When it has worked**, the tool shows both copies, and how long each part took: send, check and write, verify, restart until it answers, confirm, the trial until it is the default, and all of it.
- **`melody rollback`** does the same with the copy that is already there. Packages and data are not in the copies, so they stay.

`melody status` on a machine that was not started from a disk with two copies says so, and shows the rest.

### The First Installation

A machine that was started from a USB stick gets the system on one of its own disks:

```text
> melody setup --device lab-pc
   DISK                     SIZE
1  Samsung SSD 990 PRO 1TB  1000 GB  contains other data
2  SanDisk Ultra            31 GB    started from here
Disk: 1
Everything on "Samsung SSD 990 PRO 1TB" will be lost.
Type this name to go on: Samsung SSD 990 PRO 1TB
  partitioning
  formatting
  checking
  writing
  verifying
Done: install the system on /dev/nvme0n1.
Remove the stick as soon as the machine starts again, and not before.
Start lab-pc again now? [y/N] y
```

- **A person types the name of the disk, exactly.** Anything else changes nothing. Without a terminal or with `--json`, the command ends with an error before it connects, and no option answers a question. [An agent cannot do it](../01-design/04-capabilities-and-security.md#only-a-person-erases-a-disk).
- **The chosen disk is erased, and never another one:** `melody.storage` gives each disk an `id`, which the tool sends back. When the path belongs to another disk by then, for example because a stick was plugged in, or when somebody has changed the partitions, the disk stays as it is.
- **Two disks with the same name** have their serial number in it, such as `Samsung SSD 990 PRO 1TB S6Z1NJ0W123456`. It is also printed on the disk. When a disk does not tell it, they have the end of their path instead, such as `nvme1n1`, which can change with each start of the machine. The disk with the running system, and one that cannot be written, are in the list and cannot be chosen.
- **The new disk has** [the running copy as copy A](../01-design/02-boot-and-self-hosting.md#installing-on-another-disk), the pairing, the [settings](09-settings.md) of the machine and of the services of its image, and the [kernel parameters](08-real-machine.md#leave-a-driver-out) of the machine. So the PC that has made the stick reaches it as before. Packages and their settings, data, the earlier versions of the settings and [other PCs](04-from-the-pc.md#a-second-pc) stay on the stick.
- **After an interruption**, run it again. A disk that has its partitions already is not erased a second time.
- **A warning about the firmware** at the end means that it has not taken the entry `Melody` for its boot menu. Most machines start the disk without it.

## A Package

`dotnet pack` of a service or an app writes a NuGet package of the type `MelodyService` (see [Writing a Service](01-writing-a-service.md)):

```text
Sample.Clock.1.2.0.nupkg
├── Sample.Clock.nuspec                        <packageType name="MelodyService" />, no dependencies
├── melody/service.json
├── melody/contracts/sample.clock.openrpc.json
└── melody/app/                                Clock.Service.dll, .deps.json, .runtimeconfig.json, private libraries
```

The `.runtimeconfig.json` names Melody's shared framework `XenoAtom.Melody.App` without a version. System starts an installed package with `dotnet exec --fx-version <its own version>`, so the package runs on the framework of the generation that runs, also when `/melody/shared` has another one from the PC.

NuGet resolves the dependencies on the PC. The machine only opens a zip file, and runs no code of the package while it installs it. `melody.update` refuses a package when:

- the file is not one zip file as `dotnet pack` writes it: a comment, several disks, zip64, encryption, an entry with a compression other than none or deflate, bytes that two entries share or that belong to no entry, a local header or a descriptor that differs from the central directory, a second name in an extra field, or a wrong CRC-32. Another reader could see other files in such a file;
- a name is absolute, has `..`, `.`, an empty part, a backslash or a control character, has more than 1,024 bytes or a part of more than 255 bytes, or is there twice (also in another case);
- an entry is a link, or there are more than 10,000 entries or more than 1 GiB to extract;
- the `.nuspec` is not of the type `MelodyService` alone, has dependencies, or has another id or version than `service.json` (the id may differ in case: `Sample.Clock` is `sample.clock`);
- `melody/` has another file than `service.json`, `app/` and the descriptions of the contracts that the service provides;
- the program needs another shared framework than Melody's and ASP.NET Core, or contains .NET itself.

A name in the zip file is the path of the file as it is: `%41` stays `%41`.

## Who May Install What

The project of the image says whom it trusts:

```csharp
[assembly: TrustedOwner("XenoAtom", PermissionLevel.Restricted)]   // Packages of this owner on nuget.org
[assembly: ImageKey("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE…")]      // Public key that signs images, ECDSA P-256
[assembly: PackageCertificate("<sha256>")]                         // A certificate of nuget.org that this version of Melody does not know yet
```

| Comes from | Accepted when |
| :--- | :--- |
| nuget.org | Its signature is valid, and one of the **signed** names of its owners is trusted |
| The paired PC | In a development image, unless the machine has started with the [kernel parameter](../01-design/02-boot-and-self-hosting.md#failures-of-pid-1) `melody.strict=1` |
| Anywhere else | Never |

nuget.org signs every package, with the names of its owners in the signature, so Melody needs no keys of its own for packages. `melody.update` checks it without the NuGet client:

1. `.signature.p7s` is the last entry of the zip file, and not compressed.
2. The hash (SHA-256) of the file without this entry is the one in the signed text.
3. The signature is valid, and the certificate of nuget.org that made it is one that Melody knows (those of 2018, 2021 and 2024, and those of `[PackageCertificate]`). No authority and no date is looked at, so the clock of the machine does not matter.
4. The signature is for `https://api.nuget.org/v3/index.json`, and names the owners.

A package that its author has signed is not believed, also when nuget.org has countersigned it: the countersignature covers only the bytes of the author's signature, and without authorities the certificate of the author proves nothing, so anybody could make one that fits these bytes over other content.

When several of its owners are trusted, the one with the highest level counts. The source of an installed package is `nuget.org/<owner>` or `pc`.

> [!NOTE]
> nuget.org changes its certificate every few years. An image that does not know the new one refuses the packages signed with it, and says which certificate it is. The next version of Melody adds it, and `[PackageCertificate]` adds it before that.

## What a Package May Do

A package asks for its rights in `service.json`, as every service does. Each right has a name, which a person accepts, and a level. `RightLevels` is the one place that decides the level:

| Level | Rights | Result |
| :--- | :--- | :--- |
| `Normal` | Contracts (`melody.time`), the network without listening (`network`), a state directory (`state`), the limits of the first column below | Granted |
| `Sensitive` | Permissions of this level (`melody.log/read`), the device class `gpu` (`gpu:write`), a port from 1024 (`listen:7000`), the limits of the second column | The person who installs must accept it |
| `Restricted` | Permissions of this level, and those that their provider does not know. Kernel rights (`kernel:set-time`), all other devices (`input`, `input:write`, `disks`, `display:write`), ports below 1024, programs of the image (`program:mke2fs`), higher limits. The place of a service of the image (`replace:melody.time`), and any other name of the system for the package or a contract (`provide:melody.zone`). | Also accepted, and only for an owner trusted with this level |
| `Development` | Permissions of this level (`melody.deploy/deploy`) | Only in a development image |

| Limit | `Normal` up to | `Sensitive` up to |
| :--- | ---: | ---: |
| `memory:<MiB>` | 256 | 1,024 |
| `processes:<n>` | 32 | 256 |
| `cpu:<percent>` | 100 | 400 |
| `open-files:<n>` | 512 | 4,096 |

- Only the provider of a contract knows the level of its permissions, so System computes the rights of a package, and `melody.update` shows them.
- An accepted limit includes each lower one, and `input:write` includes `input`.
- What was accepted for the installed version still counts for a new version from the same source. A new version that asks for more asks again.
- An owner cannot get more than the image trusts them with, also in a development image. There, a package from the paired PC can have the rights of a developer, and so a signed package that asks for more than its owner may is installed as one from the PC, unless the machine has started with `melody.strict=1`.
- **No package gets `melody.settings/change`**, neither by itself nor with all contracts (`*`). A program with this permission can also answer for a person when another one asks for a change of the settings. A package asks with `melody.settings/propose`.
- **No package gets a [password](09-settings.md#passwords).** System refuses a package with one among its settings, also when it replaces a service of the image and has a signature that the image trusts.
- A package is an installed version, as a service of the image is, and not one from the PC, also while its set is tried: it starts without [Hot Reload and diagnostics](07-hot-reload-and-profilers.md), and the end of `dotnet run` or `dotnet watch` does not take it away. Only a paired PC can start it again with diagnostics, for one start.

## If a Package Takes melody.update Over

`melody.update` is the only process that reads what strangers have made, so it is the one that a hostile package would attack. It runs without root, and System believes it only as far as it must:

| A taken-over `melody.update` can | It cannot |
| :--- | :--- |
| Install, update and remove packages, and choose which of them run | Write an image: System checks its signature again with the keys of the image |
| Say that a package comes from an owner that the image trusts, and that its rights were accepted | Give a package more than the highest level that the image trusts an owner with, nor anything from the PC in a release image: System computes the rights itself |
| Delete the data of a removed package | Delete the data of a service that is there (of the image, a package, or deployed from the PC), while a set is tried, or outside of the normal system; nor replace a service that the image needs |
| Wipe the other copy of the system | Write it while a trial is ordered, or two at once |
| Install the running system on a disk that a person has [prepared for it](../01-design/02-boot-and-self-hosting.md#preparing-a-disk) | Erase a disk, or write one with a system or with other data: System checks the disk itself, and only `melody.storage` prepares one |

A release image that trusts no owner on nuget.org therefore lets nothing run that it does not contain, whatever happens to `melody.update`. A development image also takes packages from the paired PC, unless the machine has started with `melody.strict=1`.

## The Installed Packages

```text
/melody/state/melody.update/                  the state directory of melody.update
├── current                                   "7"
├── sets/7.json, 6.json, …                    the last ten
├── numbers.json                              the last number of a set, and the user of each package. Never given twice.
└── packages/sample.clock/1.2.0-<sha256>/     service.json, contracts/, app/. Never changed.
```

```json
{ "format": 1, "number": 7, "previous": 6, "time": "2027-01-14T09:12:00Z", "reason": "install sample.clock 1.2.0",
  "packages": [
    { "id": "sample.clock", "version": "1.2.0", "sha256": "6b1f0c2a…", "user": 1000001,
      "source": "nuget.org/XenoAtom", "accepted": ["listen:7000"] } ] }
```

An installation writes in this order, and each file is replaced as a whole:

1. The package is copied from the PC when the disk has room for it, and its hash is checked. A check and the installation after it read this copy, so nobody can change the file in between.
2. It is extracted into `tmp/`, written to the disk, and moved to its folder in `packages/`. Files are readable for everybody (`0644`, folders `0755`). The folder of a package that was only checked goes before.
3. `numbers.json` takes the number of the new set, then `sets/<n>.json` is written.
4. System applies the set. When a changed service does not work, the old set returns. When the connection breaks, or System is still busy with an earlier change, `melody.update` asks again for up to 60 seconds, and without an answer it asks for the old set.
5. `current` names the new set.

A step that fails deletes its files at once, so that a full disk does not stay full. After a power cut, the machine has the old set or the new one. A boot test proves it: the kernel parameter `melody.test_crash=package-<step>` holds each change after one step (`extracted` is 2, `stored` 3, `applied` 4, `named` 5), and the test cuts the power there. **At its start, `melody.update` applies `current` again**, and when it runs, deletes what no kept set needs: older sets, their packages, and what an interrupted installation left behind. Otherwise System may still run a set that was not stored, and only the temporary files go. `undo` makes the previous set the current one again. The number of the set that it leaves is never given again.

## What System Does With a Set

System reads `current` and its set when it starts, and plans the image with the packages as the build plans an image: it reads each `service.json` itself, without following a link, and computes the rights of each package with `RightLevels`. A package that does not fit is left out with its reason, and the others run:

| Error | The package is left out because |
| :--- | :--- |
| `PLAN010` | It asks for a right that nobody has accepted |
| `PLAN011` | Its source is not trusted, or not with the level of one of its rights |
| `PLAN012` | Its files cannot be used, it asks for `melody.packages`, or it would take a place that no package may take |
| `PLAN001` to `PLAN009` | The plan would have this error with it, as an image would |

`melody packages` shows the reason, and `melody services why <id>` too.

- **A package runs beside the services of the image.** It takes the place of one of them only when its version is higher and `replace:<id>` was accepted. It then keeps the user and the settings of the service of the image, and so its data. When the image brings a version that is not older, the one of the image runs again.
- **A new service belongs to the default target**, and starts with it. **A new app belongs to no target:** it starts when somebody asks for it (`IServices.StartAsync`), and not again after a crash. A set does not start it either. An app that replaces one of the image keeps the targets of that one, and when it ends by itself with the exit code 0 while a set is watched, that is no failure.
- **No package can replace** `melody.update`, `melody.network` or `melody.devlink`: without them, nobody could take the package back, or the PC could not reach the machine. No package can have their names or offer their contracts either, also in an image without them, such as a release image without the door of the PC. Nor can it replace a service that the target requires, or that such a service needs (a contract that is not optional, a condition of `waitFor`), because System ends when that one fails. A new image brings another version of these.
- **The services of the image keep working.** A package that makes the plan of the image wrong is left out: one that offers a contract that a service of the image can use in another version or with other permissions than this service needs, or one that replaces a service of the image.
- **Packages run only in the normal system** (`headless`, `desktop`), with `melody.update` in the image, and with `/melody` on the disk. `setup` and `rescue` run only the image, and `melody packages` says so instead of showing an empty list.
- **A change applies like a deployment** (see [What a Deployment Does](04-from-the-pc.md#what-a-deployment-does)): System stops and starts only the services that differ, each started one has to be ready within 10 seconds and keep working for 3, and otherwise the whole old set returns. Only one change runs at a time, so a set waits for a deployment, and the other way round.
- **A service deployed from the PC** keeps running until `melody undeploy` or the next start of System, and then the installed one runs. Until then, a set is refused when it changes this service or does not fit it: when a package offers a contract that the deployed service offers too, or when the set takes away a contract that the deployed service uses. The error lists the mistakes, and the command that brings the installed version back. Nothing stops before this check.

## Data

- **Data is not rolled back.** `undo` and an older version find the files that the newer one wrote, so a new version keeps them readable for the version before.
- The state directory stays when a package is updated or removed. Removing it with its data deletes the directory too, except for a package that took the place of a service of the image: the data belongs to that service, which runs again, so such a removal is refused before anything changes.
- Each package has a user of its own, 1,000,000 + its number, which it keeps when it is removed and installed again. A package that takes the place of a service of the image runs as the user of that service.
- **The data belongs to the id of a service, and System decides who its user is.** The user of an id can change: a package that replaced a service of the image gets its own user when a new image no longer has that service, and a new image can bring a service that was a package before. So before a service starts, System gives its state directory with everything in it to its user. The directory first belongs to nobody (user 65534), then what is inside changes, and the directory gets its user last, once all of it is on the disk. So a start after a power cut finds nobody and does it again, also on the other copy of the system that goes back to the user from before. It follows no link (a link gets the user, and what it points to keeps its owner), crosses no mount, and leaves what belongs to root. The service waits meanwhile, a large tree is walked beside the loop of System, and one line in the log says it. Every other directory of another owner is still refused.

## When It Does Not Work

| Error of `melody.update` | Meaning |
| :--- | :--- |
| `Refused` | The package or the image is not accepted. The message says why, and what to do. |
| `Busy` | Another operation runs, and the message names it. Try again when it has ended. |
| `WrongState` | The machine is not in a state for it, such as a disk that is not prepared for a system. The message says why. |
| `NoDisk` | The machine runs without its disk, for example in `rescue` after a fault, so it neither knows its packages nor changes them. |
| `NotFound` | The file was not sent, the package is not installed, or there is nothing to take back. |
