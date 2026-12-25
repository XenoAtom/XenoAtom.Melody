// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Surfaces.Tests;

/// <summary>
/// A display without a screen. It is stricter than a real one: it remembers everything that an app must not do in <see cref="Faults"/>. The test says when an image is shown and when it is free, or lets
/// <see cref="IsAutomatic"/> do it, and can end the display at any moment.
/// </summary>
internal sealed class FakeDisplay : IDisplay
{
    internal const uint Xr24 = 0x34325258;

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly List<string> _faults = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SurfaceSize _size = new(64, 48);

    internal Lock Gate { get; } = new();

    internal ImageFormats Formats { get; set; } = new(null, [], [Xr24]);

    /// <summary>Gets or sets whether each image is shown at once.</summary>
    internal bool IsAutomatic { get; set; }

    /// <summary>Gets or sets a test for images that this display cannot show. It gives the reason.</summary>
    internal Func<SurfaceImage, string?> Refuse { get; set; } = static _ => null;

    /// <summary>Gets or sets what the next calls of <see cref="CreateSurfaceAsync"/> throw.</summary>
    internal Queue<Exception> Failures { get; } = [];

    /// <summary>Gets the last surface, also after its end.</summary>
    internal FakeSurface? Surface { get; private set; }

    /// <summary>Gets how many surfaces were created.</summary>
    internal int SurfaceCount { get; private set; }

    /// <summary>Gets how many surfaces were not disposed yet.</summary>
    internal int OpenCount { get; set; }

    /// <summary>Gets or sets the size of the surfaces, which tells it to the app.</summary>
    internal SurfaceSize Size
    {
        get => _size;
        set
        {
            lock (Gate) _size = value;
            Surface?.Send(new SurfaceEvent(Resized: value));
        }
    }

    /// <summary>Gets what the app has done wrong.</summary>
    internal string Faults
    {
        get
        {
            lock (Gate) return string.Join('\n', _faults);
        }
    }

    public Task<ImageFormats> GetFormatsAsync(CancellationToken cancellationToken) => Task.FromResult(Formats);

