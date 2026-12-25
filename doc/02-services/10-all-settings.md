# All Settings

<!-- Do not edit this page. The builder writes it from the schemas in the folders contracts of the projects: dotnet run --project src/XenoAtom.Melody.Builder -- settings-page -->

This page lists the settings of System and the services in the Melody image. [Settings](09-settings.md) explains how to change them and what each risk means. Run `melody settings` to list all groups on your machine, including those from packages. Run `melody settings get <group>` to see the current values.

The default is the value of the service. An image can have another one. A `*` in a path stands for the key of an entry.

| Group | What it is for | Risk |
| :--- | :--- | :--- |
| [`melody.display`](#melodydisplay) | How the machine makes its picture. | `LosesScreen` |
| [`melody.machine`](#melodymachine) | The name and the time zone of the machine. | `None` |
| [`melody.network`](#melodynetwork) | How the machine reaches its networks. | `LosesConnection` |
| [`melody.time`](#melodytime) | Where the machine gets its time from. | `None` |

## melody.display

How the machine makes its picture. The risk is `LosesScreen`. The group is [live](09-settings.md#live-groups).

| Setting | Value | Default | Description |
| :--- | :--- | :--- | :--- |
| `useGpu` | `true` or `false`. | `true` | Whether the display may use the GPU. Without it, the CPU copies each image, which is slower and also works with a faulty driver. |

## melody.machine

The name and the time zone of the machine. The risk is `None`.

| Setting | Value | Default | Description |
| :--- | :--- | :--- | :--- |
| `name` | The name of a machine such as lab-machine: at most 63 letters from a to z, digits and hyphens, without a hyphen at the start or at the end. It can also have no value. | No value | The name of the machine in its network. Without one, it has the name that it got when it was paired with a PC, or melody. |
| `timeZone` | The name of a time zone such as Europe/Paris. | `UTC` | The time zone of the machine, such as Europe/Paris. The clock itself always runs in UTC. |

## melody.network

How the machine reaches its networks. The risk is `LosesConnection`.

| Setting | Value | Default | Description |
| :--- | :--- | :--- | :--- |
| `nameServers` | A list with at most 3 values. Each one is an address such as 192.168.1.1 or fd00::1. | Empty | The name servers to use instead of those of DHCP, the best one first. |
| `cards` | Entries by their key with at most 8 entries. The key must be a hardware address such as 52:54:00:12:34:56. | Empty | The cards with a fixed address, by their hardware address. All others use DHCP. |
| `cards/*/address` | The IPv4 address of a machine with the length of its prefix, such as 192.168.1.50/24. | Required | The address with the length of its prefix, such as 192.168.1.50/24. |
| `cards/*/gateway` | An IPv4 address such as 192.168.1.1. It can also have no value. | No value | The IPv4 router for this card, if it has one. |

## melody.time

Where the machine gets its time from. The risk is `None`.

| Setting | Value | Default | Description |
| :--- | :--- | :--- | :--- |
| `servers` | A list with at most 8 values. Each one is a name or an address, with or without a port, such as time.example.com, 10.0.2.2:1123 or [fd00::1]:123. | Empty | The time servers, the best one first. Without any, the machine uses those of DHCP, or time.cloudflare.com. |
