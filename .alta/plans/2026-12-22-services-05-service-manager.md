---
title: "Services 5: System starts, watches and restarts services"
status: done
created: 2026-12-22
summary: System reads one file, starts each service in its own sandbox, connects it with the others, and starts it again after a crash. The log service becomes the first real one, on CoreCLR. The power button works.
---

# Services 5: System starts, watches and restarts services

After plan 4 a service exists, but no machine runs it. After this plan, System starts the services of the image, gives each one only what it was granted, and connects them. A service that crashes or hangs is started again, and its clients do not notice more than a delay. `melody.log` is the first one.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 2](2026-12-22-services-02-log-service-leaves-pid1.md), [plan 4](2026-12-22-services-04-writing-a-service.md) and [plan 9](2026-12-22-services-09-two-copies.md).

```mermaid
flowchart TB
    PID1["PID 1"] <-->|"six fixed messages"| LINK
    subgraph System
        LINK["Link"] --- M["ServiceManager<br/>who runs, and why"]
        M --- L["ServiceLauncher<br/>sandbox of each process"]
        M --- B["ConnectionBroker<br/>who may talk to whom"]
        P[("boot-plan.json<br/>policy.json")] --> M
        OLD["Display, input, demo app<br/>(until plan 11)"]
    end
    L -->|"starts"| A["melody.log"]
    L -->|"starts"| T["other services"]
    B -->|"passes connections"| A
    B -->|"passes connections"| T
```

`ServiceManager` contains all decisions and no Linux call. It is tested on Windows with a clock that the test moves.

## What changes

### What the image contains is declared in C#

The new project `src/XenoAtom.Melody.Image` has no code, only attributes and the list of service projects:

```xml
<ItemGroup>
  <MelodyService Include="../XenoAtom.Melody.LogService/XenoAtom.Melody.LogService.csproj" />
</ItemGroup>
```

```csharp
[assembly: Target("headless", "melody.log")]
[assembly: Target("desktop", Includes = ["headless"], IsDefault = true)]

[assembly: Grant("melody.log", Uid = 901, KernelRights = [KernelRight.ReadKernelLog], MemoryMiB = 96)]
```

| Attribute | Properties | Meaning |
| :--- | :--- | :--- |
| `[Target(name, services…)]` | `Includes`, `Required`, `IsDefault` | A named list of services. Those with `Start = Boot` and the `Required` ones start with it, the others when somebody calls them. When a `Required` one fails, the generation is bad. |
| `[Grant(id)]` | `Uid`, `Devices`, `KernelRights`, `Contracts`, `Network`, `ListenPorts`, `CreateScopes`, `MemoryMiB`, `Processes`, `CpuPercent`, `OpenFiles` | The most this service can get. `Contracts` contains `"melody.time"` or `"melody.time/set"`, `Devices` contains `"input"` or `"input:write"`. `Network` is the network without a port. |

A service *requests* (its own attributes, plan 4), the image *grants*. A service gets what is in both: `ServiceRights.Compute` is the only place that decides it, for the builder and for System. Two things need no grant, because they are harmless: a permission with the level `Normal`, and a state directory. The attributes are in `XenoAtom.Melody/Services/Image/`, which the task of the SDK does not compile. The builder reads them from the compiled assembly with the reader of plan 4 (`AssemblyFile`).

An image project can reference another one and adds to it: to its targets, its grants and its services. The last `IsDefault` counts. The image of the boot tests does this (`XenoAtom.Melody.TestImage`), and so can a product that is built on Melody. `dev --image-project <path>` chooses it.

### The builder computes the plan, and refuses mistakes

`BootPlanBuilder` (`XenoAtom.Melody/Services/Image/`) is one function without files or processes: image declaration + all `service.json` → `BootPlan` + `ServicePolicy`, or a list of errors. The builder calls it now. System calls it in plans 8 and 10, when a service changes on a running machine.

