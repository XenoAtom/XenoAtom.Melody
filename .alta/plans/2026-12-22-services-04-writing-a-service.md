---
title: "Services 4: writing a service in C#"
status: in-progress
created: 2026-12-22
summary: A service becomes a C# interface, a class and one line in Program.cs. The build writes its manifest, and a normal test runs it on Windows without a machine. The image does not change yet, plan 5 starts the first service.
---

# Services 4: writing a service in C#

Nothing in Melody helps to write a service today: System has everything inside, and the demo app has 1,000 lines of its own code around it. After this plan, somebody who knows C# writes a service in ten minutes and tests it on Windows. The image does not change yet. Plan 5 starts the first service.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 3](../../../XenoAtom.JsonRpc/.alta/plans/2026-12-22-json-rpc-1-0.md), steps 1 to 10.

## The result: a small clock

It is the sample of this plan, `samples/Clock`, and the acceptance test for `XenoAtom.JsonRpc` 1.0.0.

**The contract**, in a project of its own, because clients need it too:

```csharp
[MelodyContract("sample.clock", 1, Json = typeof(ClockJson))]
public interface IClock
{
    Task<ClockState> GetStateAsync(CancellationToken cancellationToken = default);

    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken = default);

    /// <summary>Gives the state now, then each time it changes.</summary>
    [Idempotent]   // When the service starts again, the stream goes on
    IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken = default);
}

public sealed record ClockState(DateTimeOffset Now, bool IsSynchronized);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClockState))]
public sealed partial class ClockJson : JsonSerializerContext;
```

**The service.** Its constructor and its attributes say what it uses, and nothing else does:

```csharp
[MelodyService("sample.clock", Start = ServiceStart.Boot)]
[SetsCondition("clock.synchronized")]
[ServiceLimits(MemoryMiB = 64)]
internal sealed class ClockService(ServiceContext context, ISampleNetwork network) : IClock, IServiceStart
{
    private readonly Watched<ClockState> _state = new(new(DateTimeOffset.UtcNow, IsSynchronized: false));

    // The service is ready when this method returns
    public Task StartAsync(CancellationToken cancellationToken)
    {
        context.RunInBackground(SynchronizeAsync);
        return Task.CompletedTask;
    }

    public Task<ClockState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    public Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken)
    {
        _state.Value = new(time, IsSynchronized: false);
        return Task.CompletedTask;
    }

    public IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken) => _state.WatchAsync(cancellationToken);

    // The network may come late, go away and come back. Nothing waits for it.
    private async Task SynchronizeAsync(CancellationToken stopping)
    {
        await foreach (NetworkState state in network.WatchStateAsync(stopping))
        {
            if (!state.IsOnline) continue;
            _state.Value = new(await network.AskTimeAsync(stopping), IsSynchronized: true);
            await context.SetConditionAsync("clock.synchronized", true, stopping);
        }
    }
}

// Program.cs
return await MelodyHost.RunAsync<ClockService>(args);
```

**The test**, on Windows, with the real client, dispatcher and JSON:

```csharp
[TestMethod]
public async Task Is_synchronized_when_the_network_arrives()
{
    var network = new FakeNetwork();
    await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: network);
    IClock clock = machine.Open<IClock>();
    Assert.IsFalse((await clock.GetStateAsync()).IsSynchronized);

    network.GoOnline();

    await machine.WaitForConditionAsync("clock.synchronized");
    Assert.IsTrue((await clock.GetStateAsync()).IsSynchronized);
}
```

## What changes

### The attributes

All are in `XenoAtom.Melody.Services`. The first two derive from those of `XenoAtom.JsonRpc`.

