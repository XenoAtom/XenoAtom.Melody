// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using XenoAtom.Graphics;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Tests;

/// <summary>The second way to the screen: the GPU draws the image. The GPU is the CPU here (<c>llvmpipe</c>), with buffers of <see cref="VirtualGpu"/>.</summary>
[TestClass]
[DoNotParallelize]
public sealed class GpuComposerTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    public required TestContext TestContext { get; init; }

    [TestMethod]
    [DataRow(DrmPixelFormat.Xrgb8888)]
    [DataRow(DrmPixelFormat.Argb8888)]
    [DataRow(DrmPixelFormat.Abgr8888)]
    public async Task ImageOfAnApp_IsDrawnForTheScreen(DrmPixelFormat format)
    {
        using var screen = new VirtualScreen();
        using var gpu = new VirtualGpu();
        long start = Stopwatch.GetTimestamp();
        using GpuComposer composer = await GpuComposer.StartAsync(screen.Node, isSoftwareAllowed: true);
        TestContext.WriteLine($"{composer.Name} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms, layouts {string.Join(", ", composer.Formats[format])}");
        CollectionAssert.AreEqual(new ulong[] { 0 }, composer.Formats[format]);

        // It is smaller than the screen. What an app writes as alpha does not count.
        using VirtualBuffer buffer = gpu.CreateBuffer(320, 200, (x, y) => 0x11000000 | GetPixel(x, y));
        AppImage image = new SurfaceTable(new SurfaceLimits(), BufferInspector.Inspect).Check(1, [buffer.Describe() with { Format = (uint)format }])[0];
        GpuImage onGpu = await composer.ImportAsync(image);
        image.OnGpu = onGpu;

        using CardBuffer own = screen.Card.CreateBuffer(screen.Width, screen.Height);
        own.Pixels.Fill(0xFF);
        using GpuPicture picture = await composer.ImportPictureAsync(own.TryShare()!, screen.Width, screen.Height, own.Stride);
        start = Stopwatch.GetTimestamp();
        Assert.IsTrue(await composer.DrawAsync(onGpu, picture, s_timeout));
        TestContext.WriteLine($"{screen.Width} x {screen.Height} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
        screen.Show(own.Framebuffer);
        uint[] pixels = screen.Read();
        for (int i = 0; i < pixels.Length; i++)
        {
            (int y, int x) = Math.DivRem(i, screen.Width);
            uint expected = x < 320 && y < 200 ? Expect(x, y) : 0;
            if (pixels[i] != expected) Assert.Fail($"The pixel {x}, {y} is {pixels[i]:x6} and not {expected:x6}.");
        }

        // The same for somebody who looks at the surface.
        var read = new uint[400 * 100];
        Assert.IsTrue(await composer.ReadAsync(onGpu, 400, 100, (y, line) => line.CopyTo(MemoryMarshal.AsBytes(read.AsSpan(y * 400, 400))), s_timeout));
        Assert.AreEqual(Expect(319, 99), read[99 * 400 + 319] & 0xFFFFFF);
        Assert.AreEqual(0u, read[99 * 400 + 320] & 0xFFFFFF);
        image.Detach();

        uint Expect(int x, int y)
        {
            uint pixel = GetPixel(x, y);
            return format == DrmPixelFormat.Abgr8888 ? (pixel & 0xFF) << 16 | pixel & 0xFF00 | pixel >> 16 : pixel;
        }
    }

    [TestMethod]
    public async Task WrongImages_AreRefusedByTheDriver_AndTheNextOneIsGood()
    {
        using var screen = new VirtualScreen();
        using var gpu = new VirtualGpu();
        using GpuComposer composer = await GpuComposer.StartAsync(screen.Node, isSoftwareAllowed: true);
        using VirtualBuffer buffer = gpu.CreateBuffer(320, 200, GetPixel);
        var table = new SurfaceTable(new SurfaceLimits(), BufferInspector.Inspect);

        // The first time, the runtime opens files of its own.
        await RunAsync();
        int before = CountDescriptors();
        for (int i = 0; i < 20; i++) await RunAsync();
        Assert.AreEqual(before, CountDescriptors());
        Assert.AreEqual((0, 0, 0L), table.GetTotal());
        Assert.IsFalse(composer.IsLost);

        async Task RunAsync()
        {
            // The table lets this one pass, because only the driver knows what a layout needs.
            AppImage tiled = table.Check(1, [buffer.Describe() with { Modifier = 0x0200000000000001 }])[0];
            await Assert.ThrowsAsync<GraphicsException>(() => composer.ImportAsync(tiled));
            tiled.Detach();

            AppImage image = table.Check(1, [buffer.Describe()])[0];
            var onGpu = await composer.ImportAsync(image);
            image.OnGpu = onGpu;
            Assert.IsTrue(await composer.ReadAsync(onGpu, 320, 200, static (_, _) => { }, s_timeout));
            image.Detach();
        }
    }

    [TestMethod]
    public void UnfinishedWork_IsKnown_EvenIfTheAppDoesNotSayIt()
    {
        using var gpu = new VirtualGpu();
        using VirtualBuffer buffer = gpu.CreateBuffer(64, 64, GetPixel);
        AppImage image = new SurfaceTable(new SurfaceLimits(), BufferInspector.Inspect).Check(1, [buffer.Describe()])[0];
        using (OwnedFd finished = BufferInspector.GetFence(image)) Assert.IsTrue(VirtualScreen.WaitUntilReadable(finished, TimeSpan.Zero));

        (uint number, OwnedFd file) = buffer.BeginWork();
        file.Dispose();
        using OwnedFd fence = BufferInspector.GetFence(image);
        Assert.IsTrue(BufferInspector.IsFence(fence));
        Assert.IsFalse(VirtualScreen.WaitUntilReadable(fence, TimeSpan.FromMilliseconds(50)));
        buffer.Signal(number);
        Assert.IsTrue(VirtualScreen.WaitUntilReadable(fence, TimeSpan.FromSeconds(1)));
        image.Detach();
    }

    [TestMethod]
    public async Task CardWithoutAGpu_HasNoComposer()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("The cards of Linux exist only there.");
        var card = new DrmNodeInfo("card9", "/dev/dri/card9", DrmNodeKind.Primary, 226, 9, "none", false, true, true, true);
        Assert.AreEqual("The card '/dev/dri/card9' only shows pictures.", GpuComposer.WhyNoGpu(card));
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => GpuComposer.StartAsync(card, isSoftwareAllowed: false));
        Assert.Contains("/dev/dri/card9", exception.Message);
    }

    private static uint GetPixel(int x, int y) => (uint)(x & 255) << 16 | (uint)(y & 255) << 8 | (uint)((x ^ y) & 255);

    private static int CountDescriptors() => Directory.GetFiles("/proc/self/fd").Length;
}
