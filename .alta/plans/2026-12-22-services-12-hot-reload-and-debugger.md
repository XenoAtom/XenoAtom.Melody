---
title: "Services 12: Hot Reload and profilers"
status: done
created: 2026-12-22
summary: "A changed method runs on the machine in less than a second, in the same process. The profilers of .NET work from the PC. The service keeps its sandbox all the time."
---

# Services 12: Hot Reload and profilers

After [plan 8](2026-12-22-services-08-access-from-the-pc.md), a changed service is built, sent and started again in about 2 s, and it loses its state. After this plan, `dotnet watch` changes a method inside the running service in less than a second, and `dotnet-trace` and `dotnet-counters` on the PC read a service on the machine. What this plan says of a service is also true for an app of [plan 11](2026-12-22-services-11-display-and-input.md). The debugger was a part of this plan and has [its own one](2026-12-23-services-debugger.md) now.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 8](2026-12-22-services-08-access-from-the-pc.md).

## What was tried

In a VM with the image of Melody, with SDK 11.0.101 on Windows. The service had its real sandbox: a user of its own, Landlock, the seccomp filter, an empty network namespace. Runtime async was on.

| | Result |
| :--- | :--- |
| `dotnet watch` until the first line of the service | 2.0 to 2.4 s |
| The body of an async method is changed | 0.5 s the first time, 0.03 to 0.05 s later |
| An `await` and a local variable are added | 0.1 s |
| An edit that .NET cannot apply (a new interface on a class) | 1.2 s: built, sent, started again |
| `dotnet-trace` and `dotnet-counters` through a named pipe of Windows | Work without a change |

The times are from the saved file to the changed output on the PC.

## What changes

Both need a connection between a process on the machine and a program on the PC. So there is one tunnel, used twice.

```mermaid
flowchart LR
    subgraph PC
        W["dotnet watch"]
        T["dotnet-trace"]
        M["<b>melody</b>"]
        W --- M
        T ---|"named pipe"| M
    end
    subgraph Machine
        D["melody.devlink<br/><b>/tunnel</b>"]
        S["System"]
        X["The service<br/>in its sandbox"]
        S -->|"gives a connected<br/>descriptor"| D
        D --- X
    end
    M ---|TLS| D
```

### The tunnel

`IDeploy` gets one method. System opens the connection, because only System can reach into a sandbox:

```csharp
[RequiresPermission("deploy", PermissionLevel.Development)]
Task<OwnedFd> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken = default);

public sealed record TunnelRequest(TunnelKind Kind, string Service);
public enum TunnelKind { HotReload, Diagnostics }
```

| Kind | The descriptor is |
| :--- | :--- |
| `HotReload` | The connection that the agent in the service opens to its port. The call waits for it. |
| `Diagnostics` | A new connection to the diagnostic socket of the service |

`melody.devlink` offers this as `/tunnel`, a WebSocket. The first message of the PC is the `TunnelRequest` as JSON. The answer is `{}` or an error. After that, both sides send binary messages, which `melody.devlink` copies without reading them. When one side closes, the other one is closed too.

On the PC, `MelodyDevice.OpenTunnelAsync(request)` returns a `Stream`.

### What a service may do during development

A service that was sent from the PC starts with other settings than a service of the image:

```csharp
/// <summary>For a service that was sent from the PC, and no other.</summary>
public sealed record DevelopmentLaunch(HotReloadSettings? HotReload = null);
public sealed record HotReloadSettings(string Agent, string Key);   // Agent: a file of the deployment
```

The port of the watcher on the PC does not matter to the machine: neither the agent nor the watcher compares it. So System takes a free one, and two services never want the same.

**The PC sends these settings, never variables.** System writes the variables itself, so `EnvironmentAllowlist` goes on refusing `DOTNET_STARTUP_HOOKS` from everybody:

| Variable | Service of the image | Service from the PC |
| :--- | :--- | :--- |
| `DOTNET_EnableDiagnostics` | `0` | `1` |
| `DOTNET_EnableDiagnostics_Debugger` | – | `0`: nothing uses the debugger of .NET yet |
| `TMPDIR` | `/tmp`, its own one (plan 5) | `/run/melody/diagnostics/<service>`, mode 0700, owned by the user of the service |
| `DOTNET_STARTUP_HOOKS` | – | Path of `Agent` on the machine |
| `DOTNET_MODIFIABLE_ASSEMBLIES` | – | `debug` |
| `DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT` | – | `ws://127.0.0.1:<port>` |
| `DOTNET_WATCH_HOTRELOAD_WEBSOCKET_KEY` | – | `Key` |

With diagnostics, .NET creates a socket (`dotnet-diagnostic-<pid>-<time>-socket`) in `TMPDIR`. The own `/tmp` of a service is invisible for System, so the folder is another one. It is a small file system of its own for each process: the kernel removes it with the last process that uses it, also after a crash.

**The sandbox opens in three places, only with a `DevelopmentLaunch`:**