| Error | Example |
| :--- | :--- |
| `PLAN001` | `melody.time` uses `melody.network`, and no service provides it (not for optional ones) |
| `PLAN002` | Two services provide the same contract, or set the same condition |
| `PLAN003` | `a` waits for a condition of `b`, and `b` for one of `a` |
| `PLAN004` | A service requests a device, right, port, contract or permission, or the network, that is not granted |
| `PLAN005` | A client needs version 1.3 of a contract, the provider has 1.1. Also for an optional contract, because System compares only the major version when it connects both. |
| `PLAN006` | A condition that nobody sets |
| `PLAN007` | A target or a grant names an unknown service, a service has no grant, two grants have the same `Uid`, or it is not from 900 to 999 |

Both files are part of the generation, and so are the services. One rollback therefore brings back System, its services and their rights together:

```text
/melody/bin/gen-<id>/
├── XenoAtom.Melody.System.dll, …
├── generation-manifest.json      hash of every file below
├── boot-plan.json
├── policy.json
└── services/melody.log/
    ├── XenoAtom.Melody.LogService.dll, .deps.json, .runtimeconfig.json
    └── service.json
```

```json
{
  "format": 1,
  "defaultTarget": "desktop",
  "targets": { "headless": { "services": ["melody.log"], "required": [] },
               "desktop":  { "services": ["melody.log"], "required": [] } },
  "services": [
    { "path": "services/melody.log",
      "service": { "format": 1, "id": "melody.log", "version": "1.0.0", "entry": "XenoAtom.Melody.LogService.dll", "start": "boot",
                   "provides": [{ "contract": "melody.log", "version": "1.0", "hash": "…" }], "use": { "kernel": ["read-kernel-log"] } } }
  ]
}
```

`service` is the content of `service.json`, so System reads two files and not one for each service. What is empty is left out.

```json
{
  "format": 2,
  "rules": [
    { "id": "melody.log", "uid": 901, "signer": "image", "kernelRights": ["read-kernel-log"],
      "limits": { "memoryMiB": 96, "processes": 32, "cpuPercent": 100, "openFiles": 512 } }
  ]
}
```

- Services are packed with `MelodySharedFrameworkPacker.PackFrameworkDependentModule`, which removes the assemblies that the shared framework has. The framework is the publish folder of System, so System references `XenoAtom.Melody.Services` and `XenoAtom.Melody.Contracts`.
- `ComputeGenerationId` and `WriteGenerationManifest` include the files of the services and the two JSON files.
- The kernel parameter `melody.target=<name>` replaces the default target.

### The life of a service

```mermaid
stateDiagram-v2
    [*] --> Stopped
    Stopped --> Waiting: a reason to start
    Waiting --> Starting: all conditions are true
    Starting --> Ready: StartAsync has answered
    Starting --> Backoff: failure
    Starting --> Stopping: stop, or not ready after 30 s
    Ready --> Backoff: ended
    Ready --> Stopping: stop, or no answer
    Stopping --> Stopped
    Stopping --> Backoff: it had failed
    Stopping --> Waiting: needed again meanwhile
    Backoff --> Waiting: after the delay
    Backoff --> Failed: 5th failure
    Failed --> Waiting: by hand, or a new version
```

A stop also ends `Waiting` and `Backoff`.

| Rule | Value |
| :--- | :--- |
| Reasons to start | `boot` (part of the target), `demand` (the first call), `hand` |
| Delay before a new start | 100 ms, doubled each time up to 10 s, ±20 % at random. Back to 100 ms after 60 s without a failure. |
| Given up | After 5 failures in 60 s, or 5 in a row without an answered ping between them. So a service that hangs at each start is given up too, and one that works between its failures is not. |
| Alive | A ping every 5 s. Without an answer for 15 s the process is ended with `SIGABRT`, so that a crash report shows where it hangs, and killed 10 s later if it is still there. |
| Stop | `StopAsync`, whose token is cancelled after 4.5 s, and after 5 s its group is killed |
| A process that does not die (it hangs in a driver) | It keeps its device: no second instance is started. The state becomes `Failed` with the reason `Hangs in the kernel`. |

