using System.Diagnostics;
using XenoAtom.Interop;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics.Drm;

namespace XenoAtom.Melody.Graphics.Vulkan;

/// <summary>
/// Qualified hardware / Venus zero-copy scanout swapchain combining <c>libgbm</c> scanout buffer allocation,
/// <c>dma-buf</c> Vulkan image import (<c>VK_EXT_image_drm_format_modifier</c> + <c>VK_KHR_external_memory_fd</c>),
/// explicit <c>sync_file</c> fence export (<c>VK_KHR_external_semaphore_fd</c>), Atomic KMS <c>TEST_ONLY</c> validation,
/// and per-BO retirement tracking before reuse.
/// </summary>
public sealed unsafe class GbmVulkanSwapchain : IDisplaySwapchain
{
    private sealed class GbmSlot
    {
        public libgbm.gbm_bo Bo;
        public uint FramebufferId;
        public OwnedFd?[] PlaneFds = new OwnedFd?[4];
        public int PlaneCount;
        public ulong Modifier;
        public vulkan.VkImage Image;
        public vulkan.VkDeviceMemory Memory;
        public vulkan.VkImageLayout Layout = vulkan.VK_IMAGE_LAYOUT_UNDEFINED;
        public vulkan.VkCommandBuffer CommandBuffer;
        public vulkan.VkFence RenderFence;
        public vulkan.VkSemaphore ExportSemaphore;

        public void DisposeResources(VulkanContext vk, DrmDevice drmDevice)
        {
            var vkDevice = vk.Device;

            if (vkDevice != default)
            {
                if (CommandBuffer != default)
                {
                    var command = CommandBuffer;
                    vulkan.vkFreeCommandBuffers(vkDevice, vk.CommandPool, 1, &command);
                    CommandBuffer = default;
                }
                if (ExportSemaphore != default)
                {
                    vulkan.vkDestroySemaphore(vkDevice, ExportSemaphore, null);
                    ExportSemaphore = default;
                }

                if (RenderFence != default)
                {
                    vulkan.vkDestroyFence(vkDevice, RenderFence, null);
                    RenderFence = default;
                }

                if (Image != default)
                {
                    vulkan.vkDestroyImage(vkDevice, Image, null);
                    Image = default;
                }

                if (Memory != default)
                {
                    vulkan.vkFreeMemory(vkDevice, Memory, null);
                    Memory = default;
                }
            }

            if (FramebufferId != 0 && drmDevice.TryBorrowFd(out var lease))
            {
                using (lease)
                {
                    _ = libdrm.drmModeRmFB(lease.RawFd, FramebufferId);
                }

                FramebufferId = 0;
            }

            for (int i = 0; i < PlaneFds.Length; i++)
            {
                PlaneFds[i]?.Dispose();
                PlaneFds[i] = null;
            }

            if (Bo.Handle != 0)
            {
                libgbm.gbm_bo_destroy(Bo);
                Bo = default;
            }
        }

    }

    private readonly VulkanContext _vulkan;
    private readonly KmsOutput _kmsOutput;
    private readonly bool _ownsKmsOutput;
    private readonly GbmSlot[] _slots;
    private readonly int _pageFlipTimeoutMs;
    private readonly bool _useExplicitSyncFence;
    private readonly bool _flushDirtyFb;
    private byte[] _lastFrameSnapshot;
    private byte[] _pendingFrameSnapshot;

    private libgbm.gbm_device _gbmDevice;
    private vulkan.VkBuffer _uploadBuffer;
    private vulkan.VkDeviceMemory _uploadMemory;
    private void* _uploadMappedPtr;
    private bool _uploadHostCoherent;

    private ulong _frameCounter;
    private int _activeSlotIndex;
    private bool _frameAcquired;
    private bool _commandBufferOpen;
    private bool _hasLastSnapshot;
    private bool _hasPendingSnapshot;
    private DisplayMetrics _metrics;
    private bool _disposed;
    private bool _faulted;
    private int _presentedSlotIndex = -1;

    private GbmVulkanSwapchain(
        VulkanContext vulkanContext,
        KmsOutput kmsOutput,
        bool ownsKmsOutput,
        libgbm.gbm_device gbmDevice,
        DrmPixelFormat format,
        GbmSlot[] slots,
        int pageFlipTimeoutMs,
        bool useExplicitSyncFence,
        bool flushDirtyFb)
    {
        _vulkan = vulkanContext;
        _kmsOutput = kmsOutput;
        _ownsKmsOutput = ownsKmsOutput;
        _gbmDevice = gbmDevice;
        _slots = slots;
        _pageFlipTimeoutMs = pageFlipTimeoutMs;
        _useExplicitSyncFence = useExplicitSyncFence;
        _flushDirtyFb = flushDirtyFb;

        Width = kmsOutput.Width;
        Height = kmsOutput.Height;
        PixelFormat = format;
        _lastFrameSnapshot = new byte[PixelBlit.GetRgbaByteCount(Width, Height)];
        _pendingFrameSnapshot = new byte[_lastFrameSnapshot.Length];

        _metrics = new DisplayMetrics(
            Width,
            Height,
            kmsOutput.RefreshHz,
            DisplayBackendKind.GbmVulkanDrm,
            "GBM/Vulkan",
            vulkanContext.Capabilities.DeviceName,
            FrameCount: 0,
            LastFrameTimeMs: 0,
            CopiedBytes: 0);
    }

    /// <inheritdoc />
    public int Width { get; }

    /// <inheritdoc />
    public int Height { get; }

    /// <inheritdoc />
    public DrmPixelFormat PixelFormat { get; }

