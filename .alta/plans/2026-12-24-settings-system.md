---
title: "Settings: declared once, tried before they are saved"
status: in-progress
created: 2026-12-24
summary: A service declares its settings as one C# record. The build describes and checks them, System tries a change before it saves it, and pages, commands and agents use the same contract. Seven phases, each useful alone.
---

# Settings: declared once, tried before they are saved

Today a setting is a text, and each service parses its own. System saves a new value before the service has tried it, so a wrong address stays, also after a restart. Before phase 1, the right to start a service by hand also let a program change every setting.

After this plan, a service declares each group of settings as one C# record. The build checks and describes it. System tries a change from memory and saves it only when the service works with it. A program without the right to change settings, such as an agent, can ask for a change, and a person allows it. Permission to try a change and confirmation that it works are two different things.

**Read first:** the page [A settings system for Melody](../../artifacts/settings-system/index.html), which has the reasons and the pictures, and the [rules for every plan](2026-12-22-services-00-overview.md#rules-for-every-plan). They count here too: proof in QEMU, the names of projects, async contracts, one worktree for each phase.

```mermaid
flowchart LR
    R["Record in C#"] -->|"generator"| J["JSON Schema"]
    J <-->|"compared"| P["contracts/*.schema.json<br/>in the repository"]
    J -->|"SDK"| M["service.json"]
    M -->|"image, package"| S["<b>System</b><br/>melody.settings"]
    A["Agent"] -->|"propose"| S
    S -->|"what would change"| C["melody or settings page"]
    C -->|"allow or refuse,<br/>change, confirm, undo"| S
    S -->|"values, at the start"| V["Service<br/>gets the record"]
    S -->|"after the trial"| F[("small JSON files")]
```

## The phases

| Phase | Result | Needs |
| :--- | :--- | :--- |
| [1. Rights of their own](#phase-1-rights-of-their-own) | The right to start a service no longer includes settings | |
| [2. Typed records](#phase-2-typed-records) | Records, schemas, checks of the build, new files. The settings of today use them. | 1 and `XenoAtom.JsonRpc` 1.3 before merge |
| [3. Safe changes](#phase-3-safe-changes) | `melody.settings` with proposals, trial, history and undo. **This is the first goal.** | 1, 2 |
| [4. The machine itself](#phase-4-the-machine-itself) | Name, time zone, export, one page with all settings | 3 |
| [5. Passwords](#phase-5-passwords-and-changes-by-the-service) | Secrets, and changes by the service itself. Wi-Fi can begin. | 3 |
| [6. Live changes](#phase-6-live-changes-and-the-settings-page) | A change without a restart, and the settings page | 3 |
| [7. Replaced settings](#phase-7-replaced-settings) | The service can use an old value under a new name or type | 7.1 with 2.1 before `XenoAtom.JsonRpc` 1.3, the rest after 3 |

Each phase leaves a working machine. **Steps 7.2 to 7.6 follow phase 3** so the export and the pages can use the result. Phases 4, 5 and 6 are then independent except that step 5.6 needs 4.5.

## The design

### A group is a record

A **group** is what is checked, tried and undone together. Here is the group of the network service:

```csharp
/// <summary>How the machine reaches its networks.</summary>
[MelodySettings("melody.network", SettingRisk.LosesConnection, Json = typeof(NetworkSettingsJson))]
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
        foreach (var (card, entry) in Cards)
            if (entry.HasWrongGateway()) problems.Add("Not a usable router.", "cards", card, "gateway");
    }
}

/// <summary>The fixed address of a card.</summary>
internal sealed record FixedAddress
{
    /// <summary>The address with the length of its prefix, such as 192.168.1.50/24.</summary>
    [TextFormat(TextFormat.IPv4Prefix)]
    public required string Address { get; init; }

    /// <summary>The IPv4 router for this card, if it has one.</summary>
    [TextFormat(TextFormat.IPv4Address)]
    public string? Gateway { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NetworkSettings))]
internal sealed partial class NetworkSettingsJson : JsonSerializerContext;

// Keep the service attributes except [UseSetting]. Inject the record:
internal sealed class NetworkService(NetworkSettings settings, ServiceContext context, TimeProvider time) : INetwork, IServiceStart { … }
```

- **The initial value of a property is its default.** It can be a constant, `null` where allowed, or an empty collection (`[]`). No property of the group is `required`, because the service must start without any setting. A property of an entry can be.
- **Types:** `bool`, numbers, strings, enums, arrays of simple values and `Dictionary<string, T>` of records. A list of objects is a dictionary whose key keeps its meaning. Allow six levels at most and no recursion.
- **`Check` says what the types cannot say.** It runs in the service process and uses no file, network or clock. Here `HasWrongGateway` uses [IsGateway](../../src/XenoAtom.Melody.NetworkService/DhcpLease.cs#L95), which allows a router outside the subnet.
- **The name** is the service id, or this id and one more word: `melody.network.wifi`. It must pass `ServiceName.IsValid`. Reserve `main` for the group named after the service itself, so no two groups share a file.
- **The records and enums belong to the service project.** The generator needs their source to see comments and initial values.

| In C# | In the schema |
| :--- | :--- |
| `[MelodySettings(name, risk)]`, `IsLive` | `title`, `x-risk`, `x-live` |
| Summary of the record, a property, a value of an enum | `description`, `x-enum-descriptions` |
| Numeric `[Range]`, `[StringLength]`, `[MaxCount]` | `minimum`, `maximum`, `minLength`, `maxLength`, `maxItems`, `maxProperties` |
| `[TextFormat]`, `[KeyFormat]` | `x-format`, `x-key-format` |

An enum is written by name, as in `"x-risk": "LosesConnection"`. The formats are `IPAddress`, `IPv4Address`, `IPv4Prefix`, `HostAndPort`, `HardwareAddress`, `MachineName` and `TimeZone`. Each has one spelling in storage, such as lower case for a hardware address.

### Paths and texts

| | Form | Example |
| :--- | :--- | :--- |
| Path | Names as in JSON, with `/` between them. In a key, `~1` is a `/`, and `~0` a `~`. | `cards/52:54:00:12:34:56/address` |
| Key | 1 to 64 characters. No control characters, no `=`. | `52:54:00:12:34:56` |
| Text of a person | The schema decides the type. A list uses commas. Empty text means an empty list. An IPv6 server can start with `[`, so the command takes JSON only with `--json`. | `servers=[fd00::1]:123` |
| Image | `[assembly: Setting(group, path, text)]` | `Setting("melody.time", "servers", "time.example.com")` |
| Kernel | `melody.set=<group>:<path>=<text>` | `melody.set=melody.time:servers=10.0.2.2:1123` |

### Four layers

The last one that has a value wins: `default` (the record), `image`, `machine` (the file), `command-line`.

- A simple value and a list come from one layer as a whole. **So does an entry of a dictionary:** the gateway of the image never meets an address of the machine.
- `null` in a dictionary in the machine file removes an entry. An empty dictionary names the setting in that layer but contributes no entries.
- A value that somebody has set stays set, also when it is equal to the default.
- The service gets only the values it understands. Its record supplies the missing defaults.

### The contract

System provides this contract in `XenoAtom.Melody.Contracts/Settings/ISettings.cs`:

```csharp
[MelodyContract("melody.settings", 1, Json = typeof(SettingsJson))]
public interface ISettings
{
    [Idempotent] Task<SettingsGroup[]> ListAsync(string? after, CancellationToken ct);
    [Idempotent] Task<string> DescribeAsync(string group, CancellationToken ct); // JSON Schema
    [Idempotent] Task<SettingMatch[]> SearchAsync(string words, CancellationToken ct);

    [Idempotent, RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<SettingsState> WatchAsync(string group, CancellationToken ct);
    [RequiresPermission("read", PermissionLevel.Sensitive)] // a repeated stream would give the first items twice
    IAsyncEnumerable<SettingsRevision> GetHistoryAsync(string group, CancellationToken ct);
    [Idempotent, RequiresPermission("read", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken ct);

    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> ChangeAsync(SettingsRequest request, CancellationToken ct);
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> UndoAsync(UndoRequest request, CancellationToken ct);

    [RequiresPermission("propose", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> ProposeAsync(SettingsRequest request, CancellationToken ct);
    [RequiresPermission("propose", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> ProposeUndoAsync(UndoRequest request, CancellationToken ct);

    [Idempotent, RequiresPermission("change", PermissionLevel.Restricted)]
    IAsyncEnumerable<SettingsProposal[]> WatchProposalsAsync(CancellationToken ct);
    [Idempotent, RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingsQuestion> GetProposalAsync(int proposal, CancellationToken ct);
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> AllowAsync(int proposal, string view, string id, CancellationToken ct);
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task RefuseAsync(int proposal, string view, CancellationToken ct);

    [Idempotent] IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, CancellationToken ct);
    Task ConfirmAsync(string id, CancellationToken ct);
}

public sealed record SettingsRequest(string Id, string Group, string View, SettingEdit[] Edits, string? Reason = null);
public sealed record UndoRequest(string Id, string Group, string View, int Earlier, string? Reason = null);
public sealed record SettingEdit(string Path, SettingEditKind Kind, string? Value = null); // Value is JSON
public enum SettingEditKind { Set, Remove, Reset }

public sealed record SettingsGroup(string Name, string Service, string Description, string Risk, bool IsLive);
public sealed record SettingMatch(string Group, string Path, string Description);

public sealed record SettingsState(string Group, int Revision, string View, string Overrides, SettingValue[] Values, SettingProblem[] Problems, SettingsTrial? Trial = null, string? Notice = null);
public sealed record SettingValue(string Path, string Value, string Source);
public sealed record SettingsTrial(string By, string? For, string? Reason, int SecondsLeft);

public sealed record SettingsProposal(int Number, string By, string? For, string Group, string Risk);
public sealed record SettingsQuestion(SettingsProposal Proposal, string View, string? Reason, SettingDifference[] Changes);
public sealed record SettingDifference(string Path, string Description, string Action, SettingValue? Before, SettingValue? After, string? OverrideBefore, string? OverrideAfter);

public sealed record SettingsChange(string Result, string Step, bool NeedsConfirmation = false, int? SecondsLeft = null, int? Revision = null, int? Proposal = null, string? Error = null, string? Notice = null);
public sealed record SettingsRevision(int Revision, DateTimeOffset Time, string By, string? For, string? Reason, string[] Changed, string? AllowedBy = null);
```

- **`Set`** gives a value or a complete entry. To edit one member, System copies the current entry or starts an empty one. It applies the whole batch before checking it. It refuses overlapping paths and duplicate keys.
- **`Remove`** hides an entry even when the image has it. **`Reset`** removes this machine's value or entry, so the image or the default counts again.
- **List, describe and search** give only declarations, even when the service is stopped. For the next page of the list, pass the last name as `after`. An empty page ends the list.
- **A watch** gives the current state first, then the latest state after each change. `Overrides` shows what this machine sets or removes. `Values` shows what counts now and where it comes from.
- **`View`** names the revision under this System, plan, owner and layers. When any of them changes, or a trial begins, the client must read again. Even a failed trial consumes its view, so a late retry cannot start it again.
- **The client chooses the id** before sending a request: 128 random bits as 32 hexadecimal digits. System joins identical retries by the same caller before checking the view, even during validation. It refuses other uses of a remembered id.
- **An answer without problems means accepted, not saved.** `WatchChangeAsync` follows the id until the operation ends. For a direct change only the initiating client with both rights can watch and confirm with that id. System omits ids from group watches, history, errors and logs.
- Methods that change something have no `[Idempotent]`, even when retrying is safe. [melody call](../../src/XenoAtom.Melody.Remote/MelodyDevice.Contracts.cs#L102) takes that attribute to mean read-only. The history has none either, although it only reads: a stream is only repeated when each item is the whole state.

### How a program asks for permission

A client with `read` and `propose` can ask, not decide. A client with `read` and `change` can answer for a person or make an ordinary change directly. For these methods System checks `read` as well as the permission on the method, because even a refusal can reveal a value.

1. **Ask.** System checks the edits or undo as for a change. It keeps the exact request and its view in memory and answers at once. The request id lets the caller watch the proposal, never confirm it. While a person decides, no service restarts and no other work waits.
2. **Show.** `WatchProposalsAsync` gives short summaries so the whole list fits in one message. `GetProposalAsync` gives the question System made: who asks, the group and risk, and each affected path with its description and action. Show both overrides and effective values before and after. A reset can change the source without changing the value.
3. **Decide.** The person allows or refuses exactly what was shown. The client sends back the number and view, not edits. System uses each number only once per start. The view prevents a late answer from reaching another proposal after a restart.
4. **Try.** The first valid answer on the manager loop wins. Before allowing, System takes the change gate and checks both callers, expiry, view and request again. If the result would differ, the proposal expires. Otherwise the ordinary trial runs. The approver chooses a fresh id and alone can confirm with it. Both parties can follow the outcome with their own ids. History names both.

System takes identities from connections, not requests. A local program cannot answer its own question, even after restarting. For a PC the paired key counts, not the name or `melody.devlink`, which all PCs share. Two programs using the same paired key cannot answer for each other.

The client labels the reason as the requester's text. It shows package descriptions and values as data, never as commands or instructions. System can tell which program answered, not whether a person saw the question.

System keeps one open proposal per program or paired key, at most 16 in all. A busy gate leaves it open. It ends without a change on refusal, loss of a right, a stale view, restart of System or ten minutes of elapsed time.

### How a change runs

```mermaid
sequenceDiagram
    participant PC as PC or page
    participant S as System
    participant N as melody.network
    participant D as Disk
    PC->>S: ChangeAsync(id, view of revision 12, edits)
    S->>S: rights, gate, view, schema
    S->>N: CheckSettingsAsync(new values)
    N-->>S: no problem
    S-->>PC: accepted
    S->>N: restart with trial values from memory
    N-->>S: applied and ready
    PC->>S: WatchChangeAsync(id)
    S-->>PC: needs confirmation
    PC->>S: ConfirmAsync(id) over a new connection
    alt works and confirmed in time
        S->>D: save revision 13
        S-->>PC: saved
    else failure or timeout
        S->>N: reapply revision 12
        S-->>PC: undone, or why recovery failed
    end
```

The risk in the record decides what a change needs:

| Risk | A change |
| :--- | :--- |
| `None` | Is saved when the service is ready and has not failed for 3 seconds |
| `LosesConnection` | Also needs `ConfirmAsync` within 60 seconds after ready. The PC sends it by itself, over a new connection. |
| `LosesScreen` | The same, but a person who sees the screen confirms |
| `WeakensSecurity` | A direct change returns `NeedsPerson`. Only a proposal that a person allows can start the trial. No setting of today has this risk. |

System requires `LosesConnection` for `melody.network` and `melody.devlink`, the [same list as for deployments](../../src/XenoAtom.Melody.System/Services/DeploymentManager.cs#L48). It never drops a requirement for approval. Reset, undo and a change by the service itself follow the same rules.

| Case | What System does |
| :--- | :--- |
| Another change, a deployment or an installation runs | System returns `Busy` and says what runs. |
| The view has expired | The client gets `OldRevision` and reads the values again. |
| An edit is invalid or `Check` refuses | The answer names the problems and their paths. Nothing starts again. |
| The command line would hide an edit | System returns `Hidden` unless the risk is `None`. Then it checks the unmasked result too and warns that the change will count later. |
| Only the source changes | System saves the overrides without restarting the service. |
| The service is stopped or waiting | System refuses an effective change. Start the service first so it can try the new values. |
| The trial process is not ready in 10 s or ends before saving | System brings the old values back, even while waiting for confirmation. |
| `ConfirmAsync` comes early, late or twice | It returns `WrongState` before the 3 s watch ends. At expiry System goes back and returns `Undone`. A retry during or after saving follows the first answer. |
| System ends before saving | It loses the candidate. A new System in the same boot must also undo effects in the kernel. |
| Setup mode or `/melody` in memory | System ignores machine settings and accepts no writes. |
| **Rescue mode** | Services use defaults, image and kernel only. On a persistent disk an administrator can see the stored overrides separately and reset those of the image services for the next normal boot. |

Use `SettingsErrorCodes` for the new errors. **At a normal start**, System merges the layers and leaves out what the schema refuses. It asks the new process to run `Check` before `StartAsync`. For each property or entry that the answer names, System takes the layer below and tries again, at most three times. Then it uses the defaults. What it left out stays in the file and appears as a problem in `SettingsState`.

An exception in `Check` rejects the group. A process that does not answer within the 5 s budget for all checks fails its start. During a trial any error rejects the candidate instead of silently trying different values.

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
  "service": "melody.network", "group": "melody.network", "owner": "image",
  "values": {
    "nameServers": ["192.168.1.1"],
    "cards": { "52:54:00:12:34:56": { "address": "192.168.1.50/24", "gateway": "192.168.1.1" } }
  }
}
```

- A file has only what this machine sets. It names its service, its group and their owner, and a file of another one does not count. System builds paths from validated ids and uses private directories owned by root. With `SecureDirectory` it sets `isPrivate: true` even for history, and syncs new directories and their parents.
- **Saving has three steps:** archive the current overrides (revision 0 includes any values from `settings.json`), replace the group with [WriteAtomically](../../src/XenoAtom.Melody/Runtime/SecureDirectory.cs#L155), then prune to ten earlier versions. A failed cleanup cannot undo a save. A retry ignores duplicate history.
- If writing fails before rename, System brings the old values back. After rename even a successful read does not prove durability. System verifies the revision and retries the directory sync. If the outcome is still uncertain, it says so and refuses further writes to the group until it knows.
- The next revision is one above the highest number in the current and earlier files. When a file is damaged, System reports it and uses the latest readable backup. It preserves the damaged bytes and never overwrites a newer format.
- **Both copies of the system use these files.** Each keeps unknown members, even inside entries. It refuses edits and undos that would lose or activate them. Reading [a replaced setting](#phase-7-replaced-settings) converts it without rewriting the file. A new format of the file gets a new folder, `settings.2`.

### Limits

| What | Limit | Why |
| :--- | :--- | :--- |
| Schema of a group | 32 KiB | It must also fit as an escaped string in `DescribeAsync`. |
| `service.json` | 128 KiB | The SDK, System and the package reader enforce the same limit. |
| `SettingsState`, group file and settings in `StartInfo` | 48 KiB each | System limits file reads before allocation. The launch limit includes the names and JSON escapes of all groups together. |
| RPC message | 64 KiB | Count escapes and the envelope. Check at admission, at boot and before a change. Refuse a proposal if its complete question would not fit. |
| Edits in one change, results of a search | 64, 20 | The whole edit must fit. |
| `Reason` | One line of 200 characters | It belongs in the history, not in the log. Dictionary keys can also be private. |
| Finished changes remembered | The last 20 since System started | As many as deployments. |

## Phase 1: rights of their own

The [dashboard](../../src/XenoAtom.Melody.Image/Image.cs#L34) has `melody.services/control` to start the demo. This used to let it change the address of the machine. Any client of `melody.services` could list all settings and their values. This phase fixes both problems (task `pw3f`).

- [x] 1.1 **Two permissions.** In [IServices](../../src/XenoAtom.Melody.Contracts/Services/IServices.cs#L76), `ListSettingsAsync` needs `read-settings` (`Sensitive`), and `ChangeSettingAsync` needs `change-settings` (`Restricted`). Add both to [SystemContracts.All](../../src/XenoAtom.Melody/Services/Image/BootPlan.cs#L163). The grants of the image stay as they are.
- [x] 1.2 **A test that both lists agree.** `Lists_AreWhatTheContractsSay` in [SystemContractsTests](../../src/XenoAtom.Melody.System.Tests/SystemContractsTests.cs#L26) already compares the contracts, versions and permission levels in `SystemContracts` with the interfaces. The test fails if the two disagree. [Devlink](../../src/XenoAtom.Melody.System/Services/BrokerClient.cs#L40) gets its permissions from these lists.
- [x] 1.3 **No value in the audit log.** System logs who changed which setting. Use a unique value to prove that the message omits it. The warning about an invalid `melody.set` omits the value too. The dashboard can still see the current address through `INetwork`.
- [x] 1.4 **Tests and docs.** Use [ConnectionBrokerTests](../../src/XenoAtom.Melody.System.Tests/Services/ConnectionBrokerTests.cs#L613) to try each permission alone. Prove that `control` alone grants neither. Check the grants of the built image in QEMU. Update `01-writing-a-service.md`, `02-service-manager.md` and `04-capabilities-and-security.md`.

**Done when** the dashboard cannot list or change settings and `melody services set` still works from the PC in QEMU.

## Phase 2: typed records

Steps 2.4 to 2.6 add support for records beside the old settings. Switch the services, clients and tests together in 2.7 and 2.8 before removing the old code.

- [x] 2.1 **Schemas in `XenoAtom.JsonRpc`**, in its own repository. Test with the local source first. Before merging Melody, use 1.3 from NuGet in `Directory.Packages.props`.
  - Give records a `JsonRpcSchemaAttribute(string name)` with `Json`. Melody derives `[MelodySettings]` from it, as `[MelodyContract]` from `[JsonRpcContract]`.
  - `[JsonRpcSchemaKeyword(key)]` on an attribute parameter or property maps its value to a keyword. So `[TextFormat]` becomes `x-format` on the value or array item. The library learns no names of Melody.
  - Add `[MaxCount]` because `[MaxLength]` gives a trimming warning. Use the numeric overloads of `[Range]`, not the one that takes a `Type`.
  - The generator reuses `TypeChecker` and `ContextChecker` and reads initializers from source. `SchemaWriter` writes draft 7 with the types in place instead of `$ref`. It emits `<name>.schema.json` via `[assembly: JsonRpcGeneratedFile]`.
  - New errors from `JRPC012` cover missing descriptions, invalid defaults and limits, unsupported types and initializers, required outer properties and the limits on size and depth.
  - Add `SchemaComparer` beside `ContractComparer`. Extend [the targets](../../../XenoAtom.JsonRpc/src/XenoAtom.JsonRpc/buildTransitive/XenoAtom.JsonRpc.targets), `GeneratedFileWriter` and `FindRemovedContracts` to handle `*.schema.json`. Only for schemas can `UpdateContracts` resolve `JRPC102`. It must never overwrite a file on `JRPC101`.
  - Test publication, removal and the next build. Update `contract-files.md` and `contracts.md`.

  | Change of a published group | Result |
  | :--- | :--- |
  | A setting or choice is renamed or removed. Only removal of a [previously marked member](#phase-7-replaced-settings) is exempt. A type, format or secret binding changes. A limit narrows or a required member appears. | `JRPC101`. A new meaning gets a new name. |
  | A setting or choice is added, a limit widens, or the default, risk or live mode changes. | `JRPC102` names each change. Review them and publish again. |
  | Only a description changes. | Refresh the published file. This is not a compatibility error. |

- [x] 2.2 **What an author uses**, in `XenoAtom.Melody.Services/Settings/`: `MelodySettingsAttribute`, `TextFormatAttribute`, `KeyFormatAttribute`, `ICheckSettings`, `SettingProblems`. The enums `SettingRisk` and `TextFormat` are in the folder of step 2.3, because System needs them too. `IsLive` comes with step 6.1.
- [x] 2.3 **What System, the builder and the PC share**, in `XenoAtom.Melody/Services/Settings/`. This code knows nothing of Linux, files or the clock. Define `SettingProblem(string Path, string Text)`, `SettingEdit` and its kind here. The checker and control contract need them before phase 3.

  | Class | What it does |
  | :--- | :--- |
  | `SettingsSchema` | It accepts only the keywords and formats that the generator emits. It refuses references, patterns and features not yet supported, including `WeakensSecurity` until phase 3 and live changes until phase 6. |
  | `SettingPath`, `SettingText` | They read and write paths and texts in the same way in every culture. They reject invalid escapes. |
  | `TextFormats` | It shares the parsers now in `NetworkSettings` and [TimeServer](../../src/XenoAtom.Melody.TimeService/TimeServer.cs#L23). |
  | `SettingsChecker` | It reports invalid values and unknown paths. Numbers must also fit the C# type. |
  | `SettingsLayers` | It applies edits and merges the layers, keeping the source of each value. |

- [x] 2.4 **Generator and SDK.**
  - [ServiceParser](../../src/XenoAtom.Melody.Services.Generators/ServiceParser.cs#L109) accepts a record with `[MelodySettings]` as a parameter of the constructor. The generated `MelodyServiceInfo` has the group, its type for JSON and its `Check`. New errors: `MEL009` for the name of a group that does not belong to the service, and `MEL010` for the same group twice.
  - [ManifestReader](../../src/XenoAtom.Melody.Sdk/ManifestReader.cs#L165) finds the schema of each injected record as it finds the description of a contract. `settings` in `service.json` holds the schemas by group. The [SDK](../../src/XenoAtom.Melody.Sdk/XenoAtom.Melody.Sdk.csproj#L35) targets `netstandard2.0`. Its wildcard does not include subfolders, so link the shared files it needs explicitly.
  - Apply the same size limit in the SDK (`MEL106`), [System](../../src/XenoAtom.Melody.System/Services/DeploymentCheck.cs#L117) and `PackageReader`. Use format 2 for manifests with groups and for the boot plan. Keep accepting format 1 packages without settings. Each copy leaves incompatible packages out. A package that uses a removed API must be rebuilt because it runs with the machine's libraries.
  - `TestMachineOptions.Settings` takes records. `TestMachine` checks that the defaults pass `Check` and that the generated reader agrees with the schema.
- [x] 2.5 **Image and kernel.** `SettingAttribute`, `ImageSetting` and [BootSetting](../../src/XenoAtom.Melody/Runtime/BootSetting.cs#L21) take group, path and text. Split at the first colon and the first equals sign, as a hardware address has colons too. Assemble each layer separately in order. [BootPlanBuilder](../../src/XenoAtom.Melody/Services/Image/BootPlanBuilder.cs#L100) checks the image values (`PLAN008`) and writes them as JSON in `ServiceEntry.Settings`.
  - Reserve `melody.machine` for System. Check the owner, uniqueness of group names, schemas, defaults and sizes again when reading a plan or admitting a [package](../../src/XenoAtom.Melody.System/Services/PackagePlan.cs#L218) or [deployment](../../src/XenoAtom.Melody.System/Services/DeploymentPlan.cs#L26). Never rely on a package having used the SDK.
  - Refuse replacements that weaken the image risk or break its settings. A temporary deployment reads the settings of the installed service but cannot save changes. Without an installed version it uses only defaults. System binds files to the service, group and verified owner. A service of the image keeps the owner `image` even when a package replaces it.
- [x] 2.6 **System.** `SettingsStore` has the [files](#files), and `SettingsManager` replaces `ServiceSettings`. [StartProcessAsync](../../src/XenoAtom.Melody.System/Services/ServiceManager.Processes.cs#L178) checks the values before `StartAsync` and sends the corrected JSON by group in `StartInfo.Settings`. Add the method below to `IMelodyProcess`, with its types in `ControlJson`. Update both hosts and the test doubles.

  ```csharp
  /// <summary>Runs <see cref="ICheckSettings.Check"/> for a group, before or after the start of the service.</summary>
  [Deadline(5)]
  Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken);
  ```

  When a person removes a package with its data, System deletes its settings and history even [without a state directory](../../src/XenoAtom.Melody.System/Services/LinuxPackagesMachine.cs#L139). The settings of an image service stay when a package that replaced it goes away.
- [x] 2.7 **The settings of today:**

  | Service | Today | Then |
  | :--- | :--- | :--- |
  | `melody.network` | `address`, `gateway`, `dns` | `NameServers` and `Cards` by hardware address. [UpdateCards](../../src/XenoAtom.Melody.NetworkService/NetworkService.cs#L137) uses `ManagedCard.Format` instead of taking the first card. It reports missing or ambiguous matches. |
  | `melody.time` | `servers` | `string[] Servers`, `[MaxCount(8), TextFormat(TextFormat.HostAndPort)]`, risk `None` |
  | `melody.display` | `way=copy` | `UseGpu = false` (default true), risk `LosesScreen` |
  | `melody.update` | `strict`, `test-stop` | They become the development boot options `melody.strict=1` and `melody.test_crash=package-<step>`. System decides [before loading packages](../../src/XenoAtom.Melody.System/Services/SystemServices.cs#L67) and passes both in [PackagesInfo](../../src/XenoAtom.Melody.Contracts/Update/IPackages.cs#L130). No option relaxes release checks. |

  - Until phase 3, `ListSettingsAsync` lists a group and `ChangeSettingAsync` takes a group, path and text. Keep the parameter names on the wire and save first, as today. The [PC client](../../src/XenoAtom.Melody.Remote/MelodyDevice.Services.cs#L117) must handle a path that no longer exists after reset.
  - Until a group of an image service has its own file, System reads `servers`, `dns` and `way=copy` from `settings.json` and leaves it for the old copy. Even a reset writes a file, or the old values would come back. A warning names each old value that has no new place, such as `address` or `strict`. This is `EarlierSettings`. Remove it, and the check before an upgrade in the PC client, when no machine has a version from before this phase any more.
  - Warn before upgrade that a fixed address needs a keyed `melody.set`. The [machine report](../../src/XenoAtom.Melody.System/Services/MachineReport.cs#L154) gives the hardware address. System cannot safely guess which card was first on an earlier boot.
- [x] 2.8 **Switch the tests and sample.** Convert the SDK fixtures and the service, generator, builder, store and boot tests. `Clock` had no setting, so it gets one that shows the new way: `UseNetwork`. In [NetworkTests](../../src/XenoAtom.Melody.VmTests/NetworkTests.cs#L155) the kernel pins a whole entry, not its address alone. Remove `[UseSetting]`, `GetSetting`, `SettingDefinition` and `UsedSetting`.
- [x] 2.9 **Publish** each built-in group with `-p:UpdateContracts=true` on its project. Commit `contracts/*.schema.json`. A test must fail if a file is missing or differs from the generated schema. This is `PublishedSettingsTests`, which finds each project named `XenoAtom.Melody.*Service`.
- [x] 2.10 **Docs.** Update the settings sections of `01-writing-a-service.md` and `02-service-manager.md`, the tables in `03-network-and-time.md`, `05-packages-and-updates.md` and `06-display-and-input.md` and the kernel parameters in `02-boot-and-self-hosting.md`. Rename the guide's example contract `ISettings`.

| Test without a machine | What it must see |
| :--- | :--- |
| Generator and comparer | Each type, attribute, error and row of 2.1 is covered. Packing preserves the schema. |
| Checker and text | Invalid limits, duplicates, unknown paths and oversized escaped text fail. Bracketed IPv6 and a culture that writes `4,5` work. |
| Layers | A list or entry comes from one layer. Removing, resetting and setting the default give distinct results. |
| Store | Simulate failure at each step of saving and damage to one group. Write with B, edit with A, return to B: unknown members survive. |
| Manager | The process gets the value from the lower layer when `Check` refuses a stored entry. The client sees why. |

**Done when** the build stops at a setting without a description and at a published one with another type, and the network tests pass in QEMU with the new names.

## Phase 3: safe changes

- [x] 3.1 **One change at a time.** On the manager loop, `ChangeGate` tells other writers what is busy. Take it before asynchronous work that could race another writer. Cover deployments, [package sets](../../src/XenoAtom.Melody.System/Services/DeploymentManager.Packages.cs#L38), data removal, disk installation, image writes, copy switches, generation starts and settings. Preserve the existing retries of deployments and sets.
  - System must not change shared settings while a generation or copy is on trial. A set is still on trial after `ApplyAsync` until the updater writes [current](../../src/XenoAtom.Melody.UpdateService/UpdateService.cs#L375). Until it matches the running set, allow the updater to put the old set back but refuse settings writes.
  - Automatic removal of a deployment and [CheckDoors](../../src/XenoAtom.Melody.System/Services/DeploymentManager.Services.cs#L198) must wait too. Clear the fatal state of a failed door at once, as today, so System stays up. When the gate opens, run the deferred checks again.
- [x] 3.2 **The contract and reading.** Add `ISettings` with its three permissions to `SystemContracts.All` and [provide it](../../src/XenoAtom.Melody.System/Services/SystemServices.cs#L280) from System. Describe the active plan, including stopped services. End watches when their rights or owner change.
  - `CheckAsync` previews the same edits without taking the gate or starting a service. System allows only one outstanding check per service, bounds and validates the reply and ignores a late answer from an old process.
  - **Proposals.** Use [Watched](../../src/XenoAtom.Melody.Services/Watched.cs#L45) for the open questions and their status. Implement [the approval rules](#how-a-program-asks-for-permission). System calculates the full effect of the batch and takes the descriptions from the schema. It does not display a summary supplied by the caller.
  - Only trusted clients should answer for a person. In [PackagePlan](../../src/XenoAtom.Melody.System/Services/PackagePlan.cs#L189) refuse packages that ask for `melody.settings/change`, directly or through all contracts, or replace the settings page. A package can request `read` and `propose` under the ordinary rules for sensitive rights.
- [x] 3.3 **The change.** `SettingsManager` repeats the checks under the gate. After each wait it checks that the same plan and process still apply and that time has not run out. Once it accepts the change, System owns the [trial](#how-a-change-runs) even if the caller disconnects. Enable writes only with step 3.9.
  - Add the rules for [rescue mode, setup mode and `/melody` in memory](#how-a-change-runs). After phase 2, `SettingsManager` still reads and saves the settings of the machine in each of them.
  - Refuse a manual start, stop or restart of the affected service during the trial. Use [StopToChangeAsync](../../src/XenoAtom.Melody.System/Services/ServiceManager.Changing.cs#L21) to hold requests that would start it on demand. `StartChangedAsync` releases them, also after a failure.
  - Tell [KeptDescriptors](../../src/XenoAtom.Melody.System/Services/KeptDescriptors.cs#L105) that a replacement is coming, so it keeps the display card across a stop. When the trial or recovery ends, let it close what no process will need.
  - Give the trial values to one launch only, before releasing pending starts. Catch its first failure or exit before the manager retries or [SystemReporter](../../src/XenoAtom.Melody.System/Services/SystemReporter.cs#L81) ends System for a failed required service. Restore once, never over a process that still runs. If recovery fails, report both reasons and let normal supervision resume.
  - Measure the watch and confirmation times from readiness with the manager's elapsed clock. Decide failure, expiry and confirmation on the loop. Check the same process is still ready before saving. Once saving begins, finish the disk operation off the loop before deciding which values to restart with. Release the gate in `finally` after saving or recovery. Emergency shutdown must still work.
  - Mark trial starts in `StartInfo`. Before reporting ready, `melody.network` must verify the affected cards, addresses, routes and [resolver file](../../src/XenoAtom.Melody.NetworkService/NetworkService.cs#L267). Another card or IPv6 can make `IsOnline` true even when the new IPv4 address is wrong.
  - Before applying, mark a network trial in `/run` and keep trial leases out of `leases.json`. On rollback or a new System in the same boot, reapply the committed settings instead of adopting trial addresses or keeping trial DNS. Notify the service on commit so it resumes saving leases: `IMelodyProcess.KeepSettingsAsync` ends the task `ServiceContext.SettingsSaved`. Clear the marker only when the network agrees with the saved settings.
- [x] 3.4 **History and undo.** `GetHistoryAsync` reads current and earlier revisions. `UndoAsync` brings back the whole earlier set of machine overrides as a new change, checked against today's layers. A proposal to undo holds this exact snapshot, not just its number.
- [x] 3.5 **Who is on the PC.** Pass the [authenticated key hash and name](../../src/XenoAtom.Melody.DevlinkService/SessionList.cs#L46) as a `RelayedPc` through `OpenContractAsync`, `OpenTransportAsync` and `IMelodySystem.OpenForPcAsync` to `ServiceCaller`. The new method stands beside `OpenAsync`, so a service that was built before still works. System accepts these fields only for settings and only from `melody.devlink` with all contracts. Refuse a relayed request without an identity. `SettingsRevision.For` shows the name, not the key.
  - When a PC is unpaired, devlink tells System with `IMelodySystem.RemovePcAsync` to end its connections and to expire its open proposals. Losing a connection is not the same as losing the right to ask.
- [x] 3.6 **The library on the PC**, in `MelodyDevice.Settings.cs`.
  - Claim the machine before applying, not when asking. A [claim](../../src/XenoAtom.Melody.Remote/MelodyDevice.cs#L147) is not authorization. Claiming on proposal could keep the second PC from answering for ten minutes.
  - Adapt [FollowAsync and ConfirmAsync](../../src/XenoAtom.Melody.Remote/MelodyDevice.Deploy.cs#L161) for following a change across a lost connection. If System has restarted or forgotten the id, show what counts now and say that the outcome is unknown. A client must not repeat the edit against a new view.
  - After the service has applied the change, the PC opens a new connection to the paired machine. For a new fixed address, try that address, not the [first endpoint](../../src/XenoAtom.Melody.Remote/DeviceLink.cs#L237) to answer. Tell the person which address answered. The client, not System, checks that the connection is new. It proves neither DNS nor human approval.
- [x] 3.7 **The command**, in place of `melody services settings` and `melody services set`, which step 3.9 removes:

  ```text
  melody settings                                     all declared groups
  melody settings get <group>                         each value, its source, problems, a trial that runs
  melody settings set <group> <path>=<text> …         one change with several values, --reason "…"
  melody settings remove <group> <path> …             an entry is not there, also when the image has it
  melody settings reset <group> <path> …              back to the image or the default
  melody settings history <group>
  melody settings undo <group> [<revision>]           without a number, the one before
  melody settings proposals                           the open questions
  melody settings allow <number>                       show the question, ask, then try this change
  melody settings refuse <number>
  ```

  On `NeedsPerson` the command offers to submit a proposal, which another PC or the settings page of phase 6 answers. The command gives its claim back then, because the other PC needs the machine for its answer. `allow` reads the question again and asks the person at a terminal. For `LosesScreen` the command also asks after the change: "Do you see the screen? Keep the change?" Neither prompt can be skipped with a flag.
- [x] 3.8 **The development MCP server.** Replace `service_settings` and `service_set`, which step 3.9 removes, with `settings_search`, `settings_get` (schema and state), `settings_change`, `settings_undo` and `settings_confirm`. Keep [GetNote](../../src/XenoAtom.Melody.Tool/Mcp/MelodyMcpTools.cs#L397) and update `McpText`.
  - This server is a tool for developers. It has the key of a development PC, which can even replace System, so the machine cannot distinguish the agent from its user. The MCP client asks the user, as for a deployment: the last three tools have `Destructive = true`. They change directly, against the view that the agent read.
  - The tools confirm `LosesConnection` by themselves, like the command. For `LosesScreen` the answer has the id and the seconds left. The description of `settings_confirm` says to call it only when a person sees the screen. On `NeedsPerson` the answer names the command to use, and no tool submits or answers a proposal.
  - In [contract_call](../../src/XenoAtom.Melody.Remote/MelodyDevice.Contracts.cs#L90) refuse every method of `melody.settings` that is not known to read, such as those that change, undo, propose, allow, refuse or confirm, and the old setter on older machines. The tools above follow a change to its end, a raw call does not.
- [x] 3.9 **Switch writers together.** Remove both settings methods of `IServices`, their permissions of phase 1, `ServiceSetting` and the old commands and tools. Adapt the fakes, the actions that read and reset a setting of [ProbeActions](../../src/XenoAtom.Melody.Probe/ProbeActions.cs) and the VM tests that use the old methods: `NetworkTests`, `ServiceTests`, `ServiceImageTests` and `ToolTests`. Test old and new peers together: report the missing contract, never retry through the old setter.
- [x] 3.10 **Docs.** Add `doc/02-services/09-settings.md` for groups, layers, rights, proposals, trials, files and rescue. The service guides, `04-from-the-pc.md` and `06-build-qemu-and-mcp.md` should link to it. Replace the permissions of phase 1 in "Services and Their Settings" of `04-capabilities-and-security.md`.

**Without a machine**, use the fake launcher and `ManualTime` to test each [trial case](#how-a-change-runs). Also prove that:

- Losing a reply and retrying the same request starts one change. Reusing the id for other edits fails. Two writers cannot both win, and a second PC cannot confirm the first one's trial.
- Deployments, package changes and purges exclude settings changes in both directions. A copy on trial cannot change shared settings. Replacing the package expires a view.
- An early confirmation, a confirmation exactly at expiry and one during saving have distinct results. Moving the wall clock changes none of them. A manual restart, a full disk or a failed resolver write cannot leave a trial running.
- A required service can hang in `Check`, fail before ready or die while waiting for confirmation. Verify what PID 1 learns, which descriptors survive, and that recovery releases the gate even when it fails.
- Give the asker all three rights and try to answer from another connection. Race two valid answers, lose an `AllowAsync` reply and expire a proposal by timeout, a changed view or a new System. Verify that `WeakensSecurity` requires a proposal even for undo, and that the asker's id cannot confirm.

| Test in QEMU (`SettingsTests`, with a [prepared disk](../../src/XenoAtom.Melody.VmTests/NetworkTests.cs#L137)) | What it must see |
| :--- | :--- |
| `A_new_address_is_confirmed_and_stays` | Add [port forwards](../../src/XenoAtom.Melody.VmTests/MelodyVm.cs#L457) to both guest IPv4 addresses. Change address, router and DNS together. Only the new address answers. Confirm there and verify all three again after reboot. |
| `A_change_without_a_cable_goes_back` | First verify that the trial values are in use. Call `SetCableAsync(false)` and reconnect after expiry. Check the old IPv4 address and route in the kernel and the old name servers in `resolv.conf`. |
| `A_trial_does_not_survive_System` | Kill System before confirmation. Repeat with a power cut. Verify both disk and network, including the return to DHCP. |
| `A_service_that_fails_gets_its_old_values` | Make `test.probe` exit only with trial values. The next process has the old values and the result gives the reason. |
| `Rescue_ignores_machine_settings` | With a bad override, rescue uses DHCP. Reset the override and prove the normal boot is reachable. |
| `A_proposal_needs_an_answer` | Give [test.probe](../../src/XenoAtom.Melody.TestImage/Image.cs#L16) `read` and `propose`, not `change`. Have it propose a change to the time servers. Neither process nor revision changes before approval or after refusal. Allow a second proposal from the PC and verify exactly one change. |
| `Tools_and_permissions` | The MCP tools change and undo a setting. `contract_call` can do neither. A PC proposes a change with the library: the same paired key cannot answer, not even over a new connection. Another paired PC allows it, and the history identifies both. |
| `A_package_returns` | Update, undo and remove a package that the image does not have. Its settings survive unless its data was purged. That another owner never sees them is in `PackageTests.Packages_survive_a_new_image`: the settings of a service belong to the image as long as the image has the service. |

**Done when** somebody pulls the cable before the confirmation, and the machine comes back with the old values, without help.

## Phase 4: the machine itself

- [x] 4.1 **The group `melody.machine`** belongs to System: `Name` and `TimeZone`, risk `None`. Publish its record in Contracts, add this project to `PublishedSettingsTests`, and embed the generated schema in System. System has no service to restart, so it applies and restores the values itself.
  - Before [setting the host name](../../src/XenoAtom.Melody.System/Services/SystemServices.cs#L360), take the first of these: an explicit `melody.name`, the setting, a valid name from the pairing, `melody`. Keep track of whether the kernel parameter was present. Stop adding the pairing name to the [USB](../../src/XenoAtom.Melody.Builder/Disk/UsbStick.cs#L28) and development command lines, or the setting can never win.
  - Check that the time zone exists in the image. Each process gets `TZ` at its start, so allow it in [the launcher](../../src/XenoAtom.Melody/Runtime/ComponentSupervisor.cs#L33) and give it read access to `/usr/share/zoneinfo`.
- [x] 4.2 **`IMachine`** (`melody.machine`) gives both values without a permission. Register it with the broker and grant it to its clients. `melody.devlink` watches the name and the dashboard shows the local time, so neither has to wait for its next start.
- [x] 4.3 **Export and apply.** `melody settings export [<group> …]` writes only what this machine sets, including the entries it hides. `apply <file>` replaces the overrides of each listed group in one checked change. It leaves the other groups alone and reports which ones succeeded. Export keeps both names of a [replaced setting](#phase-7-replaced-settings) as stored. No edit can write an old name, so apply sends the whole snapshot. System checks it like an undo, with the `CreateCandidateAsync` that takes all overrides, including changes visible only after rollback. Changes that could cut the connection come last.
  - The contract has `ApplyAsync` and `ProposeApplyAsync` for it, and `PreviewAsync`, which only reads, for `--dry-run`. The file and the one of 4.5 have one format, `SettingsFile`. `melody settings edit <group>` opens the same JSON in an editor and submits it like apply, against the original view, so it cannot overwrite an intervening change.
- [x] 4.4 **All settings on one page.** `melody-builder settings-page` writes `doc/02-services/10-all-settings.md` from the published schemas of System and the image services: path, type, limits, default, risk and description. An old setting only names the one that replaces it. A test compares the result with the committed page and gives the command to refresh it if they differ.
- [x] 4.5 **`melody setup` takes the settings along.** [SystemInstaller](../../src/XenoAtom.Melody/Storage/SystemInstaller.cs#L173) writes the saved overrides for the image's groups into `melody/settings.json`, beside the pairing. Include this file when recognizing an interrupted installation. On the first normal boot with a persistent disk, `SettingsTransfer` imports the file before System starts services. It does not judge the values, because the start of each service does. It erases the file only after the writes are durable. A retry must not overwrite newer settings, so a group that has a file is never imported.
- [x] 4.6 **Tests and docs.** In QEMU change the name and zone, interrupt installation on another disk, retry and boot from it. Test an explicit kernel name separately. `RealMachineTests` installs on an Arm computer too, with a stick that has only the drivers of a VM.

**Done when**, after `melody setup`, the machine still has the settings that it had on the stick.

## Phase 5: passwords, and changes by the service

- [x] 5.1 **`Secret`** is a type. `ToString()` gives `(secret)` and only `Reveal()` gives the text. The schema has `writeOnly` and `x-secret`, which needs `XenoAtom.JsonRpc` 1.4.0. No secret can have a default or come from the image or kernel. Only an image service whose grant has `Secrets = true` receives one. A package or a version deployed from the PC never inherits that right by name. Neither side of a `[ReplacedBy]` can be a secret: `SettingsSchema` refuses it, and so does the build. Both also refuse a list of secrets, and a secret in a group with `WeakensSecurity`, because a question cannot show it.
- [x] 5.2 **Two files.** The group has `{ "$secret": 14 }` and the file under `secrets` has the text for each number. Write new secrets first. Keep the old ones until the group file is durable, then delete what the current group no longer uses. Collect leftovers after an interruption.
  - System never reuses a number or accepts one from a client. Clients see `{ "$secret": true }` for a password that is set, and `{ "$secret": false }` for one that is lost, for example because its file is damaged. Then `Secret.IsLost` tells the service, and an entry of a dictionary is left out. An earlier revision has no password of its own. If an undo needs a forgotten password, a person must type it again.
- [x] 5.3 **In, and never out.** A separate method for passwords requires `read` and `change`. `melody settings set` asks at the terminal without echo. The text never travels in arguments, MCP, proposals or ordinary edits, not even inside a replacement entry.
  - System gives the service the text only at startup. Checks, answers, history, previews and exports say only whether it is set. Neither `ApplyAsync` nor `ProposeApplyAsync` accepts a password or a stored secret number. The commands `apply` and `edit` keep the current password only when 5.4 allows it. Otherwise a person must enter it again. Keep plaintext out of errors, traces and dumps of every process that handles it.
  - No process with open diagnostics of .NET gets a password. `RestartForDiagnosticsAsync` refuses a service that has one. The PC sends none while the diagnostics of `melody.devlink` are open, because the text goes through it.
- [x] 5.4 **`[BelongsTo(nameof(Ssid))]`.** When the network identity or security mode would change without a new secret, System refuses the change and names the password. This includes replacement, reset and undo. System does not drop the secret silently, because `null` would look as if a person had chosen to have no password.
- [x] 5.5 **A service changes its own settings.** Before applying a change, `ServiceContext` asks System over `IMelodySystem` to check the edits and reserve the trial. System takes the owner and view from the current launch. It limits the rate for each owner, also of refused requests, and the number of the service's own versions in the history. The service cannot set a password, approve its own proposal or bypass `WeakensSecurity`.
  - The service has 10 seconds to acknowledge that it applied the values. The trial then needs no restart. If it fails, System restarts the service with the old values, unless a live group can go back without that (6.1). Only here can the app with a narrow right give the service a random id and use it to watch and confirm without the administrator's rights.
- [x] 5.6 **Installation.** Only the private transfer in 4.5 includes passwords, in a second file, `melody/secrets.json`. `SettingsManager.ExportAsync` writes them for the installer, not for the PC command. The public reader refuses this file, and also a stored number. On import, `SettingsTransfer` checks for an existing group before writing any secrets. It saves the new secrets before the group that names them. It confirms both before erasing the transfer files, the one with the passwords first. If installation fails before the disk can boot, `SystemInstaller` tries to erase both private files. Once the installer publishes `boot.cfg`, the first normal start needs both files.
- [x] 5.7 **Tests and docs.** The page with all settings tells that a setting is a password. In QEMU, `PasswordTests` sends unique strings to `test.vault`, a trusted service of the test image. It verifies receipt without echo, crashes the service, then undoes a change. It looks for the strings in logs, reports, replies, exports and on the whole disk outside `secrets`. It tests retargeting, replacement, a false claim of ownership and power loss during a change. `RealMachineTests` takes a password along to another disk.
  - [Passwords](../../doc/02-services/09-settings.md#passwords) documents the limits: whoever takes the disk can read them until Melody encrypts it. The receiving service and a development PC that can replace System must be trusted.

**Done when** only the intended service gets the password. Then Wi-Fi gets a plan of its own.

## Phase 6: live changes, and the settings page

- [x] 6.1 **Live groups.** This applies to services. System already applies `melody.machine` itself without a service process. A declaration has `IsLive = true`, and the class of the service implements `IUseSettings<T>`. `MEL012` checks that both fit together. The constructor gets the first values. System sends later snapshots with `IMelodyProcess.UseSettingsAsync`, and its answer within 10 seconds is the acknowledgement for this change and this launch.
  - An `IAsyncEnumerable<T> WatchSettings<T>()`, as planned first, has no place for the acknowledgement: asking for another value does not prove that the service applied the last one. Nor can the build see whether a service reads it.
  - `SettingsManager.Live.cs` sends the values. The rest is the trial of step 5.5 for a process that already runs, with its step `Using`. A change of a service in its own live group goes back live too.
  - System sends no text of a password after the start. The process puts the texts that it has back into the new values. So a change of a password always starts the service again, also in a live group.
  - The trial is the same as for a restart. When the service refuses the new snapshot, does not answer in time, or its trial expires, System sends the old snapshot to the same process. It restarts the service when that fails too, and at once when the service itself has failed. It ignores late replies.
- [x] 6.2 **`melody.display` applies `UseGpu` live.** It changes the current card as well as future ones, renegotiates [GPU surfaces](../../doc/02-services/06-display-and-input.md#without-the-gpu) without closing windows and acknowledges after showing a frame.
  - The display ends the surfaces, and the apps create them again as after a crash of the display. `SurfaceStack.KeepPlace` keeps the place of each app. `MelodySwapchain` creates other images when `ImageFormats` have changed.
- [x] 6.3 **The settings page** is an app, `XenoAtom.Melody.SettingsApp`, with the id `melody.settings-page`, which no package can have. It gets access to the display, `melody.settings/read` and `/change`. It never asks a person itself, so it does not get `/propose`. The dashboard starts it without getting any settings rights. The page makes editors for simple values and lists from the schemas. It has none for an old setting with `x-replaced-by`. An editor for a password shows nothing of it, and only `SetPasswordsAsync` accepts the text. It shows dictionaries read-only until there is a UI toolkit.
  - `SettingsState` has `IsReadOnly` and `NoPasswords`, so the page knows before a person types that System refuses each new value.
  - It has no editors for a group with `WeakensSecurity`. A person would have to allow such a change after a question, and the page never answers its own. No service of the image has such a group.
  - The editor of a password shows what it belongs to. The text is only for the settings that the page showed at its first character: the page forgets it when others arrive. A setting that a password of the machine belongs to has no editor until the password is reset, because the page changes one setting at a time.
  - The page watches proposals and shows the same question as `melody settings allow`. It never answers its own. After a trial starts, "Keep these settings?" has a countdown for both risks. A local app always reaches System, so only the person can say whether the network works.
- [x] 6.4 **Tests and docs.** In QEMU use the keyboard to change values, a list and a password, and to allow and refuse proposals. Keep a `useGpu` change once and let it expire once. Verify the rendering mode, unchanged processes and usable windows. Test failed and late acknowledgements too.

**Done when** a setting of the display changes, and all windows stay open.

## Phase 7: replaced settings

A published setting keeps its name and its type. A service that needs another type declares a new setting beside the old one, and says how to convert a value. System asks the service for the conversion when it reads the old value. **Reading never changes a file or creates a revision.**

```csharp
[MelodySettings("melody.time", SettingRisk.None, Json = typeof(TimeSettingsJson))]
internal sealed record TimeSettings : IReplaceSettings<TimeSettings>
{
    /// <summary>The time servers. The sources replace them.</summary>
    [ReplacedBy(nameof(Sources)), MaxCount(8), TextFormat(TextFormat.HostAndPort)]
    public string[] Servers { get; init; } = [];

    /// <summary>The time sources, by a name that a person chooses.</summary>
    [MaxCount(8)]
    public Dictionary<string, TimeSource> Sources { get; init; } = [];

    // The argument has only the old values that somebody has set. The result has the new values for them.
    public static TimeSettings Replace(TimeSettings old) => new() { Sources = … };
}
```

**One layer uses the new setting or the old one, never both.** The layers count in their usual order:

| What a layer has | What it gives |
| :--- | :--- |
| Neither | Nothing. The weaker layers count. |
| The new setting | Its value, by the usual rules. An old value in the same layer has no effect, and `Notice` says so. |
| Only the old setting | The converted value. System first merges the old setting up to this layer, by its own rules and with the entries that a layer removes. Then it converts the result. This replaces the weaker layers as a whole, also when it is empty. |
| An old value that cannot be converted | Nothing, as a value that `Check` refuses. The value stays in the file, and `SettingsState` has the problem. A preview or a trial is refused instead. |

A value counts as set when the layer has it, even when it is equal to the default, empty or `null`.

| Edit on the machine | What System does |
| :--- | :--- |
| Set, remove or reset something in the old setting | It refuses, and names the new one. |
| Set the new setting | It writes the new value beside the old one, which stays for the other copy. |
| Set or remove one entry of the new setting | It first writes the complete converted dictionary, with `null` for each entry of a weaker layer that this dictionary hides. So nothing changes but the entry. |
| Reset the new setting, or its last entry | It removes the old values too. Otherwise they would come back at once. The other copy then has no value either, which is what a reset means. |
| Undo, or `apply` of an export | It brings the stored overrides back, whichever of the two names they have, and checks the result. |

After a rollback, the earlier version finds its own value and keeps the new one in the file. When the newer version runs again, the new setting counts, even if somebody has changed the old one in between.

- [x] 7.1 **`[ReplacedBy]` in `XenoAtom.JsonRpc`.** Do this before 1.3 is published. The attribute takes the name of one property. Several properties can name the same one.
  - `SchemaParser` resolves the C# name against all properties of the root record, also inherited and positional ones, and writes the JSON name: `"deprecated": true, "x-replaced-by": "sources"`. Reserve this keyword in `IsKeyword`.
  - `JRPC016` reports a target that is missing, ignored, the property itself or replaced too, and a property of a nested record. When a target is replaced later, the older properties name the newest one, so there are no chains.
  - `SchemaComparer` compares the mark apart from the other `x-` keywords. Adding, changing or withdrawing it is `JRPC102`. A root member that is gone is `JRPC102` when the published schema has it with the mark, and `JRPC101` otherwise. Test these cases and update `schemas.md`.
- [x] 7.2 **`IReplaceSettings<T>`** beside `ICheckSettings` declares `static abstract T Replace(T old)`. Old settings that nobody has set have their defaults. The rules are those of `Check`: only the values, no file, no network, no clock. A rename needs the method too, which is one line.
  - `MEL011` reports a group with a mark but without the interface, or the reverse. `SettingsSchema` accepts the two keywords and checks their targets again, also for a package that has not used the SDK. Neither side can be a `Secret`.
- [x] 7.3 **Conversion.** Add this method to `IMelodyProcess`, both hosts and the test doubles. System sends the merged old values, and takes from the answer only the settings that replace them.

  ```csharp
  /// <summary>Converts the values of replaced settings, see <see cref="IReplaceSettings{T}"/>.</summary>
  [Deadline(5)]
  Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken);
  ```

  - Each new setting needs one conversion at most, that of the strongest layer with only the old name. `Merge` drops empty dictionaries today, so keep apart whether a layer has a value.
  - It runs before `CheckSettingsAsync` and inside of the same 5 s budget. System checks the answer with the schema and the limits of size. When it is wrong, System takes the layer below and tries again, as after `Check`.
  - The preview, a proposal, the approval and the trial use the same code. `View` covers the inputs and the result of the conversion. A failed trial brings the old snapshot back, without another conversion.
  - `Hidden` also counts when the command line has the old name.
  - System keeps each result, also a failed one, by the old values, until another version of the service comes or System starts again. A process that hangs or ends during a conversion makes it fail for the next one. After three such processes, System asks for no conversion any more, so that the service starts before the manager gives it up.
  - Until the conversion is done, an entry of the new setting cannot change (`WrongState`). In the rescue mode, where the values of the machine do not count, only the whole new setting can be reset.
- [x] 7.4 **What a client sees.** `Overrides` and the history have the names as they are stored. `Values` has only the new setting, with the layer of the old one as its source, and `Notice` names the old one. Until the service has run once with these values, System does not know the result. Then it says that the conversion is pending. It starts no service to list settings.
  - `SearchAsync`, the command and the MCP tools lead from the old name to the new one.
  - An old name in the image or on the kernel command line works. The builder and the log give a warning without the value, and it is no error of the boot plan.
- [x] 7.5 **Removal.** Keep a replaced setting for at least a year and for one release. **On its removal, each machine that still uses the old value loses it**, because no update has written the new one. System keeps the value in the file and names it as a problem. Nobody can use the old name for something else. `09-settings.md` has this rule, and `01-writing-a-service.md` the example.
- [x] 7.6 **Tests.** Without a machine, cover each row of the two tables with a rename, a list and a dictionary that become a dictionary, and two settings that become one. Include removed entries, empty values, a conversion that fails or comes too late, a proposal whose view has changed, and undo.
  - In QEMU, install two versions of a test package of the same owner, because a temporary deployment cannot save settings. The update changes the values of the process and not the file. Change one entry, go back, change the old setting, return, and verify both. Then reset and undo, and look at the process and at the file each time.

**Done when** a service gets a setting with another type, and nobody has to type a value again, neither after the update nor after going back.

## Parts for sub-sessions

| Part | Steps | Files | Needs |
| :--- | :--- | :--- | :--- |
| Rights | 1 | `IServices.cs`, `BootPlan.cs`, `ServiceSettings.cs` | |
| Schemas | 2.1 | The repository `XenoAtom.JsonRpc` | |
| Library | 2.3 | `XenoAtom.Melody/Services/Settings` and its tests | The keywords of 2.1 |
| Store | 2.6, only `SettingsStore` | `XenoAtom.Melody.System/Services/SettingsStore.cs` and its tests | |
| Change gate | 3.1 | `DeploymentManager*.cs`, `PackagesService.cs`, `ServicesService.cs` | |
| Replaced members | 7.1 | The repository `XenoAtom.JsonRpc` | The schema generator and comparer of 2.1, before release |
| PC side | 3.6 to 3.8 | `XenoAtom.Melody.Remote`, `XenoAtom.Melody.Tool` | The contract of 3.2 |

The session that owns the plan does the rest, defines the contracts first, merges the parts and runs the tests in QEMU. Do phases 5 and 6 one after the other, because both change `IMelodyProcess` and the trial.

## Decisions

The first four were open questions of the study. For agents the owner's clarification below replaces the recommendation of the study.

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Narrow rights, such as "may only join a Wi-Fi network" | In the contract of the service, not in `melody.settings` | System never has to know what a network is. The SDK finds permissions from the methods that are called, so a general setter cannot have narrow ones. A password still goes only to System, so the plan for Wi-Fi has to say who may add a network with one. |
| May an agent change settings? | Only what its user authorizes. On the machine it gets the right to propose, and a person allows the change. With the development tools, the MCP client asks its user. | A trial shows whether a change works, not whether the person wants it. |
| Reading | Needs a permission. Names and descriptions do not. | Values tell where somebody lives |
| Passwords before the disk is encrypted | Are saved | A machine with only Wi-Fi would not come back after a power cut |
| Storage | JSON files, one for each group | A damaged file costs one group its last change. System needs no native library. |
| Where the schema is | Inside `service.json` | It goes with the image, a package and a deployment without a new kind of file. System has it before the service runs. |
| `Check` | On the record, in the process of the service | A unit test needs no machine, and System runs no code of a package |
| A setting that needs another type | A new setting beside it. The old value is converted on reading. | An update that rewrites stored values can fail halfway, and a rollback has to rewrite them back |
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

- An MCP server in the OS, how it would be structured, and lasting authorizations. A lasting narrow right belongs to a service contract, as `melody.time/set` does today.
- Wi-Fi itself, language and keyboard: they come with the first service that needs them.
- Settings of apps and of users, and values that an administrator locks.
- Moving a setting to another group or service, splitting one into several, and a password that is replaced by another one. A person enters these again.
- Encryption of the disk, and a question that System shows on the screen by itself.
- A file with settings that a PC writes on the stick for the first start. `melody.set` and the image can do it today.
