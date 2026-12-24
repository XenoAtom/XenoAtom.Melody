---
title: "Settings: declared once, tried before they are saved"
status: draft
created: 2026-12-24
summary: A service declares its settings as one C# record. The build describes and checks them, System tries a change before it saves it, and pages, commands and agents use the same contract. Six phases, each useful alone.
---

# Settings: declared once, tried before they are saved

Today a setting is a text, and each service parses its own. System saves a new value before the service has tried it, so a wrong address stays, also after a restart. Whoever may start a service may also change its settings.

After this plan, a service declares its settings as one C# record. The build checks and describes it. System tries a change from memory, and saves it only when the service works with it. A change that can cut the connection also needs a confirmation from the PC. The `melody` command, an agent and a settings page use the same contract.

**Read first:** the page [A settings system for Melody](../../artifacts/settings-system/index.html), which has the reasons and the pictures, and the [rules for every plan](2026-12-22-services-00-overview.md#rules-for-every-plan). They count here too: proof in QEMU, the names of projects, async contracts, one worktree for each phase.

```mermaid
flowchart LR
    R["Record in C#"] -->|"generator"| J["JSON Schema"]
    J <-->|"compared"| P["contracts/*.schema.json<br/>in the repository"]
    J -->|"SDK"| M["service.json"]
    M -->|"image, package"| S["<b>System</b><br/>melody.settings"]
    C["melody, MCP tools,<br/>settings page"] -->|"check, change,<br/>confirm, undo"| S
    S -->|"values, at the start"| V["Service<br/>gets the record"]
    S -->|"after the trial"| F[("small JSON files")]
```

## The phases

| Phase | Result | Needs |
| :--- | :--- | :--- |
| [1. Rights of their own](#phase-1-rights-of-their-own) | An app that may start a service cannot change its settings any more | |
| [2. Typed records](#phase-2-typed-records) | Records, schemas, checks of the build, new files. The settings of today use them. | `XenoAtom.JsonRpc` 1.3 on NuGet |
| [3. Safe changes](#phase-3-safe-changes) | `melody.settings` with trial, history and undo. **This is the first goal.** | 1, 2 |
| [4. The machine itself](#phase-4-the-machine-itself) | Name, time zone, export, one page with all settings | 3 |
| [5. Passwords](#phase-5-passwords-and-changes-by-the-service) | Secrets, and changes by the service itself. Wi-Fi can begin. | 3 |
| [6. Live changes](#phase-6-live-changes-and-the-settings-page) | A change without a restart, and the settings page | 3 |

After each phase, everything works and is merged. Phases 4, 5 and 6 do not need each other, except step 5.6, which goes on with 4.5.

## The design

### A group is a record

A **group** is what is checked, tried and undone together. This is all that an author writes:

```csharp
/// <summary>How the machine reaches its networks.</summary>
[MelodySettings("melody.network", SettingRisk.LosesConnection, Json = typeof(NetworkJson))]
internal sealed record NetworkSettings : ICheckSettings
{
    /// <summary>The name servers to use instead of those of DHCP, the best one first.</summary>
    [MaxCount(3), TextFormat(TextFormat.IPAddress)]
    public string[] NameServers { get; init; } = [];

    /// <summary>The cards with a fixed address, by their hardware address. All others use DHCP.</summary>
    [MaxCount(8), KeyFormat(TextFormat.HardwareAddress)]
    public Dictionary<string, FixedAddress> Cards { get; init; } = [];

    public void Check(SettingProblems problems)
    {
        foreach ((string card, FixedAddress address) in Cards)
        {
            if (address.HasWrongGateway()) problems.Add("The gateway is not in the network of the card.", "cards", card, "gateway");
        }
    }
}

/// <summary>The fixed address of a card.</summary>
internal sealed record FixedAddress
{
    /// <summary>The address with the length of its prefix, such as 192.168.1.50/24.</summary>
    [TextFormat(TextFormat.IPv4Prefix)]
    public required string Address { get; init; }

    /// <summary>The router. Without it, the card only reaches its own network.</summary>
    [TextFormat(TextFormat.IPv4Address)]
    public string? Gateway { get; init; }
}

[MelodyService("melody.network")]
internal sealed class NetworkService(NetworkSettings settings, ServiceContext context) : INetwork
```

- **The initial value of a property is its default**, and has to be a constant. No property of the group is `required`, because each service must start without any setting. A property of an entry, such as `FixedAddress.Address`, can be.
- **Types:** `bool`, numbers, `string`, enums, arrays, records, and `Dictionary<string, …>`. A list of objects is a dictionary whose key keeps its meaning. Six levels at most, no recursion.
- **`Check` says what the types cannot say.** It only computes: no file, no network, no clock. System calls it in the process of the service, before each start and before each change.
- **The name** is the id of the service, or this id and one more word: `melody.network.wifi`.
- **The record belongs to the project of the service.** A generator sees neither comments nor initial values of another project.

| In C# | In the schema |
| :--- | :--- |
| `[MelodySettings(name, risk)]`, `IsLive` | `title`, `x-risk`, `x-live` |
| Summary of the record, a property, a value of an enum | `description`, `x-enum-descriptions` |
| `[Range]` and `[StringLength]` of .NET, `[MaxCount]` | `minimum`, `maximum`, `maxLength`, `maxItems`, `maxProperties` |
| `[TextFormat]`, `[KeyFormat]` | `x-format`, `x-key-format` |

An enum is written by the name of its value, as in the descriptions of contracts: `"x-risk": "LosesConnection"`. The formats are `IPAddress`, `IPv4Address`, `IPv4Prefix`, `HostAndPort`, `HardwareAddress`, `MachineName` and `TimeZone`. Each one has one way to write it, such as lower case for a hardware address.

### Paths and texts

| | Form | Example |
| :--- | :--- | :--- |
| Path | Names as in JSON, with `/` between them. In a key, `~1` is a `/`, and `~0` a `~`. | `cards/52:54:00:12:34:56/address` |
| Key | 1 to 64 characters. No control characters, no `=`. | `52:54:00:12:34:56` |
| Text of a person | The schema says what it means. A list has commas. A text that starts with `[` or `{` is already JSON. | `nameServers=10.0.0.2,10.0.0.3` |
| Image | `[assembly: Setting(group, path, text)]` | `Setting("melody.time", "servers", "time.example.com")` |
| Kernel | `melody.set=<group>:<path>=<text>` | `melody.set=melody.time:servers=10.0.2.2:1123` |

### Four layers

The last one that has a value wins: `default` (the record), `image`, `machine` (the file), `command-line`.

- A simple value and a list come from one layer as a whole. **So does an entry of a dictionary:** the gateway of the image never meets an address of the machine.
- `null` in the file of the machine removes an entry of the image.
- A value that somebody has set stays set, also when it is equal to the default.
- The service gets only the values that are not defaults. Its record has the rest.

### The contract

System provides it, in `XenoAtom.Melody.Contracts/Settings/ISettings.cs`:

```csharp
[MelodyContract("melody.settings", 1, Json = typeof(SettingsJson))]
public interface ISettings
{
    Task<SettingsGroup[]> ListAsync(CancellationToken cancellationToken = default);
    Task<string> DescribeAsync(string group, CancellationToken cancellationToken = default);              // The JSON Schema
    Task<SettingMatch[]> SearchAsync(string words, CancellationToken cancellationToken = default);

    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<SettingsState> WatchAsync(string group, CancellationToken cancellationToken = default);
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    Task<SettingsRevision[]> GetHistoryAsync(string group, CancellationToken cancellationToken = default);
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken cancellationToken = default);

    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> ChangeAsync(SettingsRequest request, CancellationToken cancellationToken = default);
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> UndoAsync(UndoRequest request, CancellationToken cancellationToken = default);

    IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, CancellationToken cancellationToken = default);
    Task ConfirmAsync(string id, CancellationToken cancellationToken = default);
}

public sealed record SettingsRequest(string Id, string Group, int Revision, SettingEdit[] Edits, string? Reason = null);
public sealed record UndoRequest(string Id, string Group, int Revision, int Earlier, string? Reason = null);
public sealed record SettingEdit(string Path, SettingEditKind Kind, string? Value = null);                // Value is JSON
public enum SettingEditKind { Set, Remove, Reset }

public sealed record SettingsGroup(string Name, string Service, string Description, string Risk, bool IsLive, int Count);
public sealed record SettingMatch(string Group, string Path, string Description);

public sealed record SettingsState(string Group, int Revision, SettingValue[] Values, SettingProblem[] Problems, SettingsTrial? Trial = null, string? Notice = null);
public sealed record SettingValue(string Path, string Value, string Source);
public sealed record SettingProblem(string Path, string Text);
public sealed record SettingsTrial(string By, string? For, string? Reason, int SecondsLeft);

public sealed record SettingsChange(SettingsResult Result, string Step, bool NeedsConfirmation = false, int? SecondsLeft = null, int? Revision = null, string? Error = null, string? Notice = null);
public enum SettingsResult { Running, Saved, Undone }
public sealed record SettingsRevision(int Revision, DateTimeOffset Time, string By, string? For, string? Reason, string[] Changed);
```

- **`Set`** gives a value or an entry. **`Remove`** says that an entry is not there, also when the image has it. **`Reset`** takes the value of this machine away, so that the image or the default counts again.
- **An answer without a problem means that the change has begun.** Everything else comes with `WatchChangeAsync`.
- **The client chooses the id**: 128 random bits as 32 hexadecimal digits. The same request with the same id is the same change, so a client can send it again after a lost answer. The id is all that `WatchChangeAsync` and `ConfirmAsync` need. So nobody else sees it: `SettingsTrial` and the log do not have it.
- **`ChangeAsync` and `UndoAsync` have no `[Idempotent]`**, although a second call does no harm. `melody call` takes such a method for one that only reads.
- `SettingsErrorCodes` has `Busy`, `OldRevision`, `NeedsPerson`, `Hidden` and `Undone`. The table of cases below says when.
- **A PC gets in only on a development image**, over `melody.devlink`. On a release image, the settings page of phase 6 is the first one that calls this contract.

### How a change runs

```mermaid
sequenceDiagram
    participant PC as PC or page
    participant S as System
    participant N as melody.network
    participant D as Disk
    PC->>S: ChangeAsync(id, revision 12, edits)
    S->>S: gate, revision, schema
    S->>N: CheckSettingsAsync(new values)
    N-->>S: no problem
    S-->>PC: no problem
    Note over S,N: 200 ms for the answer
    S->>N: starts it again, with the new values from memory
    N-->>S: ready within 10 s, and no failure for 3 s
    PC->>S: WatchChangeAsync(id), over a new connection
    S-->>PC: needs a confirmation
    PC->>S: ConfirmAsync(id), within 60 s
    S->>D: revision 13
    S-->>PC: saved
    opt Not ready, a failure, or no confirmation
        S->>N: starts it again with revision 12
        S-->>PC: undone, and why
    end
```

The risk in the record decides what a change needs:

| Risk | A change |
| :--- | :--- |
| `None` | Is saved when the service is ready and has not failed for 3 seconds |
| `LosesConnection` | Also needs `ConfirmAsync` within 60 seconds after ready. The PC sends it by itself, over a new connection. |
| `LosesScreen` | The same, but a person who sees the screen confirms |
| `WeakensSecurity` | Is refused with `NeedsPerson`. No setting has this risk yet, and the first one brings the way to ask. |

For `melody.network` and `melody.devlink`, `None` counts as `LosesConnection`. A deployment has the [same list](../../src/XenoAtom.Melody.System/Services/DeploymentManager.cs#L48).

| Case | What System does |
| :--- | :--- |
| Another change, a deployment or an installation runs | `Busy`, and what runs |
| `Revision` is not the one of now | `OldRevision`. The client reads the values again. |
| A path or a value is not possible, or `Check` refuses | The answer has the problems, and nothing starts again |
| A value would not count, because the command line has another one | `Hidden` when the risk needs a trial. Otherwise it is saved, with a notice. |
| The service gets the same values as before | Saved, without a restart |
| The service is stopped, waits for a condition, or is not in the target | Only the schema is checked. Saved, with the notice that nobody has tried it. |
| It is not ready in time, or it fails or is stopped before the end of the trial | It goes back. A service that somebody has stopped stays stopped. |
| `ConfirmAsync` comes before the service is ready | `WrongState`: the connection can still be the old one |
| `ConfirmAsync` comes after System has gone back | `Undone`, with the reason |
| The file cannot be written | It goes back, with the reason |
| System or the machine ends during the trial | Nothing was saved, so the next start has the old values |
| **Rescue and setup mode** | They use only the image and the command line. A change is saved without a trial, for the next normal start. It is refused when `/melody` is only in memory. |

**At each start of a service**, System merges the layers and leaves out what the schema does not allow. Then it asks the new process with `CheckSettingsAsync`, before `StartAsync`. It leaves out what the answer names, a property or a whole entry, so that the layer below counts. Then it asks again, three times at most. After that, the group has only its defaults. What was left out stays in the file, and is a problem in `SettingsState`.

- An exception in `Check` is a problem of the whole group. No answer within 5 seconds is a failed start.
- During a trial, each problem ends the trial.

### Files

```text
/melody/state/settings/melody.network/main.json               the group melody.network
/melody/state/settings/melody.network/wifi.json               the group melody.network.wifi
/melody/state/settings/melody.network/earlier/main.12.json    the last ten revisions of each group
/melody/state/secrets/melody.network/wifi.json                its passwords (phase 5)
```

```json
{
  "format": 1, "revision": 13, "time": "2026-12-24T09:12:00Z",
  "by": "melody.devlink", "for": "lab-pc", "reason": "Static address for the test rack",
  "values": {
    "nameServers": ["192.168.1.1"],
    "cards": { "52:54:00:12:34:56": { "address": "192.168.1.50/24", "gateway": "192.168.1.1" } }
  }
}
```

- A file has only what this machine sets. Only root can read it: names of Wi-Fi networks tell where somebody lives.
- **Saving has three steps:** copy the current file to `earlier`, write the new one with `SecureDirectory.WriteAtomically`, delete what is older than ten revisions. The second step decides. When it reports an error, System reads the file again: with the new revision in it, the change is saved.
- A revision is one more than the highest number in all files of the group. So no number comes twice.
- A damaged file is renamed to `.bad`. The last earlier revision that can be read counts, and `SettingsState` has the problem.
- **Both copies of the system use these files.** What one does not know, it leaves in them. There are no migrations. A new format gets a new folder, `settings.2`, so no copy finds a file that it cannot read.

### Limits

| What | Limit | Why |
| :--- | :--- | :--- |
| Schema of a group | 32 KiB | `DescribeAsync` answers with one message of at most 64 KiB |
| `service.json` | 128 KiB, today 32 | It contains the schemas |
| `SettingsState` of a group, and all groups of a service together in `StartInfo` | 48 KiB as JSON | The same messages. System measures both before a change begins. |
| Edits of one change, results of a search | 64, 20 | |
| `Reason` | One line of 200 characters | It is in the log and in the history |
| Changes that System remembers | The last 20 since its start | As many as deployments |

## Phase 1: rights of their own

This phase is small and closes a hole of today: the dashboard has `melody.services/control` to start the demo, so it could change the address of the machine. It is the task `pw3f`.

- [ ] 1.1 **Two permissions.** In [IServices](../../src/XenoAtom.Melody.Contracts/Services/IServices.cs#L76), `ListSettingsAsync` needs `read-settings` (`Sensitive`), and `ChangeSettingAsync` needs `change-settings` (`Restricted`). Add both to [SystemContracts.All](../../src/XenoAtom.Melody/Services/Image/BootPlan.cs#L157). The grants of the image stay as they are.
- [ ] 1.2 **A test that both lists agree.** In `XenoAtom.Melody.System.Tests`: the permissions in `SystemContracts` are those of the attributes on the interfaces. Without an entry there, nobody could get the permission.
- [ ] 1.3 **No value in the log.** [ServiceSettings](../../src/XenoAtom.Melody.System/Services/ServiceSettings.cs#L128) logs who has changed which setting.
- [ ] 1.4 **Tests and docs.** `ConnectionBrokerTests`: a client with `control` alone is refused for both methods. Change the table of methods in `02-service-manager.md`, and `04-capabilities-and-security.md`.

**Done when** the dashboard can neither read nor change a setting, and `melody services set` still works from the PC.

## Phase 2: typed records

Steps 2.4 to 2.8 belong together: the machine runs again after 2.8. Do them on one branch, one commit for each step.

- [ ] 2.1 **Schemas in `XenoAtom.JsonRpc`**, in its own repository, as version 1.3. The library does not learn a name of Melody.
  - `JsonRpcSchemaAttribute(string name)` with `Json`, for a record. Melody derives `[MelodySettings]` from it, as `[MelodyContract]` from `[JsonRpcContract]`.
  - `JsonRpcSchemaKeywordAttribute(string keyword)` on an attribute class, or on a parameter or a property of an attribute: its value becomes this keyword. So `[TextFormat]` of Melody becomes `x-format`.
  - `[MaxCount]`, because `[MaxLength]` of .NET is a warning (`IL2026`) in each project with `IsAotCompatible`. `[Range]` and `[StringLength]` are not.
  - The generator reads the types as for a contract. A new `SchemaWriter` writes draft 7, with all types in place instead of `$ref`. The file is `<name>.schema.json`, over `[assembly: JsonRpcGeneratedFile]`.
  - New errors from `JRPC012` on: no description, an initial value that is not a constant, a `required` property in the outer record, a type that is not possible, more than six levels, more than 32 KiB.
  - `SchemaComparer` beside `ContractComparer`, with the rules below. [The targets](../../../XenoAtom.JsonRpc/src/XenoAtom.JsonRpc/buildTransitive/XenoAtom.JsonRpc.targets) take `*.schema.json` in each place that has `*.openrpc.json`.
  - Its docs: `contract-files.md`, and a new part in `contracts.md`.

  | Change of a published group | Result |
  | :--- | :--- |
  | A setting or a choice is gone or has another name. Another type or format. A smaller range. A new `required` property. | `JRPC101`. A new meaning gets a new name. |
  | A new setting or choice, a wider range, another default, another risk | `JRPC102`: "write it again with `-p:UpdateContracts=true`". It names each change. |
  | Only a description | Nothing |

- [ ] 2.2 **What an author uses**, in `XenoAtom.Melody.Services/Settings/`: `MelodySettingsAttribute`, `SettingRisk`, `TextFormat` with its two attributes, `ICheckSettings`, `SettingProblems`.
- [ ] 2.3 **What System, the builder and the PC share**, in `XenoAtom.Melody/Services/Settings/`. None of it knows Linux, a file or the clock.

  | Class | Does |
  | :--- | :--- |
  | `SettingsSchema` | Reads the schema of a group, and finds the part for a path |
  | `SettingPath`, `SettingText` | Read and write paths and texts of a person |
  | `TextFormats` | One strict check for each format, with a message for a person. It replaces the parsers in `NetworkSettings` and `TimeService`. A format that it does not know is not checked. |
  | `SettingsChecker` | Compares values with the schema, and gives a problem with its path for each mistake |
  | `SettingsLayers` | Merges the layers, applies edits, and gives the values with their source and the JSON for the service |

- [ ] 2.4 **Generator and SDK.**
  - [ServiceParser](../../src/XenoAtom.Melody.Services.Generators/ServiceParser.cs#L109) accepts a record with `[MelodySettings]` as a parameter of the constructor. The generated `MelodyServiceInfo` has the group, its type for JSON and its `Check`. New errors: `MEL009` for the name of a group that does not belong to the service, and `MEL010` for the same group twice.
  - [ManifestReader](../../src/XenoAtom.Melody.Sdk/ManifestReader.cs#L165) finds the record among the parameters, and its schema as it finds the description of a contract. `settings` in `service.json` becomes an object: the schema of each group by its name. Raise [MaxManifestLength](../../src/XenoAtom.Melody.System/Services/DeploymentCheck.cs#L25). A longer file is `MEL106`.
  - `TestMachineOptions.Settings` takes records, and `TestMachine` also checks that the defaults pass `Check`.
  - Delete `[UseSetting]`, `GetSetting`, `SettingDefinition` and `UsedSetting`.
- [ ] 2.5 **Image and kernel.** `SettingAttribute` and `BootSetting` have a group, a path and a text. [BootPlanBuilder](../../src/XenoAtom.Melody/Services/Image/BootPlanBuilder.cs#L100) turns the text into JSON and checks it (`PLAN008`). `ServiceEntry.Settings` has the values of the image as JSON. Two groups with the same name are a mistake in a plan.
- [ ] 2.6 **System.** `SettingsStore` has the [files](#files), and `SettingsManager` replaces `ServiceSettings`. `StartInfo.Settings` has one JSON text for each group. `IMelodyProcess` gets the method below. [StartProcessAsync](../../src/XenoAtom.Melody.System/Services/ServiceManager.Processes.cs#L178) calls it before `StartAsync`. When the data of a removed package is deleted, its settings go too ([DeleteState](../../src/XenoAtom.Melody.System/Services/LinuxPackagesMachine.cs#L136)).

  ```csharp
  /// <summary>Runs <see cref="ICheckSettings.Check"/> for a group, before or after the start of the service.</summary>
  [Deadline(5)]
  Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken);
  ```

  Until phase 3, `ChangeSettingAsync` takes a group, a path and a text, and saves first, as today. When `/melody/state/settings` does not exist, System reads the old `settings.json` once. It takes a value whose name and text fit the new schema, such as `servers`, and names the others in a warning. The old file stays for the other copy.
- [ ] 2.7 **The settings of today:**

  | Service | Today | Then |
  | :--- | :--- | :--- |
  | `melody.network` | `address`, `gateway`, `dns` | `NameServers`, and `Cards` by hardware address. [UpdateCards](../../src/XenoAtom.Melody.NetworkService/NetworkService.cs#L137) looks a card up instead of taking the first one. |
  | `melody.time` | `servers` | `string[] Servers`, `[MaxCount(8), TextFormat(TextFormat.HostAndPort)]`, risk `None` |
  | `melody.display` | `way=copy` | `bool UseGpu = true`, risk `LosesScreen` |
  | `melody.update` | `strict`, `test-stop` | No settings. They become the kernel parameters `melody.strict=1` and `melody.test_crash=package-<step>`. System passes them on with two new members of [PackagesInfo](../../src/XenoAtom.Melody.Contracts/Update/IPackages.cs#L130). |

  - `melody.network` already removes each other IPv4 address before it is ready. Keep this, and test it. The trial depends on it: with the old address, a wrong change would look right.
  - A person needs the hardware address of a card for `melody.set` too. The [report of the machine](../../src/XenoAtom.Melody.System/Services/MachineReport.cs#L154) has it, also when no PC gets in.
- [ ] 2.8 **Tests that use settings:** `NetworkTests`, `PackageTests` and `BootTests` in QEMU, `RuntimeTests`, `GeneratorTests`, `ManifestReaderTests`, `BootPlanBuilderTests`, `ImageDeclarationReaderTests`. The sample `Clock` gets a small group, for the guide.
- [ ] 2.9 **Publish the three groups** with `-p:UpdateContracts=true`, and commit the files in `contracts/`. From now on, machines have values for them.
- [ ] 2.10 **Docs.** Settings in `01-writing-a-service.md` and `02-service-manager.md`, the tables in `03-network-and-time.md`, `05-packages-and-updates.md` and `06-display-and-input.md`, the kernel parameters in `02-boot-and-self-hosting.md`. The guide calls an example contract `ISettings`. Give it another name.

| Test without a machine | What it must see |
| :--- | :--- |
| Generator and comparer | The schema of a record with each type and each attribute. Each error. Each row of the table in 2.1. |
| `SettingsCheckerTests`, `SettingTextTests` | Each keyword at and beyond its limit. Unknown names. Texts to JSON and back, also with a culture that writes `4,5`. |
| `SettingsLayersTests` | The table of the page: a list and an entry come from one layer, `null` removes, a set default stays |
| `SettingsStoreTests` | An error at each step of saving. A damaged file. Members that nobody knows are still there. No number twice. |
| `ServiceManagerTests` | A stored value that `Check` refuses is left out and reported, and the service is ready |

**Done when** the build stops at a setting without a description and at a published one with another type, and the network tests pass in QEMU with the new names.

## Phase 3: safe changes

- [ ] 3.1 **Share the trial.** Move [StartOnceAsync, StopAsync](../../src/XenoAtom.Melody.System/Services/DeploymentManager.Services.cs#L101), `WaitAsync` and their times from `DeploymentManager` to a new `ServiceTrial`. Move `Busy` to a new `ChangeGate`, which deployments, `PackagesService` and settings share. [CheckDoors](../../src/XenoAtom.Melody.System/Services/DeploymentManager.Services.cs#L198) also waits while a change of settings has the gate. Nothing else changes, so the existing tests pass as they are. This is a commit of its own.
- [ ] 3.2 **The contract, and reading.** `ISettings` with its types, `SettingsErrorCodes`, `melody.settings` in `SystemContracts.All`, and `SettingsService` in System. `CheckAsync` does everything that `ChangeAsync` does before it answers.
- [ ] 3.3 **The change**, as in [How a change runs](#how-a-change-runs), in `SettingsManager`. While it runs, [LinuxServiceLauncher](../../src/XenoAtom.Melody.System/Services/LinuxServiceLauncher.cs) gets the new values from it. The first failure during the trial goes back at once: after several failures, System would end because of a required service. All times come from the clock of the manager, which does not jump.
- [ ] 3.4 **History and undo.** `GetHistoryAsync` reads the current and the earlier files. `UndoAsync` brings the whole earlier revision back, with the same trial, as a new revision.
- [ ] 3.5 **The name of the PC.** `IMelodySystem.OpenAsync` gets an optional text: for whom the client opens the contract. System accepts it only from a client with all contracts, which is `melody.devlink`. [OpenContractAsync](../../src/XenoAtom.Melody.DevlinkService/DevlinkServer.cs#L208) passes the name of the paired PC. `ServiceCaller` has it, and `SettingsRevision.For` shows it.
- [ ] 3.6 **The library on the PC**, in `MelodyDevice.Settings.cs`.
  - It shares with [FollowAsync and ConfirmAsync](../../src/XenoAtom.Melody.Remote/MelodyDevice.Deploy.cs#L161) of the deployments how to follow something over a lost connection, and how to confirm over a new one. [DeviceSearch](../../src/XenoAtom.Melody.Remote/DeviceSearch.cs) already finds a machine that has another address now.
  - The result names the address that has answered, because the PC can also come back over IPv6 when the new IPv4 address is wrong.
  - When System does not know the id any more, it has started again. The library then reads the revision, and says what counts now.
- [ ] 3.7 **The command**, in place of `melody services settings` and `melody services set`:

  ```text
  melody settings                                     all groups, and what this machine sets
  melody settings get <group>                         each value, its source, problems, a trial that runs
  melody settings set <group> <path>=<text> …         one change with several values, --reason "…"
  melody settings remove <group> <path> …             an entry is not there, also when the image has it
  melody settings reset <group> <path> …              back to the image or the default
  melody settings history <group>
  melody settings undo <group> [<revision>]           without a number, the one before
  melody settings confirm <id>                        for a person who sees the screen
  ```

  With `LosesScreen`, `set` asks the person at the terminal: "Do you see the screen? Keep the change?" Without a terminal, it does not begin.
- [ ] 3.8 **The MCP tools** `settings_search`, `settings_get`, `settings_change` and `settings_undo`, in place of `service_settings` and `service_set`.
  - `settings_get` gives the schema with the values. `settings_change` confirms `LosesConnection` itself.
  - For `LosesScreen`, it asks the person through the client (`ElicitAsync`). When the client cannot ask, the answer has the command `melody settings confirm <id>`.
  - All answers have the note of [GetNote](../../src/XenoAtom.Melody.Tool/Mcp/MelodyMcpTools.cs#L397), because strangers have written descriptions and names.
  - Add the commands to the table in `McpText`.
- [ ] 3.9 **Remove** both methods of `IServices`, their permissions of phase 1, `ServiceSetting`, and the old commands and tools.
- [ ] 3.10 **Docs.** A new `doc/02-services/09-settings.md`: groups, layers, trial, risks, files, rescue mode. The other documents keep what is special to them, and link to it. Also `04-from-the-pc.md`, `06-build-qemu-and-mcp.md` and the table of kernel parameters.

**Without a machine**, with the fake launcher and `ManualTime` of the service manager: one test for each row of the two tables in [How a change runs](#how-a-change-runs). Also:

- The answer gets lost, and the same request comes again: one change. The same id with other edits: refused.
- A deployment during a trial, and a trial during a deployment: `Busy`.
- A confirmation after 61 seconds: `Undone`. The clock of the machine jumps by a day: still 60 seconds.
- The service with the old values does not start either: the result says both reasons.
- Client B, with `read` and `change`, sees the trial of client A but not its id.

| Test in QEMU (`SettingsTests`) | What it must see |
| :--- | :--- |
| `A_new_address_is_confirmed_and_stays` | The PC reaches the machine at the new address, confirms, and finds it there after a restart. The kernel has no other address. |
| `A_change_without_a_cable_goes_back` | `SetCableAsync(false)` during the trial. After it, the cable is back, and so are the old address in the kernel and the old name servers in `resolv.conf`. |
| `A_power_cut_during_the_trial_loses_only_the_change` | Reset before the confirmation: revision 12 counts |
| `A_service_that_fails_gets_its_old_values` | `test.probe` ends with a value that `Check` allows. The result has the reason, and the old process state is back. |
| `The_rescue_mode_ignores_the_settings_of_the_machine` | With a wrong address in the file, the rescue mode uses DHCP. `reset` there, and the normal system is reachable. |
| `The_tool_changes_undoes_and_shows_the_history` | The commands of 3.7, and `lab-pc` in the history |

**Done when** somebody pulls the cable before the confirmation, and the machine comes back with the old values, without help.

## Phase 4: the machine itself

- [ ] 4.1 **The group `melody.machine`** belongs to System: `Name` and `TimeZone`, risk `None`. System has no process to start again, so it applies them itself. For the name, the first of these counts: `melody.name=` of the kernel, the setting, the name in the pairing, `melody`. Each process gets the time zone as `TZ` at its start, and may read `/usr/share/zoneinfo`.
- [ ] 4.2 **`IMachine`** (`melody.machine`, without a permission) gives both values to each service and app, also after a change. `melody.devlink` shows this name, and the dashboard the local time.
- [ ] 4.3 **Export and apply.** `melody settings export [<group> …]` writes what this machine sets, as JSON. `melody settings apply <file>` gives each group in the file exactly these values, and leaves the others alone. `--dry-run` shows what would change. It is one change for each group, and those that can cut the connection come last. `melody settings edit <group>` opens the same JSON in an editor.
- [ ] 4.4 **All settings on one page.** The builder writes `doc/02-services/10-all-settings.md` from the `service.json` files of the image: path, type, limits, default, risk, description. A test compares, and its message has the command that writes the page again.
- [ ] 4.5 **`melody setup` takes the settings along.** [SystemInstaller](../../src/XenoAtom.Melody/Storage/SystemInstaller.cs#L173) writes an export beside the pairing, on the first partition of the new disk. The first start moves it to `/melody` and erases it, as `PairingImport` does with the pairing.
- [ ] 4.6 **Tests and docs.** In QEMU: change name and zone, install on a second disk, start from it. `05-packages-and-updates.md` says today that the settings stay on the stick.

**Done when**, after `melody setup`, the machine still has the settings that it had on the stick.

## Phase 5: passwords, and changes by the service

- [ ] 5.1 **`Secret`**, a type for a property of a record. `ToString()` gives `(secret)`, and only `Reveal()` gives the text. The schema has `x-secret`.
- [ ] 5.2 **Two files.** The file of the group has `{ "$secret": 14 }`, and the file in `secrets` the text for each number. Write the secrets first. The file of the group decides, and then the texts that nobody refers to are deleted. So **an earlier revision has no password**: an undo that needs one says so, and a person types it again.
- [ ] 5.3 **In, and never out.** `SettingEdit` gets a member `Secret` of this type, and System refuses a password in `Value`. Answers, history and export only say that it is set. `melody settings set` asks for it without showing it. `contract_call` and `settings_change` refuse it, and give the command for a person.
- [ ] 5.4 **`[BelongsTo(nameof(Ssid))]`.** When the value that a secret belongs to changes without a new secret, System drops the secret.
- [ ] 5.5 **A service changes its own settings:** `await context.SaveSettingsAsync(settings with { … }, changeId)`. This calls `IMelodySystem`, so a service only reaches its own groups. The service already works with the values, so the trial begins without a restart. Without a confirmation, System starts the service again with the old values. The caller of the service gives the id, and confirms it with `melody.settings`.
- [ ] 5.6 **Installation.** The export of 4.5 also has the passwords. It is as well protected as the pairing beside it, which has the key of the machine.
- [ ] 5.7 **Tests and docs.** `test.probe` gets a group with a password. The test in QEMU sets a unique text, and then looks for it in the log, the crash reports, the history, the export, all answers and all files except the one in `secrets`. The docs say that whoever takes the disk can read it, until Melody can encrypt its disk.

**Done when** a password is in its file and in its service, and nowhere else. Then Wi-Fi gets a plan of its own.

## Phase 6: live changes, and the settings page

- [ ] 6.1 **`IsLive = true`** on a group, and `IAsyncEnumerable<T> WatchSettings<T>()` in `ServiceContext`. The constructor gets the first values, and the stream each later one. When the loop of the service asks for the next value, it has applied the last one. If this takes more than 10 seconds or fails, the service gets the old values, and is started again if that fails too. The trial is the same as for a restart.
- [ ] 6.2 **`melody.display` applies `UseGpu` live**, so that no window closes.
- [ ] 6.3 **The settings page** is an app, `XenoAtom.Melody.SettingsApp`, with `melody.settings/read` and `/change`. The dashboard starts it and gets none of these rights. The page is made from the schemas: switches, choices, numbers and texts can be changed. Entries of a dictionary are shown, and are changed from the PC, until there is a UI toolkit. "Keep these settings?" has a countdown, and is the confirmation for both risks: an app on the machine always reaches System, so only the person can say whether the network works.
- [ ] 6.4 **Tests and docs.** In QEMU: change `useGpu` on the page, with the keys of the test. Keep it once, and let the time run out once.

**Done when** a setting of the display changes, and all windows stay open.

## Parts for sub-sessions

| Part | Steps | Files | Needs |
| :--- | :--- | :--- | :--- |
| Rights | 1 | `IServices.cs`, `BootPlan.cs`, `ServiceSettings.cs` | |
| Schemas | 2.1 | The repository `XenoAtom.JsonRpc` | |
| Library | 2.3 | `XenoAtom.Melody/Services/Settings` and its tests | The keywords of 2.1 |
| Store | 2.6, only `SettingsStore` | `XenoAtom.Melody.System/Services/Settings` and its tests | |
| Shared trial | 3.1 | `DeploymentManager*.cs`, `PackagesService.cs` | |
| PC side | 3.6 to 3.8 | `XenoAtom.Melody.Remote`, `XenoAtom.Melody.Tool` | The contract of 3.2 |

The session that owns the plan does the rest, defines the contracts first, merges the parts and runs the tests in QEMU. Do phases 5 and 6 one after the other, because both change `IMelodyProcess` and the trial.

## Decisions

The first four were open questions of the study. They are taken as it recommends. Another choice is cheap before phase 3.

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Narrow rights, such as "may only choose the time zone" | In the contract of the service, not in `melody.settings` | System never has to know what a network is. The SDK finds permissions from the methods that are called, so a general setter cannot have narrow ones. |
| May an agent change settings? | Yes, with the trial and the undo | The paired PC can replace System today, so a stricter rule for settings would protect nothing |
| Reading | Needs a permission. Names and descriptions do not. | Values tell where somebody lives |
| Passwords before the disk is encrypted | Are saved | A machine with only Wi-Fi would not come back after a power cut |
| Storage | JSON files, one for each group | A damaged file costs one group its last change. System needs no native library. |
| Where the schema is | Inside `service.json` | It goes with the image, a package and a deployment without a new kind of file. System has it before the service runs. |
| `Check` | On the record, in the process of the service | A unit test needs no machine, and System runs no code of a package |
| Versions of a group | None. The published file has to be the same as the schema. | Nobody asks for a version, and a review sees each change |
| Default way to apply a change | Restart of the service | It needs no code in the service, and is the way that each boot tests |
| A change that fails | Always goes back | Today it stays saved and waits for the next start |

**Different from the study**, because the code or the review of the page showed a simpler way: the name and the risk are on the record, and the constructor takes it, so there is no `[UseSettings]`. The risk "loses access" is two, because only a person can say that the screen is right. A change is followed by its id, which others do not see. Settings have no minor version. Wi-Fi has its own plan.

## Risks

- **System grows, and everything depends on it.** The parts that read files and values are plain C# without Linux. They are tested with damaged input.
- **An undo brings values back, not effects.** So the tests in QEMU look at the addresses of the kernel and at `resolv.conf`, not at the revision.
- **The settings become a registry.** A service could put its state there. Each setting is a line in a published file, so a review sees it.
- **A clock that is wrong** gives wrong times in the history. The order comes from the revisions.
- **Names in the code win over names in this plan.** The session that finishes a phase corrects the next ones.

## Out of scope

- Wi-Fi itself, language and keyboard: they come with the first service that needs them.
- Settings of apps and of users, and values that an administrator locks.
- Encryption of the disk, and a question that System shows on the screen by itself.
- A file with settings that a PC writes on the stick for the first start. `melody.set` and the image can do it today.
