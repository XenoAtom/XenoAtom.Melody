using XenoAtom.Interop;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Vulkan;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class VulkanQualificationTests
{
    private static readonly HashSet<string> FullRequiredExtensions = new(StringComparer.Ordinal)
    {
        VulkanQualification.ExtPhysicalDeviceDrm,
        VulkanQualification.ExtExternalMemoryFd,
        VulkanQualification.ExtExternalMemoryDmaBuf,
        VulkanQualification.ExtImageDrmFormatModifier,
        VulkanQualification.ExtExternalSemaphoreFd,
        VulkanQualification.ExtQueueFamilyForeign,
        VulkanQualification.ExtImageFormatList,
    };

    private static DrmNodeInfo CreateQualifiedDrmNode(bool supportsPrime = true) =>
        new(
            Name: "card1",
            DevicePath: "/dev/dri/card1",
            Kind: DrmNodeKind.Primary,
            DevMajor: 226,
            DevMinor: 1,
            DriverName: "virtio_gpu",
            IsBootVga: true,
            SupportsKms: true,
            SupportsDumbBuffer: true,
            SupportsPrime: supportsPrime,
            PairedRenderNodePath: "/dev/dri/renderD128",
            PairedRenderMajor: 226,
            PairedRenderMinor: 128);

    private static DrmFormatModifierSet CreateDefaultModifiers() =>
        new(
        [
            new DrmFormatModifierPair(DrmPixelFormat.Xrgb8888, DrmFormatModifiers.Linear),
            new DrmFormatModifierPair(DrmPixelFormat.Argb8888, 0x0100000000000001UL),
        ]);

    private static VulkanDeviceCapabilities CreateQualifiedVulkanDevice(
        vulkan.VkPhysicalDeviceType type = vulkan.VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU,
        bool hasPrimary = true,
        long primaryMajor = 226,
        long primaryMinor = 1,
        bool hasRender = true,
        long renderMajor = 226,
        long renderMinor = 128,
        HashSet<string>? extensions = null,
        bool supportsSyncFd = true,
        DrmFormatModifierSet? modifiers = null) =>
        new(
            DeviceName: "Virtio-GPU Venus (Host GPU)",
            DeviceType: type,
            HasDrmProperties: true,
            HasPrimaryDrmNode: hasPrimary,
            PrimaryMajor: primaryMajor,
            PrimaryMinor: primaryMinor,
            HasRenderDrmNode: hasRender,
            RenderMajor: renderMajor,
            RenderMinor: renderMinor,
            EnabledExtensions: extensions ?? FullRequiredExtensions,
            SupportsSyncFdExport: supportsSyncFd,
            SupportedFormatModifiers: modifiers ?? CreateDefaultModifiers());

    [TestMethod]
    public void EvaluateRejectsInvalidModifiersAndUnsupportedScanoutFormats()
    {
        var invalidModifiers = new DrmFormatModifierSet([new(DrmPixelFormat.Xrgb8888, DrmFormatModifiers.Invalid)]);
        Assert.IsFalse(VulkanQualification.Evaluate(CreateQualifiedDrmNode(), invalidModifiers, true, true,
            CreateQualifiedVulkanDevice(modifiers: invalidModifiers)).IsQualifiedForGbm);
        var unsupportedFormat = new DrmFormatModifierSet([new(DrmPixelFormat.Nv12, DrmFormatModifiers.Linear)]);
        Assert.IsFalse(VulkanQualification.Evaluate(CreateQualifiedDrmNode(), unsupportedFormat, true, true,
            CreateQualifiedVulkanDevice(modifiers: unsupportedFormat),
            new VulkanQualificationPolicy { PreferredFormats = [DrmPixelFormat.Nv12] }).IsQualifiedForGbm);
    }

    [TestMethod]
    public void Evaluate_SelectsGbmVulkanDrm_WhenAllHardwareAndVenusChecksPass()
    {
        var drm = CreateQualifiedDrmNode();
        var kmsFormats = CreateDefaultModifiers();
        var vkDev = CreateQualifiedVulkanDevice();

        var result = VulkanQualification.Evaluate(
            drm,
            kmsFormats,
            kmsSupportsAtomic: true,
            kmsSupportsInFence: true,
            vkDev);

        Assert.IsTrue(result.IsQualifiedForGbm);
        Assert.AreEqual(DisplayBackendKind.GbmVulkanDrm, result.SelectedBackend);
        Assert.AreEqual(DrmPixelFormat.Xrgb8888, result.SelectedFormat);
        Assert.HasCount(1, result.SelectedModifiers);
        Assert.AreEqual(DrmFormatModifiers.Linear, result.SelectedModifiers[0]);
        Assert.IsEmpty(result.FailureReasons);
    }

    [TestMethod]
    public void Evaluate_MatchesPairedRenderNodeWhenPrimaryNodeNotExposedByDriver()
    {
        var drm = CreateQualifiedDrmNode();
        var vkDev = CreateQualifiedVulkanDevice(
            hasPrimary: false,
            primaryMajor: 0,
            primaryMinor: 0,
            hasRender: true,
            renderMajor: 226,
            renderMinor: 128);

        var result = VulkanQualification.Evaluate(drm, CreateDefaultModifiers(), true, true, vkDev);
        Assert.IsTrue(result.IsQualifiedForGbm);
        Assert.AreEqual(DisplayBackendKind.GbmVulkanDrm, result.SelectedBackend);
    }

    [TestMethod]
    public void Evaluate_FallsBackToLavapipeDrm_OnEveryDisqualifyingCondition()
    {
        var drm = CreateQualifiedDrmNode();
        var kmsFormats = CreateDefaultModifiers();

        // 1. CPU/Lavapipe physical device
        var cpuRes = VulkanQualification.Evaluate(
            drm, kmsFormats, true, true,
            CreateQualifiedVulkanDevice(type: vulkan.VK_PHYSICAL_DEVICE_TYPE_CPU));
        Assert.IsFalse(cpuRes.IsQualifiedForGbm);
        Assert.AreEqual(DisplayBackendKind.LavapipeDrm, cpuRes.SelectedBackend);

        // 2. DRM node lacks PRIME
        var noPrimeRes = VulkanQualification.Evaluate(
            CreateQualifiedDrmNode(supportsPrime: false), kmsFormats, true, true, CreateQualifiedVulkanDevice());
        Assert.IsFalse(noPrimeRes.IsQualifiedForGbm);

        // 3. Atomic KMS inactive
        var noAtomicRes = VulkanQualification.Evaluate(drm, kmsFormats, kmsSupportsAtomic: false, kmsSupportsInFence: true, CreateQualifiedVulkanDevice());
        Assert.IsFalse(noAtomicRes.IsQualifiedForGbm);

        // 4. Mismatched DRM major/minor
        var mismatchRes = VulkanQualification.Evaluate(
            drm, kmsFormats, true, true,
            CreateQualifiedVulkanDevice(primaryMajor: 226, primaryMinor: 9, renderMajor: 226, renderMinor: 129));
        Assert.IsFalse(mismatchRes.IsQualifiedForGbm);

        // 5. Missing each required Vulkan device extension one by one
        foreach (string requiredExt in FullRequiredExtensions)
        {
            var subset = new HashSet<string>(FullRequiredExtensions, StringComparer.Ordinal);
            subset.Remove(requiredExt);
            var extRes = VulkanQualification.Evaluate(drm, kmsFormats, true, true, CreateQualifiedVulkanDevice(extensions: subset));
            Assert.IsFalse(extRes.IsQualifiedForGbm, $"Missing {requiredExt} must disqualify GBM path.");
            Assert.AreEqual(DisplayBackendKind.LavapipeDrm, extRes.SelectedBackend);
        }

        // 6. Missing SYNC_FD export or KMS IN_FENCE_FD
        Assert.IsFalse(VulkanQualification.Evaluate(drm, kmsFormats, true, true, CreateQualifiedVulkanDevice(supportsSyncFd: false)).IsQualifiedForGbm);
        Assert.IsFalse(VulkanQualification.Evaluate(drm, kmsFormats, true, kmsSupportsInFence: false, CreateQualifiedVulkanDevice()).IsQualifiedForGbm);

        // 7. Disjoint format/modifier intersection
        var disjointVkFormats = new DrmFormatModifierSet([new DrmFormatModifierPair(DrmPixelFormat.Xrgb8888, 0x0200000000000099UL)]);
        var disjointRes = VulkanQualification.Evaluate(drm, kmsFormats, true, true, CreateQualifiedVulkanDevice(modifiers: disjointVkFormats));
        Assert.IsFalse(disjointRes.IsQualifiedForGbm);
        Assert.AreEqual(DisplayBackendKind.LavapipeDrm, disjointRes.SelectedBackend);
    }

    [TestMethod]
    public void Evaluate_QualifiesVenusVirtualGpuAndBareMetalGpuProfiles()
    {
        var profiles = new[]
        {
            ("virtio_gpu", "Virtio-GPU Venus (Intel)", vulkan.VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU),
            ("xe", "Intel Arc Graphics (ANV)", vulkan.VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU),
            ("amdgpu", "AMD Radeon RX (RADV)", vulkan.VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU),
            ("nouveau", "NVIDIA RTX (NVK)", vulkan.VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU),
        };

        foreach (var (driver, vkName, devType) in profiles)
        {
            var drm = CreateQualifiedDrmNode() with { DriverName = driver };
            var vkDev = CreateQualifiedVulkanDevice(type: devType) with { DeviceName = vkName };
            var result = VulkanQualification.Evaluate(drm, CreateDefaultModifiers(), true, true, vkDev);

            Assert.IsTrue(result.IsQualifiedForGbm, $"Expected {driver}/{vkName} to qualify for zero-copy GBM.");
            Assert.AreEqual(DisplayBackendKind.GbmVulkanDrm, result.SelectedBackend);
        }
    }

    [TestMethod]
    public void Evaluate_RelaxedExplicitSyncPolicy_AllowsFenceSynchronizedGbmWithoutInFenceOrSyncFd()
    {
        var drm = CreateQualifiedDrmNode() with { DriverName = "virtio_gpu" };
        var extsWithoutSyncFd = new HashSet<string>(FullRequiredExtensions, StringComparer.Ordinal);
        extsWithoutSyncFd.Remove(VulkanQualification.ExtExternalSemaphoreFd);

        var vkDev = CreateQualifiedVulkanDevice(
            type: vulkan.VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU,
            extensions: extsWithoutSyncFd,
            supportsSyncFd: false);

        var strict = VulkanQualification.Evaluate(drm, CreateDefaultModifiers(), true, kmsSupportsInFence: false, vkDev);
        Assert.IsFalse(strict.IsQualifiedForGbm);

        var relaxed = VulkanQualification.Evaluate(
            drm,
            CreateDefaultModifiers(),
            kmsSupportsAtomic: true,
            kmsSupportsInFence: false,
            vkDev,
            new VulkanQualificationPolicy { RequireExplicitSyncFence = false });
        Assert.IsTrue(relaxed.IsQualifiedForGbm);
        Assert.AreEqual(DisplayBackendKind.GbmVulkanDrm, relaxed.SelectedBackend);
    }

    [TestMethod]
    public void OrderModifiersForScanout_PutsTiledBeforeLinearAndExcludesInvalid()
    {
        const ulong intelXTiled = 0x0100000000000001UL;
        const ulong amdDcc = 0x0200000000000002UL;
        var ordered = VulkanQualification.OrderModifiersForScanout(
        [
            DrmFormatModifiers.Linear,
            DrmFormatModifiers.Invalid,
            intelXTiled,
            amdDcc,
            intelXTiled,
            DrmFormatModifiers.Linear,
        ]);

        CollectionAssert.AreEqual(new[] { intelXTiled, amdDcc, DrmFormatModifiers.Linear }, ordered.ToArray());
    }

    [TestMethod]
    public void GbmVulkanSwapchain_ShouldFlushDirtyFb_MatchesVirtualDriversOnly()
    {
        Assert.IsTrue(GbmVulkanSwapchain.ShouldFlushDirtyFb("virtio_gpu"));
        Assert.IsTrue(GbmVulkanSwapchain.ShouldFlushDirtyFb("virtio-gpu"));
        Assert.IsTrue(GbmVulkanSwapchain.ShouldFlushDirtyFb("qxl"));
        Assert.IsFalse(GbmVulkanSwapchain.ShouldFlushDirtyFb("amdgpu"));
        Assert.IsFalse(GbmVulkanSwapchain.ShouldFlushDirtyFb("i915"));
        Assert.IsFalse(GbmVulkanSwapchain.ShouldFlushDirtyFb("xe"));
        Assert.IsFalse(GbmVulkanSwapchain.ShouldFlushDirtyFb("nouveau"));
    }

    [TestMethod]
    public void GbmVulkanSwapchain_ShouldRetryWithLinearModifier_HandlesQualificationAndVulkanExceptions()
    {
        const ulong amdDcc = 0x0200000000000002UL;
        ulong[] tiledAndLinear = [amdDcc, DrmFormatModifiers.Linear];
        ulong[] linearOnly = [DrmFormatModifiers.Linear];
        ulong[] tiledOnly = [amdDcc];

        Assert.IsTrue(GbmVulkanSwapchain.ShouldRetryWithLinearModifier(
            new SwapchainQualificationException("multi-plane"), tiledAndLinear));
        Assert.IsTrue(GbmVulkanSwapchain.ShouldRetryWithLinearModifier(
            new vulkan.VulkanException(vulkan.VK_ERROR_INITIALIZATION_FAILED, "vkBindImageMemory"), tiledAndLinear));
        Assert.IsFalse(GbmVulkanSwapchain.ShouldRetryWithLinearModifier(
            new vulkan.VulkanException(vulkan.VK_ERROR_INITIALIZATION_FAILED, "vkBindImageMemory"), linearOnly));
        Assert.IsFalse(GbmVulkanSwapchain.ShouldRetryWithLinearModifier(
            new SwapchainQualificationException("no linear"), tiledOnly));
        Assert.IsFalse(GbmVulkanSwapchain.ShouldRetryWithLinearModifier(
            new InvalidOperationException("unrelated"), tiledAndLinear));
    }

    [TestMethod]
    public void DmaBufSurfaceImporter_ValidateForVulkanImport_EnforcesFormatModifierExtensionsAndSingleFd()
    {
        var vkCaps = CreateQualifiedVulkanDevice(type: vulkan.VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU);
        var validDescriptor = new XenoAtom.Melody.Graphics.Compositor.ClientSurfaceDescriptor(
            ClientId: 1,
            SurfaceId: 1,
            Width: 256,
            Height: 128,
            Format: DrmPixelFormat.Xrgb8888,
            Modifier: DrmFormatModifiers.Linear,
            BackingKind: XenoAtom.Melody.Graphics.Compositor.SurfaceBackingKind.DmaBuf,
            Planes: [new XenoAtom.Melody.Graphics.Compositor.SurfacePlaneDescriptor(0, 256 * 4, 0)],
            BackingFileSizes: [256UL * 128UL * 4UL]);

        Assert.IsTrue(XenoAtom.Melody.Graphics.Compositor.DmaBufSurfaceImporter.ValidateForVulkanImport(validDescriptor, vkCaps).IsValid);

        // Wrong backing kind
        var memfdDesc = validDescriptor with { BackingKind = XenoAtom.Melody.Graphics.Compositor.SurfaceBackingKind.SealedMemFd };
        Assert.IsFalse(XenoAtom.Melody.Graphics.Compositor.DmaBufSurfaceImporter.ValidateForVulkanImport(memfdDesc, vkCaps).IsValid);

        // Unsupported modifier
        var badModDesc = validDescriptor with { Modifier = 0x01000000000000FFUL };
        Assert.IsFalse(XenoAtom.Melody.Graphics.Compositor.DmaBufSurfaceImporter.ValidateForVulkanImport(badModDesc, vkCaps).IsValid);

        // Missing extension on Vulkan device
        var noDmaBufExt = new HashSet<string>(FullRequiredExtensions, StringComparer.Ordinal);
        noDmaBufExt.Remove(VulkanQualification.ExtExternalMemoryDmaBuf);
        var noExtCaps = vkCaps with { EnabledExtensions = noDmaBufExt };
        Assert.IsFalse(XenoAtom.Melody.Graphics.Compositor.DmaBufSurfaceImporter.ValidateForVulkanImport(validDescriptor, noExtCaps).IsValid);
    }
}
