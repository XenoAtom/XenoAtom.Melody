// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Interop;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Tests;

/// <summary>The screen of the kernel, with its pixels read back. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // There is one screen.
public sealed class CardScreenTests
{
    public required TestContext TestContext { get; init; }

    [TestMethod]
    public void OwnBuffer_IsShown_AndTheNextOneAtTheNextRefresh()
    {
        using var screen = new VirtualScreen();
        TestContext.WriteLine($"{screen.Screen.Info}, {screen.Node}, {screen.Screen.Formats.Count} formats, pointer: {screen.Screen.HasPointer}");
        using CardBuffer first = CreatePicture(screen, 0), second = CreatePicture(screen, 1);
        TimeSpan before = Stopwatch.GetElapsedTime(0);
        TimeSpan shown = screen.Show(first.Framebuffer);
        AssertPicture(screen, 0);
        Assert.IsTrue(shown > before - TimeSpan.FromSeconds(1) && shown < Stopwatch.GetElapsedTime(0) + TimeSpan.FromSeconds(1), $"{shown} is not the time of {before}.");

        // The card has not shown the second one when the third one comes.
        Assert.AreEqual(CommitResult.Done, screen.Screen.Show(second.Framebuffer));
        Assert.AreEqual(CommitResult.Busy, screen.Screen.Show(first.Framebuffer));
        screen.WaitUntilShown();
        AssertPicture(screen, 1);
    }

    [TestMethod]
    public void ImageOfAnApp_IsReadByTheScreenItself()
    {
        using var screen = new VirtualScreen();
        using var gpu = new VirtualGpu();
        using VirtualBuffer buffer = gpu.CreateBuffer(screen.Width, screen.Height, (x, y) => GetPixel(0, x, y));
        SurfaceTable table = CreateTable();
        AppImage image = table.Check(1, [buffer.Describe()])[0];
        Assert.IsTrue(screen.Screen.Formats.Contains(DrmPixelFormat.Xrgb8888, 0));
        CardFramebuffer framebuffer = screen.Card.TryAddFramebuffer(image)!;
        Assert.IsNotNull(framebuffer);
        Assert.IsTrue(screen.Screen.CanShow(framebuffer));
        screen.Show(framebuffer);
        AssertPicture(screen, 0);

        // The same buffer again has the same handle. When one of both ends, the other one is still good.
        AppImage again = table.Check(1, [buffer.Describe()])[0];
        CardFramebuffer other = screen.Card.TryAddFramebuffer(again)!;
        Assert.AreEqual(framebuffer.Handle, other.Handle);
        other.Dispose();
        again.Detach();
        using CardBuffer own = CreatePicture(screen, 1);
        screen.Show(own.Framebuffer);
        screen.Show(framebuffer);
        AssertPicture(screen, 0);

        screen.Show(own.Framebuffer);
        framebuffer.Dispose();
        image.Detach();
        AssertPicture(screen, 1);
        Assert.AreEqual((0, 0), screen.Card.RemoveLeftovers());
    }

    [TestMethod]
    public void HiddenFence_DoesNotStopTheScreen()
    {
        using var screen = new VirtualScreen();
        using var gpu = new VirtualGpu();
        using VirtualBuffer buffer = gpu.CreateBuffer(screen.Width, screen.Height, (x, y) => GetPixel(0, x, y));
        AppImage image = CreateTable().Check(1, [buffer.Describe()])[0];
        using CardFramebuffer framebuffer = screen.Card.TryAddFramebuffer(image)!;
        using CardBuffer own = CreatePicture(screen, 1);
        screen.Show(own.Framebuffer);

        // An app says that the image is finished, and it is not.
        (uint number, OwnedFd file) = buffer.BeginWork();
        using (file)
        {
            Assert.IsFalse(VirtualScreen.WaitUntilReadable(file, TimeSpan.Zero));
            long start = Stopwatch.GetTimestamp();
            screen.Show(framebuffer);
            Assert.IsLessThan(TimeSpan.FromSeconds(1), Stopwatch.GetElapsedTime(start));
            screen.Show(own.Framebuffer);
            Assert.IsLessThan(TimeSpan.FromSeconds(1), Stopwatch.GetElapsedTime(start));
            Assert.IsFalse(VirtualScreen.WaitUntilReadable(file, TimeSpan.Zero));
            buffer.Signal(number);
            Assert.IsTrue(VirtualScreen.WaitUntilReadable(file, TimeSpan.FromSeconds(1)));
        }
        image.Detach();
    }

