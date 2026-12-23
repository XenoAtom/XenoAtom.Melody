# 07 — Hot Reload and Debugger

A profiler and a debugger of .NET look into the process of a service, and Hot Reload changes its code. An installed service lets nobody do this. This page says when a service does, and how to use it.

## Which Service Lets You In

| Service | Diagnostics of .NET |
| :--- | :--- |
| Of the image | Off. Whoever reaches them can load code into the process |
| [Sent from the PC](04-from-the-pc.md) | On, until it is removed or the machine starts again |
| Of the image, started again with `IDeploy.RestartForDiagnosticsAsync` | On for this one process. After a crash or another restart, the service runs without them again |

**The sandbox is the one of later.** Your service has the same rights, files and network as when it is installed, so you notice a missing right while you write the service. [What Development Opens](../01-design/04-capabilities-and-security.md#what-development-opens) lists the three exceptions. Nobody can ask for them in a manifest or with a variable of the environment: only a paired PC gets them, and only from System.

## Hot Reload

In the folder of your service:

```sh
dotnet watch --device melody-vm
```

It builds the service, deploys it and shows its messages, as [`dotnet run`](04-from-the-pc.md#4-run-it) does. Then change a method and save the file. The new code runs in the same process, which keeps its fields and its clients.

| Change | What happens |
| :--- | :--- |
| The body of a method, a new `await`, a new method | The process gets it |
| What .NET cannot change in a running program, such as a new interface on a class | `dotnet watch` asks, then builds the service and deploys it again. With `DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1` it does not ask |
| The service ends, by a failure or because somebody else has started it again | `melody` says why. The next change of a file deploys the service again |

- **A method that runs keeps its old code** until somebody calls it again. So a loop calls a method for its work:

  ```csharp
  private async Task WorkAsync(CancellationToken cancellationToken)
  {
      while (!cancellationToken.IsCancellationRequested)
      {
          await UpdateAsync(cancellationToken);   // Its next call has the new code
          await Task.Delay(1000, cancellationToken);
      }
  }
  ```

- **Only your project changes.** The assemblies of .NET and of Melody are optimized, and stay as they are.
- **Ctrl+C** brings the installed version back after 15 seconds. `dotnet watch` ends the command `melody` in the same way before each new version, and nobody knows yet whether another one comes. A service that has failed stays for 10 minutes.
- **When the PC goes away**, the service goes on with its last code. The next `dotnet watch` replaces it.
- **Not for `melody.devlink` and `melody.network`:** the changes would come through them. Use `dotnet watch --no-hot-reload`, which deploys each version as a new one, and `melody undeploy` at the end.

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
