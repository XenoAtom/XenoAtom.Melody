# 01 — Writing a Service in C#

A service is a process that offers something to the other programs of the machine: the time, the network, the settings. You write a C# interface, a class and one line in `Program.cs`. The build writes the rest, and a normal test runs the service on your PC, also on Windows, without a machine.

An [image](02-service-manager.md) says which services a machine has, and what each of them can get at most.

A service has three projects. This guide builds a small clock. [`samples/Clock`](../../samples/Clock) is the complete one, which also has a [setting](#settings) and a [second version](#a-new-version) of its contract.

| Project | Contains | Who needs it |
| :--- | :--- | :--- |
| `Clock.Contracts` | The interface `IClock` and its types | The service, and each program that calls it |
| `Clock.Service` | The class `ClockService` and `Program.cs` | The machine |
| `Clock.Tests` | Normal MSTest tests | You |

## In Ten Minutes

### 1. The contract

A contract is an interface with `[MelodyContract]`: its name, and its [version](#versions-of-a-contract).

```csharp
using System.Text.Json.Serialization;

namespace Clock.Contracts;

/// <summary>The right time, also when the clock of the machine is wrong.</summary>
[MelodyContract("sample.clock", 1, Json = typeof(ClockJson))]
public interface IClock
{
    /// <summary>Gets the state of the clock.</summary>
    [Idempotent]
    Task<ClockState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Sets the time by hand, until the clock synchronizes itself again.</summary>
    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken = default);

    /// <summary>Gives the state now, then each time it changes.</summary>
    [Idempotent]
    IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken = default);
}

public sealed record ClockState(TimeSpan Offset, bool IsSynchronized);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClockState))]
public sealed partial class ClockJson : JsonSerializerContext;
```

- Names, such as `sample.clock`, have at least two words with dots between them, in lowercase letters, digits and hyphens. This is also true for services and conditions.
- Each method returns a `Task`, a `Task<T>` or an `IAsyncEnumerable<T>`, and its last parameter is a `CancellationToken`.
- `ClockJson` lists the types of the contract. When one is missing, the error of the build contains the line to add. A contract that uses only simple types, such as `string`, `int` or `DateTimeOffset`, needs neither this class nor `Json = …`.

The project `Clock.Contracts.csproj`:

```xml
<Project>
  <Import Project="../../../src/XenoAtom.Melody.Sdk/Sdk/Sdk.props" />

  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>

  <Import Project="../../../src/XenoAtom.Melody.Sdk/Sdk/Sdk.targets" />
</Project>
```

The two imports are the SDK for services, inside of this repository. A project somewhere else takes it [from a package](#5-in-a-folder-of-your-own). To follow this guide, put your three projects beside the clock, in `samples/<Name>/`: the paths are then the same. The namespaces `XenoAtom.Melody.Services`, `XenoAtom.JsonRpc` and `XenoAtom.Logging` need no `using` in a project with this SDK.

### 2. The service

The class implements the contract. Its constructor and its attributes say what it uses, and nothing else does:

```csharp
using Clock.Contracts;

namespace Clock.Service;

[MelodyService("sample.clock", Start = ServiceStart.Boot)]
[SetsCondition("clock.synchronized")]
[ServiceLimits(MemoryMiB = 64)]
internal sealed class ClockService(ServiceContext context, TimeProvider time, ISampleNetwork network) : IClock, IServiceStart
{
    private readonly Watched<ClockState> _state = new(new(TimeSpan.Zero, IsSynchronized: false));

    // The service is ready when this method returns.
    public Task StartAsync(CancellationToken cancellationToken)
    {
        context.RunInBackground(SynchronizeAsync);
        return Task.CompletedTask;
    }

    public Task<ClockState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    public Task SetTimeAsync(DateTimeOffset now, CancellationToken cancellationToken) => SetAsync(now, isSynchronized: false, cancellationToken);

    public IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken) => _state.WatchAsync(cancellationToken);

    // The network may come late, go away and come back. Nothing waits for it.
    private async Task SynchronizeAsync(CancellationToken stopping)
    {
        await foreach (NetworkState state in network.WatchStateAsync(stopping))
        {
            if (state.IsOnline) await SetAsync(await network.AskTimeAsync(stopping), isSynchronized: true, stopping);
        }
    }

    private Task SetAsync(DateTimeOffset now, bool isSynchronized, CancellationToken cancellationToken)
    {
        _state.Value = new(now - time.GetUtcNow(), isSynchronized);
        context.Log.Info($"The time is {now}");
        return context.SetConditionAsync("clock.synchronized", isSynchronized, cancellationToken);
    }
}
```

The whole `Program.cs`:

```csharp
using Clock.Service;

return await MelodyHost.RunAsync<ClockService>(args);
```

The project `Clock.Service.csproj` has the same two imports, and between them:

```xml
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>MelodyService</OutputType>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="../Clock.Contracts/Clock.Contracts.csproj" />
  </ItemGroup>
```

### 3. The test

`TestMachine` runs the real service, with its own thread, the real calls, permissions and JSON. Only the sockets are replaced by memory. The test provides the other services that the constructor asks for:

```csharp
[TestMethod]
public async Task Clock_IsSynchronizedWhenTheNetworkArrives()
{
    await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: _network);
    IClock clock = machine.Open<IClock>();
    Assert.IsFalse((await clock.GetStateAsync()).IsSynchronized);

    _network.GoOnline();

    await machine.WaitForConditionAsync("clock.synchronized");
    Assert.IsTrue((await clock.GetStateAsync()).IsSynchronized);
}
```

`_network` is a `FakeNetwork`, a class of the test that implements `ISampleNetwork`. The project `Clock.Tests.csproj` is a normal one:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="MSTest" />
    <ProjectReference Include="../Clock.Service/Clock.Service.csproj" />
    <ProjectReference Include="../../../src/XenoAtom.Melody.Services.Testing/XenoAtom.Melody.Services.Testing.csproj" />
  </ItemGroup>
</Project>
```

The file with the tests needs `using XenoAtom.Melody.Services.Testing;`, and `using XenoAtom.JsonRpc;` for a [test of an error](#errors). The class of a service is `internal`, and the tests see it when their project is called `Clock.Tests` or `Clock.Service.Tests`.

```sh
dotnet test samples/Clock/Clock.Tests
```

### 4. What the build writes

`service.json` appears beside the assembly. It tells the machine what the service offers and what it asks for. You never edit it:

```json
{
  "format": 1,
  "id": "sample.clock",
  "version": "1.0.0",
  "entry": "Clock.Service.dll",
  "start": "boot",
  "provides": [
    {
      "contract": "sample.clock",
      "version": "1.0",
      "hash": "sha256:40860a06e99d3fa63e4ae73bc5d9b6b2960b13e045b9036e563f372e823fa249",
      "permissions": {
        "set": "restricted"
      }
    }
  ],
  "use": {
    "contracts": [
      {
        "contract": "sample.network",
        "version": "1.0",
        "permissions": [
          "ask-time"
        ]
      }
    ]
  },
  "sets": [
    "clock.synchronized"
  ],
  "limits": {
    "memoryMiB": 64
  }
}
```

- `version` is the `<Version>` of the project.
- The permission `ask-time` is there because the code calls `AskTimeAsync`, which needs it. The build finds each such call, also in the libraries that the service brings along. So you neither forget a permission nor ask for too much.

### 5. In a folder of your own

Outside of this repository, the SDK is a package, and its name replaces the two imports. Its version is also in `$(MelodyPackageVersion)`, for the other packages of Melody:

```xml
<Project Sdk="XenoAtom.Melody.Sdk/1.0.0">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>MelodyService</OutputType>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="XenoAtom.Melody.Contracts" Version="$(MelodyPackageVersion)" />
  </ItemGroup>
</Project>
```

| Package | Contains |
| :--- | :--- |
| `XenoAtom.Melody.Sdk` | The build of a service. It brings `XenoAtom.Melody.Services` and `XenoAtom.JsonRpc` along |
| `XenoAtom.Melody.Contracts` | The contracts of the services of Melody, such as `INetwork` |
| `XenoAtom.Melody.Services.Testing` | `TestMachine`, for the project with the tests |

No package is published yet. `dotnet pack src -c Release -o <folder>` makes them, and the `nuget.config` of your project then names this folder as a source.

### 6. On a machine

`dotnet run --device melody-vm` builds the service and runs it on a machine, without a new image. [Developing From the PC](04-from-the-pc.md) shows the whole path. With `dotnet watch`, a file that you save changes [the running service](07-hot-reload-and-profilers.md#hot-reload).

What a service writes to `Console` goes nowhere. Use `context.Log`: its messages are in the log of the machine, and `dotnet run` shows them.

### 7. As a package

`dotnet pack` makes one file of the service, a NuGet package that a machine can keep:

```sh
dotnet pack -c Release
```

```text
Sample.Clock.1.2.0.nupkg
├── Sample.Clock.nuspec                        The type MelodyService, and no dependencies
└── melody/
    ├── service.json                           As the build wrote it
    ├── contracts/sample.clock.openrpc.json    The description of each contract that the service offers
    └── app/                                   The program and its own libraries
```

- **The id of the package is the id of the service.** Leave `<PackageId>` out: `sample.clock` becomes `Sample.Clock`. When the name of the assembly is the id, as `XenoAtom.Clock` for `xenoatom.clock`, its spelling is used. Upper and lower case make no difference.
- **`<Version>` is the version of both.** Write three numbers, such as `1.2.0` or `1.2.0-beta.1`, because NuGet changes `1.2` into `1.2.0`.
- **One package is for all machines**, x64 and ARM64. So the project has no `<RuntimeIdentifier>`. A native library comes from its NuGet package, in `runtimes/<rid>/native`.
- `app/` has what `dotnet publish` would write, without symbols and without the libraries that each machine has, such as `XenoAtom.Melody.Services`. The program runs with the ones of the machine, also after an update of its image. [`Framework.txt`](../../src/XenoAtom.Melody.Sdk/Sdk/Framework.txt) lists them.
- The program needs no other package on the machine. Programs that call the service need its contracts, so pack `Clock.Contracts` too: it is a normal library.

`melody install <folder of the project>` packs the service and installs it, see [The Tools](05-packages-and-updates.md#the-tools).

The projects in `samples/` have `<IsPackable>false</IsPackable>`. To try it with the clock, add `-p:IsPackable=true`.

## The Life of a Service

| Moment | What happens |
| :--- | :--- |
| Start | The constructor runs, then `IServiceStart.StartAsync` if the class has it. When it returns, the service is ready and gets its first call. When it fails, the start has failed. |
| Work | Calls arrive. `context.RunInBackground` runs work beside them. |
| Stop | The clients are disconnected, and all tokens are cancelled. The calls and the work in the background have two seconds to end. Then `IServiceStop.StopAsync` runs, which can still call other services, then `Dispose`. |
| Failure | An exception in `RunInBackground` or in an `async void` method ends the process, and System [starts it again](02-service-manager.md#the-life-of-a-process): a service that starts again is better than half a service. An exception in a call ends only this call. |

- **Do not wait for another service in `StartAsync`.** Use `RunInBackground`. The machine starts faster, and it works when the other service does not.
- **Only a stop runs `StopAsync` and `Dispose`.** A crash, a failure and a start that failed do not. So nothing important may depend on them.
- The process ends with the code 0 after a stop and 1 after a failure. It is 2 when somebody starts the program by hand, which only prints a hint.

## One Thread

A service has one thread. **Two methods never run at the same time**: between two `await`, nothing else changes a field. Most services need no lock.

The other side of it: code that takes long holds up everything else. This is a computation, a `Thread.Sleep`, or the synchronous access to a large file. Reading or writing a few KiB is fine. Give the rest to `Task.Run`:

```csharp
byte[] hash = await Task.Run(() => ComputeHash(file), cancellationToken);
_hashes.Add(name, hash);   // On the thread of the service again
```

- Calls overlap at an `await`. So check a field again after an `await`, when another call can have changed it. Two calls can also write the same file at the same time with `WriteAllTextAsync`, but not with `WriteAllText`.
- **The clients take turns.** In one turn, the service reads at most 64 messages of a client and works on them for about 0.5 ms, over all its connections and [objects](#objects) together. Answers that had to wait because the client did not read count too. The rest waits for a later turn, so a client that sends too much holds up only itself. While the service is behind with the code after an `await`, it reads one message of a client in a turn. This is a limit and no delay: when nobody else has something to do, the next turn begins at once.
- **Taking turns does not help against a method that computes for long.** Nothing interrupts a method, so all clients of its service wait until its next `await`.
- Do not write `ConfigureAwait(false)` in the class of a service: the code after it is on another thread.
- Something that blocks the service for 100 ms or more is a warning in the log. In a development image and in a test, it has the name of the method.
- The garbage collector does most of a full collection while the service runs. A service that keeps very little in memory and hardly allocates can do without the thread for it, with `<ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>` in its project. A full collection then stops the service until it ends, which takes longer the more it keeps: 4 ms with 16 MiB and 19 ms with 48 MiB on a fast PC.
- Use the parameter `TimeProvider`, or `context.Time`, for everything that waits: `Task.Delay(delay, time, cancellationToken)`. A test can then move the time.

## What a Service Asks For

The service needs exactly one constructor that is `public`, `internal` or `protected internal`, so the generated code can create it. Other constructors are ignored.

A constructor parameter can be:

| Parameter | What it is |
| :--- | :--- |
| `ServiceContext` | The id, the log, the state directory, the token `Stopping`, `RunInBackground`, the conditions |
| `TimeProvider` | The clock. Its timers fire on the thread of the service. |
| A contract, such as `ISampleNetwork` | Another service |
| A contract with a question mark, such as `INames?` | Another service, or `null` when the machine does not have it |
| `MelodyClient` | The same as `context.Melody`, for [several calls at once](#several-calls-at-once) |
| A record with `[MelodySettings]`, such as `ClockSettings` | What somebody can set from outside: the [settings](#settings) |

The attributes of the class ask for the rest. A service gets nothing that it does not ask for:

| Attribute | Meaning |
| :--- | :--- |
| `[MelodyService("id", Start = ServiceStart.Boot)]` | The id of the service. It starts with the machine, or with `ServiceStart.Demand`, the default, at the first call. |
| `[UseStateDirectory]` | A private directory that stays when the service starts again or is updated. See [Files That Stay](#files-that-stay). |
| `[UseNetwork(Listen = [443])]` | The network of the machine, and the ports to listen on |
| `[UseDevice("input")]` | A class of devices: `input`, `disks`, `gpu` or `display`. With `ReadWrite = true` also to write, which `gpu` and `display` always need |
| `[UseProgram("mke2fs")]` | A program of the image, in `/sbin`. Start it with `System.Diagnostics.Process`: it has the rights of the service, but none of its connections. |
| `[UseKernelRight(KernelRight.SetTime)]` | One privilege of the kernel |
| `[UseAllContracts]` | Every contract of the machine with every permission, for a service that passes the calls of others on. Only a development image can grant it. |
| `[SetsCondition("clock.synchronized")]` | The service may set this condition with `context.SetConditionAsync` |
| `[WaitFor("time.synchronized")]` | The service starts only when this condition is true. Rarely needed: a call to another service waits by itself. |
| `[ServiceLimits(MemoryMiB = 64)]` | Also `Processes`, `CpuPercent` and `OpenFiles`. What is not set has the default of the image. |

## Settings

A value that depends on the product or on the place of the machine is a setting. The settings of a service are a record with `[MelodySettings]`:

```csharp
/// <summary>Where the clock gets the time from.</summary>
[MelodySettings("sample.clock", SettingRisk.None, Json = typeof(ClockSettingsJson))]
internal sealed record ClockSettings
{
    /// <summary>Whether the clock takes the time from the network. Without it, somebody has to set the time by hand.</summary>
    public bool UseNetwork { get; init; } = true;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClockSettings))]
internal sealed partial class ClockSettingsJson : JsonSerializerContext;
```

The service gets the record as a parameter of its constructor:

```csharp
internal sealed class ClockService(ClockSettings settings, ServiceContext context, TimeProvider time, ISampleNetwork network) : IClock, IServiceStart
```

- **The initial value of a property is its default.** It is a constant, `null`, or an empty list or dictionary (`[]`). Write a formatted default in its usual spelling, such as lower case for a hardware address. So the service also starts when nobody has set anything. The [image, the machine and the kernel command line](09-settings.md#where-a-value-comes-from) can have other values.
- **The comments are the texts that a person sees.** The build writes them into `service.json`, with the types and the limits. A property without a comment is an error.
- **The values do not change while the service runs**, unless [the service itself changes them](#the-service-changes-its-own-settings). After each other change, System starts the service again. It [tries the new values](09-settings.md#what-a-change-does) before it saves them, so a service must not be ready when it does not work with its settings.
- **Never store a secret in an ordinary setting.** A client with [the permission `melody.settings/read`](09-settings.md#who-may-do-what) can read the settings of every service. Only the type [`Secret`](#a-password) hides its value.
- **The risk says what a wrong value can break** outside of the service: `None`, `LosesConnection`, `LosesScreen` or `WeakensSecurity`. The last one is for values that give somebody more access to the machine. No program can change such a group alone: it [asks, and a person allows the change](09-settings.md#ask-a-person).
- The record and its enums belong to the project of the service, because the build reads their comments and initial values from the source.

### What a setting can be

| Type | In a text |
| :--- | :--- |
| `bool`, a number, a `string` or an enum. With a question mark, it can also be `null`. | `true`, `4.5`, `Europe/Paris` |
| A list of these, such as `string[]` | With commas: `10.0.0.1,10.0.0.2`. An empty text is an empty list. |
| `Dictionary<string, T>`, where `T` is another record | One text for each member of an entry. Only here, a member can be `required`. |
| `Secret?`, a [password](#a-password) | None. A person types it at the terminal. |

Limits belong to the type, so the service never gets a value outside of them:

| Attribute | For |
| :--- | :--- |
| `[Range(1, 24)]` | A number |
| `[StringLength(40)]` | A text |
| `[MaxCount(4)]` | A list or a dictionary |
| `[TextFormat(TextFormat.IPAddress)]` | A text, or each one of a list. The formats are `IPAddress`, `IPv4Address`, `IPv4Prefix`, `HostAndPort`, `HardwareAddress`, `MachineName` and `TimeZone`. The service gets each value in one spelling, such as `fd00::1` for `FD00:0::1`. |
| `[KeyFormat(TextFormat.HardwareAddress)]` | The keys of a dictionary |

A list of objects is a dictionary, because the key of an entry keeps its meaning when others are added or removed. [`NetworkSettings`](../../src/XenoAtom.Melody.NetworkService/NetworkSettings.cs) has the network cards by their hardware address. All types and rules are in the [schemas of records](https://github.com/XenoAtom/XenoAtom.JsonRpc/blob/main/doc/schemas.md) of `XenoAtom.JsonRpc`.

### A password

A password has the type `Secret`. `[BelongsTo]` names the settings that say whose password it is:

```csharp
/// <summary>The server of the account.</summary>
[TextFormat(TextFormat.HostAndPort)]
public string? Server { get; init; }

/// <summary>The name of the account.</summary>
public string Account { get; init; } = "";

/// <summary>The password of the account.</summary>
[StringLength(64), BelongsTo(nameof(Server), nameof(Account))]
public Secret? Password { get; init; }
```

The image has to allow it: `[assembly: Grant("sample.login", Uid = 991, Secrets = true)]`. **A package cannot have a password.**

- **Name everything in `[BelongsTo]` that decides who gets the password**, such as the server, the account and the kind of encryption. System [does not let one of them change](09-settings.md#what-a-password-belongs-to) while the password stays. If you forget the server, whoever can change it can send the password to a server of their own.
- **`Reveal()` gives the text.** Call it only where you need the text, and do not keep the result. `ToString()` and JSON give only `(secret)`. Nothing protects a text that you put into a log or into the message of an exception yourself, and System also logs why a service has failed.
- **`null` means that there is no password. `IsLost` means that there is one, but that System cannot give it to you.** Then `Reveal()` throws an exception. Do not go on as if nobody had ever set a password: report the problem, and wait for a person who [sets it again](09-settings.md#a-lost-password). An entry of a dictionary with a lost password does not reach the service at all.
- **`Check` never has the text**, so `Reveal()` throws an exception there too. `Check` can see whether there is a password. It has to accept a lost one, because otherwise the other values of the group do not count either.
- **A version that you deploy from the PC gets no password.** The PC can read its memory. `IsLost` is `true` there when the installed version has a password. So test the code with the [test machine](#testing), which takes `new Secret("a text of the test")` and `Secret.Lost` in its `Settings`. With a real password, only the version in the image works.
- **Nobody can profile a service while it has a password.** [Deploy a version](07-hot-reload-and-profilers.md#passwords) instead.
- The default is always `null`. There is no list of passwords, but an entry of a dictionary can have one. A group with a password cannot have the risk `WeakensSecurity`, because the question for a person cannot show the password. A password [replaces nothing and cannot be replaced](#changes-of-a-setting), so a person sets it again after such a change.

[Passwords](09-settings.md#passwords) says where the text can be, and what protects it there.

### What the types cannot say

When two values have to fit together, the record implements `ICheckSettings`:

```csharp
public void Check(SettingProblems problems)
{
    foreach ((string card, FixedAddress entry) in Cards)
    {
        if (entry.HasWrongGateway()) problems.Add("This cannot be the router of the card.", "cards", card, "gateway");
    }
}
```

- The method looks only at the values. It uses no file, no network and no clock.
- The process of the service runs it before the service starts. What it refuses [does not count](09-settings.md#where-a-value-comes-from), and the service starts without it.
- A person sees the text of the problem beside the name of the setting, so the text repeats neither the value nor the key of an entry. System shows at most 16 problems of a group, and at most 200 characters of each one.

### Several groups

The settings of one record are a group. A service can have several groups, and gets each one as a parameter of its own. The name of a group is the id of the service, or this id and one more word, such as `sample.clock.display`. All groups travel in one message. The limit is 48 KiB for the groups together, including names and JSON escapes.

To test a service with other values than the defaults, give the record to the [test machine](#testing). It checks the defaults first, then the values you supply. A refusal fails the test instead of starting the service with another value:

```csharp
var options = new TestMachineOptions { Provide = [_network], Settings = [new ClockSettings { UseNetwork = false }] };
await using TestMachine machine = await TestMachine.StartAsync<ClockService>(options);
```

### Live settings

After a change, System starts the service again with the new values. This is right for most services: they are small, and start in a moment. When a new start costs people something, such as all their windows, the service can use other values while it runs. Declare the group with `IsLive`, and implement `IUseSettings<T>` in the class of the service:

```csharp
[MelodySettings("sample.lamp", SettingRisk.None, IsLive = true, Json = typeof(LampJson))]
public sealed record LampSettings
{
    /// <summary>How bright the lamp is, in percent.</summary>
    [Range(1, 100)]
    public int Brightness { get; init; } = 80;
}

[MelodyService("sample.lamp")]
public sealed class LampService(LampSettings settings) : IUseSettings<LampSettings>, IServiceStart
{
    public Task StartAsync(CancellationToken cancellationToken) => ShineAsync(settings.Brightness, cancellationToken);

    public Task UseSettingsAsync(LampSettings settings, CancellationToken cancellationToken) => ShineAsync(settings.Brightness, cancellationToken);
}
```

- **The end of the method says that the service uses the values**, so do not end it before that is true. It has 10 seconds. When it throws an exception, the person who made the change sees its message. Do not include passwords. The log shows the exception type and stack without the message.
- **The values can go back.** They are on trial like those of each other change. When the trial fails, the same method [gets the old values](09-settings.md#live-groups), also after an exception or when it has needed too long. `context.SettingsSaved` tells when the new ones are saved.
- **So the method has to find its way back from a change that is only half done.** Do not compare the new values with those of the last call to decide what there is to do, because that call may not have finished. Compare them with what the service really uses. When the method does not use the old values within 10 seconds either, System starts the service again with them.
- **The method runs on the event loop**, after `StartAsync` has ended, and never twice at the same time. Its token ends when System no longer waits for it, or when the service stops. End the method then, because the old values wait for that.
- **A new start stays possible.** The constructor still gets the first values. Only a new process can receive a new password or get one back. Both ways of applying settings must lead to the same state.
- In a test, `UseSettingsAsync` of the [test machine](#testing) gives the service other values, and a second call brings the old ones back.

The analyzer [`MEL012`](#errors-of-the-build) checks that the declaration and the class fit together.

### The service changes its own settings

An app of a service can have a page for its settings. The service then changes them with `ServiceContext`, and uses the new values at once:

```csharp
public Task<SettingProblem[]> SetServersAsync(string[] servers, string changeId, CancellationToken cancellationToken) =>
    context.ChangeSettingsAsync<ClockSettings>(new ServiceSettingsChange(SettingEdit.Set("servers", new JsonArray([.. servers]))) { Id = changeId, Reason = "Changed in the app." }, async (changed, stopping) =>
    {
        await ConnectAsync(changed.Servers, stopping);
        _settings = changed;
    });
```

- **System checks the change first**, as [each other one](09-settings.md#changes-by-the-service-itself). The method returns the problems, and then nothing has changed.
- **The function gets the new values** and has 10 seconds to use them. When it throws an exception, the one who has asked for the change can see its message. After an exception, after more than 10 seconds or when the trial fails later, the old values come back. A [live group](#live-settings) gets them with `UseSettingsAsync` in the same process, as soon as the function has ended. Any other service starts again with them.
- **The values are saved 3 seconds later**, when the service still works. `context.SettingsSaved` tells when. With the risk `LosesConnection` or `LosesScreen`, the change also needs a confirmation. For this, the app chooses 128 random bits as the `Id`, follows the change with `WatchChangeAsync` of `melody.settings`, and calls `ConfirmAsync` there. It needs no permission for it, only the contract. The service cannot confirm the change itself.
- **Check what a person types before you ask.** A service can ask for 10 changes, and then for one more every 5 minutes. A change that System refuses counts too, so typing errors can use them up.
- The service cannot set a password or change another service's settings. A version deployed from the PC cannot change any settings.
- A running service can keep a password it already has. If the change would make a lost password usable again, System refuses it. Use `melody settings set` to make the change with a restart.
- In a test, the [test machine](#testing) checks the change and gives the values. `SaveSettingsAsync` saves them, and `RestartAsync` without it brings the old ones back.

### Changes of a setting

A machine keeps what somebody has set, also when a new version of the service comes. So publish the settings as you [publish a contract](#versions-of-a-contract), and commit the file `contracts/sample.clock.schema.json`:

```sh
dotnet build samples/Clock/Clock.Service -p:UpdateContracts=true
```

From then on, the build compares the record with this file:

| Change | Result |
| :--- | :--- |
| A new setting, a new value of an enum, a wider limit, another default | `JRPC102`, until you publish again. Look at a new default with care: it changes each machine where nobody has set the value. |
| A setting gets or loses `[ReplacedBy]`, or a published setting with this mark is removed | `JRPC102`, until you publish again. Without the old setting, each machine that still uses it [loses the value](09-settings.md#replaced-settings). |
| Another setting is removed or renamed, or a setting has another type, a tighter limit or another format | `JRPC101`. A value on a machine would be lost, so keep the setting, and let a newer one replace it. |

A setting that needs another name or another type stays as it is. Declare a newer one beside it, and convert the old value:

```csharp
internal sealed record ClockSettings : IReplaceSettings<ClockSettings>
{
    /// <summary>The time servers. The sources replace them.</summary>
    [ReplacedBy(nameof(Sources)), MaxCount(8)]
    public string[] Servers { get; init; } = [];

    /// <summary>The time sources, by their address.</summary>
    [MaxCount(8)]
    public Dictionary<string, ClockSource> Sources { get; init; } = [];

    public static ClockSettings Replace(ClockSettings old) =>
        new() { Sources = old.Servers.Distinct().ToDictionary(static server => server, static _ => new ClockSource()) };
}
```

- **The service uses only the new setting.** The old setting has its default when the service starts. System [finds the old values](09-settings.md#replaced-settings) and asks the process to convert them. Reading does not change the file.
- System calls `Replace` separately for each new setting that needs a conversion. The argument contains only the old values for that setting. All other properties have their defaults. Return a record with the new value. System checks that value against the schema and ignores the rest of the result.
- `Replace` follows the rules of `Check`, and `Check` gets its result with the other values. If `Replace` throws, the old value does not count, and the service starts with the value of the source below.
- Several old settings can name the same newer one. One old setting cannot become several, because nobody could say what a reset of one of them does.
- When something replaces `Sources` later, `Servers` names this newest setting too.
- Keep an old setting for at least a year and for one release. Never use its name for something else.
- To test the conversion, give the old settings to the [test machine](#testing). A record cannot distinguish an explicit default from an omitted property. For an old setting or its replacement, `TestMachine` treats only a value that differs from its default as set. A failed conversion fails the test.

## Files That Stay

With `[UseStateDirectory]` on the class, `context.StateDirectory` is the path of a directory that exists and belongs to this service only. Read your files in `StartAsync`, and write them when something changes, because a crash runs no code:

```csharp
private string CountFile => Path.Combine(context.StateDirectory, "count");

public async Task StartAsync(CancellationToken cancellationToken)
{
    if (File.Exists(CountFile)) _count = long.Parse(await File.ReadAllTextAsync(CountFile, cancellationToken), CultureInfo.InvariantCulture);
}

private void SaveCount()
{
    // The rename replaces the file in one step. So a crash leaves the old number or the new one, never a half of it.
    string temporary = CountFile + ".tmp";
    File.WriteAllText(temporary, _count.ToString(CultureInfo.InvariantCulture));
    File.Move(temporary, CountFile, overwrite: true);
}
```

This is safe when the service crashes. After a loss of power, the last change can be missing or the file can be empty, so handle a file that you cannot read.

## Permissions

`[RequiresPermission("set", PermissionLevel.Restricted)]` on a method of a contract makes the permission `sample.clock/set`. It is checked before the parameters are read, so the code of the service does nothing for it. Without the attribute, each program that may open the contract can call the method.

| Level | For | Who agrees |
| :--- | :--- | :--- |
| `Normal` | Harmless | Nobody has to |
| `Sensitive` | Shows something private, such as the messages of other services | The person who installs the program |
| `Restricted` | Changes the machine, such as its clock | Only for a program from an owner that the machine trusts |
| `Development` | Tools of developers | Exists only in a development image |

`ServiceCaller.Current` says in a method who calls: `Component`, `User` and `Permissions`. No message of the caller can change it. Read it when an answer depends on the caller.

## Calling Other Services

A client is an object with the interface of the contract. It never needs a `Dispose`, and it never has to be opened again: the first call connects it, and also starts a service with `ServiceStart.Demand`. When the other service starts again, the client uses its new process:

| Open when the other process ended | What you see |
| :--- | :--- |
| A call that has certainly not run | Nothing. It goes to the new process. |
| A call or a stream with `[Idempotent]` | Nothing. It is asked again. |
| Another call or stream | `Unavailable`. `MayHaveRun` is `true` when it may have run. |
| Any call, when the machine refuses the connection | The reason, for example `Denied` and the missing permission |

So put `[Idempotent]` on each method of your contract that can run twice without harm: usually everything that reads. An idempotent stream has to begin with the current state.

A call goes to a new process only once, and a stream once until its next value. A second end of the process is `Unavailable`. So a call that crashes each process it reaches does not go on for ever.

**A call has 10 seconds**, then it fails with `DeadlineExceeded`. `[Deadline(60)]` on the method changes it for all callers. The time also runs while the other service starts. Waiting for the next value of a stream has no limit.

### States that change

Do not make clients ask again and again. Keep the state in a `Watched<T>`, and return `WatchAsync` from a method of the contract, as the clock does. Each reader gets the state now, then the new one after a change. A slow reader gets only the latest state, so it never holds up the service. `T` is best a record: setting an equal state does nothing.

### Several calls at once

Calls in a group leave in one message for each service. It saves time when a method needs several answers:

```csharp
Task<DateTimeOffset> now;
Task<string> name;
using (context.Melody.BeginGroup())
{
    now = network.AskTimeAsync(cancellationToken);
    name = names.GetAsync(cancellationToken);
}
return $"{await name}: {await now}";
```

- **The answers come together too.** A slow call holds back those of the others, also beyond their deadlines, so only put calls together that end soon.
- Each call succeeds or fails alone. When one fails, the others have still happened.
- There must be no `await` inside of the `using`: the calls leave at its end, so it would wait for itself. The group notices this mistake, and its calls fail.

### File descriptors

An open file, a socket or shared memory travels as an `OwnedFd` (`XenoAtom.Melody.Linux`). The contract says how many one call can carry: `[MelodyContract("…", 1, MaxAttachments = 1)]`.

- **As a parameter**, the descriptor still belongs to the caller. The method gets a copy, and disposes it.
- **As a result**, it goes to the caller for good, who disposes it. The service must not use it any more.

`context.KeepAsync(name, descriptor)` gives System a copy to hold. The next process of the service finds it with `context.TakeDescriptor(name)`, also after a crash, and also when it is [another version](04-from-the-pc.md#what-a-deployment-does). When the service is stopped, System closes it. Shared memory that System holds still counts for the memory limit of the service. A connection to another service cannot be kept: it ends with the process.

### Objects

A method can return something that stays in the service and that the client goes on using, such as an open book. It is an interface with `[MelodyObject]`, and the contract needs a `MaxAttachments` of at least 1:

```csharp
[MelodyContract("sample.library", 1, MaxAttachments = 1)]
public interface ILibrary
{
    Task<IBook> OpenAsync(string title, CancellationToken cancellationToken = default);
}

[MelodyObject]
public interface IBook : IAsyncDisposable
{
    Task<string> ReadPageAsync(int number, CancellationToken cancellationToken = default);
}
```

The service returns a new instance of a class that implements `IBook`. The client disposes what it gets:

```csharp
await using IBook book = await library.OpenAsync("Momo");
string page = await book.ReadPageAsync(5);
```

- **Each object has a connection of its own.** When it ends, for whatever reason, `DisposeAsync` of the instance is called once, on the thread of the service. So nothing stays behind when a client crashes.
- **It ends with the process of the service.** Its calls then fail with `Unavailable`, and never go to the new process. Ask the contract, whose client goes on working, for a new object.
- The methods can have the same attributes as those of a contract. `[RequiresPermission("write", …)]` in `IBook` is the permission `sample.library/write`.
- To end an object from the service, call `JsonRpcConnection.Current!.CloseAsync(reason)` in one of its methods. The client gets the reason.
- A client can open several connections to a service, and have [96 connections and objects](#limits) in all. When an object costs much, count those of each `ServiceCaller.Current.User`, and refuse one more with `Exhausted`.

## Errors

Throw a `JsonRpcException` for an error that the caller should understand. The message goes to the caller, so it must not contain a secret:

```csharp
throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no network '{name}'.");
```

| Code (`JsonRpcErrorCodes`) | Meaning | Who throws it |
| :--- | :--- | :--- |
| `InvalidParams` | A parameter is missing or wrong | You, and the library |
| `NotFound` | What the caller named does not exist | You |
| `WrongState` | Not possible at the moment | You |
| `Exhausted` | A limit was reached | You, and the library |
| `Denied` | The permission in `Permission` is missing | The library |
| `DeadlineExceeded`, `Unavailable` | Too slow, or the connection has ended. See `MayHaveRun`. | The library |
| `InternalError` | An exception that nobody expected | The library |
| 1 and above | The errors of your contract. Make constants for them in the project of the contract. | You |

**Every other exception becomes `InternalError`.** The caller gets only a `Reference`, and the log of the service has the exception with the same reference. This is also true for the `JsonRpcException` of another service that your method called: catch it, and throw one that makes sense to your own caller.

**The caller catches the same `JsonRpcException`**, with its `Code`, its `Message` and the missing `Permission`. So a test of a refusal is:

```csharp
IClock visitor = machine.Open<IClock>(permissions: []);
JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => visitor.SetTimeAsync(time));
Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
Assert.AreEqual("sample.clock/set", exception.Permission);
```

## Versions of a Contract

A contract can change freely until it is published. To publish it, write its description to `contracts/sample.clock.openrpc.json` in its project, and commit the file:

```sh
dotnet build samples/Clock/Clock.Contracts -p:UpdateContracts=true
```

From then on, the build compares the interface with this file:

| Change | Result |
| :--- | :--- |
| A new method, a new optional parameter, a new member in an answer | `JRPC102`, until you raise `Minor`: `[MelodyContract("sample.clock", 1, Minor = 1)]` |
| Something is removed or renamed, has another type or needs another permission, or `[Idempotent]` is gone | `JRPC101`. It needs a [new version](#a-new-version). |
| **A new value of an enum, or a new derived type, in an answer** | `JRPC101` too, because an older client cannot read it. In a parameter it is only `JRPC102`. |

So use an enum in an answer only when its values will never change. For a set that grows, use a `string` and document its values.

### A new version

A new version is a second interface with the same name and the next number. Here, the state says where the time comes from, and no longer only whether it is the network:

```csharp
[MelodyContract("sample.clock", 2, Json = typeof(ClockJson))]
public interface IClock2
{
    [Idempotent]
    Task<ClockState2> GetStateAsync(CancellationToken cancellationToken = default);

    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken = default);

    [Idempotent]
    IAsyncEnumerable<ClockState2> WatchStateAsync(CancellationToken cancellationToken = default);
}

