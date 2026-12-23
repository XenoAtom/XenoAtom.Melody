// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>A machine without a kernel. The images have no pixels, and the test says when they are finished and shown.</summary>
/// <param name="context">The service.</param>
/// <param name="test">What the test says.</param>
internal sealed class FakeMachine(ServiceContext context, TestDisplay test) : DisplayMachine
{
    private static readonly ConcurrentDictionary<int, string> s_files = [];
    private static int s_number = 10_000;

    private readonly DrmMachine _kernel = new(context);

    /// <summary>Creates a descriptor. On Linux it has to be a real one, because each message copies it.</summary>
    internal static OwnedFd CreateDescriptor() => LinuxRuntimeInfo.IsSupportedLinuxTarget ? MemFd.Create("test"u8, MemFdFlags.CloExec).ThrowIfError("memfd") : OwnedFd.CreateForTesting(Interlocked.Increment(ref s_number), static _ => 0);

    internal override BufferInfo Inspect(OwnedFd buffer, ImageMemory memory) => new(2L << 20, FileSeals.Shrink | FileSeals.Grow, (0, 0, (ulong)buffer.DangerousGetRawFd()));

    internal override async ValueTask WaitUntilFinishedAsync(AppImage image, OwnedFd? rendered, CancellationToken cancellationToken) => await test.WaitUntilFinished(image, cancellationToken);

    internal override Task<DisplayCard?> FindCardAsync(DisplayCard? current, OwnedFd? kept)
    {
        test.HasKept = kept is not null;
        kept?.Dispose();
        return Task.FromResult<DisplayCard?>(test.Card);
    }

    internal override OwnedFd CreateFile(string text)
    {
        if (test.HasNoDescriptors) throw new LinuxException(LinuxError.TooManyOpenFiles);
        OwnedFd file;
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            file = _kernel.CreateFile(text);
        }
        else
        {
            file = CreateDescriptor();
            s_files[file.DangerousGetRawFd()] = text;
        }
        test.LastFile = new WrittenFile(text, file);
        return file;
    }

    internal override string ReadFile(OwnedFd file) => LinuxRuntimeInfo.IsSupportedLinuxTarget ? _kernel.ReadFile(file) : s_files[file.DangerousGetRawFd()];
}

/// <summary>A file that the service has written for its next process.</summary>
internal sealed record WrittenFile(string Text, OwnedFd File);

/// <summary>A card that shows nothing, but remembers what it would show.</summary>
internal sealed class FakeCard(ScreenInfo? screen) : DisplayCard
{
    private readonly Channel<(uint User, int Image)> _shown = Channel.CreateUnbounded<(uint, int)>();
    private readonly SemaphoreSlim _refreshes = new(0);
    private readonly OwnedFd _descriptor = FakeMachine.CreateDescriptor();
    private ScreenInfo? _screen;

    /// <summary>Gets or sets the monitor that the service sees when it looks again.</summary>
    internal ScreenInfo? Monitor { get; set; } = screen;

    /// <summary>Gets or sets whether the screen only shows a picture when the test calls <see cref="Refresh"/>.</summary>
    internal bool IsSlow { get; set; }

    /// <summary>Gets or sets whether the card takes a picture, but the screen does not show it.</summary>
    internal bool NeverShows { get; set; }

    /// <summary>Gets or sets what happens when an image shall be shown.</summary>
    internal Action<AppImage?>? OnShow { get; set; }

    /// <summary>Gets or sets why the card takes no buffer of a GPU.</summary>
    internal string? Refusal { get; set; }

    /// <summary>Gets or sets why there is no way to the screen for an image, although the card has taken it.</summary>
    internal string? WhyNoWay { get; set; }

    /// <summary>Gets how many images the card has prepared at the same time.</summary>
    internal int MostPreparations { get; private set; }

    private int _preparations;

    internal bool HasNoPointer { get; init; }

    internal bool IsDisposed { get; private set; }

    /// <summary>Gets where the card has put the pointer.</summary>
    internal ConcurrentQueue<(int X, int Y)> Pointers { get; } = [];

    internal override OwnedFd Descriptor => _descriptor;

    internal override ScreenInfo? Screen => _screen;

    internal override bool DrawsPointer => HasNoPointer;

    /// <summary>Waits for the next picture.</summary>
    /// <returns>The user and the number of the image, or zeros for a black screen.</returns>
    internal async Task<(uint User, int Image)> NextAsync() => await _shown.Reader.ReadAsync().AsTask().WaitAsync(TestSurface.Timeout);

