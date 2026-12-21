// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Interop;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics.Vulkan;

namespace XenoAtom.Melody.Graphics.Compositor;

/// <summary>
/// Owned zero-copy Vulkan image imported from a client-submitted Linux <c>dma-buf</c> surface
/// (<see cref="SurfaceBackingKind.DmaBuf"/>) for V1b hardware compositor blending/scanout.
/// </summary>
public sealed unsafe class ImportedDmaBufSurface : IDisposable
{
    private readonly VulkanContext _vulkan;
    private readonly OwnedFd _backingFd;
    private vulkan.VkImage _image;
    private vulkan.VkDeviceMemory _memory;
    private bool _disposed;

    internal ImportedDmaBufSurface(
        VulkanContext vulkanContext,
        ClientSurfaceDescriptor descriptor,
        OwnedFd backingFd,
        vulkan.VkImage image,
        vulkan.VkDeviceMemory memory,
        ulong backingSizeBytes)
    {
        _vulkan = vulkanContext;
        Descriptor = descriptor;
        _backingFd = backingFd;
        _image = image;
        _memory = memory;
        BackingSizeBytes = backingSizeBytes;
    }

    /// <summary>Gets the validated client surface metadata.</summary>
    public ClientSurfaceDescriptor Descriptor { get; }

    /// <summary>Gets the imported Vulkan <c>VkImage</c> handle.</summary>
    public vulkan.VkImage Image => _image;

    /// <summary>Gets the imported Vulkan <c>VkDeviceMemory</c> handle.</summary>
    public vulkan.VkDeviceMemory Memory => _memory;

    /// <summary>Gets the kernel-verified <c>dma-buf</c> size in bytes.</summary>
    public ulong BackingSizeBytes { get; }

    /// <summary>
    /// Issues <c>DMA_BUF_IOCTL_SYNC</c> on the underlying <c>dma-buf</c> FD to bracket CPU cache coherency
    /// when a fallback path inspects or copies pixels.
    /// </summary>
    /// <param name="flags">Start/end read/write sync flags.</param>
    /// <returns>The <see cref="LinuxResult"/> returned by the kernel ioctl.</returns>
    public LinuxResult SyncCpuAccess(DmaBufSyncFlags flags)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var lease = _backingFd.Borrow();
        return DmaBuf.Sync(lease.Fd, flags);
    }

    /// <summary>
    /// Destroys the imported <c>VkImage</c>, frees the imported <c>VkDeviceMemory</c>, and closes the retained <c>dma-buf</c> FD.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_vulkan.Device != default)
        {
            if (_image != default)
            {
                vulkan.vkDestroyImage(_vulkan.Device, _image, null);
                _image = default;
            }

            if (_memory != default)
            {
                vulkan.vkFreeMemory(_vulkan.Device, _memory, null);
                _memory = default;
            }
        }

        _backingFd.Dispose();
    }
}

/// <summary>
/// Validates and imports client-submitted Linux <c>dma-buf</c> surfaces into a qualified <see cref="VulkanContext"/>
/// using <c>VK_EXT_image_drm_format_modifier</c> and <c>VK_KHR_external_memory_fd</c>.
/// </summary>
public static unsafe class DmaBufSurfaceImporter
{
    /// <summary>
    /// Validates <paramref name="descriptor"/> and verifies that the target <see cref="VulkanDeviceCapabilities"/>
    /// supports zero-copy <c>dma-buf</c> import for its format and DRM modifier (pure validation, no live GPU needed).
    /// </summary>
    /// <param name="descriptor">Client surface descriptor.</param>
    /// <param name="vulkanCaps">Target Vulkan physical device capability snapshot.</param>
    /// <returns>A <see cref="SurfaceValidationResult"/> describing acceptance or rejection reasons.</returns>
    public static SurfaceValidationResult ValidateForVulkanImport(
        ClientSurfaceDescriptor descriptor,
        VulkanDeviceCapabilities vulkanCaps)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(vulkanCaps);

