using System.Diagnostics;
using XenoAtom.Interop;
using XenoAtom.Melody.Graphics.Drm;

namespace XenoAtom.Melody.Graphics.Vulkan;

/// <summary>
/// Cross-host software Vulkan (Lavapipe) swapchain that renders to an offscreen <c>VkImage</c>,
/// transfers via <c>vkCmdCopyImageToBuffer</c> to a host-visible readback staging buffer, invalidates noncoherent
/// mapped memory when required, copies rows via <see cref="PixelBlit"/> into a double-buffered DRM <see cref="DumbBuffer"/>,
/// and presents via Atomic KMS (with <c>drmModeDirtyFB</c> flush and legacy CRTC fallback).
/// Also supports headless/offscreen Vulkan and pure-software diagnostic modes without a DRM node.
/// </summary>
public sealed unsafe class LavapipeDrmSwapchain : IDisplaySwapchain
{
    private readonly VulkanContext? _vulkan;
    private readonly KmsOutput? _kmsOutput;
    private readonly bool _ownsKmsOutput;
    private readonly DumbBuffer[]? _dumbBuffers;
    private readonly byte[]? _softwareFallbackBuffer;
    private readonly byte[]? _softwarePresentedBuffer;
    private readonly int _pageFlipTimeoutMs;
    private readonly int _bufferCount;

    // Vulkan resources (when _vulkan is not null)
    private vulkan.VkImage _colorImage;
    private vulkan.VkDeviceMemory _colorImageMemory;
    private vulkan.VkBuffer _uploadBuffer;
    private vulkan.VkDeviceMemory _uploadMemory;
    private void* _uploadMappedPtr;
    private bool _uploadHostCoherent;
    private vulkan.VkBuffer _readbackBuffer;
    private vulkan.VkDeviceMemory _readbackMemory;
    private void* _readbackMappedPtr;
    private bool _readbackHostCoherent;
    private vulkan.VkCommandBuffer _commandBuffer;
    private vulkan.VkFence _submitFence;
    private vulkan.VkImageLayout _currentImageLayout = vulkan.VK_IMAGE_LAYOUT_UNDEFINED;

    private ulong _frameCounter;
    private int _activeBufferIndex;
    private bool _frameAcquired;
    private bool _commandBufferOpen;
    private bool _hasPresentedFrame;
    private DisplayMetrics _metrics;
    private bool _disposed;
    private bool _faulted;

