using XenoAtom.Interop;
using XenoAtom.Melody.Graphics.Drm;

namespace XenoAtom.Melody.Graphics.Vulkan;

/// <summary>
/// Exception thrown when a hardware/Venus <see cref="GbmVulkanSwapchain"/> fails qualification or import
/// and the caller should fall back to <see cref="LavapipeDrmSwapchain"/>.
/// </summary>
public sealed class SwapchainQualificationException : Exception
{
    /// <summary>
    /// Initializes a new instance of <see cref="SwapchainQualificationException"/>.
    /// </summary>
    /// <param name="message">Explanation of the qualification failure.</param>
    /// <param name="reasons">Detailed failure reasons from qualification.</param>
    /// <param name="innerException">Optional underlying exception.</param>
    public SwapchainQualificationException(
        string message,
        IReadOnlyList<string>? reasons = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailureReasons = reasons ?? Array.Empty<string>();
    }

    /// <summary>Gets the detailed qualification failure reasons.</summary>
    public IReadOnlyList<string> FailureReasons { get; }
}

/// <summary>
/// Snapshot of a Vulkan physical device's DRM identity, extensions, sync capabilities, and supported DRM format modifiers.
/// Pure data model allowing deterministic qualification testing without a live Vulkan driver.
/// </summary>
/// <param name="DeviceName">Vulkan physical device name (<c>VkPhysicalDeviceProperties.deviceName</c>).</param>
/// <param name="DeviceType">Vulkan physical device type.</param>
/// <param name="HasDrmProperties">Whether <c>VK_EXT_physical_device_drm</c> was queried.</param>
/// <param name="HasPrimaryDrmNode">Whether <c>VkPhysicalDeviceDrmPropertiesEXT.hasPrimary</c> is true.</param>
/// <param name="PrimaryMajor">DRM primary node major number.</param>
/// <param name="PrimaryMinor">DRM primary node minor number.</param>
/// <param name="HasRenderDrmNode">Whether <c>VkPhysicalDeviceDrmPropertiesEXT.hasRender</c> is true.</param>
/// <param name="RenderMajor">DRM render node major number.</param>
/// <param name="RenderMinor">DRM render node minor number.</param>
/// <param name="EnabledExtensions">Device extensions supported by the physical device.</param>
/// <param name="SupportsSyncFdExport">Whether <c>VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_SYNC_FD_BIT</c> export is supported.</param>
/// <param name="SupportedFormatModifiers">DRM format/modifier pairs supporting color-attachment or transfer-dst usage on this device.</param>
public sealed record VulkanDeviceCapabilities(
    string DeviceName,
    vulkan.VkPhysicalDeviceType DeviceType,
    bool HasDrmProperties,
    bool HasPrimaryDrmNode,
    long PrimaryMajor,
    long PrimaryMinor,
    bool HasRenderDrmNode,
    long RenderMajor,
    long RenderMinor,
    IReadOnlySet<string> EnabledExtensions,
    bool SupportsSyncFdExport,
    DrmFormatModifierSet SupportedFormatModifiers);

/// <summary>
/// Policy governing hardware/Venus <see cref="GbmVulkanSwapchain"/> qualification versus <see cref="LavapipeDrmSwapchain"/> fallback.
/// </summary>
public sealed class VulkanQualificationPolicy
{
    /// <summary>Gets or sets whether software CPU Vulkan devices are disallowed from GBM zero-copy qualification (default <see langword="true"/>).</summary>
    public bool RejectCpuDevicesForGbm { get; set; } = true;

    /// <summary>Gets or sets whether explicit <c>SYNC_FD</c> export and KMS <c>IN_FENCE_FD</c> are required (default <see langword="true"/>).</summary>
    public bool RequireExplicitSyncFence { get; set; } = true;

    /// <summary>Gets or sets whether atomic KMS must be active on the display output (default <see langword="true"/>).</summary>
    public bool RequireAtomicKms { get; set; } = true;

    /// <summary>Gets or sets the preferred scanout pixel format order when intersecting KMS and Vulkan capabilities.</summary>
    public IReadOnlyList<DrmPixelFormat> PreferredFormats { get; set; } =
    [
        DrmPixelFormat.Xrgb8888,
        DrmPixelFormat.Argb8888,
        DrmPixelFormat.Xbgr8888,
        DrmPixelFormat.Abgr8888,
    ];
}

/// <summary>
/// Outcome of evaluating whether a DRM output and Vulkan physical device qualify for zero-copy GBM/Vulkan scanout.
/// </summary>
/// <param name="IsQualifiedForGbm">Whether all hardware/Venus zero-copy checks passed.</param>
/// <param name="SelectedBackend">Recommended backend (<see cref="DisplayBackendKind.GbmVulkanDrm"/> or <see cref="DisplayBackendKind.LavapipeDrm"/>).</param>
/// <param name="SelectedFormat">Chosen scanout DRM format if qualified.</param>
/// <param name="SelectedModifiers">Intersected DRM format modifiers for <paramref name="SelectedFormat"/>.</param>
/// <param name="FailureReasons">Non-empty list of concrete reasons if hardware qualification failed.</param>
public sealed record VulkanQualificationResult(
    bool IsQualifiedForGbm,
    DisplayBackendKind SelectedBackend,
    DrmPixelFormat SelectedFormat,
    IReadOnlyList<ulong> SelectedModifiers,
    IReadOnlyList<string> FailureReasons);

