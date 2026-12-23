---
title: "Services 7: the machine has an address and a correct clock"
status: done
created: 2026-12-22
summary: Two new services. melody.network gets an address by DHCP and gives names to all services, melody.time sets the clock from the network. QEMU gets a network card, and services get settings.
---

# Services 7: the machine has an address and a correct clock

Melody has no network today: QEMU starts without a card, and nothing in the image can ask for an address. After this plan, the VM gets an address about a tenth of a second after its network card is there, services can use names such as `nuget.org`, the clock is right, and the PC can connect to a port of the VM. Plan 8 builds the access from the PC on this.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 5](2026-12-22-services-05-service-manager.md).

```mermaid
flowchart LR
    subgraph VM["Melody in QEMU"]
        K["Kernel<br/>card, IPv6"] <-->|"rtnetlink"| N["melody.network"]
        N -->|"WatchStateAsync:<br/>online, time servers"| T["melody.time"]
        N -->|"writes"| R["/run/melody/network/<br/>resolv.conf"]
        R -->|"names"| S["Services with<br/>[UseNetwork]"]
        T -->|"clock_settime, adjtimex"| K
    end
    D["DHCP and DNS<br/>of QEMU"] <--> N
    P["PC"] -->|"127.0.0.1:port"| S
```

**These points were tried on Melody's kernel in QEMU**, with a small program and without root:

- User id 905 with `CAP_NET_ADMIN` gets an address with a normal UDP socket: 7 ms for the two questions. A raw socket (`af_packet`) is not needed.
- User id 906 with `CAP_SYS_TIME` sets the clock. The kernel then writes the hardware clock by itself, 1.6 s later. So `melody.time` needs no device.
- With `restrict=on`, QEMU gives an address and lets the PC in, but the VM reaches nothing outside.

## What changes

### `melody.network`

```csharp
[MelodyContract("melody.network", 1, Json = typeof(NetworkJson))]
public interface INetwork
{
    [Idempotent] Task<NetworkState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Gives the state now, then each time it changes.</summary>
    [Idempotent] IAsyncEnumerable<NetworkState> WatchStateAsync(CancellationToken cancellationToken = default);
}

public sealed record NetworkState(bool IsOnline, NetworkCard[] Cards, string[] DnsServers, string[] TimeServers);
public sealed record NetworkCard(string Name, string HardwareAddress, bool HasCable, string[] Addresses,
    string? Gateway, string? Source, string? Problem);
```

`Source` is `dhcp`, `setting` or `null`. It is a text, because a new value of an enum would break each client that was compiled before.

`IsOnline` means that a card has an address with which it reaches more than its own cable. The condition `network.address` has the same value.

```csharp
[MelodyService("melody.network", Start = ServiceStart.Boot)]
[UseNetwork(Listen = [68])]
[UseKernelRight(KernelRight.ManageNetwork)]
[UseStateDirectory]
[SetsCondition("network.address")]
internal sealed class NetworkService(ServiceContext context, TimeProvider time) : INetwork, IServiceStart
```

One state machine for each card, without sockets and with a clock that a test can move (`DhcpClient`):

```mermaid
stateDiagram-v2
    [*] --> NoCable
    NoCable --> Asking: cable
    Asking --> Online: address
    Asking --> Asking: no answer, again after 1, 2, 4 … 30 s
    Online --> Online: renewed at half of the lease
    Online --> Asking: lease ended or refused
    Online --> NoCable: no cable for 10 s
```

The diagram shows what a client of the service sees. Inside, `DhcpClient` has the phases of RFC 2131, and `ManagedCard` compares what a card should have with what the kernel says. It also waits the 10 s for the cable.

- **A restart of the service cuts no connection.** It never removes an address when it ends. When it starts, it takes over what the kernel has, and asks DHCP for the same address again (`REQUEST` with option 50, from `leases.json` in its state directory). It does not use the time of day for this, because the clock may still be wrong.
- **A cable that comes back can lead to another network.** The service asks whether the old address is right. When nobody answers, it uses the address again, but also looks for a new one.
- **The kernel removes an address whose lease has ended** (`IFA_CACHEINFO`), also when the service does not run.
- **The socket:** `Socket` of .NET, port 68, `SO_BROADCAST`, bound to its card with `SO_BINDTODEVICE` (`SetRawSocketOption(1, 25, …)`), and the broadcast flag in the message. Options that are asked for: 1, 3, 6, 26, 42, 51, 54, 58, 59.
- **IPv6** is done by the kernel alone. The service only shows these addresses.
- **Several cards:** each gets its own default route, with the metric 100 + index of the card.
- **Loopback** stays with PID 1.

Settings (see below): `address` such as `192.168.1.50/24`, `gateway`, `dns`. With `address`, the first card does not use DHCP.

