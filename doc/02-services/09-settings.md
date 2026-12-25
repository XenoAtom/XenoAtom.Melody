# Settings

A setting is a value that somebody can change without a new version of a service: a name server, a time server, the address of a network card. System keeps the settings of all services, gives each service its own ones at its start, and changes them safely:

> [!IMPORTANT]
> System tries new values before saving them. If the service fails during the trial, or a required confirmation never comes, the saved values come back. A mistyped network address can interrupt your connection while the trial runs.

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

[All Settings](10-all-settings.md) lists the settings of the services in the image, with their limits and defaults.

These three edits form one change. The command follows it until it is saved or undone. If the machine can no longer tell what happened, the command says so instead of guessing.

| Command | Does |
| :--- | :--- |
| `melody settings` | Lists the groups, and what a wrong value of each one can break |
| `melody settings get <group>` | Shows each value, where it comes from, and what somebody has set that does not count |
| `melody settings set <group> <path>=<text> …` | Changes one or more settings. A [password](#passwords) is only its path, and the terminal asks for it |
| `melody settings remove <group> <path> …` | Removes an entry, such as a network card, also when the image has it |
| `melody settings reset <group> <path> …` | Goes back to the value of the image, or to the default |
| `melody settings history <group>` | Shows the versions of what this machine has set: when, who and why, but no values |
| `melody settings undo <group> [<version>]` | Brings everything back that this machine had set in an earlier version. Without a number, it is the one before |
| `melody settings export [<group> …]` | Writes what this machine sets [as a file](#settings-as-a-file) |
| `melody settings apply <file>` | Gives each group in the file exactly these settings. `--dry-run` only shows what would change |
| `melody settings edit <group>` | Opens the same text for one group in your editor, and applies what you save |
| `melody settings proposals` | Lists the [questions waiting for a person](#ask-a-person) |
| `melody settings allow <number>` | Shows the question and asks for approval at a terminal |
| `melody settings refuse <number>` | Closes the question without changing the settings |

Use commas to separate the items of a list. An empty value sets an empty list. A change cannot edit the same path twice or edit both an entry and one of its members.

An entry comes from one source as a whole, so a single member of it cannot be reset. Set the member to another value, or reset the entry, such as `cards/52:54:00:12:34:56`.

An agent has tools for the same: `settings_search`, `settings_get`, `settings_change`, `settings_undo` and `settings_confirm` of the [MCP server](04-from-the-pc.md#for-an-agent). Read the group with `settings_get` first. Pass its `view` to `settings_change` or `settings_undo`. The tools cannot submit or answer proposals. Use `settings_confirm` only after a person has seen that the screen still works. No tool can set a [password](#passwords). A raw call with `melody call` or `contract_call` can only read settings.

A C# program on the PC uses `MelodyDevice`, with `ChangeSettingsAsync` and the methods beside it. A service on the machine uses the contract `ISettings`. For its own settings, it can use [`ServiceContext`](#changes-by-the-service-itself).

## Where a Value Comes From

A service [declares its settings](01-writing-a-service.md#settings) in groups. The name of a group is the id of its service, such as `melody.network`, or this id and one more word. Only `melody.machine` [belongs to System itself](#the-machine-itself). In the group, each setting has a path, such as `nameServers`, or `cards/52:54:00:12:34:56/address` for a member of an entry. In a key, `~1` stands for a `/`, and `~0` for a `~`.

The last one of these sources that has a value wins:

| Source | Where |
| :--- | :--- |
| `default` | The record of the service |
| `image` | `[assembly: Setting("melody.time", "servers", "time.example.com")]`, in the project of the image: the group, the path and the value |
| `machine` | The [files](#files) that only System writes, after a change with `melody settings` or with `ISettings` |
| `command-line` | `melody.set=melody.time:servers=10.0.2.2:1123`, one kernel parameter for each setting. It is for tests, and for a machine that nobody can reach. A value with spaces is in quotes: `melody.set="sample.lamp:text=good morning"` |

- **A list comes from one source as a whole, and so does an entry of a dictionary.** So a router of the image never meets an address of the machine. A kernel parameter that sets only the address of a card also hides the router that the machine has for it.
- **At a normal start, a wrong value does not count.** System checks types, limits and formats. The service checks the remaining values before it starts. System falls back to the source below for a setting or entry that the service refuses. After three retries it uses the defaults for that group. `melody settings get` shows the problems. During a trial a refusal ends the trial instead.
- When the same path occurs more than once in the image or on the command line, only the last value in that source counts. An invalid last value leaves the choice to the source below.
- A kernel parameter for a group or a setting that the machine does not have has no effect, and is a warning in the log.
- A service has five seconds to finish its checks. If it does not answer, the start fails. If the groups do not fit into the start message, System drops the largest converted value first. If there are no more converted values to drop, it uses the defaults for the largest group and checks the size again.
- A version [deployed from the PC](04-from-the-pc.md#what-a-deployment-does) reads the settings of the installed service, but gets none of its [passwords](#passwords). Without an installed version it uses only its defaults. While such a version runs, its settings cannot be changed.

## Replaced Settings

A published setting keeps its name and type. A service that needs a different name or type [declares a new setting beside the old one](01-writing-a-service.md#changes-of-a-setting) and converts the old value. You need not enter the value again after an update or a rollback.

In this section, `sources` replaces `servers`. **Each source of values counts with one of the two names, never with both:**

| What a source has | What counts |
| :--- | :--- |
| Neither | The source below. |
| `sources` | Its value. `servers` in the same source has no effect, and `melody settings get` says so. |
| Only `servers` | The converted value, also when it is empty. It hides `sources` of the sources below as a whole. |
| Only `servers`, and the service cannot convert it | The source below. The value stays in the file, and `melody settings get` shows the problem. |

A value that somebody has set counts even when it is empty, `null` or equal to the default. The default alone never needs a conversion. When several sources have the old setting, System merges them as usual, and the service converts the result.

**Only `sources` can change:**

| Change on the machine | What System does |
| :--- | :--- |
| Set, remove or reset something in `servers` | It refuses the change, and names `sources`. |
| Set a newer setting that is a single value or a list | It writes the new value beside the old one. |
| Set or remove one entry of `sources` | When the machine has only `servers`, it first writes all converted entries, and a `null` for each entry that they hide. So nothing changes but this entry. |
| Reset `sources`, or reset its last entry | It removes the old value too. Otherwise the old value would take effect again. |
| Undo | It brings back what was stored, whichever of the two names it has. |

All edits of one request count together. When a request resets the last entry and adds another one, the old value stays for the earlier version. A reset of an entry that the converted value hides brings back the entry of the image.

In the rescue mode, a machine that has only `servers` can only reset `sources` as a whole.

- **An update changes no file.** After a rollback, the earlier version finds its own value. The new value stays in the file for the next update. Then `sources` counts again, even if someone changed `servers` in the meantime.
- **Reading does not start the service.** Until the service converts a value, `melody settings get` reports the pending conversion. Start the service before editing an entry. After conversion, the command shows the value with its original source and names the old setting below the table.
- **The service has five seconds for conversion and checks together.** System remembers each result, including a failure, until System starts again, or the service gets another version or another owner. It discards late answers.
- **A failed conversion costs only its own source.** When the process hangs or ends during a conversion at its start, the next process starts without this value. After three processes that hang or end so, System asks for no other conversion any more, for as long as it remembers the results. A preview or a trial is refused instead, so that nobody gets another value without noticing.
- An old name in the image or on the kernel command line still works. The image builder and the system log warn about old names and give their replacements.

> [!WARNING]
> An old setting stays for at least a year and for one release. **When a version without it comes, each machine that still uses the old value loses it**, because no update has written the newer one. The value stays in the file, and `melody settings get` shows it as a problem. To keep a value, set the newer setting once before such an update. No later setting can have the old name.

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

A service can use the values of a [live group](#live-groups) without a new start.

The service tries the new values before System saves them. What it needs until then depends on the **risk** that the service declares for the group:

| Risk | A change is saved |
| :--- | :--- |
| `None` | When the service is ready with the new values, and has not failed for 3 seconds |
| `LosesConnection` | After the same three seconds and confirmation over a new connection within 60 seconds of readiness. The command does this automatically. For a new fixed address, only an answer at that address counts. This does not test DNS. The port of a virtual machine leads only to `10.0.2.15`, so each other fixed address goes back there. |
| `LosesScreen` | After the same three seconds and confirmation by a person who sees the screen within 60 seconds of readiness. The command needs a terminal and refuses `--json`. |
| `WeakensSecurity` | As with `None`, but only after a person has [allowed it](#ask-a-person) |

A trial of `melody.network` or `melody.devlink` always needs confirmation, whatever the service declares. System gives trial values to one launch only. It waits up to ten seconds for that process to become ready.

| What happens | What System does |
| :--- | :--- |
| The schema or the running service rejects a change before the trial | System reports the problem without restarting the service. |
| Somebody has changed the group since the client has read it | It refuses the change, and the client reads the values again. |
| Another change, a deployment, an installation or an update runs | It refuses the change and says what runs. In the same way, it refuses the others while a change runs. |
| The service is not ready in time or fails before saving begins | The old values come back. |
| The service fails while System writes the file | System finishes the write and restarts the service with the version that counts on disk. |
| Nobody confirms in time | The old values come back. |
| The one who has asked goes away | The change goes on, to be saved or undone. |
| System ends or the power goes | An unsaved trial is lost. The next System starts the services with the settings it finds on disk. |
| The service would not see a difference, because another source has the same value | It saves the change, and starts nothing again. |
| The kernel command line hides the change | It refuses the change, because nobody could see whether it works. Only with the risk `None` does it save the change, and says that it counts after a start without the parameter. |
| The service is stopped, waiting or starting | System refuses an effective change. Start the service first or wait for it to be ready. A service that has failed or is waiting to retry after a failure can try new values. |

- **Nobody can start, stop or restart the service** by hand while it tries other settings.
- **When the old values do not work either**, the result has both reasons, and the service is started again as after [each other failure](02-service-manager.md#the-life-of-a-process).
- **After a lost reply**, the PC can resend the same request with the same id and view. System joins it to the original request. If System has restarted or forgotten the id, the outcome may be unknown. The command shows what counts now if it can read the group. It never applies an edit to a newer view.
- **While a generation, system copy or package set is on trial**, System refuses settings changes. Wait for confirmation before trying again.
- **On an older version of Melody** without `melody.settings`, `melody settings` can do nothing, and says that the machine needs a newer image.

> [!NOTE]
> When a second network card has a new address in a network that the PC does not reach, the PC cannot confirm it, and the change goes back. Make such a change from a PC in that network.

### The network

During a trial, `melody.network` checks the IPv4 addresses and routes in the kernel and writes the name servers to `resolv.conf`. A connected card that had an IPv4 address must get one again. A missing card does not fail the trial. Neither does a card that cannot be switched on if it had no address and needs no fixed address.

The kernel can keep an address after the process ends. Before changing the network, the service creates `/run/melody/network/trial`. It does not save DHCP leases during the trial. If a new process finds the marker, it reapplies the saved settings and only takes over a saved lease with an expiry time. It removes the marker once the network agrees with the saved settings.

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

### Live groups

A service can declare a group as live, as `melody.display` does. Then the process that runs gets the new values, and answers when it uses them. It has 10 seconds for this. The rest is the same trial, with the same risks and confirmations. [All Settings](10-all-settings.md) says which groups are live.

| What happens | What System does |
| :--- | :--- |
| The service answers that it uses the new values | It waits 3 seconds, and for the confirmation when the risk needs one. Then it saves the values. |
| The service answers that it cannot use the new values, or does not answer in time | It sends the old values to the same process, which has 10 seconds again. A late answer about the new values changes nothing. |
| Nobody confirms in time, or the disk does not save the values | It sends the old values to the same process too. |
| The service does not use the old values in time either | It starts the service again with the old values. |
| The service fails: its process ends, or does not answer to System any more | It starts the service again with the old values at once. |

A service with a live group still starts again in these cases:

- The change sets, removes or moves a password. Only a new process can receive one.
- The service is not ready, for example because it has failed.
- The process did not receive this group at startup, or the service still has to [convert](#replaced-settings) an old value.

### Changes by the service itself

A service can [change its own settings](01-writing-a-service.md#the-service-changes-its-own-settings) while it runs, for example because its app has a page for them. System checks such a change like each other one. Then the process uses the new values without a new start, whether or not the group is live:

| What happens | What System does |
| :--- | :--- |
| The service uses them, and says so within 10 seconds | It waits 3 seconds, and for the confirmation when the risk needs one. Then it saves the values. |
| The service says that it cannot use them, or says nothing in time | The old values come back. When the group is [live](#live-groups), the same process gets them first. Otherwise the service starts again with them. |
| Nobody confirms in time, or the disk does not save the values | The old values come back in the same way. |
| The service fails before the values are saved | It starts the service again with the old values. |
| The new values are the same as the present ones | It saves the change, and the service has nothing to do. |

- **The service gets no more rights by this.** It can change only its own groups. It cannot set a password or confirm its own change. A group with `WeakensSecurity` still needs [a person's approval](#ask-a-person).
- **Only a new process can receive a password.** If the change would make a lost password usable again, System refuses it. Use `melody settings set` instead. A service can remove a password while it runs. If that change fails, even a live group needs a new process to get the password back.
- **An app can follow and confirm the change** without a permission for `melody.settings`. It gives the service a random id for the change, and uses the same id with `WatchChangeAsync` and `ConfirmAsync`. This works only for a change that a service makes in its own settings.
- **A service can ask for 10 changes, and then for one more every 5 minutes.** Each request counts, even when System is busy or refuses it. System keeps at most five [earlier versions](#files) from the service itself. This leaves room for changes made by a person.
- **Only the version that is installed can do this**, and only in the normal system. A version deployed from the PC cannot, because nothing of it is saved.

## Passwords

A setting can be a password. Anyone who can read the settings can see whether a password is set. Only the service gets its text. No service in the image of Melody has a password yet. [All Settings](10-all-settings.md) says of each setting whether it is one.

`melody settings set` takes only the path of a password, also together with other settings. The terminal then asks for the text twice, and does not show it:

```sh
melody settings set sample.login account=me password
```

> [!WARNING]
> Melody does not encrypt its disk yet. **Whoever takes the disk, or a copy of it, can read each password.** This can include one that you have replaced or removed, because the disk only marks its space as free.

- **There is no other way in.** A password does not go into an argument, a file or a script, because each of them keeps it. An agent cannot set one either. A question for [another person](#ask-a-person) never has one.
- **There is no way out.** `melody settings get` and the [settings page](#the-settings-page) show `(password)`. In JSON, `{ "$secret": true }` stands for a password, and `null` for none.
- **Only a service of the image can get one**, and only when the image [grants](02-service-manager.md#grants) it `Secrets = true`. A package cannot, also when it replaces a service of the image or has its name. A version deployed from the PC gets none, because the PC can read its memory.
- **A password comes only from the machine.** The image and the kernel command line cannot set one. A list cannot have passwords, but each entry of a dictionary can.

### What a password belongs to

A password is only for the account or the network that it was typed for. The service [says which settings these are](01-writing-a-service.md#a-password). **When one of them would change and the password would stay, System refuses the change.** So nobody can send the password of one server to another one. Set the password again in the same change, or set it to `null` when there is none.

| Command | What happens to a password |
| :--- | :--- |
| `reset`, and `set` of another value | The same rule counts for them. |
| `undo` | System does not keep earlier passwords. The present one stays when it still belongs to the earlier values. Otherwise System refuses, and you set the values and the password yourself. An undo to a version without a password removes it. |
| `export` | The file has `{ "$secret": true }`, and not the text. |
| `apply` and `edit` | `{ "$secret": true }` keeps the present password, by the same rule. Another machine has none that could stay. Write `null` into the file for it, and set the password after `apply`. |

### A lost password

A password can be set, but not usable: its file is missing or damaged, or a kernel parameter changes what it belongs to. This is not the same as no password, so System does not hide it. `melody settings get` and the settings page show `(password that cannot be used any more)`, and in JSON it is `{ "$secret": false }`. The service learns that [its password is lost](01-writing-a-service.md#a-password). System leaves out an entry of a dictionary whose password is lost, also when the image has the same entry.

A lost password still belongs to the same settings. To change them, set the password again in the same change or explicitly clear it. System refuses to install Melody on another disk while a password is lost.

### Where the text can be

| Place | What protects it there |
| :--- | :--- |
| The terminal | It does not show what you type after the question. It shows keys that you press before the question. |
| The command `melody`, or a program with `MelodyDevice` | Only its memory has the text, and only for this change. No file and no message has it. |
| The connection | [TLS 1.3](../01-design/04-capabilities-and-security.md#access-from-the-pc) with the keys of both sides. |
| The [settings page](#the-settings-page), when somebody types on the machine itself | The screen shows nothing of it, not even how long it is. Only the memory of the page has the text, until the request is sent, or until another app or a program comes in between. The page takes none while its own diagnostics are open. |
| `melody.input` and `melody.display`, which bring each key to the page | They log no keys. But nothing tells the page whether a PC has opened their diagnostics. |
| `melody.devlink`, where the connection of a PC ends | It passes the message on and logs nothing of it. While its [diagnostics](07-hot-reload-and-profilers.md#passwords) are open, the PC sends no password, and System takes none. |
| System | Its memory has the text during a change, and at each start of the service. Its own diagnostics are never open. |
| `/melody/state/secrets/<service>/` | Only System can read the folder. The file is not encrypted. The [file of the group](#files) has only a number. |
| The start message for the service | It goes over the connection between System and this one process. A check of new values never has the text. |
| The service | Its code can do anything with the text, so the image must trust it. The type [`Secret`](01-writing-a-service.md#a-password) never writes its text into a log, a message or JSON by itself. |
| Diagnostics of .NET | A service with a password never gets the text while [they are open](07-hot-reload-and-profilers.md#passwords). |
| A crash report | It has no memory of the process. The registers of the thread that crashed can still have a few characters. |
| A dump of System itself, before `melody.crash` runs | [`/melody/crash-early`](../01-design/02-boot-and-self-hosting.md#no-crash-is-lost) can have the memory of System, and so the text. Only System can read this folder, and it deletes each dump when the crash service has it. |
| An installation | The text is in a [file of its own](../01-design/02-boot-and-self-hosting.md#installing-on-another-disk) on the first partition of the new disk. The first start erases it. |

The log, errors, the history, exports, questions and the answers of all tools have only the name of the setting, and whether there is a password.

**On a development image, a paired PC can replace System or `melody.devlink`**, and then read every password. So whoever has the key of such a PC must be trusted with them too.

## The Machine Itself

The name and the time zone of the machine are settings too:

```sh
melody settings set melody.machine name=kitchen timeZone=Europe/Paris
```

| Setting of `melody.machine` | Value |
| :--- | :--- |
| `name` | Use 1 to 63 ASCII letters, digits or hyphens. A hyphen cannot come first or last. The name `localhost` is reserved. System converts letters to lower case. |
| `timeZone` | A name of the tz database that the image has, such as `Europe/Paris`, with the same upper and lower case. It is `UTC` by default. The clock itself always runs in UTC. |

System owns this group. An image cannot set either value. No service needs to restart, so there is no waiting period or confirmation. System tries the name in the kernel and saves the settings before it publishes them. If the kernel refuses the name or the save fails, System restores the previous values. New processes wait for the outcome so they never inherit a trial name.

**The machine takes the first of these names:**

1. The kernel parameter `melody.name`. It takes precedence over `melody.set=melody.machine:name=…`, regardless of their order. Both override the saved name for this boot.
2. The setting `name`.
3. The name from its [pairing](../01-design/04-capabilities-and-security.md#access-from-the-pc), such as the one from `melody usb --name`. It must also be a valid machine name.
4. `melody`.

> [!NOTE]
> A stick or a disk that an earlier version of Melody has made has `melody.name` in the file [`melody/machine.cfg`](08-real-machine.md#leave-a-driver-out). An update does not change this file. Take the parameter out of it, so that the setting can count.

**Who notices a change while the machine runs:**

| Who | What happens |
| :--- | :--- |
| `melody.devlink` | It announces the new name. It keeps the old announcement for two more seconds after a first network card has announced the new name, so that its other addresses and cards can follow. After five seconds, the old one ends in any case. Your PC recognizes the machine by its key. The pairing, open connections and name you use with `--device` stay the same. |
| `melody.dashboard` | It shows all times in the new time zone at once. |
| `melody.network` | The DHCP server hears of the new name after the next start of the service. |
| Each other service | A process gets both values at its start and keeps them: `Environment.MachineName` and `TimeZoneInfo.Local` change with its next start. |

A service that needs a change at once watches the contract `IMachine`. It needs no permission, only the [grant](02-service-manager.md#grants) of `melody.machine`:

```csharp
await foreach (MachineState state in machine.WatchStateAsync(stopping)) Show(state.Name, state.TimeZone);
```

## Settings as a File

`melody settings export` writes what a machine sets, to keep it or to bring it to another machine:

```sh
melody settings export --output rack.json
melody settings apply rack.json --device other --dry-run
melody settings apply rack.json --device other
```

```json
{
  "format": 1,
  "groups": {
    "melody.network": {
      "nameServers": ["192.168.1.1"],
      "cards": {
        "52:54:00:12:34:56": null
      }
    }
  }
}
```

- **The file has only what the machine sets**, exactly as it is saved. Values of the image, of the services and of the kernel command line are not in it. A `null` for an entry means that the machine removes it. For a [replaced setting](#replaced-settings), the file has the old name, the new name or both, as the machine has.
- **Without the name of a group**, the file has each group for which the machine sets something. A group that you name is always in the file. It is `{}` when the machine sets nothing for it.
- **An export fails when it is not certain what the machine has saved**, for example when the file of a group is damaged and an [earlier version](#files) counts instead. With `--output`, the command replaces the destination with a private file only after it has collected all the groups.
- **The file must be UTF-8 JSON.** A UTF-8 byte order mark is optional. Each name can occur only once in an object. The command checks the file format and group names before trying any changes.

`melody settings apply` replaces all that the machine sets for each group in the file. What the file does not have for such a group is reset, so `{}` resets the whole group. Groups that are not in the file stay as they are.

- **Each group is one change**, which System checks and tries [like any other](#what-a-change-does). It goes back when it does not work. The history has the reason that you give with `--reason`.
- **The command reports each group.** A rejected change does not stop the others. If the connection is lost, another PC holds the claim, the last result is unknown or you press Ctrl+C, the report marks the remaining groups as not tried. The command returns 0 only if every change succeeded.
- **Groups that can cut the connection come last.** This includes groups whose risk the command does not recognize.
- **You can apply the same file again.** Reordering object members does not create a revision. The order of a list matters. A first reset writes an empty group so that a later installation retry cannot restore the old settings.
- A machine refuses to add, change or remove an unknown setting. The same value can stay in the file for [another version of Melody](#files).
- `--dry-run` asks the machine what would change, and the running service checks the values too. It does not tell whether the change needs [another person](#ask-a-person).

`melody settings edit <group>` opens a private temporary file for one group. It uses `VISUAL`, then `EDITOR`, then `vi` or Notepad on Windows. The editor must wait until you close the file, as `code --wait` does.

After a mistake, the command offers to reopen the file. It always uses the view from before the first edit. If another change intervenes, the machine refuses your edit. If the change fails or you press Ctrl+C, the command keeps your saved edits and reports the path. Delete the file when you no longer need it.

A program uses `ApplyAsync`, `PreviewAsync` and `ProposeApplyAsync` of `ISettings`.

## Who May Do What

Everybody who may open the contract `melody.settings` can list the groups, read their descriptions and search in them. This gives no values. The rest needs a permission, which an image grants to a service as [each other one](02-service-manager.md#grants):

| Permission | What it allows |
| :--- | :--- |
| `melody.settings/read` | Read the values and the history of all groups, and check a change without making it |
| `melody.settings/propose` | [Ask a person](#ask-a-person) for a change. It needs `read` too. |
| `melody.settings/change` | Change all groups except those with `WeakensSecurity`, and answer the questions of others. It needs `read` too. |

- **On the machine itself**, only the [settings page](#the-settings-page) has `read` and `change`.
- **No package gets `melody.settings/change`**, because a program that has it can answer for a person.
- **Each [paired PC](../01-design/04-capabilities-and-security.md#access-from-the-pc)** has all three. `melody.devlink` tells System which PC asks, so the history names the PC, and one PC cannot confirm the change of another one.
- **Settings are not secrets**, except [passwords](#passwords). Whoever has `read` sees all other values. System logs the names of the settings that change, not their values or the keys of entries. The [kernel logs its command line](../01-design/04-capabilities-and-security.md#services-and-their-settings), including `melody.set`.

## Ask a Person

A program with `read` and `propose` can ask for a change without having `change`. A question stays open for at most ten minutes. It does not restart the service or block other changes:

```csharp
SettingsState state = await settings.WatchAsync("melody.time", cancellationToken).FirstAsync(cancellationToken);
string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
SettingProblem[] problems = await settings.ProposeAsync(
    new SettingsRequest(id, "melody.time", state.View, [new("servers", SettingEditKind.Set, """["time.example.com"]""")], "The present server is slow."), cancellationToken);
if (problems.Length > 0) return; // Nobody was asked.
await foreach (SettingsChange change in settings.WatchChangeAsync(id, cancellationToken)) Show(change); // The question, then the change
```

`melody settings proposals` lists the open questions. `melody settings allow <number>` shows one, with each value before and after, and asks at the terminal. No option skips this.

- **Nobody answers their own question.** For a service, this means every process of it. For a PC it means every program with the same paired key. The question of a PC needs the settings page or another paired PC.
- **System writes the question** from the change and from the descriptions of the settings. Only the reason is the text of the one who asks, and it is shown as such.
- **After a yes**, System checks both clients and the exact change again. A busy machine leaves the question open. A different result expires the question. The client that allowed the change confirms it if confirmation is needed.
- **A PC needs no claim to ask.** It claims the machine to apply or allow a change. If a change needs approval, the command releases its claim and offers to ask another PC. Ctrl+C ends the wait, not an open question or an accepted change.
- **A question ends without a change** when somebody refuses it, after ten minutes, when a value of the group changes in the meantime, when the one who asks loses the right to do so, and when System starts again.
- Each program and each paired key can have one question. The machine can have 16 in all, including requests it is still checking. Unpairing a PC ends its connections and expires its questions.

System knows which program has answered, and not whether a person has read the question or seen the screen. It trusts this program. So only a program that makes sure of it should get `melody.settings/change`. In the image of Melody, this is the settings page.

## The Settings Page

The app `melody.settings-page` shows the settings on the screen of the machine: the open questions, all groups, and the values of a group with [where they come from](#where-a-value-comes-from). The button "Settings" of the dashboard opens it, or the key `S` there. A new question appears in its list, and never comes to the front by itself.

### Change a setting on the machine

Choose a group, a setting and its new value, then "Save". "Reset" removes what this machine sets. The change works as one of `melody settings set`, with the same trial. The history names `melody.settings-page`.

- A list has a field for each value. An empty field does not count. In a field, the page shows a backslash as `\\` so it cannot look like the start of a Unicode escape.
- A key that you hold goes on only in the field where you pressed it, and never in a password.
- The page checks the value before it asks System. If System refuses the change, "Edit again" goes back to what you typed.
- When somebody else changes the group while you type, your text stays, except a password. The page clears any choice of "Save" or "Reset". You can type again once the screen shows the new settings. If the setting has changed type, reopen its editor.
- Type a [password](#passwords) twice. The fields and [what the password belongs to](#what-a-password-belongs-to), such as an account, must fit on the screen together.
- **A password goes only to an account that you have seen.** The page forgets what you typed when something else changes the group, or the connection to System is lost. It does the same when another app comes to the front, the size of the screen changes, or a program types.

**The page has no editor for some settings,** and says why before you type anything:

- **All settings of a group with the risk `WeakensSecurity`.** A person has to allow such a change after a question, and the page never answers its own question. No service of the image has such a group.
- All settings while System accepts no new value, for example in the [rescue mode](#rescue-mode-and-setup).
- An entry of a dictionary, such as a network card. Use `melody settings set` on a paired PC.
- A setting that the kernel command line sets, or that a newer one replaces.
- A password that System would not take, for example because diagnostics are open. This includes a password that belongs to a value from the kernel command line, or to one that the page does not know.
- An empty string in a setting that also accepts `null`, or a list with an empty item. The fields cannot distinguish an empty string from a missing value. Use `melody settings set` on a paired PC.
- A setting that a password of this machine [belongs to](#what-a-password-belongs-to), also a [lost](#a-lost-password) one. Reset the password, change the setting, and then set the password again. On a paired PC, `melody settings set` changes both together.

### Answer a question on the machine

The page asks the same question as `melody settings allow`. **Only a person at the machine can answer it.** The rules for an answer also count for "Save" and "Reset":

- **The keys and clicks of a program do nothing.** `melody.display` marks all events that come from the [calls of `melody.input`](06-display-and-input.md#the-input), which a paired PC uses too. The page ignores them, says that a program types, and takes no answer for the next second. After a program has moved the pointer, a click counts only when a person has moved it again.
- **An answer needs a question that was on the screen.** The screen must show it for one second without another app in front or input from a program. A key or click counts only if the picture already showed the answer as available. Except for passwords, an edited value must appear before you can save it. To allow a change, scroll through the whole question. A resize starts it again at the top. A screen too small to show the buttons cannot take an answer.
- **Nothing is chosen at first.** A held key can scroll but cannot choose an answer. Changing focus, resizing the screen or input from a program clears the choice. The page sends one decision for the question it showed. If the reply is lost, it can send the same approval again with the same id. System refuses a stale question.
- **Words of others are yellow on the question and in the editor**, such as a name, a reason or a value. Characters outside ASCII appear as `\u00E9`. A continuation of such text starts with `| `. The page and the PC quote unusual setting paths as JSON, so a literal backslash cannot be mistaken for an escape.

When System asks for confirmation during a trial with the risk `LosesScreen` or `LosesConnection`, the page asks "Keep these settings?" and counts down the seconds System reported. The page always reaches System, so only a person can say whether the network works for others. If nobody confirms the change in time, System brings the old values back. Closing the page does not cancel a confirmation already sent. The page waits for System to report the result. Neither pressing the button nor reaching zero proves what happened.

**What it cannot protect:**

- Whoever connects a keyboard to the machine counts as a person.
- No package can have the id of the page or `melody.settings/change`. But a paired PC of a development image can deploy another version of the page, or a service with this permission. It can also answer the questions of other PCs and of services by itself, with `melody settings allow`.

## Rescue Mode and Setup

A wrong setting can be the reason why the normal system does not start. So **in the [rescue mode](../01-design/02-boot-and-self-hosting.md#setup-and-rescue-mode), what this machine has set does not count.** The services use the defaults, the image and the kernel command line. A machine with a wrong fixed address in its settings file uses DHCP again unless the image or kernel command line also sets an address. `melody settings get` still shows what is saved, and `melody settings reset` takes it away for the next normal start. Nothing else can be changed there, because the service could not try it.

**In the setup mode, and when `/melody` is only in memory,** the settings of the machine do not count either, and nothing can be saved.

## Files

Each group has a file of its own:

```text
/melody/state/settings/melody.network/main.json               the group melody.network
/melody/state/settings/melody.network/wifi.json               the group melody.network.wifi
/melody/state/settings/melody.network/earlier/main.12.json    an earlier version of the first one
/melody/state/secrets/sample.login/main.json                  the passwords of the group sample.login
```

- A file has only what this machine sets, with its version, and who has changed it, when and why.
- Each file names its service, its group and their owner. System does not use a file of another one. The owner of a service of the image is `image`, also when a package replaces the service. For any other service, it is the verified source of its package.
- When somebody has replaced the file since System read it, System refuses the next change, because it would lose what the new file has. System then reads the file again, and the same change can be repeated.
- A file that somebody has edited by hand can have two spellings of one key. Neither entry counts, and System refuses to change them until the whole dictionary is reset.
- The folder `earlier/` keeps up to ten earlier versions. Version 0 includes any settings inherited from the earlier file. System checks an undo against the current image and kernel command line. If it changes the saved settings, it creates a new revision.
- After a failed write, System reads the file again. If it finds a readable version, that version counts. Otherwise System keeps the last known values in memory. Each change that somebody tries then reads the file again first. If this works, whoever makes the change has to look at the values of the file and repeat it. Until then, System refuses each change of the group.
- A damaged file costs only its own group. The last earlier version that System can read counts instead, or only the other sources when there is none. The log and `melody settings get` tell why. The next change keeps the damaged file in `earlier/`, with a name such as `main.12.bad`.
- The file of a group has a number for each password, such as `{ "$secret": 14 }`, and the file below `secrets` has its text. System writes a new text before the group names it. It deletes an old text only after the disk has the group without it. After a power cut, the group has its old password or the new one. The next start of the service deletes a text that no group names. System never uses a number twice, and never accepts one from a client.
- After a [rollback](05-packages-and-updates.md#a-new-image), an earlier version of Melody can find a password that it does not know. It keeps the number, and `melody settings get` shows it as a problem. It neither reads nor deletes the text. After the next update, the password counts again. If somebody has changed what it belongs to in the meantime, it is [lost](#a-lost-password).
- System keeps members that only the [other copy of the system](../01-design/02-boot-and-self-hosting.md#two-copies-of-the-system) understands. It refuses an edit that would discard them and an undo that would change them.
- The files of a package stay when somebody removes the package, and go away when its data is removed too.
- [`melody setup`](05-packages-and-updates.md#the-first-installation) takes the settings along to the new disk, without those of packages and without `earlier/`. [Installing on Another Disk](../01-design/02-boot-and-self-hosting.md#installing-on-another-disk) says how. What somebody changes later on the stick stays on the stick.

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
| A file for `export`, `apply` or `edit` | 16 MiB, at most 64 levels of JSON nesting |
| The file and the state of a group, the overrides in a request and all groups together in a start message | 48 KiB each, including JSON escapes |
| Edits in one request | 64 |
| Results of a search | 20 |
| The reason of a change | One line of 200 characters |
| Earlier versions of a group | 10, at most 5 of them from the service itself |
| A password | 1,024 characters, without control characters. Its text counts for the 48 KiB of the start message |
| Changes and questions that System remembers after their end | 20, until its next start |
