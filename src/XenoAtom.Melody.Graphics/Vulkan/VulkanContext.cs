using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Interop;
using XenoAtom.Melody.Graphics.Drm;

namespace XenoAtom.Melody.Graphics.Vulkan;

/// <summary>
/// Owned RAII wrapper around a Vulkan instance, physical device, logical device, graphics/transfer queue,
/// command pool, and optional external-memory / external-semaphore extension dispatch pointers.
/// </summary>
public sealed unsafe class VulkanContext : IDisposable
{
    private vulkan.VkInstance _instance;
    private vulkan.VkPhysicalDevice _physicalDevice;
    private vulkan.VkDevice _device;
    private vulkan.VkQueue _queue;
    private vulkan.VkCommandPool _commandPool;
    private bool _disposed;

    private VulkanContext(
        vulkan.VkInstance instance,
        vulkan.VkPhysicalDevice physicalDevice,
        vulkan.VkDevice device,
        vulkan.VkQueue queue,
        uint queueFamilyIndex,
        vulkan.VkCommandPool commandPool,
        VulkanDeviceCapabilities capabilities,
        vulkan.VkPhysicalDeviceMemoryProperties memoryProperties,
        ulong nonCoherentAtomSize,
        vulkan.PFN_vkGetMemoryFdPropertiesKHR getMemoryFdProperties,
        vulkan.PFN_vkGetSemaphoreFdKHR getSemaphoreFd)
    {
        _instance = instance;
        _physicalDevice = physicalDevice;
        _device = device;
        _queue = queue;
        QueueFamilyIndex = queueFamilyIndex;
        _commandPool = commandPool;
        Capabilities = capabilities;
        MemoryProperties = memoryProperties;
        NonCoherentAtomSize = nonCoherentAtomSize == 0 ? 1UL : nonCoherentAtomSize;
        GetMemoryFdPropertiesKhr = getMemoryFdProperties;
        GetSemaphoreFdKhr = getSemaphoreFd;
    }

    /// <summary>Gets the Vulkan instance handle.</summary>
    public vulkan.VkInstance Instance => _instance;

    /// <summary>Gets the selected Vulkan physical device handle.</summary>
    public vulkan.VkPhysicalDevice PhysicalDevice => _physicalDevice;

    /// <summary>Gets the Vulkan logical device handle.</summary>
    public vulkan.VkDevice Device => _device;

    /// <summary>Gets the selected graphics/transfer queue handle.</summary>
    public vulkan.VkQueue Queue => _queue;

    /// <summary>Gets the queue family index for <see cref="Queue"/>.</summary>
    public uint QueueFamilyIndex { get; }

    /// <summary>Gets the resettable command pool bound to <see cref="QueueFamilyIndex"/>.</summary>
    public vulkan.VkCommandPool CommandPool => _commandPool;

    /// <summary>Gets the probed capability snapshot of <see cref="PhysicalDevice"/>.</summary>
    public VulkanDeviceCapabilities Capabilities { get; }

    /// <summary>Gets the physical device memory properties.</summary>
    public vulkan.VkPhysicalDeviceMemoryProperties MemoryProperties { get; }

    /// <summary>Gets <c>VkPhysicalDeviceLimits.nonCoherentAtomSize</c> for mapped memory flush/invalidate alignment.</summary>
    public ulong NonCoherentAtomSize { get; }

    /// <summary>Gets the device function pointer for <c>vkGetMemoryFdPropertiesKHR</c>, if enabled.</summary>
    public vulkan.PFN_vkGetMemoryFdPropertiesKHR GetMemoryFdPropertiesKhr { get; }

    /// <summary>Gets the device function pointer for <c>vkGetSemaphoreFdKHR</c>, if enabled.</summary>
    public vulkan.PFN_vkGetSemaphoreFdKHR GetSemaphoreFdKhr { get; }

