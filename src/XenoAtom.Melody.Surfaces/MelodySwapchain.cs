// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Graphics;

namespace XenoAtom.Melody.Surfaces;

/// <summary>
/// The images of an app that draws with the GPU. It follows the size of the surface by itself, so an app never calls <see cref="Swapchain.Resize"/>. After a change of the size,
/// <see cref="Swapchain.Framebuffer"/> has the new one. In the same way, it creates other images when the display can show better ones than before.
/// </summary>
/// <remarks>
/// <see cref="Swapchain.Acquire()"/> waits until an image is free. The screen shows all images in their order, so an app gets its speed, and waits while another app is in front of it. It returns
/// <see cref="SwapchainStatus.Timeout"/> without an image when an event of the surface comes meanwhile, so an app with one loop can read it.
/// </remarks>
/// <example>
/// <code>
/// using GraphicsDevice device = AppGraphics.CreateDevice(surface);
/// using var swapchain = new MelodySwapchain(device, surface);
/// if (swapchain.Acquire() == SwapchainStatus.Success)
/// {
///     // Record commands that draw into swapchain.Framebuffer
///     device.Submit(commands, swapchain);
///     swapchain.Present();
/// }
/// </code>
/// </example>
public sealed class MelodySwapchain : Swapchain
{
    private const int FrameCount = 3;

    private readonly AppSurface _surface;
    private readonly SubmissionToken[] _lastUses = new SubmissionToken[FrameCount];

    // What tells the display that an image is finished. They are empty when the driver has no sync files.
    private readonly GraphicsSemaphore[] _rendered = [];
    private SurfaceImages? _images;
    private ImageFormats? _formats; // What the display could show when the images were created.

