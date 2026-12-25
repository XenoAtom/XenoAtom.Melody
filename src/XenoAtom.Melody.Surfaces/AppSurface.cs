// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Surfaces;

/// <summary>
/// The place on the screen where an app shows its images, and the keys and the pointer of the user. A <see cref="PixelSwapchain"/> or a <see cref="MelodySwapchain"/> draws the images.
/// </summary>
/// <remarks>
/// <para>The display can start again at any time. The surface then connects again by itself and shows the last image and the last cursor. The app sees at most <see cref="SurfaceEvent.Resized"/>, and the keys that were down
/// go up.</para>
/// <para>One thread can draw while another one reads the events. What waits ends with the <see cref="OperationCanceledException"/> of <see cref="MelodyClient.Stopping"/>, which can leave
/// <c>Main</c>.</para>
/// </remarks>
public sealed class AppSurface : IAsyncDisposable
{
    private static readonly TimeSpan s_firstDelay = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan s_maxDelay = TimeSpan.FromMilliseconds(500); // The display waits 2 seconds for the app that was in front.

    private readonly IDisplay _display;
    private readonly SurfaceOptions _options;
    private readonly CancellationTokenSource _stoppingSource;
    private readonly CancellationToken _stopping; // It can still be used after the source is disposed.
    private readonly TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Whoever gives images to a display holds it, so the images are not disposed meanwhile.
    private readonly SemaphoreSlim _attaching = new(1);
    private readonly Task _running;

    // Under the lock. It is never held during a wait.
    private readonly Lock _gate = new();
    private readonly SurfaceEventQueue _events = new();
    private TaskCompletionSource? _changed;
    private ISurface? _surface; // Null while there is no display.
    private SurfaceImages? _images;
    private CursorShape _cursorShape;
    private CursorImage? _cursorImage; // It counts instead of the shape.
    private bool _hasNewCursor;
    private ISurface? _cursorReceiver; // Where a cursor is on its way.
    private SurfaceSize _size = new(0, 0);
    private ImageFormats _formats = new(null, [], []);
    private bool _hasShown;
    private long _shownCount;
    private long _lastPresented;
    private TimeSpan _firstShown;
    private TimeSpan _lastShown;
    private TimeSpan _delays;
    private int _reportedVersion;
    private bool _isDisposed;

    private AppSurface(MelodyClient melody, SurfaceOptions options)
    {
        _display = melody.Open<IDisplay>();
        _options = options;
        _stoppingSource = CancellationTokenSource.CreateLinkedTokenSource(melody.Stopping);
        _stopping = _stoppingSource.Token;
        _running = Task.Run(RunAsync);
    }

