// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.DisplayService;

/// <summary>
/// Shows the surfaces of the apps. One surface fills the screen and has the focus. It gets the keys and the pointer as soon as the screen shows it, and no other app sees them.
/// </summary>
/// <remarks>
/// <para>Everything that comes from an app can be wrong on purpose. <see cref="SurfaceTable"/> checks and counts it, and what an app does wrong only ends its own surface.</para>
/// <para>After a crash, the picture stays on the screen, because System has a copy of the card. The next process takes it, and the apps create their surfaces again.</para>
/// </remarks>
[MelodyService("melody.display", Start = ServiceStart.Boot)]
[WaitFor("devices.ready")]
[UseDevice("display", ReadWrite = true)]
internal sealed class DisplayService : IDisplay, IServiceStart, IUseSettings<DisplaySettings>
{
    /// <summary>How long an app has to come back after a crash of the display, or after the display has ended its surface. The app that was in front keeps the others behind it for so long.</summary>
    internal static readonly TimeSpan ReturnTime = TimeSpan.FromSeconds(2);

    private const int MaxTitleLength = 200;
    private const string CardName = "card";
    private const string OrderName = "order";
    private const string PositionName = "pointer";

    private readonly ServiceContext _context;
    private readonly IInput _input;
    private readonly IDevices _devices;
    private readonly DisplayMachine _machine;
    private readonly SurfaceTable _table;
    private readonly SurfaceStack<Surface> _stack;
    private readonly InputRouter _router;
    private readonly Presenter _presenter;
    private readonly PointerPresenter _pointer;
    private readonly List<Surface> _surfaces = [];
    private readonly Watched<ScreenInfo[]> _screens = new([]);
    private readonly Watched<string> _order;
    private readonly KeptPosition? _position;
    private readonly TaskCompletionSource _hasLooked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _capture = new(1), _preparation = new(1);
    private DisplayCard? _card;
    private string? _state;
    private int _lastId;
    private int _lastWait;
    private int _imageChanges; // How often the display can show other images than before.

    public DisplayService(DisplaySettings settings, ServiceContext context, IInput input, IDevices devices) : this(settings, context, input, devices, new DrmMachine(context))
    {
    }

    private DisplayService(DisplaySettings settings, ServiceContext context, IInput input, IDevices devices, DisplayMachine machine)
    {
        (_context, _input, _devices, _machine) = (context, input, devices, machine);
        _table = new SurfaceTable(new SurfaceLimits(), _machine.Inspect);
        using (OwnedFd? order = context.TakeDescriptor(OrderName)) _order = new Watched<string>(order is null ? "" : _machine.ReadFile(order));
        _stack = new SurfaceStack<Surface>(_order.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        _position = OpenPosition(context.TakeDescriptor(PositionName));
        _router = new InputRouter(_position?.Value) { OnNextSurface = ShowNextSurface, OnPointerMoved = OnPointerMoved };
        _presenter = new Presenter(context, _stack, settings.UseGpu) { GetPointer = GetPointer, OnCardChanged = OnCardChanged, OnGpuChanged = OnGpuChanged, OnShown = OnShown };
        _pointer = new PointerPresenter(context, _presenter) { GetPointer = () => GetPointer(_router!.Focused), OnRefused = OnPointerRefused };
    }

    internal Logger Log => _context.Log;

    /// <summary>Creates the service with other cards, for a test.</summary>
    internal static DisplayService Create(ServiceContext context, IInput input, IDevices devices, DisplayMachine machine) => new(context.GetSettings<DisplaySettings>(), context, input, devices, machine);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _context.RunInBackground(_presenter.RunAsync);
        _context.RunInBackground(_pointer.RunAsync);
        _context.RunInBackground(WatchCardsAsync);
        _context.RunInBackground(ReadInputAsync);
        _context.RunInBackground(KeepOrderAsync);
        if (_position is not null) _context.RunInBackground(KeepPositionAsync);
        if (_stack.IsWaiting) WaitForApps();
        return Task.CompletedTask;
    }

    /// <summary>Uses the GPU, or not anymore, without another process. The apps create their surfaces again. It ends when the screen has shown a picture in the new way.</summary>
    public Task UseSettingsAsync(DisplaySettings settings, CancellationToken cancellationToken) => _presenter.UseGpuAsync(settings.UseGpu).WaitAsync(cancellationToken);

    public IAsyncEnumerable<ScreenInfo[]> WatchScreensAsync(CancellationToken cancellationToken) => _screens.WatchAsync(cancellationToken);

    public async Task<ImageFormats> GetFormatsAsync(CancellationToken cancellationToken)
    {
        await _hasLooked.Task.WaitAsync(cancellationToken);
        return _presenter.Card is { } card ? await AskAsync(card.GetFormatsAsync()).WaitAsync(cancellationToken) : new ImageFormats(null, [], [.. SurfaceTable.Formats.ToArray().Select(static format => (uint)format)]);
    }

