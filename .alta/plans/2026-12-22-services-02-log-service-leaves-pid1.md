---
title: "Services 2: the log service leaves PID 1"
status: in-progress
created: 2026-12-22
summary: PID 1 and System write to the kernel log and nowhere else. System starts and watches the log service, which also stores what PID 1 said before it ran. After this plan PID 1 starts System and nothing else.
---

# Services 2: the log service leaves PID 1

Today PID 1 starts the log service, keeps its sockets, restarts it and asks it for messages: 392 lines in the one process that must never fail. After this plan PID 1 writes to the kernel log, as the kernel itself does, and starts System and nothing else. System runs the log service, and no message of PID 1 is lost, not even one from before the disk was mounted.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 1](2026-12-22-services-01-boot-tests.md).

## What changes

### One way for each message

```mermaid
flowchart LR
    I["PID 1"] -->|"writes"| K["Kernel log, 2 MiB"]
    N["Kernel"] --> K
    S["System"] -->|"writes"| K
    K --> L["melody-log"]
    S -->|"starts, asks, stops"| L
    L --> D[("/melody/log/system.db")]
    I -.->|"copy, while System does not run"| E["/melody/early-log"]
    E -.->|"read at the next start"| L
```

PID 1 and System write to `/dev/kmsg` and to no socket. So no message has two ways, and none is stored twice. The other processes get a socket each, in plan 5.

`KernelLog` writes these lines already. Only the name of System is new, with its process id, because System can start several times in one boot:

```text
<14>melody-init: [supervisor] #7 Spawned Stage 2 generation 'dev-68a00699' (pid=604); awaiting readiness within 30s.
<12>melody-system[604]: [input] No keyboard was found.
<11>melody-system[604]: [display] The display cannot start.
<11>melody-system[604]:     System.IO.IOException: Device or resource busy
```

| In the kernel log | In the database |
| :--- | :--- |
| `melody-init` | Source `melody.init`, process 1 |
| `melody-system[604]` | Source `melody.system`, process 604 |
| `<11>` is 8 + the level of the kernel | Level `Error` |
| `[supervisor]`, `#7` | `logger`, `event_id` |
| Same name, then four more spaces | Another line of the message before it: column `exception` |
| Any other name with a priority above 7 | Not stored, as today |

### Reading the kernel log correctly

`KernelRecord` moves from the log service to `XenoAtom.Melody/Diagnostics/`, because PID 1 will read the kernel log too. Three rules are new:

1. **Decode.** `/dev/kmsg` shows every byte below 0x20 or above 0x7e, and `\`, as `\xNN`. An `é` arrives as `\xc3\xa9`.
2. **Join.** The lines of one message are separate records, and records of the kernel can come between them. So one message per name stays open. It is complete when the next message of that name begins, or 200 ms after its last line.
3. **Never save a number too early.** A restart continues after the saved number. So the reader hands messages over only up to a number that no message crosses, and the store adds them together with this number. Then every commit is right, also one that `LogStore` makes by itself, and none has to cut a message.

Kernel, PID 1 and System each get their own rate limit (10,000 messages in 30 seconds, as today).

### System runs the log service

`LogServiceHost.cs` moves from `XenoAtom.Melody.Bootstrap` to `XenoAtom.Melody.System`. System starts it first, before the display.

| Today, in PID 1 | Now, in System |
| :--- | :--- |
| `Poll()` from the loop of PID 1 | From a timer, every 250 ms. A lock protects the class, because the development channel asks from another thread. |
| Group `/sys/fs/cgroup/melody-log` | `/sys/fs/cgroup/melody-last/melody.log-<number>` |
| The kernel kills the service with its parent | Not any more: `ComponentLaunchSpec.OutlivesParent = true` leaves out the flag `PidFdAutoKill` |
| `CreateWriter()` for the messages of PID 1 | Removed. The sockets for other sources stay, with their tests, for plan 5. |
| PID 1 says whether `/melody` is on a disk | `CrashReporter.IsDiskMount("/melody")`, the check of the crash reports |

This class is temporary. Plan 5 replaces it with the service manager, so it changes only as much as this table says.

### When System ends first

```mermaid
sequenceDiagram
    participant S as System
    participant L as melody-log
    participant I as PID 1
    Note over S: crashes
    L->>L: its connection to System is closed:<br/>read what is left, commit, end
    I->>I: kill the group "melody" at once
    I->>I: wait until the group "melody-last" is empty, 2 s at most
    I->>I: copy the kernel log to /melody/early-log
    I->>S: start System again
    S->>L: start the log service again,<br/>it continues after its last number
