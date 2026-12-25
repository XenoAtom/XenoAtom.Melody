// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Contracts;

/// <summary>The screen of the machine. An app creates a surface, which fills the screen, and shows its images there. The library <c>XenoAtom.Melody.Surfaces</c> does it for an app.</summary>
[MelodyContract("melody.display", 1, Json = typeof(DisplayJson), MaxAttachments = 16)]
public interface IDisplay
{
    /// <summary>Gives the screens now, then again when a monitor is plugged in or out, or has another size.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>All screens each time. It is empty when the machine has none, and surfaces can still be created.</returns>
    [Idempotent]
    IAsyncEnumerable<ScreenInfo[]> WatchScreensAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets which images the display can show.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The formats. They can be others for the next surface: after the display has started again, or has ended a surface with <see cref="JsonRpcErrorCodes.Unavailable"/>.</returns>
    [Idempotent]
    Task<ImageFormats> GetFormatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a surface. It comes to the front with its first image. The call fails with <see cref="JsonRpcErrorCodes.Exhausted"/> when the app has too many.
    /// </summary>
    /// <param name="options">What the surface is.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The surface. It ends with its client, and its images are then free. The display can end it with <see cref="JsonRpcErrorCodes.Unavailable"/>, for example when it cannot show images of a GPU anymore. The app then
    /// creates another one, as after a crash of the display, and gets its place on the screen again.
    /// </returns>
    Task<ISurface> CreateSurfaceAsync(SurfaceOptions options, CancellationToken cancellationToken = default);

    /// <summary>Gets the surfaces of all apps.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The surfaces that have shown an image. The first one is in front.</returns>
    [RequiresPermission("capture", PermissionLevel.Sensitive)]
    [Idempotent]
    Task<SurfaceInfo[]> ListSurfacesAsync(CancellationToken cancellationToken = default);

    /// <summary>Copies one surface, or everything that is on the screen. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when there is no such surface, or no screen.</summary>
    /// <param name="surface">The <see cref="SurfaceInfo.Id"/> of the surface, also when it is behind another one, or <see langword="null"/> for the screen.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The picture. The caller disposes its descriptor.</returns>
    [RequiresPermission("capture", PermissionLevel.Sensitive)]
    [Idempotent]
    Task<CapturedImage> CaptureAsync(int? surface, CancellationToken cancellationToken = default);

    /// <summary>Waits until nothing new was shown for some time.</summary>
    /// <param name="quiet">How long nothing new must be shown.</param>
    /// <param name="timeout">How long to wait at most.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns><see langword="false"/> if it did not happen in time.</returns>
    [RequiresPermission("capture", PermissionLevel.Sensitive)]
    [Idempotent]
    [Deadline(60)]
    Task<bool> WaitUntilQuietAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>One surface. It lives as long as its connection.</summary>
[MelodyObject]
public interface ISurface : IAsyncDisposable
{
    /// <summary>
    /// Gives the display the images that the app will draw into: once, and again after <see cref="SurfaceEvent.Resized"/>. The images before are then no longer valid, and the last one stays on the
    /// screen until the next is shown. The call fails with <see cref="JsonRpcErrorCodes.InvalidParams"/> and the reason when the display cannot show one of them.
    /// </summary>
    /// <param name="images">The images. Two are enough to draw, and with three the app does not have to wait.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The number of the first image. The others have the numbers that follow. Images that are attached later get other numbers, so an event that was on its way is not taken for one of the new images.
    /// </returns>
    Task<int> AttachImagesAsync(SurfaceImage[] images, CancellationToken cancellationToken = default);

    /// <summary>
    /// Shows an image at the next refresh of the screen. The app must not draw into it until <see cref="SurfaceEvent.FreeImage"/> names it. The images are shown in the order of these calls, each one for one
    /// refresh at least, and only while the surface is in front. So an app that waits for a free image never draws faster than the screen, and does nothing while it is behind another one.
    /// </summary>
    /// <param name="image">The number of the image, from the last <see cref="AttachImagesAsync"/>. A number that no image ever had ends the surface with <see cref="JsonRpcErrorCodes.InvalidParams"/>.</param>
    /// <param name="rendered">A sync file that is signaled when the GPU has finished the image, or <see langword="null"/> if it is finished. The display shows the previous image until then.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task PresentAsync(int image, OwnedFd? rendered, CancellationToken cancellationToken = default);

