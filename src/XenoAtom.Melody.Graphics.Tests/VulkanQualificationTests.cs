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
}