| Attribute | Meaning | In `service.json` |
| :--- | :--- | :--- |
| `[MelodyContract("id", 1)]`, `[RequiresPermission("set", PermissionLevel.Restricted)]` | On the interface and its methods. Levels: `Normal`, `Sensitive`, `Restricted`, `Development` | `provides`, `use.contracts` |
| `[MelodyService("id", Start = …)]` | `ServiceStart.Demand` (default: at the first call) or `Boot` | `id`, `start` |
| `[UseDevice("input", ReadWrite = true)]` | A class of devices | `use.devices` |
| `[UseKernelRight(KernelRight.SetTime)]` | One privilege of the kernel | `use.kernel` |
| `[UseNetwork(Listen = [443])]` | The network of the machine, and the ports to listen on | `use.network` |
| `[UseStateDirectory]` | A private directory that stays over restarts and updates: `context.StateDirectory` | `use.state` |
| `[WaitFor("time.synchronized")]` | Starts only when this condition is true | `waitFor` |
| `[SetsCondition("…")]` | The service may set this condition | `sets` |
| `[ServiceLimits(MemoryMiB = 64)]` | Also `Processes`, `CpuPercent`, `OpenFiles` | `limits` |

A constructor parameter can be `ServiceContext`, `TimeProvider`, `MelodyClient` (for groups of calls), or a contract. `ISettings?` with a question mark means: use it when the image has it, otherwise `null`.

### The life of a service process

System and the service talk over descriptor 3, with **two contracts of the same library**. Descriptor 4 is the log, as today. `TestMachine` plays the part of System with exactly the same messages.

```mermaid
sequenceDiagram
    participant S as System, or TestMachine
    participant H as MelodyHost
    participant C as ClockService
    S->>H: start(info)
    H->>C: constructor, StartAsync
    H-->>S: done: the service is ready
    S->>H: accept("sample.clock", caller, connection)
    Note over H,C: the client calls over its own connection
    H->>S: open("sample.network", connection)
    S->>H: ping, every 5 s
    S->>H: stop
    H->>C: tokens are cancelled, StopAsync
    H-->>S: done, and the process ends
```

```csharp
/// <summary>What each process offers to System.</summary>
[MelodyContract("melody.process", 1, Json = typeof(ControlJson), MaxAttachments = 16)]
public interface IMelodyProcess
{
    Task StartAsync(StartInfo info, CancellationToken cancellationToken);
    [OneWay] Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken);
    Task PingAsync(CancellationToken cancellationToken);
    [OneWay] Task SetLogLevelAsync(string logger, string level, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

/// <summary>What System offers to each process.</summary>
[MelodyContract("melody.system", 1, Json = typeof(ControlJson), MaxAttachments = 16)]
public interface IMelodySystem
{
    [OneWay] Task OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken);
    Task SetConditionAsync(string name, bool value, CancellationToken cancellationToken);
    Task KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken);
}

public sealed record StartInfo(string Id, string Version, bool IsDevelopment, string? StateDirectory,
    string[] Contracts, NamedDescriptor[] Descriptors);
public sealed record NamedDescriptor(string Name, OwnedFd Descriptor);
public sealed record ServiceCaller(string Component, uint User, string[] Permissions);
```

- **Ready** is the answer of `StartAsync`, and a start that fails gives its reason in the same answer.
- **`OpenAsync` has no answer.** The client writes its first call at once, and it waits in the socket. System refuses by sending `$/closed` with the reason over that connection.
- **`Contracts`** lists what the process may open. A contract with `?` that is not in it becomes `null`.
- **`KeepAsync`** gives System a descriptor to hold. The next instance finds it in `Descriptors` (`context.TakeDescriptor(name)`).
- **`ServiceCaller.Current`** says in a method who calls. System stated it, no message can change it. The permissions are checked before the parameters are read (`JsonRpcOptions.Authorize`).
- When the connection to System closes (`JsonRpcConnection.Closed`), the process ends at once, also while a method runs.

### One thread, one loop

A service has one thread that reads its connections and runs its methods. **Two methods never run at the same time**: between two `await`, nothing else changes a field. Most services need no lock.

```csharp
internal sealed class ServiceLoop : SynchronizationContext
{
    public static ServiceLoop Start(string name);                     // Its own thread, never the main thread
    public TimeProvider Time { get; }                                 // Its timers fire on the loop
    public override void Post(SendOrPostCallback callback, object? state);
    public LoopWatch Watch(OwnedFd descriptor, EpollEvents events);   // Linux
}
```

One turn of the loop:

