// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO;
using System.IO.Compression;
using System.Linq;
using XenoAtom.Melody.Builder.Kernel;
using ZstdSharp;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class KernelModulePlannerTests
{
    private const string SampleModulesDep = """
        # Synthetic Alpine modules.dep
        kernel/drivers/virtio/virtio.ko.gz:
        kernel/drivers/virtio/virtio_ring.ko.gz:
        kernel/drivers/virtio/virtio_pci_modern_dev.ko.gz:
        kernel/drivers/virtio/virtio_pci.ko.gz: kernel/drivers/virtio/virtio.ko.gz kernel/drivers/virtio/virtio_ring.ko.gz kernel/drivers/virtio/virtio_pci_modern_dev.ko.gz
        kernel/drivers/block/virtio_blk.ko.zst: kernel/drivers/virtio/virtio.ko.gz kernel/drivers/virtio/virtio_ring.ko.gz
        kernel/drivers/gpu/drm/drm.ko.zst:
        kernel/drivers/gpu/drm/virtio/virtio-gpu.ko.zst: kernel/drivers/gpu/drm/drm.ko.zst kernel/drivers/virtio/virtio.ko.gz kernel/drivers/virtio/virtio_ring.ko.gz
        """;

    [TestMethod]
    public void ResolveLoadOrder_ReturnsTopologicalDependencyOrder_AndNormalizesHyphens()
    {
        var planner = KernelModulePlanner.Parse(SampleModulesDep);
        var order = planner.ResolveLoadOrder(["virtio_gpu", "virtio-blk", "virtio_pci"]);
        var names = order.Select(static e => e.ModuleName).ToList();

        Assert.AreEqual(7, names.Count);
        Assert.IsTrue(names.IndexOf("virtio") < names.IndexOf("virtio_gpu"));
        Assert.IsTrue(names.IndexOf("virtio_ring") < names.IndexOf("virtio_gpu"));
        Assert.IsTrue(names.IndexOf("drm") < names.IndexOf("virtio_gpu"));
        Assert.IsTrue(names.IndexOf("virtio") < names.IndexOf("virtio_blk"));
        Assert.IsTrue(names.IndexOf("virtio_pci_modern_dev") < names.IndexOf("virtio_pci"));
    }

    [TestMethod]
    public void ResolveLoadOrder_DetectsDependencyCycles()
    {
        var planner = KernelModulePlanner.Parse("""
            kernel/a.ko: kernel/b.ko
            kernel/b.ko: kernel/a.ko
            """);

        Assert.ThrowsExactly<InvalidDataException>(() => planner.ResolveLoadOrder(["a"]));
    }

    [TestMethod]
    public void DecompressModule_SupportsKoGzAndKoZstAndRawKo()
    {
        var fakeElf = new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0xAA, 0xBB, 0xCC, 0xDD };

        // .ko passthrough
        var raw = KernelModulePlanner.DecompressModule("kernel/drivers/virtio/virtio.ko", fakeElf);
        Assert.AreEqual("kernel/drivers/virtio/virtio.ko", raw.UncompressedRelativePath);
        CollectionAssert.AreEqual(fakeElf, raw.Data);

        // .ko.gz
        byte[] gzBytes;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                gz.Write(fakeElf);
            }

            gzBytes = ms.ToArray();
        }

        var fromGz = KernelModulePlanner.DecompressModule("kernel/drivers/virtio/virtio_pci.ko.gz", gzBytes);
        Assert.AreEqual("virtio_pci", fromGz.ModuleName);
        Assert.AreEqual("kernel/drivers/virtio/virtio_pci.ko", fromGz.UncompressedRelativePath);
        CollectionAssert.AreEqual(fakeElf, fromGz.Data);

        // .ko.zst
        byte[] zstBytes;
        using (var ms = new MemoryStream())
        {
            using (var zstd = new CompressionStream(ms, level: 1, leaveOpen: true))
            {
                zstd.Write(fakeElf);
            }

            zstBytes = ms.ToArray();
        }

        var fromZst = KernelModulePlanner.DecompressModule("kernel/drivers/gpu/drm/virtio/virtio-gpu.ko.zst", zstBytes);
        Assert.AreEqual("virtio_gpu", fromZst.ModuleName);
        Assert.AreEqual("kernel/drivers/gpu/drm/virtio/virtio-gpu.ko", fromZst.UncompressedRelativePath);
        CollectionAssert.AreEqual(fakeElf, fromZst.Data);
    }

    [TestMethod]
    public void DecompressModule_RejectsNonElfPayloadWhenValidationEnabled()
    {
        Assert.ThrowsExactly<InvalidDataException>(() =>
            KernelModulePlanner.DecompressModule("kernel/bad.ko", "NOT_AN_ELF"u8.ToArray(), validateElfMagic: true));
    }
}
