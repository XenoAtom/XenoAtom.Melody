// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Graphics;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.Surfaces.Tests;

/// <summary>Both swapchains with real memory, whose pixels the display compares. They need Linux, and <see cref="MelodySwapchain"/> a driver of Vulkan too.</summary>
[TestClass]
[DoNotParallelize] // The tests count the descriptors and the memory of the process.
public sealed class SwapchainTests
{
    private const string MemoryName = "melody-surface";

    private static readonly TimeSpan s_timeout = TestScreen.Timeout;

    public required TestContext TestContext { get; init; }

    [TestInitialize]
    public void Initialize() => LinuxOnly.Require();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Images_HaveThePixelsOfTheApp_AlsoAfterAnotherSize(bool usesGpu)
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay { Size = new(65, 47) });
        using var painter = Painter.Create(screen.Surface, usesGpu);
        for (uint i = 1; i <= 5; i++) await VerifyFrameAsync(screen, painter, 0x102030 * i);

        FakeSurface surface = screen.Display.Surface!;
        uint[] before = surface.Shown!.Pixels;
        foreach (SurfaceSize size in new SurfaceSize[] { new(130, 20), new(1, 1), new(1280, 800) })
        {
            screen.Display.Size = size;
            await WaitForResizeAsync(screen.Surface);
            Assert.AreEqual(size, screen.Surface.Size);

            // The screen keeps the old image until the app has drawn a new one.
            CollectionAssert.AreEqual(before, surface.Shown.Pixels);
            await VerifyFrameAsync(screen, painter, 0xFF8001);
            await VerifyFrameAsync(screen, painter, 0x0180FF);
            await VerifyFrameAsync(screen, painter, 0x334455);
            before = surface.Shown.Pixels;
            Assert.HasCount(size.Width * size.Height, before);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restart_DuringAFrame_ShowsTheOldImageAndThenTheFrame(bool usesGpu)
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        using var painter = Painter.Create(screen.Surface, usesGpu);
        await VerifyFrameAsync(screen, painter, 0x112233);

        await painter.BeginAsync();
        await screen.Display.RestartAsync();
        await VerifyScreenAsync(screen, 0x112233);
        painter.End(0x445566);
        await VerifyScreenAsync(screen, 0x445566);
        await VerifyFrameAsync(screen, painter, 0x778899);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restart_WithADisplayThatRefusesTheImages_GivesItNewOnes(bool usesGpu)
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        using var painter = Painter.Create(screen.Surface, usesGpu);
        await VerifyFrameAsync(screen, painter, 0x112233);
        await painter.BeginAsync();
        int isRefusing = 1;
        screen.Display.Refuse = _ => Interlocked.Exchange(ref isRefusing, 0) == 1 ? "not these" : null;
        await screen.Display.RestartAsync();
        await WaitForResizeAsync(screen.Surface);

        painter.End(0x445566); // Nobody sees it.
        await VerifyFrameAsync(screen, painter, 0x778899);
        Assert.HasCount(1, screen.Display.Surface!.Presented);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisplayWithOtherFormats_GetsTheLastImage_AndThenOthersOfTheGpu(bool usesGpu)
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        using var painter = Painter.Create(screen.Surface, usesGpu);
        await VerifyFrameAsync(screen, painter, 0x112233);
        screen.Display.Formats = new ImageFormats(null, [], [FakeDisplay.Xr24, 0x34325241]);
        await screen.Display.RestartAsync();
        await VerifyScreenAsync(screen, 0x112233);
        await VerifyFrameAsync(screen, painter, 0x445566);
        await VerifyFrameAsync(screen, painter, 0x778899);

        // Only an app of the GPU can have better images now.
        Assert.AreEqual(usesGpu ? 2 : 1, screen.Display.Surface!.AttachCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManyRestarts_LeaveNoDescriptorAndNoMemory(bool usesGpu)
    {
        // The first one loads and creates what stays until the end of the process.
        await RunAsync(restarts: 20);
        string[] descriptors = LinuxOnly.GetDescriptors();
        long memory = await RunAsync(restarts: 1000);
        TestContext.WriteLine($"The private memory grew by {memory / 1024} KiB during 1000 restarts.");
        Assert.IsLessThan(16 << 20, memory);

        string[] left = [];
        for (int i = 0; i < 100; i++)
        {
            left = [.. LinuxOnly.GetDescriptors().Except(descriptors)];
            if (left.Length == 0) break;
            await Task.Delay(20);
        }
        Assert.IsEmpty(left, string.Join(", ", left));
        Assert.AreEqual(0, CountMappings());

        async Task<long> RunAsync(int restarts)
        {
            await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay { IsAutomatic = true });
            using var painter = Painter.Create(screen.Surface, usesGpu);
            long start = 0;
            for (int i = 0; i < restarts; i++)
            {
                if (i == restarts / 10) start = GetPrivateMemory();
                if (i % 10 == 5) screen.Display.Size = new SurfaceSize(64 + i % 4, 48);

                // The fourth one needs one that the display has shown and freed, so the next connection has no delay. It is on its way when the display ends.
                for (uint k = 0; k < 4; k++)
                {
                    await painter.BeginAsync();
                    painter.End(k * 0x010101);
                }
                await screen.Display.RestartAsync();
            }

            // The display disposes the surface of an ended connection a moment later.
            await screen.Display.WaitForAsync(() => screen.Display.OpenCount == 1);
            await screen.Display.WaitForAsync(() => screen.Display.Surface!.AttachCount == 1);

            // Three images of the app and the same ones of the display.
            Assert.IsLessThanOrEqualTo(6 + 1, CountMappings());
            return GetPrivateMemory() - start;
        }
    }

    [TestMethod]
    public async Task PixelFrame_EndsWithPresent()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        using var swapchain = new PixelSwapchain(screen.Surface);
        Assert.ThrowsExactly<InvalidOperationException>(swapchain.Present);
        PixelFrame unused = (await swapchain.BeginAsync())!;
        PixelFrame frame = (await swapchain.BeginAsync())!;
        Assert.ThrowsExactly<InvalidOperationException>(() => unused.Pixels.Clear());
        Assert.AreEqual(64 * 48, frame.Pixels.Length);
        Assert.AreEqual((64, 48), (frame.Width, frame.Height));
        swapchain.Present();
        Assert.ThrowsExactly<InvalidOperationException>(() => frame.Pixels.Clear());
        Assert.ThrowsExactly<InvalidOperationException>(swapchain.Present);

        swapchain.Dispose();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await swapchain.BeginAsync());

        // The last image is still there for a new display.
        await screen.Display.RestartAsync();
        await VerifyScreenAsync(screen, 0);
    }

    [TestMethod]
    public async Task Fence_IsSentWithTheFrame()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        using GraphicsDevice device = CreateDevice(screen.Surface);
        TestContext.WriteLine($"{device.Adapter}, {device.Adapter.DriverName} {device.Adapter.DriverInfo}, features {device.Features}");
        using var swapchain = new MelodySwapchain(device, screen.Surface);
        bool hasFences = device.Adapter.GetExternalSemaphoreProperties(SemaphoreKind.Binary, ExternalSemaphoreHandleType.SyncFd).IsExportable;
        TestContext.WriteLine($"The driver has sync files: {hasFences}");

        Assert.AreEqual(SwapchainStatus.Success, swapchain.Acquire());
        swapchain.Present();
        FakeSurface surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Waiting.Count > 0);
        if (!hasFences) Assert.IsNull(surface.Waiting.Peek().Rendered);
        await surface.Waiting.Peek().WaitUntilRenderedAsync().WaitAsync(s_timeout);
        surface.Show();
    }

    [TestMethod]
    public async Task ResizeAndDispose_WithAFrameThatIsNotPresented()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        using GraphicsDevice device = CreateDevice(screen.Surface);
        using (var swapchain = new MelodySwapchain(device, screen.Surface))
        {
            Assert.AreEqual(SwapchainStatus.Success, swapchain.Acquire());
            swapchain.Resize(5, 5);
            Assert.AreEqual((64u, 48u), (swapchain.Width, swapchain.Height));
            for (int i = 0; i < 5; i++)
            {
                Assert.AreEqual(SwapchainStatus.Success, swapchain.Acquire());
                swapchain.Present();
                await screen.Display.WaitForAsync(() => screen.Display.Surface!.Waiting.Count > 0);
                await screen.Display.Surface!.Waiting.Peek().WaitUntilRenderedAsync();
                screen.Display.Surface.Show();
            }
            Assert.AreEqual(SwapchainStatus.Success, swapchain.Acquire());
        }
    }

    private static GraphicsDevice CreateDevice(AppSurface surface)
    {
        // A machine can have no Vulkan, or only its loader. The run on Melody's kernel accepts neither.
        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad("libvulkan.so.1", out _)) Assert.Inconclusive("Needs Vulkan.");
        try
        {
            return AppGraphics.CreateDevice(surface);
        }
        catch (GraphicsException exception) when (exception.Message.Contains("VK_ERROR_INCOMPATIBLE_DRIVER", StringComparison.Ordinal))
        {
            Assert.Inconclusive("Needs a driver of Vulkan.");
            throw;
        }
    }

    private static async Task WaitForResizeAsync(AppSurface surface)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        await foreach (SurfaceEvent surfaceEvent in surface.ReadEventsAsync(timeout.Token))
        {
            if (surfaceEvent.Resized is not null) return;
        }
    }

    [TestMethod]
    public async Task Begin_BehindAnotherApp_EndsOnceForEachEvent()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        using var swapchain = new PixelSwapchain(screen.Surface);
        for (int i = 0; i < 3; i++)
        {
            Assert.IsNotNull(await swapchain.BeginAsync());
            swapchain.Present(); // The test never shows them.
        }
        for (int i = 0; i < 2; i++)
        {
            Task<PixelFrame?> next = swapchain.BeginAsync().AsTask();
            Assert.IsFalse(next.IsCompleted);
            screen.Display.Surface!.Send(new SurfaceEvent(CloseRequested: true));
            Assert.IsNull(await next.WaitAsync(s_timeout));
        }

        Assert.IsTrue(screen.Surface.TryReadEvent(out SurfaceEvent? surfaceEvent));
        Assert.AreEqual(new SurfaceEvent(CloseRequested: true), surfaceEvent);
        Assert.IsFalse(screen.Surface.TryReadEvent(out _));
    }

    private static async Task VerifyFrameAsync(TestScreen screen, Painter painter, uint color)
    {
        await painter.BeginAsync();
        painter.End(color);
        await VerifyScreenAsync(screen, color);
    }

    /// <summary>Shows the image that waits, and compares all of it.</summary>
    private static async Task VerifyScreenAsync(TestScreen screen, uint color)
    {
        FakeSurface surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Waiting.Count > 0);
        await surface.Waiting.Peek().WaitUntilRenderedAsync().WaitAsync(s_timeout);
        surface.Show();
        SurfaceSize size = screen.Display.Size;
        FakeImage shown = surface.Shown!;
        Assert.AreEqual(size, new SurfaceSize(shown.Description.Width, shown.Description.Height));
        int wrong = shown.Pixels.AsSpan().IndexOfAnyExcept(color);
        if (wrong >= 0) Assert.Fail($"The pixel {wrong % size.Width}, {wrong / size.Width} is {shown.Pixels[wrong]:x6} and not {color:x6}.");
        Assert.HasCount(size.Width * size.Height, shown.Pixels);
    }

    private static int CountMappings() => File.ReadLines("/proc/self/maps").Count(static line => line.Contains(MemoryName));

    private static long GetPrivateMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return long.Parse(File.ReadLines("/proc/self/smaps_rollup").First(static line => line.StartsWith("Private_Dirty:")).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
    }

    /// <summary>An app that fills its images with a color.</summary>
    private abstract class Painter : IDisposable
    {
        internal static Painter Create(AppSurface surface, bool usesGpu) => usesGpu ? new GpuPainter(surface) : new PixelPainter(surface);

        internal abstract Task BeginAsync();

        internal abstract void End(uint color);

        public abstract void Dispose();
    }

    private sealed class PixelPainter(AppSurface surface) : Painter
    {
        private readonly PixelSwapchain _swapchain = new(surface);
        private PixelFrame? _frame;

        internal override async Task BeginAsync()
        {
            // An event that nobody reads ends the wait once.
            do _frame = await _swapchain.BeginAsync().AsTask().WaitAsync(s_timeout);
            while (_frame is null);
        }

        internal override void End(uint color)
        {
            _frame!.Pixels.Fill(color);
            _swapchain.Present();
        }

        public override void Dispose() => _swapchain.Dispose();
    }

    private sealed class GpuPainter : Painter
    {
        private readonly GraphicsDevice _device;
        private readonly MelodySwapchain _swapchain;
        private readonly CommandBuffer _commands;

        internal GpuPainter(AppSurface surface)
        {
            _device = CreateDevice(surface);
            _swapchain = new MelodySwapchain(_device, surface);
            _commands = _device.CreateCommandBuffer();
        }

        internal override Task BeginAsync() => Task.Run(() =>
        {
            // An event that nobody reads ends the wait once.
            while (_swapchain.Acquire(s_timeout) != SwapchainStatus.Success) { }
        }).WaitAsync(s_timeout);

        internal override void End(uint color)
        {
            _commands.Begin();
            _commands.SetFramebuffer(_swapchain.Framebuffer);
            _commands.ClearColorTarget(0, new RgbaFloat((color >> 16) / 255f, (color >> 8 & 0xFF) / 255f, (color & 0xFF) / 255f, 1f));
            _commands.End();
            _device.Submit(_commands, _swapchain);
            _swapchain.Present();
        }

        public override void Dispose()
        {
            _commands.Dispose();
            _swapchain.Dispose();
            _device.Dispose();
        }
    }
}
