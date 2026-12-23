using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Vulkan;

namespace XenoAtom.Melody.Graphics;

/// <summary>
/// Result of creating a display swapchain, including the selected swapchain and any qualification fallback notes.
/// </summary>
/// <param name="Swapchain">The created active <see cref="IDisplaySwapchain"/>.</param>
/// <param name="FallbackReasons">Non-empty when hardware GBM/Venus qualification or Vulkan initialization fell back.</param>
public sealed record DisplaySwapchainCreationResult(
    IDisplaySwapchain Swapchain,
    IReadOnlyList<string> FallbackReasons);

/// <summary>
/// Diagnostic report of discovered Linux DRM nodes and Vulkan physical devices for hardware/Venus qualification.
/// </summary>
/// <param name="DrmNodes">Discovered DRM primary and render nodes.</param>
/// <param name="VulkanDevices">Enumerated graphics-capable Vulkan physical devices.</param>
public sealed record HardwareGpuProbeReport(
    IReadOnlyList<DrmNodeInfo> DrmNodes,
    IReadOnlyList<VulkanDeviceCapabilities> VulkanDevices);

/// <summary>
/// Factory that creates the best qualified <see cref="IDisplaySwapchain"/>:
/// tries <see cref="GbmVulkanSwapchain"/> when enabled and qualified on Linux DRM/KMS,
/// automatically falling back to <see cref="LavapipeDrmSwapchain"/> (or headless diagnostic mode).
/// </summary>
public static class DisplaySwapchainFactory
{
    /// <summary>
    /// Probes all DRM nodes under <c>/sys/class/drm</c> and all Vulkan physical devices exposed by installed ICDs.
    /// Safe on non-Linux hosts or environments without a Vulkan ICD (returns empty lists).
    /// </summary>
    /// <returns>A <see cref="HardwareGpuProbeReport"/> snapshot.</returns>
    public static HardwareGpuProbeReport ProbeHardwareCapabilities()
    {
        IReadOnlyList<DrmNodeInfo> drmNodes = OperatingSystem.IsLinux()
            ? DrmNodeDiscovery.DiscoverNodes()
            : Array.Empty<DrmNodeInfo>();
        IReadOnlyList<VulkanDeviceCapabilities> vkDevices = VulkanContext.ProbePhysicalDevices();
        return new HardwareGpuProbeReport(drmNodes, vkDevices);
    }

    /// <summary>
    /// Loads Vulkan and its drivers into this process. That takes most of the time of the first <see cref="Create"/> and needs no display,
    /// so it can be done before the display is there. It keeps no device open, and without Vulkan it does nothing.
    /// </summary>
    public static void Preload() => VulkanContext.ProbePhysicalDevices();

