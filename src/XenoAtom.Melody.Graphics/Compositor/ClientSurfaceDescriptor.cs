using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Graphics.Compositor;

/// <summary>
/// Backing memory transport kind for a V1b multi-process client surface.
/// </summary>
public enum SurfaceBackingKind
{
    /// <summary>Linux <c>dma-buf</c> GPU/shared buffer file descriptor(s).</summary>
    DmaBuf = 0,

    /// <summary>Sealed Linux <c>memfd</c> software fallback buffer preventing hostile <c>ftruncate</c>/<c>SIGBUS</c> attacks.</summary>
    SealedMemFd = 1,
}

/// <summary>
/// Plane layout metadata for one plane of a client-submitted surface (1 to 4 planes).
/// </summary>
/// <param name="Offset">Byte offset from the start of the backing file descriptor.</param>
/// <param name="Stride">Row stride in bytes.</param>
/// <param name="FdIndex">Zero-based index into the backing FD array supplied with the surface submission.</param>
public readonly record struct SurfacePlaneDescriptor(
    ulong Offset,
    uint Stride,
    int FdIndex);

/// <summary>
/// Metadata describing a client-submitted compositor surface for V1b multi-process validation and registration.
/// </summary>
/// <param name="ClientId">Unique compositor-assigned client identifier.</param>
/// <param name="SurfaceId">Client-scoped surface identifier.</param>
/// <param name="Width">Surface width in pixels.</param>
/// <param name="Height">Surface height in pixels.</param>
/// <param name="Format">DRM FourCC pixel format.</param>
/// <param name="Modifier">64-bit DRM format modifier (must be <see cref="DrmFormatModifiers.Linear"/> for <see cref="SurfaceBackingKind.SealedMemFd"/>).</param>
/// <param name="BackingKind">Whether the surface is backed by <c>dma-buf</c> or a sealed <c>memfd</c>.</param>
/// <param name="Planes">Per-plane offset, stride, and FD index descriptors (1 to 4 entries).</param>
/// <param name="BackingFileSizes">Optional verified kernel byte sizes of each backing FD (indexed by <see cref="SurfacePlaneDescriptor.FdIndex"/>).</param>
/// <param name="MemFdSeals">Verified kernel <see cref="FileSeals"/> for <see cref="SurfaceBackingKind.SealedMemFd"/> submissions.</param>
/// <param name="HasAcquireFence">Whether the submission includes an explicit acquire <c>sync_file</c> fence FD.</param>
/// <param name="HasReleaseFence">Whether the submission includes an explicit release <c>sync_file</c> fence FD.</param>
public sealed record ClientSurfaceDescriptor(
    uint ClientId,
    uint SurfaceId,
    int Width,
    int Height,
    DrmPixelFormat Format,
    ulong Modifier,
    SurfaceBackingKind BackingKind,
    IReadOnlyList<SurfacePlaneDescriptor> Planes,
    IReadOnlyList<ulong>? BackingFileSizes = null,
    FileSeals MemFdSeals = FileSeals.None,
    bool HasAcquireFence = false,
    bool HasReleaseFence = false);
