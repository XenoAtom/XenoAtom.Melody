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
        Assert.IsTrue(crashed.Screen.SetPointer(new Pointer(200, 100, PointerPicture.Get(CursorShape.Arrow, crashed.Height)!)));
        uint[] before = crashed.Read();
        kept = Copy(crashed.Card.Descriptor);

        // The process is gone, and nothing was given back. The kernel closes its descriptor and its mappings.
        crashed.Card.Dispose();
        crashed.Screen.Dispose();
        old.Dispose();
        using (ScreenCard reader = ScreenCard.Take(Copy(kept), [crashed.Node])!) CollectionAssert.AreEqual(before, VirtualScreen.Read(reader, crashed.Width, crashed.Height), "The picture has to stay with its pointer.");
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

        static OwnedFd Copy(OwnedFd descriptor)
        {
            using FdLease lease = descriptor.Borrow();
            return new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("dup"));
        }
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

        PointerPicture arrow = PointerPicture.Get(CursorShape.Arrow, screen.Height)!;
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 100; i++) Assert.IsTrue(screen.Screen.SetPointer(new Pointer(100 + i, 100, arrow)));
        TestContext.WriteLine($"One movement of the pointer takes {Stopwatch.GetElapsedTime(start).TotalMilliseconds / 100:F3} ms.");
        Assert.IsTrue(screen.Screen.SetPointer(new Pointer(200, 100, arrow)));
        uint[] pixels = screen.Read();
        Assert.AreEqual(0u, pixels[100 * screen.Width + 200]);
        Assert.AreEqual(0xFFFFFFu, pixels[110 * screen.Width + 202]);
        Assert.AreEqual(0x7F7F7Fu, pixels[100 * screen.Width + 199]);

        Assert.IsTrue(screen.Screen.SetPointer(null));
        Assert.IsNull(screen.Screen.Pointer);
        Assert.IsFalse(Array.Exists(screen.Read(), static pixel => pixel != 0x7F7F7F));
    }

    [TestMethod]
    public void EachPointer_LooksTheSameFromTheCardAndFromTheCpu()
    {
        using var screen = new VirtualScreen();
        using CardBuffer under = CreatePicture(screen, 1);
        screen.Show(under.Framebuffer);

        // The hotspot is the only pixel with this color. The others have each alpha.
        const uint mark = 0xFF00FF;
        var image = new byte[64 * 64 * 4];
        for (int i = 0; i < image.Length; i++) image[i] = (byte)(i % 4 == 3 ? i / 16 : i * 7);
        const int hotspotX = 41, hotspotY = 13;
        new byte[] { 0xFF, 0, 0xFF, 0xFF }.CopyTo(image, (hotspotY * 64 + hotspotX) * 4);
        var own = new PointerPicture(new CursorImage(64, 64, hotspotX, hotspotY, image));

        // It is cut off at each edge.
        (int X, int Y)[] places = [(300, 200), (0, 0), (screen.Width - 1, 0), (0, screen.Height - 1), (screen.Width - 1, screen.Height - 1), (hotspotX - 1, 400), (400, hotspotY - 1)];
        foreach ((int x, int y) in places)
        {
            Check(new Pointer(x, y, own));
            Assert.AreEqual(mark, screen.Read()[y * screen.Width + x], $"The pointer at {x}, {y} points at something else.");
        }

        // A small one after a large one leaves nothing of it.
        foreach (int height in new[] { 1080, 2160 })
        {
            foreach (CursorShape shape in Enum.GetValues<CursorShape>())
            {
                if (shape != CursorShape.Hidden) Check(new Pointer(5, screen.Height - 5, PointerPicture.Get(shape, height)!));
            }
        }

        void Check(Pointer pointer)
        {
            Assert.IsTrue(screen.Screen.SetPointer(pointer));
            Assert.AreEqual(pointer, screen.Screen.Pointer);
            uint[] shown = screen.Read();
            var expected = new uint[shown.Length];
            for (int i = 0; i < expected.Length; i++) expected[i] = GetPixel(1, i % screen.Width, i / screen.Width);
            pointer.DrawOver(System.Runtime.InteropServices.MemoryMarshal.AsBytes(expected.AsSpan()), screen.Width * 4, screen.Width, screen.Height);
            for (int i = 0; i < shown.Length; i++)
            {
                // The card calculates with 16 bits for each color.
                for (int shift = 0; shift < 24; shift += 8)
                {
                    if (Math.Abs((int)(shown[i] >> shift & 255) - (int)(expected[i] >> shift & 255)) > 1) Assert.Fail($"The pixel {i % screen.Width}, {i / screen.Width} is {shown[i]:x6} and not {expected[i] & 0xFFFFFF:x6} with {pointer}.");
                }
            }
        }
    }

    [TestMethod]
    public void Pointer_WaitsForAPictureOfTheScreen_AndEndsWithIt()
    {
        using var screen = new VirtualScreen();
        var pointer = new Pointer(1, 1, PointerPicture.Get(CursorShape.Arrow, screen.Height)!);
        Assert.IsTrue(screen.Screen.SetPointer(pointer));
        Assert.IsNull(screen.Screen.Pointer, "The screen is off.");

        using CardBuffer picture = CreatePicture(screen, 1);
        screen.Show(picture.Framebuffer);
        Assert.IsTrue(screen.Screen.SetPointer(pointer));
        Assert.AreEqual(pointer, screen.Screen.Pointer);
        screen.Screen.Dispose();
        AssertPicture(screen, 1);
        Assert.IsTrue(screen.Screen.SetPointer(pointer));
        AssertPicture(screen, 1);
    }

    [TestMethod]
    public void Pointer_EndsWithTheScreen_AndComesBackWithIt()
    {
        using var screen = new VirtualScreen();
        using CardBuffer picture = CreatePicture(screen, 1);
        var pointer = new Pointer(200, 100, PointerPicture.Get(CursorShape.Arrow, screen.Height)!);
        screen.Show(picture.Framebuffer);
        Assert.IsTrue(screen.Screen.SetPointer(pointer));
        uint[] before = screen.Read();
        screen.Screen.TurnOff();
        Assert.IsNull(screen.Screen.Pointer);
        Assert.IsTrue(screen.Screen.SetPointer(pointer));
        Assert.IsNull(screen.Screen.Pointer, "The screen is off.");

        screen.Show(picture.Framebuffer);
        AssertPicture(screen, 1);
        Assert.IsTrue(screen.Screen.SetPointer(pointer));
        CollectionAssert.AreEqual(before, screen.Read());
    }

    [TestMethod]
    public void Pointer_DuringAPictureOnItsWay_DoesNotHoldTheScreen()
    {
        using var screen = new VirtualScreen();
        using CardBuffer first = CreatePicture(screen, 1), second = CreatePicture(screen, 2);
        PointerPicture arrow = PointerPicture.Get(CursorShape.Arrow, screen.Height)!;
        screen.Show(first.Framebuffer);
        Assert.IsTrue(screen.Screen.SetPointer(new Pointer(0, 0, arrow)));

        // While one thread shows pictures, another one moves the pointer.
        TimeSpan longestShow = default, longestMove = default;
        using var end = new CancellationTokenSource();
        Task<int> mover = Task.Run(() =>
        {
            int count = 0;
            while (!end.IsCancellationRequested)
            {
                long start = Stopwatch.GetTimestamp();
                Assert.IsTrue(screen.Screen.SetPointer(new Pointer(count++ % 500, 100, arrow)));
                longestMove = TimeSpan.FromTicks(Math.Max(longestMove.Ticks, Stopwatch.GetElapsedTime(start).Ticks));
            }
            return count;
        });
        try
        {
            for (int i = 0; i < 100; i++)
            {
                long start = Stopwatch.GetTimestamp();
                Assert.AreEqual(CommitResult.Done, screen.Screen.Show((i % 2 == 0 ? second : first).Framebuffer));
                longestShow = TimeSpan.FromTicks(Math.Max(longestShow.Ticks, Stopwatch.GetElapsedTime(start).Ticks));
                screen.WaitUntilShown();
            }
        }
        finally
        {
            end.Cancel();
            Task.WaitAny(mover); // It uses the screen.
        }
        TestContext.WriteLine($"{mover.Result} movements during 100 pictures. The longest call for a movement took {longestMove.TotalMilliseconds:F2} ms, and the longest one for a picture {longestShow.TotalMilliseconds:F2} ms.");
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
