# 03 — Network and Time

Both services are in the image of Melody, and start with the machine.

## The Network

`melody.network` gives each network card an address, a way to other networks, and the machine its name servers. It asks a DHCP server (RFC 2131), or uses the address of a setting. The kernel holds the addresses and the routes, so they stay when the service ends or starts again.

The machine never waits for it. Without a card, a cable or a DHCP server, everything else runs, and the service goes on asking.

### What it does

| Situation | What happens |
| :--- | :--- |
| A card is found | It is switched on. Only cards for a cable (Ethernet) are managed. The loopback belongs to PID 1. |
| The card has a cable | The service asks for the address that the card had last, then for any address. |
| No DHCP server answers | It asks again after 1, 2, 4, 8, 16 and then each 30 s. |
| Half of the time of an address is over | It asks its server for more time, and later all servers. |
| The time of an address is over, or a server says that it is wrong | The address and its route are removed, and it asks for another one. The kernel removes an address in time also when the service does not run. |
| The cable is pulled | The state says so at once. Only after 10 s without a cable, the route is removed and the card is offline. The address stays until its time is over. |
| The cable comes back | The old address is used if a server confirms it, or if no server answers. A server of another network gives a new one. |
| The service starts again | It takes over what the cards have, and changes nothing until a server says something else. So no connection is cut. |
| Somebody else changes an address or a route of a card | It is changed back. |

With several cards, each has its own default route. The first card is preferred: the metric is 100 plus the index of the card.

IPv6 is done by the kernel alone, from the messages of the routers. The service only shows these addresses.

**Online** means that a card with a cable has an address and a route to other networks, for IPv4 or IPv6. It says nothing about the internet. The condition `network.address` has the same value. When it becomes true, the name servers are already written.

### How long it takes at the boot

| Until the address is there | 15 starts in QEMU, on a PC that also did other work |
| :--- | :--- |
| After the service is ready | 10 to 110 ms |
| After the start of its process | 0.5 to 1 s |
| After the start of the kernel | 2.8 to 4.5 s |

Until the service is ready, .NET starts, at the same time as the other services. DHCP is the short part at the end. A program that connects from outside has to try again until the address is there, and a client of `INetwork` hears of it at once.

### Which answers count

DHCP has no signature: everybody on the same cable can answer, and then decides which router and which name servers the machine uses. What must be secret or true has to be protected by the connection itself, for example with TLS.

A message is dropped when it

- does not come from the port 67
- is not complete, or is not an answer to the last question of this card
- comes from another server than the one whose offer was chosen

An answer is refused, and the state of the card says why, when

- the address cannot be the one of a computer, or its network has less than 8 bits
- it is given for less than 20 s
- the server does not say who it is, or confirms another address than the one that it was asked for

A router, a name server or a time server that makes no sense is left out, and the rest of the answer is used. At most 3 name servers and 4 time servers count.

### Names

The name servers are in `/run/melody/network/resolv.conf`, and `/etc/resolv.conf` of the image is a link to it. Every service with a network sees the directory, and only `melody.network` can write there. The C library reads the file again for each name, so a change needs no restart of a program. Each new version replaces the file at once, and nobody sees a part of it.

With the setting `nameServers`, only its servers are used. Without it, those of DHCP are, but not those of a card without a cable while another card has one.

### Using it

The contract is `INetwork` in `XenoAtom.Melody.Contracts`:

| Member | What it does |
| :--- | :--- |
| `GetStateAsync` | Whether the machine is online, the cards, the name servers, and the time servers that DHCP names |
| `WatchStateAsync` | The same now, then each time it changes |

A card has its name, its hardware address, whether it has a cable, its addresses, its router, and where its IPv4 address comes from (`dhcp` or `setting`). `Problem` tells a person why it has no address, or what is wrong with the settings.

Most services should not wait for `network.address`: a connection can fail at any time, so a service that uses the network has to try again anyway.

### Settings

| Setting | Value |
| :--- | :--- |
| `nameServers` | Up to 3 addresses of name servers, separated by commas |
| `cards/<hardware address>/address` | A fixed address for this card, such as `192.168.1.50/24`. The card then does not use DHCP. |
| `cards/<hardware address>/gateway` | The address of the router for this card, if it has one |

`melody call melody.network/getState` shows the hardware address of each card. This gives a card a fixed address and a router:

```sh
melody settings set melody.network cards/52:54:00:12:34:56/address=192.168.1.50/24 cards/52:54:00:12:34:56/gateway=192.168.1.1
```