    /// <summary>
    /// Creates a display swapchain according to <paramref name="options"/>.
    /// Never assumes hardware zero-copy importability: any GBM/Venus qualification or import failure
    /// cleanly falls back to <see cref="LavapipeDrmSwapchain"/>.
    /// </summary>
    /// <param name="options">Optional swapchain configuration.</param>
    /// <param name="qualificationPolicy">Optional hardware/Venus qualification policy.</param>
    /// <returns>A <see cref="DisplaySwapchainCreationResult"/> owning the created swapchain.</returns>
    public static DisplaySwapchainCreationResult Create(
        DisplaySwapchainOptions? options = null,
        VulkanQualificationPolicy? qualificationPolicy = null)
    {
        options ??= new DisplaySwapchainOptions();
        var fallbackReasons = new List<string>();

        if (options.Headless || !OperatingSystem.IsLinux())
        {
            if (!options.Headless && !OperatingSystem.IsLinux())
            {
                fallbackReasons.Add("DRM/KMS is Linux-only; using headless diagnostic swapchain on current host OS.");
            }

            return CreateHeadless(options, fallbackReasons);
        }

        var drmDevice = DrmDevice.OpenBest(options.PreferredDrmNodePath, requireMaster: true);
        KmsOutput? kmsOutput = null;
        try
        {
            kmsOutput = KmsOutput.Open(
                drmDevice,
                ownsDevice: true,
                options.PreferredWidth,
                options.PreferredHeight);

            if (options.AllowHardwareGbm)
            {
                try
                {
                    var gbmSwapchain = GbmVulkanSwapchain.Create(
                        kmsOutput,
                        options,
                        qualificationPolicy,
                        ownsKmsOutput: true);
                    return new DisplaySwapchainCreationResult(gbmSwapchain, fallbackReasons);
                }
                catch (SwapchainQualificationException ex)
                {
                    // Retry with render-fence-synchronized zero-copy GBM ONLY if a hardware/Venus GPU failed solely on
                    // explicit IN_FENCE_FD / SYNC_FD sync — skip redundant Vulkan/LLVM re-initialization when only CPU Lavapipe exists.
                    bool onlyExplicitSyncFailure = ex.FailureReasons.Any(static r =>
                        r.Contains("IN_FENCE_FD", StringComparison.OrdinalIgnoreCase) ||
                        r.Contains("SYNC_FD", StringComparison.OrdinalIgnoreCase) ||
                        r.Contains("explicit sync", StringComparison.OrdinalIgnoreCase));

                    if (qualificationPolicy is null && onlyExplicitSyncFailure)
                    {
                        try
                        {
                            var relaxedPolicy = new VulkanQualificationPolicy
                            {
                                RequireExplicitSyncFence = false,
                            };
                            var relaxedGbm = GbmVulkanSwapchain.Create(
                                kmsOutput,
                                options,
                                relaxedPolicy,
                                ownsKmsOutput: true);
                            fallbackReasons.Add("Explicit KMS IN_FENCE_FD / SYNC_FD unavailable; using render-fence-synchronized GBM/Vulkan zero-copy scanout.");
                            return new DisplaySwapchainCreationResult(relaxedGbm, fallbackReasons);
                        }
                        catch (SwapchainQualificationException)
                        {
                            // Report the original primary qualification reasons below.
                        }
                        catch (DllNotFoundException)
                        {
                        }
                    }

                    fallbackReasons.Add(ex.Message);
                    foreach (string reason in ex.FailureReasons)
                    {
                        fallbackReasons.Add(reason);
                    }
                }
                catch (DllNotFoundException ex)
                {
                    fallbackReasons.Add($"GBM native library unavailable ({ex.Message}); falling back to Lavapipe/DRM.");
                }
            }

            var lavapipe = LavapipeDrmSwapchain.CreateDrm(kmsOutput, options, ownsKmsOutput: true);
            return new DisplaySwapchainCreationResult(lavapipe, fallbackReasons);
        }
        catch
        {
            if (kmsOutput is not null)
            {
                kmsOutput.Dispose();
            }
            else
            {
                drmDevice.Dispose();
            }

            throw;
        }
    }

    private static DisplaySwapchainCreationResult CreateHeadless(
        DisplaySwapchainOptions options,
        List<string> fallbackReasons)
    {
        int width = Math.Max(1, options.PreferredWidth);
        int height = Math.Max(1, options.PreferredHeight);

        try
        {
            var vkHeadless = LavapipeDrmSwapchain.CreateHeadlessVulkan(width, height, requireCpuDevice: false);
            return new DisplaySwapchainCreationResult(vkHeadless, fallbackReasons);
        }
        catch (Exception ex) when (options.AllowSoftwareHeadlessFallback &&
                                   (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or XenoAtom.Interop.vulkan.VulkanException))
        {
            fallbackReasons.Add($"Headless Vulkan unavailable ({ex.Message}); using pure software headless swapchain.");
            var sw = LavapipeDrmSwapchain.CreateHeadlessSoftware(width, height);
            return new DisplaySwapchainCreationResult(sw, fallbackReasons);
        }
    }
}