    private LavapipeDrmSwapchain(
        int width,
        int height,
        DrmPixelFormat format,
        DisplayBackendKind backendKind,
        string backendName,
        string deviceName,
        int refreshHz,
        VulkanContext? vulkanContext,
        KmsOutput? kmsOutput,
        bool ownsKmsOutput,
        DumbBuffer[]? dumbBuffers,
        byte[]? softwareFallbackBuffer,
        int pageFlipTimeoutMs)
    {
        Width = width;
        Height = height;
        PixelFormat = format;
        BackendKind = backendKind;
        _vulkan = vulkanContext;
        _kmsOutput = kmsOutput;
        _ownsKmsOutput = ownsKmsOutput;
        _dumbBuffers = dumbBuffers;
        _softwareFallbackBuffer = softwareFallbackBuffer;
        _softwarePresentedBuffer = softwareFallbackBuffer is null ? null : new byte[softwareFallbackBuffer.Length];
        _pageFlipTimeoutMs = pageFlipTimeoutMs;
        _bufferCount = dumbBuffers?.Length ?? 2;

        _metrics = new DisplayMetrics(
            width,
            height,
            refreshHz,
            backendKind,
            backendName,
            deviceName,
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
    public DisplayBackendKind BackendKind { get; }

    /// <inheritdoc />
    public DisplayMetrics Metrics => _metrics;

    /// <summary>Gets the active <see cref="VulkanContext"/>, or <see langword="null"/> in pure-software headless mode.</summary>
    public VulkanContext? Vulkan => _vulkan;

    /// <summary>Gets the active <see cref="KmsOutput"/>, or <see langword="null"/> in headless mode.</summary>
    public KmsOutput? KmsOutput => _kmsOutput;

    /// <summary>
    /// Creates a Lavapipe + DRM dumb-buffer swapchain presenting onto <paramref name="kmsOutput"/>.
    /// </summary>
    /// <param name="kmsOutput">Target DRM/KMS output.</param>
    /// <param name="options">Optional swapchain options.</param>
    /// <param name="ownsKmsOutput">When <see langword="true"/>, disposing the swapchain also disposes <paramref name="kmsOutput"/>.</param>
    /// <returns>An initialized <see cref="LavapipeDrmSwapchain"/>.</returns>
    public static LavapipeDrmSwapchain CreateDrm(
        KmsOutput kmsOutput,
        DisplaySwapchainOptions? options = null,
        bool ownsKmsOutput = false)
    {
        ArgumentNullException.ThrowIfNull(kmsOutput);
        options ??= new DisplaySwapchainOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.PageFlipTimeoutMs);

        int width = kmsOutput.Width;
        int height = kmsOutput.Height;
        PixelBlit.GetRgbaByteCount(width, height);
        int bufferCount = Math.Max(2, options.BufferCount);
        var format = DrmPixelFormatInfo.IsSupportedForScanout(options.PreferredFormat)
            ? options.PreferredFormat
            : DrmPixelFormat.Xrgb8888;

        var dumbBuffers = new DumbBuffer[bufferCount];
        var vk = VulkanContext.CreateForSoftware(requireCpuDevice: false);
        int createdDumb = 0;

        try
        {
            for (int i = 0; i < bufferCount; i++)
            {
                dumbBuffers[i] = DumbBuffer.Create(kmsOutput.Device, width, height, format);
                createdDumb++;
            }

            var swapchain = new LavapipeDrmSwapchain(
                width,
                height,
                format,
                DisplayBackendKind.LavapipeDrm,
                "Lavapipe/DRM",
                vk.Capabilities.DeviceName,
                kmsOutput.RefreshHz,
                vk,
                kmsOutput,
                ownsKmsOutput,
                dumbBuffers,
                softwareFallbackBuffer: null,
                options.PageFlipTimeoutMs);

            swapchain.InitializeVulkanResources();
            return swapchain;
        }
        catch
        {
            for (int i = 0; i < createdDumb; i++)
            {
                dumbBuffers[i].Dispose();
            }

            vk.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a headless/offscreen Vulkan swapchain (no DRM node required) that executes real Vulkan image transfers
    /// and exposes readback frames via <see cref="TryCopyLastFrameRgba"/>.
    /// </summary>
    /// <param name="width">Offscreen image width in pixels.</param>
    /// <param name="height">Offscreen image height in pixels.</param>
    /// <param name="requireCpuDevice">When <see langword="true"/>, requires a CPU/Lavapipe Vulkan device.</param>
    /// <returns>An initialized headless <see cref="LavapipeDrmSwapchain"/>.</returns>
    public static LavapipeDrmSwapchain CreateHeadlessVulkan(int width, int height, bool requireCpuDevice = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        PixelBlit.GetRgbaByteCount(width, height);

        var vk = VulkanContext.CreateForSoftware(requireCpuDevice);
        try
        {
            var swapchain = new LavapipeDrmSwapchain(
                width,
                height,
                DrmPixelFormat.Abgr8888,
                DisplayBackendKind.LavapipeHeadless,
                "Lavapipe/Headless",
                vk.Capabilities.DeviceName,
                refreshHz: 0,
                vk,
                kmsOutput: null,
                ownsKmsOutput: false,
                dumbBuffers: null,
                softwareFallbackBuffer: null,
                pageFlipTimeoutMs: 0);

            swapchain.InitializeVulkanResources();
            return swapchain;
        }
        catch
        {
            vk.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a pure-software headless swapchain that requires neither DRM nor a native Vulkan loader,
    /// ideal for deterministic CI and host unit testing.
    /// </summary>
    /// <param name="width">Offscreen frame width in pixels.</param>
    /// <param name="height">Offscreen frame height in pixels.</param>
    /// <returns>An initialized software headless <see cref="LavapipeDrmSwapchain"/>.</returns>
    public static LavapipeDrmSwapchain CreateHeadlessSoftware(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        int totalBytes = PixelBlit.GetRgbaByteCount(width, height);

        return new LavapipeDrmSwapchain(
            width,
            height,
            DrmPixelFormat.Abgr8888,
            DisplayBackendKind.SoftwareHeadless,
            "Software/Headless",
            "Melody Software Rasterizer",
            refreshHz: 0,
            vulkanContext: null,
            kmsOutput: null,
            ownsKmsOutput: false,
            dumbBuffers: null,
            softwareFallbackBuffer: new byte[(int)totalBytes],
            pageFlipTimeoutMs: 0);
    }

    /// <inheritdoc />
    public DisplayFrame AcquireFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new InvalidOperationException("The swapchain failed during presentation and must be recreated.");
        }
        if (_frameAcquired)
        {
            throw new InvalidOperationException("A frame is already acquired; call PresentFrame before acquiring the next frame.");
        }

        long now = Stopwatch.GetTimestamp();
        if (_vulkan is not null)
        {
            var fence = _submitFence;
            vulkan.vkWaitForFences(_vulkan.Device, 1, &fence, true, nuint.MaxValue).VkCheck("vkWaitForFences");
            vulkan.vkResetCommandBuffer(_commandBuffer, 0).VkCheck("vkResetCommandBuffer");

            var beginInfo = new vulkan.VkCommandBufferBeginInfo
            {
                flags = vulkan.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT,
            };
            vulkan.vkBeginCommandBuffer(_commandBuffer, &beginInfo).VkCheck("vkBeginCommandBuffer");
            _commandBufferOpen = true;
        }

        _frameAcquired = true;
        return new DisplayFrame(
            _frameCounter,
            _activeBufferIndex,
            Width,
            Height,
            PixelFormat,
            _colorImage,
            now) { Owner = this };
    }

    /// <inheritdoc />
    public void UploadRgbaFrame(in DisplayFrame frame, ReadOnlySpan<byte> rgbaPixels, int srcStride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateActiveFrame(in frame);

        int rowBytes = checked(Width * 4);
        int byteCount = checked(rowBytes * Height);

        if (_vulkan is null)
        {
            PixelBlit.CopyRows(rgbaPixels, srcStride, _softwareFallbackBuffer!, rowBytes, rowBytes, Height);
            return;
        }

        var stagingSpan = new Span<byte>(_uploadMappedPtr, byteCount);
        PixelBlit.CopyRows(rgbaPixels, srcStride, stagingSpan, rowBytes, rowBytes, Height);

        if (!_uploadHostCoherent)
        {
            var range = new vulkan.VkMappedMemoryRange
            {
                memory = _uploadMemory,
                offset = 0,
                size = (vulkan.VkDeviceSize)unchecked((nuint)vulkan.VK_WHOLE_SIZE),
            };
            vulkan.vkFlushMappedMemoryRanges(_vulkan.Device, 1, &range).VkCheck("vkFlushMappedMemoryRanges");
        }

        RecordImageBarrier(vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);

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
            _commandBuffer,
            _uploadBuffer,
            _colorImage,
            vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            1,
            &region);

        _currentImageLayout = vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    }

    /// <inheritdoc />
    public void ClearFrame(in DisplayFrame frame, float r, float g, float b, float a)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateActiveFrame(in frame);

        if (_vulkan is null)
        {
            byte rb = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
            byte gb = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
            byte bb = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
            byte ab = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            var dst = _softwareFallbackBuffer!;
            for (int i = 0; i < dst.Length; i += 4)
            {
                dst[i] = rb;
                dst[i + 1] = gb;
                dst[i + 2] = bb;
                dst[i + 3] = ab;
            }

            return;
        }

        RecordImageBarrier(vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);

        var clearColor = new vulkan.VkClearColorValue(r, g, b, a);
        var subresourceRange = new vulkan.VkImageSubresourceRange
        {
            aspectMask = vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
            baseMipLevel = 0,
            levelCount = 1,
            baseArrayLayer = 0,
            layerCount = 1,
        };

        vulkan.vkCmdClearColorImage(
            _commandBuffer,
            _colorImage,
            vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            &clearColor,
            1,
            &subresourceRange);

        _currentImageLayout = vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    }

    /// <inheritdoc />
    public void PresentFrame(in DisplayFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateActiveFrame(in frame);

        long copiedBytes = 0;
        int rowBytes = checked(Width * 4);
        int byteCount = checked(rowBytes * Height);

        try
        {
            if (_vulkan is not null)
            {
                RecordImageBarrier(vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);

                var copyRegion = new vulkan.VkBufferImageCopy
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

                vulkan.vkCmdCopyImageToBuffer(
                    _commandBuffer,
                    _colorImage,
                    vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    _readbackBuffer,
                    1,
                    &copyRegion);

                _currentImageLayout = vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;

                // Host-read barrier ensuring transferred writes are visible to CPU readback.
                var memBarrier = new vulkan.VkMemoryBarrier
                {
                    srcAccessMask = vulkan.VK_ACCESS_TRANSFER_WRITE_BIT,
                    dstAccessMask = vulkan.VK_ACCESS_HOST_READ_BIT,
                };
                vulkan.vkCmdPipelineBarrier(
                    _commandBuffer,
                    vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT,
                    vulkan.VK_PIPELINE_STAGE_HOST_BIT,
                    0,
                    1,
                    &memBarrier,
                    0,
                    null,
                    0,
                    null);

                vulkan.vkEndCommandBuffer(_commandBuffer).VkCheck("vkEndCommandBuffer");
                _commandBufferOpen = false;

                var cmdBuf = _commandBuffer;
                var submitInfo = new vulkan.VkSubmitInfo
                {
                    commandBufferCount = 1,
                    pCommandBuffers = &cmdBuf,
                };
                var fence = _submitFence;
                // Reset only when a fully recorded submission is ready. A failed submit faults the
                // swapchain, so the next acquire never waits forever on an unsignaled fence.
                vulkan.vkResetFences(_vulkan.Device, 1, &fence).VkCheck("vkResetFences");
                vulkan.vkQueueSubmit(_vulkan.Queue, 1, &submitInfo, _submitFence).VkCheck("vkQueueSubmit");
                vulkan.vkWaitForFences(_vulkan.Device, 1, &fence, true, nuint.MaxValue).VkCheck("vkWaitForFences(present)");

                if (!_readbackHostCoherent)
                {
                    var range = new vulkan.VkMappedMemoryRange
                    {
                        memory = _readbackMemory,
                        offset = 0,
                        size = (vulkan.VkDeviceSize)unchecked((nuint)vulkan.VK_WHOLE_SIZE),
                    };
                    vulkan.vkInvalidateMappedMemoryRanges(_vulkan.Device, 1, &range).VkCheck("vkInvalidateMappedMemoryRanges");
                }

                copiedBytes = byteCount;

                if (_kmsOutput is not null && _dumbBuffers is not null)
                {
                    var backBuffer = _dumbBuffers[_activeBufferIndex];
                    var srcSpan = new ReadOnlySpan<byte>(_readbackMappedPtr, byteCount);
                    copiedBytes = PixelBlit.CopyRgba8ToFormat(
                        srcSpan,
                        rowBytes,
                        backBuffer.Pixels,
                        backBuffer.Pitch,
                        Width,
                        Height,
                        backBuffer.Format);

                    _kmsOutput.PresentFramebuffer(
                        backBuffer.FramebufferId,
                        inFenceFd: -1,
                        out int outFenceFd,
                        _pageFlipTimeoutMs);

                    if (outFenceFd >= 0)
                    {
                        using var unusedOutFence = new XenoAtom.Linux.OwnedFd(outFenceFd);
                    }
                }
            }
            else
            {
                _softwareFallbackBuffer!.CopyTo(_softwarePresentedBuffer!, 0);
                copiedBytes = byteCount;
            }

            _hasPresentedFrame = true;
            _frameCounter++;
            _activeBufferIndex = (_activeBufferIndex + 1) % _bufferCount;

            long endTs = Stopwatch.GetTimestamp();
            double elapsedMs = (endTs - frame.AcquireTimestamp) * 1000.0 / Stopwatch.Frequency;
            _metrics = _metrics with
            {
                FrameCount = _frameCounter,
                LastFrameTimeMs = elapsedMs,
                CopiedBytes = copiedBytes,
            };
        }
        catch
        {
            _faulted = true;
            _hasPresentedFrame = false;
            throw;
        }
        finally
        {
            _frameAcquired = false;
            if (_commandBufferOpen && _vulkan is not null)
            {
                _ = vulkan.vkEndCommandBuffer(_commandBuffer);
                _commandBufferOpen = false;
            }
        }
    }

    /// <inheritdoc />
    public bool TryCopyLastFrameRgba(Span<byte> destinationRgba)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_hasPresentedFrame)
        {
            return false;
        }