```

- `LogServer` returns at once today when its connection closes. It first reads until every source is closed, 1 second at most. It does not mark the boot as ended: only the message `Stop` does.
- PID 1 knows one name, `melody-last`: processes in this group get 2 seconds, all others none. It does not know that a log service exists.

### The copy that PID 1 makes

The log service cannot store what PID 1 says while no log service runs. Today it runs from the mount of `/melody` on, so PID 1 copies the kernel log to the disk at each moment after which these messages could be lost:

- when it has mounted `/melody`, because it can crash before System starts,
- **each time System has ended**,
- before each prompt of the recovery console, because the user may switch the machine off there,
- every 10 seconds while it waits for a build, for System to be ready, or for a command, and when it cannot continue,
- just before a reboot or power off.

There is no other condition: every boot test uses this path. After the first copy, PID 1 only adds the records that are new. So the file keeps what the kernel overwrites during a long stay in the recovery console, and nothing is written while nothing happens.

```text
melody-kernel-log 1 3f0c2a5e-8d1b-4c60-9a57-0b7e4d1c2f33 7.3.10-0-lts 1797968196121
14,812,1317104,-;melody-init: [log] ...
```

The first line contains the version of the format, the boot id, the kernel, and the start of the boot in Unix milliseconds. The records follow exactly as `/dev/kmsg` returns them.

- **File:** `/melody/early-log/<boot-id>.txt`, written as `.tmp` and then renamed. PID 1 keeps the latest four.
- **Rights:** the folder belongs to root, and group 901 may read it. PID 1 must never write in a folder that a service controls: a link placed there could make it overwrite any file.
- **Import:** when the log service opens its database, it reads each file. It adds the records whose number is higher than the one it has for that boot, the current boot last: its file has what the kernel overwrote before System started. It imports *before* it adds the row of the current boot, because `logs -1` counts rows. The row of a boot stays as long as its copy exists, also when all its messages were removed. Otherwise the copy would come back as a new boot.

### Who answers questions about logs

| Where | Before | After |
| :--- | :--- | :--- |
| Recovery console, `logs [warnings]` | Memory of PID 1 | The last 100 messages of this boot from the kernel log: PID 1, System and the kernel. It shows what System said before it failed. |
| Recovery console, `logs -1` | The log service | Not available until plan 6, which replaces the console with a rescue mode. The console says so. |
| Development channel | – | New operation `logs`, answered by System |
| MCP | – | New tool `guest_logs` |

```json
{ "version": 1, "id": "7", "op": "logs", "payload": { "boot": -1, "warningsOnly": true, "count": 100 } }
```

The answer is `{ "text": "..." }`, the text that the console shows today.

### Kernel command line

`KernelCommandLine.CrashDiagnostics` becomes `KernelCommandLine.Diagnostics`, with a larger kernel log (128 KiB today):

```csharp
public const string Diagnostics = "panic=10 printk.devkmsg=on log_buf_len=2M";
```

## Steps

After each step the system boots and all tests pass.

- [x] 1. **Read the kernel log.** Move `KernelRecord` and add decoding, the name with its process id, and joining, as `XenoAtom.Melody/Diagnostics/KernelLogReader.cs`. It gets bytes and a clock and makes no Linux call, so it is tested on Windows.
- [x] 2. **PID 1 writes only there.** `LogServer.ReadKernel` stores the sources `melody.init` and `melody.system`. In the same commit PID 1 stops using its socket (`LogServiceHost.CreateWriter`), otherwise its messages are stored twice.
- [x] 3. **System writes only there.** `XenoAtom.Melody.System/Program.cs` opens `KernelLog.TryOpen($"melody-system[{Environment.ProcessId}]")` and gives it to `SystemLog.Start`. `LaunchSystem` no longer creates a socket for it. `KernelCommandLine.Diagnostics` comes with this step.
- [x] 4. **Move the log service.** `LogServiceHost` and its tests go to System, with the changes of the table. Remove from PID 1: `SuperviseLogService`, `WaitWithLogServiceAsync`, the log part of `PollServices`, `StartLogService`/`PollLogService`/`QueryLog` of `IBootstrapPlatform`, the stop in `ExecuteReboot`. Add the operation `logs`, `MelodyGuestChannelClient.LogsAsync` and the tool `guest_logs`.
- [x] 5. **End in the right order.** `OutlivesParent`, `LogServer` reads the rest when its connection closes, `CgroupManager.WaitUntilEmpty(TimeSpan)`, and `SupervisedSystemProcessHandle.StopAndCleanup` uses it for `melody-last`.
- [x] 6. **Copy and import.** `XenoAtom.Melody.Bootstrap/KernelLogCopy.cs`, called by the controller at the moments listed above and in `ExecuteReboot` before the sync. The import in `LogStore`. The log service gets a read-only grant for `/melody/early-log`.
- [x] 7. **Recovery console.** `logs` reads the kernel log through `KernelLogReader`.
- [x] 8. **Documents.** `doc/01-design/02-boot-and-self-hosting.md` (Logs, Log Service with a new diagram, Failures of PID 1, kernel parameters, filesystem layout), `06-build-qemu-and-mcp.md` (`logs`, `guest_logs`), `07-open-questions.md` (the role of PID 1).

## How it is verified

Boot tests, with `vm.LogsAsync(boot, warningsOnly)` over the development channel:

| Test | What it does | What it must see |
| :--- | :--- | :--- |
| `Stores_what_PID_1_said_before_the_disk` | Boots | `[melody.init] [bootstrap] #1` exactly once, and the message of the kernel with `log buffer data + meta data: 2097152` |
| `Keeps_the_last_words_of_System` | `melody.test_crash=system-ready` | After the second start: the last message of the first System, and `exited unexpectedly` of PID 1, each once |
| `Keeps_the_log_of_a_boot_without_System` | `melody.test_crash=system-start` until the recovery console, power cut, boot with an update: PID 1 does not start a generation again that failed three times | `logs -1` shows the messages of that boot |
| `Does_not_end_a_boot_whose_System_is_not_ready_in_time` | `melody.test_crash=system-hang melody.grace_sec=1`, new: PID 1 stops a System that does not get ready. Until the recovery console, power cut, boot with an update | `logs -1` says that the boot did not end normally |
| `Starts_the_log_service_again` | `melody.test_crash=log-service`: System kills the service once, one second after it is ready | A message written while it was not running is stored, once |
| `Keeps_its_logs_after_a_power_cut` | Test of plan 1, now with `vm.LogsAsync(-1)` instead of the recovery console | As before |