    /// <inheritdoc />
    public DisplayBackendKind BackendKind => DisplayBackendKind.GbmVulkanDrm;

    /// <inheritdoc />
    public DisplayMetrics Metrics => _metrics;

    /// <summary>Gets the active <see cref="VulkanContext"/>.</summary>
    public VulkanContext Vulkan => _vulkan;

    /// <summary>Gets the active <see cref="KmsOutput"/>.</summary>
    public KmsOutput KmsOutput => _kmsOutput;

    /// <summary>
    /// Probes hardware/Venus qualification and creates a zero-copy <see cref="GbmVulkanSwapchain"/>.
    /// Throws <see cref="SwapchainQualificationException"/> if any qualification, GBM allocation,
    /// <c>dma-buf</c> Vulkan import, or <c>DRM_MODE_ATOMIC_TEST_ONLY</c> validation check fails.
    /// </summary>
    /// <param name="kmsOutput">Target atomic KMS display output.</param>
    /// <param name="options">Optional swapchain options.</param>
    /// <param name="policy">Optional qualification policy.</param>
    /// <param name="ownsKmsOutput">When <see langword="true"/>, disposing the swapchain also disposes <paramref name="kmsOutput"/>.</param>
    /// <returns>An initialized <see cref="GbmVulkanSwapchain"/>.</returns>
    public static GbmVulkanSwapchain Create(
        KmsOutput kmsOutput,
        DisplaySwapchainOptions? options = null,
        VulkanQualificationPolicy? policy = null,
        bool ownsKmsOutput = false)
    {
        ArgumentNullException.ThrowIfNull(kmsOutput);
        options ??= new DisplaySwapchainOptions();
        var effectivePolicy = policy ?? new VulkanQualificationPolicy();
        ArgumentOutOfRangeException.ThrowIfNegative(options.PageFlipTimeoutMs);
        PixelBlit.GetRgbaByteCount(kmsOutput.Width, kmsOutput.Height);

        bool kmsSupportsInFence = kmsOutput.Selection.AtomicProperties?.SupportsInFence == true;
        if (effectivePolicy.RequireAtomicKms && !kmsOutput.IsAtomicActive)
        {
            throw new SwapchainQualificationException("GBM presentation requires atomic KMS.");
        }

        if (effectivePolicy.RequireExplicitSyncFence && !kmsSupportsInFence)
        {
            throw new SwapchainQualificationException("GBM presentation requires atomic KMS with IN_FENCE_FD.");
        }

        int bufferCount = Math.Max(2, options.BufferCount);
        var slots = new GbmSlot[bufferCount];
        var vk = VulkanContext.CreateForQualifiedDrm(
            kmsOutput.Device.NodeInfo,
            kmsOutput.PrimaryPlaneFormats,
            kmsOutput.IsAtomicActive,
            kmsSupportsInFence,
            effectivePolicy,
            out var qualification);

        bool useExplicitSyncFence =
            kmsSupportsInFence &&
            vk.Capabilities.SupportsSyncFdExport &&
            vk.GetSemaphoreFdKhr.Value is not null;

        if (vk.GetMemoryFdPropertiesKhr.Value is null ||
            (effectivePolicy.RequireExplicitSyncFence && !useExplicitSyncFence))
        {
            vk.Dispose();
            throw new SwapchainQualificationException(
                "Required Vulkan external-memory/semaphore device functions could not be resolved.",
                ["vkGetMemoryFdPropertiesKHR or required vkGetSemaphoreFdKHR returned null."]);
        }

        if (!DrmPixelFormatInfo.TryGetVulkanFormat(qualification.SelectedFormat, out var vkFormat))
        {
            vk.Dispose();
            throw new SwapchainQualificationException(
                $"Qualified format {DrmPixelFormatInfo.ToFourCcString(qualification.SelectedFormat)} has no Vulkan format mapping.");
        }

        libgbm.gbm_device gbmDevice = default;
        GbmVulkanSwapchain? swapchain = null;

        try
        {
            using var lease = kmsOutput.Device.BorrowFd();
            gbmDevice = libgbm.gbm_create_device(lease.RawFd);
            if (gbmDevice.Handle == 0)
            {
                throw new SwapchainQualificationException("gbm_create_device returned null for DRM node.");
            }

            IReadOnlyList<ulong> activeModifiers = qualification.SelectedModifiers;
            for (int i = 0; i < bufferCount; i++)
            {
                slots[i] = CreateVerifiedScanoutSlot(
                    vk,
                    kmsOutput,
                    lease.RawFd,
                    gbmDevice,
                    qualification.SelectedFormat,
                    vkFormat,
                    activeModifiers,
                    useExplicitSyncFence,
                    slotIndex: i,
                    out ulong chosenModifier);
                // Keep all slots in the swapchain on a consistent modifier when linear fallback was triggered.
                if (i == 0 && chosenModifier == DrmFormatModifiers.Linear && activeModifiers.Count > 1 &&
                    activeModifiers[0] != DrmFormatModifiers.Linear)
                {
                    activeModifiers = [DrmFormatModifiers.Linear];
                }
            }

            bool flushDirtyFb = ShouldFlushDirtyFb(kmsOutput.Device.NodeInfo.DriverName);
            swapchain = new GbmVulkanSwapchain(
                vk,
                kmsOutput,
                ownsKmsOutput,
                gbmDevice,
                qualification.SelectedFormat,
                slots,
                options.PageFlipTimeoutMs,
                useExplicitSyncFence,
                flushDirtyFb);

            swapchain.InitializeUploadStagingBuffer();
            return swapchain;
        }
        catch (Exception ex) when (ex is not SwapchainQualificationException)
        {
            swapchain?.DestroyUploadResources();
            CleanupPartial(vk, kmsOutput.Device, gbmDevice, slots);
            throw new SwapchainQualificationException($"GBM/Vulkan swapchain initialization failed: {ex.Message}", [ex.Message], ex);
        }
        catch
        {
            swapchain?.DestroyUploadResources();
            CleanupPartial(vk, kmsOutput.Device, gbmDevice, slots);
            throw;
        }
    }