1. Run what was posted, 256 callbacks at most, so that the sockets get their turn.
2. Fire the timers that are due.
3. Report a group of calls that somebody left open (`JsonRpcGroup.IsOpen`).
4. Wait with `epoll` until the next event or timer, or not at all when something was posted meanwhile.

`Post` from another thread wakes the loop through an `eventfd`, and only when it sleeps. On Windows a semaphore replaces `epoll`, which is all that `TestMachine` needs.

In development a loop that is blocked for 100 ms logs a warning with the name of the method, such as `sample.clock/setTime`. The name comes from the `Activity` that `XenoAtom.JsonRpc` creates for each call when somebody listens. .NET cannot read the stack of another thread. When the loop never comes back, System ends the process, and the crash report has all stacks.

### The packets

`PacketTransport` is the `IJsonRpcTransport` of Melody. One JSON message is one packet of a `SOCK_SEQPACKET` socket, without a header, and its descriptors travel with it. It uses `ISeqPacketTransport`, which exists in `XenoAtom.Melody/Ipc/SeqPacketChannel.cs`.

- Sending tries at once. When the socket is full, it waits for `EpollEvents.Out`. `EPIPE` means that the packet never left: the transport reports it with `MayHaveRun = false`, and the call goes to the next connection.
- **After `ECONNRESET` it reads on until the end.** When System refuses a connection whose first call nobody has read, the kernel reports `ECONNRESET` first and gives the reason afterwards (tried).
- **The receive buffer of 64 KiB belongs to the loop, not to the connection.** The transport takes it when its socket can be read, and gives it back when the socket is empty. So 20 connections need one buffer.
- A contract with `MaxAttachments = 0` tells the kernel to refuse descriptors (`SO_PASSRIGHTS`, new in `UnixSocket`).
- `OwnedFdConverter` writes `{"$fd":0}`. It is registered once for all contracts: `[assembly: JsonRpcAttachment(typeof(OwnedFd), typeof(OwnedFdConverter))]`.

### What the build writes

```mermaid
flowchart LR
    C["Clock.Contracts"] -->|"generator of XenoAtom.JsonRpc"| D["Client, dispatcher,<br/>sample.clock.openrpc.json"]
    S["Clock.Service"] -->|"generator of Melody"| R["Start code"]
    S -->|"compiled"| A["Clock.Service.dll"]
    A --> T["Task of the SDK"]
    D --> T
    T --> J["service.json"]
```

**The generator** (`XenoAtom.Melody.Services.Generators`) replaces reflection:

```csharp
internal sealed class ClockServiceInfo : MelodyServiceInfo<ClockService>
{
    public override ClockService Create(ServiceContext context) => new(context, context.Melody.Open<ISampleNetwork>());

    public override bool Serve(JsonRpcConnection connection, ClockService service, string contract, int version)
    {
        if (contract != "sample.clock" || version != 1) return false;
        connection.Serve<IClock>(service);
        return true;
    }

    [ModuleInitializer]
    internal static void Register() => MelodyServiceInfo<ClockService>.Register(new ClockServiceInfo());
}
```

