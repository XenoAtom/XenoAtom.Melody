// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO;
using System.IO.Compression;
using System.Linq;
using XenoAtom.Melody.Builder.Kernel;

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
            using (var zstd = new ZstandardStream(ms, CompressionLevel.Fastest, leaveOpen: true))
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

    [TestMethod]
    public void BuildPackageSet_PreservesCompressedModulesResolvesFeaturesAndSoftDeps()
    {
        var fs = new XenoAtom.UnixTools.UnixInMemoryFileSystem();
        const string release = "6.12.120-0-lts";
        const string root = "/lib/modules/" + release + "/";

        byte[] gzMagic = [0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02];
        byte[] zstMagic = [0x28, 0xB5, 0x2F, 0xFD, 0x01, 0x02];

        void AddText(string rel, string text) =>
            fs.CreateFile(root + rel, new XenoAtom.UnixTools.UnixFileContent(System.Text.Encoding.UTF8.GetBytes(text)), createIntermediateDirectories: true);
        void AddBin(string rel, byte[] data) =>
            fs.CreateFile(root + rel, new XenoAtom.UnixTools.UnixFileContent(data), createIntermediateDirectories: true);

        AddText("modules.dep", """
            kernel/drivers/virtio/virtio.ko.gz:
            kernel/drivers/virtio/virtio_pci.ko.gz: kernel/drivers/virtio/virtio.ko.gz
            kernel/crypto/crc32c_generic.ko.gz:
            kernel/fs/ext4/ext4.ko.zst:
            kernel/drivers/sound/unused_audio.ko.gz:
            """);
        AddText("modules.alias", """
            alias pci:v00001AF4d*sv*sd*bc*sc*i* virtio_pci
            alias fs-ext4 ext4
            alias crc32c crc32c_generic
            alias pci:v0000DEADd* unused_audio
            """);
        AddText("modules.softdep", """
            softdep ext4 pre: crc32c
            softdep unused_audio pre: something
            """);
        AddText("modules.builtin", "kernel/drivers/tty/serial/8250/8250.ko\n");
        AddText("modules.order", """
            kernel/drivers/virtio/virtio.ko
            kernel/drivers/virtio/virtio_pci.ko
            kernel/fs/ext4/ext4.ko
            kernel/drivers/sound/unused_audio.ko
            """);

        AddBin("kernel/drivers/virtio/virtio.ko.gz", gzMagic);
        AddBin("kernel/drivers/virtio/virtio_pci.ko.gz", gzMagic);
        AddBin("kernel/crypto/crc32c_generic.ko.gz", gzMagic);
        AddBin("kernel/fs/ext4/ext4.ko.zst", zstMagic);
        AddBin("kernel/drivers/sound/unused_audio.ko.gz", gzMagic);

        var packageSet = KernelModulePlanner.BuildPackageSet(fs, release, ["virtio", "ext4"]);

        // Compressed payloads preserved verbatim; softdep crc32c_generic pulled automatically; unused_audio excluded.
        Assert.AreEqual(4, packageSet.Modules.Count);
        var paths = packageSet.Modules.Select(m => m.RelativePath).ToHashSet();
        Assert.IsTrue(paths.Contains("kernel/drivers/virtio/virtio.ko.gz"));
        Assert.IsTrue(paths.Contains("kernel/drivers/virtio/virtio_pci.ko.gz"));
        Assert.IsTrue(paths.Contains("kernel/fs/ext4/ext4.ko.zst"));
        Assert.IsTrue(paths.Contains("kernel/crypto/crc32c_generic.ko.gz"));
        Assert.IsFalse(paths.Contains("kernel/drivers/sound/unused_audio.ko.gz"));
        CollectionAssert.AreEqual(zstMagic, packageSet.Modules.Single(m => m.ModuleName == "ext4").Data);

        StringAssert.Contains(packageSet.ModulesAliasContent, "alias pci:v00001AF4d*sv*sd*bc*sc*i* virtio_pci");
        StringAssert.Contains(packageSet.ModulesAliasContent, "alias crc32c crc32c_generic");
        Assert.IsFalse(packageSet.ModulesAliasContent.Contains("unused_audio"));
        StringAssert.Contains(packageSet.ModulesSoftDepContent, "softdep ext4 pre: crc32c");
        Assert.IsFalse(packageSet.ModulesSoftDepContent.Contains("unused_audio"));
    }

    [TestMethod]
    [DataRow("kernel/drivers/virtio/virtio.ko.gz", true)]
    [DataRow("kernel/drivers/virtio/virtio_pci.ko.gz", true)]
    [DataRow("kernel/drivers/virtio/virtio_mmio.ko.gz", true)]
    [DataRow("kernel/drivers/block/virtio_blk.ko.gz", true)]
    [DataRow("kernel/drivers/scsi/virtio_scsi.ko.gz", true)]
    [DataRow("kernel/drivers/char/virtio_console.ko.gz", true)]
    [DataRow("kernel/drivers/char/hw_random/virtio-rng.ko.gz", true)]
    [DataRow("kernel/drivers/firmware/qemu_fw_cfg.ko.gz", true)] // System reads the pairing file as soon as it starts.
    [DataRow("kernel/drivers/virtio/virtio_input.ko.gz", false)]
    [DataRow("kernel/drivers/virtio/virtio_balloon.ko.gz", false)]
    [DataRow("kernel/drivers/gpu/drm/virtio/virtio-gpu.ko.gz", false)]
    [DataRow("kernel/drivers/net/virtio_net.ko.gz", false)]
    [DataRow("kernel/fs/fuse/virtiofs.ko.gz", false)]
    public void InitramfsFeatureCatalog_SplitsVirtio(string module, bool isInInitramfs)
    {
        Assert.AreEqual(isInInitramfs, Matches(InitramfsFeatureCatalog.InitramfsFeatures));
        Assert.IsTrue(Matches(InitramfsFeatureCatalog.DefaultFeatures));

        bool Matches(IReadOnlyList<string> features) =>
            InitramfsFeatureCatalog.ExpandFeaturePatterns(features).Any(pattern => InitramfsFeatureCatalog.MatchesModulePattern(pattern, module));
    }

    [TestMethod]
    [DataRow("kernel/drivers/input/mouse/psmouse.ko.gz")] // PS/2
    [DataRow("kernel/drivers/input/rmi4/rmi_smbus.ko.gz")] // Synaptics at SMBus, found by psmouse
    [DataRow("kernel/drivers/input/mouse/elan_i2c.ko.gz")] // Elan at I2C, and at SMBus, found by psmouse
    [DataRow("kernel/drivers/hid/i2c-hid/i2c-hid-acpi.ko.gz")] // HID at I2C
    [DataRow("kernel/drivers/hid/hid-multitouch.ko.gz")]
    public void InitramfsFeatureCatalog_HasTheTouchpadsOfLaptops(string module)
    {
        string[] features = [.. InitramfsFeatureCatalog.DefaultFeatures, .. InitramfsFeatureCatalog.HardwareFeatures];
        Assert.IsTrue(InitramfsFeatureCatalog.ExpandFeaturePatterns(features).Any(pattern => InitramfsFeatureCatalog.MatchesModulePattern(pattern, module)));
    }

    [TestMethod]
    public void InitramfsFeatureCatalog_RejectsUnknownFeature()
    {
        Assert.ThrowsExactly<ArgumentException>(() => InitramfsFeatureCatalog.ExpandFeaturePatterns(["virtio", "nonexistent_feature"]));
    }
}