    /// <inheritdoc />
    public DisplayFrame AcquireFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new InvalidOperationException("The GBM swapchain failed during presentation and must be recreated.");
        }
        if (_frameAcquired)
        {
            throw new InvalidOperationException("A frame is already acquired; call PresentFrame before acquiring the next frame.");
        }

        long now = Stopwatch.GetTimestamp();
        var slot = _slots[_activeSlotIndex];

        // PresentFramebuffer returns only after completion. The previous BO is then retired,
        // not the newly scanned-out BO: its OUT_FENCE marks activation, not its retirement.
        if (_activeSlotIndex == _presentedSlotIndex)
        {
            throw new InvalidOperationException("Cannot acquire a BO that is still being scanned out.");
        }

        // Wait for prior Vulkan queue submission targeting this BO.
        var fence = slot.RenderFence;
        vulkan.vkWaitForFences(_vulkan.Device, 1, &fence, true, nuint.MaxValue).VkCheck("vkWaitForFences(GBM)");
        vulkan.vkResetCommandBuffer(slot.CommandBuffer, 0).VkCheck("vkResetCommandBuffer(GBM)");

        var beginInfo = new vulkan.VkCommandBufferBeginInfo
        {
            flags = vulkan.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT,
        };
        vulkan.vkBeginCommandBuffer(slot.CommandBuffer, &beginInfo).VkCheck("vkBeginCommandBuffer(GBM)");
        VulkanImageSynchronization.Record(slot.CommandBuffer, slot.Image, ref slot.Layout,
            vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT, _vulkan.QueueFamilyIndex);
        _commandBufferOpen = true;
        _frameAcquired = true;
        _hasPendingSnapshot = false;

        return new DisplayFrame(
            _frameCounter,
            _activeSlotIndex,
            Width,
            Height,
            PixelFormat,
            slot.Image,
            now) { Owner = this };
    }

    /// <inheritdoc />
    public void UploadRgbaFrame(in DisplayFrame frame, ReadOnlySpan<byte> rgbaPixels, int srcStride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateActiveFrame(in frame);

        var slot = _slots[_activeSlotIndex];
        int rowBytes = checked(Width * 4);
        int byteCount = checked(rowBytes * Height);

        // Retain tightly packed RGBA snapshot for diagnostic readback tests.
        PixelBlit.CopyRows(rgbaPixels, srcStride, _pendingFrameSnapshot, rowBytes, rowBytes, Height);
        _hasPendingSnapshot = true;

        var stagingSpan = new Span<byte>(_uploadMappedPtr, byteCount);
        PixelBlit.CopyRgba8ToFormat(rgbaPixels, srcStride, stagingSpan, rowBytes, Width, Height, PixelFormat);

        if (!_uploadHostCoherent)
        {
            var range = new vulkan.VkMappedMemoryRange
            {
                memory = _uploadMemory,
                offset = 0,
                size = (vulkan.VkDeviceSize)unchecked((nuint)vulkan.VK_WHOLE_SIZE),
            };
            vulkan.vkFlushMappedMemoryRanges(_vulkan.Device, 1, &range).VkCheck("vkFlushMappedMemoryRanges(GBM)");
        }

        RecordImageBarrier(slot, vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);

        var region = new vulkan.VkBufferImageCopy
        {
            bufferOffset = 0,
            bufferRowLength = (uint)Width,
            bufferImageHeight = (uint)Height,
            imageSubresource = new vulkan.VkImageSubresourceLayers
            {
                aspectMask = vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                mipLevel = 0,
                baseArrayLayer = 0,
                layerCount = 1,
            },
            imageOffset = new vulkan.VkOffset3D(0, 0, 0),
            imageExtent = new vulkan.VkExtent3D((uint)Width, (uint)Height, 1),
        };

        vulkan.vkCmdCopyBufferToImage(
            slot.CommandBuffer,
            _uploadBuffer,
            slot.Image,
            vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            1,
            &region);

        slot.Layout = vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    }

    /// <inheritdoc />
    public void ClearFrame(in DisplayFrame frame, float r, float g, float b, float a)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateActiveFrame(in frame);

        var slot = _slots[_activeSlotIndex];
        RecordImageBarrier(slot, vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        DiagnosticSurfaceCanvas.Clear(_pendingFrameSnapshot, Width, Height,
            new RgbaColor(ToByte(r), ToByte(g), ToByte(b), ToByte(a)));
        _hasPendingSnapshot = true;

        var clearColor = new vulkan.VkClearColorValue(r, g, b, a);
        var range = new vulkan.VkImageSubresourceRange
        {
            aspectMask = vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
            baseMipLevel = 0,
            levelCount = 1,
            baseArrayLayer = 0,
            layerCount = 1,
        };

        vulkan.vkCmdClearColorImage(
            slot.CommandBuffer,
            slot.Image,
            vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            &clearColor,
            1,
            &range);

        slot.Layout = vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    }

    /// <inheritdoc />
    public void PresentFrame(in DisplayFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateActiveFrame(in frame);

        var slot = _slots[_activeSlotIndex];
        OwnedFd? exportedInFence = null;

        try
        {
            VulkanImageSynchronization.Record(slot.CommandBuffer, slot.Image, ref slot.Layout,
                vulkan.VK_IMAGE_LAYOUT_GENERAL, _vulkan.QueueFamilyIndex, vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT);

            vulkan.vkEndCommandBuffer(slot.CommandBuffer).VkCheck("vkEndCommandBuffer(GBM)");
            _commandBufferOpen = false;

            var cmdBuf = slot.CommandBuffer;
            var signalSem = slot.ExportSemaphore;
            bool signalExplicitFence = _useExplicitSyncFence && signalSem != default;
            var submitInfo = new vulkan.VkSubmitInfo
            {
                commandBufferCount = 1,
                pCommandBuffers = &cmdBuf,
                signalSemaphoreCount = signalExplicitFence ? 1u : 0u,
                pSignalSemaphores = signalExplicitFence ? &signalSem : null,
            };

            var renderFence = slot.RenderFence;
            vulkan.vkResetFences(_vulkan.Device, 1, &renderFence).VkCheck("vkResetFences(GBM)");
            vulkan.vkQueueSubmit(_vulkan.Queue, 1, &submitInfo, slot.RenderFence).VkCheck("vkQueueSubmit(GBM)");

            if (signalExplicitFence)
            {
                // Export explicit sync_file FD for KMS IN_FENCE_FD.
                var getFdInfo = new vulkan.VkSemaphoreGetFdInfoKHR
                {
                    semaphore = slot.ExportSemaphore,
                    handleType = vulkan.VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_SYNC_FD_BIT,
                };
                int rawSyncFd = -1;
                var fdResult = _vulkan.GetSemaphoreFdKhr.Value(_vulkan.Device, &getFdInfo, &rawSyncFd);
                // A failed export does not reset a binary semaphore's payload. Never silently reuse it.
                fdResult.VkCheck("vkGetSemaphoreFdKHR");
                if (fdResult == vulkan.VK_SUCCESS && rawSyncFd >= 0)
                {
                    exportedInFence = new OwnedFd(rawSyncFd);
                }
            }

            int inFenceRaw = -1;
            if (exportedInFence is not null)
            {
                using var fenceLease = exportedInFence.Borrow();
                inFenceRaw = fenceLease.RawFd;
                _kmsOutput.PresentFramebuffer(slot.FramebufferId, inFenceRaw, out int outFenceFd, _pageFlipTimeoutMs, flushDirty: _flushDirtyFb);
                if (outFenceFd >= 0)
                {
                    using var completedFence = new OwnedFd(outFenceFd);
                }
            }
            else
            {
                // Fence-synchronized handoff when explicit IN_FENCE_FD is unavailable or driver returned already-signaled (-1) sync_file.
                var fence = slot.RenderFence;
                vulkan.vkWaitForFences(_vulkan.Device, 1, &fence, true, nuint.MaxValue).VkCheck("vkWaitForFences(GBM fallback)");
                _kmsOutput.PresentFramebuffer(slot.FramebufferId, -1, out int outFenceFd, _pageFlipTimeoutMs, flushDirty: _flushDirtyFb);
                if (outFenceFd >= 0)
                {
                    using var completedFence = new OwnedFd(outFenceFd);
                }
            }

            // Upload memory is shared by every slot; retire its last reader before allowing CPU writes.
            vulkan.vkWaitForFences(_vulkan.Device, 1, &renderFence, true, nuint.MaxValue).VkCheck("vkWaitForFences(GBM upload retirement)");
            if (_hasPendingSnapshot)
            {
                (_pendingFrameSnapshot, _lastFrameSnapshot) = (_lastFrameSnapshot, _pendingFrameSnapshot);
            }
            _hasLastSnapshot = _hasPendingSnapshot;
            _presentedSlotIndex = _activeSlotIndex;
            _frameCounter++;
            _activeSlotIndex = (_activeSlotIndex + 1) % _slots.Length;

            long endTs = Stopwatch.GetTimestamp();
            double elapsedMs = (endTs - frame.AcquireTimestamp) * 1000.0 / Stopwatch.Frequency;
            _metrics = _metrics with
            {
                FrameCount = _frameCounter,
                LastFrameTimeMs = elapsedMs,
                CopiedBytes = 0, // Zero-copy scanout
            };
        }
        catch
        {
            _faulted = true;
            throw;
        }
        finally
        {
            exportedInFence?.Dispose();
            _frameAcquired = false;
            if (_commandBufferOpen)
            {
                _ = vulkan.vkEndCommandBuffer(slot.CommandBuffer);
                _commandBufferOpen = false;
            }
        }
    }

    /// <inheritdoc />
    public bool TryCopyLastFrameRgba(Span<byte> destinationRgba)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_hasLastSnapshot)
        {
            return false;
        }

        if (destinationRgba.Length < _lastFrameSnapshot.Length)
        {
            throw new ArgumentException($"Destination buffer ({destinationRgba.Length}) is smaller than required ({_lastFrameSnapshot.Length}).", nameof(destinationRgba));
        }

        _lastFrameSnapshot.CopyTo(destinationRgba);
        return true;
    }

    internal static bool ShouldFlushDirtyFb(string? driverName)
    {
        if (string.IsNullOrWhiteSpace(driverName))
        {
            return false;
        }

        return driverName.Contains("virtio", StringComparison.OrdinalIgnoreCase) ||
               driverName.Contains("qxl", StringComparison.OrdinalIgnoreCase) ||
               driverName.Contains("vmwgfx", StringComparison.OrdinalIgnoreCase) ||
               driverName.Contains("bochs", StringComparison.OrdinalIgnoreCase);
    }

    private static GbmSlot CreateVerifiedScanoutSlot(
        VulkanContext vk,
        KmsOutput kmsOutput,
        int drmFd,
        libgbm.gbm_device gbmDevice,
        DrmPixelFormat format,
        vulkan.VkFormat vkFormat,
        IReadOnlyList<ulong> modifiers,
        bool createExportSemaphore,
        int slotIndex,
        out ulong chosenModifier)
    {
        try
        {
            var slot = CreateScanoutSlot(vk, kmsOutput, drmFd, gbmDevice, format, vkFormat, modifiers, createExportSemaphore);
            if (!kmsOutput.TestAtomicCommit(slot.FramebufferId, allowModeset: true))
            {
                slot.DisposeResources(vk, kmsOutput.Device);
                throw new SwapchainQualificationException($"DRM_MODE_ATOMIC_TEST_ONLY rejected GBM scanout slot {slotIndex}.");
            }

            chosenModifier = slot.Modifier;
            return slot;
        }
        catch (Exception ex) when (ShouldRetryWithLinearModifier(ex, modifiers))
        {
            // Retry explicitly with linear modifier when a driver picks a multi-plane/disjoint compressed
            // modifier (such as Intel CCS or AMD DCC) that fails single-GEM import, Vulkan image/memory bind,
            // or atomic TEST_ONLY.
            ulong[] linearOnly = [DrmFormatModifiers.Linear];
            var linearSlot = CreateScanoutSlot(vk, kmsOutput, drmFd, gbmDevice, format, vkFormat, linearOnly, createExportSemaphore);
            if (!kmsOutput.TestAtomicCommit(linearSlot.FramebufferId, allowModeset: true))
            {
                linearSlot.DisposeResources(vk, kmsOutput.Device);
                throw new SwapchainQualificationException($"DRM_MODE_ATOMIC_TEST_ONLY rejected linear fallback GBM scanout slot {slotIndex}.");
            }

            chosenModifier = linearSlot.Modifier;
            return linearSlot;
        }
    }

    internal static bool ShouldRetryWithLinearModifier(Exception exception, IReadOnlyList<ulong> modifiers) =>
        (exception is SwapchainQualificationException or vulkan.VulkanException) &&
        modifiers.Count > 1 &&
        modifiers.Contains(DrmFormatModifiers.Linear);

    private static GbmSlot CreateScanoutSlot(
        VulkanContext vk,
        KmsOutput kmsOutput,
        int drmFd,
        libgbm.gbm_device gbmDevice,
        DrmPixelFormat format,
        vulkan.VkFormat vkFormat,
        IReadOnlyList<ulong> modifiers,
        bool createExportSemaphore)
    {
        var slot = new GbmSlot();
        uint width = (uint)kmsOutput.Width;
        uint height = (uint)kmsOutput.Height;
        uint boFlags = (uint)(libgbm.GBM_BO_USE_SCANOUT | libgbm.GBM_BO_USE_RENDERING);

        try
        {
            if (modifiers.Count > 0)
            {
                ulong[] modArray = modifiers as ulong[] ?? modifiers.ToArray();
                fixed (ulong* pMods = modArray)
                {
                    slot.Bo = libgbm.gbm_bo_create_with_modifiers2(
                        gbmDevice,
                        width,
                        height,
                        (uint)format,
                        pMods,
                        (uint)modArray.Length,
                        boFlags);
                }
            }

            if (slot.Bo.Handle == 0)
            {
                slot.Bo = libgbm.gbm_bo_create(gbmDevice, width, height, (uint)format, boFlags);
            }

            if (slot.Bo.Handle == 0)
            {
                throw new SwapchainQualificationException($"gbm_bo_create failed for {width}x{height} ({DrmPixelFormatInfo.ToFourCcString(format)}).");
            }

            int planeCount = libgbm.gbm_bo_get_plane_count(slot.Bo);
            if (planeCount is < 1 or > 4)
            {
                throw new SwapchainQualificationException($"GBM BO reported unsupported plane count {planeCount}.");
            }

            slot.PlaneCount = planeCount;
            slot.Modifier = libgbm.gbm_bo_get_modifier(slot.Bo);
            if (slot.Modifier == DrmFormatModifiers.Invalid || !modifiers.Contains(slot.Modifier))
            {
                throw new SwapchainQualificationException("GBM returned a modifier outside the negotiated KMS/Vulkan set.");
            }

            uint* handles = stackalloc uint[4];
            uint* pitches = stackalloc uint[4];
            uint* offsets = stackalloc uint[4];
            ulong* fbMods = stackalloc ulong[4];
            var planeLayouts = new vulkan.VkSubresourceLayout[planeCount];

            for (int p = 0; p < planeCount; p++)
            {
                handles[p] = libgbm.gbm_bo_get_handle_for_plane(slot.Bo, p).u32;
                pitches[p] = libgbm.gbm_bo_get_stride_for_plane(slot.Bo, p);
                offsets[p] = libgbm.gbm_bo_get_offset(slot.Bo, p);
                ValidateMemoryPlane(handles[p], handles[0], pitches[p]);
                fbMods[p] = slot.Modifier;

                int planeFd = libgbm.gbm_bo_get_fd_for_plane(slot.Bo, p);
                if (planeFd < 0 && p == 0)
                {
                    planeFd = libgbm.gbm_bo_get_fd(slot.Bo);
                }

                if (planeFd < 0)
                {
                    throw new SwapchainQualificationException($"Failed to export dma-buf FD for GBM BO plane {p}.");
                }

                slot.PlaneFds[p] = new OwnedFd(planeFd);
                planeLayouts[p] = new vulkan.VkSubresourceLayout
                {
                    offset = offsets[p],
                    size = 0,
                    rowPitch = pitches[p],
                    arrayPitch = 0,
                    depthPitch = 0,
                };
            }

            uint fbId = 0;
            int fbRc = slot.Modifier != DrmFormatModifiers.Invalid
                ? libdrm.drmModeAddFB2WithModifiers(
                    drmFd,
                    width,
                    height,
                    (uint)format,
                    handles,
                    pitches,
                    offsets,
                    fbMods,
                    &fbId,
                    (uint)libdrm.DRM_MODE_FB_MODIFIERS)
                : libdrm.drmModeAddFB2(
                    drmFd,
                    width,
                    height,
                    (uint)format,
                    handles,
                    pitches,
                    offsets,
                    &fbId,
                    0);

            if (fbRc != 0 || fbId == 0)
            {
                throw new SwapchainQualificationException($"drmModeAddFB2(WithModifiers) failed for GBM BO (rc={fbRc}).");
            }

            slot.FramebufferId = fbId;

            ValidateImportSupport(vk, vkFormat, slot.Modifier, width, height, planeCount);

            // Import dma-buf into Vulkan VkImage with explicit DRM format modifier plane layouts.
            fixed (vulkan.VkSubresourceLayout* pLayouts = planeLayouts)
            {
                var drmExplicitInfo = new vulkan.VkImageDrmFormatModifierExplicitCreateInfoEXT
                {
                    drmFormatModifier = (nuint)slot.Modifier,
                    drmFormatModifierPlaneCount = (uint)planeCount,
                    pPlaneLayouts = pLayouts,
                };

                var extMemImageInfo = new vulkan.VkExternalMemoryImageCreateInfo
                {
                    pNext = slot.Modifier != DrmFormatModifiers.Invalid ? &drmExplicitInfo : null,
                    handleTypes = vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
                };

                var imageInfo = new vulkan.VkImageCreateInfo
                {
                    pNext = &extMemImageInfo,
                    imageType = vulkan.VK_IMAGE_TYPE_2D,
                    format = vkFormat,
                    extent = new vulkan.VkExtent3D(width, height, 1),
                    mipLevels = 1,
                    arrayLayers = 1,
                    samples = vulkan.VK_SAMPLE_COUNT_1_BIT,
                    tiling = slot.Modifier != DrmFormatModifiers.Invalid
                        ? vulkan.VK_IMAGE_TILING_DRM_FORMAT_MODIFIER_EXT
                        : vulkan.VK_IMAGE_TILING_LINEAR,
                    usage = vulkan.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | vulkan.VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                    sharingMode = vulkan.VK_SHARING_MODE_EXCLUSIVE,
                    initialLayout = vulkan.VK_IMAGE_LAYOUT_UNDEFINED,
                };

                vulkan.VkImage img = default;
                vulkan.vkCreateImage(vk.Device, &imageInfo, null, &img).VkCheck("vkCreateImage(GBM dma-buf)");
                slot.Image = img;
            }

            // Query memory requirements and dedicated-allocation requirement.
            var dedicatedReqs = new vulkan.VkMemoryDedicatedRequirements();
            var memReqs2 = new vulkan.VkMemoryRequirements2
            {
                pNext = &dedicatedReqs,
            };
            var imgMemReqInfo = new vulkan.VkImageMemoryRequirementsInfo2
            {
                image = slot.Image,
            };
            vulkan.vkGetImageMemoryRequirements2(vk.Device, &imgMemReqInfo, &memReqs2);

            using var plane0Lease = slot.PlaneFds[0]!.Borrow();
            var sizeResult = LinuxIO.LSeek(plane0Lease.Fd, 0, SeekWhence.End);
            if (sizeResult.IsError || sizeResult.Value <= 0 ||
                (ulong)sizeResult.Value < memReqs2.memoryRequirements.size)
            {
                throw new SwapchainQualificationException("GBM dma-buf is smaller than the Vulkan image memory requirements.");
            }
            var fdProps = new vulkan.VkMemoryFdPropertiesKHR();
            vk.GetMemoryFdPropertiesKhr.Value(
                vk.Device,
                vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
                plane0Lease.RawFd,
                &fdProps).VkCheck("vkGetMemoryFdPropertiesKHR");

            uint compatibleBits = memReqs2.memoryRequirements.memoryTypeBits & fdProps.memoryTypeBits;
            if (!vk.TryFindMemoryType(compatibleBits, vulkan.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out uint memTypeIndex) &&
                !vk.TryFindMemoryType(compatibleBits, 0, out memTypeIndex))
            {
                throw new SwapchainQualificationException("No Vulkan memory type compatible with imported dma-buf FD.");
            }

            // Duplicate the dma-buf FD because Vulkan takes ownership on successful vkAllocateMemory.
            var dupRes = LinuxIO.Fcntl(plane0Lease.Fd, FcntlCommand.DupFdCloExec, 0);
            if (dupRes.IsError)
            {
                throw new SwapchainQualificationException($"fcntl(F_DUPFD_CLOEXEC) failed for dma-buf import: {dupRes.Error}.");
            }

            using var importFdOwner = new OwnedFd((int)dupRes.Value);
            int importRawFd = importFdOwner.DangerousGetRawFd();

            var dedicatedAlloc = new vulkan.VkMemoryDedicatedAllocateInfo
            {
                image = slot.Image,
            };
            var importInfo = new vulkan.VkImportMemoryFdInfoKHR
            {
                // GBM owns a dedicated image allocation; also satisfies DEDICATED_ONLY imports.
                pNext = &dedicatedAlloc,
                handleType = vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
                fd = importRawFd,
            };
            var allocInfo = new vulkan.VkMemoryAllocateInfo
            {
                pNext = &importInfo,
                allocationSize = (vulkan.VkDeviceSize)(ulong)sizeResult.Value,
                memoryTypeIndex = memTypeIndex,
            };

            vulkan.VkDeviceMemory mem = default;
            var allocRc = vulkan.vkAllocateMemory(vk.Device, &allocInfo, null, &mem);
            if (allocRc != vulkan.VK_SUCCESS)
            {
                throw new SwapchainQualificationException($"vkAllocateMemory(dma-buf import) failed: {allocRc}.");
            }

            _ = importFdOwner.Detach(); // Successful import transfers ownership to Vulkan.
            slot.Memory = mem;
            vulkan.vkBindImageMemory(vk.Device, slot.Image, slot.Memory, 0).VkCheck("vkBindImageMemory(GBM)");

            // Allocate command buffer, fence, and exportable SYNC_FD semaphore.
            var cmdAlloc = new vulkan.VkCommandBufferAllocateInfo
            {
                commandPool = vk.CommandPool,
                level = vulkan.VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                commandBufferCount = 1,
            };
            vulkan.VkCommandBuffer cmdBuf = default;
            vulkan.vkAllocateCommandBuffers(vk.Device, &cmdAlloc, &cmdBuf).VkCheck("vkAllocateCommandBuffers(GBM)");
            slot.CommandBuffer = cmdBuf;

            var fenceInfo = new vulkan.VkFenceCreateInfo
            {
                flags = vulkan.VK_FENCE_CREATE_SIGNALED_BIT,
            };
            vulkan.VkFence fence = default;
            vulkan.vkCreateFence(vk.Device, &fenceInfo, null, &fence).VkCheck("vkCreateFence(GBM)");
            slot.RenderFence = fence;

            if (createExportSemaphore)
            {
                var exportSemInfo = new vulkan.VkExportSemaphoreCreateInfo
                {
                    handleTypes = vulkan.VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_SYNC_FD_BIT,
                };
                var semInfo = new vulkan.VkSemaphoreCreateInfo
                {
                    pNext = &exportSemInfo,
                };
                vulkan.VkSemaphore sem = default;
                vulkan.vkCreateSemaphore(vk.Device, &semInfo, null, &sem).VkCheck("vkCreateSemaphore(GBM SYNC_FD)");
                slot.ExportSemaphore = sem;
            }

            return slot;
        }
        catch
        {
            slot.DisposeResources(vk, kmsOutput.Device);
            throw;
        }
    }

    private void InitializeUploadStagingBuffer()
    {
        ulong size = checked((ulong)Width * (ulong)Height * 4UL);
        var bufInfo = new vulkan.VkBufferCreateInfo
        {
            size = (vulkan.VkDeviceSize)size,
            usage = vulkan.VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
            sharingMode = vulkan.VK_SHARING_MODE_EXCLUSIVE,
        };

        vulkan.VkBuffer buf = default;
        vulkan.vkCreateBuffer(_vulkan.Device, &bufInfo, null, &buf).VkCheck("vkCreateBuffer(GBM upload)");
        _uploadBuffer = buf;

        vulkan.VkMemoryRequirements reqs = default;
        vulkan.vkGetBufferMemoryRequirements(_vulkan.Device, _uploadBuffer, &reqs);

        if (!_vulkan.TryFindMemoryType(
                reqs.memoryTypeBits,
                vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                out uint memType) &&
            !_vulkan.TryFindMemoryType(reqs.memoryTypeBits, vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT, out memType))
        {
            throw new SwapchainQualificationException("No host-visible memory type found for GBM upload buffer.");
        }

        var allocInfo = new vulkan.VkMemoryAllocateInfo
        {
            allocationSize = reqs.size,
            memoryTypeIndex = memType,
        };

        vulkan.VkDeviceMemory mem = default;
        vulkan.vkAllocateMemory(_vulkan.Device, &allocInfo, null, &mem).VkCheck("vkAllocateMemory(GBM upload)");
        _uploadMemory = mem;
        vulkan.vkBindBufferMemory(_vulkan.Device, _uploadBuffer, _uploadMemory, 0).VkCheck("vkBindBufferMemory(GBM upload)");

        void* ptr = null;
        vulkan.vkMapMemory(_vulkan.Device, _uploadMemory, 0, (vulkan.VkDeviceSize)unchecked((nuint)vulkan.VK_WHOLE_SIZE), 0, &ptr).VkCheck("vkMapMemory(GBM upload)");
        _uploadMappedPtr = ptr;
        _uploadHostCoherent = _vulkan.IsMemoryTypeHostCoherent(memType);
    }

    private static void ValidateImportSupport(
        VulkanContext vk, vulkan.VkFormat format, ulong modifier, uint width, uint height, int planeCount)
    {
        var modifiers = new vulkan.VkDrmFormatModifierPropertiesListEXT();
        var formatProperties = new vulkan.VkFormatProperties2 { pNext = &modifiers };
        vulkan.vkGetPhysicalDeviceFormatProperties2(vk.PhysicalDevice, format, &formatProperties);
        var entries = new vulkan.VkDrmFormatModifierPropertiesEXT[modifiers.drmFormatModifierCount];
        fixed (vulkan.VkDrmFormatModifierPropertiesEXT* ptr = entries)
        {
            modifiers.pDrmFormatModifierProperties = ptr;
            vulkan.vkGetPhysicalDeviceFormatProperties2(vk.PhysicalDevice, format, &formatProperties);
        }
        if (!entries.Any(e => (ulong)e.drmFormatModifier == modifier && e.drmFormatModifierPlaneCount == planeCount))
        {
            throw new SwapchainQualificationException("GBM and Vulkan disagree on the modifier memory-plane layout.");
        }

        var modifierInfo = new vulkan.VkPhysicalDeviceImageDrmFormatModifierInfoEXT
        {
            drmFormatModifier = (nuint)modifier,
            sharingMode = vulkan.VK_SHARING_MODE_EXCLUSIVE,
        };
        var externalInfo = new vulkan.VkPhysicalDeviceExternalImageFormatInfo
        {
            pNext = &modifierInfo,
            handleType = vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
        };
        var imageInfo = new vulkan.VkPhysicalDeviceImageFormatInfo2
        {
            pNext = &externalInfo,
            format = format,
            type = vulkan.VK_IMAGE_TYPE_2D,
            tiling = vulkan.VK_IMAGE_TILING_DRM_FORMAT_MODIFIER_EXT,
            usage = vulkan.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | vulkan.VK_IMAGE_USAGE_TRANSFER_DST_BIT,
        };
        var externalProperties = new vulkan.VkExternalImageFormatProperties();
        var imageProperties = new vulkan.VkImageFormatProperties2 { pNext = &externalProperties };
        var result = vulkan.vkGetPhysicalDeviceImageFormatProperties2(vk.PhysicalDevice, &imageInfo, &imageProperties);
        if (result != vulkan.VK_SUCCESS ||
            (externalProperties.externalMemoryProperties.externalMemoryFeatures & vulkan.VK_EXTERNAL_MEMORY_FEATURE_IMPORTABLE_BIT) == 0 ||
            width > imageProperties.imageFormatProperties.maxExtent.width || height > imageProperties.imageFormatProperties.maxExtent.height)
        {
            throw new SwapchainQualificationException("The GBM image parameters do not support Vulkan dma-buf import.");
        }
    }

    private static void RecordImageBarrier(GbmSlot slot, vulkan.VkImageLayout newLayout) =>
        VulkanImageSynchronization.Record(slot.CommandBuffer, slot.Image, ref slot.Layout, newLayout);

    internal static void ValidateMemoryPlane(uint handle, uint firstHandle, uint stride)
    {
        // This importer binds one allocation to the whole image. Separate per-plane allocations
        // need DISJOINT images and plane-specific binding, not plane-0 reuse.
        if (handle == 0 || stride == 0 || handle != firstHandle)
        {
            throw new SwapchainQualificationException("Only GBM memory planes sharing one nonzero GEM handle are supported.");
        }
    }

    private static byte ToByte(float value) => (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);

    private void DestroyUploadResources()
    {
        if (_vulkan.Device != default)
        {
            if (_uploadMappedPtr is not null && _uploadMemory != default)
            {
                vulkan.vkUnmapMemory(_vulkan.Device, _uploadMemory);
                _uploadMappedPtr = null;
            }
            if (_uploadBuffer != default)
            {
                vulkan.vkDestroyBuffer(_vulkan.Device, _uploadBuffer, null);
                _uploadBuffer = default;
            }
            if (_uploadMemory != default)
            {
                vulkan.vkFreeMemory(_vulkan.Device, _uploadMemory, null);
                _uploadMemory = default;
            }
        }
    }

    private void ValidateActiveFrame(in DisplayFrame frame)
    {
        if (!_frameAcquired || !ReferenceEquals(frame.Owner, this) ||
            frame.FrameIndex != _frameCounter || frame.BufferIndex != _activeSlotIndex)
        {
            throw new InvalidOperationException("DisplayFrame does not match the currently acquired GBM swapchain frame.");
        }
    }

    private static void CleanupPartial(
        VulkanContext vk,
        DrmDevice drmDevice,
        libgbm.gbm_device gbmDevice,
        GbmSlot?[] slots)
    {
        if (vk.Device != default)
        {
            _ = vulkan.vkDeviceWaitIdle(vk.Device);
        }

        for (int i = 0; i < slots.Length; i++)
        {
            slots[i]?.DisposeResources(vk, drmDevice);
        }

        if (gbmDevice.Handle != 0)
        {
            libgbm.gbm_device_destroy(gbmDevice);
        }

        vk.Dispose();
    }

    /// <summary>
    /// Waits for GPU idle, destroys all Vulkan objects, removes KMS framebuffers, closes <c>dma-buf</c> and fence FDs,
    /// destroys GBM buffer objects and device, and optionally disposes the underlying <see cref="KmsOutput"/>.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        bool restored = _kmsOutput.RestoreCrtc();
        _disposed = true;
        if (_vulkan.Device != default)
        {
            _ = vulkan.vkDeviceWaitIdle(_vulkan.Device);

            DestroyUploadResources();
        }

        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i]?.DisposeResources(_vulkan, _kmsOutput.Device);
        }

        if (_gbmDevice.Handle != 0)
        {
            libgbm.gbm_device_destroy(_gbmDevice);
            _gbmDevice = default;
        }

        _vulkan.Dispose();

        if (_ownsKmsOutput)
        {
            _kmsOutput.Dispose();
        }
        else if (!restored)
        {
            throw new InvalidOperationException("CRTC restore and disable failed; swapchain resources have been released.");
        }
    }
}