    /// <summary>
    /// Chooses one of the cursors of the system for the surface, or hides the cursor. The screen shows the cursor of the surface that has the focus. A new surface has the arrow.
    /// </summary>
    /// <param name="shape">
    /// The name of a <see cref="CursorShape"/>, such as <c>Hand</c>. It is a text, because an app can be newer than the display: a name that the display does not know is the arrow.
    /// </param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task SetCursorAsync(string shape, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the surface a cursor that the app has drawn, instead of one of the system. The screen shows at most one new cursor for each refresh, so only the last one counts.
    /// </summary>
    /// <param name="image">The cursor. One in which <see cref="CursorImage.FindFault"/> finds something ends the surface with <see cref="JsonRpcErrorCodes.InvalidParams"/> and the reason.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task SetCursorImageAsync(CursorImage image, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives what happens to the surface, in the right order. The first events tell its size, or later when the machine gets a screen, and whether it has the focus. There is one reader. The display ends the surface with
    /// <see cref="JsonRpcErrorCodes.Exhausted"/> when 1,000 events wait for it.
    /// </summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The events.</returns>
    IAsyncEnumerable<SurfaceEvent> ReadEventsAsync(CancellationToken cancellationToken = default);
}

/// <summary>A screen.</summary>
/// <param name="Name">The name of its connector, such as <c>HDMI-A-1</c>.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="RefreshRate">How many images it shows in a second.</param>
public sealed record ScreenInfo(string Name, int Width, int Height, double RefreshRate);

/// <summary>What a new surface is.</summary>
/// <param name="Title">The title, for people. It is cut after 200 characters.</param>
public sealed record SurfaceOptions(string Title);

/// <summary>A surface that is on the screen or behind another one.</summary>
/// <param name="Id">Its number. No other surface gets it before the display starts again.</param>
/// <param name="App">The id of the app.</param>
/// <param name="Title">Its title.</param>
/// <param name="Width">The width of its image in pixels.</param>
/// <param name="Height">The height of its image in pixels.</param>
/// <param name="HasFocus">Whether the screen shows it, so that it gets the keys. Another surface can be in front already while its picture is still on the way.</param>
/// <param name="ShownImages">How many of its images the screen has shown.</param>
/// <param name="LastShown">When the screen began to show the last of these images, as <see cref="ShownImage.Time"/>. With <paramref name="ShownImages"/>, two calls tell how fast the app draws.</param>
/// <param name="Way">How its picture comes to the screen, and why not in a better way, such as <c>Copied. The image is in shared memory.</c> The text is for people.</param>
public sealed record SurfaceInfo(int Id, string App, string Title, int Width, int Height, bool HasFocus,
    long ShownImages = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TimeSpan? LastShown = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Way = null);

/// <summary>Which images the display can show.</summary>
/// <param name="RenderNode">The numbers of the file of the GPU that the display uses, such as <c>226:128</c>, or <see langword="null"/> without a GPU. The image of another GPU is slower, or not possible.</param>
/// <param name="DmaBuf">What a buffer of a GPU can have. It is empty when the display only copies.</param>
/// <param name="SharedMemory">The formats of images in a memory file, whose lines follow each other.</param>
public sealed record ImageFormats(string? RenderNode, FormatModifiers[] DmaBuf, uint[] SharedMemory);

/// <summary>The layouts that images of one format can have.</summary>
/// <param name="Format">The format, a <c>DRM_FORMAT</c> number such as the one of <c>XR24</c>.</param>
/// <param name="Direct">The layouts, <c>DRM_FORMAT_MOD</c> numbers, that the screen can read itself, when the image has the size of the screen. They cost nothing.</param>
/// <param name="Composed">The layouts that the GPU of the display can draw.</param>
public sealed record FormatModifiers(uint Format, ulong[] Direct, ulong[] Composed);

/// <summary>An image of an app.</summary>
/// <param name="Memory">Where its pixels are.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Format">The format, a <c>DRM_FORMAT</c> number.</param>
/// <param name="Modifier">The layout, a <c>DRM_FORMAT_MOD</c> number. It is 0 for lines that follow each other, which shared memory always has.</param>
/// <param name="Planes">The parts of the image, at most four. Shared memory has one.</param>
public sealed record SurfaceImage(ImageMemory Memory, int Width, int Height, uint Format, ulong Modifier, ImagePlane[] Planes);

/// <summary>A part of an image.</summary>
/// <param name="Buffer">The memory: a dma-buf, or a memory file that is sealed so that nobody can make it smaller.</param>
/// <param name="Offset">Where the part begins, in bytes.</param>
/// <param name="Stride">The bytes from one line to the next.</param>
public sealed record ImagePlane(OwnedFd Buffer, uint Offset, uint Stride);

/// <summary>Where the pixels of an image are.</summary>
public enum ImageMemory
{
    /// <summary>In a buffer of a GPU.</summary>
    DmaBuf = 0,