/// <summary>
/// Evaluates the hardware/Venus zero-copy qualification matrix against a DRM node, KMS output capabilities,
/// and a Vulkan physical device, falling back cleanly to <see cref="LavapipeDrmSwapchain"/> whenever any check fails.
/// </summary>
public static class VulkanQualification
{
    /// <summary>Required extension name for external memory FD import/export.</summary>
    public const string ExtExternalMemoryFd = "VK_KHR_external_memory_fd";

    /// <summary>Required extension name for Linux <c>dma-buf</c> external memory handle type.</summary>
    public const string ExtExternalMemoryDmaBuf = "VK_EXT_external_memory_dma_buf";

    /// <summary>Required extension name for DRM format modifier tiling and layout queries.</summary>
    public const string ExtImageDrmFormatModifier = "VK_EXT_image_drm_format_modifier";

    /// <summary>Required extension name for external semaphore FD (<c>SYNC_FD</c>) export.</summary>
    public const string ExtExternalSemaphoreFd = "VK_KHR_external_semaphore_fd";

    /// <summary>Required extension name for matching Vulkan physical devices to DRM major/minor nodes.</summary>
    public const string ExtPhysicalDeviceDrm = "VK_EXT_physical_device_drm";

    /// <summary>Required extension for ownership transfers between Vulkan and GBM/KMS.</summary>
    public const string ExtQueueFamilyForeign = "VK_EXT_queue_family_foreign";

    /// <summary>DRM modifier extension dependency when using the Vulkan 1.1 API.</summary>
    public const string ExtImageFormatList = "VK_KHR_image_format_list";

    /// <summary>
    /// Evaluates whether <paramref name="vulkanDevice"/> qualifies for zero-copy <see cref="GbmVulkanSwapchain"/>
    /// presentation on <paramref name="drmNode"/> with <paramref name="kmsPlaneFormats"/>.
    /// </summary>
    /// <param name="drmNode">Selected DRM primary node metadata.</param>
    /// <param name="kmsPlaneFormats">Supported format/modifier pairs of the KMS primary plane.</param>
    /// <param name="kmsSupportsAtomic">Whether atomic KMS modesetting is active.</param>
    /// <param name="kmsSupportsInFence">Whether the KMS primary plane exposes <c>IN_FENCE_FD</c>.</param>
    /// <param name="vulkanDevice">Vulkan physical device capability snapshot.</param>
    /// <param name="policy">Optional qualification policy overrides.</param>
    /// <returns>A structured <see cref="VulkanQualificationResult"/>.</returns>
    public static VulkanQualificationResult Evaluate(
        DrmNodeInfo drmNode,
        DrmFormatModifierSet kmsPlaneFormats,
        bool kmsSupportsAtomic,
        bool kmsSupportsInFence,
        VulkanDeviceCapabilities vulkanDevice,
        VulkanQualificationPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(drmNode);
        ArgumentNullException.ThrowIfNull(kmsPlaneFormats);
        ArgumentNullException.ThrowIfNull(vulkanDevice);

        policy ??= new VulkanQualificationPolicy();
        var reasons = new List<string>();

        if (!drmNode.SupportsPrime)
        {
            reasons.Add($"DRM node '{drmNode.DevicePath}' does not advertise DRM_CAP_PRIME.");
        }

        if (policy.RequireAtomicKms && !kmsSupportsAtomic)
        {
            reasons.Add("KMS output does not support atomic modesetting.");
        }

        if (policy.RejectCpuDevicesForGbm &&
            vulkanDevice.DeviceType == vulkan.VK_PHYSICAL_DEVICE_TYPE_CPU)
        {
            reasons.Add($"Vulkan device '{vulkanDevice.DeviceName}' is a CPU software device (use LavapipeDrmSwapchain).");
        }

        if (!vulkanDevice.HasDrmProperties || !vulkanDevice.EnabledExtensions.Contains(ExtPhysicalDeviceDrm))
        {
            reasons.Add($"Vulkan device '{vulkanDevice.DeviceName}' does not expose {ExtPhysicalDeviceDrm}.");
        }
        else if (!MatchesDrmNode(drmNode, vulkanDevice))
        {
            reasons.Add(
                $"Vulkan device '{vulkanDevice.DeviceName}' DRM node does not match '{drmNode.DevicePath}' " +
                $"({drmNode.DevMajor}:{drmNode.DevMinor}, render={drmNode.PairedRenderMajor}:{drmNode.PairedRenderMinor}).");
        }

        RequireExtension(vulkanDevice, ExtExternalMemoryFd, reasons);
        RequireExtension(vulkanDevice, ExtExternalMemoryDmaBuf, reasons);
        RequireExtension(vulkanDevice, ExtImageDrmFormatModifier, reasons);
        RequireExtension(vulkanDevice, ExtQueueFamilyForeign, reasons);
        RequireExtension(vulkanDevice, ExtImageFormatList, reasons);

        if (policy.RequireExplicitSyncFence)
        {
            RequireExtension(vulkanDevice, ExtExternalSemaphoreFd, reasons);
            if (!vulkanDevice.SupportsSyncFdExport)
            {
                reasons.Add($"Vulkan device '{vulkanDevice.DeviceName}' does not support VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_SYNC_FD_BIT export.");
            }

            if (!kmsSupportsInFence)
            {
                reasons.Add("KMS primary plane does not expose IN_FENCE_FD for explicit synchronization.");
            }
        }

        var intersected = kmsPlaneFormats.Intersect(vulkanDevice.SupportedFormatModifiers);
        DrmPixelFormat selectedFormat = DrmPixelFormat.Invalid;
        IReadOnlyList<ulong> selectedModifiers = Array.Empty<ulong>();

        if (!intersected.IsEmpty)
        {
            foreach (var candidate in policy.PreferredFormats)
            {
                if (!DrmPixelFormatInfo.IsSupportedForScanout(candidate))
                {
                    continue;
                }
                var mods = OrderModifiersForScanout(intersected.GetModifiersForFormat(candidate));
                if (mods.Count > 0)
                {
                    selectedFormat = candidate;
                    selectedModifiers = mods;
                    break;
                }
            }
        }

        if (selectedFormat == DrmPixelFormat.Invalid || selectedModifiers.Count == 0)
        {
            reasons.Add("No compatible scanout (format, DRM modifier) intersection between KMS primary plane and Vulkan device.");
        }

        if (reasons.Count > 0)
        {
            return new VulkanQualificationResult(
                IsQualifiedForGbm: false,
                SelectedBackend: DisplayBackendKind.LavapipeDrm,
                SelectedFormat: DrmPixelFormat.Invalid,
                SelectedModifiers: Array.Empty<ulong>(),
                FailureReasons: reasons);
        }

        return new VulkanQualificationResult(
            IsQualifiedForGbm: true,
            SelectedBackend: DisplayBackendKind.GbmVulkanDrm,
            SelectedFormat: selectedFormat,
            SelectedModifiers: selectedModifiers,
            FailureReasons: Array.Empty<string>());
    }