### Names for all services

- `melody.network` writes `resolv.conf` to `/run/melody/network/` (temporary file, then rename). System creates this directory: owner 905, mode 0755.
- `/etc/resolv.conf` in the image is a link to it. `/etc/hosts` is new and contains only `localhost`, for both `127.0.0.1` and `::1`.
- A service with `[UseNetwork]` sees `/run/melody/network` read-only. The whole directory is mounted, not the file, so that it sees each new version.

musl reads the file again for each question, so nothing has to be told to the services.

### `melody.time`

```csharp
[MelodyContract("melody.time", 1, Json = typeof(TimeJson))]
public interface ITime
{
    [Idempotent] Task<ClockState> GetStateAsync(CancellationToken cancellationToken = default);
    [Idempotent] IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken = default);

    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken = default);
}

public sealed record ClockState(DateTimeOffset Now, bool IsSynchronized, string? Server, double OffsetMilliseconds, DateTimeOffset? LastAnswer);
```

It speaks SNTP (RFC 4330), one server at a time. Servers: the setting `servers`, otherwise those that DHCP named, otherwise `time.cloudflare.com`.

| Situation | What it does |
| :--- | :--- |
| Start | When the clock is earlier than the build of the image, or than the last known time (`last-time` in its state directory), it sets the later one of the two. A PC with an empty battery then still accepts certificates. |
| Online | Four questions, 250 ms apart. The answer with the shortest way counts. |
| Offset of more than 128 ms | Jump: `clock_settime`, and one message with the old and the new time. After the first success of a boot, a jump needs two answers that agree. |
| Smaller offset | `adjtimex` lets the clock run a little faster or slower |
| After an answer | `time.synchronized` is true, and stays true without a network. Next question after 64 s, doubled up to 2,048 s. |
| No answer | Next server. After all of them 1, 2, 4 … 60 s. At once when the network comes back. |

**An answer is refused** when it does not contain the random number of the question, comes from a server that is not synchronized itself (stratum 0 or above 15, leap indicator 3), was longer than 1 s on its way, or is earlier than the build of the image.

**After the first success of a boot, a jump needs two answers that agree** (`JumpCheck`): the times that they give for the same moment differ by at most 1 s. The second one comes from the next server, or from the same one when there is no other. When others are only silent, the same one counts after 5 minutes: otherwise a wrong server would only have to wait until the right one misses a question. A server that does not want to be asked (`RATE`, `DENY`) is not silent: it has to be asked again first, after an hour. Two servers that want different times change nothing and are one warning. A single server that lies is believed, because SNTP has no signature.

This corrects the clock of a VM after the PC has slept. Nothing tells the service that the machine stood still: `CLOCK_BOOTTIME` stands still too, and no service sees the hardware clock. So it can take until the next question, 34 minutes at most.

Both calls to the kernel are new in `XenoAtom.Melody.Linux`:

```csharp
public static class SystemClock
{
    public static LinuxResult Set(DateTimeOffset time);                    // clock_settime
    public static LinuxResult Adjust(TimeSpan offset, TimeSpan maxError);  // adjtimex
}
```

`Adjust` uses `ADJ_STATUS | ADJ_NANO | ADJ_OFFSET | ADJ_TIMECONST | ADJ_MAXERROR | ADJ_ESTERROR` with the status `STA_PLL | STA_NANO` and the constant 4. It is also called after a jump, with the offset 0: only then does the kernel know that its clock is right, and writes the hardware clock.

### Settings of a service

Both services need values that depend on the place where the machine is. This is a small new part for all services:

```csharp
// In the service: what can be set
[UseSetting("servers", "Time servers, separated by commas. Empty: those of DHCP.")]

// In the image: another value for this product
[assembly: Setting("melody.time", "servers", "time.example.com")]
```

The service reads it with `context.GetSetting("servers")`. The last one of these wins:

1. `Default` in `[UseSetting]`
2. `[assembly: Setting]` of the image
3. The value of this machine, in `/melody/state/settings.json`. Only System writes it, through `melody.services`.
4. The kernel command line, `melody.set=melody.time:servers=10.0.2.2:10123`, once for each setting. This is for tests, and for a machine that cannot be reached.

```csharp
// New in IServices
Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken = default);

/// <summary>Changes the value of this machine and restarts the service. <c>null</c> removes it.</summary>
[RequiresPermission("control", PermissionLevel.Restricted)]
Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken = default);

public sealed record ServiceSetting(string Name, string? Value, string Source, string Description);
```

