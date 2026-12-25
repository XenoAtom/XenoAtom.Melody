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
    private static readonly ConcurrentDictionary<int, long[]> s_positions = [];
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

    internal override KeptPosition OpenPosition(OwnedFd? kept)
    {
        if (test.HasNoDescriptors) throw new LinuxException(LinuxError.TooManyOpenFiles);
        return test.Position = LinuxRuntimeInfo.IsSupportedLinuxTarget ? _kernel.OpenPosition(kept) : new FakePosition(kept ?? CreateDescriptor());
    }

    private sealed class FakePosition(OwnedFd file) : KeptPosition
    {
        private readonly long[] _memory = s_positions.GetOrAdd(file.DangerousGetRawFd(), static _ => new long[1]);

        internal override OwnedFd File => file;

        protected override ref long Number => ref _memory[0];
    }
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

    /// <summary>Gets whether the card can use its GPU. Otherwise it takes only shared memory.</summary>
    internal bool UsesGpu { get; private set; } = true;

    /// <summary>Gets or sets what each <see cref="PrepareAsync"/> waits for.</summary>
    internal Task Preparation { get; set; } = Task.CompletedTask;

    /// <summary>Gets how many images the card has prepared at the same time.</summary>
    internal int MostPreparations { get; private set; }

    internal bool PreparedAfterDisposal { get; private set; }

    private int _preparations;
    private bool _isSettingPointer, _isShowing;

    /// <summary>Gets or sets whether the pointer has to be in each picture.</summary>
    internal bool HasNoPointer { get; set; }

    /// <summary>Gets or sets whether the card does not take the next pointer, although it has one.</summary>
    internal bool RefusesPointer { get; set; }

    /// <summary>Gets or sets whether the next pointer is for a screen that is replaced meanwhile.</summary>
    internal bool LosesScreen { get; set; }

    internal bool IsDisposed { get; private set; }

    /// <summary>Gets each pointer that the card has got: for itself, or for a picture with <see cref="HasNoPointer"/>. It is <see langword="null"/> when the pointer was hidden.</summary>
    internal ConcurrentQueue<Pointer?> Pointers { get; } = [];

    /// <summary>Gets the pointer of the last capture.</summary>
    internal Pointer? Captured { get; private set; }

    internal override OwnedFd Descriptor => _descriptor;

    internal override ScreenInfo? Screen => _screen;

    internal override bool DrawsPointer => HasNoPointer;

    internal override Pointer? Pointer => HasNoPointer ? null : Pointers.LastOrDefault();

    /// <summary>Waits for the next picture.</summary>
    /// <returns>The user and the number of the image, or zeros for a black screen.</returns>
    internal async Task<(uint User, int Image)> NextAsync() => await _shown.Reader.ReadAsync().AsTask().WaitAsync(TestSurface.Timeout);

    /// <summary>Gets whether there was a picture that <see cref="NextAsync"/> has not returned.</summary>
    internal bool HasNext => _shown.Reader.Count > 0;

    /// <summary>Lets the screen show the picture that waits.</summary>
    internal void Refresh() => _refreshes.Release();

    internal override void AllowGpu(bool isAllowed)
    {
        Assert.IsFalse(_isShowing);
        UsesGpu = isAllowed;
    }

    internal override void UpdateScreen() => _screen = Monitor;

    internal override Task<ImageFormats> GetFormatsAsync() => Task.FromResult(new ImageFormats(UsesGpu ? "226:128" : null, [], []));

    internal override async Task<string?> PrepareAsync(AppImage image)
    {
        PreparedAfterDisposal |= IsDisposed;
        MostPreparations = Math.Max(MostPreparations, ++_preparations);
        await Task.Yield();
        await Preparation;
        _preparations--;
        return UsesGpu ? Refusal : "There is no GPU.";
    }

    internal override Task<FramePlan> ShowAsync(AppImage? image, Pointer? pointer)
    {
        if (DrawsPointer) Pointers.Enqueue(pointer);
        else Assert.IsNull(pointer);
        OnShow?.Invoke(image);
        if (image is not null && WhyNoWay is { } reason) return Task.FromResult(new FramePlan(FrameWay.None, reason));
        Assert.IsTrue(UsesGpu || image?.Memory != ImageMemory.DmaBuf);
        _isShowing = true;
        _shown.Writer.TryWrite((image?.User ?? 0, image?.Number ?? 0));
        return Task.FromResult(new FramePlan(FrameWay.Copied, "It is a test."));
    }

    internal override async Task<TimeSpan> WaitUntilShownAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (NeverShows) throw new InvalidOperationException("The card did not say that the screen shows the picture.");
            if (IsSlow) await _refreshes.WaitAsync(cancellationToken);
            return TimeSpan.FromSeconds(1);
        }
        finally
        {
            _isShowing = false;
        }
    }

    internal override async Task<bool> SetPointerAsync(Pointer? pointer)
    {
        Assert.IsFalse(DrawsPointer || _isSettingPointer);
        _isSettingPointer = true;
        await Task.Yield();
        _isSettingPointer = false;
        if (LosesScreen) return LosesScreen = false;
        if (RefusesPointer) HasNoPointer = true;
        else Pointers.Enqueue(pointer);
        return !RefusesPointer;
    }

    internal override Task<CapturedImage> CaptureAsync(AppImage? image, int width, int height, Pointer? pointer)
    {
        Captured = pointer;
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
