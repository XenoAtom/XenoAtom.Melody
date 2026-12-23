---
title: "Services 0: the order of the plans, and the rules for all of them"
status: draft
created: 2026-12-22
summary: Thirteen plans turn Melody into a system of isolated C# services that can be developed from the PC, first in QEMU and then on a real machine. This one gives their order, their common rules and names.
---

# Services 0: the order of the plans, and the rules for all of them

Today PID 1 starts the log service, and one process, System, draws the screen, reads the input and starts one demo app. When these plans are done, PID 1 starts System and nothing else. System starts isolated services written in C#, watches them, and gives each one only what it may use. A changed service runs a few seconds after its build, without a new image.

The design and its reasons are on one page: [A service system for Melody](../../artifacts/service-system/index.html). **Read this overview before any of the plans.** Each plan then contains all that is needed to build it.

## The order

```mermaid
flowchart LR
    P1["1 Boot tests"] --> P2["2 Log service<br/>leaves PID 1"] --> P9["9 Two copies<br/>of the system"]
    P3["3 XenoAtom.JsonRpc"] --> P4["4 Writing<br/>a service"]
    P9 & P4 --> P5["5 Service<br/>manager"]
    P5 --> P6["6 PID 1 at<br/>its final size"]
    P5 --> P7["7 Network<br/>and time"]
    P6 & P7 --> P8["8 devlink,<br/>melody, MCP"]
    P6 & P7 --> P11["11 Display<br/>and input"]
    P8 --> P10["10 Packages<br/>and updates"]
    P8 --> P12["12 Hot Reload,<br/>profilers"]
    P10 & P11 & P12 --> P13["13 The real<br/>machine"]
```

**What can be built at the same time:** 1, 2, 9 beside 3, 4. Then 5 alone. Then 6 and 7, then 8 and 11, then 10 and 12.

## Steps

Each step is one plan. Tick it here when its own plan is `done`.

