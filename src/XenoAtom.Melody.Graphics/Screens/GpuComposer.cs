// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Graphics;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>Draws images of apps with the GPU, into pictures that a screen can read.</summary>
/// <remarks>
/// Only its own thread calls the driver. To load a driver, to compile a pipeline or to wait for the GPU takes long, and the loop of the display must not wait for it. Everything runs in the order of the calls.
/// </remarks>
public sealed class GpuComposer : IDisposable
{
    private const PixelFormat PictureFormat = PixelFormat.B8_G8_R8_A8_UNorm;
    private const GraphicsFeatures UsedFeatures = GraphicsFeatures.ExternalMemoryDmaBuf | GraphicsFeatures.DrmFormatModifier | GraphicsFeatures.ForeignQueueFamily;

    // VIRTGPU_PARAM_SUPPORTED_CAPSET_IDs, and the bit of VIRTIO_GPU_CAPSET_VENUS, with which Vulkan reaches the GPU of the host.
    private const ulong SupportedCapabilitySets = 7;
    private const uint VenusCapabilitySet = 1 << 4;

    /// <summary><c>DRM_IOCTL_VIRTGPU_GETPARAM</c>.</summary>
    private static readonly uint s_getVirtioParameter = LinuxIoctl.IoWR<VirtioParameter>((byte)'d', 0x43);

    private readonly BlockingCollection<Action> _work = [];

    // Only the thread uses these.
    private readonly List<IDisposable> _resources = [];
    private readonly HashSet<IDisposable> _textures = [];
    private GraphicsDevice _device = null!;
    private CommandBuffer _commands = null!;
    private Pipeline _pipeline = null!;

    private volatile bool _isLost, _hasEnded;
    private bool _isDisposed;

    private GpuComposer(DrmNodeInfo card, bool isSoftwareAllowed, TaskCompletionSource<GpuComposer> started)
    {
        new Thread(() => Run(card, isSoftwareAllowed, started)) { IsBackground = true, Name = "GPU" }.Start();
    }

    /// <summary>Gets the name of the GPU and of its driver.</summary>
    public string Name { get; private set; } = "";

    /// <summary>Gets the layouts of images that the GPU can read, for each format.</summary>
    public IReadOnlyDictionary<DrmPixelFormat, ulong[]> Formats { get; private set; } = new Dictionary<DrmPixelFormat, ulong[]>();

    /// <summary>
    /// Gets whether the GPU has failed, or has not finished in time. The composer and all its images have to be made again. The kernel lets each program wait for its own images: a program that waits for the
    /// image of an app that never finishes would not draw anything else either, and a new composer does not wait.
    /// </summary>
    public bool IsLost => _isLost;

    /// <summary>Gets whether the composer has given back everything. After <see cref="Dispose"/>, it can still wait for the GPU.</summary>
    internal bool HasEnded => _hasEnded;

    /// <summary>Says why a card has no GPU, without the cost of loading a driver.</summary>
    /// <param name="card">The card.</param>
    /// <returns>The reason, or <see langword="null"/> if there is a GPU. Whether a driver for it is installed is only known after <see cref="StartAsync"/>.</returns>
    public static string? WhyNoGpu(DrmNodeInfo card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.PairedRenderNodePath is not { } path) return $"The card '{card.DevicePath}' only shows pictures.";
        if (card.DriverName != "virtio_gpu") return null;

