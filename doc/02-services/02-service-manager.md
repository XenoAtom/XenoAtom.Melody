# 02 — How Services Run

System starts the [services](01-writing-a-service.md) of an image, connects them with each other, watches them, and starts them again after a failure. This page is for those who build an image, and for those who want to know why a service does not run.

```mermaid
flowchart LR
    P["PID 1"] <-->|"alive, ready"| S["System"]
    S -->|"starts, asks if it works"| A["sample.clock"]
    S -->|"starts, asks if it works"| B["sample.network"]
    S -->|"starts, asks if it works"| L["melody.log"]
    A <-->|"calls"| B
    A -.->|"messages"| L
    B -.->|"messages"| L
```

- **Nobody declares an order.** All services of the machine start at the same time. A call to a service that is not ready yet waits until it is.
- **All decisions are in one class**, `ServiceManager` in `XenoAtom.Melody.System`. It knows nothing about Linux, so its tests run on Windows, with a clock that the test moves.
- **System does not trust a service.** What a service sends or does ends at most the service itself.

## The Services of an Image

An image is a C# project with `<IsMelodyImage>true</IsMelodyImage>`. It names the project of each service with an item `<MelodyService Include="…" />`, the one of each app with `<MelodyApp Include="…" />`, and has attributes that say what starts and what each service can get. `src/XenoAtom.Melody.Image` is the image of Melody, and this is an image with one more service:

```csharp
using XenoAtom.Melody.Services;

[assembly: Target("headless", "sample.clock")]
[assembly: Grant("sample.clock", Uid = 990, Contracts = ["sample.network"], MemoryMiB = 64)]
```

Build and start it with `dotnet run --project src/XenoAtom.Melody.Builder -- dev --image-project <project>`.

### Targets

