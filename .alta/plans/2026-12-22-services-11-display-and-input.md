---
title: "Services 11: display and input leave System"
status: in-progress
created: 2026-12-22
summary: The screen, the keyboard and the pointer become services. The dashboard and the demo become normal apps that show images of their GPU without a copy. System draws nothing, and a crash of the display is only a short pause.
---

# Services 11: display and input leave System

System draws the screen, reads the keyboard, starts one demo app and copies its pixels, all in one class of about 1,500 lines whose loop runs 30 times per second. A fault in a graphics driver ends the whole system. After this plan `melody.display` and `melody.input` are services, the dashboard and the demo are apps like any other, and System only manages services.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs [plan 6](2026-12-22-services-06-pid1-final-size.md) and [plan 7](2026-12-22-services-07-network-and-time.md). Step 9 needs [plan 8](2026-12-22-services-08-access-from-the-pc.md).

```mermaid
flowchart LR
    KB["Keyboard, mouse"] --> IN["melody.input"]
    PC["PC, over melody.devlink"] -->|"type, move, click"| IN
    IN -->|"all events"| D["melody.display"]
    D -->|"events of the surface in front"| A["Demo"]
    D -->|"nothing, it is behind"| B["Dashboard"]
    A -->|"images and fences"| D
    B -->|"images"| D
    D --> S["Screen"]
    D -->|"screenshot"| PC
    IN -->|"power button"| SYS["System"]
```

There is no window manager yet. A surface fills the screen, the last one created is in front, `Alt+Tab` brings the next one to the front, and `Alt+F4` asks the one in front to end.

## What changes

### Two contracts

```csharp
[MelodyContract("melody.display", 1, Json = typeof(DisplayJson), MaxAttachments = 16)]
public interface IDisplay
{
    [Idempotent] IAsyncEnumerable<ScreenInfo[]> WatchScreensAsync(CancellationToken cancellationToken = default);
    [Idempotent] Task<ImageFormats> GetFormatsAsync(CancellationToken cancellationToken = default);
    Task<ISurface> CreateSurfaceAsync(SurfaceOptions options, CancellationToken cancellationToken = default);

    /// <summary>The surfaces of all apps, the one in front first. Their numbers are for <see cref="CaptureAsync"/>.</summary>
    [RequiresPermission("capture", PermissionLevel.Sensitive), Idempotent]
    Task<SurfaceInfo[]> ListSurfacesAsync(CancellationToken cancellationToken = default);

    /// <summary>One surface, or everything that is on the screen.</summary>
    [RequiresPermission("capture", PermissionLevel.Sensitive), Idempotent]
    Task<CapturedImage> CaptureAsync(int? surface, CancellationToken cancellationToken = default);

    /// <summary>Waits until nothing new was shown for this long. False: that did not happen in time.</summary>
    [RequiresPermission("capture", PermissionLevel.Sensitive), Idempotent, Deadline(60)]
    Task<bool> WaitUntilQuietAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>One surface. It lives as long as its connection.</summary>
[MelodyObject]
public interface ISurface : IAsyncDisposable
{
    /// <summary>Once, and again after <see cref="SurfaceEvent.Resized"/>.</summary>
    /// <returns>The number of the first image. No image gets the number of an earlier one, so a late event is not taken for a new image.</returns>
    Task<int> AttachImagesAsync(SurfaceImage[] images, CancellationToken cancellationToken = default);

    /// <summary>Each frame. The fence says when the GPU has finished the image. Null: it is finished.</summary>
    [OneWay] Task PresentAsync(int image, OwnedFd? rendered, CancellationToken cancellationToken = default);

    IAsyncEnumerable<SurfaceEvent> ReadEventsAsync(CancellationToken cancellationToken = default);
}

public sealed record ScreenInfo(string Name, int Width, int Height, double RefreshRate);
public sealed record SurfaceOptions(string Title);
public sealed record SurfaceInfo(int Id, string App, string Title, int Width, int Height, bool HasFocus,
    long ShownImages = 0, TimeSpan? LastShown = null, string? Way = null);   // For what the old command "inspect" said: how fast an app draws, and why it is slow. "Copied. The image is in shared memory."
public sealed record ImageFormats(string? RenderNode, FormatModifiers[] DmaBuf, uint[] SharedMemory);   // RenderNode: "226:128"
public sealed record FormatModifiers(uint Format, ulong[] Direct, ulong[] Composed);
public sealed record SurfaceImage(ImageMemory Memory, int Width, int Height, uint Format, ulong Modifier, ImagePlane[] Planes);
public sealed record ImagePlane(OwnedFd Buffer, uint Offset, uint Stride);
public enum ImageMemory { DmaBuf, SharedMemory }
public sealed record CapturedImage(int Width, int Height, int Stride, uint Format, OwnedFd Pixels);     // A sealed memfd
```