    /// <summary>Creates a swapchain with its images. A surface has one.</summary>
    /// <param name="device">The device, from <see cref="AppGraphics.CreateDevice(AppSurface)"/>.</param>
    /// <param name="surface">Where to show the images.</param>
    /// <exception cref="GraphicsException">The display can show no image of this device.</exception>
    /// <exception cref="OperationCanceledException">System wants the app to end.</exception>
    public MelodySwapchain(GraphicsDevice device, AppSurface surface) : base(device)
    {
        ArgumentNullException.ThrowIfNull(surface);
        _surface = surface;
        try
        {
            if (device.Adapter.GetExternalSemaphoreProperties(SemaphoreKind.Binary, ExternalSemaphoreHandleType.SyncFd).IsExportable && (device.Features & GraphicsFeatures.ExternalSemaphoreFd) != 0)
            {
                _rendered = [.. Enumerable.Range(0, FrameCount).Select(_ => device.CreateSemaphore(new SemaphoreDescription(SemaphoreKind.Binary) { ExportType = ExternalSemaphoreHandleType.SyncFd }))];
            }
            CreateImages();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    protected override SwapchainStatus AcquireCore(TimeSpan timeout, out SwapchainAcquisition acquisition)
    {
        acquisition = default;
        if (!_surface.IsCurrent(_images) || !ReferenceEquals(_formats, _surface.Formats)) CreateImages();
        if (_surface.AcquireAsync(_images!, timeout).AsTask().GetAwaiter().GetResult() is not { } image) return SwapchainStatus.Timeout;

        // The display has finished with the image, so the GPU has too. Only a display that has crashed gives images back earlier.
        _lastUses[image].Wait();
        acquisition = new SwapchainAcquisition(image);
        return SwapchainStatus.Success;
    }

    /// <inheritdoc />
    protected override SemaphoreOperation? GetPresentSemaphore(int imageIndex)
    {
        if (_rendered.Length == 0) return null;
        return _rendered[imageIndex];
    }

    /// <inheritdoc />
    protected override SwapchainStatus PresentCore(int imageIndex, SubmissionToken submission)
    {
        _lastUses[imageIndex] = submission;
        OwnedFd? rendered = null;
        if (_rendered.Length == 0) submission.Wait();
        else if (_rendered[imageIndex].ExportHandle() is >= 0 and var file) rendered = new OwnedFd((int)file); // Vulkan gives -1 when the GPU has already finished.
        _surface.Present(_images!, imageIndex, rendered);
        return SwapchainStatus.Success;
    }

    /// <inheritdoc />
    protected override void CancelAcquireCore(int imageIndex, SubmissionToken submission)
    {
        _lastUses[imageIndex] = submission;
        _surface.Cancel(_images!, imageIndex);
    }

    /// <summary>Creates the images again. They always have the size of the surface.</summary>
    /// <param name="width">Not used.</param>
    /// <param name="height">Not used.</param>
    protected override void ResizeCore(uint width, uint height) => CreateImages();

    /// <inheritdoc />
    protected override void DisposeCore()
    {
        foreach (GraphicsSemaphore semaphore in _rendered) semaphore.Dispose();
    }

    private void CreateImages()
    {
        _images = null;
        ImageFormats formats = _formats = _surface.Formats;
        SurfaceSize size = _surface.Size;
        TextureDescription description = TextureDescription.Texture2D((uint)size.Width, (uint)size.Height, 1, 1, PixelFormat.B8_G8_R8_A8_UNorm, TextureUsage.RenderTarget);
        JsonRpcException? refusal = null;
        foreach (ulong[] modifiers in FindLayouts(formats, description))
        {
            try
            {
                CreateImages(description, modifiers);
                return;
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.InvalidParams)
            {
                // For example the buffer of a GPU that the one of the display cannot read.
                refusal = exception;
            }
        }
        string message = $"The display can show no image of {Device.Adapter}";
        throw refusal is null ? new GraphicsException($"{message}.") : new GraphicsException($"{message}: {refusal.Message}", refusal);
    }

    /// <summary>Finds the layouts to try, the best ones first: those that the screen reads itself, those that the GPU of the display draws, and none for shared memory.</summary>
    private IEnumerable<ulong[]> FindLayouts(ImageFormats formats, TextureDescription description)
    {
        if ((Device.Features & (GraphicsFeatures.ExternalMemoryDmaBuf | GraphicsFeatures.DrmFormatModifier)) == (GraphicsFeatures.ExternalMemoryDmaBuf | GraphicsFeatures.DrmFormatModifier))
        {
            foreach (FormatModifiers format in formats.DmaBuf.Where(static format => format.Format == SharedMemory.Xr24))
            {
                if (GetExportable(description, format.Direct) is { Length: > 0 } direct) yield return direct;
                if (GetExportable(description, format.Composed) is { Length: > 0 } composed) yield return composed;
            }
        }
        if (formats.SharedMemory.Contains(SharedMemory.Xr24)) yield return [];
    }

    private ulong[] GetExportable(TextureDescription description, ulong[] modifiers) => [.. modifiers.Where(modifier =>
        Device.Adapter.TryGetExternalTextureProperties(description, ExternalMemoryHandleType.DmaBuf, modifier, out ExternalTextureProperties properties) && properties.IsExportable
        && properties.MaxWidth >= description.Width && properties.MaxHeight >= description.Height)];

    private void CreateImages(in TextureDescription description, ulong[] modifiers)
    {
        var textures = new List<Texture>();
        var descriptions = new List<SurfaceImage>();
        var memory = new HostImages();
        bool isAttached = false;
        try
        {
            for (int i = 0; i < FrameCount; i++)
            {
                if (modifiers.Length > 0)
                {
                    textures.Add(Device.CreateExportableTexture(description, new TextureExportDescription(ExternalMemoryHandleType.DmaBuf) { DrmFormatModifiers = modifiers }));
                    descriptions.Add(Export(textures[i]));
                }
                else
                {
                    memory.Add(new HostImage(Device, (int)description.Width, (int)description.Height));
                    descriptions.Add(memory[i].Description);
                    textures.Add(Device.WrapTexture(description, memory[i].Handle));
                }
            }

            var images = new SurfaceImages([.. descriptions]);
            _surface.AttachAsync(images).GetAwaiter().GetResult();
            isAttached = true;

            // The display is outside of Vulkan, and the CPU is another device for a real GPU.
            bool isForeign = modifiers.Length > 0 && (Device.Features & GraphicsFeatures.ForeignQueueFamily) != 0;
            var state = new ExternalTextureState(TextureLayout.General, isForeign ? ExternalTextureOwner.Foreign : ExternalTextureOwner.None);
            SetImages([.. textures.Select(texture => new SwapchainImage(texture, state))], PixelFormat.D32_Float_S8_UInt, memory);
            _images = images;
        }
        catch
        {
            foreach (Texture texture in textures) texture.Dispose();
            memory.Dispose();
            if (!isAttached) foreach (ImagePlane plane in descriptions.SelectMany(static image => image.Planes)) plane.Buffer.Dispose();
            throw;
        }
    }

    /// <summary>Describes a texture for the display.</summary>
    private static SurfaceImage Export(Texture texture)
    {
        var layouts = new TexturePlaneLayout[texture.PlaneCount];
        for (int i = 0; i < layouts.Length; i++) layouts[i] = texture.GetPlaneLayout(i);
        var buffer = new OwnedFd((int)texture.ExportMemory(out _));

        // All planes are in one buffer. The same descriptor several times is closed once.
        return new SurfaceImage(ImageMemory.DmaBuf, (int)texture.Width, (int)texture.Height, SharedMemory.Xr24, texture.DrmFormatModifier!.Value,
            [.. layouts.Select(layout => new ImagePlane(buffer, checked((uint)layout.Offset), checked((uint)layout.RowPitch)))]);
    }

    /// <summary>The shared memory of the images. The base class disposes it after the last use by the GPU.</summary>
    private sealed class HostImages : List<HostImage>, IDisposable
    {
        public void Dispose()
        {
            foreach (HostImage image in this) image.Dispose();
            Clear();
        }
    }
}
