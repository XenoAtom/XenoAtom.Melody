---
title: "Services: a debugger"
status: draft
created: 2026-12-23
summary: "An editor on the PC stops at a breakpoint in a service on the machine, in the sandbox of this service. How System runs a debugger is known and partly written. Which debugger it is has to be decided first."
---

# Services: a debugger

[Plan 12](2026-12-22-services-12-hot-reload-and-debugger.md) brings Hot Reload and the profilers. The debugger was its last step, and was postponed on 2026-12-23: first it has to be clear which debugger Melody uses.

After this plan, VS Code and Visual Studio attach to a service with `melody debug <service>`. The service keeps its sandbox.

> [!IMPORTANT]
> **The work that exists is on the branch `parked/debugger`**, a local branch on the PC of the maintainer, not on GitHub. It starts at `1323762` of plan 12. It builds. Its last commit says what works and what is missing. Take it as a source to copy from: `main` goes on without it.

## The open decision

| Debugger | License | Facts |
| :--- | :--- | :--- |
| An own `XenoAtom.Debugger` | Ours | Depends on nobody. It needs the protocol of the editors (DAP), breakpoints, steps through runtime async, and the evaluation of expressions. `Microsoft.Diagnostics.DbgShim` (MIT, exists for musl) attaches to the process |
| [SharpDbg](https://github.com/MattParkerDev/sharpdbg) 0.1.22 | MIT | Written in C# for .NET 11, with the native library for musl. Never tried in Melody |
| `netcoredbg` | MIT | Not built for musl |
| `vsdbg` of Microsoft | Only together with Visual Studio and VS Code | Exists for musl. No package of ours can contain it, and no test can run it |

The rest of this plan is the same for each of them.

**What its source says about SharpDbg.** It was read, not tried:

- It has no program of its own: `dotnet SharpDbg.Cli.dll --interpreter=vscode`.
- `attach` takes only a process id, and no name of a process.
- When its input ends without the request `disconnect`, it terminates the service.
- It takes the name of the `.pdb` from the assembly with `Path.GetFileName`. On Linux this does not split a path of Windows, so it would find no symbols of a service that was built on Windows. A `.pdb` inside of the assembly (`DebugType` `embedded`) would work.

## How it works

A debugger for .NET is a program on the same machine as the service. An editor talks to it through its standard input and output. VS Code calls this a *pipe transport*.

```mermaid
flowchart LR
    E["Editor"] ---|"standard input<br/>and output"| M["melody debug"]
    M ---|"TLS, /tunnel"| D["melody.devlink"]
    D ---|"socket"| G["Debugger"]
    S["System"] -->|"starts it beside<br/>the service"| G
    G ---|"two pipes<br/>of .NET"| X["The service<br/>in its sandbox"]
```

It is a third kind of [tunnel](../../doc/02-services/07-hot-reload-and-profilers.md#the-connection-into-a-service), `TunnelKind.Debugger`, with the debugger in the request. A debugger has hundreds of files, and a message has at most 64 KiB, so the request only names a file with the list of all files:

```csharp
/// <param name="Files">The SHA-256 of a file with the list of its files, as JSON.</param>
public sealed record DebuggerStart(string Files, string Program, string[] Arguments)
{
    public bool FromStart { get; init; }
}
```

### Beside the service

These were tested on Melody's kernel (`ServiceSandboxTests.Debugger` on the branch), except where the text says something else:

| | |
| :--- | :--- |
| User | The one of the service |
| Files | A mount namespace of its own: a copy of the mounts of the service, `/melody/debugger` with the files of the debugger (read-only), and `/melody/debugger-home` in memory. The service sees neither of the two |
| Processes | `/proc` is the one of the service, so it shows the service and the debugger, and nobody else |
| Landlock and seccomp | **Neither.** A process in a Landlock domain cannot look into one in another domain. With the rules of the service, the debugger does not see it |
| Capabilities | None |
| Network | An empty one of its own |
| Limits | A group of its own, `debugger/<service>`, with 512 MiB. A large debugger must not end the service by its memory. Its real need was not measured |
| Input and output | One end of a socket pair. System keeps a copy of the other end and sees when the editor has gone, also while the debugger does not read |

- **Two openings have to come back.** The debugger of .NET talks through two pipes in the folder for diagnostics. Plan 12 closed this again: remove `DOTNET_EnableDiagnostics_Debugger=0` in `ComponentSupervisor.Development.cs`, and allow `LandlockAccessFs.MakeFifo` for this folder.
- **`/proc/<debugger>`** answers the service with `EPERM` and not `ENOENT`, once the debugger has looked itself up. The two share one `/proc`. The service learns nothing more from it.
- **It ends** with the connection, with the process of the service, and with System. It has 5 s to let go of the service, then System kills its group. Its files are deleted.

> [!WARNING]
> **A debugger that ends without a detach freezes the service for ever**, also when the service was running at this moment (tested). .NET does not notice the end of its debugger. So System asks the service afterwards whether a debugger is still attached. On a yes, or without an answer, it kills the process and starts the service again at once. The service loses its state then, and this is no failure.

To avoid it when the connection is lost, somebody has to send the request `disconnect` in the place of the editor: `melody debug` when the editor ends, and `melody.devlink` when the PC disappears.

### The service may stand still

While a debugger is connected:

- System does not ping the service. The time for the next ping begins when the debugger has gone, and an answer to an earlier ping does not count.
- The limit of 30 s until a service is ready does not count.
- The end of the process by `SIGKILL` is no failure: the debugger has done it on purpose. The service starts again at once.
- `melody services` shows `debugger` (the optional member `ServiceStatus.HasDebugger`, because an older tool could not read a new `ServiceState`).
- Callers of the service still get `Deadline` after 10 s.

`melody.devlink` refuses a debugger, because it carries the connection to it.

### From the start of the service

`melody debug <service> --from-start` starts the service again with `DevelopmentLaunch.WaitForDebugger`. The process then waits before it creates the service:

- **The process hears it from System** (`StartInfo.WaitForDebugger`), so there is no variable and the generated `Main` does not change. It asks `Debugger.IsAttached` every 100 ms, for at most 5 minutes. After the attach it waits 1 s more, in which the debugger sets its breakpoints.
- **Its host does this**, for a service and for an app.
- **A deployment** with this setting is done as soon as the process runs. The rest is in the hands of the person.
- `melody.network` and `melody.devlink` refuse it: without them, no debugger reaches the machine.

### On the PC

Nothing of this is written.

- `melody debug <service>` sends the files of the debugger, opens the tunnel, and copies its own standard input and output. Everything else that it says goes to the standard error output.
- It gets the debugger in one fixed version whose hash is checked, or uses a folder and a program that the person names. Name, version, hash and program are in one place.
- **It writes the process id into the request `attach`**, because an editor does not know it.

```json
{
  "name": "Sample.Hello on the machine",
  "type": "coreclr",
  "request": "attach",
  "processId": "0",
  "pipeTransport": {
    "pipeProgram": "melody",
    "pipeArgs": ["debug", "sample.hello", "--device", "melody-vm", "--"],
    "debuggerPath": "debugger",
    "pipeCwd": "${workspaceFolder}",
    "quoteArgs": false
  }
}
```

This configuration was not tried. Visual Studio has the same with `DebugAdapterHost.Launch`.

## Steps

- [ ] 1. **Decide which debugger**, by a person. Before that, try SharpDbg in a VM, or write down what the smallest `XenoAtom.Debugger` has to do.
- [ ] 2. **Take over the part of the machine** from `parked/debugger`: the program beside the service, the pause of the pings, `WaitForDebugger`, with the tests of System that it does not have yet. A program that is a `.dll` starts with the `dotnet` of the image.
- [ ] 3. **The PC:** `melody debug` with `--from-start`, and the request `disconnect` when a side disappears.
- [ ] 4. **Documents:** a section in `doc/02-services/07-hot-reload-and-profilers.md`, with the configurations of VS Code and Visual Studio, and what development opens in `doc/01-design/04-capabilities-and-security.md`.

## How it is verified

**On Windows:** System with a fake debugger: each way to its end, the pings and the limits before, during and after it, a service that stays frozen, `--from-start` without an attach.

**On Melody's kernel:** what the debugger sees and what it cannot reach, and that nothing of it stays: no process, no group, no namespace, no descriptor, no file. `Debugger_LeavesNothing` on the branch counts all descriptors of the test runner, which come and go: count only those of the debugger, as `Development_LeavesNothingAfterTheProcess` does. A service of the image has no pipe in its folders.

**In QEMU**, with a small client of the protocol in the test:

| Test | What it must see |
| :--- | :--- |
| `A_debugger_attaches` | Attach, a breakpoint in a method with an `await`, a local variable, a step over the `await`, 20 s without going on, continue, detach. The process id stays the same |
| `A_service_waits_for_its_debugger` | `--from-start`: a breakpoint in the first code of the service |
| `A_lost_debugger_does_no_harm` | The connection is cut while the service stands at a breakpoint: the service works, and nothing of the debugger is left |

- [ ] The debugger needs less than the 512 MiB of its group, also after the evaluation of an expression.
- [ ] **By a person, once:** VS Code stops at a breakpoint in `Sample.Hello` and shows a local variable. The same in Visual Studio.

## Out of scope

- A debugger for agents over MCP.
- A debugger for System and for PID 1.
