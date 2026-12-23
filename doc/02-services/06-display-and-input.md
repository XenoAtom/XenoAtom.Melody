# Display and Input

An app draws images and gives them to `melody.display`, which owns the screen. `melody.input` reads the keyboards and the pointers, and the display gives their events to the app in front. Neither of both is in the image yet: System still draws the screen.

## The Display

The service `melody.display` (`XenoAtom.Melody.DisplayService`) shows the surfaces of all apps. A surface fills the screen, the newest one is in front, `Alt+Tab` brings the next one to the front, and `Alt+F4` asks the one in front to end.

### The Way of an Image

- **The display waits until an image is finished**, before it takes it: for the fence that comes with `PresentAsync`, and for those that the kernel keeps for the buffer. Until then the picture before stays. So an app that hangs stops nobody else.
- **The images of a surface are shown in their order, each for one refresh at least**, and only while it is in front. An app that draws all the time gets the speed of the screen. One that is behind another one soon has no free image, and waits.
- **Nothing happens when nothing changes.** The display has no timer and no loop that draws.

For each image it takes the first way that is possible, and the log says why when the way changes:

| Way | When | Cost |
| :--- | :--- | :--- |
| Direct | The image is in the memory of a GPU (dma-buf), covers the screen, and the card says that it can show it | None: the screen reads the memory of the app |
| Drawn | The GPU of the display can read the image | One draw by the GPU |
| Copied | The image is in shared memory | One copy by the CPU |

The setting `way=copy` of `melody.display` allows only the last one, for a machine whose graphics driver has a fault. Then the display does not load a driver at all. It also copies when the card has no pointer of its own.

### An App Is Not Trusted

- The display asks the kernel for the size and the kind of each buffer, and compares it with what the app says. It never maps shared memory of an app: a page that does not exist would be created and counted for the display.
- Each app has limits for its surfaces, its images and their memory. A surface with 1,000 events that its app does not read ends with `Exhausted`.
- An app gets keys only while it is in front, and has no other way to them. Pictures of other apps need the right `melody.display/capture`.
- Every commit brings a fence that is signaled already. The kernel then ignores fences that an app puts on its buffer afterwards.

### A Crash Is Only a Pause

System keeps a descriptor of the card, so the last picture stays on the screen. The next process takes this card, shows its own picture, and then removes the framebuffers and the buffers of the process before. The apps go on and create their surfaces again. The display also keeps the order of the apps: the one that was in front has 2 seconds to come back, and in this time nobody gets the keys.

A machine without a screen is not a fault: the service runs, `WatchScreensAsync` gives an empty list, and a surface gets its size when a monitor is plugged in.