- `Source` is `default`, `image`, `machine` or `command-line`.
- `service.json` lists the settings, and `boot-plan.json` has the values of the image. An image that sets one that does not exist is the error `PLAN008`. A wrong name on the command line is a warning in the log, and so is each text in `BootConfig.IgnoredParameters`, which is not a setting at all.
- System passes the values in `StartInfo.Settings`. A change restarts the service, so no service needs code for it.
- **A setting is never a secret:** everybody who may call `melody.services` can read it.

### The name of the machine

The kernel parameter `melody.name` (letters, digits and `-`, 63 at most, `melody` when it is missing; `BootConfig.MachineName`). A name that no network accepts is ignored. System calls `sethostname` before it starts the first service, and each service gets a copy. DHCP sends this name. The builder passes `melody-vm`.

### Rights

| `KernelRight` | Capability | Allowed again | What System adds |
| :--- | :--- | :--- | :--- |
| `ManageNetwork` | `CAP_NET_ADMIN` | | `/run/melody/network` writable |

`SetTime` exists since plan 5. User ids: `melody.network` 905, `melody.time` 906.

There is no firewall. A port is open only when the image has granted it to a service (plan 5).

### The network of QEMU

| `VmNetwork` | Arguments | For |
| :--- | :--- | :--- |
| `None` | `-nic none`, as today | The test that Melody runs without a network |
| `PcOnly` | `-netdev user,id=net0,restrict=on,hostfwd=… -device virtio-net-pci,netdev=net0` | **Default of the boot tests.** The VM reaches nothing outside. |
| `Full` | The same without `restrict=on` | Default of `dev`, and tests with a server on the PC. The PC is `10.0.2.2`. |

- `QemuProfileOptions.Network` and `ForwardedPorts` replace `Offline`. The option is `dev --network none|pc|full`.
- `ForwardedPorts = [7700]` opens `127.0.0.1:<free port>` on the PC, never another address. `vm.GetPort(7700)` returns the free port. When it was taken meanwhile, QEMU ends with `Could not set up host forwarding rule`, and the harness starts it again with other ports, as for its own ports.
- `vm.SetCableAsync(false)` pulls the cable (QMP `set_link`).

## Steps

- [x] 1. **Settings and name.** `UseSettingAttribute`, `SettingAttribute`, `PLAN008`, `StartInfo.Settings`, `ServiceContext.GetSetting`, both methods of `IServices`, `melody.set` (a list in `BootConfig`), `melody.name`. `TestMachine.StartAsync` accepts settings.
- [x] 2. **QEMU and harness.** `VmNetwork`, forwarded ports, `vm.GetPort`, `vm.SetCableAsync`, `VmOptions.StartTime`, `vm.GetHardwareClockAsync`, `dev --network`. The probes of plan 5 get the actions `resolve`, `echo` (a TCP server), `answer-names` (a DNS server for one name) and `add-address`. `test.granted` has the network, and `test.probe` stays without it. With `melody.test_crash=service-signals`, a file in the state directory of `test.granted` kills or stops one of the two new services.
- [x] 3. **`XenoAtom.Melody.Linux`.** `RtNetlinkConnection` sends requests and reads answers of several packets (`NLM_F_DUMP`): lists of cards, addresses and routes, `SetUp`, `ReplaceAddress`, `RemoveAddress`, `ReplaceRoute`, `RemoveRoute`. `RtNetlinkEvents` tells that cards, addresses or routes have changed. Both are apart from `RtNetlink`, which is part of PID 1. New: `Time/SystemClock.cs`.
- [x] 4. **Image.** `resolv.conf` and `hosts` in `/etc`, the kernel right `ManageNetwork`, the directory in `/run`, the view of services with `[UseNetwork]`. The time of the image: `SOURCE_DATE_EPOCH`, or the last commit of the repository with the image project. It is in `boot-plan.json`, and a service reads it as `context.ImageTime`.
- [x] 5. **`XenoAtom.Melody.NetworkService`** with `DhcpMessage`, `DhcpClient`, `NetworkService`, and the contract in `XenoAtom.Melody.Contracts/Network`.
- [x] 6. **`XenoAtom.Melody.TimeService`** with `SntpMessage`, `ClockFilter`, `TimeService`, and the contract in `XenoAtom.Melody.Contracts/Time`.
- [x] 7. **Image declaration.** Both services in `headless`. Plan 6 adds `melody.network` to its target `rescue`.
- [x] 8. **Documents.** New: `doc/02-services/03-network-and-time.md`. Changed: `02-boot-and-self-hosting.md` (clock, network, parameters), `04-capabilities-and-security.md` (network), `06-build-qemu-and-mcp.md` (`--network`, ports), `07-open-questions.md` (Q14), the guide of plan 4 (settings), `readme.md`.

## How it is verified

**On Windows**, without sockets:

