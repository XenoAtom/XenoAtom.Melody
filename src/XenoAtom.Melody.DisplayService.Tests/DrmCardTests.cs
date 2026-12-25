// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Tests;
using XenoAtom.Melody.Linux.IO;
using static XenoAtom.Melody.DisplayService.Tests.Pictures;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>The service with a real card of the kernel, whose screen is read back. The images are buffers of a virtual GPU and memory files. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // There is one screen.
public sealed class DrmCardTests
{
    public required TestContext TestContext { get; init; }

    [TestMethod]
    public async Task EachWay_ShowsTheImage()
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        (int width, int height) = (display.Width, display.Height);
        using var gpu = new VirtualGpu();
        FormatModifiers formats = (await display.All.GetFormatsAsync()).DmaBuf.Single(static format => format.Format == (uint)DrmPixelFormat.Xrgb8888);
        Assert.Contains(0ul, formats.Direct);
        Assert.Contains(0ul, formats.Composed);
        Assert.IsTrue(await display.All.WaitUntilQuietAsync(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5)));
        Assert.IsTrue(display.Read().All(static pixel => pixel == 0));

        using VirtualBuffer large = gpu.CreateBuffer(width, height, static (x, y) => GetPixel(1, x, y)), small = gpu.CreateBuffer(320, 200, static (x, y) => GetPixel(2, x, y));
        await using TestSurface direct = await display.ShowAsync(1, large.Describe());
        Assert.Contains(": Direct.", display.GetWay());
        AssertPicture(1, display.Read(), width);

        await using TestSurface drawn = await display.ShowAsync(2, small.Describe());
        Assert.Contains(": Drawn. The image has 320 x 200 pixels", display.GetWay());
        AssertPicture(2, display.Read(), width, 320, 200);

        await using TestSurface copied = await display.ShowAsync(3, CreateShared(3, width, height));
        Assert.Contains(": Copied. The image is in shared memory.", display.GetWay());
        AssertPicture(3, display.Read(), width);

        // Pictures of all of them, whatever is in front.
        SurfaceInfo[] surfaces = await display.All.ListSurfacesAsync();
        CollectionAssert.AreEqual(new[] { "app.3", "app.2", "app.1" }, surfaces.Select(static surface => surface.App).ToArray());
        CollectionAssert.AreEqual(new[] { "Copied", "Drawn", "Direct" }, surfaces.Select(static surface => surface.Way!.Split('.')[0]).ToArray());
        Assert.IsTrue(surfaces[0].LastShown > surfaces[1].LastShown && surfaces[1].LastShown > surfaces[2].LastShown);
        AssertPicture(3, Read(await display.All.CaptureAsync(null)), width);
        AssertPicture(3, Read(await display.All.CaptureAsync(surfaces[0].Id)), width);
        AssertPicture(2, Read(await display.All.CaptureAsync(surfaces[1].Id)), 320);
        AssertPicture(1, Read(await display.All.CaptureAsync(surfaces[2].Id)), width);

        // Back to the first way, whose framebuffer still exists.
        await copied.DisposeAsync();
        await drawn.DisposeAsync();
        await direct.WaitForAsync(static item => item.HasFocus == true);
        Assert.IsTrue(await display.All.WaitUntilQuietAsync(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5)));
        AssertPicture(1, display.Read(), width);
        Assert.AreEqual((0, 0), await display.UnplugAsync());
    }

    [TestMethod]
    public async Task WithoutGpu_TakesOnlySharedMemory_AndLoadsNoDriver()
    {
        await using RealDisplay display = await RealDisplay.StartAsync(useGpu: false);
        ImageFormats formats = await display.All.GetFormatsAsync();
        Assert.IsNull(formats.RenderNode);
        Assert.IsEmpty(formats.DmaBuf);
        Assert.Contains((uint)DrmPixelFormat.Xrgb8888, formats.SharedMemory);
        using var gpu = new VirtualGpu();
        using VirtualBuffer buffer = gpu.CreateBuffer(display.Width, display.Height, static (_, _) => 0);
        await using TestSurface app = await TestSurface.CreateAsync(display.Machine, 1);
        JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => app.AttachAsync(buffer.Describe()));
        Assert.Contains("The settings of the display turn the GPU off.", refused.Message);
        await using TestSurface shared = await display.ShowAsync(2, CreateShared(2, display.Width, display.Height));
        AssertPicture(2, display.Read(), display.Width);
        Assert.IsFalse(display.Log.Any(static line => line.Contains("GPU")));
    }

    /// <summary>The same with a change while the service runs, in both directions.</summary>
    [TestMethod]
    public async Task GpuThatIsTurnedOffAndOn_IsUsedAgain_AndLeavesNothing()
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        (int width, int height) = (display.Width, display.Height);
        using var gpu = new VirtualGpu();
        using VirtualBuffer large = gpu.CreateBuffer(width, height, static (x, y) => GetPixel(1, x, y)), small = gpu.CreateBuffer(320, 200, static (x, y) => GetPixel(2, x, y));
        ImageFormats formats = await display.All.GetFormatsAsync();
        for (int i = 0; i < 3; i++)
        {
            await using TestSurface direct = await display.ShowAsync(1, large.Describe());
            await using TestSurface drawn = await display.ShowAsync(2, small.Describe());
            Assert.Contains(": Drawn.", display.GetWay());
            AssertPicture(2, display.Read(), width, 320, 200);

            Task change = display.Machine.UseSettingsAsync(new DisplaySettings { UseGpu = false });
            await direct.WaitForEndAsync();
            await drawn.WaitForEndAsync();
            Assert.IsEmpty((await display.All.GetFormatsAsync()).DmaBuf);
            await using TestSurface refused = await TestSurface.CreateAsync(display.Machine, 1);
            Assert.Contains("The settings of the display turn the GPU off.", (await Assert.ThrowsAsync<JsonRpcException>(() => refused.AttachAsync(large.Describe()))).Message);
            AssertPicture(2, display.Read(), width, 320, 200); // Until the app is back.
            await using TestSurface copied = await display.ShowAsync(2, CreateShared(3, width, height));
            await change.WaitAsync(TestSurface.Timeout);
            Assert.Contains(": Copied. The image is in shared memory.", display.GetWay());
            AssertPicture(3, display.Read(), width);

            change = display.Machine.UseSettingsAsync(new DisplaySettings());
            await copied.WaitForEndAsync();
            ImageFormats again = await display.All.GetFormatsAsync();
            Assert.AreEqual(formats.RenderNode, again.RenderNode);
            CollectionAssert.AreEqual(formats.DmaBuf.SelectMany(static format => format.Composed).ToArray(), again.DmaBuf.SelectMany(static format => format.Composed).ToArray());
            await using TestSurface shown = await display.ShowAsync(2, large.Describe());
            await change.WaitAsync(TestSurface.Timeout);
            Assert.Contains(": Direct.", display.GetWay());
            AssertPicture(1, display.Read(), width);
        }
        Assert.AreEqual((0, 0), await display.UnplugAsync());
    }

    /// <summary>A person can change the settings faster than a driver is loaded. The answer is the one for the last change.</summary>
    [TestMethod]
    [DataRow(false, DisplayName = "Off")]
    [DataRow(true, DisplayName = "Off and on")]
    public async Task GpuThatIsTurnedOff_WhileItsDriverLoads(bool isOnAgain)
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        for (int i = 0; i < 5; i++)
        {
            await display.Loop.InvokeAsync(async () =>
            {
                display.Card.AllowGpu(false);
                display.Card.AllowGpu(true);
                Task<ImageFormats> early = display.Card.GetFormatsAsync();
                Assert.IsFalse(early.IsCompleted, "The driver is loading.");
                display.Card.AllowGpu(false);
                if (isOnAgain) display.Card.AllowGpu(true);
                Assert.AreEqual(isOnAgain, HasGpu(await early));
                display.Card.AllowGpu(true);
                Assert.IsTrue(HasGpu(await display.Card.GetFormatsAsync()), string.Join('\n', display.Log));
            });
        }
        Assert.AreEqual((0, 0), await display.UnplugAsync());

        static bool HasGpu(ImageFormats formats) => formats.DmaBuf.Any(static format => format.Composed.Length > 0);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "The app tells the fence")]
    [DataRow(false, DisplayName = "The app hides the fence")]
    public async Task UnfinishedImage_IsNotShown(bool isHonest)
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        using var gpu = new VirtualGpu();
        using VirtualBuffer one = gpu.CreateBuffer(display.Width, display.Height, static (x, y) => GetPixel(1, x, y)), two = gpu.CreateBuffer(display.Width, display.Height, static (x, y) => GetPixel(2, x, y));
        await using TestSurface app = await TestSurface.CreateAsync(display.Machine, 1);
        await app.AttachAsync(one.Describe(), two.Describe());
        await app.Surface.PresentAsync(1, null);
        await app.WaitForAsync(static item => item.Shown?.Image == 1);
        AssertPicture(1, display.Read(), display.Width);
        (uint number, OwnedFd fence) = two.BeginWork();
        using (fence) await app.Surface.PresentAsync(2, isHonest ? fence : null);

        // Another app is not in its way, and the old picture stays.
        await using (TestSurface other = await display.ShowAsync(2, CreateShared(3, display.Width, display.Height))) AssertPicture(3, display.Read(), display.Width);
        await app.WaitForAsync(static item => item.HasFocus == true);
        Assert.IsTrue(await display.All.WaitUntilQuietAsync(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5)));
        AssertPicture(1, display.Read(), display.Width);
        Assert.IsFalse(app.TakeAll().Any(static item => item.Shown is not null));

        two.Signal(number);
        Assert.AreEqual(2, (await app.WaitForAsync(static item => item.Shown is not null)).Shown!.Image);
        AssertPicture(2, display.Read(), display.Width);
    }

    [TestMethod]
    public async Task ImageThatTheGpuDoesNotFinish_EndsOnlyItsSurface()
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        using var gpu = new VirtualGpu();
        using VirtualBuffer one = gpu.CreateBuffer(320, 200, static (x, y) => GetPixel(1, x, y)), two = gpu.CreateBuffer(320, 200, static (x, y) => GetPixel(2, x, y));
        await using TestSurface drawn = await display.ShowAsync(1, one.Describe());
        TestSurface copied = await display.ShowAsync(2, CreateShared(3, display.Width, display.Height));
        TestSurface bad = await display.ShowAsync(3, two.Describe());
        string way = display.GetWay();
        Assert.Contains(": Drawn.", way);

        // No time is enough for no image, except when this test has to wait for a processor.
        display.Cards.DrawTimeout = TimeSpan.Zero;
        Task<JsonRpcException> end = bad.WaitForEndAsync();
        while (!end.IsCompleted)
        {
            try
            {
                await bad.Surface.PresentAsync(1, null);
            }
            catch (JsonRpcException)
            {
                break; // It has ended meanwhile.
            }
            await Task.WhenAny(end, Task.Delay(20));
        }
        JsonRpcException reason = await end;
        Assert.AreEqual(JsonRpcErrorCodes.DeadlineExceeded, reason.Code, reason.Message);

        // The one behind it needs no GPU, and the next one gets a new program of the GPU, which knows nothing of its image.
        await TestDisplay.WaitUntilAsync(() => display.GetWay().Contains(": Copied."));
        display.Cards.DrawTimeout = TimeSpan.FromSeconds(10);
        await copied.DisposeAsync();
        await drawn.WaitForAsync(static item => item.HasFocus == true);
        AssertPicture(1, display.Read(), display.Width, 320, 200);
        Assert.HasCount(2, display.Log.Where(static line => line.Contains("Its driver was loaded")));
        await drawn.DisposeAsync();
        Assert.AreEqual((0, 0), await display.UnplugAsync());
    }

    [TestMethod]
    public async Task WrongImagesAndFences_AreRefused_WithTheReason()
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        (int width, int height) = (display.Width, display.Height);
        using var gpu = new VirtualGpu();
        using VirtualBuffer buffer = gpu.CreateBuffer(width, height, static (x, y) => GetPixel(1, x, y));
        await using TestSurface good = await display.ShowAsync(1, buffer.Describe());
        await using TestSurface bad = await TestSurface.CreateAsync(display.Machine, 2);
        await AssertRefusedAsync("F_SEAL_SHRINK", CreateShared(0, 64, 64, FileSeals.Grow));
        await AssertRefusedAsync("GPU", buffer.Describe() with { Modifier = 0x0200000000000001 });
        await AssertRefusedAsync("", buffer.Describe() with { Memory = ImageMemory.SharedMemory });
        await AssertRefusedAsync("", CreateShared(0, 64, 64) with { Memory = ImageMemory.DmaBuf });
        await AssertRefusedAsync("", CreateShared(0, 64, 64) with { Height = 65 });
        await AssertRefusedAsync("", CreateShared(0, 64, 64) with { Width = int.MaxValue });
        await AssertRefusedAsync("", buffer.Describe() with { Format = 1 });

        // A file that is always readable is no fence, and one that never is would keep the image waiting.
        await bad.AttachAsync(CreateShared(2, 64, 64));
        using (OwnedFd noFence = CreateShared(0, 1, 1).Planes[0].Buffer) Assert.Contains("sync file", (await bad.PresentWrongAsync(1, noFence)).Message);
        AssertPicture(1, display.Read(), width);
        await good.Surface.PresentAsync(1, null);
        await good.WaitForAsync(static item => item.Shown is not null);

        async Task AssertRefusedAsync(string reason, SurfaceImage image)
        {
            JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => bad.AttachAsync(image));
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, refused.Code, refused.Message);
            Assert.Contains(reason, refused.Message);
            TestContext.WriteLine(refused.Message);
        }
    }

    [TestMethod]
    public async Task Cursor_IsTheSameOnTheScreenAndInItsPicture()
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        await using TestSurface app = await display.ShowAsync(1, CreateShared(1, display.Width, display.Height));

        // The hotspot is the only pixel with this color, so it shows where a click goes.
        const uint mark = 0xFF00FF;
        const int width = 48, height = 32, hotspotX = 30, hotspotY = 9;
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i % 4 == 3 ? i / 24 : i * 5);
        new byte[] { 0xFF, 0, 0xFF, 0xFF }.CopyTo(pixels, (hotspotY * width + hotspotX) * 4);
        var image = new CursorImage(width, height, hotspotX, hotspotY, pixels);
        await app.Surface.SetCursorImageAsync(image);
        var picture = new PointerPicture(image);
        foreach ((double x, double y) in new[] { (0.5, 0.5), (0, 0), (1, 0), (0, 1), (1, 1) })
        {
            await display.Input.SendAsync(new InputEvent(1, Pointer: new PointerEvent(x, y)));
            PointerEvent position = (await app.WaitForAsync(static item => item.Pointer is not null)).Pointer!;
            var pointer = new Pointer((int)position.X, (int)position.Y, picture);
            uint[] screen = await AssertPointerAsync(pointer);
            Assert.AreEqual(mark, screen[pointer.Y * display.Width + pointer.X], $"The cursor points beside {pointer}.");
        }

        await display.Input.SendAsync(new InputEvent(1, Pointer: new PointerEvent(0.5, 0.5)));
        foreach (CursorShape shape in Enum.GetValues<CursorShape>())
        {
            await app.SetCursorAsync(shape);
            await AssertPointerAsync(PointerPicture.Get(shape, display.Height) is { } known ? new Pointer(display.Width / 2, display.Height / 2, known) : null);
        }

        // The picture of a surface is without it.
        await app.SetCursorAsync(CursorShape.Arrow);
        AssertPicture(1, Read(await display.All.CaptureAsync((await display.All.ListSurfacesAsync())[0].Id)), display.Width);

        async Task<uint[]> AssertPointerAsync(Pointer? pointer)
        {
            var expected = new uint[display.Width * display.Height];
            for (int i = 0; i < expected.Length; i++) expected[i] = GetPixel(1, i % display.Width, i / display.Width);
            pointer?.DrawOver(MemoryMarshal.AsBytes(expected.AsSpan()), display.Width * 4, display.Width, display.Height);
            for (int i = 0; i < expected.Length; i++) expected[i] &= 0xFFFFFF;

            await display.WaitForPointerAsync(pointer);
            uint[] shown = display.Read();
            Assert.IsNull(FindDifference(shown, expected), $"{pointer}");
            CollectionAssert.AreEqual(expected, Read(await display.All.CaptureAsync(null)));
            return shown;
        }

        // The card calculates with 16 bits for each color, so the last bit can be another one.
        string? FindDifference(uint[] shown, uint[] expected)
        {
            for (int i = 0; i < shown.Length; i++)
            {
                for (int shift = 0; shift < 24; shift += 8)
                {
                    if (Math.Abs((int)(shown[i] >> shift & 255) - (int)(expected[i] >> shift & 255)) > 1) return $"The pixel {i % display.Width}, {i / display.Width} is {shown[i]:x6} and not {expected[i]:x6}.";
                }
            }
            return null;
        }
    }

    [TestMethod]
    public async Task ThousandCursors_DoNotHoldTheOtherApps()
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        await using TestSurface app = await display.ShowAsync(1, CreateShared(1, display.Width, display.Height));
        await display.Input.SendAsync(new InputEvent(1, Pointer: new PointerEvent(0.5, 0.5)));
        await display.WaitForPointerAsync(new Pointer(display.Width / 2, display.Height / 2, PointerPicture.Get(CursorShape.Arrow, display.Height)!));
        IDisplay other = TestSurface.Open(display.Machine, 2);
        TimeSpan quiet = await MeasureAsync(Task.Delay(500));

        // The largest pictures, as fast as the app can send them. The last one is a shape.
        CursorImage[] images = [.. Enumerable.Range(0, 2).Select(static i => new CursorImage(64, 64, i, i, Enumerable.Repeat((byte)(255 * i), 64 * 64 * 4).ToArray()))];
        long start = Stopwatch.GetTimestamp();
        TimeSpan busy = await MeasureAsync(FloodAsync());
        TimeSpan time = Stopwatch.GetElapsedTime(start);
        await app.SetCursorAsync(CursorShape.Hidden);
        await display.WaitForPointerAsync(null);
        foreach ((int index, uint pixel) in display.Read().Index()) Assert.AreEqual(GetPixel(1, index % display.Width, index / display.Width), pixel);
        TestContext.WriteLine($"2000 cursors in {time.TotalMilliseconds:0} ms. A call of another app takes at most {busy.TotalMilliseconds:0.0} ms meanwhile, and {quiet.TotalMilliseconds:0.0} ms without them.");

        async Task FloodAsync()
        {
            for (int i = 0; i < 2000; i++) await app.Surface.SetCursorImageAsync(images[i % 2]);
        }

        async Task<TimeSpan> MeasureAsync(Task meanwhile)
        {
            TimeSpan longest = default;
            while (!meanwhile.IsCompleted)
            {
                long start = Stopwatch.GetTimestamp();
                await other.GetFormatsAsync();
                longest = TimeSpan.FromTicks(Math.Max(longest.Ticks, Stopwatch.GetElapsedTime(start).Ticks));
            }
            await meanwhile;
            return longest;
        }
    }

    [TestMethod]
    public async Task ThousandSurfaces_LeaveNothing()
    {
        await using RealDisplay display = await RealDisplay.StartAsync();
        using var gpu = new VirtualGpu();
        using VirtualBuffer large = gpu.CreateBuffer(display.Width, display.Height, static (x, y) => GetPixel(1, x, y)), small = gpu.CreateBuffer(64, 64, static (x, y) => GetPixel(2, x, y));
        SurfaceImage shared = CreateShared(3, 64, 64);
        for (int i = 0; i < 100; i++) await ShowAsync(i);
        string before = await ListAsync();
        long start = Stopwatch.GetTimestamp();
        var memory = new List<long>();
        for (int i = 0; i < 1000; i++)
        {
            if (i % 200 == 0) memory.Add(GetMemory());
            await ShowAsync(i);
        }
        memory.Add(GetMemory());
        TestContext.WriteLine($"1000 surfaces in {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s. Memory in KiB after each 200: {string.Join(", ", memory.Select(static bytes => bytes / 1024))}; managed: {GC.GetTotalMemory(true) / 1024}.");
        string after = "";
        await TestDisplay.WaitUntilAsync(async () => (after = await ListAsync()) == before, () => $"Before: {before}. After: {after}.");
        shared.Planes[0].Buffer.Dispose();
        Assert.IsEmpty(await display.All.ListSurfacesAsync());
        Assert.AreEqual((0, 0), await display.UnplugAsync());

        async Task ShowAsync(int number)
        {
            // Each fourth one is also shown. The others end with an image on its way.
            TestSurface surface = await TestSurface.CreateAsync(display.Machine, (uint)(1 + number % 3));
            SurfaceImage image = (number % 3) switch { 0 => large.Describe(), 1 => small.Describe(), _ => shared with { Planes = [shared.Planes[0] with { Buffer = Copy(shared.Planes[0].Buffer) }] } };
            await surface.AttachAsync(image);
            await surface.Surface.PresentAsync(1, null);
            if (number % 4 == 0) await surface.WaitForAsync(static item => item.Shown is not null);
            await surface.DisposeAsync();
        }

        // What the display can hold. The test runner has other descriptors, which come and go.
        async Task<string> ListAsync()
        {
            Assert.IsTrue(await display.All.WaitUntilQuietAsync(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5)));
            string[] targets = [.. Directory.GetFiles("/proc/self/fd").Select(static file => File.ResolveLinkTarget(file, returnFinalTarget: false)?.FullName ?? "")];
            return string.Join(", ", new[] { "/dev/dri/", "dmabuf", "memfd", "sync_file" }.Select(kind => $"{targets.Count(target => target.Contains(kind))} {kind}"));
        }
    }

    private static long GetMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return Process.GetCurrentProcess().PrivateMemorySize64;
    }
}
