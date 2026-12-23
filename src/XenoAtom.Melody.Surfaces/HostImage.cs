// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Graphics;
using XenoAtom.Interop;
using static XenoAtom.Interop.vulkan;

namespace XenoAtom.Melody.Surfaces;

/// <summary>An image of Vulkan whose pixels are in a <see cref="SharedMemory"/>. A driver that draws with the CPU, such as llvmpipe, writes right into it.</summary>
internal sealed unsafe class HostImage : IDisposable
{
    /// <summary>The extension of Vulkan that makes this possible.</summary>
    internal const string Extension = "VK_EXT_external_memory_host";

    private const VkExternalMemoryHandleTypeFlags HandleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_HOST_ALLOCATION_BIT_EXT;
    private const VkFormat Format = VK_FORMAT_B8G8R8A8_UNORM; // XR24
    private const VkImageUsageFlags Usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;

    private readonly GraphicsDevice _device;
    private readonly VkDevice _vkDevice;
    private VkImage _image;
    private VkDeviceMemory _allocation;
    private SharedMemory? _memory;

    /// <exception cref="GraphicsException">The driver cannot do it.</exception>
    /// <exception cref="LinuxException">There is not enough memory.</exception>
    internal HostImage(GraphicsDevice device, int width, int height)
    {
        _device = device;
        _vkDevice = new VkDevice(new(device.VulkanInfo.Device));
        try
        {
            CreateImage(width, height);
            var color = new VkImageSubresource { aspectMask = VK_IMAGE_ASPECT_COLOR_BIT };
            vkGetImageSubresourceLayout(_vkDevice, _image, color, out VkSubresourceLayout layout);
            vkGetImageMemoryRequirements(_vkDevice, _image, out VkMemoryRequirements requirements);

            // Vulkan imports whole pages.
            long page = Environment.SystemPageSize;
            _memory = new SharedMemory((long)Math.Max((ulong)requirements.size, (ulong)layout.rowPitch * (ulong)height) + page - 1 & -page);
            BindMemory(requirements.memoryTypeBits);
            Description = _memory.CreateImage(width, height, checked((uint)(ulong)layout.offset), checked((uint)(ulong)layout.rowPitch));
        }
        catch
        {
            _memory?.File.Dispose();
            Dispose();
            throw;
        }
    }

    /// <summary>Gets the image for the display. Its descriptor belongs to the <see cref="SurfaceImages"/>.</summary>
    internal SurfaceImage Description { get; }

    /// <summary>Gets the <c>VkImage</c>.</summary>
    internal nint Handle => _image.Value.Handle;

    /// <summary>Destroys the image. The GPU must have finished with it.</summary>
    public void Dispose()
    {
        vkDestroyImage(_vkDevice, _image, null);
        vkFreeMemory(_vkDevice, _allocation, null);
        _memory?.Dispose();
        _image = default;
        _allocation = default;
    }

    private void CreateImage(int width, int height)
    {
        var host = new VkPhysicalDeviceExternalImageFormatInfo { handleType = HandleType };
        var format = new VkPhysicalDeviceImageFormatInfo2 { pNext = &host, format = Format, type = VK_IMAGE_TYPE_2D, tiling = VK_IMAGE_TILING_LINEAR, usage = Usage };
        var support = new VkExternalImageFormatProperties();
        var properties = new VkImageFormatProperties2 { pNext = &support };
        bool isSupported = _device.EnabledExtensions.Contains(Extension)
            && vkGetPhysicalDeviceImageFormatProperties2(new VkPhysicalDevice(new(_device.VulkanInfo.PhysicalDevice)), &format, &properties) == VK_SUCCESS
            && (support.externalMemoryProperties.externalMemoryFeatures & VK_EXTERNAL_MEMORY_FEATURE_IMPORTABLE_BIT) != 0;
        if (!isSupported) throw new GraphicsException($"{_device.Adapter} cannot draw into shared memory ({Extension}).");

        var external = new VkExternalMemoryImageCreateInfo { handleTypes = HandleType };
        var info = new VkImageCreateInfo
        {
            pNext = &external,
            imageType = VK_IMAGE_TYPE_2D,
            format = Format,
            extent = new VkExtent3D((uint)width, (uint)height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VK_SAMPLE_COUNT_1_BIT,
            tiling = VK_IMAGE_TILING_LINEAR,
            usage = Usage,
            initialLayout = VK_IMAGE_LAYOUT_UNDEFINED,
        };
        Check(vkCreateImage(_vkDevice, info, null, out _image), "create the image");
    }

    private void BindMemory(uint imageTypes)
    {
        var address = (void*)_memory!.Mapping.Address;
        var properties = new VkMemoryHostPointerPropertiesEXT();
        PFN_vkGetMemoryHostPointerPropertiesEXT getProperties = vkGetDeviceProcAddr<PFN_vkGetMemoryHostPointerPropertiesEXT>(_vkDevice);
        Check(getProperties.Value(_vkDevice, HandleType, address, &properties), "look at the shared memory");
        uint types = imageTypes & (uint)properties.memoryTypeBits;
        if (types == 0) throw new GraphicsException($"{_device.Adapter} cannot draw into this shared memory.");

        var host = new VkImportMemoryHostPointerInfoEXT { handleType = HandleType, pHostPointer = address };
        var info = new VkMemoryAllocateInfo { pNext = &host, allocationSize = _memory.Mapping.Length, memoryTypeIndex = (uint)System.Numerics.BitOperations.TrailingZeroCount(types) };
        Check(vkAllocateMemory(_vkDevice, info, null, out _allocation), "import the shared memory");
        Check(vkBindImageMemory(_vkDevice, _image, _allocation, 0), "bind the shared memory");
    }

    private static void Check(VkResult result, string action)
    {
        if (result != VK_SUCCESS) throw new GraphicsException($"Vulkan cannot {action}: {result}.");
    }
}