    public Task<ISurface> CreateSurfaceAsync(SurfaceOptions options, CancellationToken cancellationToken)
    {
        // A member that a client leaves out is null, whatever its type says.
        string title = options.Title ?? "";
        if (title.Length > MaxTitleLength) title = title[..MaxTitleLength];
        ServiceCaller owner = ServiceCaller.Current;
        var surface = new Surface(this, ++_lastId, owner, title, _table.AddSurface(owner.User));
        surface.Images.OnFree = image => surface.Notify(new SurfaceEvent(FreeImage: image.Number));
        if (_presenter.Card?.Screen is { } screen) surface.Notify(new SurfaceEvent(Resized: new SurfaceSize(screen.Width, screen.Height)));
        surface.Notify(new SurfaceEvent(HasFocus: false));
        _surfaces.Add(surface);
        return Task.FromResult<ISurface>(surface);
    }

    public Task<SurfaceInfo[]> ListSurfacesAsync(CancellationToken cancellationToken) => Task.FromResult<SurfaceInfo[]>(
    [
        .. from surface in _stack.Surfaces
           let image = surface.Images.Newest
           where image is not null
           select new SurfaceInfo(surface.Id, surface.App, surface.Title, image.Width, image.Height, surface == _router.Focused, surface.ShownImages, surface.LastShown, surface.Way?.ToString()),
    ]);

