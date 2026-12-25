// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Graphics;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.DisplayService;

/// <summary>A card of the kernel, with its GPU.</summary>
internal sealed class DrmCard : DisplayCard
{
    /// <summary>How long a screen can need for a picture. To change its mode takes much longer than a refresh.</summary>
    private static readonly TimeSpan s_showTimeout = TimeSpan.FromSeconds(5);

    private readonly ServiceContext _context;
    private readonly DrmMachine _machine;
    private readonly ScreenCard _card;
    private readonly LoopWatch _events;
    private readonly StoppedGpus _stoppedGpus = new();
    private DrmResources? _found;
    private CardScreen? _screen;
    private bool _isGpuAllowed = true;
    private int _timesOff; // A driver that is still loading is not for the next time when the GPU is allowed.
    private Task<GpuComposer?>? _gpuStart;
    private GpuComposer? _gpu;
    private bool _hasCleanedUp;

    // One of both is on the screen, and the other one is for the next picture. They exist only while they are used.
    private readonly CardBuffer?[] _copied = new CardBuffer?[2];
    private readonly DrawnPicture?[] _drawn = new DrawnPicture?[2];
    private int _nextPicture;
    private FrameWay _way;
    private bool _usesLinearPictures;
    private bool _isDisposed;

    internal DrmCard(ServiceContext context, DrmMachine machine, ScreenCard card)
    {
        _context = context;
        _machine = machine;
        _card = card;
        _events = context.Loop.Watch(card.Descriptor);
    }

    internal override OwnedFd Descriptor => _card.Descriptor;

    internal override ScreenInfo? Screen => _screen?.Info;

    internal override bool DrawsPointer => _screen is { HasPointer: false };

    internal override Pointer? Pointer => _screen?.Pointer;

    /// <summary>Gets why only the CPU makes the pictures, or <see langword="null"/>.</summary>
    private string? WhyOnlyCopies => !_isGpuAllowed ? "The settings of the display turn the GPU off." : DrawsPointer ? "The card has no pointer of its own, so the CPU draws it into the picture." : null;

    internal bool IsAt(DrmNodeInfo node) => node.Kind == DrmNodeKind.Primary && node.DevMajor == _card.Node.DevMajor && node.DevMinor == _card.Node.DevMinor;

    /// <summary>Asks the card what it has. <see cref="UpdateScreen"/> uses the answer.</summary>
    /// <returns><see langword="true"/> if it has a monitor.</returns>
    internal async Task<bool> LookAsync()
    {
        _found = await Task.Run(_card.ReadResources);
        return CardScreen.HasMonitor(_found);
    }

    internal override void AllowGpu(bool isAllowed)
    {
        if (isAllowed == _isGpuAllowed) return;
        _isGpuAllowed = isAllowed;
        if (isAllowed) return;

        // The picture on the screen can be one of the GPU. It stays until the next one is there.
        _timesOff++;
        _gpu?.Dispose();
        _gpu = null;
        _gpuStart = null;
    }

    internal override void UpdateScreen()
    {
        if (_found is null) return;
        CardScreen? next = CardScreen.Find(_card, _found, _screen);
        _found = null;
        if (next == _screen) return;
        if (_screen is not null)
        {
            if (next is null || !next.HasSameOutput(_screen)) _screen.TurnOff();
            _screen.Dispose();
        }
        _screen = next;
        DisposePictures();
    }

    internal override async Task<ImageFormats> GetFormatsAsync()
    {
        uint[] shared = [.. SurfaceTable.Formats.ToArray().Select(static format => (uint)format)];
        GpuComposer? gpu = WhyOnlyCopies is null ? await GetGpuAsync() : null;
        if (WhyOnlyCopies is not null) return new ImageFormats(null, [], shared);
        FormatModifiers[] formats =
        [
            .. from format in SurfaceTable.Formats.ToArray()
               let direct = _screen?.Formats.GetModifiersForFormat(DrmPixelFormatInfo.GetOpaque(format)) ?? []
               let composed = gpu?.Formats.GetValueOrDefault(format) ?? []
               where direct.Length + composed.Length > 0
               select new FormatModifiers((uint)format, direct, composed),
        ];
        string? node = gpu is not null && _card.Node is { PairedRenderMajor: { } major, PairedRenderMinor: { } minor } ? $"{major}:{minor}" : null;
        return new ImageFormats(node, formats, shared);
    }