- [x] 1. [Boot tests](2026-12-22-services-01-boot-tests.md): one command starts the whole system in QEMU and checks it.
- [x] 2. [The log service leaves PID 1](2026-12-22-services-02-log-service-leaves-pid1.md): PID 1 starts System and nothing else.
- [x] 3. [XenoAtom.JsonRpc 1.0](../../../XenoAtom.JsonRpc/.alta/plans/2026-12-22-json-rpc-1-0.md), in its own repository: contracts in C#, generated clients and services, on NuGet.
- [x] 4. [Writing a service](2026-12-22-services-04-writing-a-service.md): attributes, base library, SDK and tests without a machine.
- [x] **`XenoAtom.JsonRpc` 1.0.0 is on NuGet, and Melody uses the package** ([rule 6](#6-one-worktree-for-each-plan-and-main-always-builds)). It uses 1.1.0, which has the objects for plan 11.
- [x] 5. [The service manager](2026-12-22-services-05-service-manager.md): manifest, boot plan, start, restart. `melody.log` becomes the first real service.
- [x] 6. [PID 1 at its final size](2026-12-22-services-06-pid1-final-size.md): crash reports, devices and disks become services. Rescue mode.
- [x] 7. [Network and time](2026-12-22-services-07-network-and-time.md): the VM has an address and a correct clock.
- [x] 8. [Access from the PC](2026-12-22-services-08-access-from-the-pc.md): `melody.devlink`, the `melody` command, MCP. A changed service runs without a new image.
- [x] 9. [Two copies of the system](2026-12-22-services-09-two-copies.md): a broken image repairs itself.
- [ ] 10. [Packages and updates](2026-12-22-services-10-packages-and-updates.md): install, update and go back without a reboot.
- [x] 11. [Display and input](2026-12-22-services-11-display-and-input.md) leave System: apps show their GPU images, System draws nothing.
- [x] 12. [Hot Reload and profilers](2026-12-22-services-12-hot-reload-and-debugger.md): a change in less than a second. The debugger has [its own plan](2026-12-23-services-debugger.md), which waits for a decision and belongs to no milestone.
- [ ] 13. [The real machine](2026-12-22-services-13-real-machine.md): the same tools, on a PC with a network cable. **The work stops in the middle of this plan, until a person has set up the machine.**

## Rules for every plan

### 1. QEMU proves it

Everything is developed and tested in QEMU, on the same PC. A step that changes the running system is done when a boot test of [plan 1](2026-12-22-services-01-boot-tests.md) proves it. There are three kinds of tests:

| What | Where | Speed |
| :--- | :--- | :--- |
| Logic without Linux calls: state machines, parsers, plans | On Windows. Write the logic so that this is possible. | Seconds |
| Code that calls Linux | On Melody's kernel, as root, in a small VM of plan 1. Not in WSL: another kernel, and no root. | Half a minute |
| The whole system | Boot tests of plan 1 | A few minutes |

A real machine is used in the second part of plan 13 only.

### 2. Declare in C#, once

Services, contracts, devices, rights and targets are declared with **C# attributes**. The build writes the JSON files from them. Nobody edits these files, and no tool writes C# from them.

| File, written by the build | From |
| :--- | :--- |
| `<contract>.openrpc.json` | The interface with `[MelodyContract]` |
| `service.json` | The class with `[MelodyService]`, its other attributes and its constructor |
| `policy.json`, `boot-plan.json` | `[Grant]` and `[Target]` in the project of the image, and all `service.json` |

One of them is committed: the published description of a contract. The next build compares the interface with it and refuses a change that would break a client.

### 3. Every method of a contract is async, and runtime async is on

All projects for `net11.0` compile with runtime async. It is off today. One place turns it on, for all of them:

```xml
<!-- src/Directory.Build.targets -->
<PropertyGroup Condition="'$(TargetFramework)' == 'net11.0' and '$(MelodyRuntimeAsync)' != 'false'">
  <Features>$(Features);runtime-async=on</Features>
</PropertyGroup>
```

- It is in the `.targets` file, because `$(TargetFramework)` is not known yet in `Directory.Build.props`. Generators target `netstandard2.0` and must not get it.
- `dotnet build -p:MelodyRuntimeAsync=false` is the way back, and the second build of the CI (rule 4).
- Plan 4 adds this file. PID 1 is NativeAOT and gets it last, in plan 6, after its own boot test.

> [!WARNING]
> With NativeAOT on musl, runtime async fails on the **main thread** when many calls complete one inside the other: the runtime does not know how much stack is left there. A loop therefore runs on a thread of its own.

Four habits keep the contracts simple and robust:

- **`Watch…Async` gives states, not single changes.** The first value is the current state, each later one is the whole state after a change. A slow reader may skip some. The method has `[Idempotent]`, so the stream goes on by itself when the service starts again. A stream of events, such as keys, is called `Read…Async` and ends with its service.
- **A method that only reads and returns a `Task` has `[Idempotent]`.** When the service restarts during the call, the call is asked again.
- **What will grow is a text or an optional member** when it is in an answer, and not an enum or a derived type: a client cannot read a value or a type that it does not know. So an event of several kinds is a record with one optional member for each kind. An older client ignores the kinds that it does not know.
- **A message has at most 64 KiB.** What can become larger is a stream, whose values go in several messages, or a descriptor.

### 4. Arrays instead of spans in a method with an `await`

The compiler of SDK 11.0.101 does not report a `Span<T>` that is used after an `await` with runtime async ([roslyn#86469](https://github.com/dotnet/roslyn/issues/86469)). The program compiles, and the content of the span is lost.

So a method that contains an `await` uses `byte[]`, or another `T[]`, where a span would be natural, and says so:

```csharp
[ArrayInsteadOfSpan] // Change it when the compiler is corrected
private async Task<int> ReadAsync(byte[] buffer, int start, int length, CancellationToken cancellationToken)
```

- `ArrayInsteadOfSpanAttribute` is public in `XenoAtom.Melody`. `XenoAtom.JsonRpc` has an internal one. Searching for the name finds every method to change later.
- Methods without an `await` use spans as always.
- The CI builds everything a second time with `MelodyRuntimeAsync=false`. That compiler reports a forgotten span as `CS4007`.

### 5. The same names everywhere

| Project | Contains | Plan |
| :--- | :--- | :---: |
| `XenoAtom.JsonRpc` (own repository) | Messages, connections, generator. Knows nothing of Melody or Linux. | 3 |
| `XenoAtom.Melody.VmTests` | Boot tests | 1 |
| `XenoAtom.Melody.Services` | What the author of a service uses: attributes, `ServiceContext`, `MelodyHost`, `MelodyClient`, the event loop, packets with descriptors | 4 |
| `XenoAtom.Melody.Services.Generators` | Start code of a service, analyzers | 4 |
| `XenoAtom.Melody.Services.Testing` | `TestMachine` | 4 |
| `XenoAtom.Melody.Sdk` | MSBuild SDK of a service, writes `service.json` | 4 |
| `XenoAtom.Melody.Contracts` | The contracts of all built-in services, one folder for each | 5 |
| `XenoAtom.Melody.Image` | What the image contains and who may do what | 5 |
| `XenoAtom.Melody.Image.Development` | The same, with access from the PC | 8 |
| `XenoAtom.Melody.TestImage`, `XenoAtom.Melody.ProbeService` | The image of the boot tests, and a service in it that misbehaves on request | 5 |
| `XenoAtom.Melody.<Name>Service` | One built-in service, such as `XenoAtom.Melody.NetworkService` | 5–11 |
| `XenoAtom.Melody.Remote` | Library on the PC that talks to a machine | 8 |
| `XenoAtom.Melody.Tool` | The command `melody` on the PC, with its MCP server | 8 |
| `XenoAtom.Melody.Surfaces` | Images on the GPU for apps | 11 |
| `XenoAtom.Melody.Dashboard`, `XenoAtom.Melody.DemoApp` | The two first apps | 11 |

A built-in service has the id `melody.<name>`, and so has its contract. Projects stay next to each other in `src/`, as today.

### 6. One worktree for each plan, and `main` always builds

- Each plan has a branch and a git worktree of its own. Commits follow `AGENTS.md`: one logical step each, and its prefix (`Add`, `Fix`, `Enhance`, `Refactor`, `Add test`, `Update doc`).
- Each plan names the documents that change with it. Tests and documents are part of the step, not of a later one.
- New projects and new documents go in `src/XenoAtom.Melody.slnx`.
- A finished plan is merged into `main` and pushed. **What is pushed must build on GitHub**, with `XenoAtom.JsonRpc` from NuGet. So commits that need a new version of the library wait until its package is there.

### 7. Who does what

| Session | Task |
| :--- | :--- |
| **Coordinator** | Starts one session for each plan. Checks what it delivers: the diff, all tests, the boot tests. Corrects it, merges it, pushes, ticks the step above, and removes the worktree and its branch. |
| **One for each plan** | Owns the plan until everything in it is verified. Reports what it did differently. Does not merge or push. |
| **Another model** | Reviews and corrects the work of this session. For complex or sensitive parts, a third one does it too. |

Each plan ends with the parts that can be built at the same time, the files each one may change, and what must exist first. Sessions that write at the same time each need a worktree. The session that owns the plan defines the common types first, merges the parts, and runs the boot tests.

## How it is verified

The five points of the first milestone, first in QEMU (after the plans 10 and 11), then on a PC (plan 13):

- [ ] The machine boots from its disk and appears in `melody devices`.
- [ ] A changed service runs within 2 seconds after its build.
- [ ] A new image is installed over the network and confirms itself.
- [ ] A broken image is installed on purpose, and the machine comes back alone with the old one.
- [ ] An agent takes a screenshot, types text, and reads the logs and crashes of the previous boot.

## Decisions

| Decision | Choice |
| :--- | :--- |
| Start | From `main`, which contains the log service |
| Development | In QEMU. The first real machine has a network cable. |
| Messages between processes | JSON-RPC 2.0, described with OpenRPC |
| Library for them | `XenoAtom.JsonRpc`, own repository, starts from the generator of NeoAstra |
| Several calls in one message | `BeginGroup()`, in the first version |
| Services and apps | CoreCLR with the one .NET runtime of the image. Only PID 1 is NativeAOT. |
| Disk | Two copies of the system: one runs, the other one is replaced |
| Pairing with a real machine | When the USB stick is written, in plan 13 |
| Development images | Contain Kestrel. OpenSSL is in every image already. |
| User ids | `1,000,000 + 100,000 × user + app`. Built-in services have fixed ids from 900 to 999. |

## Risks

- **Runtime async is a preview feature.** One property switches it off (rule 3).
- **A plan was written before the ones it builds on.** Names in the code win over names in a plan. The session that finishes a plan corrects the next ones when something came out differently.

## Out of scope

**A system for people**: accounts, login, sessions of users, a desktop, apps with their own rights, sound, Wi-Fi. These plans prepare it (user ids, scopes that only shrink, a compositor), but its own plans come later. They depend too much on what these will teach.
