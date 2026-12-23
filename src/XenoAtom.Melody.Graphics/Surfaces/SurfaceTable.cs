// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Surfaces;

/// <summary>
/// Checks what apps want to show, and counts what each one has. Everything that comes from an app can be wrong on purpose: only what the kernel says about a descriptor is true. Only the loop of the display uses it.
/// </summary>
public sealed class SurfaceTable
{
    /// <summary>What a memory file must have. Without it, the app could make the file smaller while the display reads it.</summary>
    private const FileSeals RequiredSeals = FileSeals.Shrink | FileSeals.Grow;

    /// <summary>The formats that an app can use. The alpha of a pixel counts as 1: nobody sees through a surface to the one behind it.</summary>
    private static readonly DrmPixelFormat[] s_formats = [DrmPixelFormat.Xrgb8888, DrmPixelFormat.Argb8888, DrmPixelFormat.Xbgr8888, DrmPixelFormat.Abgr8888];

    private readonly Dictionary<uint, Usage> _apps = [];
    private readonly Func<OwnedFd, ImageMemory, BufferInfo> _inspect;

    /// <summary>Creates a table.</summary>
    /// <param name="limits">What one app can have.</param>
    /// <param name="inspect">Asks the kernel about the memory of an image. It throws an <see cref="InvalidOperationException"/> when the descriptor is not of this kind.</param>
    public SurfaceTable(SurfaceLimits limits, Func<OwnedFd, ImageMemory, BufferInfo> inspect)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(inspect);
        Limits = limits;
        _inspect = inspect;
    }

    /// <summary>Gets the formats that an app can use.</summary>
    public static ReadOnlySpan<DrmPixelFormat> Formats => s_formats;

    /// <summary>Gets what one app can have.</summary>
    public SurfaceLimits Limits { get; }

    /// <summary>Gets what all apps have now.</summary>
    /// <returns>The number of surfaces, of images and of bytes.</returns>
    public (int Surfaces, int Images, long Bytes) GetTotal() => (_apps.Values.Sum(static app => app.Surfaces), _apps.Values.Sum(static app => app.Images), _apps.Values.Sum(static app => app.Bytes));

    /// <summary>Begins a surface.</summary>
    /// <param name="user">The user of the app.</param>
    /// <returns>The place for its images. The caller disposes it when the surface ends.</returns>
    /// <exception cref="JsonRpcException">The app has too many surfaces.</exception>
    public SurfaceImages AddSurface(uint user)
    {
        ref Usage usage = ref CollectionsMarshal.GetValueRefOrAddDefault(_apps, user, out _);
        if (usage.Surfaces >= Limits.Surfaces) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"An app can have {Limits.Surfaces} surfaces.");
        usage.Surfaces++;
        return new SurfaceImages(this, user);
    }

    /// <summary>Checks images and takes them into the account of the app. When one is wrong, the table keeps none, and closes all their descriptors.</summary>
    /// <param name="user">The user of the app.</param>
    /// <param name="images">The images. Their descriptors belong to the table from now on.</param>
    /// <returns>The images, in the same order. <see cref="SurfaceImages.Attach"/> takes them.</returns>
    /// <exception cref="JsonRpcException">An image is wrong, or the app has too many.</exception>
    public AppImage[] Check(uint user, SurfaceImage[] images)
    {
        ArgumentNullException.ThrowIfNull(images);
        var accepted = new List<AppImage>(images.Length);
        try
        {
            if (images.Length == 0) throw Refuse("There is no image.");
            if (images.Length > Limits.ImagesPerSurface) throw Refuse($"A surface can have {Limits.ImagesPerSurface} images, and not {images.Length}.");
            foreach (SurfaceImage image in images) accepted.Add(CheckOne(user, image, accepted.Count));
            return [.. accepted];
        }
        catch
        {
            foreach (AppImage image in accepted) image.Detach();

            // The first descriptor of an accepted image is closed already, and closing it again does nothing.
            foreach (SurfaceImage? image in images)
            {
                foreach (ImagePlane? plane in image?.Planes ?? []) plane?.Buffer?.Dispose();
            }
            throw;
        }
    }

    internal void RemoveSurface(uint user) => Change(user, surfaces: -1, images: 0, bytes: 0);

    internal void Remove(AppImage image) => Change(image.User, surfaces: 0, images: -1, -image.Bytes);

    private AppImage CheckOne(uint user, SurfaceImage? image, int index)
    {
        // The members of a record that comes from a message can be null, whatever its type says.
        if (image?.Planes is null || image.Planes.Any(static plane => plane?.Buffer is null)) throw Refuse($"Image {index} has no memory.");
        if (image.Width <= 0 || image.Height <= 0 || image.Width > Limits.Size || image.Height > Limits.Size)
            throw Refuse($"Image {index} has {image.Width} x {image.Height} pixels. The largest one has {Limits.Size} x {Limits.Size}.");
        if (!s_formats.Contains((DrmPixelFormat)image.Format)) throw Refuse($"Image {index} has the format {DrmPixelFormatInfo.ToFourCcString((DrmPixelFormat)image.Format)}, which the display does not know.");

        bool isLinear = image.Modifier == DrmFormatModifiers.Linear;
        switch (image.Memory)
        {
            case ImageMemory.SharedMemory when !isLinear:
                throw Refuse($"Image {index} is in shared memory with the layout {image.Modifier:x}. Shared memory has the layout 0.");
            case ImageMemory.DmaBuf when image.Modifier == DrmFormatModifiers.Invalid:
                throw Refuse($"Image {index} does not say its layout.");
            case not (ImageMemory.DmaBuf or ImageMemory.SharedMemory):
                throw Refuse($"Image {index} is in a memory that the display does not know.");
        }
        if (image.Planes.Length is 0 or > 4 || (isLinear && image.Planes.Length != 1)) throw Refuse($"Image {index} has {image.Planes.Length} parts. An image with the layout 0 has one, and others have at most four.");

        BufferInfo buffer = Inspect(image.Planes[0], image.Memory, index);
        if (image.Memory == ImageMemory.SharedMemory && (buffer.Seals & RequiredSeals) != RequiredSeals)
            throw Refuse($"The memory file of image {index} can change its size. Seal it with F_SEAL_SHRINK and F_SEAL_GROW.");
        for (int i = 0; i < image.Planes.Length; i++)
        {
            ImagePlane plane = image.Planes[i];
            if (plane.Stride == 0 || plane.Stride > Limits.Stride) throw Refuse($"Part {i} of image {index} has {plane.Stride} bytes from one line to the next. It can have {Limits.Stride}.");

            // What a tiled part needs is only known to the driver, which checks it when the image is imported.
            long lines = isLinear ? (long)plane.Stride * (image.Height - 1) + image.Width * 4L : 1;
            if (isLinear && plane.Stride < image.Width * 4L) throw Refuse($"Image {index} has {plane.Stride} bytes from one line to the next, and one line has {image.Width * 4L}.");
            if (plane.Offset + lines > buffer.Size) throw Refuse($"Part {i} of image {index} ends after byte {plane.Offset + lines}, and its memory has {buffer.Size} bytes.");
            if (i == 0) continue;
            if (Inspect(plane, image.Memory, index).Identity != buffer.Identity) throw Refuse($"The parts of image {index} are not in the same memory.");
        }

        // The display keeps a whole buffer of a GPU alive. The memory of a file counts for the app itself, which can have several images in one file.
        long bytes = image.Memory == ImageMemory.DmaBuf ? buffer.Size : (long)image.Planes[0].Stride * image.Height;
        ref Usage usage = ref CollectionsMarshal.GetValueRefOrAddDefault(_apps, user, out _);
        if (usage.Images >= Limits.Images) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"An app can have {Limits.Images} images.");
        if (usage.Bytes + bytes > Limits.Bytes) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"The images of an app can have {Limits.Bytes >> 20} MiB together.");
        usage.Images++;
        usage.Bytes += bytes;

        // One descriptor is enough for all parts.
        foreach (ImagePlane plane in image.Planes.AsSpan(1))
        {
            if (!ReferenceEquals(plane.Buffer, image.Planes[0].Buffer)) plane.Buffer.Dispose();
        }
        return new AppImage(this, user, image, image.Planes[0].Buffer, bytes);
    }

    private BufferInfo Inspect(ImagePlane plane, ImageMemory memory, int index)
    {
        try
        {
            return _inspect(plane.Buffer, memory);
        }
        catch (Exception exception) when (exception is InvalidOperationException or LinuxException)
        {
            throw Refuse($"The memory of image {index} is not {(memory == ImageMemory.DmaBuf ? "a dma-buf" : "a memory file")}: {exception.Message}");
        }
    }

    private void Change(uint user, int surfaces, int images, long bytes)
    {
        ref Usage usage = ref CollectionsMarshal.GetValueRefOrNullRef(_apps, user);
        usage = new Usage(usage.Surfaces + surfaces, usage.Images + images, usage.Bytes + bytes);
        if (usage == default) _apps.Remove(user);
    }

    private static JsonRpcException Refuse(string message) => new(JsonRpcErrorCodes.InvalidParams, message);

    private record struct Usage(int Surfaces, int Images, long Bytes);
}