    /// <summary>Creates a surface, and waits until its size is known. It comes to the front with its first image.</summary>
    /// <param name="melody">The client of the app.</param>
    /// <param name="options">What the surface is.</param>
    /// <returns>The surface. Dispose it at the end of the program, after its swapchain.</returns>
    /// <exception cref="InvalidOperationException">The machine has no display.</exception>
    /// <exception cref="JsonRpcException">The display refuses the surface.</exception>
    /// <exception cref="OperationCanceledException">System wants the app to end.</exception>
    public static async Task<AppSurface> CreateAsync(MelodyClient melody, SurfaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(melody);
        ArgumentNullException.ThrowIfNull(options);
        var surface = new AppSurface(melody, options);
        try
        {
            await surface._created.Task.ConfigureAwait(false);
            return surface;
        }
        catch
        {
            await surface.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Gets the size in pixels. The swapchains follow it by themselves.</summary>
    public SurfaceSize Size
    {
        get
        {
            lock (_gate) return _size;
        }
    }

    /// <summary>Gets how many images of the app the screen has shown, and how fast.</summary>
    public SurfaceStatistics Statistics
    {
        get
        {
            lock (_gate) return new SurfaceStatistics(_shownCount, _lastShown - _firstShown, _shownCount == 0 ? TimeSpan.Zero : _delays / _shownCount);
        }
    }

    /// <summary>Gets which images the display can show. It is another object only when they are others than before, for example because a person has turned the GPU of the display off.</summary>
    internal ImageFormats Formats
    {
        get
        {
            lock (_gate) return _formats;
        }
    }

    /// <summary>Gets the next event if there is one. A program with one loop reads all of them after each image.</summary>
    /// <param name="surfaceEvent">
    /// The event, with one member that is set: <see cref="SurfaceEvent.Resized"/>, <see cref="SurfaceEvent.HasFocus"/>, <see cref="SurfaceEvent.CloseRequested"/>, <see cref="SurfaceEvent.Key"/>,
    /// <see cref="SurfaceEvent.Pointer"/>, <see cref="SurfaceEvent.Button"/> or <see cref="SurfaceEvent.Scroll"/>. When program input is lost to an overflow, only <see cref="SurfaceEvent.IsFromProgram"/>
    /// is set. The surface keeps events about images for itself.
    /// </param>
    /// <returns><see langword="false"/> if no event waits.</returns>
    public bool TryReadEvent([NotNullWhen(true)] out SurfaceEvent? surfaceEvent)
    {
        lock (_gate) return _events.TryRead(out surfaceEvent);
    }

    /// <summary>Gives the same events as <see cref="TryReadEvent"/>, and waits for the next ones.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The events. The stream ends only with a cancellation, also the one of <see cref="MelodyClient.Stopping"/>.</returns>
    public async IAsyncEnumerable<SurfaceEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(_stopping, cancellationToken);
        while (true)
        {
            SurfaceEvent? surfaceEvent;
            Task? changed;
            lock (_gate) changed = _events.TryRead(out surfaceEvent) ? null : GetChange();
            if (changed is not null) await changed.WaitAsync(stopping.Token).ConfigureAwait(false);
            else yield return surfaceEvent!;
        }
    }

    /// <summary>Chooses the cursor over the surface. It is the arrow before the first call. The app can call it with each event: when it is the same shape as before, nothing is sent.</summary>
    /// <param name="shape">What the cursor tells the user, or <see cref="CursorShape.Hidden"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">There is no such shape.</exception>
    public void SetCursor(CursorShape shape)
    {
        if (!Enum.IsDefined(shape)) throw new ArgumentOutOfRangeException(nameof(shape), shape, "There is no such cursor.");
        lock (_gate)
        {
            if (_cursorImage is null && _cursorShape == shape) return;
            (_cursorShape, _cursorImage) = (shape, null);
            SendCursor();
        }
    }

    /// <summary>Gives the surface a cursor that the app has drawn. When it is the same one as before, nothing is sent.</summary>
    /// <param name="pixels">
    /// The lines from top to bottom, without a gap: <c>0xAARRGGBB</c> for each pixel, whose colors are not multiplied with alpha. They are pixels of the screen, so the cursor does not get larger on a
    /// screen with more of them. The app can change them after the call.
    /// </param>
    /// <param name="width">The width in pixels, from 1 to <see cref="CursorImage.MaxSize"/>.</param>
    /// <param name="height">The height in pixels, from 1 to <see cref="CursorImage.MaxSize"/>.</param>
    /// <param name="hotspotX">The column of the pixel that points at something. It is at the position of <see cref="SurfaceEvent.Pointer"/>.</param>
    /// <param name="hotspotY">The row of this pixel.</param>
    /// <exception cref="ArgumentException">The size is not possible, the hotspot is outside of the picture, or the number of pixels is not the one of the size.</exception>
    public void SetCursor(ReadOnlySpan<uint> pixels, int width, int height, int hotspotX, int hotspotY)
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(pixels);
        lock (_gate)
        {
            if (_cursorImage is { } last && (last.Width, last.Height, last.HotspotX, last.HotspotY) == (width, height, hotspotX, hotspotY) && last.Pixels.Span.SequenceEqual(bytes)) return;
        }

        // The next display needs them too.
        var image = new CursorImage(width, height, hotspotX, hotspotY, bytes.ToArray());
        if (image.FindFault() is { } fault) throw new ArgumentException(fault);
        lock (_gate)
        {
            _cursorImage = image;
            SendCursor();
        }
    }