    public Task<ISurface> CreateSurfaceAsync(SurfaceOptions options, CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (Failures.TryDequeue(out Exception? failure)) throw failure;
            SurfaceCount++;
            OpenCount++;

            // The numbers of two surfaces are different, so an app that takes the one of an old surface is found.
            Surface = new FakeSurface(this, options, firstNumber: SurfaceCount * 7);
            NotifyChange();
            return Task.FromResult<ISurface>(Surface);
        }
    }

    public IAsyncEnumerable<ScreenInfo[]> WatchScreensAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SurfaceInfo[]> ListSurfacesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CapturedImage> CaptureAsync(int? surface, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> WaitUntilQuietAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Waits until something is true. It is looked at after each call of the app, under the lock.</summary>
    internal async Task WaitForAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        while (true)
        {
            Task changed;
            lock (Gate)
            {
                if (condition()) return;
                changed = _changed.Task;
            }

            try
            {
                await changed.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"This did not happen in {s_timeout.TotalSeconds} seconds: {what}. Faults: {Faults}");
            }
        }
    }

    /// <summary>Ends the last surface as a crash of the display does, and waits until the app has another one that has got all that the app had to send.</summary>
    internal async Task RestartAsync()
    {
        FakeSurface previous = Surface!;
        await previous.EndAsync();
        await WaitForAsync(() => Surface != previous && Surface!.IsRead);
    }

    internal void AddFault(string fault)
    {
        lock (Gate) _faults.Add(fault);
    }

    /// <summary>The caller holds the lock.</summary>
    internal void NotifyChange()
    {
        _changed.TrySetResult();
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>A surface of <see cref="FakeDisplay"/>.</summary>
internal sealed class FakeSurface(FakeDisplay display, SurfaceOptions options, int firstNumber) : ISurface
{
    private readonly Channel<SurfaceEvent> _events = Channel.CreateUnbounded<SurfaceEvent>();
    private readonly Dictionary<int, FakeImage> _images = []; // Those of the last AttachImagesAsync, by their number.
    private JsonRpcConnection? _connection;
    private readonly int _firstNumber = firstNumber;
    private int _nextNumber = firstNumber;
    private bool _isDisposed;

    internal string Title => options.Title;

    /// <summary>Gets whether the app reads the events.</summary>
    internal bool IsRead { get; private set; }

    /// <summary>Gets the number of the first image of the last <see cref="AttachImagesAsync"/>.</summary>
    internal int First { get; private set; }

    /// <summary>Gets how often images were attached.</summary>
    internal int AttachCount { get; private set; }

    /// <summary>Gets the numbers of all images that were presented.</summary>
    internal List<int> Presented { get; } = [];

    /// <summary>Gets the images that were presented and not shown yet, the oldest one first.</summary>
    internal Queue<FakeImage> Waiting { get; } = [];

    /// <summary>Gets the image on the screen.</summary>
    internal FakeImage? Shown { get; private set; }

    /// <summary>Gets how many images were on the screen.</summary>
    internal int ShownCount { get; private set; }

    /// <summary>Gets the name of each shape and each <see cref="CursorImage"/> that the app has sent.</summary>
    internal List<object> Cursors { get; } = [];

    public Task<int> AttachImagesAsync(SurfaceImage[] images, CancellationToken cancellationToken)
    {
        try
        {
            foreach (SurfaceImage image in images) Validate(image);
        }
        catch
        {
            foreach (ImagePlane plane in images.SelectMany(static image => image.Planes)) plane.Buffer.Dispose();
            throw;
        }

        lock (display.Gate)
        {
            // The last one stays on the screen. Those that wait are still shown.
            foreach (FakeImage image in _images.Values.Where(image => image != Shown && !Waiting.Contains(image))) image.Dispose();
            _images.Clear();
            First = _nextNumber;
            foreach (SurfaceImage image in images) _images.Add(_nextNumber, new FakeImage(_nextNumber++, image));
            AttachCount++;
            display.NotifyChange();
            return Task.FromResult(First);
        }
    }

    public async Task PresentAsync(int image, OwnedFd? rendered, CancellationToken cancellationToken)
    {
        FakeImage? next;
        lock (display.Gate)
        {
            if (image >= _nextNumber || image < _firstNumber)
            {
                display.AddFault($"No image had the number {image}.");
                rendered?.Dispose();
                _ = EndAsync(new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"There is no image {image}."));
                return;
            }

            // It was on its way when the app has attached others.
            if (!_images.TryGetValue(image, out next))
            {
                rendered?.Dispose();
                return;
            }

            if (!next.IsFree) display.AddFault($"The image {image} was presented, but was not free.");
            next.IsFree = false;
            next.Rendered?.Dispose();
            next.Rendered = rendered;
            Waiting.Enqueue(next);
            Presented.Add(image);
            display.NotifyChange();
        }

        if (display.IsAutomatic)
        {
            await next.WaitUntilRenderedAsync();
            lock (display.Gate)
            {
                // The one before can still be unfinished. It then shows this one too.
                while (!_isDisposed && Waiting.TryPeek(out FakeImage? first) && first.IsRendered) Show();
            }
        }
    }

    public Task SetCursorAsync(string shape, CancellationToken cancellationToken) => AddCursor(shape);

    public Task SetCursorImageAsync(CursorImage image, CancellationToken cancellationToken)
    {
        if (image.FindFault() is { } fault) display.AddFault(fault);
        return AddCursor(image);
    }

    public async IAsyncEnumerable<SurfaceEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        lock (display.Gate)
        {
            if (IsRead) display.AddFault("The events have two readers.");
            _connection = JsonRpcConnection.Current;
            IsRead = true;
            display.NotifyChange();
        }

        yield return new SurfaceEvent(Resized: display.Size);
        yield return new SurfaceEvent(HasFocus: false); // The app can still have it from the display before.
        await foreach (SurfaceEvent surfaceEvent in _events.Reader.ReadAllAsync(cancellationToken)) yield return surfaceEvent;
    }

    public ValueTask DisposeAsync()
    {
        lock (display.Gate)
        {
            if (_isDisposed) return ValueTask.CompletedTask;
            _isDisposed = true;
            foreach (FakeImage image in _images.Values.Concat(Waiting).Append(Shown).OfType<FakeImage>()) image.Dispose();
            display.OpenCount--;
            display.NotifyChange();
        }
        return ValueTask.CompletedTask;
    }

    internal void Send(SurfaceEvent surfaceEvent) => _events.Writer.TryWrite(surfaceEvent);

    /// <summary>Ends the connection of the surface.</summary>
    internal async Task EndAsync(JsonRpcException? reason = null)
    {
        await display.WaitForAsync(() => IsRead);
        await _connection!.CloseAsync(reason ?? new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The display has crashed."));
    }

    /// <summary>Puts the next image that waits on the screen, if there is one, as a refresh does. The one before is then free, except when the test wants to say it.</summary>
    /// <param name="freesPrevious">Whether the image before is free now.</param>
    /// <param name="time">When the refresh was, or <see langword="null"/> for now.</param>
    internal void Show(bool freesPrevious = true, TimeSpan? time = null)
    {
        lock (display.Gate)
        {
            if (_isDisposed || !Waiting.TryDequeue(out FakeImage? next)) return;
            FakeImage? previous = Shown;
            next.Capture();
            Shown = next;
            ShownCount++;
            Send(new SurfaceEvent(Shown: new ShownImage(next.Number, time ?? Stopwatch.GetElapsedTime(0), TimeSpan.FromMilliseconds(16))));
            if (previous is not null && freesPrevious) Free(previous);
            display.NotifyChange();
        }
    }

    /// <summary>Gives an image back to the app.</summary>
    internal void Free(FakeImage image)
    {
        lock (display.Gate)
        {
            if (image.HasChanged()) display.AddFault($"The app has drawn into the image {image.Number}, which was on the screen.");
            image.IsFree = true;
            image.Pixels = [];
            if (_images.ContainsValue(image)) Send(new SurfaceEvent(FreeImage: image.Number));
            else image.Dispose(); // The app has replaced it.
        }
    }

    private Task AddCursor(object cursor)
    {
        lock (display.Gate)
        {
            Cursors.Add(cursor);
            display.NotifyChange();
        }
        return Task.CompletedTask;
    }

    private void Validate(SurfaceImage image)
    {
        string? reason = image switch
        {
            { Width: <= 0 } or { Height: <= 0 } or { Width: > 16384 } or { Height: > 16384 } => "The image has no possible size.",
            { Planes.Length: not (> 0 and <= 4) } => "The image has no possible number of planes.",
            { Memory: ImageMemory.SharedMemory } when !display.Formats.SharedMemory.Contains(image.Format) => "The format is not supported.",
            { Memory: ImageMemory.SharedMemory, Modifier: not 0 } or { Memory: ImageMemory.SharedMemory, Planes.Length: not 1 } => "Shared memory is linear.",
            { Memory: ImageMemory.DmaBuf } when !display.Formats.DmaBuf.Any(format => format.Format == image.Format && format.Direct.Concat(format.Composed).Contains(image.Modifier)) => "The layout is not supported.",
            _ => FindMemoryFault(image) ?? display.Refuse(image),
        };
        if (reason is null) return;
        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, reason);
    }

    private static string? FindMemoryFault(SurfaceImage image)
    {
        ImagePlane plane = image.Planes[0];
        if (plane.Stride < image.Width * 4L) return $"A line has {plane.Stride} bytes, which is not enough.";
        if (!OperatingSystem.IsLinux() || image.Memory != ImageMemory.SharedMemory) return null;

        using FdLease file = plane.Buffer.Borrow();
        long size = LinuxIO.LSeek(file.Fd, 0, SeekWhence.End).ThrowIfError("lseek");
        if (size < plane.Offset + (long)plane.Stride * image.Height) return $"The memory has only {size} bytes.";
        FileSeals seals = MemFd.GetSeals(file.Fd).ThrowIfError("fcntl(F_GET_SEALS)");
        const FileSeals needed = FileSeals.Shrink | FileSeals.Grow | FileSeals.Seal;
        return (seals & needed) == needed ? null : $"The memory has only the seals {seals}.";
    }
}