    /// <summary>
    /// Creates a Vulkan context preferring a CPU/software physical device (Lavapipe / llvmpipe),
    /// with fallback to any graphics+transfer capable Vulkan physical device if no CPU device is available.
    /// </summary>
    /// <param name="requireCpuDevice">When <see langword="true"/>, fails if no <c>VK_PHYSICAL_DEVICE_TYPE_CPU</c> device is present.</param>
    /// <returns>An initialized <see cref="VulkanContext"/>.</returns>
    public static VulkanContext CreateForSoftware(bool requireCpuDevice = false)
    {
        var instance = CreateInstance("XenoAtom.Melody.Lavapipe");
        try
        {
            var devices = EnumeratePhysicalDevices(instance);
            if (devices.Length == 0)
            {
                throw new InvalidOperationException("No Vulkan physical devices were enumerated.");
            }

            vulkan.VkPhysicalDevice chosen = default;
            VulkanDeviceCapabilities? chosenCaps = null;
            uint chosenQueueFamily = 0;

            // Pass 1: prefer CPU/Lavapipe device.
            foreach (var phys in devices)
            {
                if (!TryFindGraphicsQueueFamily(phys, out uint qf))
                {
                    continue;
                }

                var caps = QueryDeviceCapabilities(phys);
                if (caps.DeviceType == vulkan.VK_PHYSICAL_DEVICE_TYPE_CPU)
                {
                    chosen = phys;
                    chosenCaps = caps;
                    chosenQueueFamily = qf;
                    if (caps.DeviceName.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
                        caps.DeviceName.Contains("lavapipe", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
            }

            // Pass 2: fallback to any graphics+transfer device when CPU device is not strictly required.
            if (chosenCaps is null && !requireCpuDevice)
            {
                foreach (var phys in devices)
                {
                    if (!TryFindGraphicsQueueFamily(phys, out uint qf))
                    {
                        continue;
                    }

                    chosen = phys;
                    chosenCaps = QueryDeviceCapabilities(phys);
                    chosenQueueFamily = qf;
                    break;
                }
            }

            if (chosenCaps is null)
            {
                throw new InvalidOperationException(
                    requireCpuDevice
                        ? "No CPU/Lavapipe Vulkan physical device was found."
                        : "No graphics-capable Vulkan physical device was found.");
            }

            return CreateLogicalContext(instance, chosen, chosenQueueFamily, chosenCaps, Array.Empty<string>());
        }
        catch
        {
            vulkan.vkDestroyInstance(instance, null);
            throw;
        }
    }

    /// <summary>
    /// Creates a Vulkan context matched to <paramref name="drmNode"/> and qualified for zero-copy GBM/Venus scanout.
    /// Throws <see cref="SwapchainQualificationException"/> if no physical device passes <see cref="VulkanQualification"/>.
    /// </summary>
    /// <param name="drmNode">Target DRM primary node.</param>
    /// <param name="kmsPlaneFormats">KMS primary plane format/modifier set.</param>
    /// <param name="kmsSupportsAtomic">Whether atomic KMS is active.</param>
    /// <param name="kmsSupportsInFence">Whether KMS <c>IN_FENCE_FD</c> is available.</param>
    /// <param name="policy">Optional qualification policy.</param>
    /// <param name="qualification">Receives the passing <see cref="VulkanQualificationResult"/>.</param>
    /// <returns>An initialized <see cref="VulkanContext"/> with external memory, dma-buf, DRM modifier, and sync_fd extensions enabled.</returns>
    public static VulkanContext CreateForQualifiedDrm(
        DrmNodeInfo drmNode,
        DrmFormatModifierSet kmsPlaneFormats,
        bool kmsSupportsAtomic,
        bool kmsSupportsInFence,
        VulkanQualificationPolicy? policy,
        out VulkanQualificationResult qualification)
    {
        ArgumentNullException.ThrowIfNull(drmNode);
        ArgumentNullException.ThrowIfNull(kmsPlaneFormats);

        var instance = CreateInstance("XenoAtom.Melody.GbmVulkan");
        try
        {
            var devices = EnumeratePhysicalDevices(instance);
            var aggregatedReasons = new List<string>();

            foreach (var phys in devices)
            {
                if (!TryFindGraphicsQueueFamily(phys, out uint qf))
                {
                    continue;
                }

                var caps = QueryDeviceCapabilities(phys);
                var result = VulkanQualification.Evaluate(
                    drmNode,
                    kmsPlaneFormats,
                    kmsSupportsAtomic,
                    kmsSupportsInFence,
                    caps,
                    policy);

                if (result.IsQualifiedForGbm)
                {
                    qualification = result;
                    var requiredExtensions = new List<string>(6)
                    {
                        VulkanQualification.ExtExternalMemoryFd,
                        VulkanQualification.ExtExternalMemoryDmaBuf,
                        VulkanQualification.ExtImageDrmFormatModifier,
                        VulkanQualification.ExtQueueFamilyForeign,
                        VulkanQualification.ExtImageFormatList,
                    };

                    if ((policy?.RequireExplicitSyncFence ?? true) ||
                        caps.EnabledExtensions.Contains(VulkanQualification.ExtExternalSemaphoreFd))
                    {
                        requiredExtensions.Add(VulkanQualification.ExtExternalSemaphoreFd);
                    }

                    return CreateLogicalContext(instance, phys, qf, caps, requiredExtensions.ToArray());
                }

                foreach (string reason in result.FailureReasons)
                {
                    aggregatedReasons.Add($"[{caps.DeviceName}] {reason}");
                }
            }

            if (aggregatedReasons.Count == 0)
            {
                aggregatedReasons.Add("No graphics-capable Vulkan physical devices were found.");
            }

            throw new SwapchainQualificationException(
                $"No Vulkan physical device qualified for GBM/Venus scanout on '{drmNode.DevicePath}'.",
                aggregatedReasons);
        }
        catch
        {
            vulkan.vkDestroyInstance(instance, null);
            throw;
        }
    }

    /// <summary>
    /// Enumerates all graphics-capable Vulkan physical devices and captures their capability snapshots
    /// without creating a logical device. Returns an empty list if no Vulkan loader or ICD is available.
    /// </summary>
    /// <returns>Read-only list of discovered <see cref="VulkanDeviceCapabilities"/>.</returns>
    public static IReadOnlyList<VulkanDeviceCapabilities> ProbePhysicalDevices()
    {
        vulkan.VkInstance instance = default;
        try
        {
            instance = CreateInstance("XenoAtom.Melody.Probe");
            var devices = EnumeratePhysicalDevices(instance);
            var list = new List<VulkanDeviceCapabilities>(devices.Length);
            foreach (var phys in devices)
            {
                if (!TryFindGraphicsQueueFamily(phys, out _))
                {
                    continue;
                }

                list.Add(QueryDeviceCapabilities(phys));
            }

            return list;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or vulkan.VulkanException)
        {
            return Array.Empty<VulkanDeviceCapabilities>();
        }
        finally
        {
            if (instance != default)
            {
                vulkan.vkDestroyInstance(instance, null);
            }
        }
    }

    /// <summary>
    /// Finds a memory type index matching <paramref name="typeFilter"/> and all required <paramref name="properties"/>.
    /// </summary>
    /// <param name="typeFilter">Bitmask of candidate memory type indices.</param>
    /// <param name="properties">Required <see cref="vulkan.VkMemoryPropertyFlags"/>.</param>
    /// <param name="memoryTypeIndex">Receives the matched index.</param>
    /// <returns><see langword="true"/> if a matching memory type exists; otherwise <see langword="false"/>.</returns>
    public bool TryFindMemoryType(
        uint typeFilter,
        vulkan.VkMemoryPropertyFlags properties,
        out uint memoryTypeIndex)
    {
        for (uint i = 0; i < MemoryProperties.memoryTypeCount; i++)
        {
            if ((typeFilter & (1u << (int)i)) != 0 &&
                (MemoryProperties.memoryTypes[(int)i].propertyFlags & properties) == properties)
            {
                memoryTypeIndex = i;
                return true;
            }
        }

        memoryTypeIndex = 0;
        return false;
    }

    /// <summary>
    /// Returns whether the specified memory type index is host-coherent (<c>VK_MEMORY_PROPERTY_HOST_COHERENT_BIT</c>).
    /// </summary>
    /// <param name="memoryTypeIndex">Vulkan memory type index.</param>
    /// <returns><see langword="true"/> if host-coherent; otherwise <see langword="false"/>.</returns>
    public bool IsMemoryTypeHostCoherent(uint memoryTypeIndex) =>
        memoryTypeIndex < MemoryProperties.memoryTypeCount &&
        (MemoryProperties.memoryTypes[(int)memoryTypeIndex].propertyFlags & vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;

    private static vulkan.VkInstance CreateInstance(string appName)
    {
        byte[] appNameBytes = Encoding.UTF8.GetBytes(appName + "\0");
        byte[] engineNameBytes = "XenoAtom.Melody\0"u8.ToArray();

        fixed (byte* pApp = appNameBytes)
        fixed (byte* pEngine = engineNameBytes)
        {
            var appInfo = new vulkan.VkApplicationInfo
            {
                pApplicationName = pApp,
                applicationVersion = new vulkan.VkVersion(0, 1, 0),
                pEngineName = pEngine,
                engineVersion = new vulkan.VkVersion(0, 1, 0),
                apiVersion = vulkan.VK_API_VERSION_1_1,
            };

            var createInfo = new vulkan.VkInstanceCreateInfo
            {
                pApplicationInfo = &appInfo,
            };

            vulkan.VkInstance instance = default;
            vulkan.vkCreateInstance(&createInfo, null, &instance).VkCheck("vkCreateInstance");
            return instance;
        }
    }

    private static vulkan.VkPhysicalDevice[] EnumeratePhysicalDevices(vulkan.VkInstance instance) =>
        EnumeratePhysicalDevices(instance, &EnumeratePhysicalDevicesNative);

    private static vulkan.VkResult EnumeratePhysicalDevicesNative(
        vulkan.VkInstance instance, uint* count, vulkan.VkPhysicalDevice* devices) =>
        vulkan.vkEnumeratePhysicalDevices(instance, count, devices);

    internal static vulkan.VkPhysicalDevice[] EnumeratePhysicalDevices(
        vulkan.VkInstance instance,
        delegate* managed<vulkan.VkInstance, uint*, vulkan.VkPhysicalDevice*, vulkan.VkResult> enumerate)
    {
        // The device count can change between the two calls (for example during hotplug).
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint count = 0;
            enumerate(instance, &count, null).VkCheck("vkEnumeratePhysicalDevices(count)");
            if (count == 0)
            {
                return Array.Empty<vulkan.VkPhysicalDevice>();
            }

            var devices = new vulkan.VkPhysicalDevice[count];
            vulkan.VkResult result;
            fixed (vulkan.VkPhysicalDevice* pDevices = devices)
            {
                result = enumerate(instance, &count, pDevices);
            }
            if (result == vulkan.VK_INCOMPLETE)
            {
                continue;
            }
            result.VkCheck("vkEnumeratePhysicalDevices");
            Array.Resize(ref devices, checked((int)count));
            return devices;
        }

        throw new InvalidOperationException("Vulkan physical device enumeration did not stabilize.");
    }

    private static bool TryFindGraphicsQueueFamily(vulkan.VkPhysicalDevice phys, out uint queueFamilyIndex)
    {
        vulkan.VkPhysicalDeviceProperties deviceProperties = default;
        vulkan.vkGetPhysicalDeviceProperties(phys, &deviceProperties);
        if (deviceProperties.apiVersion < vulkan.VK_API_VERSION_1_1)
        {
            queueFamilyIndex = 0;
            return false;
        }
        uint count = 0;
        vulkan.vkGetPhysicalDeviceQueueFamilyProperties(phys, &count, null);
        if (count == 0)
        {
            queueFamilyIndex = 0;
            return false;
        }

        var props = new vulkan.VkQueueFamilyProperties[count];
        fixed (vulkan.VkQueueFamilyProperties* pProps = props)
        {
            vulkan.vkGetPhysicalDeviceQueueFamilyProperties(phys, &count, pProps);
        }

        for (uint i = 0; i < count; i++)
        {
            if (props[i].queueCount > 0 && (props[i].queueFlags & vulkan.VK_QUEUE_GRAPHICS_BIT) != 0)
            {
                queueFamilyIndex = i;
                return true;
            }
        }

        queueFamilyIndex = 0;
        return false;
    }

    private static VulkanDeviceCapabilities QueryDeviceCapabilities(vulkan.VkPhysicalDevice phys)
    {
        var extensions = QueryDeviceExtensions(phys);
        bool hasDrmExt = extensions.Contains(VulkanQualification.ExtPhysicalDeviceDrm);

        var drmProps = new vulkan.VkPhysicalDeviceDrmPropertiesEXT();
        var props2 = new vulkan.VkPhysicalDeviceProperties2
        {
            pNext = hasDrmExt ? &drmProps : null,
        };

        vulkan.vkGetPhysicalDeviceProperties2(phys, &props2);

        string deviceName = Marshal.PtrToStringUTF8((nint)(&props2.properties.deviceName[0])) ?? "Unknown Vulkan Device";

        bool supportsSyncFd = false;
        if (extensions.Contains(VulkanQualification.ExtExternalSemaphoreFd))
        {
            var semInfo = new vulkan.VkPhysicalDeviceExternalSemaphoreInfo
            {
                handleType = vulkan.VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_SYNC_FD_BIT,
            };
            var semProps = new vulkan.VkExternalSemaphoreProperties();
            vulkan.vkGetPhysicalDeviceExternalSemaphoreProperties(phys, &semInfo, &semProps);
            supportsSyncFd = (semProps.externalSemaphoreFeatures & vulkan.VK_EXTERNAL_SEMAPHORE_FEATURE_EXPORTABLE_BIT) != 0;
        }

        DrmFormatModifierSet formatModifiers = DrmFormatModifierSet.Empty;
        if (extensions.Contains(VulkanQualification.ExtImageDrmFormatModifier))
        {
            formatModifiers = QuerySupportedDrmFormatModifiers(phys);
        }

        return new VulkanDeviceCapabilities(
            deviceName,
            props2.properties.deviceType,
            hasDrmExt,
            hasDrmExt && drmProps.hasPrimary,
            drmProps.primaryMajor,
            drmProps.primaryMinor,
            hasDrmExt && drmProps.hasRender,
            drmProps.renderMajor,
            drmProps.renderMinor,
            extensions,
            supportsSyncFd,
            formatModifiers);
    }

    private static HashSet<string> QueryDeviceExtensions(vulkan.VkPhysicalDevice phys)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        uint count = 0;
        if (vulkan.vkEnumerateDeviceExtensionProperties(phys, (byte*)null, &count, null) != vulkan.VK_SUCCESS || count == 0)
        {
            return set;
        }

        var exts = new vulkan.VkExtensionProperties[count];
        fixed (vulkan.VkExtensionProperties* pExts = exts)
        {
            if (vulkan.vkEnumerateDeviceExtensionProperties(phys, (byte*)null, &count, pExts) != vulkan.VK_SUCCESS)
            {
                return set;
            }

            for (int i = 0; i < count; i++)
            {
                string? name = Marshal.PtrToStringUTF8((nint)pExts[i].extensionName);
                if (!string.IsNullOrEmpty(name))
                {
                    set.Add(name);
                }
            }
        }

        return set;
    }

    private static DrmFormatModifierSet QuerySupportedDrmFormatModifiers(vulkan.VkPhysicalDevice phys)
    {
        DrmPixelFormat[] scanoutCandidates =
        [
            DrmPixelFormat.Xrgb8888,
            DrmPixelFormat.Argb8888,
            DrmPixelFormat.Xbgr8888,
            DrmPixelFormat.Abgr8888,
        ];

        const vulkan.VkFormatFeatureFlags RequiredFeatures =
            vulkan.VK_FORMAT_FEATURE_TRANSFER_DST_BIT | vulkan.VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT;

        var pairs = new List<DrmFormatModifierPair>();
        foreach (var drmFormat in scanoutCandidates)
        {
            if (!DrmPixelFormatInfo.TryGetVulkanFormat(drmFormat, out var vkFormat))
            {
                continue;
            }

            var modList = new vulkan.VkDrmFormatModifierPropertiesListEXT();
            var fmtProps2 = new vulkan.VkFormatProperties2
            {
                pNext = &modList,
            };

            vulkan.vkGetPhysicalDeviceFormatProperties2(phys, vkFormat, &fmtProps2);
            if (modList.drmFormatModifierCount == 0)
            {
                continue;
            }

            var modProps = new vulkan.VkDrmFormatModifierPropertiesEXT[modList.drmFormatModifierCount];
            fixed (vulkan.VkDrmFormatModifierPropertiesEXT* pModProps = modProps)
            {
                modList.pDrmFormatModifierProperties = pModProps;
                vulkan.vkGetPhysicalDeviceFormatProperties2(phys, vkFormat, &fmtProps2);

                for (uint i = 0; i < modList.drmFormatModifierCount; i++)
                {
                    if ((modProps[i].drmFormatModifierTilingFeatures & RequiredFeatures) == RequiredFeatures)
                    {
                        pairs.Add(new DrmFormatModifierPair(drmFormat, (ulong)modProps[i].drmFormatModifier));
                    }
                }
            }
        }

        return pairs.Count == 0 ? DrmFormatModifierSet.Empty : new DrmFormatModifierSet(pairs);
    }

    private static VulkanContext CreateLogicalContext(
        vulkan.VkInstance instance,
        vulkan.VkPhysicalDevice phys,
        uint queueFamilyIndex,
        VulkanDeviceCapabilities caps,
        string[] enabledExtensions)
    {
        float priority = 1.0f;
        var queueCreateInfo = new vulkan.VkDeviceQueueCreateInfo
        {
            queueFamilyIndex = queueFamilyIndex,
            queueCount = 1,
            pQueuePriorities = &priority,
        };

        byte** extPtrs = stackalloc byte*[Math.Max(1, enabledExtensions.Length)];
        var allocatedStrings = new List<nint>(enabledExtensions.Length);

        vulkan.VkDevice device = default;
        vulkan.VkCommandPool commandPool = default;

        try
        {
            for (int i = 0; i < enabledExtensions.Length; i++)
            {
                nint ptr = Marshal.StringToCoTaskMemUTF8(enabledExtensions[i]);
                allocatedStrings.Add(ptr);
                extPtrs[i] = (byte*)ptr;
            }

            var deviceCreateInfo = new vulkan.VkDeviceCreateInfo
            {
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queueCreateInfo,
                enabledExtensionCount = (uint)enabledExtensions.Length,
                ppEnabledExtensionNames = enabledExtensions.Length > 0 ? extPtrs : null,
            };

            vulkan.vkCreateDevice(phys, &deviceCreateInfo, null, &device).VkCheck("vkCreateDevice");

            vulkan.VkQueue queue = default;
            vulkan.vkGetDeviceQueue(device, queueFamilyIndex, 0, &queue);

            var poolInfo = new vulkan.VkCommandPoolCreateInfo
            {
                flags = vulkan.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                queueFamilyIndex = queueFamilyIndex,
            };
            vulkan.vkCreateCommandPool(device, &poolInfo, null, &commandPool).VkCheck("vkCreateCommandPool");

            vulkan.VkPhysicalDeviceMemoryProperties memProps = default;
            vulkan.vkGetPhysicalDeviceMemoryProperties(phys, &memProps);

            vulkan.VkPhysicalDeviceProperties physProps = default;
            vulkan.vkGetPhysicalDeviceProperties(phys, &physProps);

            var getMemFdProps = enabledExtensions.Contains(VulkanQualification.ExtExternalMemoryFd, StringComparer.Ordinal)
                ? vulkan.vkGetDeviceProcAddr<vulkan.PFN_vkGetMemoryFdPropertiesKHR>(device)
                : default;

            var getSemFd = enabledExtensions.Contains(VulkanQualification.ExtExternalSemaphoreFd, StringComparer.Ordinal)
                ? vulkan.vkGetDeviceProcAddr<vulkan.PFN_vkGetSemaphoreFdKHR>(device)
                : default;

            return new VulkanContext(
                instance,
                phys,
                device,
                queue,
                queueFamilyIndex,
                commandPool,
                caps,
                memProps,
                physProps.limits.nonCoherentAtomSize,
                getMemFdProps,
                getSemFd);
        }
        catch
        {
            if (commandPool != default)
            {
                vulkan.vkDestroyCommandPool(device, commandPool, null);
            }

            if (device != default)
            {
                vulkan.vkDestroyDevice(device, null);
            }

            throw;
        }
        finally
        {
            foreach (nint ptr in allocatedStrings)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    /// <summary>
    /// Waits for device idle and destroys the Vulkan command pool, logical device, and instance.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_device != default)
        {
            _ = vulkan.vkDeviceWaitIdle(_device);

            if (_commandPool != default)
            {
                vulkan.vkDestroyCommandPool(_device, _commandPool, null);
                _commandPool = default;
            }

            vulkan.vkDestroyDevice(_device, null);
            _device = default;
        }

        if (_instance != default)
        {
            vulkan.vkDestroyInstance(_instance, null);
            _instance = default;
        }

        _queue = default;
        _physicalDevice = default;
    }
}
