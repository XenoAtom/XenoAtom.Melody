# 07 — Hot Reload and Debugger

A profiler and a debugger of .NET look into the process of a service, and Hot Reload changes its code. An installed service lets nobody do this. This page says when a service does, and how to use it.

## Which Service Lets You In

| Service | Diagnostics of .NET |
| :--- | :--- |
| Of the image | Off. Whoever reaches them can load code into the process |
| [Sent from the PC](04-from-the-pc.md) | On, until it is removed or the machine starts again |
| Of the image, started again with `IDeploy.RestartForDiagnosticsAsync` | On for this one process. After a crash or another restart, the service runs without them again |

**The sandbox is the one of later.** Your service has the same rights, files and network as when it is installed, so you notice a missing right while you write the service. [What Development Opens](../01-design/04-capabilities-and-security.md#what-development-opens) lists the three exceptions. Nobody can ask for them in a manifest or with a variable of the environment: only a paired PC gets them, and only from System.

## The Connection Into a Service

All tools use the same way, a *tunnel*: `MelodyDevice.OpenTunnelAsync` gives a `Stream` between a program on the PC and the process of the service.

```mermaid
flowchart LR
    T["Tool on the PC"] --- R["MelodyDevice"]
    R ---|"TLS, /tunnel"| D["melody.devlink"]
    S["System"] -->|"opens it and<br/>passes it on"| D
    D --- X["The service<br/>in its sandbox"]
```

| `TunnelKind` | What is at its end |
| :--- | :--- |
| `HotReload` | The next connection that the agent of Hot Reload opens in the service. The call waits for it, also when the service does not run yet. A service has one waiting tunnel, and a new one ends the one before |
| `Diagnostics` | A new connection to the diagnostics of .NET in the service |

- **An error comes before the first byte**, as a `JsonRpcException` with one of the codes of `IDeploy.OpenTunnelAsync`.
- **The end of one side ends the other one.** The last bytes arrive before it.
- **A lost PC ends its tunnels** after at most 20 s. The service goes on.

## Profilers

`melody diagnostics` opens the diagnostics of a service on your PC. All tools of .NET that know `--diagnostic-port` work with it, such as `dotnet-trace` and `dotnet-counters`:

```
> melody diagnostics sample.hello
The diagnostic port of sample.hello on melody-vm is open on this PC. Ctrl+C closes it.
  dotnet-trace collect --diagnostic-port melody-vm.sample.hello,connect
  dotnet-counters monitor --diagnostic-port melody-vm.sample.hello,connect
```

Leave it running, and copy one of the two lines into another terminal. Install the tools once with `dotnet tool install --global dotnet-trace` and `dotnet tool install --global dotnet-counters`.

- **The port** is a named pipe on Windows, and a Unix socket in a folder of its own elsewhere. Only you can connect with it, because whoever does can load code into the service.
- **Several tools can use it at the same time.** Each connection is a tunnel of its own.
- **A service of the image** has to start again first. `melody diagnostics` asks you before it does this. Without a terminal, or with `--json`, it needs `--restart`. The service keeps its diagnostics until its next start, also after Ctrl+C: `melody services restart <service>` ends them.
- **Another start of the service** ends the connections, but not the port. The next tool reaches the new process, when that one has diagnostics.

**What took the time** is in the trace. Visual Studio and PerfView open it, and this shows the 20 functions with the most time:

```sh
dotnet-trace report <file>.nettrace topN -n 20
```

A thread that waits counts as well. So let the service work while you record it, for example with `melody call`.

**An agent** does all this with the tool `service_trace` of [`melody mcp`](04-from-the-pc.md#for-an-agent). It uses the `dotnet-trace` of your PC, and never installs it. `MELODY_DOTNET_TRACE` names the program, or its `dotnet-trace.dll`, when it is not in your `PATH`. The traces are in the folder `traces` beside [the key of your PC](04-from-the-pc.md#who-gets-in), and stay there until you delete them.

**From a test or a program**, `MelodyDevice` has the same: `EnsureDiagnosticsAsync` starts a service again when it has to, and `OpenDiagnosticPort` opens the port until you dispose it.