```csharp
internal sealed class ServiceManager : IAsyncDisposable   // Its plan, its launcher, a TimeProvider and a Random
{
    internal event Action<string, IServiceProcess>? Ready;
    internal event Action<string, string>? Down;            // The reason. It ends what waits for the service

    internal void StartTarget(string name);
    internal string? Request(string service, string reason, string by);     // Why it cannot start, or null
    internal void SetCondition(string name, bool value, string setBy);
    internal Task StopAllAsync(IEnumerable<(string Client, string Provider)> connections, bool keepsLog, CancellationToken cancellationToken);
}

internal interface IServiceLauncher { IServiceProcess Launch(ServiceEntry service, int attempt); }

internal interface IServiceProcess : IDisposable
{
    int ProcessId { get; }
    IMelodyProcess Control { get; }      // Descriptor 3
    Task<ServiceExit> Ended { get; }     // Also whether the kernel killed it for its memory
    void Abort();                        // SIGABRT, twice
    void Kill();                         // The whole group
}
```

> [!IMPORTANT]
> **`SIGABRT` must be sent twice.** The .NET runtime catches the first one, restores the default action and goes on: a process that hangs keeps hanging. The second one, 500 ms later, ends it. This was measured with .NET 11.0.1. `Abort()` does it, and PID 1 does the same with System.

The manager runs on a `ServiceLoop` (plan 4), on a thread of its own beside the frames of `MelodySystemHost`. It therefore needs no lock.

### Who talks to whom

`ConnectionBroker` implements `IMelodySystem.OpenAsync` for each process:

1. **May it?** The contract is in the grant of the caller. Otherwise `$/closed` with `Denied` goes over the connection.
2. **Who provides it?** One service of the plan, with the same major version. Otherwise `NotFound`.
3. **Does it run?** If not, `Request(provider, Demand, caller)`. The connection waits, at most 64 for one provider (`Exhausted`). The first calls of the client are already in the socket.
4. **When it is ready:** `provider.AcceptAsync(contract, version, caller, connection)`. `ServiceCaller` has the id, the user id and the granted permissions of the client. After `StopAsync`, a process gets no connection anymore, because it would end with the process: the connection waits for the next one.

System keeps a copy of the end that it passed on, to be able to cut a connection.

> [!IMPORTANT]
> A socket closes only when *all* copies of its end are closed. So when a provider ends, System must call `shutdown` on its copies. Otherwise the clients wait forever. When a client ends, the copy reports `HangUp`, and System removes the entry.

System itself provides `melody.services`:

```csharp
[MelodyContract("melody.services", 1, Json = typeof(ServicesJson))]
public interface IServices
{
    Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken = default);
    Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken = default);
    [Idempotent] IAsyncEnumerable<ServiceStatus[]> WatchAsync(CancellationToken cancellationToken = default);   // All services
    Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken = default);

    [RequiresPermission("control", PermissionLevel.Restricted)] Task StartAsync(string service, CancellationToken cancellationToken = default);
    [RequiresPermission("control", PermissionLevel.Restricted)] Task StopAsync(string service, CancellationToken cancellationToken = default);
    [RequiresPermission("control", PermissionLevel.Restricted)] Task RestartAsync(string service, CancellationToken cancellationToken = default);
    [RequiresPermission("power", PermissionLevel.Restricted)] Task PowerOffAsync(CancellationToken cancellationToken = default);
    [RequiresPermission("power", PermissionLevel.Restricted)] Task RebootAsync(CancellationToken cancellationToken = default);
}

public sealed record ServiceStatus(string Id, string Version, ServiceState State, DateTimeOffset Since, int? ProcessId, int Restarts);

public sealed record ServiceExplanation(ServiceStatus Status, string? Reason, string? RequestedBy,   // "boot", "demand", "hand"
    string[] WaitsFor, int WaitingConnections, string? LastFailure, DateTimeOffset? NextAttempt);
```

