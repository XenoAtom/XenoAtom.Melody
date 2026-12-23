---
title: "Services 12: Hot Reload and debugger"
status: in-progress
created: 2026-12-22
summary: "A changed method runs on the machine in less than a second, in the same process. The profilers of .NET and the debugger of an editor work from the PC. The service keeps its sandbox all the time."
---

# Services 12: Hot Reload and debugger

After [plan 8](2026-12-22-services-08-access-from-the-pc.md), a changed service is built, sent and started again in about 2 s, and it loses its state. After this plan, `dotnet watch` changes a method inside the running service in less than a second. An editor can attach its debugger, and `dotnet-trace` and `dotnet-counters` on the PC read a service on the machine.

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
| A small debugger beside the service | Attaches, stops it, counts its threads, lets it go on |

The times are from the saved file to the changed output on the PC.

## What changes

All three need a connection between a process on the machine and a program on the PC. So there is one tunnel, used three times.

```mermaid
flowchart LR
    subgraph PC
        W["dotnet watch"]
        T["dotnet-trace"]
        E["Editor"]
        M["<b>melody</b>"]
        W --- M
        T ---|"named pipe"| M
        E ---|"standard input<br/>and output"| M
    end
    subgraph Machine
        D["melody.devlink<br/><b>/tunnel</b>"]
        S["System"]
        X["The service<br/>in its sandbox"]
        G["Debugger<br/>beside it"]
        S -->|"gives a connected<br/>descriptor"| D
        D --- X
        D --- G
        G --- X
    end
    M ---|TLS| D
```

### The tunnel

`IDeploy` gets one method. System opens the connection, because only System can reach into a sandbox:

```csharp
[RequiresPermission("deploy", PermissionLevel.Development)]
Task<OwnedFd> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken = default);

public sealed record TunnelRequest(TunnelKind Kind, string Service, DebuggerStart? Debugger = null);
public enum TunnelKind { HotReload, Diagnostics, Debugger }
public sealed record DebuggerStart(DeployedFile[] Files, string Program, string[] Arguments);
```

| Kind | The descriptor is |
| :--- | :--- |
| `HotReload` | The next connection that the service opens to its port. The call waits for it. |
| `Diagnostics` | A new connection to the diagnostic socket of the service |
| `Debugger` | Standard input and output of a program that System starts beside the service |

`melody.devlink` offers this as `/tunnel`, a WebSocket. The first message of the PC is the `TunnelRequest` as JSON. The answer is `{}` or an error. After that, both sides send binary messages, which `melody.devlink` copies without reading them. When one side closes, the other one is closed too.

On the PC, `MelodyDevice.OpenTunnelAsync(request)` returns a `Stream`.

### What a service may do during development

A service that was sent from the PC starts with other settings than a service of the image:

```csharp
/// <summary>For a service that was sent from the PC, and no other.</summary>
public sealed record DevelopmentLaunch(bool WaitForDebugger = false, HotReloadSettings? HotReload = null);
public sealed record HotReloadSettings(string Agent, string Key);   // Agent: a file of the deployment
```

The port of the watcher on the PC does not matter to the machine: neither the agent nor the watcher compares it. So System takes a free one, and two services never want the same.

**The PC sends these settings, never variables.** System writes the variables itself, so `EnvironmentAllowlist` goes on refusing `DOTNET_STARTUP_HOOKS` from everybody:

| Variable | Service of the image | Service from the PC |
| :--- | :--- | :--- |
| `DOTNET_EnableDiagnostics` | `0` | `1` |
| `TMPDIR` | `/tmp`, its own one (plan 5) | `/run/melody/diagnostics/<service>`, mode 0700, owned by the user of the service |
| `MELODY_WAIT_FOR_DEBUGGER` | – | `1` with `WaitForDebugger` |
| `DOTNET_STARTUP_HOOKS` | – | Path of `Agent` on the machine |
| `DOTNET_MODIFIABLE_ASSEMBLIES` | – | `debug` |
| `DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT` | – | `ws://127.0.0.1:<port>` |
| `DOTNET_WATCH_HOTRELOAD_WEBSOCKET_KEY` | – | `Key` |

With diagnostics, .NET creates a socket (`dotnet-diagnostic-<pid>-<time>-socket`) and two pipes (`clr-debug-pipe-<pid>-<time>-in` and `-out`) in `TMPDIR`. The own `/tmp` of a service is invisible for System, so the folder is another one. It is a small file system of its own for each process: the kernel removes it with the last process that uses it, also after a crash.

**The sandbox opens in three places, only with a `DevelopmentLaunch`:**

| | Why it is closed (plan 5) | What is allowed |
| :--- | :--- | :--- |
| `ComponentFileView` | Landlock allows no socket and no pipe in a folder | `MakeSock \| MakeFifo`, for this one folder |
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
// XenoAtom.Linux/Net/NetworkNamespace.cs. Both methods work on a thread of their own that ends afterwards:
// a thread that has changed its namespace must never go back to the thread pool.
public sealed class NetworkNamespace : IDisposable
{
    public static NetworkNamespace Create();          // unshare(CLONE_NEWNET), turns on lo
    public T Run<T>(Func<T> action);                  // setns, action, end of the thread
}

