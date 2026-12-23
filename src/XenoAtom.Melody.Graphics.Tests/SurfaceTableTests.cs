// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Interop;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Surfaces;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class SurfaceTableTests
{
    private const FileSeals Sealed = FileSeals.Shrink | FileSeals.Grow;
    private const ulong Tiled = 0x0200000000000001;

    private readonly List<int> _closed = [];
    private readonly Dictionary<int, BufferInfo> _buffers = [];
    private int _descriptor = 100;

    [TestMethod]
    public void GoodImages_AreCounted_AndLeaveNothing()
    {
        SurfaceTable table = CreateTable();
        SurfaceImages surface = table.AddSurface(7);
        AppImage[] images = table.Check(7, [Shared(), Shared(offset: 64), Dma(0, (0, 40)), Dma(Tiled, (0, 128), (4096, 64))]);
        Assert.AreEqual((1, 4, 2 * 160L + 2 * 8192), table.GetTotal());

        // One descriptor for each image is enough.
        CollectionAssert.AreEqual(new[] { 104 }, _closed);
        Assert.AreEqual(1, surface.Attach(images));
        Assert.HasCount(2, images[3].Planes);
        surface.Dispose();
        Assert.AreEqual((0, 0, 0L), table.GetTotal());
        CollectionAssert.AreEquivalent(new[] { 100, 101, 102, 103, 104 }, _closed);
    }

    [TestMethod]
    public void BadImages_AreRefused_WithTheReason()
    {
        Check("There is no image");
        Check("8 images, and not 9", [.. Enumerable.Range(0, 9).Select(_ => Shared())]);
        Check("has no memory", (SurfaceImage)null!);
        Check("has no memory", Shared() with { Planes = null! });
        Check("has no memory", Shared() with { Planes = [null!] });
        Check("has no memory", Shared() with { Planes = [new ImagePlane(null!, 0, 40)] });
        Check("0 x 4 pixels", Shared() with { Width = 0 });
        Check("10 x -1 pixels", Shared() with { Height = -1 });
        Check("8193 x 4 pixels", Shared() with { Width = 8193 });
        Check("format NV12", Shared() with { Format = (uint)(DrmPixelFormat)libdrm.DRM_FORMAT_NV12 });
        Check("format INVALID", Shared() with { Format = 0 });
        Check("layout 200000000000001. Shared memory has the layout 0", Shared() with { Modifier = Tiled });
        Check("does not say its layout", Dma(DrmFormatModifiers.Invalid, (0, 40)));
        Check("does not know", Shared() with { Memory = (ImageMemory)9 });
        Check("has 0 parts", Dma(0));
        Check("has 2 parts", Dma(0, (0, 40), (0, 40)));
        Check("has 5 parts", Dma(Tiled, (0, 40), (0, 40), (0, 40), (0, 40), (0, 40)));
        Check("can change its size", Shared(seals: FileSeals.Shrink));
        Check("can change its size", Shared(seals: FileSeals.None));
        Check("0 bytes from one line", Shared(stride: 0));
        Check("65537 bytes from one line", Dma(Tiled, (0, 65537)));
        Check("one line has 40", Shared(stride: 39));

        // The last line does not need its rest. One byte less is not enough.
        Check("ends after byte 160, and its memory has 159", Shared(size: 159));
        Check("ends after byte 4294967455, and its memory has 8192", Shared(offset: uint.MaxValue));
        Check("Part 1 of image 0 ends after byte 8193", Dma(Tiled, (0, 40), (8192, 40)));
        Check("not in the same memory", Dma(Tiled, (0, 40), (0, 40)) with { Planes = [Dma(Tiled, (0, 40)).Planes[0], Dma(Tiled, (0, 40)).Planes[0]] });
        Check("not a dma-buf: It is a file", Dma(0, (0, 40)) with { Planes = [new ImagePlane(CreateDescriptor(), 0, 40)] });

        // A good one before the bad one goes too.
        Check("Image 1", Shared(), Shared(stride: 39));

        void Check(string reason, params SurfaceImage[] images)
        {
            SurfaceTable table = CreateTable();
            using SurfaceImages surface = table.AddSurface(7);
            int[] all = [.. images.SelectMany(static image => image?.Planes ?? []).Select(static plane => plane?.Buffer).OfType<OwnedFd>().Select(static buffer => buffer.DangerousGetRawFd())];
            var exception = Assert.ThrowsExactly<JsonRpcException>(() => table.Check(7, images), reason);
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, exception.Code);
            Assert.Contains(reason, exception.Message);
            Assert.AreEqual((1, 0, 0L), table.GetTotal(), reason);
            foreach (int descriptor in all) Assert.AreEqual(1, _closed.Count(closed => closed == descriptor), $"{descriptor}: {reason}");
        }
    }

    [TestMethod]
    public void EachApp_HasItsOwnLimits()
    {
        SurfaceTable table = CreateTable(new SurfaceLimits { Surfaces = 2, Images = 3, Bytes = 1000 });
        SurfaceImages first = table.AddSurface(7);
        SurfaceImages second = table.AddSurface(7);
        CheckExhausted("2 surfaces", () => table.AddSurface(7));

        // What waits for its import counts already.
        AppImage[] images = table.Check(7, [Shared(), Shared()]);
        CheckExhausted("3 images", () => table.Check(7, [Shared(), Shared()]));
        Assert.AreEqual((2, 2, 320L), table.GetTotal());

        // Another app has all of its own.
        using SurfaceImages other = table.AddSurface(8);
        other.Attach(table.Check(8, [Shared(), Shared(), Shared()]));

        first.Attach(images);
        second.Attach(table.Check(7, [Shared()]));
        first.Dispose();
        first.Dispose();
        CheckExhausted("0 MiB", () => table.Check(7, [Dma(Tiled, (0, 40))]));
        table.AddSurface(7).Dispose();
        second.Dispose();
        Assert.AreEqual((1, 3, 480L), table.GetTotal());

        static void CheckExhausted(string reason, Func<object> call)
        {
            var exception = Assert.ThrowsExactly<JsonRpcException>(() => call());
            Assert.AreEqual(JsonRpcErrorCodes.Exhausted, exception.Code);
            Assert.Contains(reason, exception.Message);
        }
    }

    [TestMethod]
    public void SurfaceThatHasEnded_CountsUntilItsLastWaitEnds()
    {
        SurfaceTable table = CreateTable(new SurfaceLimits { Surfaces = 1, WaitsPerSurface = 2 });
        SurfaceImages surface = table.AddSurface(7);
        Assert.IsTrue(surface.TryBeginWait());
        Assert.IsTrue(surface.TryBeginWait());
        Assert.IsFalse(surface.TryBeginWait());
        surface.EndWait();
        Assert.IsTrue(surface.TryBeginWait());

        // Its waits still have descriptors.
        surface.Dispose();
        surface.EndWait();
        Assert.ThrowsExactly<JsonRpcException>(() => table.AddSurface(7));
        surface.EndWait();
        table.AddSurface(7).Dispose();
        Assert.AreEqual((0, 0, 0L), table.GetTotal());
    }

    [TestMethod]
    public void Images_AreShownInOrder_AndFreeAfterTheNext()
    {
        (SurfaceImages surface, List<int> free) = CreateSurface(3);
        WaitingImage one = surface.Present(1)!, two = surface.Present(2)!;
        two.IsReady = true;

        // The first one is not finished, so nothing is shown.
        Assert.IsNull(surface.Next);
        Assert.IsNull(surface.Newest);
        one.IsReady = true;
        Assert.AreEqual(1, surface.Next!.Number);
        Assert.AreEqual(2, surface.Newest!.Number);
        Assert.IsNull(surface.TakeNext());
        Assert.AreEqual(1, surface.Current!.Number);

        AppImage previous = surface.TakeNext()!;
        Assert.AreEqual(2, surface.Current!.Number);
        Assert.IsEmpty(free);
        Assert.ThrowsExactly<InvalidOperationException>(surface.TakeNext);

        // A picture of the first image is taken, so it is free after that.
        previous.Use();
        previous.EndUse();
        Assert.IsEmpty(free);
        previous.EndUse();
        CollectionAssert.AreEqual(new[] { 1 }, free);
    }

    [TestMethod]
    public void AnImage_CanBePresentedAgain()
    {
        (SurfaceImages surface, List<int> free) = CreateSurface(2);
        WaitingImage old = surface.Present(1)!;
        WaitingImage two = surface.Present(2)!;
        WaitingImage one = surface.Present(1)!;
        Assert.IsTrue(old.Dropped.IsCancellationRequested);
        Assert.IsFalse(one.Dropped.IsCancellationRequested);
        one.IsReady = two.IsReady = true;
        surface.TakeNext();
        surface.TakeNext()!.EndUse();
        Assert.AreEqual(1, surface.Current!.Number);
        CollectionAssert.AreEqual(new[] { 2 }, free);

        // The one that is on the screen, too. It was never free.
        surface.Present(1)!.IsReady = true;
        surface.TakeNext()!.EndUse();
        Assert.AreEqual(1, surface.Current!.Number);
        CollectionAssert.AreEqual(new[] { 2 }, free);
    }

    [TestMethod]
    public void WrongNumbers_AreFound()
    {
        (SurfaceImages surface, _) = CreateSurface(2);
        foreach (int number in new[] { int.MinValue, 0, 3, int.MaxValue }) Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => surface.Present(number));
        Assert.AreEqual(3, surface.Attach(surface.Table.Check(7, [Shared()])));
        Assert.IsNull(surface.Present(2));
        Assert.IsNotNull(surface.Present(3));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => surface.Present(4));
    }

    [TestMethod]
    public void NewImages_ReplaceTheOldOnes_ExceptTheOneOnTheScreen()
    {
        (SurfaceImages surface, List<int> free) = CreateSurface(3);
        surface.Present(1)!.IsReady = true;
        surface.TakeNext();
        WaitingImage waiting = surface.Present(2)!;

        surface.Attach(surface.Table.Check(7, [Shared(), Shared()]));
        Assert.IsTrue(waiting.Dropped.IsCancellationRequested);
        Assert.IsNull(surface.Next);
        CollectionAssert.AreEquivalent(new[] { 101, 102 }, _closed);
        Assert.AreEqual((1, 3, 480L), surface.Table.GetTotal());

        surface.Present(4)!.IsReady = true;
        surface.TakeNext()!.EndUse();
        CollectionAssert.AreEquivalent(new[] { 100, 101, 102 }, _closed);

        // The app has given up the old ones itself.
        Assert.IsEmpty(free);
    }

    [TestMethod]
    public void AnImageOnTheScreen_OutlivesItsSurface()
    {
        (SurfaceImages surface, List<int> free) = CreateSurface(2);
        surface.Present(1)!.IsReady = true;
        surface.TakeNext();
        AppImage shown = surface.Current!;
        var card = new Part();
        var gpu = new Part();
        (shown.OnCard, shown.OnGpu) = (card, gpu);
        shown.Use();

        surface.Dispose();
        CollectionAssert.AreEqual(new[] { 101 }, _closed);
        Assert.IsFalse(card.IsDisposed);
        Assert.AreEqual((0, 1, 160L), surface.Table.GetTotal());

        shown.EndUse();
        Assert.IsTrue(card.IsDisposed && gpu.IsDisposed);
        Assert.AreEqual((0, 0, 0L), surface.Table.GetTotal());
        Assert.IsEmpty(free);
        Assert.ThrowsExactly<ObjectDisposedException>(() => surface.Attach([]));
    }

    private (SurfaceImages Surface, List<int> Free) CreateSurface(int images)
    {
        SurfaceTable table = CreateTable();
        SurfaceImages surface = table.AddSurface(7);
        List<int> free = [];
        surface.OnFree = image => free.Add(image.Number);
        surface.Attach(table.Check(7, [.. Enumerable.Range(0, images).Select(_ => Shared())]));
        return (surface, free);
    }

    private SurfaceTable CreateTable(SurfaceLimits? limits = null) =>
        new(limits ?? new SurfaceLimits(), (buffer, _) => _buffers.TryGetValue(buffer.DangerousGetRawFd(), out BufferInfo info) ? info : throw new InvalidOperationException("It is a file."));

    private SurfaceImage Shared(uint offset = 0, uint stride = 40, long size = 8192, FileSeals seals = Sealed) =>
        new(ImageMemory.SharedMemory, 10, 4, (uint)DrmPixelFormat.Xrgb8888, 0, [new ImagePlane(CreateDescriptor(new BufferInfo(size, seals, (0, 1, (ulong)_descriptor))), offset, stride)]);

    private SurfaceImage Dma(ulong modifier, params (uint Offset, uint Stride)[] parts)
    {
        // Each part comes with a descriptor of its own, for the same memory.
        var buffer = new BufferInfo(8192, FileSeals.None, (0, 2, (ulong)_descriptor));
        return new SurfaceImage(ImageMemory.DmaBuf, 10, 4, (uint)DrmPixelFormat.Argb8888, modifier, [.. parts.Select(part => new ImagePlane(CreateDescriptor(buffer), part.Offset, part.Stride))]);
    }

    private OwnedFd CreateDescriptor(BufferInfo? buffer = null)
    {
        int descriptor = _descriptor++;
        if (buffer is { } info) _buffers[descriptor] = info;
        return OwnedFd.CreateForTesting(descriptor, closed =>
        {
            _closed.Add(closed);
            return 0;
        });
    }

    private sealed class Part : IDisposable
    {
        internal bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }
}
