using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class SurfaceTableRegressionTests
{
    private static ClientSurfaceDescriptor Descriptor(uint surfaceId = 1) =>
        new(1, surfaceId, 4, 4, DrmPixelFormat.Xrgb8888, 0, SurfaceBackingKind.SealedMemFd,
            [new(0, 16, 0)], [64UL], FileSeals.Shrink | FileSeals.Grow);

    private static CompositorSurfaceTable Table(
        Func<OwnedFd, SurfaceBackingKind, SurfaceBackingInfo>? inspect = null,
        SurfaceQuotaPolicy? policy = null) =>
        new(policy, inspect ?? ((fd, _) => new(64, FileSeals.Shrink | FileSeals.Grow, 0, 1, (ulong)fd.DangerousGetRawFd())),
            _ => true);

    [TestMethod]
    public void KernelFootprintDrivesQuotasAndProbeFailuresRollBack()
    {
        int closed = 0;
        OwnedFd Fd(int raw) => OwnedFd.CreateForTesting(raw, _ => { closed++; return 0; });
        using var tooLarge = Table((_, _) => new(4096, FileSeals.Shrink | FileSeals.Grow, 0, 1, 1),
            new SurfaceQuotaPolicy { MaxBytesPerClient = 1024 });
        Assert.AreEqual(SurfaceValidationError.QuotaExceeded,
            tooLarge.TryRegisterSurface(Descriptor(), [Fd(10)], null, null, out _).Error);
        Assert.AreEqual(1, closed);
        using var failingProbe = Table((_, _) => throw new InvalidOperationException("Backing disappeared."));
        Assert.IsFalse(failingProbe.TryRegisterSurface(Descriptor(), [Fd(11)], null, null, out _).IsValid);
        Assert.AreEqual(2, closed);
        Assert.AreEqual(new CompositorSurfaceUsage(0, 0, 0), failingProbe.GetUsage());
    }

    [TestMethod]
    public void ClaimedSealsAndSizesCannotOverrideKernelMetadata()
    {
        using var unsealed = Table((_, _) => new(64, FileSeals.None, 0, 1, 1));
        using var shortBacking = Table((_, _) => new(63, FileSeals.Shrink | FileSeals.Grow, 0, 1, 1));
        int closed = 0;
        var fd = OwnedFd.CreateForTesting(10, _ => { closed++; return 0; });
        Assert.AreEqual(SurfaceValidationError.MissingRequiredMemFdSeals,
            unsealed.TryRegisterSurface(Descriptor(), [fd], null, null, out _).Error);
        Assert.AreEqual(1, closed);
        fd = OwnedFd.CreateForTesting(11, _ => { closed++; return 0; });
        Assert.AreEqual(SurfaceValidationError.ExtentOverflowOrOutOfBounds,
            shortBacking.TryRegisterSurface(Descriptor(), [fd], null, null, out _).Error);
        Assert.AreEqual(2, closed);

        using var mandatorySeals = Table((_, _) => new(64, FileSeals.None, 0, 1, 1),
            new SurfaceQuotaPolicy { RequiredMemFdSeals = FileSeals.None });
        fd = OwnedFd.CreateForTesting(12, _ => { closed++; return 0; });
        Assert.IsFalse(mandatorySeals.TryRegisterSurface(Descriptor(), [fd], null, null, out _).IsValid);
        Assert.AreEqual(3, closed);
    }

    [TestMethod]
    public void ReplacementRollbackPreservesExistingResourcesAndQuota()
    {
        var closed = new List<int>();
        OwnedFd Fd(int raw) => OwnedFd.CreateForTesting(raw, x => { closed.Add(x); return 0; });
        using var table = Table(policy: new SurfaceQuotaPolicy { MaxSurfacesPerClient = 1, MaxBytesPerClient = 64 });
        var originalFd = Fd(10);
        Assert.IsTrue(table.TryRegisterSurface(Descriptor(), [originalFd], null, null, out var original).IsValid);
        Assert.IsNotNull(original);
        Assert.IsFalse(table.TryRegisterSurface(Descriptor() with { Width = 5 }, [Fd(11)], null, null, out _).IsValid);
        Assert.IsFalse(original.IsDisposed);
        Assert.AreEqual((1, 64UL), table.GetClientUsage(1));
        CollectionAssert.AreEqual(new[] { 11 }, closed);

        // Reusing an OwnedFd already transferred to the table must not destroy the previous entry.
        Assert.IsFalse(table.TryRegisterSurface(Descriptor(), [originalFd], null, null, out _).IsValid);
        Assert.IsFalse(originalFd.IsClosed);
        Assert.IsTrue(table.TryRegisterSurface(Descriptor(), [Fd(12)], null, null, out var replacement).IsValid);
        Assert.IsTrue(original.IsDisposed);
        Assert.AreEqual((1, 64UL), table.GetClientUsage(1));
        Assert.IsNotNull(replacement);
        replacement.Dispose(); // Disposing a public entry also releases accounting.
        Assert.AreEqual(new CompositorSurfaceUsage(0, 0, 0), table.GetUsage());
        CollectionAssert.AreEquivalent(new[] { 10, 11, 12 }, closed);
    }

    [TestMethod]
    public void DuplicateAndUnusedDescriptorsAreConsumedOnce()
    {
        int closed = 0;
        using var table = Table();
        var fd = OwnedFd.CreateForTesting(10, _ => { closed++; return 0; });
        Assert.IsFalse(table.TryRegisterSurface(Descriptor(), [fd, fd], null, null, out _).IsValid);
        Assert.AreEqual(1, closed);
        fd = OwnedFd.CreateForTesting(11, _ => { closed++; return 0; });
        Assert.IsFalse(table.TryRegisterSurface(Descriptor(), [fd], fd, null, out _).IsValid);
        Assert.AreEqual(2, closed);
        var a = OwnedFd.CreateForTesting(12, _ => { closed++; return 0; });
        var b = OwnedFd.CreateForTesting(13, _ => { closed++; return 0; });
        Assert.IsFalse(table.TryRegisterSurface(Descriptor(), [a, b], null, null, out _).IsValid);
        Assert.AreEqual(4, closed);
    }

    [TestMethod]
    public void BackingAliasesAndInvalidFencesAreRejected()
    {
        using var table = Table((_, _) => new(64, FileSeals.Shrink | FileSeals.Grow, 0, 1, 7));
        int closed = 0;
        OwnedFd Fd(int raw) => OwnedFd.CreateForTesting(raw, _ => { closed++; return 0; });
        var descriptor = Descriptor() with { Format = DrmPixelFormat.Nv12, Planes = [new(0, 4, 0), new(16, 4, 1)] };
        Assert.IsFalse(table.TryRegisterSurface(descriptor, [Fd(10), Fd(11)], null, null, out _).IsValid);
        Assert.AreEqual(2, closed);
        using var badFences = new CompositorSurfaceTable(null, (_, _) => new(64, FileSeals.None, 0, 1, 1), _ => false);
        Assert.IsFalse(badFences.TryRegisterSurface(Descriptor(), [Fd(12)], Fd(13), null, out _).IsValid);
        Assert.AreEqual(4, closed);
    }

    [TestMethod]
    public void DescriptorCollectionsAreSnapshottedAndReleaseFenceSelfAssignmentIsSafe()
    {
        int closed = 0;
        OwnedFd Fd(int raw) => OwnedFd.CreateForTesting(raw, _ => { closed++; return 0; });
        using var table = Table();
        SurfacePlaneDescriptor[] planes = [new(0, 16, 0)];
        var backing = Fd(10);
        var fence = Fd(11);
        Assert.IsTrue(table.TryRegisterSurface(Descriptor() with { Planes = planes }, [backing], null, fence, out var entry).IsValid);
        Assert.IsNotNull(entry);
        planes[0] = new(ulong.MaxValue, uint.MaxValue, 99);
        Assert.AreEqual(new SurfacePlaneDescriptor(0, 16, 0), entry.Descriptor.Planes[0]);
        entry.SetReleaseFence(fence);
        Assert.AreEqual(0, closed);
        Assert.ThrowsExactly<ArgumentException>(() => entry.SetReleaseFence(backing));
        Assert.IsFalse(backing.IsClosed);
        Assert.AreEqual(1, table.CleanupClient(1));
        Assert.AreEqual(2, closed);
        Assert.IsTrue(entry.IsDisposed);
        Assert.AreEqual(0, table.CleanupClient(1));
        Assert.AreEqual(2, closed);
    }

    [TestMethod]
    public void NullMetadataAndDisposedTableStillConsumeTransferredFds()
    {
        using var table = Table();
        int closed = 0;
        var fd = OwnedFd.CreateForTesting(10, _ => { closed++; return 0; });
        Assert.ThrowsExactly<ArgumentNullException>(() => table.TryRegisterSurface(null!, [fd], null, null, out _));
        Assert.AreEqual(1, closed);
        table.Dispose();
        fd = OwnedFd.CreateForTesting(11, _ => { closed++; return 0; });
        Assert.IsFalse(table.TryRegisterSurface(Descriptor(), [fd], null, null, out _).IsValid);
        Assert.AreEqual(2, closed);
    }
}