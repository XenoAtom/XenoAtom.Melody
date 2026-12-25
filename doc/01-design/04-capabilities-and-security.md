# 04 — Capabilities, Security & IPC

Melody uses **capability-oriented policy over Linux**, not a claim that Linux becomes a pure object-capability kernel. Bootstrap, the initial System host, native drivers and the runtime are trusted. Services, apps and source-build workers are confined even if they invoke raw native/BCL APIs.

## Authority and Routing

- **The image grants; services request.** The `service.json` of a service says what it needs, and the `policy.json` of the [image](../02-services/02-service-manager.md) what it gets. A service cannot authorize itself by naming a device, a path or another service.
- **Bind endpoints to launches.** System creates the connection of a process before it starts it, and records the service, its rights and the process. IDs, PIDs and FD numbers that a client sends are not authentication.
- **Credentials have scope.** `SO_PEERCRED` on a socketpair reflects its creators, not whichever child later inherits it. Where sender identity matters, validate kernel-supplied per-message credentials against the launch record and namespace/UID policy. A transferable endpoint is otherwise a bearer capability.[^unix]
- **Route only authorized operations.** A service receives a connection that [System has checked](#between-two-services). Never resolve a path that a client sends with the credentials of System.
- **Attenuate explicitly.** Derived rights are an intersection of the caller's grant and policy. Reduced directory access uses a confined subtree/open operation; “read-only” metadata on a writable FD has no kernel effect.
- **Revocation is limited.** Closing a descriptor does not revoke the copy, the mapping or the queued I/O of somebody who has received it. Only a service in between, or the end of the process, takes a right away; some device access cannot be reclaimed in place.

## Resource Contracts

| Resource | Kernel Mechanism | Actual Boundary |
| :--- | :--- | :--- |
| Directory | Mount in the [view of the process](#component-file-view), and a Landlock rule on it. System itself opens paths with `openat2`, beneath a folder and without links | Resolution flags protect one operation only. Raw directory FDs need process-wide mount/DAC/Landlock restrictions too |
| Process | pidfd | Stable process reference, not unlimited authority: signaling/access still have permission checks; waiting is normally for children. The pidfd of a process that Melody started also [keeps it alive](03-linux-uapi.md#process-lifetime), so it never leaves the supervisor. Offer methods of a service rather than `pidfd_getfd` to apps |
| Memory | Size-sealed memfd or immutable sealed blob | Size seals prevent truncation, not modification or all mapping faults. Validate size/type/seals before mapping |
| GPU surface | dma-buf plus explicit fence and metadata | Buffer access, not trusted contents or revocation; validate dimensions, format, planes, offsets, strides and lifetime |
| Device | Pre-opened DRM/input FD | Device ioctls expose substantial authority. Primary DRM/input stay privileged; render-node access is an explicit trusted graphics profile |
| Service | Connected `AF_UNIX/SOCK_SEQPACKET` | Bounded typed RPC, with rights bound to the connection; no ambient discovery directory |
| Network | Dedicated net namespace and socket grants | No external interfaces/routes or inherited network sockets by default. A service with the network shares the one of the machine, and only [`melody.network`](../02-services/03-network-and-time.md#the-network) can change its addresses and routes. Landlock also refuses to bind, connect or send over TCP and UDP. Its rights select ports, not addresses, so they are a second layer and not a firewall |

## Spawn Confinement

```mermaid
flowchart LR
    P["Approved policy"] --> S["Native launcher"]
    S --> N["Own mount namespace / identity / cgroup / FD allowlist"]
    N --> D["Drop setup authority + no_new_privs"]
    D --> L["Landlock + tested seccomp profile"]
    L --> E["Execute component"]
```

The detailed ordering and user-namespace barrier are in [03](03-linux-uapi.md#safe-spawn-boundary).

- Give components a [minimal filesystem view](#component-file-view). Avoid shared UIDs, host-root dirfds, ambient sockets and writable loader paths.
- The supervisor requires Landlock ABI v10 for UDP, handles every right of that ABI and grants only filesystem access. ABI v11 is not required: the launcher already sets `no_new_privs`. The launch fails if a granted directory is missing or the ABI is too old. Optional runtime paths may be absent.
- No TCP or UDP ports are granted. Signals and abstract UNIX sockets are scoped to the domain. For pathname UNIX sockets, `RESOLVE_UNIX` blocks connections outside the domain, even in a granted directory. It does not block connections within the domain, but creating a socket file separately requires `MAKE_SOCK`. Melody's `create` grant covers only regular files and directories.
- `LandlockDenialLog` reads a dedicated tracefs instance, not the audit log. The host writes a burst of up to 20 lines, then two lines per second, including the summaries that count the events not shown. What a mount refuses, such as .NET writing the names of its threads to the read-only `/proc`, is not a Landlock denial. The trace is best effort, not a record of seccomp refusals.
- Landlock does not retroactively confine pre-opened files. `IOCTL_DEV` rights attach when a device is opened; a pre-opened device grant does not gain a per-ioctl sandbox merely by passing it to a confined child.[^landlock]
- Before exec, seccomp denies kernel administration, mounts, namespace creation, key rings and selected cross-process operations with `EPERM`. `clone3` returns `ENOSYS` so libc can fall back to flag-checked `clone`. Numbers above the pinned tables also return `ENOSYS` for supported ABIs. `SeccompProfileTests` checks the compiled filter against the reviewed list on both architectures. Keep `io_uring` policy consistent with [03](03-linux-uapi.md#io_uring-optional-performance-explicit-authority).
- Enforce cgroup memory/CPU/pids limits, FD limits, and IPC/buffer quotas. Bound logs and [crash reports](02-boot-and-self-hosting.md#crash-reports). Resource exhaustion is part of the isolation model.
- Reports can expose command lines and register values, and so a few characters of a [password](../02-services/09-settings.md#where-the-text-can-be). Full dumps also contain process memory. Root owns the directories (`0700`) and files (`0600`). A confined component has neither them nor the [coredump socket](03-linux-uapi.md#core-dumps) in [its view](#component-file-view), and no Landlock rule for them.
- Launch with an environment allowlist. Do not inherit `LD_PRELOAD`, loader search paths, CLR profiling/startup hooks, or arbitrary .NET host overrides from editable source/config.

### Component File View

What a component was not granted does not exist for it. `ComponentFileView` turns the launch specification (`ReadOnlyRuntimePaths` and `Grant.Directories`) into a mount namespace and a Landlock ruleset, in one pass over one list. The mounts are the first layer, and Landlock is the second: it still refuses what a mount would show by mistake.

```mermaid
flowchart LR
    L["Runtime paths + granted directories"] --> T["One detached mount per entry"]
    T --> R["Landlock rule on that mount"]
    T --> V["Tree on a small tmpfs"]
    V -->|"open_tree(OPEN_TREE_NAMESPACE)"| N["New mount namespace"]
    N -->|"setns in the launcher"| C["Component"]
    R -->|"landlock_restrict_self"| C
```

- **Never attached to the host:** The tree is made of detached mounts and becomes a namespace in one call (Linux 7.0). No mount appears in the namespace of the supervisor, and all of them are private, so no mount event propagates in either direction.
- **Lifetime:** Only the processes of the component keep the namespace. The supervisor closes its descriptor after the start, and the kernel closes it when the supervisor crashes. Nothing has to be unmounted, however the component ends.
- **Options:** Every mount is `nosuid`, read-only unless the grant can write, `nodev` except for individual devices, and `noexec` unless the grant can execute. These restrictions apply recursively and never clear stricter source flags.
- **Overlaps:** Rights at the same normalized path add up. Runtime paths and grants include submounts unless a grant at that path sets `NoCrossMount`: then the view shows the underlying directory instead. Explicit child mounts go on top, at existing mountpoints only. Landlock adds rights from ancestors across mounts; a child rule cannot subtract them.
- **Refused grants:** Neither `/` nor any path at, above or below `/mnt/os` is allowed: both image views share inodes. Only runtime paths may name a final link such as `/lib`; its target goes through the same checks. Only the exact runtime entries below can request procfs and the cgroup tree, never host directories inside or above them. A [kernel right](#kernel-rights) of a service is the exception: System adds its directories itself, and they replace the private ones at the same path.
- **`/proc`:** An instance with `subset=pid` has no global files, such as `/proc/sys`, `/proc/cmdline` and `/proc/kallsyms`. With `hidepid=ptraceable` it lists only the processes that the component could trace, which its Landlock domain limits to its own. This needs no PID namespace. .NET takes its limits from the cgroup and from system calls.
- **`/sys/fs/cgroup`:** Only the component's cgroup, mounted from the same directory FD used for `CLONE_INTO_CGROUP`. .NET finds its memory and CPU limits there.
- **`/`:** It has no Landlock rule, because a rule covers everything beneath its directory and would extend every grant. A component can resolve paths through it but not list it.

Each layer has an error of its own, so a test can see which one has refused an operation (`ComponentFileViewTests`, `ComponentLandlockTests`, `ServiceSandboxTests`, and `A_service_gets_only_what_was_granted` in the real system):

| Operation | Expected | Layer |
| :--- | :--- | :--- |
| Open `/melody/bin`, `/sbin`, `/mnt/os`, `/dev/shm`, `/proc/sys` or `/proc/1` | `ENOENT` | Mount namespace |
| Create a file in the folder of the service | `EROFS` | Read-only mount |
| Create and delete a file in its state | allowed | Grant |
| Open `/`, connect to a visible UNIX socket that every user may use, connect over UDP | `EACCES` | Landlock |
| Call `open_tree_attr` | `EPERM` | seccomp |

## Sandbox of a Service

A [service or an app](../02-services/02-service-manager.md) starts with `ComponentSupervisor.StartService`. It gets what it asks for and what the [image grants](../02-services/02-service-manager.md#grants), and no more:

| Layer | Every service | Only with a grant |
| :--- | :--- | :--- |
| User | A user and a group of its own, never root | |
| Capabilities | None | Those of a kernel right, such as `CAP_SYS_TIME` |
| Files | Its folder and .NET (both read-only), a private `/tmp` that can take half of its memory limit, and `/melody/state/<id>` if it asks for it | The directory of a device class, and what it reads about the devices. With the network, `/run/melody/network`, read-only |
| Devices | `/dev/null`, `/dev/zero`, `/dev/urandom` | The group of the device class, which decides what it can open |
| Network | A network namespace without interfaces | The network of the machine, and the ports to listen on (Landlock) |
| Sockets | Unix only, without `listen` | TCP, UDP, and netlink for reading the routes |
| Descriptors | `/dev/null` as 0 to 2, the connection to System as 3, the socket for its log as 4. Only `melody.log` has the kernel log as 2 | What a kernel right opens, over the connection |
| Limits | Memory, processes, processor time, open files (cgroup and `RLIMIT_NOFILE`) | |

| Device class | Directory | Groups | Read-only |
| :--- | :--- | :--- | :--- |
| `input` | `/dev/input` | `input` | |
| `disks` | `/dev`, where devices of other groups are visible, but cannot be opened | `disk` | |
| `gpu` | `/dev/dri`, only the render nodes | `render` | The list of the Vulkan drivers (`/usr/share/vulkan`), `/sys/dev/char`, and the directory of each GPU in `/sys/devices` |
| `display` | `/dev/dri` | `video`, `render` | `/usr/share/vulkan`, `/sys/class/drm`, `/sys/dev/char`, `/sys/devices` |

- **State:** `/melody/state/<id>` belongs to the user of the service and has the mode `0700`. The data belongs to the id of the service: when the user of an id changes, with a package or a new image, System gives the directory and its content to the new user before the start, without following a link or crossing a mount (see [Data](../02-services/05-packages-and-updates.md#data)). Any other directory of another owner is refused. The directory has no limit of its size yet.
- **`gpu` and `display`** are always to write. Their drivers do not ask how a node was opened, so a service that may only read could also draw. An image that wants to grant only the reading is not built (`PLAN007`). With `gpu` alone, the names of the other nodes are visible, but it cannot open them.
- **What a driver reads about its GPU** is in `/sys`. Each app can have `gpu`, so it does not see the rest there, such as network addresses and serial numbers. A GPU that is plugged in later is only there after the next start of the app. The display sees all devices, because its card can appear at any time.
- **`input` for reading** does not change a device. The drivers would also allow it: a service could keep all input to itself (`EVIOCGRAB`), or make another key the power button (`EVIOCSKEYCODE`). So the seccomp filter refuses these `ioctl` calls.
- **Devices that come later** appear in a service that already runs. `/dev/input` and `/dev/dri` contain a file `.keep`: the kernel would otherwise remove the directory with its last device, and the service would look into the removed one for ever.
- **Ports:** Landlock checks the ports in `bind` and `connect`. A service that calls `listen` without `bind` gets a random port that Landlock does not see. Without a granted port, `listen` is refused, and a service does not get one this way. **A service with at least one granted port can open more, random ones.** This is accepted: it could already offer the same on its own port, and nobody is told the random one. Do not rely on Landlock as a firewall.
- **Slow closes:** `SO_LINGER` and `TCP_ULP` are refused with `ENOPROTOOPT`. With them, the last `close` of a socket can wait, and System closes descriptors that a service has sent. It closes them on another thread than its loop, too.
- **Send buffers:** What waits in a socket counts for the memory of the process that sends. A client creates both ends of its connections, so with `SO_SNDBUF` it could decide how much a service holds for it: up to 8 MiB for each connection since Linux 6.18, and eight of them ended a service with 64 MiB. So System sets `net.core.wmem_max` to 106,496 before the first service starts. The kernel doubles it to 212,992, which is what each socket has by default. Only `CAP_NET_ADMIN` goes beyond it, with `SO_SNDBUFFORCE`: System does it for the messages that wait for the log service, and `melody.network` could. TCP grows its buffers with `net.ipv4.tcp_wmem`, so nothing changes for it.
- **A previous process** is killed, with all that it has started, before the next one starts. When the kernel cannot end it within 500 ms, the start fails.
- **Memory over a restart:** The cgroup of a service stays from one process to the next. A file in memory that System keeps for the service, or that is under way in a socket, still counts for its limit. Otherwise a service could take more with each start.
- **Other processes:** A service can find out that a process exists, with `kill(pid, 0)` or `pidfd_open`. It cannot send it a signal, and `/proc` shows only its own.
- **Abort:** `SIGABRT` makes .NET write a [crash report](02-boot-and-self-hosting.md#crash-reports). Its handler can wait for a thread that hangs, so System sends the signal again after 500 ms, and the second one ends the process.

`ServiceSandboxTests` starts a program in this sandbox on the kernel of Melody and checks each refusal, and that the same operation works with the grant. A start takes about 5 ms until the program runs.

### What Development Opens

A service that a developer works on has the sandbox that it will have when it is installed, so a missing right shows while it is written. Hot Reload and profilers need three openings. They are a part of `ServiceLaunchSpec` (`Development`) and of no manifest and no grant, so a service cannot ask for them:

| | Every service | During development |
| :--- | :--- | :--- |
| Diagnostics of .NET | Off | On, without those for a debugger. Their socket is in `/run/melody/diagnostics/<id>`, the only folder where Landlock allows one. It is a file system of its own for each process, and also its `TMPDIR`. The kernel removes it with the process, also after a crash. Such a process never gets a [password](../02-services/07-hot-reload-and-profilers.md#passwords) |
| `listen` | Only with a granted port | Allowed, because the diagnostics listen on a Unix socket |
| TCP | Only with the network | With Hot Reload, one port on `127.0.0.1`. Without the right to the network, the service still has a network of its own: System creates it before the process, listens in it, and Landlock allows only this port |

- **System has the other end** of each opening as a descriptor (`SandboxAccess`), because a service could put a link at each path that it can write. It closes them with the process, and the port for Hot Reload already when the agent has its connection. When no tool wants one, the port closes 30 s after the start.
- **None of it outlives development.** A service can give System [a descriptor to hold](../02-services/01-writing-a-service.md#file-descriptors) for its next process. When that one starts normally, it gets only the devices and the files in memory of one for development, and System closes the rest.
- **A service with the network** shares the loopback device with others. System gives only connections of the user of the service to the developer. During development, such a service can also listen on a random port (see *Ports* above).

### Kernel Rights

A service has no capability and no directory of the kernel, unless the policy of the image grants a `KernelRight` to it. Each right is one row in `KernelRights.cs`:

| `KernelRight` | Capability | System calls allowed again | What System adds |
| :--- | :--- | :--- | :--- |
| `ReadKernelLog` | | | Descriptor `kernel-log` of `/dev/kmsg` for reading, `/melody/early-log` to read |
| `SetTime` | `CAP_SYS_TIME` | `clock_settime`, `settimeofday` | |
| `ManageNetwork` | `CAP_NET_ADMIN` | | `/run/melody/network` to write, if the service also has the network |
| `ReceiveCrashDumps` | | | Descriptor `coredump-socket`, `/sys/fs/cgroup` of the whole machine to read |
| `ReadKernelCrashes` | | | `/sys/fs/pstore`, whose group becomes the one of the service, with the mode 0770: it can delete the records |
| `LoadModules` | `CAP_SYS_MODULE` | `init_module`, `finit_module`, `delete_module` | Descriptor `kernel-command-line` of `/proc/cmdline` for reading, because it has the options for modules |
| `ManageDevices` | `CAP_CHOWN`, `CAP_FOWNER`, `CAP_DAC_OVERRIDE` | | Descriptor `uevents`, `/sys` and the names of cards in `/usr/share/hwdata` to read, `/dev` to change owners, modes, folders and links |

- **Capabilities without root:** The launcher keeps the capabilities of the rights in the ambient set and drops all others from every set, the bounding set included. `no_new_privs` keeps a program from getting more.
- **`LoadModules` is safe only with a check of the signature:** who may load any module controls the kernel. So every start of Melody has [`module.sig_enforce=1`](02-boot-and-self-hosting.md#failures-of-pid-1), and the kernel takes only modules that its own package has signed. Nobody can switch it off while the machine runs.
- **`ManageDevices` opens no device:** its `/dev` is mounted `nodev`, and its `/sys` is read-only, whatever the capabilities allow. A service cannot have it together with a class of devices in `/dev` itself.
- **A program of the image** (`[UseProgram]`) appears as `/sbin/<name>`. It runs in the sandbox of the service, and inherits none of its connections.

### Between Two Services

`ConnectionBroker` in System connects a client with a provider. The client asks on its connection to System, so System knows who asks, whatever the message says. System then checks the contract and the permissions against `policy.json`, and tells the provider the name of the client and its permissions.

- **What System reads from a service is untrusted:** a message that is no JSON, too long, or not in the contract ends the connection, and with it the process. A method can only take as many descriptors as its contract allows, and every other one is closed.
- **A service that does not read** cannot block System: its queue is limited, and the connection ends when it is full.
- **A client that does not read** can use only a part of the memory of a service: it has a limit for its connections and objects, and each of them one for the answers that wait. Then its next calls wait too. The contracts of System itself have the same limit for the answers. A small service can [still reach its memory limit](../02-services/01-writing-a-service.md#limits), for example with several such clients.
- **A client that calls too much** does not hold up the others. A service reads the messages of all connections of one user, and of the objects that it got, within one share of each turn of its loop: 64 messages or 0.5 ms. An answer that has waited for a full socket counts too. All clients that have used up their share take turns, and have the time of about one share in each turn together, so the wait of the others does not grow with their number. System does the same with the connections of a process to its own contracts. Its connection for starts, stops and checks has a share of its own, so it never waits behind the calls of a client. A method that computes for long still blocks its service.
- **A service that asks for too much** reaches a [limit](../02-services/02-service-manager.md#connections) for itself, and not for the others. A new process does not get around it: when a process has ended, System ends its connections, also those whose end it has hidden in a descriptor that System keeps.

### Services and Their Settings

Every client of `melody.services` can see [which services run and why](../02-services/02-service-manager.md#why-does-it-not-run), and every client of `melody.settings` which [settings](../02-services/09-settings.md) there are. These operations need a permission of their own:

| Permission | What it allows | Who has it in `XenoAtom.Melody.Image` |
| :--- | :--- | :--- |
| `melody.services/control` | Start, stop or restart any service | `melody.dashboard`, which starts the demo and the settings page |
| `melody.services/power` | Switch off the machine, reboot it or start another generation | `melody.input`, for the power button |
| `melody.settings/read` | Read all settings with their values, and their history | `melody.settings-page` |
| `melody.settings/propose` | Ask a person for a change of a setting | Nobody |
| `melody.settings/change` | Change any setting, and answer the questions of others for a person. No package can have it | `melody.settings-page`, where [only a person can answer](../02-services/09-settings.md#the-settings-page) |

- **The permissions are independent.** The dashboard can start a service but cannot list or change its settings.
- **In a development image,** `melody.devlink` has all of these permissions. Each [paired PC](#access-from-the-pc) uses them through this service, which tells System which PC it is.
- **Nobody answers their own question.** System knows who asks from the connection, and for a PC from its paired key.
- **When a setting changes,** System logs the caller, the group and the name of the setting. It omits the value, and the key of an entry. For a change from a PC, the caller is `melody.devlink`. The history also has the name of the PC, the reason, and who has allowed the change.
- **Passwords are not among these values.** Every client sees only whether there is one. Only a service of the image with `Secrets = true` in its grant gets the text, at its start. [Passwords](../02-services/09-settings.md#passwords) has the limits: the disk is not encrypted, and a paired PC of a development image can replace the service or System.
- **All other settings are not secrets.** The kernel logs its command line, including `melody.set`. A service can also report what it uses. For example, `melody.network` logs the addresses of the cards.

### Screen and Keys

An app gets the contract `melody.display` and nothing else of the [display and the input](../02-services/06-display-and-input.md): no card, no keyboard. Some permissions reach further:

| Permission | What it allows | Who has it in the image of Melody |
| :--- | :--- | :--- |
| `melody.display/capture` | The names, titles and pictures of all surfaces | Nobody |
| `melody.input/read` | Each key and each movement, whichever app is in front | `melody.display` |
| `melody.input/inject` | Pressing keys and moving the pointer, as a person does | Nobody |

- **Only the app that the screen shows gets keys.** When the screen shows another one, the one before gets nothing more, not even the end of a key that is down: it is told that it has lost the keys. The new one gets nothing of a key that was pressed earlier.
- **`Alt+Tab` changes who is in front, and so does a new surface.** An app can therefore show itself at any time and get what is typed from then on, but not without being seen. A desktop [has to decide](07-open-questions.md#q7-graphics-scope-and-host-acceleration) who may do that.
- **Each PC that a development image [lets in](#access-from-the-pc)** has all permissions, the three above included.

## Access From the PC

A development image lets the PCs in that are paired with it, over the network, with the service `melody.devlink` on port 7700. [Developing From the PC](../02-services/04-from-the-pc.md) shows how to use it.

> [!WARNING]
> This access is full control of the machine. Each PC can call every contract with every permission, and replace each service and System itself.

| Layer | Rule |
| :--- | :--- |
| Image | Only an image with `[DevelopmentImage]` may grant `KernelRight.ReadPairing` and `Contracts = ["*"]`, else its build fails with `PLAN009`. The image of a release has neither `melody.devlink` nor `melody.deploy`, nor ASP.NET Core |
| Keys | The PC and the machine have a key each, and each side knows the SHA-256 of the public key of the other. Both are compared during the TLS 1.3 handshake, before the first byte of a request. No certificate authority, name or date counts, so it also works while the clock is wrong |
| Pairing | `pairing.json` has the key of the machine and the hash of the first PC. A VM gets it from QEMU over `fw_cfg`. A real machine has it as `/melody/pairing.json`, and takes it at its first start from the [stick that `melody usb` has made](02-boot-and-self-hosting.md#a-stick-for-a-real-machine). The `.img` file of the stick has the key too: it is created with access for its user only, on Windows as on Unix, even in a shared output folder. Delete it when the stick is written. Only root can read it on the machine: System passes it to `melody.devlink` as an open file. Without it, the service runs and says so, but listens nowhere |
| More PCs | A PC that gets in can add others with `melody pair add`, by the hash of their key, and remove them. There are at most 16. `melody.devlink` keeps them in `pcs.json` in its state directory, together with the hash of the key of the machine: after a new pairing, none of them gets in. A PC that is removed loses its connections at once. The first one can only be replaced, by a new pairing |
| Finding | Everybody in the network can read the name of the machine, its addresses, the hash of its public key and the version of Melody: `melody.devlink` answers questions for them on UDP port 5353, with multicast DNS. Names and addresses from the network prove nothing. The PC uses them only to try a connection, in which the key counts, and shows them without control characters |
| Strangers | At most 64 connections without a proven key, 16 of them from one address, for 5 s and with 128 KiB each. A new one takes the place of one from the address with the most, but not of one from an address that has shown the key |
| Sandbox | `melody.devlink` is a service like the others: it has a user, a memory limit and a view of the files of its own, and it opens each contract through System |
| Messages | It passes the messages on and does not read them. The service that gets a message checks it. A file descriptor never leaves the machine: for a picture of the screen, `melody.devlink` calls the display itself, reads the shared memory and sends a PNG file |
| Tunnels | [Hot Reload and profilers](../02-services/07-hot-reload-and-profilers.md) need a connection into the process of a service. System opens it, only into a process that was [started for development](#what-development-opens), and passes it to `melody.devlink`. So `melody.devlink` has no right to look into other processes. It copies the bytes of at most 32 tunnels without reading them, and closes both sides when one of them ends |
| Files | A file that the PC sends is stored under its SHA-256, after it was checked. System copies it before it uses it, and checks the copy again |

The key of the PC and the machines that it knows are in `%LOCALAPPDATA%\XenoAtom.Melody` (`~/.local/share/XenoAtom.Melody` on Linux), or in the folder that `MELODY_HOME` names. Only the user can read them, but each program of this user can. Whoever has the key has the machine.

In QEMU, port 7700 of the machine is a port of `127.0.0.1` on the PC, and what the machine tells its network stays inside QEMU. So nobody else in the network of the PC can try it or read its name.

### Only a Person Erases a Disk

[`melody setup`](../02-services/05-packages-and-updates.md#the-first-installation) is the one command that erases a disk. It needs a terminal, and a person who types the name of the disk. The machine cannot tell a person from an agent, because both have the key of the PC. So the tools refuse, and `melody.storage` protects what must never be erased:

| Way | What stops an agent |
| :--- | :--- |
| A tool of the MCP server | There is none for it |
| `contract_call`, `melody call` | `MelodyDevice.CallAsync` refuses `melody.storage/prepareDisk` and `installToDisk` in every spelling and version, before it sends anything |
| `melody setup` in a shell | It ends without a terminal. **An agent that opens a pseudo-terminal and types the name is not stopped** |
| A program of its own with the key of the PC | **Nothing**: every program of the user can read the key |
| `service_deploy`, `image_deploy` | **Nothing**: in a development image, a new service gets what its class asks for, also `melody.storage/prepare` or the device class `disks`. System itself and the whole image can be replaced too |
| `package_install` | Both rights are `Restricted`, so a person has to accept them. The tool only asks the agent to ask its person |
| A tunnel | It leads only into a process that was started for development, and gives what this process may do |

In all of them, [the rules of `melody.storage`](02-boot-and-self-hosting.md#preparing-a-disk) still hold, except for a service with the device class `disks`, another System or another image: the disk that Melody runs from and a disk with a system stay as they are, and a disk for a system needs the `id` of the one that was chosen.

> [!WARNING]
> Let an agent work with a development image only on a machine whose disks have nothing that you need, or unplug them.

## Installed Packages

A [package](../02-services/05-packages-and-updates.md) brings a service that the image does not contain. It runs in the same sandbox as a service of the image, with the rights that its own `service.json` asks for and nothing that the service of the image had.

| Layer | Rule |
| :--- | :--- |
| Source | The signature of nuget.org names the owners of the package. The image trusts an owner with a level (`[TrustedOwner]`); a development image also takes unsigned packages from the paired PC, unless the machine has started with `melody.strict=1` |
| Rights | `RightLevels` gives each right a level, and is the only place that does. A right above `Normal` needs the word of a person, and one above the level of the owner is refused. A new version that asks for more asks again |
| Reader | `melody.update` reads what comes from outside, without root, and checks the signature before anything else of the file |
| System | It believes no result of `melody.update` that it can check itself: it reads each `service.json` without following a link, computes the rights again, checks the source against the image, the signature of an image, and refuses `pc` in a release image |
| User | Each package has a user of its own, 1,000,000 + its number. One that takes the place of a service of the image keeps that user, and so its data |
| Start | No package runs in `setup` or `rescue`, nor replaces `melody.update`, `melody.network`, `melody.devlink` or a service that the target requires |

> [!WARNING]
> A package that takes `melody.update` over can install other packages in the name of an owner that the image trusts, up to the level of this owner. It cannot give them more, and cannot write an image that the image keys have not signed.

## IPC: Safe Baseline, Then Shared Memory

Start with bounded `SOCK_SEQPACKET` requests and `SCM_RIGHTS`. Small copied control messages are simpler than a shared-memory protocol and avoid per-byte stream framing. Add shared rings for measured high-volume traffic, not every service call.

### Control Plane

- Version the protocol and cap packet size, FD count, outstanding requests, and connection count. Encode fields explicitly (fixed widths/endianness); `unmanaged` is not a portable wire format.
- A packet binds payload, correlation/transfer ID, expected FD types and exact FD count. Numeric FD values are local to the receiver and never wire handles.
- Receive with `MSG_CMSG_CLOEXEC`; reject `MSG_TRUNC`/`MSG_CTRUNC`, malformed ancillary data and unknown required fields. Close **all received FDs** on every rejection/cancellation path.
- Validate the actual received object and access mode, not its claimed type. Account for shared open-file-description state across `SCM_RIGHTS`; duplication does not attenuate it.
- Use nonblocking I/O and bounded queues. `EAGAIN` means backpressure, not drop-and-retry with duplicate effects. Define cancellation, response ordering and disconnect semantics; close/release all resources on peer death.

### Optional Shared-Ring Plane

```mermaid
flowchart LR
    A["Producer"] -->|"Release publish"| R["Bounded SPSC ring"]
    R -->|"Acquire snapshot"| B["Consumer"]
    A <-->|"Control / FD transfer"| C["SOCK_SEQPACKET"]
    C <--> B
    A --> W["eventfd wakeup"]
    W --> B
```

- Use one ring per direction with one writer per field, aligned atomic indices and checked length arithmetic. Validate monotonic progress and wraparound; reject impossible head/tail distances.
- Freeze capacity; verify `F_SEAL_SHRINK | F_SEAL_GROW`. Set `F_SEAL_SEAL` **last**, after the complete mapping/seal protocol is established.
- `MFD_NOEXEC_SEAL` adds `F_SEAL_EXEC`, locking file execute bits; it is not content immutability or a general prohibition on executable mappings. `F_SEAL_FUTURE_WRITE` leaves existing writable mappings writable. Immutable handoff needs `F_SEAL_WRITE` after writable mappings are removed, plus size seals.[^seals]
- A read-only mapping at the receiver does not stop the sender changing bytes. Copy untrusted headers **and security-sensitive payloads** into bounded private storage before validation/use, or accept an actually immutable blob. A `ReadOnlySpan` alone is not a TOCTOU defense.
- Keep local trusted consumer state; separate directional control/data mappings if write isolation is required. Do not expose a writable privileged control block to an untrusted peer.
- When full, return/await backpressure; never overwrite unread data. Use bounded spinning and an arm/recheck/sleep wakeup protocol to avoid lost notifications. Cancellation and peer death wake waiters and invalidate borrowed spans.
- Specify maximum message/lifetime, ring/control-channel ordering, and cleanup ownership. No raw pointers or managed layout assumptions cross the boundary.

## Security Acceptance

`BootPlanBuilder` checks when the image is built that no service gets more than the image grants, `ConnectionBroker` checks each connection, and `ComponentSupervisor` confines each process. The tests of each layer run on the kernel of the image, and the [boot tests](06-build-qemu-and-mcp.md#boot-tests) check a service that was granted something beside one that was not.

Test authorization independently of wrapper usage: filesystem/device/network denial, credential/endpoint routing, attenuation, revocation semantics, FD leaks, quota exhaustion, malformed/truncated IPC, ring wraparound, peer death and unavailable kernel features. Run the same suite with the pinned runtime and every supported substrate.

Package trust is not code confinement. MSBuild generators and local OS edits can intentionally change the trusted OS. The [access from the PC](#access-from-the-pc) is full control of the machine, so only a development image has it.

[^unix]: [Unix socket credentials and descriptor passing](https://man7.org/linux/man-pages/man7/unix.7.html).
[^landlock]: [Linux Landlock rights and limitations](https://docs.kernel.org/7.3/userspace-api/landlock.html).
[^seals]: [Non-executable memfd semantics](https://docs.kernel.org/7.3/userspace-api/mfd_noexec.html), [file seal definitions](https://man7.org/linux/man-pages/man2/F_GET_SEALS.2const.html), and the [Linux implementation](https://github.com/torvalds/linux/blob/v7.3/mm/memfd.c).
