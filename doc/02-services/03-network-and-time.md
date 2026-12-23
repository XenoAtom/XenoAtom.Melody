# 03 — Network and Time

> [!NOTE]
> Today both services run only in their tests. No image starts them yet.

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

The name servers are in `/run/melody/network/resolv.conf`. The C library reads this file again for each name, so a change needs no restart of a program. Each new version replaces the file at once, and nobody sees a part of it.

With the setting `dns`, only its servers are used. Without it, those of DHCP are.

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
| `address` | A fixed address for the first card, such as `192.168.1.50/24`. This card then does not use DHCP. |
| `gateway` | The address of the router, for a fixed address |
| `dns` | Up to 3 addresses of name servers, separated by commas |

A wrong value is left out. The log and the state of the card say what is wrong with it. With a wrong `address`, DHCP is used.

### Files

| File | Content |
| :--- | :--- |
| `leases.json` in the state directory | The last address of each card, with its router and servers, for the last 16 cards. With it, a card gets the same address again, and the service finds the router and servers of an address after a restart. |

Deleting the file does no harm. The cards may then get other addresses.

### Limits

- A DHCP server has to send its answers to everybody when the client asks for this, as RFC 2131 says. The kernel drops an answer to an address that the card does not have yet.
- The service does not check whether another computer already uses its IPv4 address.
- Name servers that a router names for IPv6 are not used. A network with IPv6 alone needs the setting `dns`.
- A fixed address is only possible for the first card.