    public async Task<CapturedImage> CaptureAsync(int? surface, CancellationToken cancellationToken)
    {
        await _hasLooked.Task.WaitAsync(cancellationToken);
        await _capture.WaitAsync(cancellationToken); // One picture of a large screen has 32 MiB.
        try
        {
            DisplayCard card = _presenter.Card ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "The machine has no screen.");
            if (surface is { } id)
            {
                AppImage image = _stack.Surfaces.FirstOrDefault(item => item.Id == id)?.Images.Newest ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no surface {id} with an image.");
                return await CopyAsync(card, image, image.Width, image.Height, pointer: null);
            }
            ScreenInfo screen = card.Screen ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "The machine has no screen.");
            return await CopyAsync(card, _presenter.Shown, screen.Width, screen.Height, GetPointer(_router.Focused));
        }
        finally
        {
            _capture.Release();
        }

        static async Task<CapturedImage> CopyAsync(DisplayCard card, AppImage? image, int width, int height, Pointer? pointer)
        {
            image?.Use();
            try
            {
                return await AskAsync(card.CaptureAsync(image, width, height, pointer));
            }
            finally
            {
                image?.EndUse();
            }
        }
    }

    public async Task<bool> WaitUntilQuietAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (quiet < TimeSpan.Zero || timeout < TimeSpan.Zero) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "A time cannot be negative.");
        long start = _context.Time.GetTimestamp();
        while (true)
        {
            TimeSpan missing = quiet - _presenter.QuietTime;
            if (missing <= TimeSpan.Zero) return true;
            TimeSpan left = timeout - _context.Time.GetElapsedTime(start);
            if (left <= TimeSpan.Zero) return false;

            // A timer has whole milliseconds.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(Math.Min(missing.TotalMilliseconds, left.TotalMilliseconds))), _context.Time, cancellationToken);
        }
    }

    /// <summary>For <see cref="Surface"/>: makes the images of one call known to the card, which has to be the same one for all of them.</summary>
    /// <exception cref="JsonRpcException">The display cannot show one of them. With <see cref="JsonRpcErrorCodes.Unavailable"/>, the surface has to end.</exception>
    internal async Task PrepareAsync(AppImage[] images, CancellationToken cancellationToken)
    {
        if (Array.TrueForAll(images, static image => image.Memory == ImageMemory.SharedMemory)) return;
        await _hasLooked.Task.WaitAsync(cancellationToken);
        DisplayCard card = _presenter.Card ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The machine has no screen, so the display only takes shared memory.");
        int changes = _imageChanges;
        foreach (AppImage image in images)
        {
            if (image.Memory == ImageMemory.SharedMemory) continue;
            string? reason;
            await _preparation.WaitAsync(cancellationToken); // The next picture waits for one image at most, however many the apps bring.
            try
            {
                CheckImages(); // A different card can have taken over while this image waited for its turn.
                reason = await AskAsync(card.PrepareAsync(image));
            }
            finally
            {
                // A test of the card runs on the loop, so everybody else gets a turn before the next one.
                await Task.Run(static () => { }, CancellationToken.None);
                _preparation.Release();
            }
            CheckImages();
            if (reason is not null) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, reason);
        }

        void CheckImages()
        {
            if (changes != _imageChanges) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The display can show other images now than a moment ago. Create the surface again.");
        }
    }

    /// <summary>For <see cref="Surface"/>: waits until an image is finished.</summary>
    internal ValueTask WaitUntilFinishedAsync(AppImage image, OwnedFd? rendered, CancellationToken cancellationToken) => _machine.WaitUntilFinishedAsync(image, rendered, cancellationToken);

    /// <summary>
    /// For <see cref="Surface"/>: it has other images, or one of them is finished. A surface is only in the order while it has something to show. Otherwise an app could take back its first image before
    /// the screen shows it, and be in front of all others with nothing.
    /// </summary>
    internal void OnImagesChanged(Surface surface)
    {
        bool hasPicture = surface.HasNewImage || surface.Images.Current is not null;
        if (hasPicture != _stack.Surfaces.Contains(surface))
        {
            if (hasPicture) _stack.Add(surface, surface.App);
            else _stack.Remove(surface);
            OnOrderChanged();
        }
        else if (surface == _stack.Front)
        {
            _presenter.OnImage();
        }
    }

    /// <summary>For <see cref="Surface"/>: it has another cursor.</summary>
    internal void OnCursorChanged(Surface surface)
    {
        if (surface == _router.Focused) _pointer.OnChanged();
    }

    /// <summary>For <see cref="Surface"/>: it has ended.</summary>
    internal void Remove(Surface surface)
    {
        _surfaces.Remove(surface);
        _router.Remove(surface);
        _pointer.OnChanged();
        if (_stack.Remove(surface)) OnOrderChanged();
    }

    private void ShowNextSurface()
    {
        _stack.BringNextToFront();
        OnOrderChanged();
    }

    private void OnOrderChanged()
    {
        _presenter.Refresh();
        _order.Value = string.Join('\n', _stack.Apps);
    }

    /// <summary>From the presenter: the keys go to what somebody sees in front of the screen. A surface that the card cannot show does not get them.</summary>
    private void OnShown(Surface? surface)
    {
        _router.Focus(surface is { HasEnded: false } ? surface : null);
        _pointer.OnChanged(); // It can also be the first picture of the screen, and before it the card shows no pointer.
    }

    private void OnPointerMoved()
    {
        if (_position is not null) _position.Value = _router.Pointer;
        _pointer.OnChanged();
    }

    /// <summary>Gets where the pointer is, and how it looks over a surface. Where no surface is, it is the arrow.</summary>
    private Pointer? GetPointer(Surface? surface)
    {
        if (_router.Pointer is not { } position || _presenter.Card?.Screen is not { } screen) return null;
        PointerPicture? picture = surface is null ? PointerPicture.Get(CursorShape.Arrow, screen.Height) : surface.GetCursor(screen.Height);
        return picture is null ? null : new Pointer(position.X, position.Y, picture);
    }

    /// <summary>From the presenter of the pointer: the CPU has to draw it, and it can only draw into a copy of an image.</summary>
    private void OnPointerRefused()
    {
        _imageChanges++; // Also invalidate GPU images whose attachment is still in progress.
        Log.Warn($"The card {_presenter.Card!.ToString()} does not take the picture of the pointer. From now on, the CPU draws it into each picture of the screen.");
        EndSurfaces(GetSurfacesOfAGpu(), new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The display only copies images in shared memory from now on, because the card does not draw the cursor. Create the surface again."));
    }

    /// <summary>From the presenter, between two pictures. After it, an app asks again which images the display can show.</summary>
    private void OnGpuChanged(bool usesGpu)
    {
        _imageChanges++;
        Log.Info(usesGpu ? "The display can use the GPU from now on." : "The display does not use the GPU anymore.");
        if (usesGpu) EndSurfaces([.. _surfaces], new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The display can show images of the GPU from now on. Create the surface again."));
        else EndSurfaces(GetSurfacesOfAGpu(), new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The display only copies images in shared memory from now on, because its settings turn the GPU off. Create the surface again."));
    }

    private Surface[] GetSurfacesOfAGpu() => [.. _surfaces.Where(static surface => surface.Images.HasGpuMemory)];

    /// <summary>Ends surfaces whose images cannot be shown anymore, or not in the best way. Their apps create them again, like after a crash, and get their places again.</summary>
    internal void EndSurfaces(Surface[] surfaces, JsonRpcException reason)
    {
        if (surfaces.Length == 0) return;
        foreach (Surface surface in surfaces)
        {
            _stack.KeepPlace(surface);
            surface.End(reason);
        }
        OnOrderChanged();
        WaitForApps();
    }

    /// <summary>From the presenter, between two pictures.</summary>
    private void OnCardChanged()
    {
        DisplayCard? card = _presenter.Card;
        if (card != _card)
        {
            // Only the card of before knows their images.
            EndSurfaces(GetSurfacesOfAGpu(), CreateCardChanged());
            _card = card;
            _imageChanges++;
        }

        string state = card is null ? "There is no card that can show something." : $"The card {card} has {(card.Screen is { } monitor ? $"the screen {monitor.Name} with {monitor.Width} x {monitor.Height} pixels at {monitor.RefreshRate:0.##} Hz" : "no monitor")}.";
        if (card is { Screen: not null, DrawsPointer: true }) state += " It has no cursor, so the CPU draws it into each picture.";
        if (state != _state) Log.Info(state);
        _state = state;

        ScreenInfo? before = _screens.Value.FirstOrDefault(), screen = card?.Screen;
        if (screen != before) _screens.Value = screen is null ? [] : [screen];
        if (screen is null) return;
        if ((screen.Width, screen.Height) != (before?.Width, before?.Height))
        {
            foreach (Surface surface in _surfaces.ToArray()) surface.Notify(new SurfaceEvent(Resized: new SurfaceSize(screen.Width, screen.Height)));
        }
        _router.Resize(screen.Width, screen.Height);
        _pointer.OnChanged();
    }

    private async Task WatchCardsAsync(CancellationToken stopping)
    {
        OwnedFd? kept = _context.TakeDescriptor(CardName);
        DisplayCard? card = null;
        await FollowAsync("devices", token => _devices.WatchAsync("drm", token), LookAsync, stopping);

        async Task LookAsync(DeviceEntry[] devices)
        {
            DisplayCard? found = await _machine.FindCardAsync(card, kept);
            kept = null;

            // Before the first picture, because nothing else keeps it on the screen after a crash.
            if (found is not null && found != card) await _context.KeepAsync(CardName, found.Descriptor, stopping);
            card = found;
            await _presenter.UseAsync(card).WaitAsync(stopping);
            _hasLooked.TrySetResult();
        }
    }

    private Task ReadInputAsync(CancellationToken stopping)
    {
        return FollowAsync("keyboards and mice", _input.ReadEventsAsync, Handle, stopping, _router.ReleaseAll); // The next process of their service does not know which keys were down.

        Task Handle(InputEvent happened)
        {
            _router.Handle(happened);
            return Task.CompletedTask;
        }
    }

    /// <summary>Reads what another service tells. When that service ends, it is asked again after a pause, and the picture stays meanwhile.</summary>
    private async Task FollowAsync<T>(string what, Func<CancellationToken, IAsyncEnumerable<T>> read, Func<T, Task> handle, CancellationToken stopping, Action? onEnd = null)
    {
        TimeSpan pause = TimeSpan.FromMilliseconds(100);
        while (true)
        {
            try
            {
                await foreach (T value in read(stopping))
                {
                    await handle(value);
                    pause = TimeSpan.FromMilliseconds(100);
                }
            }
            catch (JsonRpcException exception)
            {
                Log.Warn($"The {what} do not answer: {exception.Message}");
            }

            onEnd?.Invoke();
            await Task.Delay(pause, _context.Time, stopping);
            if (pause < TimeSpan.FromSeconds(10)) pause *= 2;
        }
    }

    private async Task KeepOrderAsync(CancellationToken stopping)
    {
        await foreach (string order in _order.WatchAsync(stopping))
        {
            try
            {
                using OwnedFd file = _machine.CreateFile(order);
                await _context.KeepAsync(OrderName, file, stopping);
            }
            catch (LinuxException exception)
            {
                Log.Warn($"The order of the apps is not kept for the next start: {exception.Message}");
            }
        }
    }

    private KeptPosition? OpenPosition(OwnedFd? kept)
    {
        try
        {
            return _machine.OpenPosition(kept);
        }
        catch (LinuxException exception)
        {
            Log.Warn($"The position of the pointer is not kept for the next start: {exception.Message}");
            return null;
        }
    }

    /// <summary>Gives System the memory once. Each movement then writes into it.</summary>
    private async Task KeepPositionAsync(CancellationToken stopping)
    {
        using OwnedFd file = _position!.File;
        await _context.KeepAsync(PositionName, file, stopping);
    }

    /// <summary>Gives the apps of the free places some time to come back. Another wait after this one takes over all of them.</summary>
    private void WaitForApps()
    {
        int wait = ++_lastWait;
        _context.RunInBackground(async stopping =>
        {
            await Task.Delay(ReturnTime, _context.Time, stopping);
            if (wait != _lastWait) return;
            _stack.StopWaiting();
            OnOrderChanged();
        });
    }

    /// <summary>A card can be closed while it still answers.</summary>
    private static async Task<T> AskAsync<T>(Task<T> answer)
    {
        try
        {
            return await answer;
        }
        catch (ObjectDisposedException)
        {
            throw CreateCardChanged();
        }
    }

    private static JsonRpcException CreateCardChanged() => new(JsonRpcErrorCodes.Unavailable, "The display has changed to another card. Create the surface again.");
}