> [!WARNING]
> Set the address and its router in one command. A card with a new address and without its router loses each PC in another network. The old values then [come back after a minute](09-settings.md#what-a-change-does), because no PC confirms the new ones.

- The router has to be another machine than the card, and may be outside of its network.
- An address and its router come [from one source](09-settings.md#where-a-value-comes-from), never from two. When one of them is wrong, neither counts.
- The log has a warning when a card with a fixed address is not there after 10 seconds.
- When two cards have the same hardware address, both use DHCP, and their `Problem` says why.

### Files

| File | Content |
| :--- | :--- |
| `leases.json` in the state directory | The last address of each card, with its router and servers, for the last 16 cards. With it, a card gets the same address again, and the service finds the router and servers of an address after a restart. |

When it cannot be written, the old file stays, and the next change of the network tries again. Deleting the file does no harm. The cards may then get other addresses.

### Limits

- A DHCP server has to send its answers to everybody when the client asks for this, as RFC 2131 says. The kernel drops an answer to an address that the card does not have yet.
- The service does not check whether another computer already uses its IPv4 address.
- Name servers that a router names for IPv6 are not used. A network with IPv6 alone needs the setting `nameServers`.

## The Time

`melody.time` keeps the clock of the machine right. It asks a time server of the network with SNTP (RFC 4330) and corrects the clock of the kernel, which also writes the hardware clock. All programs use the clock of the kernel, so they need nothing of this service to read the time.

The machine never waits for it. Without a network, or without an answer, everything runs with the time that the clock has.

### What it does

| Situation | What happens |
| :--- | :--- |
| The machine starts, and the clock is before the build of the image or before the last known time | The clock is set to the later one of the two, with a warning in the log. So a PC with an empty battery still accepts certificates. "Build of the image" here is a day before the [time of the image](02-service-manager.md#time-of-the-image), because the clock of the PC that made it can be wrong too. |
| The network is there | One server gets four questions, 250 ms apart. The answer with the shortest way counts. |
| The clock is wrong by more than 128 ms | It jumps to the right time. The log has the old and the new time. When the clock was synchronized before, this needs [a second answer](#which-answers-count-1). |
| The clock is wrong by less | It runs a little faster or slower, until most of the difference is gone after some minutes. |
| After an answer | The clock is synchronized. The next question comes after 64 s, then after twice the time, up to 2,048 s. After a jump it is 64 s again. |
| No answer, or one that is refused | The next server is asked at once. When all have failed, they are asked again after 1, 2, 4 … 60 s, or at once when the network comes back. After five changes of the network in 64 s, the next question waits for the end of this time. |
| A server does not want to be asked (`RATE`, `DENY`, `RSTR`) | It is left alone for an hour. |
| The service starts again | The clock is not touched, and it is synchronized again at once if it was before. |
| Somebody sets the time | It counts until the next answer. The servers are asked at once. |

**Synchronized** means that a server has given the time since the start of the machine. It stays so without a network. It ends when somebody sets the time by hand.

### Which answers count

SNTP has no signature: everybody in the same network can send a wrong time. An answer is dropped when it

- comes from another address than the server, or to another port than the one of this round
- does not contain the random number of the question, or is the second one for it

It is refused, and the server counts as failed, when

- the server does not know the time itself
- the question and the answer were on their way for more than a second
- its time is before the build of the image

The log has one warning for each server and reason.

**A synchronized clock jumps only when two answers agree**: the times that they give for the same moment differ by at most 1 s. The second answer comes from the next server at once. With only one server, it comes from the same one after a second. With several, the same server counts twice only when all others have been silent for 5 minutes. One that does not want to be asked is not silent, so this waits until it was asked again.

So one wrong server among several cannot make the clock jump: it can only move it by less than 128 ms with each answer. It can also hold up a jump that is needed, when it says that the clock is right: the service then stays with this server as long as it answers. When two servers want different times, the clock stays as it is, and the log has a warning. The first answer after the start of the machine counts alone, and so does the first one after somebody has set the time.

> [!WARNING]
> A single server that lies is believed, because SNTP has no signature. With two or more servers in the setting `servers`, one of them alone cannot make a synchronized clock jump.

When a PC sleeps while Melody runs in a virtual machine, the clock of the machine stands still, and nothing in the machine shows it. It is right again some seconds after the next question, which can be 34 minutes away.

### Using it

The contract is `ITime` in `XenoAtom.Melody.Contracts`:

| Member | What it does |
| :--- | :--- |
| `GetStateAsync` | The time, whether it is synchronized, the server, and how wrong the clock was at its last answer |
| `WatchStateAsync` | The same now, after each answer that counts, and each time somebody sets the time |
| `SetTimeAsync` | Sets the time. It needs the permission `melody.time/set`, and refuses a time before the build of the image. |

A service that cannot work with a wrong clock has `[WaitFor("time.synchronized")]`. On a machine without a network it then never starts, so most services should not have it.

### Settings

| Setting | Value |
| :--- | :--- |
| `servers` | Time servers, separated by commas, 8 at most: `time.example.com`, `10.0.0.1:1123`, `fd00::1` or `[fd00::1]:1123`. The port is 123 when it is missing. |

Without a value, the servers that DHCP names are used, and without those `time.cloudflare.com`.

The clock always runs in UTC. The time zone is a [setting of the machine itself](09-settings.md#the-machine-itself).

### Files

| File | Content |
| :--- | :--- |
| `last-time` in the state directory | The last known time, as text. It is written after the first answer, after a jump, when somebody sets the time, once per hour, and at a normal stop. A clock that nobody has confirmed is never written. |

Deleting the file does no harm. A wrong time in it is corrected by the first answer.

What has to survive a restart of the service, but not of the machine, is in memory: System keeps it for the next process.