    internal override async Task<string?> PrepareAsync(AppImage image)
    {
        if (WhyOnlyCopies is null && image.OnCard is null && _screen is { } screen && (image.Width, image.Height) == (screen.Info.Width, screen.Info.Height)
            && screen.Formats.Contains(DrmPixelFormatInfo.GetOpaque(image.Format), image.Modifier) && _card.TryAddFramebuffer(image) is { } framebuffer)
        {
            if (screen.CanShow(framebuffer)) image.OnCard = new DirectImage(framebuffer);
            else framebuffer.Dispose();
        }

        FramePlan plan = Plan(image);
        if (plan.Way != FrameWay.None || WhyOnlyCopies is not null) return plan.Way == FrameWay.None ? plan.Reason : null;
        string? reason = await ImportAsync(image);
        return Plan(image) is { Way: FrameWay.None } refused ? reason ?? refused.Reason : null;
    }

    internal override async Task<FramePlan> ShowAsync(AppImage? image, Pointer? pointer)
    {
        FramePlan plan = Plan(image);
        if (plan.Way == FrameWay.Direct)
        {
            var direct = (DirectImage)image!.OnCard!;
            if (await TryShowAsync(direct.Framebuffer))
            {
                _way = FrameWay.Direct;
                return plan;
            }

            // The card can need more for a commit than for its test, or the monitor has changed. The framebuffer can still be on the screen, so it stays until the image ends.
            direct.IsRefused = true;
            plan = Plan(image);
        }

        if (plan.Way == FrameWay.None && image is not null && WhyOnlyCopies is null && await ImportAsync(image) is null) plan = Plan(image);
        switch (plan.Way)
        {
            case FrameWay.Copied:
                await ShowCopyAsync(image, pointer);
                break;
            case FrameWay.Drawn:
                await ShowDrawnAsync(image!);
                break;
        }
        return plan;
    }

    internal override async Task<TimeSpan> WaitUntilShownAsync(CancellationToken cancellationToken)
    {
        TimeSpan time;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(s_showTimeout);
            try
            {
                while (!_screen!.TryReadShown(out time)) await _events.WaitAsync(EpollEvents.In, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The card did not say in {s_showTimeout.TotalSeconds:0} seconds that the screen {_screen!.Info.Name} shows the picture.");
            }
        }

        // Only now the picture of before is free. When the screen shows a picture too late, the next try draws the same one again.
        _nextPicture ^= 1;

        // The pictures of another way are not on the screen anymore.
        if (_way != FrameWay.Copied) DisposeCopied();
        if (_way != FrameWay.Drawn) DisposeDrawn();
        if (!_hasCleanedUp)
        {
            _hasCleanedUp = true;
            (int framebuffers, int buffers) = _card.RemoveLeftovers();
            if (framebuffers + buffers > 0) _context.Log.Info($"Removed {framebuffers} framebuffers and {buffers} buffers of the process before.");
        }
        return time;
    }

    internal override async Task<bool> SetPointerAsync(Pointer? pointer) => _screen is not { } screen || await Task.Run(() => screen.SetPointer(pointer)); // Some drivers wait there for the screen.

