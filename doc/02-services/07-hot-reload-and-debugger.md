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