It also reports mistakes: `MEL001` two services in one project · `MEL002` constructor parameter that is not possible · `MEL003` call that blocks the loop (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`, `Thread.Sleep`, `Task.WaitAll`) · `MEL004` `Open<T>()` for a contract that is not in the constructor · `MEL005` `SetConditionAsync` without `[SetsCondition]` · `MEL006` invalid id.

**The SDK** (`XenoAtom.Melody.Sdk`) makes the project short:

```xml
<Project Sdk="XenoAtom.Melody.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>MelodyService</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Clock.Contracts/Clock.Contracts.csproj" />
  </ItemGroup>
</Project>
```

- `Sdk.props` imports the one of `Microsoft.NET.Sdk`. `Sdk.targets` first turns `MelodyService` into `Exe`, sets the light settings (no concurrent garbage collector, no tiered PGO, no `EventSource`, invariant globalization, no apphost, roll forward to a newer major version), then imports the original targets. This form was tried and works.
- It adds the references to `XenoAtom.Melody.Services` and its generator, runtime async, and `InternalsVisibleTo` for `<name>.Tests`.
- Inside this repository the projects import the two files by path. The package comes with plan 8.

**The task** reads the compiled assembly with `System.Reflection.Metadata`, without loading it:

1. Find the class with `[MelodyService]` and read its attributes.
2. Its interfaces with `[MelodyContract]` are what it *provides*.
3. The contracts in its constructor are what it *uses*. `[Nullable(2)]` on the parameter means optional.
4. The table `MemberRef` names each contract method that the code calls. When the method has `[RequiresPermission]`, this permission is requested. So a developer neither forgets a permission nor asks for too much.

A prototype of these four steps gave the correct result, also with runtime async. The interfaces are read from the assemblies in `@(ReferencePath)`.

```json
{
  "format": 1,
  "id": "sample.clock",
  "version": "1.0.0",
  "entry": "Clock.Service.dll",
  "start": "boot",
  "provides": [{ "contract": "sample.clock", "version": "1.0", "hash": "sha256:6b1f…" }],
  "use": {
    "contracts": [{ "contract": "sample.network", "version": "1.0", "permissions": ["ask-time"] }]
  },
  "sets": ["clock.synchronized"],
  "limits": { "memoryMiB": 64 }
}
```

Members that are empty are left out. The C# types of this file (`ServiceManifest` and its reader) live in `XenoAtom.Melody/Services/`, because System and the builder read it too. The task compiles the same source files.

### What a client sees when the service starts again

`MelodyClient.Open<T>()` returns at once and opens nothing. The first call does. When a connection has ended, the next call opens a new one, and waits there until the new instance reads it. The rest comes with `XenoAtom.JsonRpc`:

| Open when the connection ended | What the client sees |
| :--- | :--- |
| A call that has certainly not run | Nothing: it goes to the new instance |
| A call or a stream with `[Idempotent]` | Nothing: it is asked again |
| Another call or stream | `Unavailable`, with `MayHaveRun` |
| Any call, when System refuses the connection | The reason, such as `Denied` and the missing permission |

## Steps

- [x] 1. **The library and runtime async.** `src/Directory.Build.targets` turns on runtime async as in the overview. For projects with `<UsesContracts>true</UsesContracts>` it also references `XenoAtom.JsonRpc`, in one of two ways ([below](#the-library-from-a-package-or-from-a-folder)). `MelodyRuntimeAsync` is `false` in the projects that are part of a NativeAOT program until plan 6: `XenoAtom.Linux`, `XenoAtom.Melody`, `XenoAtom.Melody.Bootstrap`, `XenoAtom.Melody.LogService`. Add `ArrayInsteadOfSpanAttribute` and the second build in `ci.yml`.
- [ ] 2. **`XenoAtom.Melody.Services`, public types only:** attributes, the two control contracts, `ServiceContext`, `IServiceStart`, `IServiceStop`, `Watched<T>`, `MelodyHost`, `MelodyClient`. From here on, the parts below work at the same time.
- [ ] 3. **The loop**, with both ways to wait, and its time provider.
- [ ] 4. **The packets:** `PacketTransport`, `OwnedFdConverter`, `UnixSocket.SetPassRights`.
- [ ] 5. **Generator and analyzers.**
- [ ] 6. **Host and client.** One internal class, `ServiceHost`, implements `IMelodyProcess` for both `MelodyHost` and `TestMachine`. `MelodyHost` returns 0 after a stop, 1 after a failure, and 2 with a message when System did not start it. An exception in `RunInBackground` is a failure: a service that runs again is better than half a service.
- [ ] 7. **`XenoAtom.Melody.Services.Testing`:** `TestMachine` with `StartAsync<T>(provide)`, `Open<T>(permissions)` (all of them by default), `WaitForConditionAsync`, `RestartAsync` (as after a crash) and `StopAsync`. Memory transports instead of sockets.
- [ ] 8. **`XenoAtom.Melody.Sdk`:** props, targets, task, and `ServiceManifest`.
- [ ] 9. **`samples/Clock`:** `Clock.Contracts`, `Clock.Service`, `Clock.Tests`, with props and targets that import those of `src/`. Add them to the solution.
- [ ] 10. **Documents.** New: `doc/02-services/01-writing-a-service.md`, a guide with the code of the sample. Changed: `doc/readme.md`, the tables of projects and namespaces in `doc/01-design/01-architecture.md`, `readme.md`.

### The library: from a package or from a folder

| `XenoAtomJsonRpcPath` | `XenoAtom.JsonRpc` comes from |
| :--- | :--- |
| Empty, the default | NuGet, with the version in `Directory.Packages.props`. GitHub builds this way. |
| A folder, such as `../../XenoAtom.JsonRpc/src/` | Its projects: a project reference to the library, its generator as an analyzer, and the import of its `buildTransitive` targets. For work on both at the same time. |

`src/Directory.Build.props` imports `src/Local.props` when this file exists. Git ignores it, so each worktree can have its own path in it.

## How it is verified

| Tests | What they check |
| :--- | :--- |
| `Clock.Tests`, on Windows | Synchronization, `Denied` without the permission `set`, a stream that shows only the latest value to a slow reader, a restart during a call and during a stream, a stop during a call |
| Loop | Order of posted work, a timer while the loop sleeps, 100,000 posts from four threads, no wake-up when it is not needed (count the `eventfd` writes) |
| Generator, analyzers, task | Each error once. The `service.json` of the clock equals a committed text. |
| Packets, on Linux | 64 KiB message, 16 descriptors, a full socket, a peer that ends, a refused connection that gives its reason. The number of open descriptors in `/proc/self/fd` is the same before and after, also with cancelled and refused calls. |
| Real process, on Linux | The test starts `dotnet Clock.Service.dll` with `LinuxSpawn` and two socket pairs, calls it, stops it, and prints the time until it was ready |

- [ ] `dotnet test -c Release` in `src` passes on Windows, and the VM of [plan 1](2026-12-22-services-01-boot-tests.md) runs the Linux tests of the new projects too.
- [ ] `dotnet build -c Release -p:MelodyRuntimeAsync=false` passes.
- [ ] The boot tests of plans 1 and 2 still pass: the image has not changed.
- [ ] Somebody who did not work on this plan writes `sample.hello` with the guide only.
- [ ] What was wrong or missing in `XenoAtom.JsonRpc` is corrected there. Then 1.0.0 is released, and all checks above pass with the package and without `Local.props`.

## Parts for sub-sessions

After step 2:

| Part | Steps | Files |
| :--- | :---: | :--- |
| Runtime | 3, 4, 6, 7 | `XenoAtom.Melody.Services`, `XenoAtom.Melody.Services.Testing`, `XenoAtom.Melody.Services.Tests`, `XenoAtom.Linux/Net/UnixSocket.cs` |
| Generator | 5 | `XenoAtom.Melody.Services.Generators` and its tests |
| SDK | 8 | `XenoAtom.Melody.Sdk`, `XenoAtom.Melody/Services/ServiceManifest*.cs` and tests |
| Sample and guide | 9, 10 | `samples/Clock`, `doc/` |

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Connection between System and a process | Two contracts of our own library | One way to talk, and it can be tested on Windows |
| Who writes `service.json` | A task that reads the compiled assembly | It sees the result of all generators and the real calls, and costs nothing while somebody types |
| Threads | One per service | Measured in a prototype: 8.8 µs for a call, against 22.9 µs with the sockets and the thread pool of .NET. Long computations go to `Task.Run`. |
| .NET Generic Host | Not used | It makes the start 5 to 6 times slower. Its names (`StartAsync`, constructor parameters) are kept, so it feels the same. |

## Risks

- **The public types are wrong in some detail.** Plans 5 to 8 use them at once. Until the first stable release of Melody they can change without `[Obsolete]`.
- **A service author blocks the loop in a way that `MEL003` does not see**, for example with synchronous file access. The warning after 100 ms shows it.

## Out of scope

- Starting a service on a machine: plan 5.
- `MelodyClient.ConnectAsync()` for apps: plan 11. From the PC: plan 8.
- `dotnet run --device`: plan 8.