public sealed record ClockState2(TimeSpan Offset, string Source);
```

The class implements both, until no program uses the old one. One process then serves the clients of both:

```csharp
internal sealed class ClockService(ServiceContext context, TimeProvider time, ISampleNetwork network) : IClock, IClock2, IServiceStart
{
    private readonly Watched<ClockState2> _state = new(new(TimeSpan.Zero, Source: "machine"));

    public Task<ClockState2> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    // The same in both versions, so one method is enough.
    public Task SetTimeAsync(DateTimeOffset now, CancellationToken cancellationToken) => SetAsync(now, "hand", cancellationToken);

    Task<ClockState> IClock.GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(ToVersion1(_state.Value));

    private static ClockState ToVersion1(ClockState2 state) => new(state.Offset, IsSynchronized: state.Source == "network");
```

- **Keep only the state of the new version**, and make the old one from it. Two states would differ one day.
- **For the machine, the two versions are two contracts.** `service.json` lists both, and a client gets the one of the interface in its constructor. A test opens them with `machine.Open<IClock>()` and `machine.Open<IClock2>()`.
- Where a name has to say the version, it is `sample.clock.v2`: in the full name of a method, `sample.clock.v2/setTime`, and in the file `contracts/sample.clock.v2.openrpc.json`.
- **A permission has no version.** `sample.clock/set` is the name in both, and a [grant](02-service-manager.md#grants) for it is for both. So a permission that allows more than before needs a new name.
- Within one version, a client needs at least the `Minor` that it was built with. The [build of the image](02-service-manager.md#errors-of-the-image) and the installation of a package check it, and no call does.

## Apps

An app is a program that offers nothing to others, such as one with a window. It has a normal `Main`, and an attribute of the assembly instead of a class:

```csharp
[assembly: MelodyApp("sample.hello")]
[assembly: UseStateDirectory]

await using MelodyClient melody = await MelodyClient.ConnectAsync();
IClock clock = melody.Open<IClock>();
await foreach (ClockState state in clock.WatchStateAsync(melody.Stopping)) Console.WriteLine(state);
```

- The project has the output type `MelodyApp`. The build writes its `service.json` too, with `"kind": "app"`. It finds the contracts in the calls of `Open` and `OpenIfAvailable`, also in the libraries that the app brings along.
- `ConnectAsync` comes first. System has started the process, and the app is ready with this call. A thread of its own then answers System, so the code of the app can do with its threads what it wants.
- Each line of `Console.WriteLine` is a message in the log, and each one of `Console.Error` a warning. `LogManager.GetLogger` works as in a service.
- All [attributes](#what-a-service-asks-for) for a class can be on the assembly, except `[SetsCondition]`.
- `melody.Stopping` is cancelled when System wants the app to end. It then has 5 seconds. The `OperationCanceledException` of this token needs no `catch`: it ends the app normally.
- An app may end when it has nothing more to do, with the exit code 0. What happens after a crash is in [The Life of a Process](02-service-manager.md#the-life-of-a-process).
- `melody.StateDirectory` is the private directory.

Put the code of the app into a method that gets the `MelodyClient`, so a test can call it:

```csharp
await using TestMachine machine = await TestMachine.StartAsync(new FakeClock());
await using MelodyClient melody = await machine.ConnectAppAsync();
await HelloApp.RunAsync(melody);
```

### Apps on the screen

An app that shows something references `XenoAtom.Melody.Surfaces`. This is a complete one, which draws with the CPU:

```csharp
await using MelodyClient melody = await MelodyClient.ConnectAsync();
await using AppSurface surface = await AppSurface.CreateAsync(melody, new SurfaceOptions("Blue"));
using var swapchain = new PixelSwapchain(surface);

bool isOpen = true;
while (isOpen)
{
    if (await swapchain.BeginAsync() is { } frame)  // Waits for the screen, or for an event.
    {
        frame.Pixels.Fill(0x336699);                // 0xRRGGBB
        swapchain.Present();
    }
    while (surface.TryReadEvent(out SurfaceEvent? e)) isOpen &= e is not { CloseRequested: true };
}
```

With the GPU, a `MelodySwapchain` takes the place of the `PixelSwapchain`. It is a `Swapchain` of `XenoAtom.Graphics`, and the app needs `[assembly: UseDevice("gpu", ReadWrite = true)]`:

```csharp
using GraphicsDevice device = AppGraphics.CreateDevice(surface);
using var swapchain = new MelodySwapchain(device, surface);
```

`Acquire` returns `SwapchainStatus.Timeout` where `BeginAsync` gives no frame: there is an event to read. The app draws nothing in this turn and goes on with its loop, as [`Cube.Draw`](../../src/XenoAtom.Melody.DemoApp/Cube.cs) does. Without a GPU, the same code draws with the CPU, straight into the memory that the display reads.

- **The size** is the one of the screen, and it can change. The next frame has the new size, so ask the frame or the swapchain for it each time. An app that draws only after a change also draws after a `Resized`.
- **The speed** is the one of the screen. An app behind another one waits in `BeginAsync` or `Acquire`, and uses no CPU time.
- **Events:** each `SurfaceEvent` has one member that is set, such as `Key`, `Pointer` or `HasFocus`. `TryReadEvent` is for one loop that draws and reads. An app that draws only after a change reads with `ReadEventsAsync` in one task and draws in another, as [`DashboardApp`](../../src/XenoAtom.Melody.Dashboard/DashboardApp.cs) does.
- **The cursor** is an arrow until the app chooses another one with `SetCursor`, see below. The app can call it with each event: when nothing changes, it sends nothing.
- **When the display starts again,** the surface connects by itself and shows the last image and the last cursor. The keys that were down go up, and the app sees at most a `Resized`.
- **At the end,** `CloseRequested` asks the app to end. `Escape` is a normal key.

The app says what the cursor means, and the [display](06-display-and-input.md#the-cursor) decides how it looks. An app can also draw one:

```csharp
surface.SetCursor(isOverButton ? CursorShape.Hand : CursorShape.Arrow);
surface.SetCursor(CursorShape.Hidden);

// 0xAARRGGBB: a red square, half transparent. Its middle is the hotspot, which is where the user points.
uint[] pixels = new uint[9 * 9];
Array.Fill(pixels, 0x80FF0000);
surface.SetCursor(pixels, width: 9, height: 9, hotspotX: 4, hotspotY: 4);
```

## Testing

| `TestMachine` | What it does |
| :--- | :--- |
| `StartAsync<T>(provide: …)` | Starts the service, with objects that implement the contracts of its constructor. Without such contracts, it is `StartAsync<T>()`. |
| `StartAsync<T>(TestMachineOptions)` | Also with another clock (`Time`), [`Settings`](#settings), `StateDirectory`, `Descriptors`, `Version`, `ImageTime`, `IsDevelopment` and `Output` |
| `StartAsync(options, context => …)` | The test creates the service itself, see below |
| `Open<T>()` | A client with all permissions of the contract and of its objects |
| `Open<T>(permissions: ["sample.clock/set"])` | A client with only these. An empty list tests the refusal. |
| `Open<T>(new ServiceCaller(…))` | A client that the service sees as this caller |
| `WaitForConditionAsync`, `GetCondition` | The conditions that the service sets; they become false when it stops, fails or restarts |
| `RestartAsync` | Ends the service as a crash does, in the middle of its work, and starts it again. Its state directory and the descriptors that it kept are still there. |
| `UseSettingsAsync` | Gives a live group new values. The service has 10 seconds to use them. If it refuses or times out, the test machine sends the old values. It restarts the service if that fails too. |
| `SaveSettingsAsync` | Saves a trial after the service accepts its values. For a failed change by the service itself, the test calls `RestartAsync` if the old values cannot come back live. This lets the test see the original exception first. |
| `WaitForFailureAsync` | Waits until the service fails, and returns the exception |
| `StopAsync` | Stops the service as a machine does |
| `ConnectAppAsync()` | The `MelodyClient` of an [app](#apps), which uses the service and the objects of `provide`. `StopAsync` cancels its token `Stopping` too. |
| `StartAsync(provide: …)` | A machine without a service, for the test of an app |

- The log of the service is in the output of the test.
- Without `StateDirectory` in the options, each machine has an empty directory of its own, and deletes it at its end.
- To test a stream value by value, use its enumerator:

  ```csharp
  await using IAsyncEnumerator<ClockState> states = clock.WatchStateAsync().GetAsyncEnumerator();
  Assert.IsTrue(await states.MoveNextAsync());
  Assert.IsFalse(states.Current.IsSynchronized);   // The state now
  _network.GoOnline();
  Assert.IsTrue(await states.MoveNextAsync());     // Waits for the change
  Assert.IsTrue(states.Current.IsSynchronized);
  ```

- Nothing waits longer than 10 seconds, except in a debugger.
- For a clock that stands still, add the package `Microsoft.Extensions.TimeProvider.Testing` and set `Time = new FakeTimeProvider(…)`.
- A service that calls the kernel or the network does it through an `internal` property with a default, such as `internal IKernelClock Kernel { get; init; } = new KernelClock();`. A test replaces it when it creates the service: `StartAsync(options, context => new TimeService(context, context.Time) { Kernel = fake })`. When the default needs what System gives, such as a descriptor, create it at its first use: `{ get => field ??= KernelClock.Get(context); init; }`. A second constructor would be an error.
- Descriptors are real only on Linux. A test that opens files or devices needs a condition such as `[OSCondition(OperatingSystems.Linux)]`.

## Limits

| Limit | Value |
| :--- | ---: |
| One message: the parameters of a call, an answer, or one value of a stream | 64 KiB |
| Open calls, open streams and objects of one connection | 256, 64, 64 |
| Connections and objects of one client in one service, together | 96 |
| Answers that one connection has not read | 64 KiB |
| Send buffer of a socket with `SO_SNDBUF` | 212,992 bytes |
| Calls in one group | 64 |
| Descriptors in one message | 253 |

- Send something larger as a stream, or as a descriptor of a file or of shared memory.
- One object more than a client can have fails with `Exhausted`, and the connection goes on. The service has already created the object, and gets its `DisposeAsync`.
- When more answers wait for a client, the service reads no further call of this connection until half of them have left. Nobody else waits for this client. The answers of the calls that already run come on top: when many slow calls of one client can have large answers, limit how many of them run at once.
- **A client that reads nothing still costs memory:** for each connection or object the 64 KiB of answers, and about 220 KiB in the kernel, whose buffers count for the service too. With all 96, the service needs about 40 MiB more. So a service with a memory limit of 64 MiB survives one such client when it needs little itself.
- **What is still possible:** several such clients together can use up a small service. A service that needs much memory itself has less room for even one. When the limit is reached, the kernel ends the process of the service, and System starts it again. A higher `MemoryMiB` in [`[ServiceLimits]`](#what-a-service-asks-for) gives more room.
- **`SO_SNDBUF`** cannot make the send buffer of a socket larger than it is by default: the kernel takes 106,496 bytes at most and doubles them. So a client [cannot raise](../01-design/04-capabilities-and-security.md#sandbox-of-a-service) what its connections cost. A TCP connection grows its buffer by itself, up to 4 MiB, but no longer when the option is set.

## Errors of the Build

| Code | What is wrong |
| :--- | :--- |
| `MEL001` | Two services in one project, or a service and an app. A process runs one of them. |
| `MEL002` | A constructor parameter that a service cannot get |
| `MEL003` | Warning: a call blocks the thread of the service, such as `.Result`, `.Wait()` or `Thread.Sleep` |
| `MEL004` | `MelodyClient.Open` for a contract that is not in the constructor |
| `MEL005` | `SetConditionAsync` without `[SetsCondition]` |
| `MEL006` | The name of a service, a contract or a condition is not valid |
| `MEL007` | The class cannot be a service. The message says why. |
| `MEL008` | A helper in the project of a contract calls a method of it that needs a permission. The build of a service does not see this call, so the helper belongs to a project of its own. |
| `MEL009` | The name of a group of settings does not belong to the service. It is the id of the service, or this id and one more word. |
| `MEL010` | The constructor gets two groups of settings with the same name |
| `MEL011` | A record has a setting with `[ReplacedBy]` and does not implement `IReplaceSettings<T>`, or the reverse |
| `MEL012` | The constructor gets live settings and the service does not implement `IUseSettings<T>`, or the reverse |
| `MEL101` | The project has the output type `MelodyService` or `MelodyApp`, and neither a class with `[MelodyService]` nor an `[assembly: MelodyApp]` |
| `MEL102` | An attribute has an impossible value, such as the port 70000 |
| `MEL103` | A contract has no description, or a group of settings no schema, because its project does not use the SDK |
| `MEL104` | One permission has two levels |
| `MEL105` | The service or the app calls a contract that is a part of its own project. Its other side needs it too, so it belongs to a project of its own. |
| `MEL106` | `service.json` would be larger than the 128 KiB that a machine accepts. Most of it are the settings. |
| `MEL201` | `<PackageId>` is not the id of the service |
| `MEL202` | The package and the service would have different versions, or NuGet would write the version in another way |
| `MEL203` | The service cannot be packed. The message says why, for example because of a `<RuntimeIdentifier>`, or because it was not built before `dotnet pack --no-build`. |

The codes `JRPC001` to `JRPC011` are mistakes in a contract, such as a type that cannot be sent. `JRPC012` to `JRPC016` are mistakes in the record of a group of settings, such as a property without a comment (`JRPC013`). `JRPC017` names a part of a contract without a description, also a type of another project that does not have `<GenerateDocumentationFile>`. Only an IDE shows it, until `<WarningsAsErrors>JRPC017</WarningsAsErrors>` makes it an error.