| | Why it is closed (plan 5) | What is allowed |
| :--- | :--- | :--- |
| `ComponentFileView` | Landlock allows no socket in a folder | `MakeSock`, for this one folder |
| `SeccompProfiles.BuildServiceProfile` | `listen` is refused without a granted port, also for a Unix socket | `listen` |
| The same, with `HotReload` | A service without `[UseNetwork]` can only create Unix sockets | TCP sockets. They reach only its own empty network. |

> [!NOTE]
> A service with `[UseNetwork]` and without a port can then open a random port of the machine. This is one more reason why no service of the image starts like this by itself.

`DeploymentRequest` of plan 8 gets the optional member `DevelopmentLaunch? Launch`. A service of the image can get the same without new files: `IDeploy.RestartForDiagnosticsAsync(service)` starts the installed version again with diagnostics on. This is the way to profile exactly what the image contains.

### Hot Reload

The .NET SDK has a [documented way for phones](https://github.com/dotnet/sdk/blob/release/11.0.1xx/documentation/specs/dotnet-watch-for-maui.md), and Melody is one more device: `dotnet watch` opens a web socket on the PC, and a small library in the app, the *agent*, connects to it.

```mermaid
sequenceDiagram
    participant W as dotnet watch
    participant M as melody run
    participant S as System
    participant X as The service
    W->>W: builds, listens on localhost:P
    W->>M: dotnet run --no-build --device melody-vm
    Note over M: finds the agent, P and the key<br/>in its environment variables
    M->>S: open the tunnel HotReload
    M->>S: start the service, with the agent and P
    Note over S: new network namespace,<br/>listens on 127.0.0.1:P in it
    S->>X: starts it in this namespace
    X->>W: the agent connects, through the tunnel
    X->>X: Main runs, the service is ready
    loop each saved file
        W->>X: the change, applied in the same process
    end
```

**The service keeps an empty network.** Today `clone3` creates the network namespace together with the process. Now System creates it before, for this case only:

```csharp
// XenoAtom.Melody.Linux/Net/NetworkNamespace.cs. Both methods work on a thread of their own that ends afterwards:
// a thread that has changed its namespace must never go back to the thread pool.
public sealed class NetworkNamespace : IDisposable
{
    public static NetworkNamespace Create();          // unshare(CLONE_NEWNET), turns on lo
    public T Run<T>(Func<T> action);                  // setns, action, end of the thread
}

// XenoAtom.Melody.Linux/Net/LoopbackSocket.cs: a listening socket on 127.0.0.1, in the network of the thread
public static LinuxResult<OwnedFd> Listen(ushort port = 0, int backlog = 8);
```

- System calls `LinuxSpawn.Spawn` inside `Run`, without `CloneFlags.NewNet`. The child gets the namespace of the thread. The native library does not change.
- One more Landlock rule allows this port: `Landlock.AddNetPortRule(ruleset, port, LandlockAccessNet.ConnectTcp)`.
- The agent connects once, before the first code of the service. So System closes the port when a tunnel has got the connection, and otherwise after the 30 s that a service has for its start.
- A service with `[UseNetwork]` runs in the network of the machine. System listens on the loopback device there. The watcher refuses a connection without the right key.

**In `melody run`:**

- It takes the settings from its own environment: `DOTNET_STARTUP_HOOKS` (the path of the agent on the PC), `DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT` and `…_KEY`. It adds the agent to the files of the deployment as `hot-reload/<name>.dll`.
- It opens the tunnel, and then deploys the service. It does not have to wait in between, because System listens already when the process starts. **The agent waits 5 s for its connection, and the service does not start before.** After 5 s the service runs without Hot Reload.
- **One agent for each `melody run`:** `dotnet watch` gives a second agent no changes, and then says that it cannot apply them. So Hot Reload is only for the first process of a deployment. When it ends, `melody run` ends too, and `dotnet watch` starts it again at the next change of a file.
- **Ctrl+C from `dotnet watch` means a new version or its own end**, and nothing tells which one. It kills the command after 5 s. So `melody run` asks System to bring the installed version back in 15 s (`IDeploy.RemoveLaterAsync`), unless another version comes. It names the number of its deployment, so it never removes the version that another tool has deployed meanwhile. The next version ends the 3 s of watching of the one before.
- `XenoAtom.Melody.Tool` sets `<StartupHookSupport>false</StartupHookSupport>`. Otherwise .NET loads the agent into `melody` as well, and it connects in the place of the service.

**In the SDK**, one line in `Run.targets` turns it on:

```xml
<ItemGroup><ProjectCapability Include="HotReloadWebSockets" /></ItemGroup>
```

**What a developer has to know** goes into the guide:

- A method that runs keeps its old code until it is called again. So a loop calls a method for its work. (Melody has no templates for `dotnet new` yet, so the guide shows it.)
- Only assemblies of the project itself can change. Those of the shared framework are optimized.
- For other edits, `dotnet watch` asks and starts the service again. With `DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1` it does not ask.

### Profilers

`melody diagnostics` brings the diagnostic socket of a service to the PC, as a named pipe on Windows and a Unix socket elsewhere. All tools of .NET that know `--diagnostic-port` work with it:

```text
> melody diagnostics melody.time
The diagnostic port of melody.time on melody-vm is open on this PC. Ctrl+C closes it.
  dotnet-trace collect --diagnostic-port melody-vm.melody.time.4f1c09ae,connect
  dotnet-counters monitor --diagnostic-port melody-vm.melody.time.4f1c09ae,connect
```

Each connection of a tool is one tunnel. For a service of the image, the command asks first, because the service has to start again. Without a person at a terminal it needs `--restart`.

For agents, `melody mcp` gets `service_trace(service, seconds, restart)`: it runs `dotnet-trace collect` and `dotnet-trace report <file> topN` on the PC, and returns the path of the file and up to 20 functions that used the most time. Without `dotnet-trace` it answers with the command that installs it.

## Steps

- [x] 1. **Settings for development.** `DevelopmentLaunch` and `HotReloadSettings` in `XenoAtom.Melody/Services/Image/`, the variables in the launcher of System, the folder for the diagnostics, the three openings of the sandbox, `IDeploy.RestartForDiagnosticsAsync`. Tests that a service of the image gets none of it.
- [x] 2. **`NetworkNamespace`** in `XenoAtom.Melody.Linux/Net/`, and the launcher that uses it.
- [x] 3. **The tunnel:** `TunnelRequest`, `OpenTunnelAsync` for `HotReload` and `Diagnostics`, `/tunnel` in `XenoAtom.Melody.DevlinkService`, `MelodyDevice.OpenTunnelAsync`.
- [x] 4. **Hot Reload:** `melody run`, the capability in `Run.targets`, the loop in the guide.
- [x] 5. **Profilers:** `melody diagnostics`, `service_trace`.
- [x] 6. **Documents.** New: `doc/02-services/07-hot-reload-and-profilers.md`. Changed: `01-writing-a-service.md` (loops), `04-from-the-pc.md` (commands), `04-capabilities-and-security.md` (what development opens), `readme.md`.

## How it is verified

**On Windows:** the variables for each kind of launch, compared with a committed text. `melody run` with a fake machine: the settings and the file of the agent in the request, the endpoint `localhost` that becomes `127.0.0.1`, and each way to its end. `/tunnel` with `TestMachine`: an error in the first message, a slow reader, 100 MB in both directions, an end from each side.

**On Melody's kernel:** `NetworkNamespace`: the service reaches its port and nothing else, and the threads of the thread pool are still in the old namespace. A service without `DevelopmentLaunch` cannot create a socket in its temporary folder, cannot call `listen`, and has no TCP sockets. None can create a pipe.

**In QEMU:**

| Test | What it must see |
| :--- | :--- |
| `dotnet_watch_changes_a_running_service` | A real `dotnet watch` with a project outside of the repository: a changed body, a new `await`, then an edit that needs a new process. The process id stays the same for the first two. The times are printed. In each process, the service cannot reach the PC, another port or another service that it did not ask for. |
| `A_lost_connection_does_no_harm` | `dotnet watch` is killed with all its processes: the service goes on with its last code, and its network has no open socket any more. The next `dotnet watch` replaces it. |
| `dotnet_watch_changes_an_app` | The demo app, copied out of the repository: another color on the screen, in the same process. When somebody closes the app, the next change starts it again. |
| `A_trace_is_taken_from_the_PC` | `dotnet-trace` through `melody diagnostics`, for a service from the PC, and for a service and an app of the image |
| `The_image_opens_nothing` | With every service and app of the image started, neither System nor a service with the network has the socket of .NET for its diagnostics, and System opens no tunnel into any of them. The test sees the socket of a service that was started again for diagnostics, and it is gone after the next normal start. |

- [x] All tests pass, with those of the earlier plans.
- [x] A changed method runs less than 1 s after the file was saved. The later changes are faster. Measured in QEMU: 0.7 s, then 0.2 s. With other test runs on the same PC, the first change took up to 1.2 s.

## Parts for sub-sessions

The steps 1 to 3 come first, by one session. Then in parallel:

| Part | Step | Files |
| :--- | :---: | :--- |
| Hot Reload | 4 | `XenoAtom.Melody.Tool` (`run`), `XenoAtom.Melody.Sdk` |
| Profilers | 5 | `XenoAtom.Melody.Tool` (`diagnostics`, MCP) |

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Protocol of Hot Reload | The one of the SDK for phones | It is documented, and `dotnet watch` works unchanged |
| How the service reaches the PC | A port in its own empty network | The service has the same sandbox during development as later. An error with a missing right shows at once. |
| Who opens a connection into a service | System | `melody.devlink` gets a connected descriptor and no right to look into other processes |
| Diagnostics in the image | Off | Whoever reaches this socket can load code into the process |

## Risks

- **The agent and its variables belong to the SDK.** The test with a real `dotnet watch` shows a change with the next SDK at once.

## Out of scope

- A debugger. It has [its own plan](2026-12-23-services-debugger.md).
- Hot Reload of System and PID 1. A new System is sent as a whole (plan 8).
- `dotnet test --device`, JetBrains Rider, memory dumps from the PC.
