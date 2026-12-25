# Display and Input

An app draws images and gives them to `melody.display`, which owns the screen. `melody.input` reads the keyboards and the pointers, and the display gives their events to the app in front. Both are normal [services](02-service-manager.md), each in a process and a sandbox of its own. How to write an app is in [Apps on the screen](01-writing-a-service.md#apps-on-the-screen).

## The Display

The service `melody.display` (`XenoAtom.Melody.DisplayService`) shows the surfaces of all apps. A surface fills the screen, the newest one is in front, `Alt+Tab` brings the next one to the front, and `Alt+F4` asks the one in front to end.

### The Way of an Image

- **The display waits until an image is finished**, before it takes it: for the fence that comes with `PresentAsync`, and for those that the kernel keeps for the buffer. Until then the picture before stays. So an app that hangs stops nobody else.
- **The images of a surface are shown in their order, each for one refresh at least**, and only while it is in front. An app that draws all the time gets the speed of the screen. One that is behind another one soon has no free image, and waits.
- **Nothing happens when nothing changes.** The display has no timer and no loop that draws. Only when the card has failed, it tries the same picture again after a pause.

For each image it takes the first way that is possible:

| Way | When | Cost |
| :--- | :--- | :--- |
| Direct | The image is in the memory of a GPU (dma-buf), covers the screen, and the card says that it can show it | None: the screen reads the memory of the app |
| Drawn | The GPU of the display can read the image | One draw by the GPU |
| Copied | The image is in shared memory | One copy by the CPU |

The log says why when the way changes. `ListSurfacesAsync` tells the way and its reason for each surface, and how many images the screen has shown until when: two calls tell how fast an app draws.

The setting [`useGpu=false`](#without-the-gpu) of `melody.display` allows only the last one. The display also copies when the card has no [cursor](#the-cursor) of its own, or refuses one. If it refuses one while apps show images of a GPU, it [ends their surfaces](#a-crash-is-only-a-pause), and they come back with shared memory.

The display loads the driver of a GPU when an app first creates a surface, and only if the card has a GPU. The card of a virtual machine says itself whether the host gives it one with Vulkan.

### Without the GPU

For a machine whose graphics driver has a fault, `melody settings set melody.display useGpu=false` lets the display only copy images. It then does not load a driver, and forgets the one that it has. The setting is [live](09-settings.md#live-groups): all windows stay open, and nothing starts again.

- **Off:** The display ends the surfaces with images of a GPU. **On:** It ends all surfaces, because each app can have better images now. In both cases `AppSurface` creates them again at once, as after a [crash of the display](#a-crash-is-only-a-pause), and gets the new formats. `MelodySwapchain` then creates other images when it can. The app sees at most a `Resized` event.
- **Each app has up to 2 seconds to reclaim its place.** Until the app in front is back or the wait ends, the old picture stays and nobody gets the keys. An app that returns later gets a new place.
- **The display confirms the change** to System when the screen has shown a picture in the new way. The setting has the risk `LosesScreen`, so a person has to see the screen too. Otherwise the display goes back in the same way.
- An app that has started without the GPU draws with the CPU until its next start, also when the GPU is on again. Only the display itself uses the GPU at once.

### The Cursor

The card lays the cursor over the picture of the screen. So a movement of the mouse costs no picture, neither of the app nor of the display. When the card has no cursor of its own, or refuses one, the CPU draws it into each picture, and each movement is a new picture. The log says it.

- **Which one:** Each surface has its own cursor, and the screen shows the one of the surface with the focus. It changes together with the focus, at most two refreshes later. A new surface has the arrow. When a surface ends, also with a crash of its app, nothing of its cursor stays.
- **Shapes:** An app names a `CursorShape`, such as `Hand` or `Hidden`, and the display draws it: white with a black border, 1.5 times as large on a screen with 1,620 lines or more, and twice as large from 2,160 lines on. A newer app can name a shape that the display does not know. This is the arrow.
- **A picture of the app** has at most 64 x 64 pixels, which every card can show. They are pixels of the screen, so an app that wants a larger one on a 4K screen looks at the size of its surface. The picture is a part of the message, and not in memory that the app could change or cut off later. A wrong one ends the surface with the reason.
- **The hotspot** is the pixel of the cursor that points at something. It lies at the position that the app gets with `SurfaceEvent.Pointer`, also at the edges of the screen, where a part of the cursor is not visible.
- **Many changes:** Only the last one counts. `AppSurface` sends the next cursor only when the connection has taken the one before. The card gets at most one new picture for each refresh, and never in the buffer that it still reads. Some drivers wait for the screen in each call. This happens on another thread, so nobody else waits.
- **Pictures of the screen:** `CaptureAsync` draws the same cursor at the same place. The `screendump` of QEMU only has it when the CPU has drawn it, because QEMU gets the cursor of a virtual card apart from the picture.

The kernel wants to know where the corner of the cursor is, and ignores the hotspot on a real card. A virtual card also gives the hotspot to its host, because a window of QEMU shows the cursor where the mouse of the host is. So the display always sends both, with the picture and the position, in one step (`DRM_IOCTL_MODE_CURSOR2`).

> [!NOTE]
> The smallest cursor of a card has 64 x 64 pixels. So the shapes are not larger than twice on an 8K screen, where they look half as large as on a 4K one.

### An App Is Not Trusted

- The display asks the kernel for the size and the kind of each buffer, and compares it with what the app says. It never maps shared memory of an app: a page that does not exist would be created and counted for the display.
- Each app has limits for its surfaces, its images and their memory. The display can have 8,192 descriptors open, more than one app can bring. A surface with 1,000 events that its app does not read ends with `Exhausted`.
- An app gets keys only while the screen shows it, and has no other way to them. When the card cannot show the surface that comes to the front, the keys stay with the one that everybody sees. Pictures of other apps need the right `melody.display/capture`.
- Every commit brings a fence that is signaled already. The kernel then ignores fences that an app puts on its buffer afterwards. A card that cannot make such a fence never shows the image of an app itself.
- The GPU of the display cannot ignore them. When it has not finished an image after 2 seconds, only this surface ends, and the next image starts the GPU again: a new start does not wait for what the old one still waits for. Until the old one has ended, the GPU draws nothing else for this app.

### A Crash Is Only a Pause

System keeps a descriptor of the card, so the last picture stays on the screen. The next process takes this card, shows its own picture, and then removes the framebuffers and the buffers of the process before. The apps go on and create their surfaces again. The display also keeps the order of the apps: the one that was in front has 2 seconds to come back. In this time nobody gets the keys, and new surfaces stay behind it. The same happens when the display itself ends surfaces, because it [cannot show their images anymore](#without-the-gpu) or has another card. A new version of the display that comes [from the PC](04-from-the-pc.md) takes over in the same way.

The cursor stays at its place too. Each movement writes the position into a small memory file, which System also keeps, and which the next process maps. This process limits the position to its screen and tells it to the app that gets the focus. The file does not say who moved the pointer. The new display marks the restored position as input from a program until a person moves it. The user sees this:

1. **Until the next process has found the card,** the old picture stays with the old cursor.
2. **Until the app in front is back,** at most 2 seconds, the old picture stays. A cursor of the card is hidden meanwhile. One that the CPU has drawn is a part of this picture, so it stays too.
3. **With the first picture** the cursor is there again, at most two refreshes later. It is already the one of the app, because `AppSurface` sends it before the image. For an app that sends it later, it is the arrow until then, and also when no app comes back.

A machine without a screen is not a fault: the service runs, `WatchScreensAsync` gives an empty list, and a surface gets its size when a monitor is plugged in.

## The Input

The service `melody.input` (`XenoAtom.Melody.InputService`) reads all keyboards and pointers, and gives their events to the display with the contract `IInput`. It is also in the targets `headless` and `rescue`, for the power button.

- **Devices:** `melody.devices` tells which ones exist, also those that are plugged in later. The service takes each one for itself (`EVIOCGRAB`), so the text console of the kernel gets no key. It waits for the kernel and never polls. A device stays open when `melody.devices` starts again: only the kernel says that it is gone.
- **Kinds:** A relative device gives movements, a tablet and a touch screen give a place from 0 to 1, and a touch is the left button. A [touchpad](#touchpads) gives movements, like a mouse. The service does not read game controllers.
- **No key stays down:** A device that is gone releases its keys and buttons. When the kernel has dropped events (`SYN_DROPPED`), the service reads the state of the device and sends only what has changed.
- **Readers:** Each one gets all events in the same order. Movements that wait become one. When more than 1,000 events wait, the stream of this reader ends with `Exhausted`, and it can begin again. A new reader is not told which keys are down, so a key that somebody holds does not act twice. The modifiers of the next event are still right.
- **Keyboards:** They work together, so shift on one of them changes what another one types, and an app sees a key go up when nobody holds it anymore on any of them. The locks and their lights are the same on all. The text is that of a US keyboard.
- **Calls for the PC:** `TypeTextAsync` and the others are a keyboard and a pointer of their own, device 0. What somebody holds on a real keyboard does not change their text. Each call releases its keys before it ends. Only `SetKeysAsync` and `SetButtonAsync` hold them, until they are called again. The app sees `SurfaceEvent.IsFromProgram` with each of these events. If several movements arrive as one, a single movement by a program marks the whole batch. If the app falls behind and its queue drops program input, it still gets the mark. An app that asks a person for permission can ignore that input.
- **Power button and Ctrl+Alt+Del:** The first one asks System to switch the machine off, and the other one to restart it, also when nobody reads the events. If that fails, the log has the error, and the next press tries again. PID 1 gets Ctrl+Alt+Del from the kernel only while the service does not have the keyboard.
- **What is typed is a secret:** No key, text or name of a key is in the log, at no level.

### Touchpads

A touchpad tells where its fingers are. The service makes the events of a mouse of that, so the display and the apps do not know the difference:

| Fingers | Effect |
| :--- | :--- |
| One moves | The pointer moves |
| Two move | The content follows them, as on a touch screen: two fingers that go up show what is below. 5 mm are one step of a wheel |
| One touches the pad for a short time | A left click |
| Two touch it for a short time | A right click |
| The pad is pressed | The left button. With two fingers on it that are close together (40 x 30 mm), it is the right one, unless the touchpad has buttons of its own |
| One holds the pad down, and another one moves | The pointer moves with the button down |
| Three or more | Nothing |

- **The pointer never jumps:** Only the way of a finger counts, not its place. When a finger comes or goes, or when the kernel has dropped events, the way begins again where the fingers are then. After a movement, the other fingers then move nothing for 100 ms, because nobody lifts two fingers at the same moment. A way of more than 20 mm from one packet to the next is a fault of the device, and is ignored.
- **A click stays at its place:** A touch is a click when all fingers are lifted 180 ms after the last one came, and none has gone farther than 1.3 mm. Until this is decided, nothing moves. A finger that has pressed the pad has to go 1.5 mm before it moves the pointer again.
- **The same speed on each touchpad:** The kernel says how many units of an axis are a millimeter. A touchpad that does not say it counts as 69 x 50 mm. The pointer goes 10.5 pixels for each mm. Below 7 mm/s it gets slower, down to a third. Above 130 mm/s it goes farther by as much as the finger is faster, up to 4 times.
- **Palms** are ignored only when the touchpad itself recognizes them (`MT_TOOL_PALM`). It also tells how many fingers touch it (`BTN_TOOL_*`), so one that only hovers does nothing.
- **Old touchpads** that give one place for all fingers (`ABS_X`, `ABS_Y`) and only their number (`BTN_TOOL_*`) work in the same way.
- **There is no timer.** The time of each packet comes from the kernel, so an idle touchpad costs nothing. This is also why a click is sent when the finger is lifted, and why a second touch does not hold the button down.

The log names each touchpad with its size, for example `100 x 60 mm, 5 slots, the pad is the button`. The distances and times are those of libinput.[^libinput] Tests check all of this with virtual touchpads, one of them on the kernel of Melody and up to the event that an app gets. No real one was tried yet.

## What They Cost

Measured in QEMU with 1280 x 720 pixels at 75 Hz, where the display copies each image, for 10 seconds that begin 20 seconds after the kernel or later. "Before" is System when it still drew the dashboard and the demo itself.

| Process | Private memory | Processor while nothing changes |
| :--- | ---: | ---: |
| `melody.system`, before | 60 to 69 MiB | It drew all the time |
| `melody.system` | 21 to 23 MiB | 0.3 to 0.6 % |
| `melody.display` | 12 to 13 MiB | 0.1 to 0.4 % |
| `melody.input` | 9 to 10 MiB | 0 to 0.2 % |
| `melody.dashboard` | 22 to 26 MiB | 0.2 to 0.5 % |
| `melody.demo`, while it draws a cube with llvmpipe | 93 to 128 MiB | - |

- **Speed:** The demo shows 74 images in a second, each one 20 to 22 ms after it has presented it. A refresh takes 13.3 ms.
- **Start:** The first picture of an app comes 0.2 s after the display has found the card.
- **Crash:** The next process of the display shows the picture of the app 50 to 75 ms after it has found the card. The old one stays until then.

The boot tests `DisplayTests` write these figures to their output.

[^libinput]: Version 1.28 of libinput, [`src/evdev-mt-touchpad*.c`](https://gitlab.freedesktop.org/libinput/libinput/-/tree/1.28.0/src) and `src/filter-touchpad.c`. Its curve of the speed has more parts.
