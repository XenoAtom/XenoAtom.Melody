// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class CpuComposerTests
{
    public required TestContext TestContext { get; init; }

    [TestMethod]
    public void RedAndBlue_AreExchanged_InEachPixel()
    {
        for (int count = 0; count < 12; count++)
        {
            byte[] source = [.. Enumerable.Range(1, count * 4).Select(static i => (byte)i)];
            var target = new byte[count * 4];
            CpuComposer.SwapRedAndBlue(source, target);
            for (int i = 0; i < count * 4; i += 4) CollectionAssert.AreEqual(new[] { source[i + 2], source[i + 1], source[i], source[i + 3] }, target[i..(i + 4)]);
        }
    }

    [TestMethod]
    [DataRow(DrmPixelFormat.Xrgb8888, 8, 0, 32)] // The whole picture at once
    [DataRow(DrmPixelFormat.Argb8888, 8, 64, 40)]
    [DataRow(DrmPixelFormat.Abgr8888, 8, 0, 32)]
    [DataRow(DrmPixelFormat.Xbgr8888, 5, 12, 20)] // Smaller than the picture
    [DataRow(DrmPixelFormat.Xrgb8888, 11, 0, 44)] // Larger
    public void Image_IsCopied_AndTheRestIsBlack(DrmPixelFormat format, int size, int offset, int stride)
    {
        bool isSwapped = format is DrmPixelFormat.Abgr8888 or DrmPixelFormat.Xbgr8888;
        AppImage image = CreateImage(format, size, size, (uint)offset, (uint)stride, (x, y) => isSwapped ? Color(x, y) >> 16 & 255 | Color(x, y) & 0xFF00 | (Color(x, y) & 255) << 16 : Color(x, y));
        const int Width = 8, Height = 8, Stride = 36;
        var target = new byte[Stride * Height];
        target.AsSpan().Fill(0xEE);
        CpuComposer.Copy(image, target, Stride, Width, Height);
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<uint> row = MemoryMarshal.Cast<byte, uint>(target.AsSpan(y * Stride, Width * 4));
            for (int x = 0; x < Width; x++) Assert.AreEqual(x < size && y < size ? Color(x, y) : 0, row[x] & 0xFFFFFF, $"{x}, {y}");
        }

        CpuComposer.Copy(null, target, Stride, Width, Height);
        for (int y = 0; y < Height; y++) Assert.IsFalse(target.AsSpan(y * Stride, Width * 4).ContainsAnyExcept((byte)0));
        image.Detach();

        static uint Color(int x, int y) => (uint)(x * 20 + 1) << 16 | (uint)(y * 20 + 2) << 8 | (uint)(x + y);
    }

    [TestMethod]
    public void EmptyFile_IsBlack_AndTakesNoMemory()
    {
        // The kernel would create the 64 MiB, and count them for whoever reads them through a mapping.
        AppImage image = CreateImage(DrmPixelFormat.Xrgb8888, 4096, 4096, 0, 4096 * 4, null);
        var target = new byte[1920 * 1080 * 4];
        target.AsSpan().Fill(0xEE);
        long start = Stopwatch.GetTimestamp();
        CpuComposer.Copy(image, target, 1920 * 4, 1920, 1080);
        TestContext.WriteLine($"1920 x 1080 in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
        Assert.IsFalse(target.AsSpan().ContainsAnyExcept((byte)0));
        using (FdLease lease = image.Buffer.Borrow())
        {
            XenoAtom.Melody.Linux.FileSystem.LinuxFs.Statx(lease.Fd, [], XenoAtom.Melody.Linux.FileSystem.StatxAtFlags.EmptyPath, XenoAtom.Melody.Linux.FileSystem.StatxMask.BasicStats, out var state).ThrowIfError("statx");
            Assert.AreEqual(0ul, state.Blocks);
        }
        image.Detach();
    }

    [TestMethod]
    public void BadDescriptors_AreRefused()
    {
        RequireLinux();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[4096]);
            using (OwnedFd file = Open()) Assert.ThrowsExactly<JsonRpc.JsonRpcException>(() => CheckOne(ImageMemory.SharedMemory, file));
            Check("not a dma-buf", ImageMemory.DmaBuf, Open);
            Check("not a dma-buf", ImageMemory.DmaBuf, () => CreateFile(4096, FileSeals.Shrink | FileSeals.Grow));
            Check("can change its size", ImageMemory.SharedMemory, () => CreateFile(4096, FileSeals.Seal));
            Check("its memory has 100 bytes", ImageMemory.SharedMemory, () => CreateFile(100, FileSeals.Shrink | FileSeals.Grow));
            Check("not a memory file", ImageMemory.SharedMemory, () => EventFd.Create(0).ThrowIfError("eventfd"));
        }
        finally
        {
            File.Delete(path);
        }

        using OwnedFd noFence = CreateFile(10, FileSeals.None);
        Assert.IsFalse(BufferInspector.IsFence(noFence));

        // The reason depends on the file system: a file of a tmpfs has seals, but nobody can add the ones that it needs.
        OwnedFd Open() => LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError("open a file");

        static void Check(string reason, ImageMemory memory, Func<OwnedFd> create)
        {
            OwnedFd buffer = create();
            var exception = Assert.ThrowsExactly<JsonRpc.JsonRpcException>(() => CheckOne(memory, buffer));
            Assert.Contains(reason, exception.Message);
            Assert.IsTrue(buffer.IsClosed);
        }

        static void CheckOne(ImageMemory memory, OwnedFd buffer)
            => new SurfaceTable(new SurfaceLimits(), BufferInspector.Inspect).Check(1, [new SurfaceImage(memory, 16, 16, (uint)DrmPixelFormat.Xrgb8888, 0, [new ImagePlane(buffer, 0, 64)])]);
    }

    private static AppImage CreateImage(DrmPixelFormat format, int width, int height, uint offset, uint stride, Func<int, int, uint>? getPixel)
    {
        RequireLinux();
        long size = offset + (long)stride * height;
        OwnedFd file = CreateFile(size, FileSeals.Shrink | FileSeals.Grow);
        if (getPixel is not null)
        {
            using FdLease lease = file.Borrow();
            for (int y = 0; y < height; y++)
            {
                uint[] row = [.. Enumerable.Range(0, width).Select(x => getPixel(x, y) | 0x55000000)];
                Assert.AreEqual(width * 4, LinuxIO.PWrite(lease.Fd, MemoryMarshal.AsBytes<uint>(row), offset + y * stride).ThrowIfError("write"));
            }
        }
        var table = new SurfaceTable(new SurfaceLimits(), BufferInspector.Inspect);
        return table.Check(1, [new SurfaceImage(ImageMemory.SharedMemory, width, height, (uint)format, 0, [new ImagePlane(file, offset, stride)])])[0];
    }

    private static OwnedFd CreateFile(long size, FileSeals seals)
    {
        OwnedFd file = MemFd.Create("image"u8, MemFdFlags.CloExec | MemFdFlags.AllowSealing).ThrowIfError("create a memory file");
        using FdLease lease = file.Borrow();
        LinuxIO.Ftruncate(lease.Fd, size).ThrowIfError("ftruncate");
        MemFd.AddSeals(lease.Fd, seals).ThrowIfError("seal");
        return file;
    }

    private static void RequireLinux()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Memory files exist only on Linux.");
    }
}