`ExplainAsync` answers "why does it not run?" with data, and the tool of plan 8 makes a sentence of it. `BootTrace` lists for each service when it was requested and by whom, started and ready, in microseconds since the boot. It is always recorded.

### The sandbox

`ComponentSupervisor` confines the demo app today. A service needs five more things. `ComponentLaunchSpec` gets a property for each:

| Need | Today | Change |
| :--- | :--- | :--- |
| **Control connection** on descriptor 3 | Descriptor 3 is the pipe for readiness, read every 20 ms | `ControlFd`. With it there is no pipe. The demo app keeps the pipe until plan 11. |
| **One capability** without being root | `KeepCapabilitiesMask` exists, but the kernel clears the capabilities when the user changes, and again at `execve` | See below |
| **The network of the machine** | Every confined process gets an empty network namespace | With `[UseNetwork]`: no `CloneFlags.NewNet`, and only the granted ports can be opened. See below. |
| **Devices** | A device file is read-only, without `ioctl`, and a directory is mounted `nodev` | See below |
| **A fixed group** | `<component>-<guid>` directly under the root | `system/<service>`, and `melody-last/melody.log-0`. `CgroupManager` accepts one `/`. The group of the previous instance is removed before the next start. `CrashReporter.ParseComponent` reads the component from this name and changes with it. |

**Capabilities**, in `src/native/xenoatom_melody_linux/xenoatom_melody_linux.c`. The step that already drops them does this when `keep_caps_mask` is not 0:

1. `prctl(PR_SET_KEEPCAPS, 1)` before `setresuid`.
2. `capset` with permitted, effective and inheritable = the permitted ones of today ∩ mask. `setresuid` has cleared the effective ones, so the mask must not be combined with them.
3. `prctl(PR_CAP_AMBIENT, PR_CAP_AMBIENT_RAISE, …)` for each bit. Only ambient capabilities survive the `execve` of a program that is not root.

**The network.** A service with `[UseNetwork]` may connect to everything, but opens only the ports that the image granted. This was tried on Melody's kernel:

- Its Landlock rules handle only `BindTcp` and `BindUdp`: one rule for each granted port, and one for UDP port 0. Without the last one no name can be resolved, because the resolver of musl binds its socket to port 0.
- `listen` without `bind` opens a random port, and Landlock does not see it. So seccomp refuses `listen` for a service without granted ports.
- System sets `net.ipv4.ip_unprivileged_port_start` to 0. The grant replaces the old rule that ports below 1024 need a capability.

**Kernel rights.** One value of `KernelRight` is a capability, the system calls that `SeccompProfiles` then allows again, or a descriptor that System opens:

| `KernelRight` | Capability | Allowed again | Descriptor | Plan |
| :--- | :--- | :--- | :--- | :---: |
| `ReadKernelLog` | | | `kernel-log` (`/dev/kmsg`, read) | 5 |
| `SetTime` | `CAP_SYS_TIME` | `clock_settime`, `settimeofday` | | 5 |

Plans 6 and 7 add rows for crashes, modules, devices and the network.

**Devices.** One class is one directory of `/dev`, so that a device that is plugged in later appears by itself:

| Class | Path | Group (`SystemDeviceGroups`) |
| :--- | :--- | :--- |
| `input` | `/dev/input` | `input` (97) |
| `gpu` | `/dev/dri`, only `renderD*` | `render` (98) |
| `display` | `/dev/dri` | `video` (27), `render` |

- The mount has no `nodev`. Landlock gives `ReadFile`, `ReadDir` and `IoctlDev`, and `WriteFile` with `ReadWrite = true`.
- The drivers do not ask how a device was opened. So `gpu` and `display` need `ReadWrite = true`, and for `input` without it the seccomp filter refuses the `ioctl` calls that change a device.
- Device files belong to root and a group with mode 0660. The launcher removes all groups today. `SpawnOptions.SupplementaryGroups` is new, and `XENOLINUX_ABI_VERSION` becomes 3.

A service sees nothing else that is new: its own folder as `/melody/services/<id>`, whatever the generation, and `/usr/dotnet`, both read-only, `/tmp` of its own, and its state directory `/melody/state/<id>` with mode 0700.