| Test | What it checks |
| :--- | :--- |
| `DhcpMessage`, `SntpMessage` | Written and read again. Messages that are cut, with an option that is too long, with a wrong transaction: refused, no exception. |
| `DhcpClient` | Each arrow of the diagram, a refused renewal, a second server that answers later |
| `TimeService` with `TestMachine` | Each row of the two tables, with a fake server and a fake clock |
| Settings | The order of the four sources |

**On Melody's kernel:** add, list and remove an address and a route in an empty network namespace, with cards of the type `veth`.

**In QEMU:**

| Test | What it must see |
| :--- | :--- |
| `The_VM_gets_an_address` | `10.0.2.15` and an IPv6 address, less than 1 s after the question, because a lost question is asked again after 1 s. From the start of the process it is 0.5 to 1 s, nearly all of it the start of .NET and of `melody.devices`, which loads the driver of the card. The PC connects to a port of `test.granted`. The log has no warning twice. |
| `Melody_boots_without_a_network_card` | `None`: the boot is confirmed, `IsOnline` is false |
| The same boot: a cable is pulled and plugged in | `HasCable` becomes false at once, the condition after 10 s. With the cable, the address is back within 1 s. |
| `The_network_service_dies_and_hangs_without_cutting_a_connection` | The PC is connected to `test.granted` while `melody.network` is killed, and then while it hangs until System ends it. The same connection carries data all the time, and the address is the same. |
| `A_fixed_address_and_a_name_server_are_used` | `melody.set=melody.network:address=10.0.2.50/24`. `test.granted` is the DNS server, `dns=127.0.0.1` names it, and it finds the name through the C library. A changed setting counts at once and after a reset. |
| `The_clock_comes_from_the_network` | The VM starts with `-rtc base=2020-01-01`. A time server in the test process gives the time. The clock is right within 2 s after the service is ready and the machine has an address, and QMP (`rtc-time` of `/machine`) shows that the hardware clock was written. Without a network, `melody.time` is killed, and its next process still knows that the clock is right. After a reset without a network the time is still right. |
| The first boot again: the network is only for those who have it | A probe without `[UseNetwork]` has no card, and cannot listen at all. A probe with it cannot change the address or the name servers, or listen on a port that was not granted. |

- [x] All tests pass, with those of the plans before.
- [x] No test needs the internet: no VM of the tests has a way out, except the one with a time server on the PC, which it asks by its address. The cable of the PC was not unplugged, because other sessions need it.
- [x] In a VM with the network of `dev` (`full`), `test.granted` resolves a real name and connects to it, and `melody.time` gets the time from `time.cloudflare.com`. This was tried once by hand, because no test may need the internet.
- [x] Nothing at the boot waits for the network. With both services, the boot is confirmed about 0.2 s later than without them: after 5.2 s instead of 5.0 s, the average of five starts each, in turn, in a VM with two processors.

## Parts for sub-sessions

After step 1:

| Part | Steps | Files |
| :--- | :---: | :--- |
| Network | 3 (netlink), 5 | `XenoAtom.Melody.Linux/Net/Rt*.cs`, `XenoAtom.Melody.NetworkService`, `XenoAtom.Melody.Contracts/Network`, tests |
| Time | 3 (clock), 6 | `XenoAtom.Melody.Linux/Time`, `XenoAtom.Melody.TimeService`, `XenoAtom.Melody.Contracts/Time`, tests |
| QEMU | 2 | `XenoAtom.Melody.Builder/Qemu`, `XenoAtom.Melody.Builder/Dev`, `XenoAtom.Melody.VmTests`, `XenoAtom.Melody.ProbeService` |

The time service is developed with a fake `INetwork`, so nobody waits. Steps 4, 7 and 8 stay with the owner.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| DHCP | Our own client, about 400 lines | No program in the image, no root, and its state is visible like that of any service |
| Default time server | `time.cloudflare.com` | The pool of ntp.org asks each system for a zone of its own. Ask for one before a public release. |
| A changed setting | Restarts the service | It takes some milliseconds, and clients connect again by themselves |
| Conditions | Only `network.address` and `time.synchronized` | A service that only wants to know uses `WatchStateAsync` |

## Risks

- **A network that behaves differently from QEMU**, for example a DHCP server that ignores the broadcast flag. Its answer goes to an address that the card does not have yet, and the kernel drops it. If plan 13 finds such a router, the client needs a raw socket (`af_packet`) for its first questions.
- **The forwarded ports open the VM to every program of the PC**, not only to the tests. Until plan 8 only `test.probe` listens, and only in the test image.

## Out of scope

- Wi-Fi, VPN, a firewall, name servers from IPv6 router messages.
- Time zones: services use UTC.
- Finding the machine in the network by its name (mDNS), and more network drivers: [plan 13](2026-12-22-services-13-real-machine.md).
- Signed time (NTS).
