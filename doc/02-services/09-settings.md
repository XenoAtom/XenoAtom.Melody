# Settings

A setting is a value that somebody can change without a new version of a service: a name server, a time server, the address of a network card. System keeps the settings of all services, gives each service its own ones at its start, and changes them safely:

> [!IMPORTANT]
> A change that breaks the service, or that nobody confirms, goes back by itself. Somebody who types a wrong address for a machine in another building loses it for a minute, and not for good.

## Change a Setting

`melody settings` lists the groups of settings of the machine, and `melody settings get <group>` shows one of them:

```sh
melody settings get melody.network
melody settings set melody.network \
  cards/52:54:00:12:34:56/address=192.168.1.50/24 \
  cards/52:54:00:12:34:56/gateway=192.168.1.1 \
  nameServers=192.168.1.1 \
  --reason "Static address for the test rack"
```

These are three changes, and all of them count at the same moment. The command follows the change until its end, and says whether it was saved or undone, and why.

| Command | Does |
| :--- | :--- |
| `melody settings` | Lists the groups, and what a wrong value of each one can break |
| `melody settings get <group>` | Shows each value, where it comes from, and what somebody has set that does not count |
| `melody settings set <group> <path>=<text> …` | Changes one or more settings |
| `melody settings remove <group> <path> …` | Removes an entry, such as a network card, also when the image has it |
| `melody settings reset <group> <path> …` | Goes back to the value of the image, or to the default |
| `melody settings history <group>` | Shows the versions of what this machine has set: when, who and why, but no values |
| `melody settings undo <group> [<version>]` | Brings everything back that this machine had set in an earlier version. Without a number, it is the one before |
| `melody settings proposals`, `allow <number>`, `refuse <number>` | Shows and answers the [questions of others](#ask-a-person) |

An entry comes from one source as a whole, so a single member of it cannot be reset. Set the member to another value, or reset the entry, such as `cards/52:54:00:12:34:56`.

An agent has tools for the same: `settings_search`, `settings_get`, `settings_change`, `settings_undo` and `settings_confirm` of the [MCP server](04-from-the-pc.md#for-an-agent). A C# program on the PC uses `MelodyDevice`, with `ChangeSettingsAsync` and the methods beside it. A service on the machine uses the contract `ISettings`.

## Where a Value Comes From

A service [declares its settings](01-writing-a-service.md#settings) in groups. The name of a group is the id of its service, such as `melody.network`, or this id and one more word. In the group, each setting has a path, such as `nameServers`, or `cards/52:54:00:12:34:56/address` for a member of an entry. In a key, `~1` stands for a `/`, and `~0` for a `~`.

The last one of these sources that has a value wins:

| Source | Where |
| :--- | :--- |
| `default` | The record of the service |
| `image` | `[assembly: Setting("melody.time", "servers", "time.example.com")]`, in the project of the image: the group, the path and the value |
| `machine` | The [files](#files) that only System writes, after a change with `melody settings` or with `ISettings` |
| `command-line` | `melody.set=melody.time:servers=10.0.2.2:1123`, one kernel parameter for each setting. It is for tests, and for a machine that nobody can reach. A value with spaces is in quotes: `melody.set="sample.lamp:text=good morning"` |

- **A list comes from one source as a whole, and so does an entry of a dictionary.** So a router of the image never meets an address of the machine. A kernel parameter that sets only the address of a card also hides the router that the machine has for it.
- **A wrong value does not count, and the value of the source before it does.** System checks the types, the limits and the formats. Then the process of the service checks what the types cannot say, before the service starts. `melody settings get` shows what is wrong with a value, and the log names the setting.
- When the same path occurs more than once in the image or on the command line, only the last value in that source counts. An invalid last value leaves the choice to the source below.
- A kernel parameter for a group or a setting that the machine does not have has no effect, and is a warning in the log.
- A service has five seconds to finish its checks. If it does not answer, the start fails. If the groups do not fit into the start message, System uses the defaults for the largest group and checks the size again.
- A version [deployed from the PC](04-from-the-pc.md#what-a-deployment-does) reads the settings of the installed service. Without an installed version it uses only its defaults. While such a version runs, its settings cannot be changed.

## What a Change Does

```mermaid
sequenceDiagram
    participant PC as PC
    participant S as System
    participant N as melody.network
    PC->>S: The change
    S->>N: Are the new values right?
    N-->>S: Yes
    S-->>PC: Accepted
    S->>N: Starts it again with the new values, which are only in memory
    N-->>S: Ready, and the network works
    PC->>S: Reached you with a new connection
    S->>S: Saves the values
    S-->>PC: Saved
    Note over S,N: Without the last word of the PC,<br/>the service starts again with the saved values.
```

The service tries the new values before System saves them. What it needs until then depends on the **risk** that the service declares for the group:

| Risk | A change is saved |
| :--- | :--- |
| `None` | When the service is ready with the new values, and has not failed for 3 seconds |
| `LosesConnection` | When the PC has reached the machine over a new connection as well, within 60 seconds. The command does this by itself. For a new fixed address, only an answer at this address counts. |
| `LosesScreen` | When a person has said that the screen still shows something, within 60 seconds. The command asks, so it needs a terminal. |
| `WeakensSecurity` | As with `None`, but only after a person has [allowed it](#ask-a-person) |

A change of `melody.network` or `melody.devlink` always needs a confirmation, whatever they declare.

| What happens | What System does |
| :--- | :--- |
| A value is wrong, or the service refuses it | It names the setting and the reason. Nothing has started again. |
| Somebody has changed the group since the client has read it | It refuses the change, and the client reads the values again. |
| Another change, a deployment, an installation or an update runs | It refuses the change and says what runs. In the same way, it refuses the others while a change runs. |
| The service does not get ready within 10 seconds, or fails before the values are saved | The old values come back. |
| Nobody confirms in time | The old values come back. |
| The one who has asked goes away | The change goes on, to be saved or undone. |
| System ends, or the power goes | The new values are lost. The next System starts the services with the saved ones. |
| The service would not see a difference, because another source has the same value | It saves the change, and starts nothing again. |
| The kernel command line hides the change | It refuses the change, because nobody could see whether it works. Only with the risk `None` does it save the change, and says that it counts after a start without the parameter. |
| The service does not run | It refuses the change. Start the service first, so that it can try the new values. |

- **Nobody can start, stop or restart the service** by hand while it tries other settings.
- **When the old values do not work either**, the result has both reasons, and the service is started again as after [each other failure](02-service-manager.md#the-life-of-a-process).
- **After a lost connection**, a client can ask what has become of its change. `melody settings` does so. When System has started again meanwhile, nobody knows it any more, and the command shows what counts now. It never repeats a change by itself.
- **On an older version of Melody** without `melody.settings`, `melody settings` can do nothing, and says that the machine needs a newer image.

> [!NOTE]
> When a second network card has a new address in a network that the PC does not reach, the PC cannot confirm it, and the change goes back. Make such a change from a PC in that network.

### The network

`melody.network` says that it is ready only when each card has its new address, its route and its name servers in the kernel. The kernel keeps an address when a service ends, so the service also marks a change that is not confirmed in `/run/melody/network/trial`. A process that finds the mark, with other settings, takes the addresses of the change away.

A service whose settings leave something behind in the same way uses `ServiceContext.SettingsSaved`. This task ends when the settings of the process are saved. At an ordinary start, it has already ended.

```csharp
public async Task StartAsync(CancellationToken cancellationToken)
{
    await ApplyAsync(settings, cancellationToken); // Ready means that the values really work.
    context.RunInBackground(async stopping =>
    {
        await context.SettingsSaved.WaitAsync(stopping);
        SaveWhatComesFromTheSettings();
    });
}
```

## Who May Do What

Everybody who may open the contract `melody.settings` can list the groups, read their descriptions and search in them. This gives no values. The rest needs a permission, which an image grants to a service as [each other one](02-service-manager.md#grants):

| Permission | What it allows |
| :--- | :--- |
| `melody.settings/read` | Read the values and the history of all groups, and check a change without making it |
| `melody.settings/propose` | [Ask a person](#ask-a-person) for a change. It needs `read` too. |
| `melody.settings/change` | Change all groups except those with `WeakensSecurity`, and answer the questions of others. It needs `read` too. |

- **No package gets `melody.settings/change`**, because a program that has it can answer for a person.
- **Each [paired PC](../01-design/04-capabilities-and-security.md#access-from-the-pc)** has all three. `melody.devlink` tells System which PC asks, so the history names the PC, and one PC cannot confirm the change of another one.
- **Settings are not secrets.** Whoever has `read` sees all values. The log has only the names of the settings that change, without their values and without the key of an entry.

## Ask a Person

A program with `propose` cannot change a setting, but it can ask. The question waits for ten minutes, and nothing changes meanwhile:

```csharp
SettingsState state = await settings.WatchAsync("melody.time", cancellationToken).FirstAsync(cancellationToken);
string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
SettingProblem[] problems = await settings.ProposeAsync(
    new SettingsRequest(id, "melody.time", state.View, [new("servers", SettingEditKind.Set, """["time.example.com"]""")], "The present server is slow."), cancellationToken);
if (problems.Length > 0) return; // Nobody was asked.
await foreach (SettingsChange change in settings.WatchChangeAsync(id, cancellationToken)) Show(change); // The question, then the change
```

`melody settings proposals` lists the open questions. `melody settings allow <number>` shows one, with each value before and after, and asks at the terminal. No option skips this.

- **Nobody answers their own question.** For a service, this means every process of it, and for a PC every program with the same paired key. So the question of a PC needs another paired PC.
- **System writes the question** from the change and from the descriptions of the settings. Only the reason is the text of the one who asks, and it is shown as such.
- **After a yes**, the change runs as each other one. The one who has allowed it confirms it.
- **A question ends without a change** when somebody refuses it, after ten minutes, when a value of the group changes in the meantime, when the one who asks loses the right to do so, and when System starts again.
- Each program and each PC can have one open question, and the machine has 16 at most.

System knows which program has answered, and not whether a person has read the question. So only a program that shows it to a person should get `melody.settings/change`.

## Rescue Mode and Setup

A wrong setting can be the reason why the normal system does not start. So **in the [rescue mode](../01-design/02-boot-and-self-hosting.md#setup-and-rescue-mode), what this machine has set does not count.** The services use the defaults, the image and the kernel command line, so a machine with a wrong address uses DHCP again. `melody settings get` still shows what is saved, and `melody settings reset` takes it away for the next normal start. Nothing else can be changed there, because the service could not try it.

**In the setup mode, and when `/melody` is only in memory,** the settings of the machine do not count either, and nothing can be saved.

## Files

Each group has a file of its own:

```text
/melody/state/settings/melody.network/main.json               the group melody.network
/melody/state/settings/melody.network/wifi.json               the group melody.network.wifi
/melody/state/settings/melody.network/earlier/main.12.json    an earlier version of the first one
```

- A file has only what this machine sets, with its version, and who has changed it, when and why.
- Each file names its service, its group and their owner. System does not use a file of another one. The owner of a service of the image is `image`, also when a package replaces the service. For any other service, it is the verified source of its package.
- When somebody has replaced the file since System read it, System refuses the next change, because it would lose what the new file has. System then reads the file again, and the same change can be repeated.
- A file that somebody has edited by hand can have two spellings of one key. Neither entry counts, and System refuses to change them until the whole dictionary is reset.
- The last ten versions of the file are in the folder `earlier/` beside it. `melody settings undo` reads them.
- When the disk does not take a change, the old values come back. When it is not sure what the disk has, System refuses further changes of the group until it knows.
- A damaged file costs only its own group. The last earlier version that System can read counts instead, or only the other sources when there is none. The log and `melody settings get` tell why. The next change keeps the damaged file in `earlier/`, with a name such as `main.12.bad`.
- A value stays in the file when the service does not have the setting, because the [other copy of the system](../01-design/02-boot-and-self-hosting.md#two-copies-of-the-system) can have it.
- The files of a package stay when somebody removes the package, and go away when its data is removed too.

### Settings of an earlier version

An earlier version of Melody has saved the settings of all services in one file, `/melody/state/settings.json`. System reads it and never changes it, because the other copy of the system can be such a version. The file can have 48 KiB at most. A value in it counts only for a service of the image, and only until its group has a file of its own:

| Before | Now | The old value |
| :--- | :--- | :--- |
| `servers` of `melody.time` | The same | Counts |
| `dns` of `melody.network` | `nameServers` | Counts |
| `way=copy` of `melody.display` | `useGpu=false` | Counts |
| `address` and `gateway` of `melody.network` | `cards/<hardware address>/address` and `…/gateway` | Does not count. The address was for the first card, and System cannot know which one that was. |
| `strict` and `test-stop` of `melody.update` | The [kernel parameters](../01-design/02-boot-and-self-hosting.md#failures-of-pid-1) `melody.strict=1` and `melody.test_crash=package-<step>` | Does not count |

The log has a warning for each value of a setting that has no new name, such as `address`, also for a service from a package.

> [!WARNING]
> A machine with a fixed address uses DHCP after the update to a version with groups. `melody update` says so before the update, and shows the kernel parameters that keep the address.

## Limits

| What | Limit |
| :--- | :--- |
| The values of a group, and all groups of a service together | 48 KiB |
| Changes in one request | 64 |
| Results of a search | 20 |
| The reason of a change | One line of 200 characters |
| Earlier versions of a group | 10 |
| Changes and questions that System remembers after their end | 20, until its next start |
