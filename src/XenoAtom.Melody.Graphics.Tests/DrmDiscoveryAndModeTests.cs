using System.Runtime.InteropServices;
using XenoAtom.Interop;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Drm;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class DrmDiscoveryAndModeTests
{
    [TestMethod]
    public void NodeNameClassificationAndSysfsParsing_HandlesPrimaryRenderAndConnectors()
    {
        Assert.IsTrue(DrmNodeDiscovery.TryClassifyNodeName("card0", out var k0));
        Assert.AreEqual(DrmNodeKind.Primary, k0);

        Assert.IsTrue(DrmNodeDiscovery.TryClassifyNodeName("card12", out var k12));
        Assert.AreEqual(DrmNodeKind.Primary, k12);

        Assert.IsTrue(DrmNodeDiscovery.TryClassifyNodeName("renderD128", out var kr));
        Assert.AreEqual(DrmNodeKind.Render, kr);

        // Connector entries and unrelated files must be ignored.
        Assert.IsFalse(DrmNodeDiscovery.TryClassifyNodeName("card0-Virtual-1", out _));
        Assert.IsFalse(DrmNodeDiscovery.TryClassifyNodeName("card0-HDMI-A-1", out _));
        Assert.IsFalse(DrmNodeDiscovery.TryClassifyNodeName("version", out _));
        Assert.IsFalse(DrmNodeDiscovery.TryClassifyNodeName("card", out _));
        Assert.IsFalse(DrmNodeDiscovery.TryClassifyNodeName("renderD", out _));

        Assert.IsTrue(DrmNodeDiscovery.TryParseMajorMinor("226:0\n", out int maj, out int min));
        Assert.AreEqual(226, maj);
        Assert.AreEqual(0, min);
        Assert.IsFalse(DrmNodeDiscovery.TryParseMajorMinor("bad", out _, out _));

        string uevent = "PCI_CLASS=30000\nDRIVER=virtio-pci\nMODALIAS=pci:v00001AF4\n";
        Assert.AreEqual("virtio-pci", DrmNodeDiscovery.ParseDriverFromUevent(uevent));
        Assert.IsNull(DrmNodeDiscovery.ParseDriverFromUevent("NO_DRIVER_HERE=1\n"));
    }

    [TestMethod]
    public void ParseSysfsSnapshot_PrefersRealGpuOverSimpledrmAndPairsRenderNode()
    {
        var entries = new[]
        {
            new DrmSysfsEntry("card0-Virtual-1", "/dev/dri/card0-Virtual-1", "226:0", "virtio_gpu", "/sys/dev/0", true),
            new DrmSysfsEntry("card0", "/dev/dri/card0", "226:0", "simpledrm", "/sys/devices/platform/simple-framebuffer.0", IsBootVga: true, SupportsKms: true, SupportsDumbBuffer: true, SupportsPrime: false),
            new DrmSysfsEntry("card1", "/dev/dri/card1", "226:1", "virtio_gpu", "/sys/devices/pci0000:00/0000:00:02.0", IsBootVga: false, SupportsKms: true, SupportsDumbBuffer: true, SupportsPrime: true),
            new DrmSysfsEntry("renderD128", "/dev/dri/renderD128", "226:128", "virtio_gpu", "/sys/devices/pci0000:00/0000:00:02.0", IsBootVga: false, SupportsKms: false, SupportsDumbBuffer: false, SupportsPrime: true),
        };

        var nodes = DrmNodeDiscovery.ParseSysfsSnapshot(entries);
        Assert.HasCount(3, nodes);

        var best = DrmNodeDiscovery.SelectBestPrimaryNode(nodes);
        Assert.IsNotNull(best);
        Assert.AreEqual("/dev/dri/card1", best.DevicePath);
        Assert.AreEqual("virtio_gpu", best.DriverName);
        Assert.AreEqual("/dev/dri/renderD128", best.PairedRenderNodePath);
        Assert.AreEqual(226, best.PairedRenderMajor);
        Assert.AreEqual(128, best.PairedRenderMinor);

        // Explicit override selects simpledrm card0 when requested.
        var explicitCard0 = DrmNodeDiscovery.SelectBestPrimaryNode(nodes, "/dev/dri/card0");
        Assert.IsNotNull(explicitCard0);
        Assert.AreEqual("simpledrm", explicitCard0.DriverName);
    }

    [TestMethod]
    public void DiscoverNodes_ReadsSyntheticSysfsDirectory()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "melody_drm_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            string cardDir = Path.Combine(tempRoot, "card1");
            string cardDevDir = Path.Combine(cardDir, "device");
            string connDir = Path.Combine(tempRoot, "card1-Virtual-1");
            Directory.CreateDirectory(cardDevDir);
            Directory.CreateDirectory(connDir);

            File.WriteAllText(Path.Combine(cardDir, "dev"), "226:1\n");
            File.WriteAllText(Path.Combine(cardDevDir, "uevent"), "DRIVER=virtio_gpu\n");
            File.WriteAllText(Path.Combine(cardDevDir, "boot_vga"), "1\n");

            var nodes = DrmNodeDiscovery.DiscoverNodes(tempRoot, "/dev/dri", probeCapabilities: false);
            Assert.HasCount(1, nodes);
            Assert.AreEqual("/dev/dri/card1", nodes[0].DevicePath);
            Assert.AreEqual("virtio_gpu", nodes[0].DriverName);
            Assert.IsTrue(nodes[0].IsBootVga);
            Assert.AreEqual(226, nodes[0].DevMajor);
            Assert.AreEqual(1, nodes[0].DevMinor);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public void ModeSelectionAndAtomicProperties_SelectsConnectedPreferredAndDetectsLegacyFallback()
    {
        var fullConnProps = new Dictionary<string, uint> { ["CRTC_ID"] = 10 };
        var fullCrtcProps = new Dictionary<string, uint> { ["ACTIVE"] = 20, ["MODE_ID"] = 21, ["OUT_FENCE_PTR"] = 22 };
        var fullPlaneProps = new Dictionary<string, uint>
        {
            ["FB_ID"] = 30,
            ["CRTC_ID"] = 31,
            ["SRC_X"] = 32,
            ["SRC_Y"] = 33,
            ["SRC_W"] = 34,
            ["SRC_H"] = 35,
            ["CRTC_X"] = 36,
            ["CRTC_Y"] = 37,
            ["CRTC_W"] = 38,
            ["CRTC_H"] = 39,
            ["IN_FENCE_FD"] = 40,
        };

        var connectors = new[]
        {
            new DrmConnectorSnapshot(1, "HDMI-A", libdrm.DRM_MODE_DISCONNECTED, 0, [100], [], fullConnProps),
            new DrmConnectorSnapshot(
                2,
                "Virtual",
                libdrm.DRM_MODE_CONNECTED,
                0,
                [101],
                [
                    new DrmModeSnapshot("1920x1080", 1920, 1080, 60, IsPreferred: false, ModeIndex: 0),
                    new DrmModeSnapshot("1280x720", 1280, 720, 60, IsPreferred: true, ModeIndex: 1),
                    new DrmModeSnapshot("800x600", 800, 600, 60, IsPreferred: false, ModeIndex: 2),
                ],
                fullConnProps),
        };

        var encoders = new[]
        {
            new DrmEncoderSnapshot(100, 0, PossibleCrtcsMask: 0b01),
            new DrmEncoderSnapshot(101, 0, PossibleCrtcsMask: 0b10), // Compatible with CRTC index 1 only
        };

        var crtcs = new[]
        {
            new DrmCrtcSnapshot(50, CrtcIndex: 0, fullCrtcProps),
            new DrmCrtcSnapshot(51, CrtcIndex: 1, fullCrtcProps),
        };

        var planes = new[]
        {
            new DrmPlaneSnapshot(70, libdrm.DRM_PLANE_TYPE_CURSOR, PossibleCrtcsMask: 0b10, [DrmPixelFormat.Argb8888], DrmFormatModifierSet.Empty, fullPlaneProps),
            new DrmPlaneSnapshot(71, libdrm.DRM_PLANE_TYPE_PRIMARY, PossibleCrtcsMask: 0b01, [DrmPixelFormat.Xrgb8888], DrmFormatModifierSet.Empty, fullPlaneProps),
            new DrmPlaneSnapshot(72, libdrm.DRM_PLANE_TYPE_PRIMARY, PossibleCrtcsMask: 0b10, [DrmPixelFormat.Xrgb8888], DrmFormatModifierSet.Empty, fullPlaneProps),
        };

        var atomicSel = DrmModeSelector.SelectOutput(connectors, encoders, crtcs, planes, atomicCapEnabled: true);
        Assert.IsNotNull(atomicSel);
        Assert.AreEqual(2u, atomicSel.Connector.ConnectorId);
        Assert.AreEqual("1280x720", atomicSel.Mode.Name);
        Assert.AreEqual(51u, atomicSel.Crtc.CrtcId);
        Assert.AreEqual(72u, atomicSel.PrimaryPlane?.PlaneId);
        Assert.IsTrue(atomicSel.CanUseAtomic);
        Assert.IsTrue(atomicSel.AtomicProperties!.SupportsInFence);
        Assert.IsTrue(atomicSel.AtomicProperties!.SupportsOutFence);

        // Requesting explicit 1920x1080 selects exact match over default preferred 1280x720.
        var explicitSel = DrmModeSelector.SelectOutput(connectors, encoders, crtcs, planes, atomicCapEnabled: true, preferredWidth: 1920, preferredHeight: 1080);
        Assert.IsNotNull(explicitSel);
        Assert.AreEqual("1920x1080", explicitSel.Mode.Name);

        // Without atomic client capability, cleanly falls back to legacy KMS.
        var legacySel = DrmModeSelector.SelectOutput(connectors, encoders, crtcs, planes, atomicCapEnabled: false);
        Assert.IsNotNull(legacySel);
        Assert.IsFalse(legacySel.CanUseAtomic);
    }

    [TestMethod]
    public unsafe void ParseInFormatsBlob_ParsesValidBlobAndIntersectsWithVulkanModifiers()
    {
        uint[] formats = [(uint)DrmPixelFormat.Xrgb8888, (uint)DrmPixelFormat.Argb8888, (uint)DrmPixelFormat.Rgb565];
        var mods = new[]
        {
            new libdrm.drm_format_modifier { formats = 0b111UL, offset = 0, modifier = DrmFormatModifiers.Linear },
            new libdrm.drm_format_modifier { formats = 0b011UL, offset = 0, modifier = 0x0100000000000001UL }, // tiled
        };

        int headerSize = sizeof(libdrm.drm_format_modifier_blob);
        int formatsOffset = headerSize;
        int formatsBytes = formats.Length * sizeof(uint);
        int modifiersOffset = (formatsOffset + formatsBytes + 7) & ~7;
        int modifiersBytes = mods.Length * sizeof(libdrm.drm_format_modifier);

        var blob = new byte[modifiersOffset + modifiersBytes];
        var header = new libdrm.drm_format_modifier_blob
        {
            version = 1,
            flags = 0,
            count_formats = (uint)formats.Length,
            formats_offset = (uint)formatsOffset,
            count_modifiers = (uint)mods.Length,
            modifiers_offset = (uint)modifiersOffset,
        };

        MemoryMarshal.Write(blob.AsSpan(0, headerSize), in header);
        MemoryMarshal.AsBytes(formats.AsSpan()).CopyTo(blob.AsSpan(formatsOffset));
        MemoryMarshal.AsBytes(mods.AsSpan()).CopyTo(blob.AsSpan(modifiersOffset));

        var kmsSet = DrmModeSelector.ParseInFormatsBlob(blob);
        Assert.AreEqual(5, kmsSet.Count);
        Assert.IsTrue(kmsSet.Contains(DrmPixelFormat.Xrgb8888, DrmFormatModifiers.Linear));
        Assert.IsTrue(kmsSet.Contains(DrmPixelFormat.Xrgb8888, 0x0100000000000001UL));
        Assert.IsTrue(kmsSet.Contains(DrmPixelFormat.Rgb565, DrmFormatModifiers.Linear));
        Assert.IsFalse(kmsSet.Contains(DrmPixelFormat.Rgb565, 0x0100000000000001UL));

        var vulkanSet = new DrmFormatModifierSet(
        [
            new DrmFormatModifierPair(DrmPixelFormat.Xrgb8888, 0x0100000000000001UL),
            new DrmFormatModifierPair(DrmPixelFormat.Abgr8888, DrmFormatModifiers.Linear),
        ]);

        var common = kmsSet.Intersect(vulkanSet);
        Assert.AreEqual(1, common.Count);
        Assert.IsTrue(common.Contains(DrmPixelFormat.Xrgb8888, 0x0100000000000001UL));

        // Truncated or corrupted blobs return empty safely without throwing.
        Assert.IsTrue(DrmModeSelector.ParseInFormatsBlob(blob.AsSpan(0, 8)).IsEmpty);
        Assert.IsTrue(DrmModeSelector.ParseInFormatsBlob(blob.AsSpan(0, blob.Length - 4)).IsEmpty);
    }
}
