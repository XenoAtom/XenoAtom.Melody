# 07 — Hot Reload and Debugger

A profiler and a debugger of .NET look into the process of a service, and Hot Reload changes its code. An installed service lets nobody do this. This page says when a service does, and how to use it.

## Which Service Lets You In

| Service | Diagnostics of .NET |
| :--- | :--- |
| Of the image | Off. Whoever reaches them can load code into the process |
| [Sent from the PC](04-from-the-pc.md) | On, until it is removed or the machine starts again |
| Of the image, started again with `IDeploy.RestartForDiagnosticsAsync` | On for this one process. After a crash or another restart, the service runs without them again |

**The sandbox is the one of later.** Your service has the same rights, files and network as when it is installed, so you notice a missing right while you write the service. [What Development Opens](../01-design/04-capabilities-and-security.md#what-development-opens) lists the three exceptions. Nobody can ask for them in a manifest or with a variable of the environment: only a paired PC gets them, and only from System.