    /// <summary>Gets whether there was a picture that <see cref="NextAsync"/> has not returned.</summary>
    internal bool HasNext => _shown.Reader.Count > 0;

    /// <summary>Lets the screen show the picture that waits.</summary>
    internal void Refresh() => _refreshes.Release();

    internal override void UpdateScreen() => _screen = Monitor;

    internal override Task<ImageFormats> GetFormatsAsync() => Task.FromResult(new ImageFormats("226:128", [], []));

    internal override async Task<string?> PrepareAsync(AppImage image)
    {
        MostPreparations = Math.Max(MostPreparations, ++_preparations);
        await Task.Yield();
        _preparations--;
        return Refusal;
    }

    internal override Task<FramePlan> ShowAsync(AppImage? image, (int X, int Y)? pointer)
    {
        if (pointer is { } position) Pointers.Enqueue(position);
        OnShow?.Invoke(image);
        if (image is not null && WhyNoWay is { } reason) return Task.FromResult(new FramePlan(FrameWay.None, reason));
        _shown.Writer.TryWrite((image?.User ?? 0, image?.Number ?? 0));
        return Task.FromResult(new FramePlan(FrameWay.Copied, "It is a test."));
    }

    internal override async Task<TimeSpan> WaitUntilShownAsync(CancellationToken cancellationToken)
    {
        if (NeverShows) throw new InvalidOperationException("The card did not say that the screen shows the picture.");
        if (IsSlow) await _refreshes.WaitAsync(cancellationToken);
        return TimeSpan.FromSeconds(1);
    }

    internal override void MovePointer(int x, int y) => Pointers.Enqueue((x, y));

    internal override Task<CapturedImage> CaptureAsync(AppImage? image, int width, int height, (int X, int Y)? pointer)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return Task.FromResult(new CapturedImage(width, height, image?.Number ?? 0, image?.User ?? 0, FakeMachine.CreateDescriptor()));
    }

    public override void Dispose() => IsDisposed = true;

    public override string ToString() => "test";
}

/// <summary>The keyboards and mice of the test.</summary>
internal sealed class FakeInput : IInput
{
    private Channel<InputEvent>? _events;
    private TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Sends events. It waits until the display reads them.</summary>
    internal async Task SendAsync(params InputEvent[] events)
    {
        await _read.Task.WaitAsync(TestSurface.Timeout);
        foreach (InputEvent item in events) _events!.Writer.TryWrite(item);
    }

    /// <summary>Ends the stream, like a service that crashes.</summary>
    internal async Task FailAsync()
    {
        await _read.Task.WaitAsync(TestSurface.Timeout);
        _read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _events!.Writer.Complete(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The keyboard is gone."));
    }

    public async IAsyncEnumerable<InputEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _events = Channel.CreateUnbounded<InputEvent>();
        _read.TrySetResult();
        await foreach (InputEvent item in _events.Reader.ReadAllAsync(cancellationToken)) yield return item;
    }

    public Task<InputDevice[]> ListDevicesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task TypeTextAsync(string text, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task PressKeysAsync(string keys, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task SetKeysAsync(string keys, bool isDown, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task MovePointerAsync(double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ClickAsync(PointerButton button, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task SetButtonAsync(PointerButton button, bool isDown, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ScrollAsync(double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Tells the display that something has changed with the cards.</summary>
/// <param name="kind">Which devices the service asks for.</param>
/// <param name="devices">Those that exist.</param>
internal sealed class FakeDevices(string kind = "drm", params DeviceEntry[] devices) : IDevices
{
    private readonly Watched<DeviceEntry[]> _state = new(devices);
    private CancellationTokenSource _failure = new();
    private int _changes;

    internal void Change() => _state.Value = [new($"/devices/{++_changes}", "drm", null, null, null, null)];

    /// <summary>Ends the stream, like a service that crashes.</summary>
    internal void Fail() => Interlocked.Exchange(ref _failure, new CancellationTokenSource()).Cancel();

    public IAsyncEnumerable<DeviceEntry> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public async IAsyncEnumerable<DeviceEntry[]> WatchAsync(string subsystem, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Assert.AreEqual(kind, subsystem);
        CancellationToken failure = _failure.Token;
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, failure);
        await using IAsyncEnumerator<DeviceEntry[]> states = _state.WatchAsync(end.Token).GetAsyncEnumerator(CancellationToken.None);
        while (true)
        {
            try
            {
                if (!await states.MoveNextAsync()) yield break;
            }
            catch (OperationCanceledException) when (failure.IsCancellationRequested)
            {
                throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The devices are gone.");
            }
            yield return states.Current;
        }
    }
}
