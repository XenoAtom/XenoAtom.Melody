// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Graphics;

namespace XenoAtom.Melody.Surfaces;

/// <summary>Opens the GPU for an app.</summary>
public static class AppGraphics
{
    /// <summary>
    /// Creates the device that fits best to a surface: on the GPU of the display, or without one on the CPU. Its Y axis goes up, as in most shaders
    /// (<see cref="GraphicsDeviceOptions.PreferStandardClipSpaceYDirection"/>).
    /// </summary>
    /// <param name="surface">The surface that shows the images.</param>
    /// <returns>The device. Dispose it after everything that was created with it.</returns>
    /// <exception cref="GraphicsException">The machine has no driver of Vulkan 1.3, or it failed. An app needs <c>[assembly: UseDevice("gpu", ReadWrite = true)]</c>.</exception>
    public static GraphicsDevice CreateDevice(AppSurface surface) => CreateDevice(surface, new GraphicsDeviceOptions { PreferStandardClipSpaceYDirection = true });

    /// <summary>Creates the same device with other options, for example with more features.</summary>
    /// <param name="surface">The surface that shows the images.</param>
    /// <param name="options">The options. What <see cref="MelodySwapchain"/> needs is added.</param>
    /// <returns>The device. Dispose it after everything that was created with it.</returns>
    /// <exception cref="GraphicsException">The machine has no driver of Vulkan 1.3 with these options, or it failed.</exception>
    public static GraphicsDevice CreateDevice(AppSurface surface, GraphicsDeviceOptions options)
    {
        ArgumentNullException.ThrowIfNull(surface);
        options.OptionalExtensions = [.. options.OptionalExtensions, HostImage.Extension];

        // The device keeps what it needs of the manager.
        using GraphicsManager manager = GraphicsManager.Create();
        return FindAdapter(manager, surface.Formats.RenderNode).CreateDevice(options);
    }

    private static GraphicsAdapter FindAdapter(GraphicsManager manager, string? renderNode)
    {
        if (TryParse(renderNode, out DrmNode node) && manager.TryGetAdapterByDrmNode(node, out GraphicsAdapter? adapter) && adapter.IsSupported) return adapter;

        // The image of another GPU cannot be shown, or slowly. The CPU draws into memory that the display reads.
        foreach (GraphicsAdapter candidate in manager.Adapters)
        {
            if (candidate is { Kind: GraphicsAdapterKind.Cpu, IsSupported: true }) return candidate;
        }
        return manager.GetBestAdapter();
    }

    /// <summary>Reads the numbers of a device, such as <c>226:128</c>.</summary>
    internal static bool TryParse(string? text, out DrmNode node)
    {
        node = default;
        ReadOnlySpan<char> value = text;
        int colon = value.IndexOf(':');
        if (colon < 0 || !uint.TryParse(value[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out uint major) || !uint.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out uint minor)) return false;
        node = new DrmNode(major, minor);
        return true;
    }
}