        // The card of a virtual machine always says that it can draw.
        LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec));
        if (opened.IsError) return $"'{path}' cannot be opened: {opened.Error}.";
        using OwnedFd node = opened.Value;
        using FdLease lease = node.Borrow();
        return (GetVirtioParameter(lease.Fd, SupportedCapabilitySets) & VenusCapabilitySet) != 0 ? null : "The virtual machine has no GPU with Vulkan.";
    }

    /// <summary>Loads the driver of the GPU that belongs to a card.</summary>
    /// <param name="card">The card.</param>
    /// <param name="isSoftwareAllowed">Whether a driver that draws with the CPU is good enough. It is for tests: an app can better draw into shared memory with it.</param>
    /// <returns>The composer.</returns>
    /// <exception cref="InvalidOperationException">The card has no GPU that can do this.</exception>
    public static Task<GpuComposer> StartAsync(DrmNodeInfo card, bool isSoftwareAllowed)
    {
        ArgumentNullException.ThrowIfNull(card);
        var started = new TaskCompletionSource<GpuComposer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = new GpuComposer(card, isSoftwareAllowed, started);
        return started.Task;
    }

    /// <summary>Makes the image of an app readable for the GPU. The driver checks its layout.</summary>
    /// <param name="image">The image, whose memory is a dma-buf. It has to be in use until the task ends.</param>
    /// <returns>What the GPU has made of it, for <see cref="AppImage.OnGpu"/>.</returns>
    /// <exception cref="GraphicsException">The GPU does not take the image.</exception>
    public Task<GpuImage> ImportAsync(AppImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return RunAsync(() =>
        {
            using FdLease buffer = image.Buffer.Borrow();
            return new GpuImage(this, Import(buffer, image.Width, image.Height, ToPixelFormat(image.Format), TextureUsage.Sampled, image.Modifier, image.Planes));
        });
    }

    /// <summary>Creates a picture in memory of the GPU, in the layout that is the fastest one for the GPU and the screen.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="modifiers">The layouts that the screen can read.</param>
    /// <returns>The picture. <see cref="GpuPicture.Buffer"/> is for the card.</returns>
    /// <exception cref="GraphicsException">The GPU has none of these layouts, or no memory.</exception>
    public Task<GpuPicture> CreatePictureAsync(int width, int height, ulong[] modifiers) => RunAsync(() =>
    {
        TextureDescription description = Describe(width, height, PictureFormat, TextureUsage.RenderTarget);
        Texture texture = Track(_device.CreateExportableTexture(description, new TextureExportDescription(ExternalMemoryHandleType.DmaBuf) { DrmFormatModifiers = modifiers }));
        try
        {
            var buffer = new OwnedFd((int)texture.ExportMemory(out _));
            var planes = new PlaneLayout[texture.PlaneCount];
            for (int i = 0; i < planes.Length; i++)
            {
                TexturePlaneLayout plane = texture.GetPlaneLayout(i);
                planes[i] = new PlaneLayout((uint)plane.Offset, (uint)plane.RowPitch);
            }
            return CreatePicture(texture, buffer, texture.DrmFormatModifier ?? DrmFormatModifiers.Linear, planes);
        }
        catch
        {
            Release(texture);
            throw;
        }
    });

    /// <summary>Makes a buffer of the card a picture, for a GPU whose own layouts the screen cannot read.</summary>
    /// <param name="buffer">The dma-buf. It belongs to the picture from now on.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="stride">The bytes from one line to the next.</param>
    /// <returns>The picture.</returns>
    /// <exception cref="GraphicsException">The GPU cannot draw into this buffer.</exception>
    public Task<GpuPicture> ImportPictureAsync(OwnedFd buffer, int width, int height, int stride)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return RunAsync(() =>
        {
            PlaneLayout[] planes = [new PlaneLayout(0, (uint)stride)];
            Texture? texture = null;
            try
            {
                using (FdLease lease = buffer.Borrow()) texture = Import(lease, width, height, PictureFormat, TextureUsage.RenderTarget, DrmFormatModifiers.Linear, planes);
                return CreatePicture(texture, buffer, DrmFormatModifiers.Linear, planes);
            }
            catch
            {
                if (texture is not null) Release(texture);
                buffer.Dispose();
                throw;
            }
        });
    }

    /// <summary>Draws an image to the top left of a picture. The rest of the picture is black.</summary>
    /// <param name="image">The image. It has to be in use until the task ends.</param>
    /// <param name="picture">The picture. No screen may show it.</param>
    /// <param name="timeout">How long the GPU can need for it.</param>
    /// <returns><see langword="false"/> if the time is over. Then <see cref="IsLost"/> is <see langword="true"/>.</returns>
    /// <exception cref="GraphicsException">The GPU has failed.</exception>
    public Task<bool> DrawAsync(GpuImage image, GpuPicture picture, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(picture);
        return RunAsync(() =>
        {
            Record(image.Texture, picture.Framebuffer);
            _commands.End();
            return Submit(timeout, new SubmitDescription
            {
                CommandBuffers = [_commands],
                AcquiredTextures = [new(image.Texture, Outside), new(picture.Texture, ExternalTextureState.Discarded)],
                ReleasedTextures = [new(image.Texture, Outside), new(picture.Texture, Outside)],
            });
        });
    }

    /// <summary>Reads the pixels of an image.</summary>
    /// <param name="image">The image. It has to be in use until the task ends.</param>
    /// <param name="width">The width of the result in pixels. What the image does not have is black.</param>
    /// <param name="height">The height of the result in pixels.</param>
    /// <param name="write">Gets each line, with its number: blue, green, red and an unused byte. The thread of the composer calls it.</param>
    /// <param name="timeout">How long the GPU can need for it.</param>
    /// <returns><see langword="false"/> if the time is over. Then <see cref="IsLost"/> is <see langword="true"/>.</returns>
    /// <exception cref="GraphicsException">The GPU has failed.</exception>
    public Task<bool> ReadAsync(GpuImage image, int width, int height, GpuLineWriter write, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(write);
        return RunAsync(() =>
        {
            using Texture picture = _device.CreateTexture(Describe(width, height, PictureFormat, TextureUsage.RenderTarget));
            using Framebuffer framebuffer = _device.CreateFramebuffer(new FramebufferDescription(null, picture));
            using Texture readable = _device.CreateTexture(Describe(width, height, PictureFormat, TextureUsage.Staging));
            Record(image.Texture, framebuffer);
            _commands.CopyTexture(picture, readable);
            _commands.End();
            if (!Submit(timeout, new SubmitDescription { CommandBuffers = [_commands], AcquiredTextures = [new(image.Texture, Outside)], ReleasedTextures = [new(image.Texture, Outside)] })) return false;

            MappedResourceView<byte> pixels = _device.Map<byte>(readable, MapMode.Read);
            try
            {
                for (int y = 0; y < height; y++) write(y, pixels.Span.Slice(checked(y * (int)pixels.MappedResource.RowPitch), width * 4));
            }
            finally
            {
                _device.Unmap(readable);
            }
            return true;
        });
    }

    /// <summary>Ends the composer with all its images and pictures. It does not wait for the GPU.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _work.CompleteAdding();
    }

    /// <summary>Ends a texture on the thread. Without a thread, it has ended already.</summary>
    internal void Post(Action action)
    {
        if (!_isDisposed) _work.Add(action);
    }

    internal void Release(Texture texture)
    {
        if (_textures.Remove(texture)) texture.Dispose();
    }

    /// <summary>Who has the images and the pictures while the GPU of the display does not use them: an app, or the screen.</summary>
    private ExternalTextureState Outside => new(TextureLayout.General, (_device.Features & GraphicsFeatures.ForeignQueueFamily) != 0 ? ExternalTextureOwner.Foreign : ExternalTextureOwner.None);

    private void Run(DrmNodeInfo card, bool isSoftwareAllowed, TaskCompletionSource<GpuComposer> started)
    {
        try
        {
            try
            {
                Start(card, isSoftwareAllowed);
            }
            catch (Exception exception) when (exception is GraphicsException or DllNotFoundException)
            {
                started.SetException(new InvalidOperationException($"The GPU of the card '{card.DevicePath}' cannot be used: {exception.Message}", exception));
                return;
            }
            catch (Exception exception)
            {
                started.SetException(exception);
                return;
            }
            started.SetResult(this);
            foreach (Action action in _work.GetConsumingEnumerable()) action();
        }
        finally
        {
            foreach (IDisposable texture in _textures) texture.Dispose();
            for (int i = _resources.Count - 1; i >= 0; i--) _resources[i].Dispose();
            _hasEnded = true;
        }
    }

    private void Start(DrmNodeInfo card, bool isSoftwareAllowed)
    {
        GraphicsManager manager = Keep(GraphicsManager.Create());
        GraphicsAdapter? adapter = null;
        if (card is { PairedRenderMajor: { } major, PairedRenderMinor: { } minor }) manager.TryGetAdapterByDrmNode(new DrmNode((uint)major, (uint)minor), out adapter);
        if (adapter is null && isSoftwareAllowed)
        {
            foreach (GraphicsAdapter software in manager.Adapters)
            {
                if (software.Kind == GraphicsAdapterKind.Cpu) adapter = software;
            }
        }
        if (adapter is not { IsSupported: true }) throw new InvalidOperationException($"There is no Vulkan driver for the card '{card.DevicePath}'.");
        if ((adapter.SupportedFeatures & GraphicsFeatures.ExternalMemoryDmaBuf) == 0) throw new InvalidOperationException($"The Vulkan driver of {adapter} cannot share memory.");

        _device = Keep(adapter.CreateDevice(new GraphicsDeviceOptions { OptionalFeatures = UsedFeatures }));
        _commands = Keep(_device.CreateCommandBuffer());
        ResourceLayout layout = Keep(_device.CreateResourceLayout(new ResourceLayoutDescription(new ResourceLayoutElementDescription("Image", ResourceKind.TextureReadOnly, ShaderStages.Fragment))));
        Shader vertex = Keep(_device.CreateShader(new ShaderDescription(ShaderStages.Vertex, CompiledShaders.Shaders.Compose_vert)));
        Shader fragment = Keep(_device.CreateShader(new ShaderDescription(ShaderStages.Fragment, CompiledShaders.Shaders.Compose_frag)));
        _pipeline = Keep(_device.CreateGraphicsPipeline(new GraphicsPipelineDescription(
            BlendStateDescription.SingleOverrideBlend, DepthStencilStateDescription.Disabled, RasterizerStateDescription.CullNone, PrimitiveTopology.TriangleList,
            new ShaderSetDescription([], [vertex, fragment]), layout, new OutputDescription(null, new OutputAttachmentDescription(PictureFormat)))));
        Name = adapter.ToString();
        var formats = new Dictionary<DrmPixelFormat, ulong[]>();
        foreach (DrmPixelFormat format in SurfaceTable.Formats) formats.Add(format, GetLayouts(adapter, ToPixelFormat(format)));
        Formats = formats;
    }

    private static unsafe uint GetVirtioParameter(BorrowedFd node, ulong parameter)
    {
        uint value = 0;
        var request = new VirtioParameter { Parameter = parameter, Value = (ulong)(nuint)(&value) };
        return LinuxIoctl.InvokeReadWrite(node, s_getVirtioParameter, ref request).IsSuccess ? value : 0;
    }

    private static ulong[] GetLayouts(GraphicsAdapter adapter, PixelFormat format)
    {
        TextureDescription description = Describe(1, 1, format, TextureUsage.Sampled);
        if ((adapter.SupportedFeatures & GraphicsFeatures.DrmFormatModifier) == 0) return IsImportable(null) ? [DrmFormatModifiers.Linear] : [];
        return [.. adapter.GetDrmFormatModifiers(format).Where(layout => layout.PlaneCount <= 4 && (layout.Usage & TextureUsage.Sampled) != 0 && IsImportable(layout.Modifier)).Select(static layout => layout.Modifier)];

        bool IsImportable(ulong? modifier) => adapter.TryGetExternalTextureProperties(description, ExternalMemoryHandleType.DmaBuf, modifier, out ExternalTextureProperties properties) && properties.IsImportable;
    }

    private Texture Import(FdLease buffer, int width, int height, PixelFormat format, TextureUsage usage, ulong modifier, PlaneLayout[] planes)
    {
        TexturePlaneLayout[] layouts = Array.ConvertAll(planes, static plane => new TexturePlaneLayout(plane.Offset, plane.Stride));
        return Track(_device.ImportTexture(Describe(width, height, format, usage), modifier == DrmFormatModifiers.Linear
            ? TextureImportDescription.FromLinearDmaBuf(buffer.RawFd, layouts[0])
            : TextureImportDescription.FromDmaBuf(buffer.RawFd, modifier, layouts)));
    }

    private GpuPicture CreatePicture(Texture texture, OwnedFd buffer, ulong modifier, PlaneLayout[] planes)
    {
        Framebuffer framebuffer = _device.CreateFramebuffer(new FramebufferDescription(null, texture));
        _textures.Add(framebuffer);
        return new GpuPicture(this, texture, framebuffer, buffer, modifier, planes);
    }

    private void Record(Texture image, Framebuffer framebuffer)
    {
        _commands.Begin();
        _commands.SetFramebuffer(framebuffer);
        _commands.SetFullViewports();
        _commands.SetFullScissorRects();
        _commands.SetPipeline(_pipeline);
        _commands.SetGraphicsResources(0, image);
        _commands.Draw(3);
    }

    private bool Submit(TimeSpan timeout, in SubmitDescription work)
    {
        if (_device.Submit(work).Wait(timeout)) return true;
        _isLost = true;
        return false;
    }

    private Task<T> RunAsync<T>(Func<T> action)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try
            {
                if (_isLost) throw new GraphicsDeviceLostException();
                completion.SetResult(action());
            }
            catch (Exception exception)
            {
                if (exception is GraphicsDeviceLostException) _isLost = true;
                completion.SetException(exception);
            }
        });
        return completion.Task;
    }

    private T Keep<T>(T resource) where T : IDisposable
    {
        _resources.Add(resource);
        return resource;
    }

    private Texture Track(Texture texture)
    {
        _textures.Add(texture);
        return texture;
    }

    internal void Release(GpuPicture picture)
    {
        if (_textures.Remove(picture.Framebuffer)) picture.Framebuffer.Dispose();
        Release(picture.Texture);
    }

    private static TextureDescription Describe(int width, int height, PixelFormat format, TextureUsage usage) => TextureDescription.Texture2D((uint)width, (uint)height, 1, 1, format, usage);

    private static PixelFormat ToPixelFormat(DrmPixelFormat format)
        => format is DrmPixelFormat.Xbgr8888 or DrmPixelFormat.Abgr8888 ? PixelFormat.R8_G8_B8_A8_UNorm : PixelFormat.B8_G8_R8_A8_UNorm;

    /// <summary><c>struct drm_virtgpu_getparam</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct VirtioParameter
    {
        public ulong Parameter;
        public ulong Value;
    }
}

