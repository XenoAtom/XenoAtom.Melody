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
/// Factory that creates the best qualified <see cref="IDisplaySwapchain"/>:
/// tries <see cref="GbmVulkanSwapchain"/> when enabled and qualified on Linux DRM/KMS,
/// automatically falling back to <see cref="LavapipeDrmSwapchain"/> (or headless diagnostic mode).
/// </summary>
public static class DisplaySwapchainFactory
{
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
