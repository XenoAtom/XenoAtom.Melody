---
title: "XenoAtom.Mdns: finding services in the local network"
status: in-progress
created: 2026-12-23
summary: "A small library without dependencies that announces and finds services in the local network, with mDNS and DNS-SD. It lives in this repository, knows nothing of Melody, and is tested against hostile packets, bad networks and the other implementations."
---

# XenoAtom.Mdns: finding services in the local network

A program says "I am `lab-pc`, a `_melody._tcp` service on port 7700", and another one finds it without a server or a configuration. That is mDNS ([RFC 6762](https://www.rfc-editor.org/rfc/rfc6762)) with DNS-SD ([RFC 6763](https://www.rfc-editor.org/rfc/rfc6763)).

[Plan 13](2026-12-22-services-13-real-machine.md) uses it to find a real machine by its name. The library is a general one, as `XenoAtom.Qmp` is: a project and a package of its own, without a reference to Melody, so that it can move to its own repository later.

```mermaid
flowchart LR
    subgraph lib["XenoAtom.Mdns"]
        R["MdnsResponder"] --> M["DnsMessage"]
        B["MdnsBrowser"] --> M
    end
    D["melody.devlink<br/>says name, port and key"] --> R
    F["DeviceFinder in<br/>XenoAtom.Melody.Remote"] --> B
```

## What it does

The names and the form of this API are a start. The work can improve them.

```csharp
// One program announces itself, until it is disposed.
await using var responder = new MdnsResponder(new MdnsResponderOptions { HostName = "melody-4f2a91c0" });
responder.Add(new MdnsService("lab-pc", "_melody._tcp", port: 7700) { Text = [new("key", hash)] });
await responder.StartAsync(cancellationToken);

// Another one finds it.
await using var browser = new MdnsBrowser();
MdnsInstance[] found = await browser.FindAsync("_melody._tcp", TimeSpan.FromSeconds(1), cancellationToken);
MdnsInstance? pc = await browser.ResolveAsync("lab-pc", "_melody._tcp", cancellationToken);

// Or follows what comes and goes. Each item is the complete list.
await foreach (MdnsInstance[] now in browser.WatchAsync("_melody._tcp", cancellationToken)) Show(now);
```

| Part | What it has to do |
| :--- | :--- |
| `DnsMessage` | Reads and writes a message in spans, with compressed names. `A`, `AAAA`, `PTR`, `SRV`, `TXT`, `NSEC`; an unknown record is kept as bytes or skipped. |
| `MdnsResponder` | Asks first whether a name is free, and takes another one when it is not. Announces, answers, and says goodbye. Knows which name it has in the end. |
| `MdnsBrowser` | Asks from a free port and wants direct answers, so it works beside the mDNS service of Windows and needs no open port. Merges the answers of all network cards. |
| The network | Which cards there are comes from the system, or from the program: a service of Melody gets its cards from `melody.network` and may not look itself. Cards come and go while it runs. |

**The rules of RFC 6762 that are often forgotten:**

- Probing with three questions, the comparison when two machines probe at the same moment, and a conflict that appears later (sections 8 and 9).
- The bit for "forget the older records", only on records that one machine owns (10.2). Goodbye with lifetime 0, which counts as one second (10.1).
- An answer that the asker already knows is not sent (7.1). Long lists of known answers come in several packets (7.2).
- Random pauses of 20 to 120 ms for shared records, and each record at most once per second on a network (6). Announcements at least one second apart (8.3).
- Direct answers for questions that want them (5.4), and for simple DNS clients that ask from another port (6.7).
- The address records of a card contain only the addresses of this card, IPv4 and IPv6.

## Everything that arrives is hostile

- **Reading a message:** no recursion, pointers in names only go back, at most 255 bytes for a name and 9,000 for a message. The numbers in the header never decide how much memory is taken. A broken message is ignored, and the reader has no exception for it.
- **Who may speak:** only addresses of the same network (section 11). Answers count only from port 5353.
- **No amplifier:** nothing is sent to an address outside of the network, and a flood of questions does not lead to a flood of answers.
- **Limits** for the records of a sender, of a name and in total. The oldest go first, and a stranger cannot push out what was asked for.
- **Names are text of strangers:** they can contain any character, also those that control a terminal. The library says so in its documentation, and who shows them has to clean them.
- **mDNS proves nothing.** Everybody in the network can claim every name. The documentation says it, and plan 13 believes only the key.

## Steps

- [ ] 1. **The public API,** with its documentation comments and empty bodies, and the projects `src/XenoAtom.Mdns` and `src/XenoAtom.Mdns.Tests`. Plan 13 builds against it from here on.
- [ ] 2. **`DnsMessage`,** with its tests and the fuzzer.
- [ ] 3. **A network in memory** for the tests: many machines and cards, with loss, doubled packets, wrong order and delay, and with a clock of the test.
- [ ] 4. **The responder and the browser** on it, rule by rule.
- [ ] 5. **The real network:** sockets on Windows and Linux, cards that come and go, both IP versions.
- [ ] 6. **Tests with the others,** in the table below.
- [ ] 7. **Documents:** `src/XenoAtom.Mdns/readme.md` for the package, `readme.md`, a small sample `samples/Mdns` that lists and announces, and `Packages.txt`.

## How it is verified

- [ ] **Each rule of the RFC** that uses MUST or SHOULD is in a table in `src/XenoAtom.Mdns.Tests/readme.md`, with its test, or with the reason why it is not done.
- [ ] **Fuzzing:** a short run with fixed seeds in each test run, and one of at least 30 minutes before the report. Reading never throws, never hangs, and takes no more memory than its limits allow. Reading what was written gives the same.
- [ ] **Bad networks:** 100 machines, 20 % loss, doubled packets and wrong order. In the end, all machines see the same, and no two have the same name.
- [ ] **A long time:** 30 days on the clock of the test, with machines that come and go. The memory does not grow, and the traffic stays within the RFC.
- [ ] **The other implementations,** in both directions, meaning they find us and we find them:

| Other side | Where |
| :--- | :--- |
| Avahi | Linux, in a network namespace of its own |
| `systemd-resolved` or `python-zeroconf` | The same |
| The mDNS service of Windows (`DnsServiceBrowse`, `Resolve-DnsName`) | Windows, by hand |
| Two of our own on one machine, beside one of the others | Both |

- [ ] Works with NativeAOT and trimming, without warnings.
- [ ] After the start, a question that does not concern the program allocates nothing.
- [ ] All tests pass on Windows and Linux, also on busy processors.

No automatic test sends anything into the network of the PC. The check with Windows is done by hand: we announce only on a virtual card, such as the one of WSL. Windows itself asks on all cards, so the test uses a made-up name.

## Out of scope

- A general DNS client: caches, DNSSEC, DNS over HTTPS. .NET and other packages have it.
- Service discovery over normal DNS servers, sleep proxies, and dynamic updates.
- macOS: nothing should prevent it, but nobody has tested it, and the readme says so.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Where | A project of this repository | One user so far. A fix must not need a release first. Without a reference to Melody, it can move later. |
| Name | `XenoAtom.Mdns`, not `XenoAtom.Dns` | It says what it does. A general DNS library is another task. |
| An existing package | None | It reads what strangers send, in the service that controls the machine. That has to be small, without reflection, and tested by us. |