Unit tests: escaped bytes, two names with kernel records in between, a message cut into three records, an open message at a commit, the same copy imported twice, a copy that ends in the middle of a line, a copy with a wrong first line.

- [x] All tests above pass, and the tests of plan 1 still do.
- [x] `grep -ri logservice src/XenoAtom.Melody.Bootstrap` finds nothing.
- [x] By hand: `melody-builder dev`, then the tool `guest_logs` shows PID 1, System and the kernel in the order of time.

## Parts for sub-sessions

| Part | Steps | Files | Needs |
| :--- | :---: | :--- | :--- |
| Reader and log service | 1, 2, import of 6 | `XenoAtom.Melody/Diagnostics`, `XenoAtom.Melody.LogService` and tests | – |
| PID 1 and System | 3, 4, 5, copy of 6, 7 | `XenoAtom.Melody.Bootstrap`, `XenoAtom.Melody.System`, `XenoAtom.Qmp.McpServer` and tests | Step 1 |

It is a small plan: one session can do it alone.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Where early messages go | The kernel log | PID 1 writes there already. It survives the end of every process, keeps the order with the kernel's own messages, and the firmware keeps its end after a kernel panic. |
| When PID 1 copies it | Always, not only after a failure | One path, used in every boot. It also keeps the last messages of a normal end. Without the copies after the mount and while PID 1 waits, a crash of PID 1 or a power cut would lose messages that the log service stores today. |
| Limits of a message | 900 bytes per line, 5 KiB in total, as `KernelLog` has today | PID 1 and System write few and short messages. Services will use sockets without this limit. |
| The log service itself | Stays the NativeAOT program `melody-log` | It becomes a CoreCLR service with a contract in plan 5 |

## Risks

- **A driver writes so much that unread messages are overwritten.** 2 MiB hold thousands of lines, and the log service reports when it happens, as today.
- **`log_buf_len` is ignored.** The first boot test checks it.

## Out of scope

- The log service as a real service with a C# contract: plan 5.
- Core dumps, devices and disks, which are still in PID 1: plan 6.
