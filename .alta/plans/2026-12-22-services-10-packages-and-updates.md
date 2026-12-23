---
title: "Services 10: install, update and undo"
status: in-progress
created: 2026-12-22
summary: A service becomes a NuGet package that the machine checks, installs, updates and removes without a reboot. A new image is sent over the network into the other copy of the disk, and stays only when it works and the PC can reach it again.
---

# Services 10: install, update and undo

A service is part of the image today, or it lives in memory until the next reboot ([plan 8](2026-12-22-services-08-access-from-the-pc.md)). After this plan, `melody install Sample.Clock` installs it for good, and `melody undo` takes it back. `melody update` replaces the whole system over the network, and a system that does not work or cannot be reached is abandoned by the machine itself.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 8](2026-12-22-services-08-access-from-the-pc.md) and [plan 9](2026-12-22-services-09-two-copies.md).

```mermaid
flowchart LR
    PC["PC<br/>melody install, update"] -->|"files, by their hash"| D["melody.devlink"]
    D -->|"one opened file"| U["<b>melody.update</b>, not root<br/>checks signatures,<br/>extracts packages"]
    U -->|"set of packages,<br/>or an image"| S["<b>System</b><br/>computes the plan,<br/>starts and stops services"]
    S --> C[("copy B")]
    S -->|"start B once"| F["Firmware"]
```

A package or an image comes from outside. So the process that reads it is an isolated service, and System only gets a checked result: a set of packages, or three files with their signed hashes.

## What changes

### A package

`dotnet pack` of a service project writes a NuGet package of the type `MelodyService`:

```text
Sample.Clock.1.2.0.nupkg
├── Sample.Clock.nuspec                        <packageType name="MelodyService" />, no dependencies
├── melody/service.json
├── melody/contracts/sample.clock.openrpc.json
└── melody/app/                                Clock.Service.dll, .deps.json, .runtimeconfig.json, private libraries
```

- `melody/app` is what the build produced, without what the shared framework has (`ModuleFiles`, plan 8). **NuGet resolves dependencies on the developer's PC.** The machine only opens a zip file. It runs no code of the package while it installs it.
- It contains IL, so one file serves x64 and ARM64. Native libraries are in `runtimes/<rid>/native`, as usual.
- The contracts stay a normal library package (`Sample.Clock.Contracts`), for the projects that call the service.
- No package contains .NET. A correction of .NET comes with an image, and all services use it after the restart.

### Who may install what

The project of the image says whom it trusts:

```csharp
[assembly: TrustedOwner("XenoAtom", PermissionLevel.Restricted)]   // Packages of this owner on nuget.org
[assembly: ImageKey("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE…")]      // Public key that signs images, ECDSA P-256
```

A third one, `[assembly: PackageCertificate("<sha256>")]`, adds a certificate to those of nuget.org that Melody knows: a new one of nuget.org, or the one of the tests. All three reach the machine in `policy.json`, and System gives them to `melody.update`.

| Comes from | Accepted when |
| :--- | :--- |
| nuget.org | Its signature is valid, and one of the **signed** names of its owners is trusted |
| The paired PC | Always, in a development image |
| Anywhere else | Never |

With the setting `strict=1`, `melody.update` refuses the PC as well, like a release. The tests use it: into a real release image they cannot send anything.

**nuget.org signs every package** and puts the owners in the signature. So Melody needs no keys of its own for packages. `NuGetSignature` checks it without the NuGet client, which is large:

1. `.signature.p7s` must be the last entry of the zip file, not compressed.
2. Hash (SHA-256) the file as it was before: everything up to this entry, the central directory without its record, and the end record with corrected count, size and offset.
3. `SignedCms.CheckSignature(verifySignatureOnly: true)`. The signed text must contain this hash.
4. The SHA-256 of the signer's certificate must be a known one of nuget.org. No authority and no date is looked at, so the clock does not matter.
5. Read the signed attributes: repository (`1.3.6.1.4.1.311.84.2.1.1.1`) and owners (`1.3.6.1.4.1.311.84.2.1.1.2`).
6. A package that its author has signed is refused, also with a countersignature of nuget.org. The countersignature signs only the bytes of the author's signature, and the certificate of the author cannot be checked without authorities: a certificate made up for these bytes would make other content look signed (found by a review).