/// <summary>An image that <see cref="FakeSurface"/> has got.</summary>
internal sealed class FakeImage : IDisposable
{
    private readonly MemoryMapping? _mapping;

    internal FakeImage(int number, SurfaceImage image)
    {
        Number = number;
        Description = image;

        // On Windows, a descriptor is only a number.
        if (!OperatingSystem.IsLinux() || image.Memory != ImageMemory.SharedMemory) return;
        using FdLease file = image.Planes[0].Buffer.Borrow();
        _mapping = LinuxIO.MapOwned((nuint)(image.Planes[0].Offset + (long)image.Planes[0].Stride * image.Height), MemoryProtection.Read, MemoryMapFlags.Shared, file.Fd).ThrowIfError("mmap");
    }

    internal int Number { get; }

    internal SurfaceImage Description { get; }

    internal bool IsFree { get; set; } = true;

    internal OwnedFd? Rendered { get; set; }

    /// <summary>Gets the pixels when the image was shown, without the byte that is not used.</summary>
    internal uint[] Pixels { get; set; } = [];

    /// <summary>Gets whether the GPU has finished.</summary>
    internal bool IsRendered
    {
        get
        {
            if (Rendered is null || !OperatingSystem.IsLinux()) return true;
            using FdLease fence = Rendered.Borrow();
            return SyncFile.GetInfo(fence.Fd).ThrowIfError("SYNC_IOC_FILE_INFO").Status != 0;
        }
    }

    internal async Task WaitUntilRenderedAsync()
    {
        while (!IsRendered) await Task.Delay(1);
    }

    internal void Capture()
    {
        if (!IsRendered) Assert.Fail("The image is not finished.");
        Pixels = Read();
    }

    /// <summary>Gets whether the pixels are not the ones that were shown.</summary>
    internal bool HasChanged() => Pixels.Length > 0 && !Pixels.AsSpan().SequenceEqual(Read());

    public void Dispose()
    {
        _mapping?.Dispose();
        Rendered?.Dispose();
        foreach (ImagePlane plane in Description.Planes) plane.Buffer.Dispose();
    }

    private uint[] Read()
    {
        if (_mapping is null) return [];
        ImagePlane plane = Description.Planes[0];
        var pixels = new uint[Description.Width * Description.Height];
        for (int y = 0; y < Description.Height; y++)
        {
            Span<byte> line = _mapping.AsSpan().Slice((int)(plane.Offset + plane.Stride * y), Description.Width * 4);
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(line).CopyTo(pixels.AsSpan(y * Description.Width));
        }
        for (int i = 0; i < pixels.Length; i++) pixels[i] &= 0xFFFFFF;
        return pixels;
    }
}