    [TestMethod]
    public void WrongImages_AreRefusedByTheKernel_AndLeaveNothing()
    {
        using var screen = new VirtualScreen();
        using var gpu = new VirtualGpu();
        using VirtualBuffer buffer = gpu.CreateBuffer(64, 64, static (_, _) => 0);

        // What the checks before cannot know: a layout that the card does not have.
        SurfaceTable table = CreateTable();
        AppImage tiled = table.Check(1, [buffer.Describe() with { Modifier = 0x0200000000000001 }])[0];
        Assert.IsNull(screen.Card.TryAddFramebuffer(tiled));
        tiled.Detach();

        // It is a good framebuffer, but the screen has another size.
        AppImage small = table.Check(1, [buffer.Describe()])[0];
        using (CardFramebuffer framebuffer = screen.Card.TryAddFramebuffer(small)!) Assert.IsFalse(screen.Screen.CanShow(framebuffer));
        small.Detach();
        Assert.AreEqual((0, 0), screen.Card.RemoveLeftovers());
    }

    [TestMethod]
    public void NextProcess_TakesTheScreenWithItsPicture_AndCleansUp()
    {
        using var gpu = new VirtualGpu();
        OwnedFd kept;
        var crashed = new VirtualScreen();
        using VirtualBuffer buffer = gpu.CreateBuffer(crashed.Width, crashed.Height, static (_, _) => 0);
        CardBuffer old = CreatePicture(crashed, 0);
        crashed.Show(old.Framebuffer);
        CardFramebuffer image = crashed.Card.TryAddFramebuffer(CreateTable().Check(1, [buffer.Describe()])[0])!;
        Assert.IsNotNull(image);
        using (FdLease lease = crashed.Card.Descriptor.Borrow()) kept = new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("dup"));

        // The process is gone, and nothing was given back. The kernel closes its descriptor and its mappings.
        crashed.Card.Dispose();
        old.Dispose();
        using var screen = new VirtualScreen(kept);
        AssertPicture(screen, 0);
        using CardBuffer own = CreatePicture(screen, 1);
        CommitResult result;
        while ((result = screen.Screen.Show(own.Framebuffer)) == CommitResult.Busy) Thread.Sleep(1);
        Assert.AreEqual(CommitResult.Done, result);
        screen.WaitUntilShown();
        (int framebuffers, int buffers) = screen.Card.RemoveLeftovers();
        Assert.AreEqual(2, framebuffers);
        Assert.IsGreaterThanOrEqualTo(2, buffers);
        AssertPicture(screen, 1);
        Assert.AreEqual((0, 0), screen.Card.RemoveLeftovers());
    }

    [TestMethod]
    public void Pointer_IsDrawnByTheCard()
    {
        using var screen = new VirtualScreen();
        if (!screen.Screen.HasPointer) Assert.Fail("The virtual card has a pointer.");
        using CardBuffer white = screen.Card.CreateBuffer(screen.Width, screen.Height);
        white.Pixels.Fill(0x7F);
        screen.Show(white.Framebuffer);
        Assert.AreEqual(0x7F7F7Fu, screen.Read()[100 * screen.Width + 200]);

        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 100; i++) screen.Screen.MovePointer(100 + i, 100);
        TestContext.WriteLine($"One movement of the pointer takes {Stopwatch.GetElapsedTime(start).TotalMilliseconds / 100:F3} ms.");
        screen.Screen.MovePointer(200, 100);
        uint[] pixels = screen.Read();
        Assert.AreEqual(0u, pixels[100 * screen.Width + 200]);
        Assert.AreEqual(0xFFFFFFu, pixels[102 * screen.Width + 201]);
        Assert.AreEqual(0x7F7F7Fu, pixels[100 * screen.Width + 199]);

        // At the edge, only a part of it is visible.
        screen.Screen.MovePointer(screen.Width - 1, screen.Height - 1);
        Assert.AreEqual(0u, screen.Read()[^1]);
    }

    private static uint GetPixel(int picture, int x, int y) => (uint)((x * 7 + picture * 91) & 255) << 16 | (uint)((y * 5) & 255) << 8 | (uint)((x ^ y) & 255);

    private static CardBuffer CreatePicture(VirtualScreen screen, int picture)
    {
        CardBuffer buffer = screen.Card.CreateBuffer(screen.Width, screen.Height);
        for (int y = 0; y < screen.Height; y++)
        {
            Span<uint> row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(buffer.Pixels.Slice(y * buffer.Stride, screen.Width * 4));
            for (int x = 0; x < row.Length; x++) row[x] = GetPixel(picture, x, y);
        }
        return buffer;
    }

    private static void AssertPicture(VirtualScreen screen, int picture)
    {
        uint[] pixels = screen.Read();
        for (int i = 0; i < pixels.Length; i++)
        {
            (int y, int x) = Math.DivRem(i, screen.Width);
            if (pixels[i] != GetPixel(picture, x, y)) Assert.Fail($"The pixel {x}, {y} is {pixels[i]:x6} and not {GetPixel(picture, x, y):x6}.");
        }
    }

    private static SurfaceTable CreateTable() => new(new SurfaceLimits(), BufferInspector.Inspect);
}