> [!NOTE]
> This was tried with four real packages, on Windows and on musl. It takes about 1 ms, one changed bit is refused, and it needs one more assembly, `System.Security.Cryptography.Pkcs` (325 KB). The certificates are published in [this list](https://api.nuget.org/v3-index/repository-signatures/5.0.0/index.json).

**What a package may do.** It requests in `service.json`, as every service. Each right has a name, which a person accepts, and a level:

| Level | Rights | Result |
| :--- | :--- | :--- |
| `Normal` | Contracts (`melody.time`), the network without listening (`network`), a state directory (`state`), the limits of the first column below | Granted |
| `Sensitive` | Permissions of this level (`melody.log/read`), the device class `gpu` (`gpu:write`), a port from 1024 (`listen:7000`), the limits of the second column | The person who installs must accept it |
| `Restricted` | Permissions of this level, and those that their provider does not know. Kernel rights (`kernel:set-time`), all other devices (`input`, `input:write`, `disks`, `display:write`), ports below 1024, programs of the image (`program:mke2fs`), higher limits. The place of a service of the image (`replace:melody.time`), and any other name of the system for the package or a contract (`provide:melody.zone`). | Also accepted, and only for an owner trusted with this level |
| `Development` | Permissions of this level, and all contracts (`*`) | Only in a development image |

| Limit | `Normal` up to | `Sensitive` up to |
| :--- | ---: | ---: |
| `memory:<MiB>` | 256 | 1,024 |
| `processes:<n>` | 32 | 256 |
| `cpu:<percent>` | 100 | 400 |
| `open-files:<n>` | 512 | 4,096 |

- Only the provider of a contract knows the level of a permission, so **System** computes the rights, with `RightLevels`. `melody.update` shows them.
- An accepted limit includes each lower one, and `input:write` includes `input`. What was accepted for the installed version still counts when both versions have the same source.
- An owner cannot get more than the image trusts them with, also in a development image. There, a package from the paired PC can have everything.

### The set of installed packages

```text
/melody/state/melody.update/                  the state directory of melody.update (user 908)
├── current                                   "7"
├── sets/7.json, 6.json, …                    the last ten
├── numbers.json                              package → number of its user. Never used twice.
└── packages/sample.clock/1.2.0-<sha256>/     service.json, contracts/, app/. Never changed.
```

```json
{ "format": 1, "number": 7, "previous": 6, "time": "2027-01-14T09:12:00Z", "reason": "install sample.clock 1.2.0",
  "packages": [
    { "id": "sample.clock", "version": "1.2.0", "sha256": "6b1f0c2a…", "user": 1000001,
      "source": "nuget.org/XenoAtom", "accepted": ["listen:7000"] } ] }
```

No other service can open this directory. System puts `app/` into the sandbox of the installed service, as it does with the folder of a built-in one, so its files are readable for everybody (`0644`, folders `0755`).

**At every start, System computes its plan from the image and the current set**, with `BootPlanBuilder` (plan 5). So packages stay when the image changes, and also when it is rolled back.

- **A package that does not fit is left out**, for example when a new image no longer provides a contract. The rest of the system starts, and `melody services why` says the reason.
- A package with the id of a built-in service replaces it when its version is higher and its owner is trusted with `Restricted`. When a later image has a higher version, the one of the image runs again.
- Installed services with `Start = Boot` belong to the default target. **`rescue` and `setup` never contain a package.**
- The user id is 1,000,000 + the number. The state directory stays when a package is updated or removed, except with `--delete-state`.
- The data belongs to the id of the service, not to a user: when the user of an id changes (a package that replaced a service of the image, a new image with a service that was a package), System gives the state directory and its content to the new user before the start (`StateOwner`, called by `IServiceLauncher.PrepareAsync`).

### Install, update, undo

```mermaid
sequenceDiagram
    participant P as PC
    participant U as melody.update
    participant S as System
    P->>U: check(hash)
    U-->>P: sample.clock 1.2.0, owner XenoAtom, wants port 7000
    P->>U: install(hash, accepted: port 7000)
    Note over U: extracts to a new folder
    U->>S: apply(set 7)
    Note over S: starts and stops only what is different
    S-->>U: Done, or undone with the reason
    Note over U: current = 7
    U-->>P: Done
```

- System applies a set with the `DeploymentManager` of plan 8, and with its rule: when a changed service is not `Ready` after 10 s or fails within 3 s, the old set returns.
- `current` is replaced (new file, `fsync`, rename) after the success. After a power cut, the machine has the old set or the new one. **At its start, `melody.update` applies `current` again**, so its own crash in the middle leaves nothing that is not stored.
- `undo` applies the previous set. **Data is not rolled back.** The guide says it: a new version keeps its files readable for the version before.
- Removing a package that others need is refused, and names them (`PLAN001`).

```csharp
[MelodyContract("melody.update", 1, Json = typeof(UpdateJson))]
public interface IUpdate
{
    [Idempotent] Task<InstalledPackage[]> ListPackagesAsync(CancellationToken cancellationToken = default);
    [Idempotent] Task<PackageCheck> CheckPackageAsync(string sha256, CancellationToken cancellationToken = default);   // Changes nothing
    Task<int> InstallPackageAsync(string sha256, string[] accepted, CancellationToken cancellationToken = default);
    Task<int> RemovePackageAsync(string id, bool deleteState, CancellationToken cancellationToken = default);
    Task<int> UndoAsync(CancellationToken cancellationToken = default);

    [Idempotent] Task<SystemVersions> GetSystemAsync(CancellationToken cancellationToken = default);   // Both copies, the default, the last trial
    Task<int> InstallImageAsync(ImageFiles image, CancellationToken cancellationToken = default);
    Task RollBackImageAsync(CancellationToken cancellationToken = default);
    Task ConfirmAsync(CancellationToken cancellationToken = default);   // The PC reaches the new image, or the machine after an installation that could cut the connection

    [Idempotent] IAsyncEnumerable<UpdateState> WatchAsync(int operation, CancellationToken cancellationToken = default);
}   // Methods that change something: [RequiresPermission("install", PermissionLevel.Restricted)]

public sealed record PackageCheck(string Id, string Version, string? InstalledVersion, string Source, RequestedRight[] Rights, string[] Errors);
public sealed record RequestedRight(string Name, PermissionLevel Level, string Description, bool NeedsAcceptance);
public sealed record ImageFiles(string ImageJson, string? Signature);   // Its three files are found by their hash
public sealed record UpdateState(int Id, string Title, DeploymentResult Result, string Step, int Percent, bool NeedsConfirmation, string? Error);
```

`melody.update` gets each file with `IDevlink.OpenFileAsync` (plan 8). It copies a package into its own directory before it checks it, so nobody can change the file between the check and the installation.

System offers the other half, granted to `melody.update` only:

```csharp
[MelodyContract("melody.packages", 1, Json = typeof(PackagesJson), MaxAttachments = 3)]
public interface IPackages
{
    [Idempotent] Task<PackagesInfo> GetInfoAsync(CancellationToken cancellationToken = default);   // Whom the image trusts, whether packages run and the disk is there
    [Idempotent] Task<PackageSetCheck> CheckAsync(PackageSet set, string? package, CancellationToken cancellationToken = default);   // The rights of the package, and the errors of the plan
    IAsyncEnumerable<DeploymentState> ApplyAsync(PackageSet set, CancellationToken cancellationToken = default);
    [Idempotent] Task DeleteStateAsync(string package, int user, CancellationToken cancellationToken = default);   // Only root can delete the directory of another user
    [Idempotent] Task<SystemVersions> GetCopiesAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes the other copy of the disk and reads it back.</summary>
    IAsyncEnumerable<CopyProgress> WriteOtherCopyAsync(string imageJson, string? signature, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, CancellationToken cancellationToken = default);
    Task TryOtherCopyAsync(bool waitForPc, CancellationToken cancellationToken = default);   // The order "once", then the restart
    [Idempotent] Task ConfirmAsync(CancellationToken cancellationToken = default);
}   // Each method: [RequiresPermission("apply", PermissionLevel.Restricted)]

public sealed record CopyProgress(string Step, int Percent);
```

### A new image over the network

`melody update <output folder of the builder>`:

1. The PC sends the kernel, the initramfs and the OS image to `PUT /files/<sha256>` (plan 8). What the machine already has is not sent again.
2. `InstallImageAsync` checks the signature of `image.json` with `ImageKey`. In a development image, the paired PC needs none.
3. `melody.update` passes `image.json`, its signature and its three files, opened, to System. **System checks the signature again** with the keys of the image before it reads anything of the image: `melody.update` is the only process that reads what strangers have made, and a package that took it over must not get any image written. `SystemCopies.WriteOtherAsync` (plan 9) writes the other copy from them, reads it back, and compares the hashes. So a file that somebody changes in the meantime does no harm.
4. System orders the copy once and restarts.
5. **On trial, System also waits for the PC.** `trial.json` has `"waitForPc": true`, so System reports `ready` to PID 1 only after `ConfirmAsync`. The tool calls it as soon as it is connected again.

A new image whose network does not work is therefore abandoned like one that crashes: without `ready` within `melody.grace_sec` (90 s), PID 1 restarts with the old copy.

`melody rollback` does steps 4 and 5 with the copy that is already there. `melody-builder sign <folder> --key <file>` writes `image.sig`, the signature over the bytes of `image.json` (Base64 of its DER form; `--new-key` creates the key).

**`image.json` has the member `commandLine`**, and the builder makes `boot.cfg` from it. The signature has to cover it: whoever could choose the kernel command line of a signed image could switch off its protections.

`IDeploy.UpdateFromDiskAsync` (plan 9) is deleted. The source "another disk" stays in `SystemCopies`: plan 13 installs with it.

### Versions of a contract

- Two major versions are two contracts. A provider that supports both implements both interfaces: `class ClockService : IClock, IClock2`, with `[MelodyContract("sample.clock", 2)]` on the second one. The plan and the broker compare name **and** major version.
- Within one major version, a client needs at least its minor version (`PLAN005`). This is checked at the installation, not at the call.

### Tools

| Command | MCP tool |
| :--- | :--- |
| `melody packages` | `package_list` |
| `melody install <file, project folder, or id[@version]> [--accept <right>]` | `package_install` |
| `melody remove <id> [--delete-state]` · `melody undo` | `package_remove`, `package_undo` |
| `melody update <folder>` · `melody rollback` | `image_deploy`, `image_rollback` |
| `melody status` | `device_status`, now with both copies and the last trial |

- `melody install Sample.Clock@1.2.0` downloads the package **on the PC** and sends it. The machine has no NuGet client and no address of a feed.
- Without `--accept`, the command shows the rights and asks. The MCP tool returns them as an error that says how to call it again, so that a person sees them before they are given.

## Steps

- [x] 1. **Common types:** `IUpdate`, `IPackages`, `PackageSet`, `[TrustedOwner]`, `[ImageKey]`, the table of levels as one function (`RightLevels`), and `[assembly: Grant("melody.update", Uid = 908, Contracts = ["melody.packages/apply", "melody.devlink/files"], MemoryMiB = 256)]` in the targets `headless` and `rescue`. `melody.devlink` is optional for it: a release image has none.
- [x] 2. **Packages.** `dotnet pack` in `XenoAtom.Melody.Sdk`. `PackageReader` and `NuGetSignature` in `XenoAtom.Melody.UpdateService`, the only process that reads a package (`PackageSet` and `PackageLayout` are in `XenoAtom.Melody/Packaging/`). The reader takes the names in the zip file as written, as `dotnet pack` does not escape them, and refuses `..`, absolute paths, links, two entries with one name, more than 10,000 entries, more than 1 GiB extracted, and an id that differs between `.nuspec` and `service.json`.
- [x] 3. **System.** The plan from image and set, packages that replace or are left out, `ApplyAsync` on top of `DeploymentManager`, user ids, `WriteOtherCopyAsync`, `TryOtherCopyAsync`, `ready` after the PC.
- [x] 4. **`XenoAtom.Melody.UpdateService`.** Check, extract, sets, and deleting versions that no set names.
- [x] 5. **Images.** `commandLine` in `image.json`, a source for `WriteOtherAsync` made of three descriptors, `sign` in the builder, `InstallImageAsync`, `ConfirmAsync`, `RollBackImageAsync`.
- [x] 6. **Tools:** the commands and the MCP tools.
- [x] 7. **Two major versions** in `BootPlanBuilder`, in the broker, and in the sample. A grant covers all major versions of a contract; in each one, a service gets only what it asks for there, at the level of that version.
- [x] 8. **Documents.** New: `doc/02-services/05-packages-and-updates.md` (package, trust, rights, sets, update of an image, the rule for data). Changed: the guide of plan 4 (packing), `02-boot-and-self-hosting.md`, `04-capabilities-and-security.md`, `readme.md`.

## How it is verified

**On Windows:** `PackageReader` with one hostile package for each rule of step 2. `NuGetSignature` with a real package from the NuGet cache, and with a changed byte in the content, in a file name and in the signature. Sets: stopped after every write. Plan: each rule of "The set of installed packages".

A helper of the tests writes the same kind of signature with its own certificate. Only `XenoAtom.Melody.TestImage` knows this certificate.

**In QEMU** (with UEFI, and 1.5 GiB of data: `melody.devlink` keeps sent files in at most half of the free space, and an image has some 475 MB):

| Test | What it must see |
| :--- | :--- |
| `A_package_is_installed_updated_and_removed` | `test.probe` 1.1 takes the place of the probe of the image with its user (992), then 1.2, `undo`, `remove`. The other services keep their process ids. The state is still there. After a reset the right version runs. |
| `A_package_that_fails_is_undone` | The old version answers, and the reason contains the exception |
| `A_power_cut_during_an_installation` | `melody.update:test-stop` holds the change after `extracted`, `stored`, `applied` (System runs the new set) and `named`, and the power goes there: the old set or the new one, never a mix |
| `Rights_must_be_accepted` | Port 7000 without `accepted` is refused, with the list of rights. Accepted, the service can bind it. |
| `Packages_survive_a_new_image` | After an update to an image without the services of the tests, the probe package runs. `test.granted`, which needs `sample.clock`, is left out, and `ExplainAsync` says it. |
| `An_image_is_updated_over_the_network` | `melody update` returns when B is the default, after the confirmation and the trial: a copy that fails after the confirmation must not look like a success (`A_bad_required_service_brings_back_the_other_copy`). |
| `An_image_without_network_is_abandoned` | The new image has no `melody.network` (the target `offline` of the test image), and `melody.grace_sec=20`. The old copy is back, and `melody status` shows the failed trial. |
| `A_release_image_refuses_strangers` | With `strict=1`: an unsigned package, one of another owner, a kernel right for an owner without `Restricted`, and an unsigned image. Without `strict`, a development image takes a package beyond the level of its owner as one from the PC. |

- [x] All tests pass, and the whole run is not longer than 8 minutes on a PC with 32 logical processors. On `745a9c6`, the merge of plan 12 with the corrections of the reviews: 6 min 35 s in all (build 21 s, tests 371 s) with 95 boot tests. Its one failure was in a test, which called the machine after a reset over the connections from before; `ca30bee` corrects it, and the six `PackageTests` then passed. On `ca30bee`, all tests without a VM pass on Linux as an ordinary user.
- [x] Updating the image takes less than 60 s in QEMU, from the command to the confirmation. The time of each part is printed. `melody update` prints the parts of `ImageUpdate`, and `An_image_is_updated_over_the_network` in the run on `745a9c6` printed: 3 files sent in 11.6 s, written in 4.2 s, verified in 1.0 s, restarted in 9.8 s, confirmed in 0.1 s, so 26.7 s to the confirmation; with the trial of 19.3 s, B is the default after 46.0 s.
- [x] By hand: `dotnet pack` of `samples/Clock`, `melody install`, `melody undo`. On a development VM, `sample.network` was packed and installed first: the Clock uses it, and the development image does not have it. Each `install` took under 4 s, each `undo` under 0.5 s, and the services of the image kept their processes.

## Parts for sub-sessions

After step 1:

| Part | Steps | Files |
| :--- | :---: | :--- |
| Packages | 2, 4 | `XenoAtom.Melody/Packaging`, `XenoAtom.Melody.UpdateService`, `XenoAtom.Melody.Sdk` |
| System | 3, 7 | `XenoAtom.Melody.System/Services`, `XenoAtom.Melody/Services` |
| Images and tools | 5, 6 | `XenoAtom.Melody/Storage`, `XenoAtom.Melody.Builder`, `XenoAtom.Melody.Tool` |

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Trust in packages | The signature of nuget.org and the owner in it | Every package has it. No keys to protect, no authorities, no clock. |
| Trust in images | A key of our own | An image does not come from nuget.org |
| Who writes the other copy | System | Its first partition is FAT, which has no owners of files, so only root can write there. System does not interpret the three files: it copies them and compares hashes. |
| Where packages are | Beside the image, not in it | Image and packages change independently |
| A package that does not fit a new image | Left out | The machine must start |
| Who downloads | The PC | No feed, proxy or account on the machine until there is a store |

## Risks

- **nuget.org changes its certificate** every few years (2021, 2024). An image that does not know the new one refuses new packages. The next image adds it, and `melody install` warns when the published list has one that the machine does not know.
- **Somebody takes over the account of an owner.** Nothing is installed by itself, and new rights are shown again at every update.
- **Space.** An image needs 420 MB in `/melody` until it is written. `melody.devlink` refuses a file that does not fit, and the tool says how much is missing.

## Out of scope

- A store, automatic updates, sending only the changed parts of an image.
- Packages for one user: with accounts. An app of plan 11 is installed for the whole machine like a service, and belongs to no target.
- Secure Boot.