    internal override async Task<CapturedImage> CaptureAsync(AppImage? image, int width, int height, Pointer? pointer)
    {
        int stride = width * 4;
        OwnedFd file = MemFd.Create("picture"u8, MemFdFlags.CloExec | MemFdFlags.AllowSealing).ThrowIfError("create a memory file");
        try
        {
            using (MemoryMapping memory = Map(file, (long)stride * height))
            {
                if (image is { Memory: ImageMemory.DmaBuf }) await ReadWithGpuAsync(image, width, height, memory, stride);
                else await Task.Run(() => Copy(image, memory.AsSpan(), stride, width, height));
                pointer?.DrawOver(memory.AsSpan(), stride, width, height);
            }
            Seal(file);
            return new CapturedImage(width, height, stride, (uint)DrmPixelFormat.Xrgb8888, file);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        static MemoryMapping Map(OwnedFd file, long size)
        {
            using FdLease lease = file.Borrow();
            LinuxIO.Ftruncate(lease.Fd, size).ThrowIfError("give a memory file its size");
            return LinuxIO.MapOwned((nuint)size, MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, lease.Fd, 0).ThrowIfError("map a memory file");
        }

        static void Seal(OwnedFd file)
        {
            using FdLease lease = file.Borrow();
            MemFd.AddSeals(lease.Fd, FileSeals.Shrink | FileSeals.Grow | FileSeals.Write | FileSeals.Seal).ThrowIfError("seal a memory file");
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _isDisposed = true;
        _events.Dispose();
        DisposePictures();
        _screen?.Dispose();
        _card.Dispose();
        _gpu?.Dispose();
    }

    /// <inheritdoc />
    public override string ToString() => $"{_card.Node.DevicePath} ({_card.Node.DriverName})";

    private FramePlan Plan(AppImage? image) => FramePlanner.Choose(
        new PlannedScreen(_screen?.Info.Width ?? 0, _screen?.Info.Height ?? 0, _screen?.Formats ?? DrmFormatModifierSet.Empty) { OnlyCopies = WhyOnlyCopies },
        image is null ? null : new PlannedImage(image.Memory, image.Width, image.Height, image.Format, image.Modifier) { IsOnCard = image.OnCard is DirectImage { IsRefused: false }, IsOnGpu = image.OnGpu is GpuImage known && known.IsFrom(_gpu) });

    private async Task ShowCopyAsync(AppImage? image, Pointer? pointer)
    {
        (int width, int height) = (_screen!.Info.Width, _screen.Info.Height);
        CardBuffer picture = _copied[_nextPicture] ??= _card.CreateBuffer(width, height);
        await Task.Run(() =>
        {
            Copy(image, picture.Pixels, picture.Stride, width, height);
            pointer?.DrawOver(picture.Pixels, picture.Stride, width, height);
        });
        if (!await TryShowAsync(picture.Framebuffer)) throw new InvalidOperationException($"The screen {_screen.Info.Name} refuses a picture of its own card.");
        _way = FrameWay.Copied;
    }

    private async Task ShowDrawnAsync(AppImage image)
    {
        GpuComposer gpu = (await GetGpuAsync())!;
        try
        {
            while (true)
            {
                DrawnPicture? picture = _drawn[_nextPicture];
                if (picture?.Picture.IsFrom(gpu) != true)
                {
                    picture?.Dispose();
                    _drawn[_nextPicture] = null;
                    _drawn[_nextPicture] = picture = await CreatePictureAsync(gpu, _screen!);
                }
                if (!await gpu.DrawAsync((GpuImage)image.OnGpu!, picture.Picture, _machine.DrawTimeout)) throw OnGpuTooSlow(gpu, image);
                if (await TryShowAsync(picture.Framebuffer)) break;
                if (_usesLinearPictures) throw new InvalidOperationException($"The screen {_screen!.Info.Name} refuses the pictures of {gpu.Name}.");

                // What the card can read is not always what it can show.
                _usesLinearPictures = true;
                picture.Dispose();
                _drawn[_nextPicture] = null;
            }
        }
        catch (GraphicsException exception)
        {
            throw OnGpuFailed(gpu, image, exception);
        }
        _way = FrameWay.Drawn;
    }

    private async Task<DrawnPicture> CreatePictureAsync(GpuComposer gpu, CardScreen screen)
    {
        (int width, int height) = (screen.Info.Width, screen.Info.Height);
        if (!_usesLinearPictures && screen.Formats.GetModifiersForFormat(DrmPixelFormat.Xrgb8888) is { Length: > 0 } modifiers)
        {
            try
            {
                GpuPicture picture = await gpu.CreatePictureAsync(width, height, modifiers);
                if (_card.TryAddFramebuffer(picture) is { } framebuffer) return new DrawnPicture(picture, framebuffer);
                picture.Dispose();
            }
            catch (GraphicsException) when (!gpu.IsLost)
            {
            }
        }

        // The GPU draws into a buffer of the card.
        _usesLinearPictures = true;
        CardBuffer buffer = _card.CreateBuffer(width, height);
        try
        {
            OwnedFd shared = buffer.TryShare() ?? throw new InvalidOperationException($"The card {this} does not share its buffers with the GPU.");
            return new DrawnPicture(await gpu.ImportPictureAsync(shared, width, height, buffer.Stride), buffer.Framebuffer, buffer);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>Brings a picture to the screen at the next refresh.</summary>
    /// <returns><see langword="false"/> if the screen cannot show it.</returns>
    private async Task<bool> TryShowAsync(CardFramebuffer framebuffer)
    {
        long start = _context.Time.GetTimestamp();
        while (true)
        {
            switch (_screen!.Show(framebuffer))
            {
                case CommitResult.Done:
                    return true;
                case CommitResult.Refused:
                    return false;
            }

            // A picture of the process before is still on its way.
            if (_context.Time.GetElapsedTime(start) > s_showTimeout) throw new InvalidOperationException($"The screen {_screen.Info.Name} is busy and does not take a picture.");
            await Task.Delay(TimeSpan.FromMilliseconds(5), _context.Time);
        }
    }

    /// <summary>Makes an image known to the GPU.</summary>
    /// <returns>Why the GPU does not take it, or <see langword="null"/> if it does.</returns>
    private async Task<string?> ImportAsync(AppImage image)
    {
        image.Use();
        try
        {
            for (bool isAgain = false; ; isAgain = true)
            {
                // Another image of the app can have stopped the GPU meanwhile.
                if (_stoppedGpus.WaitsFor(image.User)) return "The GPU of the display still waits for an earlier image of this app.";
                if (await GetGpuAsync() is not { } gpu) return "The display has no GPU that can draw the image, and the screen cannot read it itself.";
                if (image.OnGpu is GpuImage known && known.IsFrom(gpu)) return null;
                try
                {
                    GpuImage imported = await gpu.ImportAsync(image);
                    image.OnGpu?.Dispose();
                    image.OnGpu = imported;
                }
                catch (GraphicsException exception)
                {
                    if (gpu.IsLost) OnGpuFailed(gpu, image, exception);

                    // While it waited, the image of another app has stopped the GPU.
                    if (!gpu.IsLost || isAgain) return $"The GPU of the display does not take the image: {exception.Message}";
                }
            }
        }
        finally
        {
            image.EndUse();
        }
    }

    private async Task ReadWithGpuAsync(AppImage image, int width, int height, MemoryMapping memory, int stride)
    {
        if (await ImportAsync(image) is { } reason) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, reason);
        GpuComposer gpu = await GetGpuAsync() ?? throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The display does not use its GPU anymore.");
        try
        {
            if (!await gpu.ReadAsync((GpuImage)image.OnGpu!, width, height, (y, line) => line.CopyTo(memory.AsSpan()[(y * stride)..]), _machine.DrawTimeout)) throw OnGpuTooSlow(gpu, image);
        }
        catch (GraphicsException exception)
        {
            throw OnGpuFailed(gpu, image, exception);
        }
    }

    private static void Copy(AppImage? image, Span<byte> target, int stride, int width, int height)
    {
        try
        {
            CpuComposer.Copy(image, target, stride, width, height);
        }
        catch (IOException exception)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, exception.Message, exception);
        }
    }

    /// <summary>Loads the driver of the GPU the first time. The display works without it.</summary>
    private async Task<GpuComposer?> GetGpuAsync()
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (!_isGpuAllowed || (_gpuStart is null && _stoppedGpus.IsFull)) return null;
            Task<GpuComposer?> start = _gpuStart ??= StartGpuAsync();
            GpuComposer? gpu = await start;

            // Meanwhile, the settings can have turned the GPU off, and on again.
            if (start == _gpuStart) return gpu;
        }
    }

    private async Task<GpuComposer?> StartGpuAsync()
    {
        int timesOff = _timesOff;
        string? reason = _machine.IsSoftwareGpuAllowed ? null : GpuComposer.WhyNoGpu(_card.Node);
        try
        {
            if (reason is null)
            {
                long start = _context.Time.GetTimestamp();
                GpuComposer gpu = await GpuComposer.StartAsync(_card.Node, _machine.IsSoftwareGpuAllowed);
                reason = await WhyNotForScreenAsync(gpu);
                if (reason is null && !_isDisposed && timesOff == _timesOff)
                {
                    _context.Log.Info($"The GPU is {gpu.Name}. Its driver was loaded in {_context.Time.GetElapsedTime(start).TotalMilliseconds:0} ms.");
                    return _gpu = gpu;
                }
                gpu.Dispose();
                ObjectDisposedException.ThrowIf(_isDisposed, this);
            }
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            reason = exception.Message;
        }
        if (timesOff == _timesOff) _context.Log.Info($"The display uses no GPU. {reason}");
        return null;
    }

    /// <summary>Tries whether the screen can show what the GPU draws. Otherwise an app would get this error with each of its images, and not once with the reason.</summary>
    private async Task<string?> WhyNotForScreenAsync(GpuComposer gpu)
    {
        try
        {
            while (!_isDisposed && _screen is { } screen)
            {
                bool isLinear = _usesLinearPictures;
                using DrawnPicture picture = await CreatePictureAsync(gpu, screen);
                if (screen != _screen) continue;
                if (screen.CanShow(picture.Framebuffer)) return null;
                if (isLinear) return $"The screen {screen.Info.Name} cannot show what {gpu.Name} draws.";
                _usesLinearPictures = true;
            }
            return null;
        }
        catch (Exception exception) when (exception is GraphicsException or InvalidOperationException and not ObjectDisposedException)
        {
            return $"{gpu.Name} cannot draw for the screen: {exception.Message}";
        }
    }

    /// <summary>After a reset of the GPU, everything that it knew is gone. The surface that was drawn ends, because its image can be the reason. For the others, the next picture starts the GPU again.</summary>
    private JsonRpcException OnGpuFailed(GpuComposer gpu, AppImage image, GraphicsException exception)
    {
        if (gpu == _gpu) _context.Log.Error(exception, "The GPU has failed.");
        if (gpu.IsLost) Replace(gpu, image);
        return new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The GPU of the display has failed. Create the surface again.", exception);
    }

    /// <summary>An app can let the GPU wait for its image after the display has looked at it. Only its own surface ends.</summary>
    private JsonRpcException OnGpuTooSlow(GpuComposer gpu, AppImage image)
    {
        Replace(gpu, image);
        return new JsonRpcException(JsonRpcErrorCodes.DeadlineExceeded, $"The GPU did not finish the image in {_machine.DrawTimeout.TotalSeconds:0} seconds.");
    }

    /// <summary>Lets the next image start the GPU again.</summary>
    private void Replace(GpuComposer gpu, AppImage image)
    {
        if (gpu != _gpu) return;
        gpu.Dispose();
        _stoppedGpus.Add(image.User, () => gpu.HasEnded);
        _gpu = null;
        _gpuStart = null;
    }

    private void DisposePictures()
    {
        DisposeCopied();
        DisposeDrawn();
    }

    private void DisposeCopied()
    {
        foreach (ref CardBuffer? picture in _copied.AsSpan())
        {
            picture?.Dispose();
            picture = null;
        }
    }

    private void DisposeDrawn()
    {
        foreach (ref DrawnPicture? picture in _drawn.AsSpan())
        {
            picture?.Dispose();
            picture = null;
        }
    }

    /// <summary>The image of an app that the screen can read itself.</summary>
    private sealed class DirectImage(CardFramebuffer framebuffer) : IDisposable
    {
        internal CardFramebuffer Framebuffer => framebuffer;

        /// <summary>Gets or sets whether the card did not show it, although a test was good.</summary>
        internal bool IsRefused { get; set; }

        public void Dispose() => framebuffer.Dispose();
    }

    /// <summary>A picture that the GPU draws.</summary>
    /// <param name="picture">What the GPU knows of it.</param>
    /// <param name="framebuffer">What the card knows of it.</param>
    /// <param name="buffer">The buffer of the card, if it is not one of the GPU.</param>
    private sealed class DrawnPicture(GpuPicture picture, CardFramebuffer framebuffer, CardBuffer? buffer = null) : IDisposable
    {
        internal GpuPicture Picture => picture;

        internal CardFramebuffer Framebuffer => framebuffer;

        public void Dispose()
        {
            picture.Dispose();
            if (buffer is not null) buffer.Dispose();
            else framebuffer.Dispose();
        }
    }
}