### `melody.log` becomes a service

`XenoAtom.Melody.LogService` changes from a NativeAOT program to a project of the Melody SDK, with the class `LogService : ILog, IServiceStart, IServiceStop`. `LogStore`, the reader of the kernel log (`KernelLogReader` in `XenoAtom.Melody/Diagnostics`) and the parser of the packets stay as they are. `LogServer` uses `context.Loop.Watch` for its sources instead of its own `poll`.

```csharp
[MelodyContract("melody.log", 1, Json = typeof(LogJson), MaxAttachments = 1)]
public interface ILog
{
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<LogBoot> ListBootsAsync(CancellationToken cancellationToken = default);

    /// <summary>The messages that match, oldest first.</summary>
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, CancellationToken cancellationToken = default);

    /// <summary>The same, then each new message.</summary>
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, CancellationToken cancellationToken = default);

    [RequiresPermission("add-source", PermissionLevel.Restricted)]
    Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken = default);
}
```

- **Writing stays as it is:** binary packets over descriptor 4, no RPC. A log call must not wait for anybody.
- System creates the pair for each process before it starts, and gives the receiving end to `melody.log`. **It keeps a copy until the process has ended.** After a crash of the log service the next instance gets all of them again, and what was in the sockets is not lost.
- The temporary `LogServiceHost` of plan 2 is deleted, with its launcher, its messages `Query`, `Answer` and `Stop`, and the NativeAOT build `melody-log`. The operation `logs` of the development channel calls `ILog.QueryAsync`.
- Its group stays in `melody-last` (`melody.log-0`), so PID 1 still waits for it at the end.
- Its files move from `/melody/log` to its state directory `/melody/state/melody.log`. An old log is not moved.
- It has no socket for its own log, so its descriptor 2 is `/dev/kmsg`. Otherwise nobody would learn why the log does not work.

### The link between PID 1 and System

One `SOCK_SEQPACKET` socket on descriptor 3 of System replaces the readiness pipe. Its messages are short ASCII texts. PID 1 gets no JSON and no RPC. `SystemLink` is in `XenoAtom.Melody/Runtime/`.

| Message | Direction | Meaning |
| :--- | :--- | :--- |
| `ready <generation>` | System → PID 1 | The required services, and until plan 11 the first frame, have been fine for `melody.confirm_sec` (30 s, 1 s in the boot tests, at most half of `melody.grace_sec`), or are fine at an orderly end before that. PID 1 confirms the generation, and a copy that is on trial (plan 9). |
| `alive` | System → PID 1 | Every 5 s from the start. After 30 s of silence since the last message PID 1 ends System with `SIGABRT`, waits at most 10 s for the crash report, and starts it again. PID 1 counts only the time in which it ran itself, so a paused VM does not lose its System. |
| `restart <generation>` | System → PID 1 | System has stopped everything. Start this generation, or the same one again when it is missing or incomplete. |
| `reboot`, `poweroff` | System → PID 1 | System has stopped everything. |
| `stop`, `reboot`, `poweroff` | PID 1 → System | End within 15 s, because System or the machine ends |

`melody.grace_sec`, the time until `ready`, becomes 90 s. The exit codes 75 and 76 of System are gone with the pipe: `restart` and `reboot` replace them.

### Switching off

System stops the users of a service before the service. The order comes from the open connections, then from the plan, and is reversed. Each service has 5 s, all together 10 s, and `melody.log` is last, with 2 s of its own. The display and the input have 4 s before that. Then System sends `poweroff` or `reboot`, and PID 1 ends what remains, unmounts and calls the kernel.

**The power button** (`KEY_POWER`) does the same. Its driver `button.ko` is not in the image today, so the module list gets it. System reads the key, as it reads all input until plan 11. `system_powerdown` of QEMU presses this button.

### Tests call services

The next plans prove their results by calling a service from the PC, with its generated client:

