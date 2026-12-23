# 03 — Network and Time

## The Time

`melody.time` keeps the clock of the machine right. It asks a time server of the network with SNTP (RFC 4330) and corrects the clock of the kernel, which also writes the hardware clock. All programs use the clock of the kernel, so they need nothing of this service to read the time.

The machine never waits for it. Without a network, or without an answer, everything runs with the time that the clock has.

### What it does

| Situation | What happens |
| :--- | :--- |
| The machine starts, and the clock is before the build of the image or before the last known time | The clock is set to the later one of the two, with a warning in the log. So a PC with an empty battery still accepts certificates. |
| The network is there | One server gets four questions, 250 ms apart. The answer with the shortest way counts. |
| The clock is wrong by more than 128 ms | It is set at once. The log has the old and the new time. |
| The clock is wrong by less | It runs a little faster or slower, until most of the difference is gone after some minutes. |
| After an answer | The clock is synchronized. The next question comes after 64 s, then after twice the time, up to 2,048 s. After a jump it is 64 s again. |
| No answer, or one that is refused | The next server is asked at once. When all have failed, they are asked again after 1, 2, 4 … 60 s, or at once when the network comes back. |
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
- its time is **more than 10 minutes** away from a clock that is already synchronized

The last rule does not apply to the first answer after the start of the machine, nor to the first one after somebody has set the time. The log has one warning for each server and reason.

> [!NOTE]
> When a synchronized clock is wrong by more than 10 minutes, for example because a virtual machine was paused, no server can correct it. Set the time by hand, or start the machine again.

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
| `servers` | Time servers, separated by commas, 8 at most: `time.example.com`, `10.0.0.1:1123`, `fd00::1` or `[fd00::1]:1123`. The port is 123 when it is missing. A wrong entry is a warning in the log, and the others are used. |

Without a value, the servers that DHCP names are used, and without those `time.cloudflare.com`.

### Files

| File | Content |
| :--- | :--- |
| `last-time` in the state directory | The last known time, as text. It is written after the first answer, after a jump, when somebody sets the time, once per hour, and at a normal stop. A clock that nobody has confirmed is never written. |

Deleting the file does no harm. A wrong time in it is corrected by the first answer.

What has to survive a restart of the service, but not of the machine, is in memory: System keeps it for the next process.