    /// <summary>
    /// Checks whether a Vulkan physical device's primary or render major/minor matches the target DRM node.
    /// </summary>
    /// <param name="drmNode">Discovered DRM primary node.</param>
    /// <param name="vulkanDevice">Vulkan physical device capability snapshot.</param>
    /// <returns><see langword="true"/> if primary or paired render major/minor matches; otherwise <see langword="false"/>.</returns>
    public static bool MatchesDrmNode(DrmNodeInfo drmNode, VulkanDeviceCapabilities vulkanDevice)
    {
        ArgumentNullException.ThrowIfNull(drmNode);
        ArgumentNullException.ThrowIfNull(vulkanDevice);

        if (!vulkanDevice.HasDrmProperties)
        {
            return false;
        }

        if (vulkanDevice.HasPrimaryDrmNode &&
            vulkanDevice.PrimaryMajor == drmNode.DevMajor &&
            vulkanDevice.PrimaryMinor == drmNode.DevMinor)
        {
            return true;
        }

        if (vulkanDevice.HasRenderDrmNode &&
            drmNode.PairedRenderMajor.HasValue &&
            drmNode.PairedRenderMinor.HasValue &&
            vulkanDevice.RenderMajor == drmNode.PairedRenderMajor.Value &&
            vulkanDevice.RenderMinor == drmNode.PairedRenderMinor.Value)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Orders valid DRM format modifiers for hardware scanout allocation: non-linear tiled/optimal modifiers first,
    /// followed by <see cref="DrmFormatModifiers.Linear"/> as the portable single-plane fallback, deduplicated and
    /// excluding <see cref="DrmFormatModifiers.Invalid"/>.
    /// </summary>
    public static IReadOnlyList<ulong> OrderModifiersForScanout(IReadOnlyList<ulong> modifiers)
    {
        ArgumentNullException.ThrowIfNull(modifiers);
        if (modifiers.Count == 0)
        {
            return Array.Empty<ulong>();
        }

        var ordered = new List<ulong>(modifiers.Count);
        var seen = new HashSet<ulong>();
        bool hasLinear = false;

        foreach (ulong mod in modifiers)
        {
            if (mod == DrmFormatModifiers.Invalid || !seen.Add(mod))
            {
                continue;
            }

            if (mod == DrmFormatModifiers.Linear)
            {
                hasLinear = true;
            }
            else
            {
                ordered.Add(mod);
            }
        }

        if (hasLinear)
        {
            ordered.Add(DrmFormatModifiers.Linear);
        }

        return ordered;
    }

    private static void RequireExtension(VulkanDeviceCapabilities device, string extensionName, List<string> reasons)
    {
        if (!device.EnabledExtensions.Contains(extensionName))
        {
            reasons.Add($"Missing required Vulkan device extension '{extensionName}'.");
        }
    }
}
