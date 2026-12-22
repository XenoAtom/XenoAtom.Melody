using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class ClientSurfaceFrameTests
{
    private int _reads;

    [TestMethod]
    public void Update_CopiesEachNewSurfaceOnce_WithoutThePaddingOfItsRows()
    {
        using var table = CreateTable();
        var frame = new ClientSurfaceFrame(16, 8, Read);
        frame.Update(table, 1, 1);
        Assert.AreEqual(0, frame.Width);

        Register(table, 8, 4, stride: 48, fd: 10);
        frame.Update(table, 1, 1);
        Assert.AreEqual((8, 4), (frame.Width, frame.Height));
        AssertPixels(frame, stride: 48, fd: 10);

        int reads = _reads;
        frame.Update(table, 1, 1);
        Assert.AreEqual(reads, _reads, "An unchanged surface must not be read again.");

        Register(table, 16, 8, stride: 64, fd: 11);
        frame.Update(table, 1, 1);
        AssertPixels(frame, stride: 64, fd: 11);

        table.CleanupClient(1);
        frame.Update(table, 1, 1);
        Assert.AreEqual(0, frame.Width);
        Assert.IsTrue(frame.Pixels.IsEmpty);
    }

    [TestMethod]
    public void Update_ShowsNothing_ForASurfaceThatIsTooLargeOrCannotBeRead()
    {
        using var table = CreateTable();
        var frame = new ClientSurfaceFrame(16, 8, Read);
        Register(table, 17, 8, stride: 68, fd: 10);
        frame.Update(table, 1, 1);
        Assert.AreEqual(0, frame.Width);
        Assert.AreEqual(0, _reads);

        Register(table, 16, 8, stride: 64, fd: 11, DrmPixelFormat.Xrgb8888);
        frame.Update(table, 1, 1);
        Assert.AreEqual(0, frame.Width);

        var failing = new ClientSurfaceFrame(16, 8, (_, _, _) => LinuxError.IOError);
        Register(table, 16, 8, stride: 64, fd: 12);
        failing.Update(table, 1, 1);
        Assert.AreEqual(0, failing.Width);

        var truncated = new ClientSurfaceFrame(16, 8, (_, _, _) => LinuxResult<int>.Success(0));
        truncated.Update(table, 1, 1);
        Assert.AreEqual(0, truncated.Width);
    }

    [TestMethod]
    [DataRow(1280, 720)]
    [DataRow(1920, 1080)]
    [DataRow(3840, 2160)]
    public void Dashboard_DrawsTheFrameInItsRectangleOnly(int width, int height)
    {
        DiagnosticRect rect = DiagnosticSurfaceCanvas.GetAppSurfaceRect(width, height);
        Assert.IsTrue(rect.Width >= 256 && rect.Height >= 100, rect.ToString());
        Assert.IsTrue(rect.Width <= 960 && rect.Height <= 540, rect.ToString());

        // The longest status text, which must stay visible
        var state = new DiagnosticDashboardState { DisplayDiagnosticNote = new string('N', 200) };
        var before = new byte[width * height * 4];
        DiagnosticSurfaceCanvas.RenderDashboard(before, width, height, state);

        using var table = CreateTable();
        Register(table, rect.Width, rect.Height, stride: (uint)rect.Width * 4, fd: 10);
        state.AppFrame = new ClientSurfaceFrame(rect.Width, rect.Height, Read);
        state.AppFrame.Update(table, 1, 1);
        var after = new byte[before.Length];
        DiagnosticSurfaceCanvas.RenderDashboard(after, width, height, state);

        for (int y = 0; y < height; y++)
        {
            // The frame has a border of one pixel
            bool inside = y >= rect.Y - 1 && y <= rect.Y + rect.Height;
            int x0 = inside ? rect.X - 1 : 0;
            int x1 = inside ? rect.X + rect.Width + 1 : 0;
            int row = y * width * 4;
            Assert.IsTrue(before.AsSpan(row, x0 * 4).SequenceEqual(after.AsSpan(row, x0 * 4)), $"left of the frame, row {y}");
            Assert.IsTrue(before.AsSpan(row + x1 * 4, (width - x1) * 4).SequenceEqual(after.AsSpan(row + x1 * 4, (width - x1) * 4)), $"right of the frame, row {y}");
        }

        // No status text was below the frame
        int background = ((rect.Y * width) + rect.X) * 4;
        for (int y = rect.Y; y < rect.Y + rect.Height; y++)
        {
            for (int x = rect.X; x < rect.X + rect.Width; x++)
            {
                Assert.IsTrue(before.AsSpan(((y * width) + x) * 4, 4).SequenceEqual(before.AsSpan(background, 4)), $"text at {x},{y}");
            }
        }
        Assert.IsTrue(after.AsSpan(background, 4).SequenceEqual(state.AppFrame.Pixels[..4]));
    }

    [TestMethod]
    public void AppSurfaceRect_IsEmptyOnASmallDisplay()
    {
        Assert.AreEqual(default, DiagnosticSurfaceCanvas.GetAppSurfaceRect(320, 180));
        Assert.AreEqual(default, DiagnosticSurfaceCanvas.GetAppSurfaceRect(0, 0));
    }

    private static CompositorSurfaceTable CreateTable() => new(
        null,
        (fd, _) => new SurfaceBackingInfo(64 * 1024 * 1024, FileSeals.Shrink | FileSeals.Grow | FileSeals.Write | FileSeals.Seal, 0, 0, (ulong)fd.DangerousGetRawFd()),
        _ => false);

    private static void Register(CompositorSurfaceTable table, int width, int height, uint stride, int fd, DrmPixelFormat format = DrmPixelFormat.Abgr8888)
    {
        var descriptor = new ClientSurfaceDescriptor(1, 1, width, height, format, DrmFormatModifiers.Linear, SurfaceBackingKind.SealedMemFd, [new(0, stride, 0)]);
        SurfaceValidationResult result = table.TryRegisterSurface(descriptor, [OwnedFd.CreateForTesting(fd, _ => 0)], null, null, out _);
        Assert.IsTrue(result.IsValid, result.Message);
    }

    // The content of a file depends on its FD. It is returned in small parts, as the kernel is allowed to do.
    private LinuxResult<int> Read(BorrowedFd fd, Span<byte> buffer, long offset)
    {
        _reads++;
        int count = Math.Min(buffer.Length, 1000);
        for (int i = 0; i < count; i++) buffer[i] = Content(fd.RawFd, offset + i);
        return LinuxResult<int>.Success(count);
    }

    private static byte Content(int fd, long offset) => (byte)((offset * 7) + (offset >> 8) + fd);

    private static void AssertPixels(ClientSurfaceFrame frame, int stride, int fd)
    {
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width * 4; x++)
            {
                Assert.AreEqual(Content(fd, (y * stride) + x), frame.Pixels[(y * frame.Width * 4) + x], $"byte {x} of row {y}");
            }
        }
    }
}