    /// <summary>In a memory file, which the display copies.</summary>
    SharedMemory = 1,
}

/// <summary>A picture of a surface or of the screen.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Stride">The bytes from one line to the next.</param>
/// <param name="Format">The format, a <c>DRM_FORMAT</c> number: always <c>XR24</c>, which is blue, green, red and an unused byte.</param>
/// <param name="Pixels">A sealed memory file with the lines.</param>
public sealed record CapturedImage(int Width, int Height, int Stride, uint Format, OwnedFd Pixels);

/// <summary>
/// What happened to a surface: one member is set besides <paramref name="IsFromProgram"/>, and the others are not sent. Without one, it is an event of a newer display, which the app ignores.
/// </summary>
/// <param name="Resized">The surface has this size now. The app attaches images of this size.</param>
/// <param name="Shown">An image is on the screen.</param>
/// <param name="FreeImage">The number of an image into which the app can draw again.</param>
/// <param name="HasFocus">Whether the keys go to this surface from now on. It gets them when the screen shows it. Without the focus, all keys that were down count as released.</param>
/// <param name="CloseRequested">The user wants the app to end.</param>
/// <param name="Key">A key went down or up, or repeats.</param>
/// <param name="Pointer">The pointer is at this position, in pixels of the surface: it has moved, or the surface has just got the keys.</param>
/// <param name="Button">A button of the pointer went down or up.</param>
/// <param name="Scroll">A wheel has turned.</param>
/// <param name="IsFromProgram">Whether a program has made the key, the position, the click or the turn with <see cref="IInput"/>, for example for a PC, and not a person at a device. An app in which a person
/// allows something does not count it. One movement by a program marks a whole batch. A position restored after a restart has this mark too, because its origin is unknown.</param>
public sealed record SurfaceEvent(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SurfaceSize? Resized = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ShownImage? Shown = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FreeImage = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasFocus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CloseRequested = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KeyEvent? Key = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PointerEvent? Pointer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ButtonEvent? Button = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScrollEvent? Scroll = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsFromProgram = false);

/// <summary>The size of a surface.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
public sealed record SurfaceSize(int Width, int Height);

/// <summary>An image that is on the screen.</summary>
/// <param name="Image">The number of the image.</param>
/// <param name="Time">When the screen began to show it, since the start of the kernel (<c>CLOCK_MONOTONIC</c>).</param>
/// <param name="RefreshTime">The time from one refresh of the screen to the next.</param>
public sealed record ShownImage(int Image, TimeSpan Time, TimeSpan RefreshTime);

/// <summary>The types of <see cref="IDisplay"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ScreenInfo[]))]
[JsonSerializable(typeof(ImageFormats))]
[JsonSerializable(typeof(SurfaceOptions))]
[JsonSerializable(typeof(SurfaceInfo[]))]
[JsonSerializable(typeof(SurfaceImage[]))]
[JsonSerializable(typeof(CapturedImage))]
[JsonSerializable(typeof(CursorImage))]
[JsonSerializable(typeof(SurfaceEvent))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int?))]
public sealed partial class DisplayJson : JsonSerializerContext;
