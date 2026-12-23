// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A display with a screen of 3 x 2 pixels and the surface 7. Its pictures are real files, so they need Linux.</summary>
internal sealed class FakeDisplay : IDisplay
{
    private const int Width = 3, Height = 2, Stride = 16;

    /// <summary>Gets or sets whether the screen comes to rest.</summary>
    internal bool IsQuiet { get; set; } = true;

    /// <summary>Gets what the PC has asked for.</summary>
    internal ConcurrentQueue<string> Calls { get; } = [];

    /// <summary>Gets the red, green and blue of a pixel.</summary>
    internal static (byte Red, byte Green, byte Blue) GetPixel(int? surface, int x, int y) => ((byte)(surface ?? 1), (byte)(100 + x), (byte)(200 + y));

    public Task<CapturedImage> CaptureAsync(int? surface, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"capture {surface}");
        if (surface is not (null or 7)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no surface {surface}.");
        byte[] pixels = new byte[Stride * Height];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++) (pixels[y * Stride + x * 4 + 2], pixels[y * Stride + x * 4 + 1], pixels[y * Stride + x * 4]) = GetPixel(surface, x, y);
        }
        OwnedFd file = MemFd.Create("picture"u8, MemFdFlags.CloExec).ThrowIfError("create a memory file");
        using (FdLease lease = file.Borrow()) Assert.AreEqual(pixels.Length, LinuxIO.Write(lease.Fd, pixels).ThrowIfError("write the picture"));
        return Task.FromResult(new CapturedImage(Width, Height, Stride, 0x34325258, file));
    }

    public Task<bool> WaitUntilQuietAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"quiet {quiet.TotalMilliseconds} {timeout.TotalMilliseconds}");
        return Task.FromResult(IsQuiet);
    }

    public IAsyncEnumerable<ScreenInfo[]> WatchScreensAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ImageFormats> GetFormatsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ISurface> CreateSurfaceAsync(SurfaceOptions options, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SurfaceInfo[]> ListSurfacesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>An input that writes down what the PC does.</summary>
internal sealed class FakeInput : IInput
{
    /// <summary>Gets what the PC has done.</summary>
    internal ConcurrentQueue<string> Calls { get; } = [];

    /// <summary>Gets or sets a call that fails, by the begin of its text.</summary>
    internal string? Failing { get; set; }

    public Task<InputDevice[]> ListDevicesAsync(CancellationToken cancellationToken) => Task.FromResult<InputDevice[]>([]);

    public IAsyncEnumerable<InputEvent> ReadEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task TypeTextAsync(string text, CancellationToken cancellationToken) => Add($"type {text}");

    public Task PressKeysAsync(string keys, CancellationToken cancellationToken) => Add($"press {keys}");

    public Task SetKeysAsync(string keys, bool isDown, CancellationToken cancellationToken) => Add($"keys {keys} {isDown}");

    public Task MovePointerAsync(double x, double y, CancellationToken cancellationToken) => Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"move {x:0.###} {y:0.###}"));

    public Task ClickAsync(PointerButton button, CancellationToken cancellationToken) => Add($"click {button}");

    public Task SetButtonAsync(PointerButton button, bool isDown, CancellationToken cancellationToken) => Add($"button {button} {isDown}");

    public Task ScrollAsync(double x, double y, CancellationToken cancellationToken) => Add($"scroll {x} {y}");

    private Task Add(string call)
    {
        Calls.Enqueue(call);
        return Failing is not null && call.StartsWith(Failing, StringComparison.Ordinal) ? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The input has failed.") : Task.CompletedTask;
    }
}