```csharp
IServices services = vm.Open<IServices>();
ServiceStatus log = (await services.ListAsync()).Single(s => s.Id == "melody.log");
```

- A second virtio-serial port, `org.xenoatom.melody.rpc`, carries several connections at once. Each frame has a mark, a kind (`Session`, `Open`, `Message`, `Close`), the number of the connection and the length (`RpcPortReader`). The mark finds the next frame after one that was cut, and the numbered session separates the connections before and after a restart of System.
- In System, `RpcPort` opens each connection through the broker, as the caller `melody.developer` with all permissions. It exists only when `melody.dev_channel=1`, like the first port.
- In the harness, `VmTransport` implements `IJsonRpcTransport`. Plan 8 replaces both by the network, and `vm.Open<T>()` stays.
- **`test.probe`** (`XenoAtom.Melody.ProbeService`, only in `XenoAtom.Melody.TestImage`) does on request what a bad service does: open a path, connect to an address, use a capability, open a contract, take memory, block, crash. Each later plan uses it to prove a limit.

## Steps

- [x] 1. **Declarations and plan.** `GrantAttribute`, `TargetAttribute`, `ImageDeclaration`, `BootPlan`, `ServicePolicy`, `ServiceRights`, `BootPlanBuilder` in `XenoAtom.Melody/Services/Image/`, and `ImageDeclarationReader` in the builder. The projects `XenoAtom.Melody.Contracts` (`Services/IServices.cs`, `Logs/ILog.cs`) and `XenoAtom.Melody.Image`. `PolicyCatalog` stays for the demo app until plan 11.
- [x] 2. **Builder.** It lists the services with `dotnet msbuild -getItem:MelodyService`, builds and packs them, writes the two files, and accepts `--image-project`. The tests with `melody-os.erofs` see the new files.
- [x] 3. **Sandbox.** The five changes above, `KernelRights.cs` and `DeviceClass.cs` in `XenoAtom.Melody/Runtime/`. `SpawnOptions.SupplementaryGroups`.
- [x] 4. **`ServiceManager`** with a `FakeLauncher` and a clock that the test moves. Also the order for switching off.
- [x] 5. **On Linux:** `LinuxServiceLauncher`, `ConnectionBroker`, the pairs for logs, `ServicesService` for `melody.services`, `BootTrace`. `Program.cs` of System starts the manager before `MelodySystemHost`.
- [x] 6. **Tests call services:** `RpcPort`, `VmTransport`, `vm.Open<T>()`, `test.probe` and `XenoAtom.Melody.TestImage`, which is the default of `VmImage`.
- [x] 7. **`melody.log`** as a service. Delete what it replaces.
- [x] 8. **Link and switching off:** `SystemLink`, `melody.confirm_sec`, `alive`, the order of the end, `button.ko`, `vm.PressPowerButtonAsync()`.
- [x] 9. **Documents.** `doc/02-services/02-service-manager.md` (new): states, plan, rights, questions to ask. `01-architecture.md` (projects, processes), `02-boot-and-self-hosting.md` (link, parameters, shutdown, log service), `04-capabilities-and-security.md` (kernel rights, device classes), `06-build-qemu-and-mcp.md` (image project, calls from tests), `07-open-questions.md`, `readme.md`.

## How it is verified

**On Windows**, in `XenoAtom.Melody.Tests` and `XenoAtom.Melody.System.Tests`:

| Test | What it checks |
| :--- | :--- |
| `BootPlanBuilder` | Each error `PLAN001` to `PLAN007` once, and a plan with twelve services equal to a committed text |
| `ServiceManager` | Every arrow of the state diagram, the delays, the fifth failure, a hang, a stop during a start, a condition that becomes false again |
| End | Three services in a row stop in the right order, one of them hangs |

**On Melody's kernel** (the Linux tests of [plan 1](2026-12-22-services-01-boot-tests.md)): a process with user id 900 has exactly one capability after its start (`CapEff`, `CapPrm`, `CapAmb` in `/proc/self/status`) and exactly the given groups. A provider that is killed ends its connections at the client.