    /// <summary>Ends the surface. Its last image leaves the screen.</summary>
    /// <returns>A task that ends when nothing of the surface runs anymore.</returns>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_isDisposed) return;
            _isDisposed = true;
        }

        await _stoppingSource.CancelAsync().ConfigureAwait(false);
        await _running.ConfigureAwait(false);

        // Waits for a swapchain that gives new images on another thread.
        await _attaching.WaitAsync().ConfigureAwait(false);
        lock (_gate) _images?.Dispose();
        _attaching.Release();
        _stoppingSource.Dispose();
    }

    /// <summary>Gets whether a swapchain can go on with its images. Otherwise it creates others.</summary>
    internal bool IsCurrent(SurfaceImages? images)
    {
        lock (_gate) return IsCurrentCore(images);
    }

    /// <summary>
    /// Gives new images to the display, instead of those before. Without a display, it waits for one.
    /// </summary>
    /// <param name="images">The images. They belong to the surface after the call, and to the caller if it fails.</param>
    /// <exception cref="JsonRpcException">The display cannot show one of them.</exception>
    internal async Task AttachAsync(SurfaceImages images)
    {
        while (true)
        {
            ISurface surface = await WaitForSurfaceAsync(except: null).ConfigureAwait(false);
            await _attaching.WaitAsync(_stopping).ConfigureAwait(false);
            try
            {
                int first = await surface.AttachImagesAsync(images.Images, _stopping).ConfigureAwait(false);
                SurfaceImages? previous;
                lock (_gate)
                {
                    // The display that has them can be gone already.
                    if (_surface != surface) continue;
                    previous = _images;
                    _images = images;
                    images.Attach(first);
                }
                previous?.Dispose();
                return;
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
            {
                // Not here: a new display needs the semaphore.
            }
            finally
            {
                _attaching.Release();
            }
            await WaitForSurfaceAsync(except: surface).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until an image is free, and takes it. The display shows each image for one refresh at least, and none behind another app. So the app gets the speed of the screen.
    /// </summary>
    /// <returns>
    /// The index of the image. It is <see langword="null"/> after the timeout, when the images are not the current ones anymore, and once for each new event that nobody has read: an app behind another
    /// one waits here, and must still see that it has to end.
    /// </returns>
    internal async ValueTask<int?> AcquireAsync(SurfaceImages images, TimeSpan timeout)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                _stopping.ThrowIfCancellationRequested();
                if (!IsCurrentCore(images)) return null;
                if (_surface is not null && images.TryTake(out int image)) return image;
                if (_events.Count > 0 && _events.Version != _reportedVersion)
                {
                    _reportedVersion = _events.Version;
                    return null;
                }
                changed = GetChange();
            }

            TimeSpan left = timeout == Timeout.InfiniteTimeSpan ? timeout : timeout - Stopwatch.GetElapsedTime(start);
            if (timeout != Timeout.InfiniteTimeSpan && left <= TimeSpan.Zero) return null;
            await changed.WaitAsync(left, _stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Takes back an image that <see cref="AcquireAsync"/> gave.</summary>
    internal void Cancel(SurfaceImages images, int image)
    {
        lock (_gate)
        {
            images.Cancel(image);
            NotifyChange();
        }
    }

    /// <summary>Shows an image. Without a display, the next one gets it.</summary>
    /// <param name="images">The images of the swapchain.</param>
    /// <param name="image">The index that <see cref="AcquireAsync"/> gave.</param>
    /// <param name="rendered">A sync file that is signaled when the image is finished. It belongs to the surface.</param>
    internal void Present(SurfaceImages images, int image, OwnedFd? rendered)
    {
        lock (_gate)
        {
            if (_isDisposed || _images != images)
            {
                rendered?.Dispose();
                return;
            }
            images.SetLast(image, rendered, ++_lastPresented);
            if (_surface is not null && !images.IsRefused) images.SendLast(_surface);
        }
    }

    /// <summary>Gets the number of the last image presented by the app, counted from one.</summary>
    internal long LastPresented
    {
        get
        {
            lock (_gate) return _lastPresented;
        }
    }

    /// <summary>Gets the number of the image on the screen at the last event read by the app, or zero before the first image.</summary>
    internal long ImageAtLastEvent
    {
        get
        {
            lock (_gate) return _events.ImageAtLastEvent;
        }
    }

    /// <summary>Waits until the screen shows the last image that was presented until now, or a later one. This can take as long as another app is in front.</summary>
    /// <returns>Whether that very image is on the screen. A new display can have skipped it.</returns>
    internal async Task<bool> WaitUntilShownAsync()
    {
        long number;
        lock (_gate) number = _lastPresented;
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_events.OnScreen >= number) return _events.OnScreen == number;
                changed = GetChange();
            }
            await changed.WaitAsync(_stopping).ConfigureAwait(false);
        }
    }

    private bool IsCurrentCore([NotNullWhen(true)] SurfaceImages? images) => images is { IsRefused: false } && images == _images && images.HasSize(_size);

    /// <summary>Connects with the display, again and again until the end of the app.</summary>
    private async Task RunAsync()
    {
        TimeSpan delay = TimeSpan.Zero;
        while (true)
        {
            try
            {
                await UseDisplayAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_stopping.IsCancellationRequested)
            {
                _created.TrySetCanceled(_stopping);
                return;
            }
            catch (JsonRpcException exception) when (exception.Code is not (JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded) && _created.TrySetException(exception))
            {
                return;
            }
            catch (Exception exception)
            {
                if (delay == TimeSpan.Zero) LogManager.GetLogger("surface").Info($"The surface '{_options.Title}' has no display now, and tries again: {exception.Message}");
            }

            // A display that has shown something was a good one, so the picture comes back fast.
            delay = _hasShown ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Clamp(delay.Ticks * 2, s_firstDelay.Ticks, s_maxDelay.Ticks));
            _hasShown = false;
            await Task.Delay(delay, _stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Creates the surface in the display, and follows it until its end.</summary>
    private async Task UseDisplayAsync()
    {
        ISurface surface = await _display.CreateSurfaceAsync(_options, _stopping).ConfigureAwait(false);
        try
        {
            ImageFormats formats = await _display.GetFormatsAsync(_stopping).ConfigureAwait(false);
            await foreach (SurfaceEvent surfaceEvent in surface.ReadEventsAsync(_stopping).ConfigureAwait(false))
            {
                // Only this loop changes _surface. The images need nothing but the size, which the display tells first.
                if (_surface is null && surfaceEvent.Resized is not null) await BeginAsync(surface, formats).ConfigureAwait(false);
                OnEvent(surfaceEvent);
            }
        }
        finally
        {
            lock (_gate)
            {
                _surface = null;
                _events.Add(new SurfaceEvent(HasFocus: false));
                NotifyChange();
            }
            await surface.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Gives the images of the app to a new display, and shows the last one.</summary>
    private async Task BeginAsync(ISurface surface, ImageFormats formats)
    {
        await _attaching.WaitAsync(_stopping).ConfigureAwait(false);
        try
        {
            SurfaceImages? images;
            lock (_gate) images = _images;
            int? first = images is null or { IsRefused: true } ? null : await TryAttachAsync(surface, images).ConfigureAwait(false);
            lock (_gate)
            {
                if (!HasSame(_formats, formats)) _formats = formats;
                _surface = surface;

                // Before the image, so that the screen never shows the image with another one.
                if (_cursorImage is not null || _cursorShape != default) SendCursor();
                if (images is null) return;
                if (first is null)
                {
                    images.IsRefused = true;
                    return;
                }
                images.Attach(first.Value);
                images.SendLast(surface);
            }
        }
        finally
        {
            _attaching.Release();
        }
    }

    private static bool HasSame(ImageFormats before, ImageFormats after) => before.RenderNode == after.RenderNode && before.SharedMemory.AsSpan().SequenceEqual(after.SharedMemory) && before.DmaBuf.Length == after.DmaBuf.Length
        && before.DmaBuf.Zip(after.DmaBuf).All(static pair => pair.First.Format == pair.Second.Format && pair.First.Direct.AsSpan().SequenceEqual(pair.Second.Direct) && pair.First.Composed.AsSpan().SequenceEqual(pair.Second.Composed));

    /// <summary>Sends the cursor to the display. Without one, the next display gets it. The caller holds the lock.</summary>
    private void SendCursor()
    {
        _hasNewCursor = true;
        if (_surface is null || _surface == _cursorReceiver) return;
        _cursorReceiver = _surface;
        _ = SendCursorsAsync(_surface);
    }

    /// <summary>Sends the cursor until the display has the last one. Only one is on its way, so an app that changes it all the time does not fill the connection.</summary>
    private async Task SendCursorsAsync(ISurface surface)
    {
        while (true)
        {
            Task message;
            lock (_gate)
            {
                // The next display gets the cursor from BeginAsync. When the app stops, there is none, and the pause below does not wait anymore: this loop would never give back the lock of its caller.
                if (_surface != surface || _stopping.IsCancellationRequested) return;
                if (!_hasNewCursor)
                {
                    _cursorReceiver = null;
                    return;
                }
                _hasNewCursor = false;
                message = _cursorImage is { } image ? surface.SetCursorImageAsync(image) : surface.SetCursorAsync(_cursorShape.ToString());
            }

            try
            {
                await message.ConfigureAwait(false);
            }
            catch (JsonRpcException)
            {
                // Either the display has ended, which the loop of the events sees soon, or other messages fill the connection.
                lock (_gate) _hasNewCursor |= _surface == surface;
                await Task.Delay(s_firstDelay, _stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task<int?> TryAttachAsync(ISurface surface, SurfaceImages images)
    {
        try
        {
            return await surface.AttachImagesAsync(images.Images, _stopping).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.InvalidParams)
        {
            // Another display, for example one without the GPU.
            return null;
        }
    }

    private void OnEvent(SurfaceEvent surfaceEvent)
    {
        lock (_gate)
        {
            if (surfaceEvent.FreeImage is { } free) _images?.Free(free);
            else if (surfaceEvent.Shown is { } shown) OnShown(shown);
            else if (surfaceEvent.Resized is not { } size) _events.Add(surfaceEvent);
            else if (size is { Width: > 0, Height: > 0 } && (size != _size || _images is { IsRefused: true })) // The app has to draw refused images again.
            {
                _size = size;

                // The app knows the first size already.
                if (!_created.TrySetResult()) _events.Add(surfaceEvent);
            }
            NotifyChange();
        }
    }

    /// <summary>An image is on the screen. The caller holds the lock.</summary>
    private void OnShown(ShownImage shown)
    {
        if (_images?.Show(shown.Image) is not var (presented, number)) return;
        _hasShown = true;
        if (_shownCount++ == 0) _firstShown = shown.Time;
        _lastShown = shown.Time;
        _delays += shown.Time - presented;
        _events.OnScreen = number;
    }

    /// <summary>Waits for a display, or for another one than before.</summary>
    private async Task<ISurface> WaitForSurfaceAsync(ISurface? except)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_surface is not null && _surface != except) return _surface;
                changed = GetChange();
            }
            await changed.WaitAsync(_stopping).ConfigureAwait(false);
        }
    }

    /// <summary>Gets a task that ends when something changes after now. The caller holds the lock.</summary>
    private Task GetChange() => (_changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private void NotifyChange()
    {
        _changed?.TrySetResult();
        _changed = null;
    }
}

/// <summary>What the screen has shown of a surface.</summary>
/// <param name="ImageCount">The number of images.</param>
/// <param name="Time">The time from the first image to the last one.</param>
/// <param name="AverageDelay">The average time from the call that presents an image until it is on the screen. It is longer while the GPU still draws, and while another app is in front.</param>
public sealed record SurfaceStatistics(long ImageCount, TimeSpan Time, TimeSpan AverageDelay)
{
    /// <summary>Gets how many images there were in a second, or 0 when there was only one.</summary>
    public double ImagesPerSecond => Time > TimeSpan.Zero ? (ImageCount - 1) / Time.TotalSeconds : 0;
}
