# XenoAtom.Melody.System

Stage 2 of Melody. It starts, connects and watches the [services and apps](../../doc/02-services/02-service-manager.md), and tells [PID 1](../../doc/01-design/02-boot-and-self-hosting.md#link-between-pid-1-and-stage-2) when the machine works and when it ends. It draws nothing and opens no device of the display or the input: that is the work of [`melody.display` and `melody.input`](../../doc/02-services/06-display-and-input.md).

| Class | What it does |
| :--- | :--- |
| `Program` | Starts `SystemServices` and one host, waits until something asks for the end, stops the services, and sends PID 1 the last message |
| `Services/SystemServices` | Everything about the services: `ServiceManager` starts and stops them, `ConnectionBroker` connects them, `ServicesService` offers `IServices`, `SystemReporter` tells PID 1 `alive` and `ready` |
| `Services/LandlockDenialWatch` | Logs what Landlock has refused, if the kernel can trace it |
| `DevelopmentHost` | In the normal mode: answers the PC over the development channel, and tests the SDK of an image that has one |
| `SystemCompiler` | With `melody.mode=selfhost`: [compiles System](../../doc/01-design/02-boot-and-self-hosting.md#optional-offline-self-hosting-contract-melodymodeselfhost) when its sources have changed, or when a PC asks |
| `MaintenanceHost` | In the [setup and rescue mode](../../doc/01-design/02-boot-and-self-hosting.md#setup-and-rescue-mode): prepares the disk, or says on the console why the normal system does not run |
| `SystemTestCrash` | Lets a [boot test](../../doc/01-design/06-build-qemu-and-mcp.md#boot-tests) crash System or a service, with `melody.test_crash` |

- **The loop of the services** is one thread, and all state of `Services/` belongs to it. What can wait, such as starting a process or closing a descriptor that a service has sent, runs elsewhere.
- **The host is beside the services.** It ends within 4 seconds, or System goes on without it. The first call of `RequestShutdown` says how the machine ends.
- **The development channel** opens its port only with `melody.dev_channel=1`. A PC can do there what an administrator can.
- **The test of the SDK** runs a compiler with `LinuxConfinedBuildProcessRunner`, in a sandbox without a network that sees only its own folder.

The tests of `Services/` run on Windows too, with processes that a test plays. Those in `XenoAtom.Melody.VmTests` start the real system.