/// <summary>Takes a line of an image.</summary>
/// <param name="y">The number of the line, from the top.</param>
/// <param name="pixels">The pixels: blue, green, red and an unused byte.</param>
public delegate void GpuLineWriter(int y, ReadOnlySpan<byte> pixels);

/// <summary>The image of an app, as the GPU of the display knows it.</summary>
public sealed class GpuImage : IDisposable
{
    private readonly GpuComposer _composer;

    internal GpuImage(GpuComposer composer, Texture texture)
    {
        _composer = composer;
        Texture = texture;
    }

    internal Texture Texture { get; }

    /// <summary>Gets whether a composer can draw the image. Another one, for example after the GPU was lost, has to import it again.</summary>
    internal bool IsFrom(GpuComposer? composer) => _composer == composer;

    /// <summary>Gives the memory of the image back, as soon as the GPU does not need it anymore.</summary>
    public void Dispose() => _composer.Post(() => _composer.Release(Texture));
}

/// <summary>A picture that the GPU of the display draws and that a screen can read.</summary>
public sealed class GpuPicture : IDisposable
{
    private readonly GpuComposer _composer;

    internal GpuPicture(GpuComposer composer, Texture texture, Framebuffer framebuffer, OwnedFd buffer, ulong modifier, PlaneLayout[] planes)
    {
        _composer = composer;
        Texture = texture;
        Framebuffer = framebuffer;
        Buffer = buffer;
        Modifier = modifier;
        Planes = planes;
    }

    /// <summary>Gets the memory, a dma-buf. It belongs to the picture.</summary>
    public OwnedFd Buffer { get; }

    /// <summary>Gets the width in pixels.</summary>
    public int Width => (int)Texture.Width;

    /// <summary>Gets the height in pixels.</summary>
    public int Height => (int)Texture.Height;

    /// <summary>Gets the layout.</summary>
    public ulong Modifier { get; }

    /// <summary>Gets where the parts are in <see cref="Buffer"/>.</summary>
    public PlaneLayout[] Planes { get; }

    internal Texture Texture { get; }

    internal Framebuffer Framebuffer { get; }

    /// <summary>Gets whether a composer can draw into the picture.</summary>
    internal bool IsFrom(GpuComposer composer) => _composer == composer;

    /// <summary>Gives the memory back, as soon as the GPU does not need it anymore.</summary>
    public void Dispose()
    {
        Buffer.Dispose();
        _composer.Post(() => _composer.Release(this));
    }
}