        if (descriptor.BackingKind != SurfaceBackingKind.DmaBuf)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.InvalidModifier,
                "Surface backing kind is not DmaBuf.");
        }

        var baseValidation = ClientSurfaceValidator.Validate(descriptor);
        if (!baseValidation.IsValid)
        {
            return baseValidation;
        }

        if (!vulkanCaps.EnabledExtensions.Contains(VulkanQualification.ExtExternalMemoryFd) ||
            !vulkanCaps.EnabledExtensions.Contains(VulkanQualification.ExtExternalMemoryDmaBuf) ||
            !vulkanCaps.EnabledExtensions.Contains(VulkanQualification.ExtImageDrmFormatModifier))
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.InvalidModifier,
                $"Vulkan device '{vulkanCaps.DeviceName}' lacks required dma-buf/DRM-modifier import extensions.");
        }

        if (!DrmPixelFormatInfo.TryGetVulkanFormat(descriptor.Format, out _))
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.UnsupportedFormat,
                $"DRM format {DrmPixelFormatInfo.ToFourCcString(descriptor.Format)} has no supported Vulkan mapping.");
        }

        var supportedMods = vulkanCaps.SupportedFormatModifiers.GetModifiersForFormat(descriptor.Format);
        if (!supportedMods.Contains(descriptor.Modifier))
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.InvalidModifier,
                $"Vulkan device '{vulkanCaps.DeviceName}' does not support DRM format {DrmPixelFormatInfo.ToFourCcString(descriptor.Format)} with modifier 0x{descriptor.Modifier:X16}.");
        }

        // Single-allocation import requires all planes to reference the same backing FD index.
        int primaryFdIndex = descriptor.Planes[0].FdIndex;
        for (int i = 1; i < descriptor.Planes.Count; i++)
        {
            if (descriptor.Planes[i].FdIndex != primaryFdIndex)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.InvalidFdIndex,
                    "Disjoint multi-FD dma-buf planes are not supported by the single-allocation compositor importer.");
            }
        }

        return SurfaceValidationResult.Ok(baseValidation.ComputedByteSize);
    }

    /// <summary>
    /// Imports a validated <see cref="SurfaceBackingKind.DmaBuf"/> client surface into <paramref name="vulkanContext"/>
    /// for zero-copy GPU sampling/compositing. Duplicates the backing FD via <c>F_DUPFD_CLOEXEC</c> so ownership
    /// transfers safely to Vulkan without closing the caller's FD on failure.
    /// </summary>
    /// <param name="vulkanContext">Qualified hardware/Venus Vulkan context with <c>vkGetMemoryFdPropertiesKHR</c>.</param>
    /// <param name="descriptor">Validated client surface metadata.</param>
    /// <param name="backingFd">Kernel <c>dma-buf</c> FD (borrowed and duplicated; caller retains ownership of <paramref name="backingFd"/>).</param>
    /// <returns>An owned <see cref="ImportedDmaBufSurface"/>.</returns>
    public static ImportedDmaBufSurface Import(
        VulkanContext vulkanContext,
        ClientSurfaceDescriptor descriptor,
        BorrowedFd backingFd)
    {
        ArgumentNullException.ThrowIfNull(vulkanContext);
        ArgumentNullException.ThrowIfNull(descriptor);

        if (vulkanContext.GetMemoryFdPropertiesKhr.Value is null)
        {
            throw new SwapchainQualificationException("VulkanContext does not have vkGetMemoryFdPropertiesKHR resolved for dma-buf import.");
        }

        // Query kernel backing size via lseek(SEEK_END) and validate descriptor with verified file size.
        var sizeRes = LinuxIO.LSeek(backingFd, 0, SeekWhence.End);
        if (sizeRes.IsError || sizeRes.Value <= 0)
        {
            throw new SwapchainQualificationException($"Failed to query dma-buf backing size via lseek(SEEK_END): {sizeRes.Error}.");
        }

        ulong backingSize = (ulong)sizeRes.Value;
        var verifiedDescriptor = descriptor with { BackingFileSizes = [backingSize] };
        var validation = ValidateForVulkanImport(verifiedDescriptor, vulkanContext.Capabilities);
        if (!validation.IsValid)
        {
            throw new SwapchainQualificationException(
                $"Rejected client dma-buf surface import: {validation.Message}");
        }

        DrmPixelFormatInfo.TryGetVulkanFormat(verifiedDescriptor.Format, out var vkFormat);

        var planeLayouts = new vulkan.VkSubresourceLayout[verifiedDescriptor.Planes.Count];
        for (int i = 0; i < verifiedDescriptor.Planes.Count; i++)
        {
            planeLayouts[i] = new vulkan.VkSubresourceLayout
            {
                offset = (vulkan.VkDeviceSize)verifiedDescriptor.Planes[i].Offset,
                size = 0,
                rowPitch = (vulkan.VkDeviceSize)verifiedDescriptor.Planes[i].Stride,
                arrayPitch = 0,
                depthPitch = 0,
            };
        }

        // Duplicate a retained FD for lifetime sync ioctls and a second FD transferred to Vulkan.
        var retainDup = LinuxIO.Fcntl(backingFd, FcntlCommand.DupFdCloExec, 0);
        if (retainDup.IsError)
        {
            throw new SwapchainQualificationException($"fcntl(F_DUPFD_CLOEXEC) failed for retained dma-buf FD: {retainDup.Error}.");
        }

        OwnedFd retainedFd = new OwnedFd((int)retainDup.Value);
        vulkan.VkImage image = default;
        vulkan.VkDeviceMemory memory = default;

        try
        {
            fixed (vulkan.VkSubresourceLayout* pLayouts = planeLayouts)
            {
                var drmExplicitInfo = new vulkan.VkImageDrmFormatModifierExplicitCreateInfoEXT
                {
                    drmFormatModifier = (nuint)verifiedDescriptor.Modifier,
                    drmFormatModifierPlaneCount = (uint)planeLayouts.Length,
                    pPlaneLayouts = pLayouts,
                };

                var extMemImageInfo = new vulkan.VkExternalMemoryImageCreateInfo
                {
                    pNext = &drmExplicitInfo,
                    handleTypes = vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
                };

                var imageInfo = new vulkan.VkImageCreateInfo
                {
                    pNext = &extMemImageInfo,
                    imageType = vulkan.VK_IMAGE_TYPE_2D,
                    format = vkFormat,
                    extent = new vulkan.VkExtent3D((uint)verifiedDescriptor.Width, (uint)verifiedDescriptor.Height, 1),
                    mipLevels = 1,
                    arrayLayers = 1,
                    samples = vulkan.VK_SAMPLE_COUNT_1_BIT,
                    tiling = vulkan.VK_IMAGE_TILING_DRM_FORMAT_MODIFIER_EXT,
                    usage = vulkan.VK_IMAGE_USAGE_SAMPLED_BIT | vulkan.VK_IMAGE_USAGE_TRANSFER_SRC_BIT,
                    sharingMode = vulkan.VK_SHARING_MODE_EXCLUSIVE,
                    initialLayout = vulkan.VK_IMAGE_LAYOUT_UNDEFINED,
                };

                vulkan.vkCreateImage(vulkanContext.Device, &imageInfo, null, &image).VkCheck("vkCreateImage(Client dma-buf)");
            }

            var dedicatedReqs = new vulkan.VkMemoryDedicatedRequirements();
            var memReqs2 = new vulkan.VkMemoryRequirements2 { pNext = &dedicatedReqs };
            var imgMemReqInfo = new vulkan.VkImageMemoryRequirementsInfo2 { image = image };
            vulkan.vkGetImageMemoryRequirements2(vulkanContext.Device, &imgMemReqInfo, &memReqs2);

            if (backingSize < memReqs2.memoryRequirements.size)
            {
                throw new SwapchainQualificationException(
                    $"Client dma-buf size ({backingSize}) is smaller than Vulkan image requirement ({memReqs2.memoryRequirements.size}).");
            }

            var fdProps = new vulkan.VkMemoryFdPropertiesKHR();
            vulkanContext.GetMemoryFdPropertiesKhr.Value(
                vulkanContext.Device,
                vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
                backingFd.RawFd,
                &fdProps).VkCheck("vkGetMemoryFdPropertiesKHR(Client dma-buf)");

            uint compatibleBits = memReqs2.memoryRequirements.memoryTypeBits & fdProps.memoryTypeBits;
            if (!vulkanContext.TryFindMemoryType(compatibleBits, vulkan.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out uint memTypeIndex) &&
                !vulkanContext.TryFindMemoryType(compatibleBits, 0, out memTypeIndex))
            {
                throw new SwapchainQualificationException("No Vulkan memory type compatible with client dma-buf FD.");
            }

            var importDup = LinuxIO.Fcntl(backingFd, FcntlCommand.DupFdCloExec, 0);
            if (importDup.IsError)
            {
                throw new SwapchainQualificationException($"fcntl(F_DUPFD_CLOEXEC) failed for Vulkan import FD: {importDup.Error}.");
            }

            using var importFdOwner = new OwnedFd((int)importDup.Value);
            var dedicatedAlloc = new vulkan.VkMemoryDedicatedAllocateInfo { image = image };
            var importInfo = new vulkan.VkImportMemoryFdInfoKHR
            {
                pNext = &dedicatedAlloc,
                handleType = vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
                fd = importFdOwner.DangerousGetRawFd(),
            };
            var allocInfo = new vulkan.VkMemoryAllocateInfo
            {
                pNext = &importInfo,
                allocationSize = (vulkan.VkDeviceSize)backingSize,
                memoryTypeIndex = memTypeIndex,
            };

            var allocRc = vulkan.vkAllocateMemory(vulkanContext.Device, &allocInfo, null, &memory);
            if (allocRc != vulkan.VK_SUCCESS)
            {
                throw new SwapchainQualificationException($"vkAllocateMemory(client dma-buf) failed: {allocRc}.");
            }

            _ = importFdOwner.Detach(); // Ownership transferred to Vulkan on VK_SUCCESS.
            vulkan.vkBindImageMemory(vulkanContext.Device, image, memory, 0).VkCheck("vkBindImageMemory(Client dma-buf)");

            return new ImportedDmaBufSurface(vulkanContext, verifiedDescriptor, retainedFd, image, memory, backingSize);
        }
        catch
        {
            if (image != default)
            {
                vulkan.vkDestroyImage(vulkanContext.Device, image, null);
            }

            if (memory != default)
            {
                vulkan.vkFreeMemory(vulkanContext.Device, memory, null);
            }

            retainedFd.Dispose();
            throw;
        }
    }
}
