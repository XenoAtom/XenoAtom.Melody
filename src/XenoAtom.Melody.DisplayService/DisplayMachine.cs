// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.DisplayService;

/// <summary>What the service needs of the machine. The tests of the service have another one, without cards and descriptors.</summary>
internal abstract class DisplayMachine
{
    /// <summary>Asks the kernel about the memory of an image, for <see cref="SurfaceTable"/>.</summary>
    internal abstract BufferInfo Inspect(OwnedFd buffer, ImageMemory memory);

    /// <summary>Waits until an image is finished.</summary>
    /// <param name="image">The image.</param>
    /// <param name="rendered">The fence that the app has sent. The caller disposes it.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="InvalidOperationException">The descriptor is no fence.</exception>
    internal abstract ValueTask WaitUntilFinishedAsync(AppImage image, OwnedFd? rendered, CancellationToken cancellationToken);

    /// <summary>Finds the card with a monitor. It does not hold the loop, and <see cref="DisplayCard.Screen"/> does not change before <see cref="DisplayCard.UpdateScreen"/>.</summary>
    /// <param name="current">The card of now, which stays when it still has a monitor.</param>
    /// <param name="kept">The descriptor of a card that an earlier process has left. It belongs to this method.</param>
    /// <returns>The card, or <see langword="null"/> when the machine has none. The caller disposes the one of before when it is another one.</returns>
    internal abstract Task<DisplayCard?> FindCardAsync(DisplayCard? current, OwnedFd? kept);

    /// <summary>Writes a text into a memory file, for the next process.</summary>
    internal abstract OwnedFd CreateFile(string text);

    /// <summary>Reads what <see cref="CreateFile"/> has written.</summary>
    internal abstract string ReadFile(OwnedFd file);

    /// <summary>Opens the memory for the position of the pointer, which the next process finds again.</summary>
    /// <param name="kept">The file that the process before has left. It belongs to this method.</param>
    /// <exception cref="LinuxException">There is no memory, or the process has too many open files.</exception>
    internal abstract KeptPosition OpenPosition(OwnedFd? kept);
}

/// <summary>A card with a monitor. Only the loop uses it, and no method holds the loop for long.</summary>
internal abstract class DisplayCard : IDisposable
{
    /// <summary>Gets the descriptor that keeps the picture on the screen when this process has ended.</summary>
    internal abstract OwnedFd Descriptor { get; }

    /// <summary>Gets the screen, or <see langword="null"/> without a monitor. Only <see cref="UpdateScreen"/> changes it.</summary>
    internal abstract ScreenInfo? Screen { get; }

    /// <summary>Gets whether the pointer has to be drawn into each picture. It can become true after <see cref="SetPointerAsync"/>.</summary>
    internal abstract bool DrawsPointer { get; }

    /// <summary>Gets the pointer that the card shows over the picture, or <see langword="null"/> without one.</summary>
    internal abstract Pointer? Pointer { get; }

    /// <summary>Says whether the card can use its GPU. It can before the first call. No picture may be on its way.</summary>
    /// <param name="isAllowed">Without it, the card only takes shared memory, and forgets the GPU with everything that it knows. The images of a GPU have no way to the screen then.</param>
    internal abstract void AllowGpu(bool isAllowed);

    /// <summary>Uses the monitor that <see cref="DisplayMachine.FindCardAsync"/> has found last. No picture may be on its way.</summary>
    internal abstract void UpdateScreen();

    /// <summary>Gets which images it can show. The first call can load the driver of the GPU.</summary>
    internal abstract Task<ImageFormats> GetFormatsAsync();

    /// <summary>Makes an image known to the card and to the GPU.</summary>
    /// <returns>Why it cannot be shown, or <see langword="null"/> if it can.</returns>
    internal abstract Task<string?> PrepareAsync(AppImage image);

    /// <summary>Shows an image at the next refresh.</summary>
    /// <param name="image">The image, or <see langword="null"/> for a black screen. It is in use until another image is on the screen.</param>
    /// <param name="pointer">The pointer, when <see cref="DrawsPointer"/> is <see langword="true"/> and there is one.</param>
    /// <returns>The way, with its reason. With <see cref="FrameWay.None"/>, the screen does not change.</returns>
    /// <exception cref="JsonRpcException">The image is not good, for example because the GPU does not finish with it.</exception>
    /// <exception cref="InvalidOperationException">The card does not work.</exception>
    internal abstract Task<FramePlan> ShowAsync(AppImage? image, Pointer? pointer);

    /// <summary>Waits until the screen shows the picture of <see cref="ShowAsync"/>.</summary>
    /// <returns>When it began, since the start of the kernel.</returns>
    /// <exception cref="InvalidOperationException">The card did not say it in time. The screen can still show the picture of before.</exception>
    internal abstract Task<TimeSpan> WaitUntilShownAsync(CancellationToken cancellationToken);

    /// <summary>Shows the pointer over the picture, or hides it, when <see cref="DrawsPointer"/> is <see langword="false"/>. It does nothing while the screen has no picture. There is one call at a time.</summary>
    /// <param name="pointer">The pointer, or <see langword="null"/> to hide it.</param>
    /// <returns><see langword="false"/> if the card refuses it. Then <see cref="DrawsPointer"/> is <see langword="true"/>.</returns>
    internal abstract Task<bool> SetPointerAsync(Pointer? pointer);

    /// <summary>Copies an image, or a black picture, into a sealed memory file.</summary>
    /// <param name="image">The image. It is in use until the task ends.</param>
    /// <param name="width">The width of the result in pixels.</param>
    /// <param name="height">The height of the result in pixels.</param>
    /// <param name="pointer">The pointer to draw, or <see langword="null"/>.</param>
    /// <exception cref="JsonRpcException">The image cannot be read.</exception>
    internal abstract Task<CapturedImage> CaptureAsync(AppImage? image, int width, int height, Pointer? pointer);

    /// <summary>Closes the card. The picture stays when somebody else has the descriptor.</summary>
    public abstract void Dispose();
}