// XenoAtom.Linux/Net/LoopbackSocket.cs: a listening socket on 127.0.0.1, in the network of the thread
public static LinuxResult<OwnedFd> Listen(ushort port = 0, int backlog = 8);
```

- System calls `LinuxSpawn.Spawn` inside `Run`, without `CloneFlags.NewNet`. The child gets the namespace of the thread. The native library does not change.
- One more Landlock rule allows this port: `Landlock.AddNetPortRule(ruleset, port, LandlockAccessNet.ConnectTcp)`.
- A service with `[UseNetwork]` runs in the network of the machine. System listens on the loopback device there. The watcher refuses a connection without the right key.

**In `melody run`:**

- It takes the settings from its own environment: `DOTNET_STARTUP_HOOKS` (the path of the agent on the PC), `DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT` and `…_KEY`. It adds the agent to the files of the deployment as `hot-reload/<name>.dll`.
- It opens the tunnel, and then deploys the service. It does not have to wait in between, because System listens already when the process starts. **The agent waits 5 s for its connection, and the service does not start before.** After 5 s the service runs without Hot Reload.
- **One agent for each `melody run`:** `dotnet watch` gives a second agent no changes, and then says that it cannot apply them. So Hot Reload is only for the first process of a deployment. When it ends, `melody run` ends too, and `dotnet watch` starts it again at the next change of a file.
- **Ctrl+C from `dotnet watch` means a new version or its own end**, and nothing tells which one. It kills the command after 5 s. So `melody run` asks System to bring the installed version back in 15 s (`IDeploy.RemoveLaterAsync`), unless another version comes. The next version ends the 3 s of watching of the one before.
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
  dotnet-trace collect --diagnostic-port melody-vm.melody.time,connect
  dotnet-counters monitor --diagnostic-port melody-vm.melody.time,connect
```

Each connection of a tool is one tunnel. For a service of the image, the command asks first, because the service has to start again. Without a person at a terminal it needs `--restart`.

For agents, `melody mcp` gets `service_trace(service, seconds, restart)`: it runs `dotnet-trace collect` and `dotnet-trace report <file> topN` on the PC, and returns the path of the file and up to 20 functions that used the most time. Without `dotnet-trace` it answers with the command that installs it.

### Debugger

A debugger for .NET is a program on the same machine as the service. The editor talks to it through its standard input and output. VS Code calls this a *pipe transport*:

```json
{
  "name": "Sample.Hello on the machine",
  "type": "coreclr",
  "request": "attach",
  "processName": "dotnet",
  "pipeTransport": {
    "pipeProgram": "melody",
    "pipeArgs": ["debug", "sample.hello", "--device", "melody-vm", "--", "${debuggerCommand}"],
    "debuggerPath": "vsdbg",
    "pipeCwd": "${workspaceFolder}",
    "quoteArgs": false
  }
}
```

**How System starts it.** All of this was tried:

| | |
| :--- | :--- |
| User | The one of the service |
| Files | The mount namespace of the service. So it finds the two pipes in `TMPDIR`, and its `/proc` shows the service and nothing else. The debugger itself is in `<folder of the deployment>/debugger/`. |
| Landlock and seccomp | **Neither.** With the Landlock rules of the service it does not see the process: a process in a Landlock domain cannot look into another domain. |
| Capabilities | None |
| Control group | `<service>.debugger`, 512 MiB. A large debugger must not end the service by its memory. |

**While a debugger is connected, the service may stand still.** System does not ping it and does not count its time to become ready, and `melody services` shows `debugger` (`ServiceStatus` gets the optional member `HasDebugger`, because an older tool could not read a new `ServiceState`). Callers of the service still get `Deadline` after 10 s.

`melody debug <service> --from-start` starts the service with `WaitForDebugger`. The generated `Main` then waits for `Debugger.IsAttached` before it creates the service.

**Which debugger:**

| | License | In this plan |
| :--- | :--- | :--- |
| `vsdbg` of Microsoft, exists for musl | Only together with Visual Studio and VS Code | The user installs it once: `melody debug --install` runs Microsoft's own script (`https://aka.ms/getvsdbgps1`, or `getvsdbgsh`) with `-RuntimeID linux-musl-x64`, and says where the license is. No package of ours contains it, and no test runs it. |
| `Microsoft.Diagnostics.DbgShim`, MIT | Free | The test: the library that every .NET debugger uses to attach |
| `netcoredbg`, MIT | Free | Not now. It is not built for musl. |

## Steps

