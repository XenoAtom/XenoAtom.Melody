using XenoAtom.Interop;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Vulkan;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class NativeLifecycleRegressionTests
{
    [ThreadStatic] private static int _enumerationCalls;

    [TestMethod]
    public unsafe void PhysicalDeviceEnumerationHandlesShrinkingAndIncompleteResults()
    {
        var shrinking = VulkanContext.EnumeratePhysicalDevices(default, &EnumerateShrinking);
        Assert.HasCount(1, shrinking);
        _enumerationCalls = 0;
        var retry = VulkanContext.EnumeratePhysicalDevices(default, &EnumerateIncompleteOnce);
        Assert.HasCount(2, retry);
        Assert.AreEqual(4, _enumerationCalls);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            VulkanContext.EnumeratePhysicalDevices(default, &EnumerateNeverComplete));
    }

    private static unsafe vulkan.VkResult EnumerateShrinking(vulkan.VkInstance instance, uint* count, vulkan.VkPhysicalDevice* devices)
    {
        *count = devices is null ? 3u : 1u;
        return vulkan.VK_SUCCESS;
    }

    private static unsafe vulkan.VkResult EnumerateIncompleteOnce(vulkan.VkInstance instance, uint* count, vulkan.VkPhysicalDevice* devices)
    {
        _enumerationCalls++;
        *count = 2;
        return devices is not null && _enumerationCalls == 2 ? vulkan.VK_INCOMPLETE : vulkan.VK_SUCCESS;
    }

    private static unsafe vulkan.VkResult EnumerateNeverComplete(vulkan.VkInstance instance, uint* count, vulkan.VkPhysicalDevice* devices)
    {
        *count = 1;
        return devices is null ? vulkan.VK_SUCCESS : vulkan.VK_INCOMPLETE;
    }

    [TestMethod]
    public void GbmRejectsDisjointMemoryPlanesAndInvalidPitches()
    {
        GbmVulkanSwapchain.ValidateMemoryPlane(10, 10, 4096);
        Assert.ThrowsExactly<SwapchainQualificationException>(() => GbmVulkanSwapchain.ValidateMemoryPlane(11, 10, 64));
        Assert.ThrowsExactly<SwapchainQualificationException>(() => GbmVulkanSwapchain.ValidateMemoryPlane(0, 0, 64));
        Assert.ThrowsExactly<SwapchainQualificationException>(() => GbmVulkanSwapchain.ValidateMemoryPlane(10, 10, 0));
    }

    [TestMethod]
    public void DirtyFbOnlyIgnoresUnsupportedOperations()
    {
        KmsOutput.ValidateDirtyFbResult(0);
        KmsOutput.ValidateDirtyFbResult(-38);
        KmsOutput.ValidateDirtyFbResult(-95);
        Assert.ThrowsExactly<InvalidOperationException>(() => KmsOutput.ValidateDirtyFbResult(-5));
        Assert.ThrowsExactly<InvalidOperationException>(() => KmsOutput.ValidateDirtyFbResult(-22));
    }

    [TestMethod]
    public void FramesCannotBePassedToAnotherSwapchain()
    {
        using var a = LavapipeDrmSwapchain.CreateHeadlessSoftware(2, 1);
        using var b = LavapipeDrmSwapchain.CreateHeadlessSoftware(2, 1);
        var first = a.AcquireFrame();
        var other = b.AcquireFrame();
        Assert.ThrowsExactly<InvalidOperationException>(() => b.ClearFrame(first, 1, 0, 0, 1));
        Assert.ThrowsExactly<InvalidOperationException>(() => b.PresentFrame(first));
        b.ClearFrame(other, 0, 1, 0, 1);
        b.PresentFrame(other);
        a.ClearFrame(first, 1, 0, 0, 1);
        a.PresentFrame(first);
    }

    [TestMethod]
    public void LatePageFlipEventsCannotCompleteANewWait()
    {
        nuint abandoned = PageFlipEvents.NewToken();
        PageFlipEvents.Begin(abandoned);
        Assert.IsFalse(PageFlipEvents.IsCompleted);
        PageFlipEvents.End(); // A timeout or disposal abandons this wait.
        PageFlipEvents.Complete(abandoned); // A later kernel callback holds only this opaque cookie.
        Assert.IsFalse(PageFlipEvents.IsCompleted);

        nuint current = PageFlipEvents.NewToken();
        Assert.AreNotEqual(abandoned, current);
        PageFlipEvents.Begin(current);
        try
        {
            PageFlipEvents.Complete(abandoned);
            Assert.IsFalse(PageFlipEvents.IsCompleted);
            PageFlipEvents.Complete(current);
            Assert.IsTrue(PageFlipEvents.IsCompleted);
            PageFlipEvents.Complete(abandoned);
            Assert.IsTrue(PageFlipEvents.IsCompleted);
        }
        finally
        {
            PageFlipEvents.End();
        }
    }

    [TestMethod]
    public void PageFlipWaitStateIsIsolatedPerThread()
    {
        nuint first = PageFlipEvents.NewToken();
        nuint second = PageFlipEvents.NewToken();
        PageFlipEvents.Begin(first);
        try
        {
            var worker = new Thread(() =>
            {
                PageFlipEvents.Begin(second);
                PageFlipEvents.Complete(first);
                PageFlipEvents.End();
            });
            worker.Start();
            worker.Join();
            Assert.IsFalse(PageFlipEvents.IsCompleted);
            PageFlipEvents.Complete(first);
            Assert.IsTrue(PageFlipEvents.IsCompleted);
        }
        finally
        {
            PageFlipEvents.End();
        }
    }

    [TestMethod]
    public void TransferBarriersCoverWritesReadsAndExternalOwnership()
    {
        var first = VulkanImageSynchronization.SourceScope(vulkan.VK_IMAGE_LAYOUT_UNDEFINED);
        Assert.AreEqual(vulkan.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, first.Stage);
        Assert.AreEqual((vulkan.VkAccessFlags)0, first.Access);
        var write = VulkanImageSynchronization.SourceScope(vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        Assert.AreEqual(vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT, write.Stage);
        Assert.AreEqual(vulkan.VK_ACCESS_TRANSFER_WRITE_BIT, write.Access);
        var read = VulkanImageSynchronization.SourceScope(vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
        Assert.AreEqual(vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT, read.Stage);
        Assert.AreEqual(vulkan.VK_ACCESS_TRANSFER_READ_BIT, read.Access);

        var overwrite = VulkanImageSynchronization.CreateBarrier(default,
            vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        Assert.AreEqual(vulkan.VK_ACCESS_TRANSFER_WRITE_BIT, overwrite.srcAccessMask);
        Assert.AreEqual(vulkan.VK_ACCESS_TRANSFER_WRITE_BIT, overwrite.dstAccessMask);
        Assert.AreEqual(vulkan.VK_QUEUE_FAMILY_IGNORED, overwrite.srcQueueFamilyIndex);
        Assert.AreEqual(vulkan.VK_QUEUE_FAMILY_IGNORED, overwrite.dstQueueFamilyIndex);

        var release = VulkanImageSynchronization.CreateBarrier(default,
            vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, vulkan.VK_IMAGE_LAYOUT_GENERAL, 3, vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT);
        Assert.AreEqual(vulkan.VK_ACCESS_TRANSFER_WRITE_BIT, release.srcAccessMask);
        Assert.AreEqual((vulkan.VkAccessFlags)0, release.dstAccessMask);
        Assert.AreEqual(3u, release.srcQueueFamilyIndex);
        Assert.AreEqual(vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT, release.dstQueueFamilyIndex);
        var acquire = VulkanImageSynchronization.CreateBarrier(default,
            release.newLayout, vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT, 3);
        Assert.AreEqual(vulkan.VK_IMAGE_LAYOUT_GENERAL, acquire.oldLayout);
        Assert.AreEqual((vulkan.VkAccessFlags)0, acquire.srcAccessMask);
        Assert.AreEqual(vulkan.VK_ACCESS_TRANSFER_WRITE_BIT, acquire.dstAccessMask);
        Assert.AreEqual(vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT, acquire.srcQueueFamilyIndex);
        Assert.AreEqual(3u, acquire.dstQueueFamilyIndex);
    }

    [TestMethod]
    public void DumbBufferRejectsShortPitchAndUnrepresentableLegacyFormats()
    {
        DumbBuffer.ValidateGeometry(7, 3, 32, 92);
        Assert.ThrowsExactly<InvalidOperationException>(() => DumbBuffer.ValidateGeometry(7, 3, 24, 1000));
        Assert.ThrowsExactly<InvalidOperationException>(() => DumbBuffer.ValidateGeometry(7, 3, 32, 91));
        Assert.ThrowsExactly<InvalidOperationException>(() => DumbBuffer.ValidateGeometry(7, 3, uint.MaxValue, ulong.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => LavapipeDrmSwapchain.CreateHeadlessVulkan(int.MaxValue, int.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => LavapipeDrmSwapchain.CreateHeadlessSoftware(int.MaxValue, int.MaxValue));
        Assert.IsTrue(DumbBuffer.CanUseLegacyFramebuffer(DrmPixelFormat.Xrgb8888));
        Assert.IsTrue(DumbBuffer.CanUseLegacyFramebuffer(DrmPixelFormat.Argb8888));
        Assert.IsFalse(DumbBuffer.CanUseLegacyFramebuffer(DrmPixelFormat.Xbgr8888));
        Assert.IsFalse(DumbBuffer.CanUseLegacyFramebuffer(DrmPixelFormat.Abgr8888));
    }

    [TestMethod]
    public void NativeVulkanAlternatingClearUploadAndReadbackAcrossFrames()
    {
        LavapipeDrmSwapchain swapchain;
        try
        {
            swapchain = LavapipeDrmSwapchain.CreateHeadlessVulkan(7, 3);
        }
        catch (DllNotFoundException)
        {
            Assert.Inconclusive("A native Vulkan loader is unavailable on this host.");
            return;
        }
        catch (EntryPointNotFoundException)
        {
            Assert.Inconclusive("The native Vulkan loader lacks required entry points.");
            return;
        }
        catch (vulkan.VulkanException ex) when (ex.Result == vulkan.VK_ERROR_INCOMPATIBLE_DRIVER || ex.Result == vulkan.VK_ERROR_INITIALIZATION_FAILED)
        {
            Assert.Inconclusive($"No usable Vulkan ICD/driver is available on this host ({ex.Result}).");
            return;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("No Vulkan physical devices", StringComparison.Ordinal))
        {
            Assert.Inconclusive($"No Vulkan physical devices are available on this host ({ex.Message}).");
            return;
        }

        using (swapchain)
        {
            var pixels = new byte[7 * 3 * 4];
            var actual = new byte[pixels.Length];
            for (int i = 0; i < 8; i++)
            {
                var frame = swapchain.AcquireFrame();
                Assert.ThrowsExactly<ArgumentException>(() => swapchain.UploadRgbaFrame(frame, [], 28));
                swapchain.ClearFrame(frame, 1, 0, 0, 1);
                DiagnosticSurfaceCanvas.Clear(pixels, 7, 3, new(0, 0, 255));
                swapchain.UploadRgbaFrame(frame, pixels, 28);
                if ((i & 1) == 0)
                {
                    swapchain.ClearFrame(frame, 0, 1, 0, 1);
                    DiagnosticSurfaceCanvas.Clear(pixels, 7, 3, new(0, 255, 0));
                }
                swapchain.PresentFrame(frame);
                Assert.IsTrue(swapchain.TryCopyLastFrameRgba(actual));
                CollectionAssert.AreEqual(pixels, actual);
            }
            // Dispose is also safe with an unsubmitted, recording command buffer.
            _ = swapchain.AcquireFrame();
        }
    }
}