        int required = checked(Width * Height * 4);
        if (destinationRgba.Length < required)
        {
            throw new ArgumentException($"Destination buffer ({destinationRgba.Length} bytes) must be at least {required} bytes.", nameof(destinationRgba));
        }

        if (_vulkan is not null && _readbackMappedPtr is not null)
        {
            new ReadOnlySpan<byte>(_readbackMappedPtr, required).CopyTo(destinationRgba);
            return true;
        }

        if (_softwarePresentedBuffer is not null)
        {
            _softwarePresentedBuffer.AsSpan(0, required).CopyTo(destinationRgba);
            return true;
        }

        return false;
    }

    private void InitializeVulkanResources()
    {
        var vk = _vulkan!;
        ulong bufferSize = (ulong)PixelBlit.GetRgbaByteCount(Width, Height);

        try
        {
            // 1. Offscreen RGBA8 color image
            var imageInfo = new vulkan.VkImageCreateInfo
            {
                imageType = vulkan.VK_IMAGE_TYPE_2D,
                format = vulkan.VK_FORMAT_R8G8B8A8_UNORM,
                extent = new vulkan.VkExtent3D((uint)Width, (uint)Height, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = vulkan.VK_SAMPLE_COUNT_1_BIT,
                tiling = vulkan.VK_IMAGE_TILING_OPTIMAL,
                usage = vulkan.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT |
                        vulkan.VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                        vulkan.VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                sharingMode = vulkan.VK_SHARING_MODE_EXCLUSIVE,
                initialLayout = vulkan.VK_IMAGE_LAYOUT_UNDEFINED,
            };

            vulkan.VkImage img = default;
            vulkan.vkCreateImage(vk.Device, &imageInfo, null, &img).VkCheck("vkCreateImage");
            _colorImage = img;

            vulkan.VkMemoryRequirements imgReqs = default;
            vulkan.vkGetImageMemoryRequirements(vk.Device, _colorImage, &imgReqs);

            if (!vk.TryFindMemoryType(imgReqs.memoryTypeBits, vulkan.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out uint imgMemType) &&
                !vk.TryFindMemoryType(imgReqs.memoryTypeBits, 0, out imgMemType))
            {
                throw new InvalidOperationException("No compatible Vulkan memory type found for offscreen color image.");
            }

            var imgAlloc = new vulkan.VkMemoryAllocateInfo
            {
                allocationSize = imgReqs.size,
                memoryTypeIndex = imgMemType,
            };

            vulkan.VkDeviceMemory imgMem = default;
            vulkan.vkAllocateMemory(vk.Device, &imgAlloc, null, &imgMem).VkCheck("vkAllocateMemory(image)");
            _colorImageMemory = imgMem;
            vulkan.vkBindImageMemory(vk.Device, _colorImage, _colorImageMemory, 0).VkCheck("vkBindImageMemory");

            // 2. Host-visible upload staging buffer
            CreateStagingBuffer(
                vk,
                bufferSize,
                vulkan.VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
                preferCached: false,
                out _uploadBuffer,
                out _uploadMemory,
                out _uploadMappedPtr,
                out _uploadHostCoherent);

            // 3. Host-visible readback staging buffer (prefer HOST_CACHED for fast CPU row reads)
            CreateStagingBuffer(
                vk,
                bufferSize,
                vulkan.VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                preferCached: true,
                out _readbackBuffer,
                out _readbackMemory,
                out _readbackMappedPtr,
                out _readbackHostCoherent);

            // 4. Command buffer and submission fence (initially signaled for first AcquireFrame wait)
            var cmdAllocInfo = new vulkan.VkCommandBufferAllocateInfo
            {
                commandPool = vk.CommandPool,
                level = vulkan.VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                commandBufferCount = 1,
            };

            vulkan.VkCommandBuffer cmdBuf = default;
            vulkan.vkAllocateCommandBuffers(vk.Device, &cmdAllocInfo, &cmdBuf).VkCheck("vkAllocateCommandBuffers");
            _commandBuffer = cmdBuf;

            var fenceInfo = new vulkan.VkFenceCreateInfo
            {
                flags = vulkan.VK_FENCE_CREATE_SIGNALED_BIT,
            };

            vulkan.VkFence fence = default;
            vulkan.vkCreateFence(vk.Device, &fenceInfo, null, &fence).VkCheck("vkCreateFence");
            _submitFence = fence;
        }
        catch
        {
            DestroyVulkanResources();
            throw;
        }
    }

    private static void CreateStagingBuffer(
        VulkanContext vk,
        ulong size,
        vulkan.VkBufferUsageFlags usage,
        bool preferCached,
        out vulkan.VkBuffer buffer,
        out vulkan.VkDeviceMemory memory,
        out void* mappedPtr,
        out bool hostCoherent)
    {
        buffer = default;
        memory = default;
        mappedPtr = null;
        hostCoherent = false;

        var bufInfo = new vulkan.VkBufferCreateInfo
        {
            size = (vulkan.VkDeviceSize)size,
            usage = usage,
            sharingMode = vulkan.VK_SHARING_MODE_EXCLUSIVE,
        };

        vulkan.VkBuffer localBuf = default;
        vulkan.vkCreateBuffer(vk.Device, &bufInfo, null, &localBuf).VkCheck("vkCreateBuffer");

        vulkan.VkDeviceMemory localMem = default;
        try
        {
            vulkan.VkMemoryRequirements reqs = default;
            vulkan.vkGetBufferMemoryRequirements(vk.Device, localBuf, &reqs);

            uint memTypeIndex = 0;
            bool found = preferCached &&
                         vk.TryFindMemoryType(
                             reqs.memoryTypeBits,
                             vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | vulkan.VK_MEMORY_PROPERTY_HOST_CACHED_BIT | vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                             out memTypeIndex);

            if (!found && preferCached)
            {
                found = vk.TryFindMemoryType(
                    reqs.memoryTypeBits,
                    vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | vulkan.VK_MEMORY_PROPERTY_HOST_CACHED_BIT,
                    out memTypeIndex);
            }

            if (!found)
            {
                found = vk.TryFindMemoryType(
                    reqs.memoryTypeBits,
                    vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                    out memTypeIndex);
            }

            if (!found)
            {
                found = vk.TryFindMemoryType(
                    reqs.memoryTypeBits,
                    vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT,
                    out memTypeIndex);
            }

            if (!found)
            {
                throw new InvalidOperationException("No host-visible Vulkan memory type available for staging buffer.");
            }

            var allocInfo = new vulkan.VkMemoryAllocateInfo
            {
                allocationSize = reqs.size,
                memoryTypeIndex = memTypeIndex,
            };

            vulkan.vkAllocateMemory(vk.Device, &allocInfo, null, &localMem).VkCheck("vkAllocateMemory(staging)");
            vulkan.vkBindBufferMemory(vk.Device, localBuf, localMem, 0).VkCheck("vkBindBufferMemory");

            void* ptr = null;
            vulkan.vkMapMemory(vk.Device, localMem, 0, (vulkan.VkDeviceSize)unchecked((nuint)vulkan.VK_WHOLE_SIZE), 0, &ptr).VkCheck("vkMapMemory");

            buffer = localBuf;
            memory = localMem;
            mappedPtr = ptr;
            hostCoherent = vk.IsMemoryTypeHostCoherent(memTypeIndex);
        }
        catch
        {
            if (localBuf != default)
            {
                vulkan.vkDestroyBuffer(vk.Device, localBuf, null);
            }
            if (localMem != default)
            {
                vulkan.vkFreeMemory(vk.Device, localMem, null);
            }

            throw;
        }
    }

    private void RecordImageBarrier(vulkan.VkImageLayout newLayout) =>
        VulkanImageSynchronization.Record(_commandBuffer, _colorImage, ref _currentImageLayout, newLayout);

    private void ValidateActiveFrame(in DisplayFrame frame)
    {
        if (!_frameAcquired || !ReferenceEquals(frame.Owner, this) ||
            frame.FrameIndex != _frameCounter || frame.BufferIndex != _activeBufferIndex)
        {
            throw new InvalidOperationException("DisplayFrame does not match the currently acquired swapchain frame.");
        }
    }

    private void DestroyVulkanResources()
    {
        if (_vulkan is null || _vulkan.Device == default)
        {
            return;
        }

        var dev = _vulkan.Device;
        _ = vulkan.vkDeviceWaitIdle(dev);

        if (_commandBuffer != default)
        {
            var command = _commandBuffer;
            vulkan.vkFreeCommandBuffers(dev, _vulkan.CommandPool, 1, &command);
            _commandBuffer = default;
        }
        if (_submitFence != default)
        {
            vulkan.vkDestroyFence(dev, _submitFence, null);
            _submitFence = default;
        }

        if (_readbackMappedPtr is not null && _readbackMemory != default)
        {
            vulkan.vkUnmapMemory(dev, _readbackMemory);
            _readbackMappedPtr = null;
        }

        if (_readbackBuffer != default)
        {
            vulkan.vkDestroyBuffer(dev, _readbackBuffer, null);
            _readbackBuffer = default;
        }

        if (_readbackMemory != default)
        {
            vulkan.vkFreeMemory(dev, _readbackMemory, null);
            _readbackMemory = default;
        }

        if (_uploadMappedPtr is not null && _uploadMemory != default)
        {
            vulkan.vkUnmapMemory(dev, _uploadMemory);
            _uploadMappedPtr = null;
        }

        if (_uploadBuffer != default)
        {
            vulkan.vkDestroyBuffer(dev, _uploadBuffer, null);
            _uploadBuffer = default;
        }

        if (_uploadMemory != default)
        {
            vulkan.vkFreeMemory(dev, _uploadMemory, null);
            _uploadMemory = default;
        }

        if (_colorImage != default)
        {
            vulkan.vkDestroyImage(dev, _colorImage, null);
            _colorImage = default;
        }

        if (_colorImageMemory != default)
        {
            vulkan.vkFreeMemory(dev, _colorImageMemory, null);
            _colorImageMemory = default;
        }
    }

    /// <summary>
    /// Releases all Vulkan objects, dumb buffers, and optionally the underlying <see cref="KmsOutput"/>.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        bool restored = _kmsOutput?.RestoreCrtc() ?? true;
        _disposed = true;
        DestroyVulkanResources();
        _vulkan?.Dispose();

        if (_dumbBuffers is not null)
        {
            for (int i = 0; i < _dumbBuffers.Length; i++)
            {
                _dumbBuffers[i]?.Dispose();
            }
        }

        if (_ownsKmsOutput)
        {
            _kmsOutput?.Dispose();
        }
        else if (!restored)
        {
            throw new InvalidOperationException("CRTC restore and disable failed; swapchain resources have been released.");
        }
    }
}