A target is a list of services with a name. The kernel parameter `melody.target=<name>` chooses one, and otherwise the target with `IsDefault = true` starts. An image also has the targets `setup` and `rescue`, which PID 1 starts when the [normal system does not work](../01-design/02-boot-and-self-hosting.md#setup-and-rescue-mode).

- `Includes` takes the services of other targets. Several projects can add services to one target.
- `Required` names the services without which this system is not usable. The [copy of the system](../01-design/02-boot-and-self-hosting.md#a-copy-on-trial) is confirmed only when they work. When one of them has failed for good, System ends, and PID 1 decides what starts next.
- A service with `ServiceStart.Demand` needs no target: the first call starts it.
- An app of a target starts with it. Another one starts when somebody asks for it with `IServices.StartAsync`.

### Grants

A service gets what it [asks for](01-writing-a-service.md#what-a-service-asks-for) **and** what the image grants. The build fails when a service asks for more, so a new version of a service cannot take more rights without a change of the image.

| Property of `Grant` | Meaning |
| :--- | :--- |
| `Uid` | The user and the group of the service, from 900 to 999, for this service only. It [must not change](../01-design/04-capabilities-and-security.md#sandbox-of-a-service) between two versions of an image |
| `Contracts` | `melody.time` is the contract with everything that is harmless, and `melody.time/set` also has the permission `set` |
| `Devices` | `input` and `disks` can be read, `input:write` and `disks:write` also written. The other classes are only complete: `gpu:write` and `display:write` |
| `KernelRights` | Privileges of the kernel, such as `KernelRight.SetTime` |
| `Programs` | Programs of the image that the service can start, such as `mke2fs` |
| `Network`, `ListenPorts` | The network, and the ports to listen on |
| `MemoryMiB`, `Processes`, `CpuPercent`, `OpenFiles` | 96 MiB, 32 processes and threads, 100 percent of one processor, and 512 files, connections included, when the image does not say more |

**A grant is for all [major versions](01-writing-a-service.md#a-new-version) of a contract**, because it does not name one. So a client can move to a new version without a change of the image. It still gets in each version only what it asks for there, and the level of a permission is the one of that version: `set` can be harmless in the first version, and need `melody.time/set` for the second one. The right of an [installed package](05-packages-and-updates.md#what-a-package-may-do) has no version either. When a package uses two versions with different levels, the higher one counts. Otherwise, a package could offer itself a version with a lower level.

What these rights are in the kernel is in [Sandbox of a Service](../01-design/04-capabilities-and-security.md#sandbox-of-a-service).

### Settings

A service [declares its settings](01-writing-a-service.md#settings) in groups. The name of a group is the id of its service, such as `melody.network`, or this id and one more word. In the group, each setting has a path, such as `servers`, or `cards/52:54:00:12:34:56/address` for a member of an entry.

The last one of these sources that has a value wins:

| Source | Where |
| :--- | :--- |
| `default` | The record of the service |
| `image` | `[assembly: Setting("melody.time", "servers", "time.example.com")]`, in the project of the image: the group, the path and the value |
| `machine` | The files in `/melody/state/settings/`, which only System writes, when somebody calls `ChangeSettingAsync`. From the PC: `melody services set melody.time servers time.example.com` |
| `command-line` | `melody.set=melody.time:servers=10.0.2.2:1123`, one kernel parameter for each setting. It is for tests, and for a machine that nobody can reach. A value with spaces is in quotes: `melody.set="sample.lamp:text=good morning"` |

- **A list comes from one source as a whole, and so does an entry of a dictionary.** So a router of the image never meets an address of the machine. A kernel parameter that sets only the address of a card also hides the router that the machine has for it.
- **A wrong value does not count, and the value of the source before it does.** System checks the types, the limits and the formats. Then the process of the service checks what the types cannot say, before the service starts. `melody services settings` shows what is wrong with a value, and the log names the setting.
- `ChangeSettingAsync` of `IServices` refuses a value that the setting cannot have. Any other value is saved, and the service starts again if it runs and gets another value. The call fails with the reason when the service does not start with the value, or refuses it. The value stays saved, and the next call can correct it.
- Listing settings and changing them require [separate permissions](../01-design/04-capabilities-and-security.md#services-and-their-settings). The permission to start a service (`melody.services/control`) grants neither.
- When a setting changes, System logs who changed which setting. It omits the value, and the key of an entry.
- When the same path occurs more than once in the image or on the command line, only the last value in that source counts. An invalid last value leaves the choice to the source below.
- A kernel parameter for a group or a setting that the machine does not have has no effect, and is a warning in the log.
- A service has five seconds to finish its checks. If it does not answer, the start fails. If the groups do not fit into the start message, System uses the defaults for the largest group and checks the size again.
- A version [deployed from the PC](04-from-the-pc.md#what-a-deployment-does) reads the settings of the installed service. Without an installed version it uses only its defaults. Nobody can change the settings during a deployment.

Each group has a file of its own, such as `melody.network/main.json` for `melody.network` and `melody.network/wifi.json` for `melody.network.wifi`:

- Each file names its service, its group and their owner. System does not use a file of another one. The owner of a service of the image is `image`, also when a package replaces the service. For any other service, it is the verified source of its package.
- When somebody has replaced the file since System read it, System refuses the next change, because it would lose what the new file has. System then reads the file again, and the same change can be repeated.
- A file that somebody has edited by hand can have two spellings of one key. Neither entry counts, and System refuses to change them until the whole dictionary is reset.
- The last ten versions of the file are in the folder `earlier/` beside it.
- A damaged file costs only its own group. The last earlier version that System can read counts instead, or only the other sources when there is none. The log and the list of the settings tell why. The next change keeps the damaged file in `earlier/`, with a name such as `main.12.bad`.
- A value stays in the file when the service does not have the setting, because the [other copy of the system](../01-design/02-boot-and-self-hosting.md#two-copies-of-the-system) can have it.
- The files of a package go away when somebody removes it with its data.

#### Settings of an earlier version

An earlier version of Melody has saved the settings of all services in one file, `/melody/state/settings.json`. System reads it and never changes it, because the other copy of the system can be such a version. The file can have 48 KiB at most. A value in it counts only for a service of the image, and only until its group has a file of its own:

| Before | Now | The old value |
| :--- | :--- | :--- |
| `servers` of `melody.time` | The same | Counts |
| `dns` of `melody.network` | `nameServers` | Counts |
| `way=copy` of `melody.display` | `useGpu=false` | Counts |
| `address` and `gateway` of `melody.network` | `cards/<hardware address>/address` and `…/gateway` | Does not count. The address was for the first card, and System cannot know which one that was. |
| `strict` and `test-stop` of `melody.update` | The [kernel parameters](../01-design/02-boot-and-self-hosting.md#failures-of-pid-1) `melody.strict=1` and `melody.test_crash=package-<step>` | Does not count |

The log has a warning for each value of a setting that has no new name, such as `address`, also for a service from a package.

> [!WARNING]
> A machine with a fixed address uses DHCP after the update to a version with groups. `melody update` says so before the update, and shows the kernel parameters that keep the address.

### Time of the Image

An image contains the time of its source, and a service reads it as `context.ImageTime`. No clock of a machine with this image can be right before that time. The builder takes the first one of these that exists:

1. The environment variable `SOURCE_DATE_EPOCH`, the usual one for builds that can be repeated: the seconds since 1970
2. The last commit of the git repository that contains the project of the image
3. 2026-12-01, with a warning

It is not the time of the build, because the same source has to give the same image.

### Errors of the Image

`BootPlanBuilder` checks the image and its services together. It reports all errors at once:

| Code | What is wrong |
| :--- | :--- |
| `PLAN001` | A service needs a contract that nobody offers |
| `PLAN002` | Two services offer the same major version of a contract, set the same condition, or have the same group of settings |
| `PLAN003` | Services wait for each other |
| `PLAN004` | A service asks for something that the image does not grant |
| `PLAN005` | A service needs a version of a contract that the image does not have: another major version, or a higher minor version of the same one |
| `PLAN006` | A service waits for a condition that nobody sets |
| `PLAN007` | A target or a grant is wrong: a service that does not exist, a user that two services have, or `gpu` or `display` only to read |
| `PLAN008` | The image sets something that no service has, or to a value that the setting cannot have. Or another version of a service says that a change of its settings has another risk than before. |

The result is a part of the generation, `/melody/bin/gen-<id>/`, and goes into its id:

| File | Contains |
| :--- | :--- |
| `boot-plan.json` | The targets, the `service.json` of each service with its settings of the image, and the [time of the image](#time-of-the-image). System reads no other file to start them |
| `policy.json` | What each service can get at most |
| `services/<id>/` | The files of the service. It sees them as `/melody/services/<id>`, whatever the generation |

## The Life of a Process

```mermaid
stateDiagram-v2
    [*] --> Stopped
    Stopped --> Waiting: somebody needs it
    Waiting --> Starting: its conditions are true, and its data belongs to it
    Starting --> Ready: StartAsync has returned
    Starting --> Backoff: it fails
    Ready --> Backoff: it fails
    Ready --> Stopping: stop, or it hangs
    Starting --> Stopping: stop, or it hangs
    Stopping --> Stopped
    Stopping --> Backoff: it had failed
    Stopping --> Waiting: somebody needs it again
    Backoff --> Waiting: after the delay
    Backoff --> Failed: fifth failure
    Failed --> Waiting: started by hand
```

A stop also ends `Waiting` and `Backoff`.

| What | Time |
| :--- | :--- |
| Start, until `StartAsync` has returned | 30 seconds |
| "Do you still work?" | Every 5 seconds. A service that has not answered for 15 seconds hangs |
| Service that hangs | It is aborted, which leaves a [crash report](../01-design/02-boot-and-self-hosting.md#crash-reports), and killed 10 seconds later if it still exists |
| Delay before the next start | 100 ms, then twice as long after each failure, up to 10 seconds. It is back at 100 ms after 60 seconds without a failure |
| Failures | After five in 60 seconds, or five in a row without an answer to "Do you still work?" between them, the service is `Failed`, and only a start by hand helps. A service that works between its failures is not given up |
| Stop | 4.5 seconds for `StopAsync` until its token is cancelled, and it is killed after 5 seconds |

A start costs little. Measured in a VM with two processors: System needs about 5 ms to start a process, and `melody.log` is ready 100 to 200 ms after its start. At the boot it takes 250 to 650 ms, because all services start at the same time.

- **The end of a process on its own is a failure**, also with the exit code 0. Only an [app](01-writing-a-service.md#apps) may end like this, and is `Stopped` then.
- **An app that fails starts again only when the target has it.** An app that a person has started is `Stopped`, and `ExplainAsync` tells the reason.
- **A process that the kernel cannot end**, for example one that waits for a broken disk, makes its service `Failed` with the reason `Hangs in the kernel`. A second process beside it would write the same files.
- **A service waits until its data belongs to its user.** When the user of its id has changed, System first gives it its state directory (see [Data](05-packages-and-updates.md#data)). A failure there is a failure of the start.
- **A condition that becomes false** does not stop a service. It only holds back the next start. The condition of a service is false as soon as this service ends.
- **A service that waits for a condition waits as long as it takes**, for example without a network cable. Each call to it ends with its own deadline, and `ExplainAsync` names the condition.

## Connections

A client asks System for a contract and gets one end of a socket. The other end goes to the process that offers the contract. System compares the name and the major version. The minor version was checked before, with [the plan](#errors-of-the-image). After that, System is not involved in the calls. The provider is told by System who the client is and which permissions it has, so a client cannot claim to be somebody else.

```mermaid
sequenceDiagram
    participant C as Client
    participant S as System
    participant P as Provider
    C->>S: Open "sample.network", with one end of a socket
    alt Not granted
        S-->>C: Denied, on this socket
    else Provider is not ready
        S->>P: Start
        P-->>S: Ready
    end
    S->>P: The socket, the client and its permissions
    C->>P: Calls
```

**No client waits for ever.** Each way in which a provider can end reaches its clients:

| The provider | What its clients see |
| :--- | :--- |
| Does not start, or has failed too often | `Unavailable`, with the reason of the last failure |
| Crashes or is killed | The connection is closed. The next call opens a new one, which waits for the next process |
| Hangs | System cuts the connections at the moment in which it aborts the process |
| Stops | It answers its open calls first. System gives it no new connection, and those wait for the next process |

| Limit | Value | Then |
| :--- | ---: | :--- |
| Connections that wait for one provider | 64 | `Exhausted` |
| Connections of one client that wait | 16 | `Exhausted` |
| Open connections of one client | 128 | The connection is closed without a reason, and its calls fail with `Unavailable` |
| Descriptors that System [keeps](01-writing-a-service.md#file-descriptors) for one service | 16 | `Exhausted` |

The connections of a client end with its process.

## Stopping the Machine

The operating system ends when somebody presses the power button or calls `PowerOffAsync` or `RebootAsync` of `IServices`, and after an update.

1. System ends what it does itself, such as an answer to the PC, within 4 seconds.
2. It stops the services, for at most 10 seconds: a client always before the services that it uses, and at the same time what does not depend on each other. When clients form a circle, the one with the fewest users goes first.
3. `melody.crash` stops after all of them, when it has got everything: what the others have left when they crashed at their end, and that this boot works.
4. `melody.log` is the last one. It has 2 of the 10 seconds for itself, so that it stores what the others said at their end.
5. System tells PID 1 that everything has ended. PID 1 kills what is left, unmounts the disks, and ends the machine.

When only System ends, for example after a crash, the kernel ends all its services with it. Only the log service goes on for a moment and [stores the last messages](../01-design/02-boot-and-self-hosting.md#log-service).

## Why Does It Not Run?

On the PC, `melody services why <service>` [answers this question](04-from-the-pc.md#look-at-the-machine), and `melody boot` shows when each service has started. Both ask the contract `IServices` (`melody.services`, in `XenoAtom.Melody.Contracts`):

| Method | Answers |
| :--- | :--- |
| `ListAsync`, `WatchAsync` | The state of each service, its process, and how often it was started again |
| `ExplainAsync` | Why it was started and by whom, what it waits for, how many clients wait for it, its last failure, and when it starts again |
| `GetBootTraceAsync` | When each service was asked for, started and ready |
| `StartAsync`, `StopAsync`, `RestartAsync` | Need the permission `melody.services/control`. A start by hand forgets the earlier failures |
| `ListSettingsAsync` | The [settings](#settings) of a group, their values, where each value comes from, and why a wrong one does not count. Needs the permission `melody.services/read-settings` |
| `ChangeSettingAsync` | Changes a [setting](#settings). Needs the permission `melody.services/change-settings` |
| `PowerOffAsync`, `RebootAsync` | Need the permission `melody.services/power` |
| `StartGenerationAsync` | Starts another [generation](../01-design/02-boot-and-self-hosting.md#generations-and-recovery) of the image, or the last one that worked, without a restart of the machine. In the [rescue mode](../01-design/02-boot-and-self-hosting.md#setup-and-rescue-mode), it goes back to the normal system. Needs `melody.services/power` |

The log has each start and each failure, with the reason:

```
[INF] [services] sample.clock is ready (pid 624).
[WRN] [services] test.probe has failed: The process was ended by the signal 6 (SIGABRT).
```

In a boot test, `vm.Open<IServices>()` is a client for a running machine: see [Boot Tests](../01-design/06-build-qemu-and-mcp.md#boot-tests).
