# 07 — Hot Reload and Profilers

Hot Reload changes the code of a service while it runs, and a profiler of .NET looks into its process. An installed service lets nobody do this. This page says when a service does, and how to use it. What it says of a service is also true for an [app](01-writing-a-service.md#apps).

There is no debugger yet: Hot Reload with one more line in [the log](04-from-the-pc.md#4-run-it), and [a trace](#profilers), answer most of its questions.

## Which Service Lets You In

| Service | Diagnostics of .NET |
| :--- | :--- |
| Of the image | Off. Whoever reaches them can load code into the process |
| [Sent from the PC](04-from-the-pc.md) | On, until it is removed or the machine starts again |
| Of the image, started again with `IDeploy.RestartForDiagnosticsAsync` | On for this one process. After a crash or another restart, the service runs without them again. A service with a [password](#passwords) refuses |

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
| The service ends, by a failure or because somebody else has started it again | `melody` says why, and `dotnet watch` says `Waiting for a file to change`. The next change deploys the service again |
| An app ends, because it has nothing more to do or somebody has closed it | The same: the next change starts it again |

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

- **A file that you save just when the service ends** can be too early: `dotnet watch` has to say `Waiting for a file to change` first. Save the file once more, and the service starts with all your changes.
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
| `HotReload` | The connection of the agent of Hot Reload, which each process opens once, before its first code. The call waits for it, also when the service does not run yet. A service has one waiting tunnel, and a new one ends the one before |
| `Diagnostics` | A new connection to the diagnostics of .NET in the service |

- **An error comes before the first byte**, as a `JsonRpcException` with one of the codes of `IDeploy.OpenTunnelAsync`.
- **The end of one side ends the other one.** The last bytes arrive before it.
- **A lost PC ends its tunnels** after at most 20 s. The service goes on.

## Profilers

`melody diagnostics` opens the diagnostics of a service on your PC. All tools of .NET that know `--diagnostic-port` work with it, such as `dotnet-trace` and `dotnet-counters`:

```
> melody diagnostics sample.hello
The diagnostic port of sample.hello on melody-vm is open on this PC. Ctrl+C closes it.
  dotnet-trace collect --diagnostic-port melody-vm.sample.hello.4f1c09ae,connect
  dotnet-counters monitor --diagnostic-port melody-vm.sample.hello.4f1c09ae,connect
```

Leave it running, and copy one of the two lines into another terminal. Install the tools once with `dotnet tool install --global dotnet-trace` and `dotnet tool install --global dotnet-counters`.

- **The port** is a named pipe on Windows, and a Unix socket in a folder of its own elsewhere. Only you can connect with it, because whoever does can load code into the service. It has a new address each time, so that nobody else on your PC can wait for your tools at the next one.
- **Several tools can use it at the same time.** Each connection is a tunnel of its own, and the port stays open when one of them ends.
- **A service of the image or of a package** has to start again first. `melody diagnostics` asks you before it does this. Without a terminal, or with `--json`, it needs `--restart`. The service keeps its diagnostics until its next start, also after Ctrl+C: `melody services restart <service>` ends them.
- **Another start of the service** ends the connections, but not the port. The next tool reaches the new process, when that one has diagnostics.

**What took the time** is in the trace. Visual Studio and PerfView open it, and this shows the 20 functions with the most time:

```sh
dotnet-trace report <file>.nettrace topN -n 20
```

A thread that waits counts as well. So let the service work while you record it, for example with `melody call`.

**An agent** does all this with the tool `service_trace` of [`melody mcp`](04-from-the-pc.md#for-an-agent). It uses the `dotnet-trace` of your PC, and never installs it. `MELODY_DOTNET_TRACE` names the program, or its `dotnet-trace.dll`, when it is not in your `PATH`. The traces are in the folder `traces` beside [the key of your PC](04-from-the-pc.md#who-gets-in), and stay there until you delete them.

**From a test or a program**, `MelodyDevice` has the same: `EnsureDiagnosticsAsync` starts a service again when it has to, and `OpenDiagnosticPort` opens the port until you dispose it.

### Passwords

Whoever uses the diagnostics of a process can read its memory. So **no process with open diagnostics gets a [password](09-settings.md#passwords)** of the machine:

| Service | What happens |
| :--- | :--- |
| Of the image, with a password that somebody has set | `melody diagnostics` refuses to start it again. Without its password, the service could do harm: the one for the network could cut the connection of your PC. |
| Sent from the PC | It runs, and its password is [lost](09-settings.md#a-lost-password) as long as this version runs. The installed version has it again. |
| `melody.devlink` with open diagnostics | The PC checks before each send, including retries. If diagnostics are open, the PC sends no password. If the first reply was lost, the change may already have taken effect. `melody services restart melody.devlink` closes diagnostics. |

To profile a service with a password, deploy a version of it from the PC, or set the password to `null` before. When somebody sets a password while the diagnostics of the service are open, the change starts a process without them.