- [x] 1. **Settings for development.** `DevelopmentLaunch` and `HotReloadSettings` in `XenoAtom.Melody/Services/Image/`, the variables in the launcher of System, the folder for the diagnostics, the three openings of the sandbox, `IDeploy.RestartForDiagnosticsAsync`. Tests that a service of the image gets none of it.
- [x] 2. **`NetworkNamespace`** in `XenoAtom.Linux/Net/`, and the launcher that uses it.
- [x] 3. **The tunnel:** `TunnelRequest`, `OpenTunnelAsync` for `HotReload` and `Diagnostics`, `/tunnel` in `XenoAtom.Melody.DevlinkService`, `MelodyDevice.OpenTunnelAsync`.
- [x] 4. **Hot Reload:** `melody run`, the capability in `Run.targets`, the loop in the guide.
- [x] 5. **Profilers:** `melody diagnostics`, `service_trace`.
- [ ] 6. **Debugger:** the process beside the service, the pause of the pings, `WaitForDebugger` in the generated `Main`, `melody debug` with `--install` and `--from-start`.
- [ ] 7. **Documents.** New: `doc/02-services/07-hot-reload-and-debugger.md`, with `launch.json` for VS Code and the same for Visual Studio (`DebugAdapterHost.Launch`). Changed: `01-writing-a-service.md` (loops), `04-from-the-pc.md` (commands), `04-capabilities-and-security.md` (what development opens), `readme.md`.

## How it is verified

**On Windows:** the variables for each kind of launch, compared with a committed text. `melody run` with a fake machine: the settings and the file of the agent in the request, the endpoint `localhost` that becomes `127.0.0.1`, and each way to its end. `/tunnel` with `TestMachine`: an error in the first message, a slow reader, 100 MB in both directions, an end from each side.

**On Melody's kernel:** `NetworkNamespace`: the service reaches its port and nothing else, and the threads of the thread pool are still in the old namespace. A service without `DevelopmentLaunch` cannot create a socket or a pipe in its temporary folder, cannot call `listen`, and has no TCP sockets.

**In QEMU:**

| Test | What it must see |
| :--- | :--- |
| `dotnet_watch_changes_a_running_service` | A real `dotnet watch` with a project outside of the repository: a changed body, a new `await`, then an edit that needs a new process. The process id stays the same for the first two. The times are printed. In each process, the service cannot reach the PC, another port or another service that it did not ask for. |
| `A_lost_connection_does_no_harm` | `dotnet watch` is killed with all its processes: the service goes on with its last code. The next `dotnet watch` replaces it. |
| `A_trace_is_taken_from_the_PC` | `dotnet-trace` through `melody diagnostics`, for a service from the PC and for one of the image |
| `A_debugger_attaches` | With `DbgShim`: attach, stop for 20 s, go on, detach. The service has the same process id, and System did not end it. |
| `A_service_waits_for_its_debugger` | `--from-start`: `Ready` only after the attach |
| `The_image_opens_nothing` | Services that were not sent from the PC: `DOTNET_EnableDiagnostics=0`, no socket and no pipe in their folders |

- [ ] All tests pass, with those of the earlier plans.
- [ ] A changed method runs less than 1 s after the file was saved. The later changes are faster.
- [ ] **By a person, once:** the configuration above in VS Code stops at a breakpoint in `Sample.Hello`, and shows a local variable. The same in Visual Studio.

## Parts for sub-sessions

The steps 1 to 3 come first, by one session. Then in parallel:

| Part | Step | Files |
| :--- | :---: | :--- |
| Hot Reload | 4 | `XenoAtom.Melody.Tool` (`run`), `XenoAtom.Melody.Sdk` |
| Profilers | 5 | `XenoAtom.Melody.Tool` (`diagnostics`, MCP) |
| Debugger | 6 | `XenoAtom.Melody.System`, the generator of plan 4, `XenoAtom.Melody.Tool` (`debug`) |

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Protocol of Hot Reload | The one of the SDK for phones | It is documented, and `dotnet watch` works unchanged |
| How the service reaches the PC | A port in its own empty network | The service has the same sandbox during development as later. An error with a missing right shows at once. |
| Who opens a connection into a service | System | `melody.devlink` gets a connected descriptor and no right to look into other processes |
| Diagnostics in the image | Off | Whoever reaches this socket can load code into the process |
| Debugger | A program of the user, not of ours | The license of `vsdbg`. The mechanism is the same for any other. |

## Risks

- **The agent and its variables belong to the SDK.** The test with a real `dotnet watch` shows a change with the next SDK at once.
- **The configuration for VS Code was not tried**, because a test must not run `vsdbg`. What it needs was tried with `DbgShim`. If `processName` does not find the service, `melody debug` can replace the text `${service}` in the arguments by the process id.
- **A breakpoint in a central service stops others too**, such as `melody.log`. The guide says it.

## Out of scope

- A debugger for agents over MCP: it needs a build of `netcoredbg` for musl.
- Hot Reload of System and PID 1. A new System is sent as a whole (plan 8).
- `dotnet test --device`, JetBrains Rider, memory dumps from the PC.