```csharp
/// <summary>What happened: one member is set, and the others are not sent. Without one, it is an event of a newer display, which the app ignores.</summary>
public sealed record SurfaceEvent(SurfaceSize? Resized = null, ShownImage? Shown = null, int? FreeImage = null, bool? HasFocus = null, bool? CloseRequested = null,
    KeyEvent? Key = null, PointerEvent? Pointer = null, ButtonEvent? Button = null, ScrollEvent? Scroll = null);

public sealed record SurfaceSize(int Width, int Height);
public sealed record ShownImage(int Image, TimeSpan Time, TimeSpan RefreshTime);

// These four are in InputEvent too, beside the number of the device. It also has PointerMovement? Moved: only the display knows where a mouse has moved the pointer to.
public sealed record KeyEvent(string Key, int Code, bool IsDown, bool IsRepeat, KeyModifiers Modifiers, string? Text);
public sealed record PointerEvent(double X, double Y);
public sealed record ButtonEvent(PointerButton Button, bool IsDown);
public sealed record ScrollEvent(double X, double Y);
```

A new kind of event is a new member, so an app that was compiled before goes on working. With a derived type for each kind, its stream would end with an error ([rule 3](2026-12-22-services-00-overview.md#3-every-method-of-a-contract-is-async-and-runtime-async-is-on)).

```csharp
[MelodyContract("melody.input", 1, Json = typeof(InputJson))]
public interface IInput
{
    [Idempotent] Task<InputDevice[]> ListDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>All events of all devices. Only the display gets this.</summary>
    [RequiresPermission("read", PermissionLevel.Restricted)]
    IAsyncEnumerable<InputEvent> ReadEventsAsync(CancellationToken cancellationToken = default);

    // As if somebody sat at the machine. The coordinates go from 0 to 1.
    [RequiresPermission("inject", PermissionLevel.Development)] Task TypeTextAsync(string text, CancellationToken cancellationToken = default);
    [RequiresPermission("inject", PermissionLevel.Development)] Task PressKeysAsync(string keys, CancellationToken cancellationToken = default);   // "Ctrl+Shift+T"
    [RequiresPermission("inject", PermissionLevel.Development)] Task MovePointerAsync(double x, double y, CancellationToken cancellationToken = default);
    [RequiresPermission("inject", PermissionLevel.Development)] Task ClickAsync(PointerButton button, CancellationToken cancellationToken = default);
    [RequiresPermission("inject", PermissionLevel.Development)] Task ScrollAsync(double x, double y, CancellationToken cancellationToken = default);
}
```

**An app never talks to `melody.input`.** It gets its events from its surface, in one stream and in the right order, and only while it is in front. No app can listen to the password that is typed in another one.

### A surface has a connection of its own

`CreateSurfaceAsync` returns an object. This is what version 1.1.0 of `XenoAtom.JsonRpc` adds:

```csharp
public class JsonRpcObjectAttribute : Attribute;                                   // [MelodyObject] derives from it

public sealed class JsonRpcOptions                                                 // Three new members
{
    public Func<(IJsonRpcTransport Own, IDisposable ForPeer)>? CreateObjectPair;   // Melody: a socket pair, ForPeer is an OwnedFd
    public Func<IDisposable, IJsonRpcTransport>? OpenObject;                       // On any thread, and it must not wait
    public int MaxObjects;                                                         // 64 at the same time. One more is Exhausted.
}
```

1. The provider returns an instance of the interface. The generated code creates a pair, serves the instance on its own end, and sends the other end as an attachment. The answer is `{"result":{"$object":0}}`, with the index of the attachment, so the contract needs a `MaxAttachments` of at least 1.
2. The client gets a generated client on that end. Its `DisposeAsync` closes the connection. It never moves to another connection.
3. **When the connection ends, for whatever reason, `DisposeAsync` of the instance is called, once**, after its open calls have ended. So the images of an app that crashes are freed. It also ends with the connection that created it.
4. The object has the caller, the limits and the loop of the connection that created it.
5. The service ends a surface in one of its methods, with `JsonRpcConnection.Current!.CloseAsync(reason)`. The app then gets this reason.
6. Only `Task<T>` and `ValueTask<T>` can return an object. Everything else is the error `JRPC011`. Over a transport without `CreateObjectPair`, such as the WebSocket of the PC, the call fails with `-32601`.

In Melody, `ServicePlatform.CreateObjectPair` makes the pair and `ServicePlatform.OpenObject` opens it. `TestMachine` uses the same two functions, whose descriptors are only numbers there, so a crash in a test ends the objects too. The analyzers `MEL001` to `MEL008` check an interface with `[MelodyObject]` like a contract, and the SDK finds the permissions of its methods.

### The way of a frame

```mermaid
sequenceDiagram
    participant A as App
    participant D as melody.display
    participant K as Kernel, screen
    A->>D: createSurface("Demo")
    D-->>A: resized(1280, 800)
    A->>D: attachImages(3 images), once
    A->>A: the GPU starts to draw image 1
    A->>D: present(1, fence)
    Note over D: the fence is signaled
    D->>K: show image 1 at the next refresh
    K-->>D: shown
    D-->>A: shown(1), imageFree(0)
```

- **The display waits for the fence itself**, with `context.Loop.Watch`, before it takes the image. It also waits for the fences that the kernel keeps for the buffer, because an app does not have to mention them. Until then the old image stays. If it gave an unfinished fence to the kernel, an app that hangs would stop the screen for everybody.
- **The images of a surface are shown in their order, each for one refresh at least**, and only while it is in front. So an app that draws all the time gets the speed of the screen, and one that is behind another one soon has no free image and waits.
- **An image is free when nobody reads it any more:** after the next image is on the screen, and after the GPU of the display has finished with it.
- An app that does not read its events loses no important one. Pointer movements are merged. After 1,000 events that wait, its surface is closed with `Exhausted`.
- **Nothing happens when nothing changes.** There is no loop that draws 30 times per second any more.

### Three ways to the screen

For each frame, `FramePlanner` chooses the first way that is possible. It is a function without Linux calls: screen, plane, surfaces → way and reason. The reason is in the log each time the way changes.

| Way | When | Cost |
| :--- | :--- | :--- |
| **1. Direct** | The image is a dma-buf that covers the screen, the plane has its format and modifier, and a commit with `TEST_ONLY` succeeds | None. The screen reads the memory of the app. |
| **2. Drawn** | It is a dma-buf that the GPU of the display can read | One draw by the GPU |
| **3. Copied** | It is shared memory | One copy by the CPU, 1280 × 800 is 4 MB |

`GetFormatsAsync` tells the app which modifiers are good for way 1 (`Direct`) and for way 2 (`Composed`). An image that no way can show is refused by `AttachImagesAsync`.

> [!NOTE]
> **All three ways can be tested in QEMU, without a GPU.** This was tried on Melody's kernel with the image of today. The module `vgem` creates real dma-bufs and fences, and `vkms` is a virtual screen that can be read back. One process drew with Vulkan (llvmpipe) into a dma-buf of `vgem` and sent it with a fence to another process. That one showed it on `vkms` directly. The screen changed only after the fence, and all 786,432 pixels read back were right.
>
> On the visible screen of QEMU, `virtio-gpu` refuses dma-bufs of other devices when the host is Windows. There, way 3 is used.

| Class, in `XenoAtom.Melody.Graphics` | Does |
| :--- | :--- |
| `SurfaceStack` | Order, focus, `Alt+Tab`. A surface counts only after its first image, so there is no black moment. After a crash of the display, each app gets its place again, and until the one in front is back, nobody gets the keys. |
| `SurfaceTable`, `SurfaceImages` | The images of each app and the order in which they are shown, with checks and limits. They replace `ClientSurfaceValidator` and `CompositorSurfaceTable`. |
| `ScreenCard` | The open card. Imports a dma-buf (`DrmIoctl.ImportPrimeFd`) and makes a framebuffer of it, with modifiers. **The kernel gives the same handle for the same buffer twice**, so it counts the users of each handle. |
| `ScreenCard.TryAddFramebuffer`, `GpuComposer`, `CpuComposer` | The three ways. The CPU reads a memory file with `pread` and never maps it: a page that does not exist would be created and counted for the display. |
| `CardScreen` | A monitor with its mode and its plane, in place of `KmsOutput`. Every commit brings a fence that is signaled already, because the kernel then ignores the fences that an app can put on its buffer at any time. The pointer becomes the cursor of the graphics chip (`drmModeSetCursor`, `drmModeMoveCursor`), so moving the mouse costs no frame. |

`GpuComposer` uses **`XenoAtom.Graphics`** instead of Vulkan code of its own. It imports the image of an app with `ImportTexture` (`FromDmaBuf`, or `FromLinearDmaBuf` when the device has no modifiers, like llvmpipe). It draws into a buffer of the screen: an exportable texture with a modifier of the plane, or on a device that cannot export, a dumb buffer of the card that is exported with `ExportPrimeFd` and imported as a linear texture. It is loaded at its first use only.

This replaces `GbmVulkanSwapchain`, `LavapipeDrmSwapchain`, `VulkanContext`, `VulkanQualification`, `VulkanImageSynchronization`, `DmaBufSurfaceImporter`, `DisplaySwapchainFactory` and `DisplayMetrics`: 3,773 lines.

### A crash of the display is only a pause

The kernel shows a framebuffer as long as one copy of the descriptor of the card is open. So `melody.display` gives a copy to System (`KeepAsync("card")`, plan 4). This was tried as user 909: the process was killed, and the picture stayed on the screen. The next process got the descriptor, was still the master of the card, and showed its own picture 29 ms later.

The new instance then removes what the old one left: the framebuffers that `drmModeGetResources` lists, and the buffer handles, which are small numbers (`DRM_IOCTL_GEM_CLOSE` for 1 to 4096, except its own).

The apps create their surfaces again (see `AppSurface`). The same happens when a new version of the display is deployed from the PC.

### Apps

An app is a normal program with its own `Main`. System starts it like a service, in the same sandbox and with the same two control contracts. This is the whole demo, except for the cube:

```csharp
[assembly: MelodyApp("melody.demo")]
[assembly: UseDevice("gpu", ReadWrite = true)]

await using MelodyClient melody = await MelodyClient.ConnectAsync();
await using AppSurface surface = await AppSurface.CreateAsync(melody, new SurfaceOptions("Demo"));
using GraphicsDevice device = AppGraphics.CreateDevice(surface);
using var swapchain = new MelodySwapchain(device, surface);
using var cube = new Cube(device);

while (!melody.Stopping.IsCancellationRequested)
{
    cube.Draw(swapchain);   // Waits for a free image, draws, presents
}
```

| | Service | App |
| :--- | :--- | :--- |
| Declared by | `[MelodyService]` on a class | `[assembly: MelodyApp("id")]`, and the other attributes on the assembly, except `SetsCondition` |
| Contracts that it uses | Its constructor | Each `Open<T>()` in its code. The task of the SDK reads them from the assembly (`MethodSpec`). |
| Project | `<OutputType>MelodyService</OutputType>` | `<OutputType>MelodyApp</OutputType>` |
| `service.json` | `"provides": […]` | `"kind": "app"`, provides nothing |
| Ready | When `StartAsync` has returned | When it calls `ConnectAsync()` |
| Ends by itself | A failure | Normal with exit code 0: `Stopped` |
| Crashes | Starts again | Starts again only if it is part of the target. Otherwise `Stopped`, with the reason. |

`ConnectAsync()` takes descriptor 3, answers System from a thread of its own, and cancels `melody.Stopping` when System wants the app to end. The exception of this token may leave `Main`. In a test, `TestMachine.ConnectAppAsync()` returns the same client, also on a machine without a service: `TestMachine.StartAsync(provide: …)`.

**`XenoAtom.Melody.Surfaces`** is the library that apps use:

| Class | For |
| :--- | :--- |
| `AppSurface` | The surface, its size and its events. When the display has restarted, it creates the surface again and attaches the same images. The app only sees `Resized`. |
| `PixelSwapchain` | Apps that draw with the CPU. Three images in sealed memory files: `BeginAsync()` gives the pixels of a free one, `Present()` shows it. |
| `MelodySwapchain` | Apps that draw with the GPU. A `Swapchain` of `XenoAtom.Graphics`, written like the sample "Share the images with a compositor" of its documentation. |

`MelodySwapchain` chooses the memory: a dma-buf with a modifier from `Direct`, then one from `Composed`, else shared memory. For a software GPU it creates a `VkImage` on a memory file (`VK_EXT_external_memory_host`) and gives it to `WrapTexture`. So the "GPU" draws straight into the shared memory (tried: 1024 × 768, with seals). `AppGraphics.CreateDevice` chooses the adapter of `ImageFormats.RenderNode` and turns on the extensions.

**The two apps of the image:**

- **`melody.dashboard`** (`XenoAtom.Melody.Dashboard`) shows the services and their state, the last messages, the address and the time, each from its contract. `DiagnosticSurfaceCanvas`, `DiagnosticDashboardState` and `BitmapFont8x8` move there. A button starts the demo with `IServices.StartAsync("melody.demo")`.
- **`melody.demo`** (`XenoAtom.Melody.DemoApp`) shows the cube, and ends with `Escape`.

### Input

`InputManager`, `EvdevReader` and `UsKeyMap` move from `XenoAtom.Melody/Input` to `XenoAtom.Melody.InputService`.

- `IDevices.WatchAsync("input")` of plan 6 says when a keyboard is plugged in. The loop reads each device when it has events, instead of 30 times per second.
- **The service takes each keyboard for itself** (`Evdev.Grab`, which needs `input:write`). Otherwise the text console of the kernel gets each key too. On a PC whose console is the screen, the rescue console would later read what somebody has typed in an app, and take it for commands.
- Text and keys from the PC enter the same stream as those of a real keyboard. From there on, nothing knows the difference.
- When `melody.input` starts again, `melody.display` releases all keys that are down, and reads the events again.
- `KEY_POWER` calls `IServices.PowerOffAsync`. This is why the service also runs in the targets `headless` and `rescue`.

### What the image declares

```xml
<MelodyService Include="../XenoAtom.Melody.DisplayService/XenoAtom.Melody.DisplayService.csproj" />
<MelodyService Include="../XenoAtom.Melody.InputService/XenoAtom.Melody.InputService.csproj" />
<MelodyApp Include="../XenoAtom.Melody.Dashboard/XenoAtom.Melody.Dashboard.csproj" />
<MelodyApp Include="../XenoAtom.Melody.DemoApp/XenoAtom.Melody.DemoApp.csproj" />
```

```csharp
[assembly: Target("headless", "melody.input")]
[assembly: Target("rescue", "melody.input")]
[assembly: Target("desktop", "melody.display", "melody.dashboard", Required = ["melody.display", "melody.input"])]

[assembly: Grant("melody.display", Uid = 909, Devices = ["display:write"], Contracts = ["melody.input/read", "melody.devices"], MemoryMiB = 512)]
[assembly: Grant("melody.input", Uid = 910, Devices = ["input:write"], Contracts = ["melody.services/power", "melody.devices"], MemoryMiB = 64)]
[assembly: Grant("melody.dashboard", Uid = 911, MemoryMiB = 128,
    Contracts = ["melody.display", "melody.services/control", "melody.log/read", "melody.network", "melody.time"])]
[assembly: Grant("melody.demo", Uid = 912, Devices = ["gpu:write"], Contracts = ["melody.display"], MemoryMiB = 512)]
```

- Both services wait for `devices.ready`, so the display starts with the real driver and not with the one of the firmware.
- **A machine without a screen is not a fault.** `melody.display` is then `Ready` with an empty list of screens, and shows the surfaces when a monitor is plugged in (`IDevices.WatchAsync("drm")`).
- `ready <generation>`, the message to PID 1, no longer waits for a first frame. `Required` replaces it.

### What disappears

| Gone | Lines | Replaced by |
| :--- | ---: | :--- |
| `MelodySystemHost`, `SystemJsonContext` | 1,613 | This plan |
| `DemoAppLauncher`, `DemoAppIpcCodec`, `DemoAppProtocol`, `DemoAppClient` | 1,843 | `ServiceManager`, `ISurface` |
| `ReadinessSignaler` and the pipe on descriptor 3 | 240 | The control connection |
| `DefaultPolicyFactory`, `PolicyCatalog`, `CapabilityBroker`, `ComponentManifest`, `MelodyAppManifest`, the folder `/melody/apps` | | `policy.json`, `service.json` |
| The Vulkan code of `XenoAtom.Melody.Graphics`, and with it GBM and the OpenGL drivers in the image | 3,773 | `XenoAtom.Graphics` |
| `XenoAtom.Melody/Input` | 1,047 | `melody.input` |

- `XenoAtom.Melody.Graphics` leaves the shared framework. Only the display service brings it.
- The checks that the demo app makes of its own sandbox are covered by `A_service_gets_only_what_was_granted` (plan 5).
- `DotNetSelfTestService` compiles a small program on the machine. It becomes `TestSdkAsync()`, a new method of `ISelfHost` (plan 8), which exists only with `melody.mode=selfhost`. Until plan 8 is in `main`, it stays in System.
- Reading what Landlock refused (`LandlockDenialLog`) stays in System, as a watch of the manager's loop.

### From the PC

- `melody.devlink` gets the address `GET /screen.png?surface=<n>&quiet=<ms>`. It calls `WaitUntilQuietAsync` and `CaptureAsync`, and writes the PNG, one picture at a time. The writer comes from `PpmToPngConverter` of `XenoAtom.Qmp`. A screen that is not quiet after 10 s is taken anyway, with the header `Melody-Quiet: false`.
- New commands: `melody screenshot [file]`, `melody type <text>`, `melody press <keys>`, `melody click <x> <y>`.
- The MCP tools `screen_capture`, `screen_key`, `screen_type` and `screen_pointer` use the machine itself. They take QMP only when the machine does not answer, for example during a boot or after a kernel panic, and say so in the answer (`whyQemu`). On a real machine there is no QMP.
- An agent can hold a key or a button (`down`, `up`, `drag`), so `IInput` gets `SetKeysAsync` and `SetButtonAsync`.

## Steps

- [x] 1. **Objects.** `XenoAtom.JsonRpc` 1.1.0. Here: `MelodyObjectAttribute`, both functions in `ServicePlatform` and in `TestMachine`, the analyzers, the permissions in the SDK.
- [x] 2. **Contracts and apps.** `Display/IDisplay.cs` and `Input/IInput.cs` in `XenoAtom.Melody.Contracts`. `MelodyAppAttribute`, the other attributes also on an assembly, `MelodyClient.ConnectAsync`, `TestMachine.ConnectAppAsync`. In the SDK and the builder: `MelodyApp`, `"kind": "app"`, contracts from `MethodSpec`. In `ServiceManager`: how an app ends.
- [x] 3. **Order and choice:** `SurfaceStack`, `SurfaceTable`, `FramePlanner`, without Linux calls.
- [x] 4. **The three ways:** `ScreenCard`, `CardScreen`, `CpuComposer`, `GpuComposer`, the cursor. The Linux tests get `vgem`, `vkms` and the graphics libraries of the image. The old Vulkan code goes in step 8, because System draws with it until then.
- [x] 5. **`melody.display`** with `KeepAsync`, `CaptureAsync` and `WaitUntilQuietAsync`.
- [x] 6. **`melody.input`** with hot-plug, the power button and the calls for the PC.
- [x] 7. **`XenoAtom.Melody.Surfaces`**, then `melody.dashboard` (`XenoAtom.Melody.Dashboard`) and `melody.demo` (`XenoAtom.Melody.DemoApp`). `PixelSwapchain.Present()` does not wait, so it is no `PresentAsync()`.
- [x] 8. **System without a screen.** Change the targets, delete everything in the table above, and `test.probe` gets `ShowAsync(color)`, `HideAsync()` and `GetEventsAsync()`.
- [x] 9. **From the PC** (after plan 8): the address, the commands, the MCP tools.
- [x] 10. **Documents.** New: `doc/02-services/06-display-and-input.md`, with "how to write an app". Rewritten: `doc/01-design/05-graphics-and-runtime.md`. Changed: `01-architecture.md` (processes, projects), `04-capabilities-and-security.md` (who gets input, capture), `06-build-qemu-and-mcp.md`, `07-open-questions.md`, `readme.md` with a new picture.

## How it is verified

**On Windows:** every row of the three ways with its reason, the order and the focus, the checks of images (size, stride, format, quota) with the cases that the tests of `ClientSurfaceValidator` had. `AppSurface` and `PixelSwapchain` against a display that a test plays: a slow one, one that restarts, one that refuses. The drawing of the dashboard and of the cube, as today.

**On Melody's kernel**, with `vgem` and `vkms`, reading the screen back through its writeback connector:

| Test | What it must see |
| :--- | :--- |
| `Each_way_shows_the_image` | The same picture by way 1, 2 and 3, each pixel compared |
| `An_unfinished_image_is_not_shown` | A fence of `vgem` is signaled after 300 ms. The old image stays until then, and another surface can still be shown. |
| `Bad_images_are_refused` | A buffer that is too small, a wrong stride, a memory file without seals, a descriptor that is no fence |
| `Nothing_leaks` | 1,000 surfaces: the open descriptors and the memory are the same before and after |

**In QEMU:**

| Test | What it must see |
| :--- | :--- |
| `The_dashboard_is_an_app` | `melody.display`, `melody.input` and `melody.dashboard` are `Ready`. The screenshot of QMP equals the one of `CaptureAsync`. |
| `An_app_draws_with_Vulkan_and_is_not_started_again` | Two captures differ. Prints the frames per second and the time from `PresentAsync` to `Shown`. Exit code 0 → `Stopped`. A crash of the demo → `Stopped` with the signal. A crash of the dashboard → it is back. |
| `Only_the_surface_in_front_gets_the_keys` | Keys from QMP and from `TypeTextAsync`, with `Alt+Tab` between them |
| `A_crash_of_the_display_is_only_a_pause` | The display is killed four times in a row, so that its next start waits 800 ms. In this time QMP still shows the old picture. Then the demo goes on, with the same process id. |
| `A_machine_without_a_screen_is_fine` | `VmOptions` without a graphics card: the boot is confirmed |
| `The_PC_sees_and_types` (step 9) | `melody screenshot`, `melody type`, and the same over MCP |

- [x] All tests pass, with those of the earlier plans. `The_power_button_ends_everything` now goes through `melody.input`, also in `headless`.
- [x] `melody.display` uses less than 1 % of one CPU while nothing changes on the screen.
- [x] System no longer loads Vulkan or `libdrm`. Its memory before and after, and that of the new processes, are in the document.
- [x] `src/XenoAtom.Melody.System` references neither `XenoAtom.Melody.Graphics` nor any `XenoAtom.Interop` package of graphics.

## Parts for sub-sessions

After the steps 1 and 2:

| Part | Steps | Files |
| :--- | :---: | :--- |
| Display | 3, 4, 5 | `XenoAtom.Melody.Graphics`, `XenoAtom.Melody.DisplayService`, their tests, `LinuxTestImage` |
| Input | 6 | `XenoAtom.Melody.InputService`, `XenoAtom.Melody/Input` |
| Apps | 7 | `XenoAtom.Melody.Surfaces`, `XenoAtom.Melody.Dashboard`, `XenoAtom.Melody.DemoApp` |

The apps are written against `TestMachine` until the display exists. The steps 8 to 10 stay with the owner of the plan.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Who gives the events to an app | The display | It knows who is in front. One stream keeps the order of "resized", "key" and "shown". |
| Who waits for the fence | The display, before it takes the image | An app that hangs cannot stop the screen |
| Vulkan | `XenoAtom.Graphics` | It has shared images, modifiers and fences already, with tests |
| Two kinds of image memory | dma-buf and memory files | A machine without a GPU, such as QEMU here, works in the same way, only with one copy |
| Dashboard | An app without special rights, except `control` | It proves that an app has all it needs |
| Windows | None yet | A desktop has its own plan later. `SurfaceStack` is the class that it will replace. |

## Risks

- **Images in the tiled layouts of a real GPU, and drivers other than llvmpipe, cannot be tested in QEMU on this PC.** Plan 13 proves them. The setting `way=copy` of `melody.display` forces way 3 when a driver has a fault.
- **`vkms` is kinder than real hardware.** A real plane refuses more. The `TEST_ONLY` commit decides, and way 2 is always there.
- **The step that empties System is large.** It comes after both services and both apps run, and only deletes.

## Out of scope

- Windows, decorations, several monitors with different content, scaling, touch, layouts other than the US keyboard.
- One shared timeline instead of one fence for each frame (`linux-drm-syncobj`), HDR, variable refresh rate.
- Sound.
