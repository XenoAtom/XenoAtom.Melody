# 04 — Developing From the PC

You write a service on your PC, and it runs on a machine with Melody seconds after its build: without a new image and without a restart. The command `melody` does it, and it also shows what happens on the machine.

> [!WARNING]
> This access is full control of the machine. Only a development image has it, and only for the PCs that the machine is paired with. See [Who Gets In](#who-gets-in).

## In Ten Minutes

This path leads from an empty folder to a service that runs in a virtual machine. You need the .NET 11 SDK and the sources of Melody, because no package is published yet.

### 1. Start a machine

In the folder of Melody:

```sh
dotnet run --project src/XenoAtom.Melody.Builder -- dev
```

It builds an image, starts it in QEMU, and pairs the machine with your PC. When it shows the name of the machine, leave it running and use another terminal for the rest:

```
  Machine:     melody-vm, for example: melody services --device melody-vm
```

Ctrl+C switches the machine off in order, as its power button does. Press it twice to cut the power.

### 2. Get the command

Pack Melody into a folder, and install the command from there. This example has the folder of Melody and a new folder `hello` side by side:

```sh
dotnet pack Melody/src -c Release -o hello/feed
cd hello
```

`hello/nuget.config` names the folder with the packages:

```xml
<configuration>
  <packageSources>
    <add key="melody" value="feed" />
  </packageSources>
</configuration>
```

```sh
dotnet tool install XenoAtom.Melody.Tool --tool-path tools --prerelease
```

The command is `tools/melody`. Add the folder `tools` to your `PATH` to call it `melody`, as this guide does:

```
> melody devices
MACHINE    TYPE  STATUS  ADDRESS          VERSION            USED BY
melody-vm  VM    Online  127.0.0.1:60996  0.0.0-alpha.0.158
```

When exactly one machine runs, you never have to name it. Otherwise, add `--device <name>`.

### 3. Write a service

Two files in `hello/Hello`. The version of the SDK is the one in the names of the packages in `feed`, here `0.0.0-alpha.0.158`. `Hello.csproj`:

```xml
<Project Sdk="XenoAtom.Melody.Sdk/0.0.0-alpha.0.158">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>MelodyService</OutputType>
  </PropertyGroup>
</Project>
```

`Program.cs`, with the contract, the service and its start in one file:

```csharp
using System.Text.Json.Serialization;

return await MelodyHost.RunAsync<HelloService>(args);

[MelodyContract("sample.hello", 1, Json = typeof(HelloJson))]
public interface IHello
{
    /// <summary>Greets somebody.</summary>
    [Idempotent]
    Task<string> GreetAsync(string name, CancellationToken cancellationToken = default);
}

[JsonSerializable(typeof(string))]
public sealed partial class HelloJson : JsonSerializerContext;

[MelodyService("sample.hello", Start = ServiceStart.Boot)]
internal sealed class HelloService(ServiceContext context) : IHello
{
    public Task<string> GreetAsync(string name, CancellationToken cancellationToken)
    {
        context.Log.Info($"Greeting {name}.");
        return Task.FromResult($"Hello {name}!");
    }
}
```

[Writing a Service in C#](01-writing-a-service.md) explains each part, and how a test runs the service on the PC.

### 4. Run it

In `hello/Hello`:

```sh
dotnet run --device melody-vm
```

It builds the service, deploys it, and shows its messages:

```
07:54:10.608 INFO  melody.system  Deployment 1 of sample.hello by ada on WORKSTATION begins.
07:54:10.835 INFO  melody.system  sample.hello is ready (pid 742).
```

Call it from another terminal. No client is needed, because a service describes its own contracts:

```
> melody contracts sample.hello
sample.hello 1.0

sample.hello/greet(name: string) -> string
  Greets somebody.

> echo '{ "name": "PC" }' | melody call sample.hello/greet -
"Hello PC!"
```

The dash reads the parameters from the standard input. They can also be on the command line, but each shell has its own rules for quotes.

Ctrl+C ends `dotnet run` and removes the service from the machine. An [app](01-writing-a-service.md#apps) runs in the same way, and `dotnet run` also ends when the app does. Without `--device`, `dotnet run` takes the machine that runs, and asks when there are several.

### 5. Change it

Let the service say `Good morning`, then:

```sh
dotnet build
melody deploy bin/Debug/net11.0
```

```
  checking
  stopping
  starting
sample.hello was ready after 0.30 s.
  watching
sample.hello is deployed.
The image has no grant for it, so it runs only until the next start of the machine. To keep it, add to the image:
  [assembly: Grant("sample.hello", Uid = 990)]
```

With `dotnet watch` in the place of `dotnet run`, each file that you save changes the service while it runs, in less than a second. [Hot Reload](07-hot-reload-and-profilers.md#hot-reload) explains it.

Unlike `dotnet run`, `melody deploy` returns, and the new version stays until the machine starts again. `melody undeploy sample.hello` removes it at once. To keep a service without a new image, [install it as a package](05-packages-and-updates.md#the-tools).

### 6. Break it

This version cannot start:

```csharp
internal sealed class HelloService(ServiceContext context) : IHello, IServiceStart
{
    public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("There is no greeting.");
```

```
> melody deploy bin/Debug/net11.0
The deployment of sample.hello failed. There is no greeting.
07:54:22.025 FATAL sample.hello  The service cannot start.
    System.InvalidOperationException: There is no greeting.
       at HelloService.StartAsync(CancellationToken cancellationToken) in C:\hello\Hello\Program.cs:line 19
```

The version from before answers again. `melody services why sample.hello` shows what runs now.

## What a Deployment Does

System runs the new version from memory, in place of the installed one. In the end, the new version works (`Done`), or the one from before is back (`Undone`, with the reason). In two cases the one from before is not back: it does not start any more either, or the process of the new one cannot be ended. The reason says so, and a restart of the machine brings the installed version back.

| What happens | Result |
| :--- | :--- |
| The new version is ready within 10 s, and works for 3 s more | Done |
| It is an app that ends by itself with the exit code 0 | Done. Nothing starts it again |
| It does not start, or fails within the 3 s | Undone. The result has the reason, the last messages and the crash report |
| It is `melody.network` or `melody.devlink`, which the PC needs to reach the machine | The PC has to confirm over a new connection within 30 s, which `melody` does by itself. Otherwise, it is undone |
| The PC sleeps, or somebody pulls the cable | The deployment goes on without the PC, by the same rules |
| Somebody else deploys at the same time | The second one fails at once and names the first one |
| You deploy the next version of a service within the 3 s | The version before is done, and the next one begins at once |
| The machine starts again | The installed version runs. A deployed service is gone |

- **Only what has changed is sent.** The machine keeps the files that it has got, and knows each one by its hash.
- **After the build, it takes about a second.** In a VM on a PC with 32 logical processors, a changed service answered 0.5 to 1.0 s after the call of deploy, and all 8 services of a [new System](#a-new-system) were ready after 1.5 s. While the PC ran other tests as well, it was up to 2.0 s and 2.8 s.
- **What the old version has [kept](01-writing-a-service.md#file-descriptors)**, the new one gets, and the old one too when it comes back. So the picture stays on the screen while `melody.display` is replaced. The installed version gets only devices and files in memory from yours, because yours can [open more](../01-design/04-capabilities-and-security.md#what-development-opens).
- **A service that the image does not know** gets what its class asks for. `melody deploy` prints the line that gives it a place in the image, as [above](#5-change-it). [Grants](02-service-manager.md#grants) explains it.
- **It lets profilers in**, unlike an installed service. [Hot Reload and Profilers](07-hot-reload-and-profilers.md) has the details.
- **It gets no password** of the machine, because profilers can read its memory. It sees that its [password is lost](01-writing-a-service.md#a-password). The installed version has it again.
- **In the rescue mode**, nothing can be deployed. `melody logs` and `melody crashes` work there.

## A New System

System itself, with all services of the image, is replaced in the same way. In the sources of Melody:

```
> melody deploy --system
Generation 'dev-1b2c55b8' with the framework 0.1.0-g09b7442f (50 files, 12.6 MiB): C:\Melody\out\deploy
  checking
  starting
dev-1b2c55b8 was ready after 1.41 s.
  waiting for the PC
dev-1b2c55b8 is deployed.
```

It builds a new [generation](../01-design/02-boot-and-self-hosting.md#generations-and-recovery) for the processor of the machine, which can be another one than that of the PC, and sends what has changed. The machine does not start again: PID 1 ends the old System and starts the new one. The PC confirms it as soon as all services run. When the new System crashes, is not ready in time, or is not confirmed, the one from before comes back. On a machine with a persistent disk, a new System that has worked for 30 s after that also stays after a restart.

A change of PID 1, of the kernel or of a package of Alpine needs a new image: [`melody update`](05-packages-and-updates.md#a-new-image) brings it onto the machine and restarts it.

## Look at the Machine

| Command | Shows or does |
| :--- | :--- |
| `melody devices` | The machines that this PC knows, what does not work on them, and [others in its network](#find-a-machine-in-the-network) |
| `melody usb --name <name>` | Builds the image of a [stick that starts a real machine](../01-design/02-boot-and-self-hosting.md#a-stick-for-a-real-machine), and pairs the machine with this PC. It writes a file, never a stick |
| `melody pair show\|add\|join\|list\|remove` | [More PCs](#a-second-pc) that a machine lets in |
| `melody status` | The same for one machine, and the two copies of its system |
| `melody hardware` | The cards and the USB devices, their drivers, and [why one does not work](../01-design/02-boot-and-self-hosting.md#devices-service) |
| `melody services` | What all services do |
| `melody services why <service>` | Why a service runs or does not run, with its last messages and its last crash |
| `melody services log <service>` | The messages of one service |
| `melody services start\|stop\|restart <service>` | |
| `melody settings`, `melody settings get\|set\|remove\|reset\|edit\|history\|undo <group>` | The [settings](09-settings.md), where each value comes from, and a change that goes back when it does not work. `set` asks for a [password](09-settings.md#passwords) at the terminal |
| `melody settings export [<group> …]`, `melody settings apply <file>` | What a machine sets, [as a file](09-settings.md#settings-as-a-file) for the same machine or another one |
| `melody settings proposals`, `melody settings allow\|refuse <number>` | The changes that [wait for a person](09-settings.md#ask-a-person) |
| `melody logs` | The messages of everything. `-f` goes on, `-n 500` gives more, `--level warning` leaves out the rest, and `--boot -1` shows the start before this one |
| `melody crashes`, `melody crashes <crash>` | All crashes, or the report of one with its C# stacks |
| `melody boot` | When each service was asked for, started and ready |
| `melody diagnostics <service>` | Opens the service for `dotnet-trace` and other [profilers](07-hot-reload-and-profilers.md#profilers) on the PC, until Ctrl+C |
| `melody contracts`, `melody contracts <contract>` | All contracts, or the methods of one |
| `melody call <contract>/<method>` | Calls any method, except those that [erase a disk](../01-design/04-capabilities-and-security.md#only-a-person-erases-a-disk). Of a stream, it shows the first 10 values |
| `melody packages`, `melody install`, `melody remove`, `melody undo` | The services that are [installed as packages](05-packages-and-updates.md#the-tools) |
| `melody update`, `melody rollback` | The [image of the machine](05-packages-and-updates.md#a-new-image), and the one from before |
| `melody setup` | [Installs the system](05-packages-and-updates.md#the-first-installation) that runs from a USB stick on a disk of the machine, and erases this disk. Only for a person at a terminal |
| `melody screenshot [<file>]` | Writes a picture of the screen as a PNG file. `--surface <number>` takes the surface of one app, also behind another one, and `--quiet 200` waits until nothing has changed for 200 ms |
| `melody type <text>`, `melody press <keys>` | Types a text, or presses keys together, such as `Ctrl+Shift+T`. The app in front gets them |
| `melody click <x> <y>` | Clicks on a pixel of the screen. `--button right` and `--double` exist too |
| `melody power off\|reboot` | Stops all services first |
| `melody vm start\|stop\|reset\|console` | A virtual machine of this PC. `stop` cuts the power only when the machine does not end within 20 seconds. `console` also works when the machine does not answer |

- `--json` gives the data instead of a text.
- The screen, the keyboard and the pointer work on each machine that has `melody.display` and `melody.input`. While a virtual machine does not answer, for example during a boot or after a kernel panic, QEMU does it instead, and the command says so.
- A command that changes something claims the machine for 10 minutes. Meanwhile, the commands of somebody else fail and name the owner. `melody release` ends your claim early, and `--force` takes the machine over from somebody else.
- `melody <command> --help` has all options.

## For an Agent

`melody mcp` is an MCP server with the same actions. An agent gets it with this configuration:

```json
{
  "mcpServers": {
    "melody": { "command": "melody", "args": ["mcp"] }
  }
}
```

[QMP and MCP](../01-design/06-build-qemu-and-mcp.md#qmp-and-mcp) lists the tools.

## From a Test or a Program

The package `XenoAtom.Melody.Remote` is what `melody` itself uses. `MelodyDevice` opens a contract on the machine like a service does, and has a method for each command:

```csharp
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

await using MelodyDevice device = await MelodyDevice.ConnectAsync();   // The machine that runs, or the one with this name

DeploymentState result = await device.DeployAsync("bin/Debug/net11.0");
if (result.Result != DeploymentResult.Done) throw new InvalidOperationException(result.Error);

await foreach (ServiceStatus[] services in device.Open<IServices>().WatchAsync()) Console.WriteLine(services.Length);
```

- After a lost connection, the next call opens a new one.
- A `MelodyDeviceException` has a `NextStep`: what the person at the PC can do.
- For a contract without its C# interface, there are `DescribeAsync` and `CallAsync`.
- On macOS, the package switches on `System.Net.Security.UseNetworkFramework` in the configuration of your program, because .NET 11 has TLS 1.3 only with it. This applies to all TLS connections of the program. Code that loads the library into another program, such as a script in PowerShell, has to connect to the machine before that program uses HTTPS.
- The [boot tests](../01-design/06-build-qemu-and-mcp.md#boot-tests) of Melody use it as `vm.Device`.

## Who Gets In

Each PC and each machine have a key, and a machine knows the public keys of its PCs, as they know the one of the machine. Nobody else gets as far as sending a request. The dashboard shows `controlled by <PC>` while one is connected.

- **A virtual machine** of `dev` is paired when it starts. Its port is only open on the PC itself.
- **The key of the PC** is in `%LOCALAPPDATA%\XenoAtom.Melody`, or in `~/.local/share/XenoAtom.Melody` on Linux, beside the list of the machines. `MELODY_HOME` names another folder. Whoever has this key has your machines, so do not copy it.
- **An image for a release** has no such access. The template `XenoAtom.Melody.Image` leaves it out, and the build of an image that grants it without `[DevelopmentImage]` fails.

[Access From the PC](../01-design/04-capabilities-and-security.md#access-from-the-pc) has the rules in detail.

### Find a Machine in the Network

A real machine gets its address from the router, and can get another one tomorrow. You do not have to care: name the machine, and the PC finds it.

- **The machine tells its network** its name, its addresses and the hash of its public key, with multicast DNS (`_melody._tcp.local`). Only a development image does that. Changing the [machine name](09-settings.md#the-machine-itself) changes the announcement, not the pairing key or the name you use with `--device`.
- **The PC remembers the last address.** When nothing answers there within 300 ms, it asks the network, and tries the addresses that claim the key of the machine, 16 at the same time and 64 in all. The first one that proves the key is the new address.
- **No router is necessary.** A cable directly between the PC and the machine is enough.

`melody devices` also shows the machines that this PC does not know, with the status `NotPaired`. Nothing proves what they say about themselves: everybody in the network can invent a name. What a virtual machine tells stays in the network inside QEMU, and this PC reaches it at a port of its own.

### A Second PC

A PC that the machine lets in already adds another one. Nobody has to compare a code, because the first PC sends the key of the second one over its own connection.

1. On the second PC, `melody pair show` shows its key. The key is public, so send it to yourself in any way in which nobody can replace it.
2. On the first PC, add it:

   ```sh
   melody pair add 1111…1111 --name laptop --device lab-pc
   ```

   It answers with the command for the second PC.
3. On the second PC, type this command. It has the key of the machine:

   ```sh
   melody pair join aaaa…aaaa --name lab-pc
   ```

Both PCs can now do the same, also add and remove others. `melody pair list` shows them, and `melody pair remove laptop` closes the connections of the second PC and does not let it in any more. The PC that has paired the machine cannot be removed.

## When It Does Not Work

Each error says what to do next. These are the usual ones:

| Message | What to do |
| :--- | :--- |
| `This PC knows no machine, and finds none in its network.` | Start one with `dev`, as [above](#1-start-a-machine), or [prepare a real one](08-real-machine.md) |
| `melody-vm does not answer at 127.0.0.1:…` | It takes some seconds after its start. After that, `melody vm console` shows how far it got |
| `lab-pc does not answer at 192.168.…` | It was not found in the network either. [When Something Fails](08-real-machine.md#when-something-fails) goes through the reasons |
| `… does not let this PC in. It is paired with another key …` | The PC has got a new key since the machine started, for example because its folder was deleted. End `dev` and start it again. Or another PC [has removed it](#a-second-pc) |
| `No service of this machine offers this contract in this version.` | `melody contracts` lists what it offers. `melody services why <service>` tells why the service does not run |
| `melody-vm is used by …, who has claimed it for 7 more minutes.` | Wait, or ask them for `melody release`. Add `--force` when nobody works with it any more |
| `… has failed`, and it starts again and again | `melody services why <service>`, then `melody crashes` |
| The installed version is back, although the deployment was done | The machine has started again: `melody logs --boot -1` has the messages of the time before. Or a deployed `melody.network` or `melody.devlink` has failed later. The installed one then returns by itself, because no PC could reach the machine |
