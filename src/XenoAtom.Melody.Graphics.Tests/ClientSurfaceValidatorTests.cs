using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class ClientSurfaceValidatorTests
{
    [TestMethod]
    public void Validate_AcceptsValidSinglePlaneAndMultiPlaneDmaBufAndSealedMemFd()
    {
        // 1. Valid single-plane XRGB8888 dma-buf (1280x720)
        var dmaSingle = new ClientSurfaceDescriptor(
            ClientId: 1,
            SurfaceId: 10,
            Width: 1280,
            Height: 720,
            Format: DrmPixelFormat.Xrgb8888,
            Modifier: DrmFormatModifiers.Linear,
            BackingKind: SurfaceBackingKind.DmaBuf,
            Planes: [new SurfacePlaneDescriptor(Offset: 0, Stride: 1280 * 4, FdIndex: 0)],
            BackingFileSizes: [1280UL * 720UL * 4UL]);

        var res1 = ClientSurfaceValidator.Validate(dmaSingle);
        Assert.IsTrue(res1.IsValid, res1.Message);
        Assert.AreEqual(1280UL * 720UL * 4UL, res1.ComputedByteSize);

        // 2. Valid 2-plane NV12 linear sealed memfd sharing one backing FD
        ulong yBytes = 640UL * 480UL;
        ulong uvBytes = 640UL * 240UL;
        var nv12MemFd = new ClientSurfaceDescriptor(
            ClientId: 2,
            SurfaceId: 20,
            Width: 640,
            Height: 480,
            Format: DrmPixelFormat.Nv12,
            Modifier: DrmFormatModifiers.Linear,
            BackingKind: SurfaceBackingKind.SealedMemFd,
            Planes:
            [
                new SurfacePlaneDescriptor(Offset: 0, Stride: 640, FdIndex: 0),
                new SurfacePlaneDescriptor(Offset: yBytes, Stride: 640, FdIndex: 0),
            ],
            BackingFileSizes: [yBytes + uvBytes],
            MemFdSeals: FileSeals.Shrink | FileSeals.Grow | FileSeals.Seal);

        var res2 = ClientSurfaceValidator.Validate(nv12MemFd);
        Assert.IsTrue(res2.IsValid, res2.Message);
        Assert.AreEqual(yBytes + uvBytes, res2.ComputedByteSize);

        // 3. Valid tiled dma-buf with auxiliary compression plane (2 planes for XRGB8888 with non-linear modifier)
        var tiledAux = new ClientSurfaceDescriptor(
            ClientId: 3,
            SurfaceId: 30,
            Width: 1024,
            Height: 768,
            Format: DrmPixelFormat.Xrgb8888,
            Modifier: 0x0100000000000004UL,
            BackingKind: SurfaceBackingKind.DmaBuf,
            Planes:
            [
                new SurfacePlaneDescriptor(Offset: 0, Stride: 4096, FdIndex: 0),
                new SurfacePlaneDescriptor(Offset: 4096UL * 768UL, Stride: 64, FdIndex: 0),
            ],
            BackingFileSizes: [4096UL * 768UL + 64UL * 768UL]);

        var res3 = ClientSurfaceValidator.Validate(tiledAux);
        Assert.IsTrue(res3.IsValid, res3.Message);
    }

    [TestMethod]
    public void Validate_RejectsMalformedDimensionsOverflowSealsModifiersAndQuotas()
    {
        var policy = new SurfaceQuotaPolicy
        {
            MaxWidth = 4096,
            MaxHeight = 4096,
            MaxSurfacesPerClient = 2,
            MaxBytesPerClient = 4UL * 1024UL * 1024UL,
            MaxTotalBytes = 6UL * 1024UL * 1024UL,
        };

        // Zero IDs
        Assert.AreEqual(
            SurfaceValidationError.InvalidIdentifier,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(0, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 256, 0)]), policy).Error);

        // Oversized dimensions
        Assert.AreEqual(
            SurfaceValidationError.InvalidDimensions,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 8192, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 32768, 0)]), policy).Error);

        // Odd NV12 dimensions
        Assert.AreEqual(
            SurfaceValidationError.InvalidDimensions,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 63, 64, DrmPixelFormat.Nv12, 0, SurfaceBackingKind.DmaBuf, [new(0, 64, 0), new(4096, 64, 0)]), policy).Error);

        // Unsupported format
        Assert.AreEqual(
            SurfaceValidationError.UnsupportedFormat,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Invalid, 0, SurfaceBackingKind.DmaBuf, [new(0, 256, 0)]), policy).Error);

        // Invalid plane count (0 and 5)
        Assert.AreEqual(
            SurfaceValidationError.InvalidPlaneCount,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, []), policy).Error);
        Assert.AreEqual(
            SurfaceValidationError.InvalidPlaneCount,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 1, SurfaceBackingKind.DmaBuf, [new(0, 256, 0), new(0, 256, 0), new(0, 256, 0), new(0, 256, 0), new(0, 256, 0)]), policy).Error);

        // Stride smaller than width * 4
        Assert.AreEqual(
            SurfaceValidationError.InvalidStride,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 252, 0)]), policy).Error);

        // 64-bit offset + stride * height overflow
        Assert.AreEqual(
            SurfaceValidationError.ExtentOverflowOrOutOfBounds,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(ulong.MaxValue - 16, 256, 0)]), policy).Error);

        // Plane extends past backing FD size
        Assert.AreEqual(
            SurfaceValidationError.ExtentOverflowOrOutOfBounds,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 256, 0)], BackingFileSizes: [256UL * 64UL - 1UL]), policy).Error);

        // Out-of-range FD index
        Assert.AreEqual(
            SurfaceValidationError.InvalidFdIndex,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 256, 1)], BackingFileSizes: [256UL * 64UL]), policy).Error);

        // Unsealed memfd rejected
        Assert.AreEqual(
            SurfaceValidationError.MissingRequiredMemFdSeals,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.SealedMemFd, [new(0, 256, 0)], MemFdSeals: FileSeals.Shrink), policy).Error);

        // Non-linear modifier on sealed memfd rejected
        Assert.AreEqual(
            SurfaceValidationError.InvalidModifier,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0x0100000000000001UL, SurfaceBackingKind.SealedMemFd, [new(0, 256, 0)], MemFdSeals: FileSeals.Shrink | FileSeals.Grow), policy).Error);

        // Invalid modifier on dma-buf rejected
        Assert.AreEqual(
            SurfaceValidationError.InvalidModifier,
            ClientSurfaceValidator.Validate(new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, DrmFormatModifiers.Invalid, SurfaceBackingKind.DmaBuf, [new(0, 256, 0)]), policy).Error);

        // Quota exceeded (surface count, client bytes, global bytes)
        var validSmall = new ClientSurfaceDescriptor(1, 1, 64, 64, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 256, 0)]);
        Assert.AreEqual(SurfaceValidationError.QuotaExceeded, ClientSurfaceValidator.Validate(validSmall, policy, currentClientSurfaceCount: 2).Error);
        Assert.AreEqual(SurfaceValidationError.QuotaExceeded, ClientSurfaceValidator.Validate(validSmall, policy, currentClientBytes: policy.MaxBytesPerClient).Error);
        Assert.AreEqual(SurfaceValidationError.QuotaExceeded, ClientSurfaceValidator.Validate(validSmall, policy, currentTotalBytes: policy.MaxTotalBytes).Error);
    }

    [TestMethod]
    public void CompositorSurfaceTable_EnforcesQuotasDisposesRejectedFdsAndCleansUpDeadClients()
    {
        var policy = new SurfaceQuotaPolicy
        {
            MaxSurfacesPerClient = 2,
            MaxBytesPerClient = 200_000,
            MaxTotalBytes = 300_000,
        };

        var closedFds = new List<int>();
        OwnedFd MakeFd(int id) => OwnedFd.CreateForTesting(id, raw =>
        {
            closedFds.Add(raw);
            return 0;
        });

        using var table = new CompositorSurfaceTable(policy,
            (fd, _) => new SurfaceBackingInfo(40_000, FileSeals.None, 0, 0, (ulong)fd.DangerousGetRawFd()),
            _ => true);

        // Client 1 registers two valid 100x100 XRGB8888 surfaces (40,000 bytes each) with acquire fences.
        var desc1A = new ClientSurfaceDescriptor(1, 1, 100, 100, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 400, 0)], [40_000UL], HasAcquireFence: true);
        var desc1B = new ClientSurfaceDescriptor(1, 2, 100, 100, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 400, 0)], [40_000UL]);

        Assert.IsTrue(table.TryRegisterSurface(desc1A, [MakeFd(10)], MakeFd(11), null, out var entry1A).IsValid);
        Assert.IsNotNull(entry1A);
        Assert.IsTrue(entry1A.HasAcquireFence);

        Assert.IsTrue(table.TryRegisterSurface(desc1B, [MakeFd(12)], null, null, out _).IsValid);
        Assert.AreEqual((2, 80_000UL), table.GetClientUsage(1));

        // 3rd surface for Client 1 violates MaxSurfacesPerClient=2 -> MUST close supplied FDs immediately!
        var desc1C = new ClientSurfaceDescriptor(1, 3, 100, 100, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 400, 0)], [40_000UL]);
        var rejected = table.TryRegisterSurface(desc1C, [MakeFd(13)], MakeFd(14), null, out var rejectedEntry);
        Assert.IsFalse(rejected.IsValid);
        Assert.AreEqual(SurfaceValidationError.QuotaExceeded, rejected.Error);
        Assert.IsNull(rejectedEntry);
        CollectionAssert.Contains(closedFds, 13);
        CollectionAssert.Contains(closedFds, 14);

        // Client 2 registers one surface (40,000 bytes).
        var desc2A = new ClientSurfaceDescriptor(2, 1, 100, 100, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.DmaBuf, [new(0, 400, 0)], [40_000UL]);
        Assert.IsTrue(table.TryRegisterSurface(desc2A, [MakeFd(20)], null, null, out _).IsValid);
        Assert.AreEqual(new CompositorSurfaceUsage(ClientCount: 2, SurfaceCount: 3, TotalBytes: 120_000UL), table.GetUsage());

        // Peer-death cleanup for Client 1 disposes all of Client 1's FDs and leaves Client 2 intact.
        int cleaned = table.CleanupClient(1);
        Assert.AreEqual(2, cleaned);
        Assert.AreEqual((0, 0UL), table.GetClientUsage(1));
        Assert.AreEqual(new CompositorSurfaceUsage(ClientCount: 1, SurfaceCount: 1, TotalBytes: 40_000UL), table.GetUsage());
        CollectionAssert.Contains(closedFds, 10);
        CollectionAssert.Contains(closedFds, 11);
        CollectionAssert.Contains(closedFds, 12);
        CollectionAssert.DoesNotContain(closedFds, 20);
        Assert.IsTrue(entry1A.IsDisposed);

        // Removing Client 2's surface disposes FD 20 and zeroes global accounting.
        Assert.IsTrue(table.RemoveSurface(2, 1));
        CollectionAssert.Contains(closedFds, 20);
        Assert.AreEqual(new CompositorSurfaceUsage(0, 0, 0), table.GetUsage());
    }
}