**In QEMU**, in `XenoAtom.Melody.VmTests`:

| Test | What it must see |
| :--- | :--- |
| `A_crash_restarts_the_service` | `test.probe` crashes, ends, throws, takes all its memory, and hangs. The next call of the same client works each time and has another process id. `ExplainAsync` names the reason. After the hang, a crash report exists. |
| `No_message_is_lost_when_the_log_service_crashes` | 10,000 numbered messages while `melody.log` is killed: all are there |
| `System_survives_what_a_service_sends` | `test.probe` sends nonsense, descriptors and 20,000 connections. The other services keep their processes. |
| `A_service_gets_only_what_was_granted` | Refused: the state of the log, `/dev/input`, the network, `clock_settime`, a contract that is not granted. With the grants of a second probe: allowed. A message of `test.probe` comes back from `ILog.QueryAsync`. |
| `The_power_button_ends_everything` | QEMU ends by itself within 10 s. The next boot shows that the previous one ended normally. |
| `A_bad_required_service_brings_back_the_other_copy` | With UEFI: copy B has a required service that always fails. A runs again, and its log names the service. |
| `A_System_that_hangs_is_replaced` | The loop of System stops. PID 1 aborts it after 30 s, its crash report exists, and the services run again. |

- [x] All tests pass, with those of plans 1 and 2. The 50 boot tests take 2 min 25 s.
- [x] PID 1 contains no JSON-RPC (checked in the map of the linker). It has grown by 0.6 percent, from 6,410,992 to 6,448,320 bytes: the link, the second `SIGABRT`, and the common part of the sandbox.
- [x] The boot trace of the test VM shows when `melody.log` is ready, and the document has the figure: 100 to 200 ms after its start in a quiet machine. The 150 ms that this plan wanted at the boot are not reached: two processors start System, the display and all services at the same time, so it takes 250 to 650 ms, after 660 to 1,120 ms without precompiled code (ReadyToRun), which this plan has added. The boot is confirmed `melody.confirm_sec` after the moment in which it was confirmed before, because the required services are ready earlier than the display.

## Parts for sub-sessions

Step 1 comes first, by the owner of the plan. Then:

| Part | Steps | Files |
| :--- | :---: | :--- |
| Image | 2 | `XenoAtom.Melody.Builder`, `XenoAtom.Melody.Image` |
| Sandbox | 3 | `src/native/xenoatom_melody_linux`, `XenoAtom.Melody.Linux/Process`, `XenoAtom.Melody/Runtime/{ComponentSupervisor,ComponentFileView,KernelRights,DeviceClasses}.cs` |
| Manager | 4 | `XenoAtom.Melody.System/Services/ServiceManager*.cs` and tests |
| Log service | 7 | `XenoAtom.Melody.LogService`, `XenoAtom.Melody.Contracts/Logs` |

Steps 5, 6 and 8 join them and stay with the owner.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Order at the boot | None is declared. Everything starts at once, and calls wait in the socket. | A client does not need to know if its provider runs |
| `Requires` and `After`, as in systemd | Not offered | Conditions describe the state of the machine, the connections do the rest |
| Clients of a service that restarts | Keep running | The next call opens a new connection. Only what may have run fails, with `Unavailable`. |
| Services inside the generation | Yes | One hash list, one rollback. Plan 10 adds services that are installed separately. |
| Who creates the sockets for logs | System, for every process | They exist before the log service runs, and survive it |

## Risks

- **System is now a critical program with two jobs**, because display and input stay in it until plan 11. The manager has its own thread, and `alive` is sent by that thread. A display that hangs is therefore not noticed by PID 1.
- **A capability that survives `execve` is dangerous if it reaches the wrong process.** The test reads `/proc/self/status` for a service with and without a right.

## Out of scope

- `melody.crash`, `melody.devices`, `melody.storage` and the target `rescue`: plan 6.
- User scopes, and ids for services that are installed: plan 10 and later. `CreateScopes` is only written to `policy.json`.
- Ending idle services when memory is short.
