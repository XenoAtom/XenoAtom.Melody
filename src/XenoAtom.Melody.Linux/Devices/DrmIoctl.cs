using System.Runtime.InteropServices;
using System.Text;

namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// Common Linux DRM capability identifiers for <c>DRM_IOCTL_GET_CAP</c>.
/// </summary>
public enum DrmCapability : ulong
{
    /// <summary>Supports dumb scanout buffers (<c>DRM_CAP_DUMB_BUFFER</c>).</summary>
    DumbBuffer = 0x1,
    /// <summary>Supports high-precision vblank timestamps (<c>DRM_CAP_VBLANK_HIGH_CRTC</c>).</summary>
    VBlankHighCrtc = 0x2,
    /// <summary>Preferred dumb buffer bit depth (<c>DRM_CAP_DUMB_PREFERRED_DEPTH</c>).</summary>
    DumbPreferredDepth = 0x3,
    /// <summary>Supports PRIME dma-buf import/export (<c>DRM_CAP_PRIME</c>).</summary>
    Prime = 0x5,
    /// <summary>Uses monotonic clock for vblank timestamps (<c>DRM_CAP_TIMESTAMP_MONOTONIC</c>).</summary>
    TimestampMonotonic = 0x6,
    /// <summary>Supports async page flips (<c>DRM_CAP_ASYNC_PAGE_FLIP</c>).</summary>
    AsyncPageFlip = 0x7,
    /// <summary>Width of a cursor that the card can show (<c>DRM_CAP_CURSOR_WIDTH</c>).</summary>
    CursorWidth = 0x8,
    /// <summary>Height of a cursor that the card can show (<c>DRM_CAP_CURSOR_HEIGHT</c>).</summary>
    CursorHeight = 0x9,
    /// <summary>Supports DRM syncobj (<c>DRM_CAP_SYNCOBJ</c>).</summary>
    SyncObj = 0x13,
    /// <summary>Supports DRM timeline syncobj (<c>DRM_CAP_SYNCOBJ_TIMELINE</c>).</summary>
    SyncObjTimeline = 0x14,
}

/// <summary>
/// Linux kernel UAPI <c>struct drm_version</c> (64 bytes on 64-bit platforms).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrmVersion
{
    /// <summary>Major version (<c>version_major</c>).</summary>
    public int VersionMajor;
    /// <summary>Minor version (<c>version_minor</c>).</summary>
    public int VersionMinor;
    /// <summary>Patch level (<c>version_patchlevel</c>).</summary>
    public int VersionPatchLevel;
    private int _pad;
    /// <summary>Length of <see cref="Name"/> buffer (<c>name_len</c>).</summary>
    public nuint NameLen;
    /// <summary>Pointer to driver name buffer (<c>name</c>).</summary>
    public nint Name;
    /// <summary>Length of <see cref="Date"/> buffer (<c>date_len</c>).</summary>
    public nuint DateLen;
    /// <summary>Pointer to driver date buffer (<c>date</c>).</summary>
    public nint Date;
    /// <summary>Length of <see cref="Desc"/> buffer (<c>desc_len</c>).</summary>
    public nuint DescLen;
    /// <summary>Pointer to driver description buffer (<c>desc</c>).</summary>
    public nint Desc;
}

/// <summary>
/// Linux kernel UAPI <c>struct drm_get_cap</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrmGetCap
{
    /// <summary>Capability identifier (<c>capability</c>).</summary>
    public ulong Capability;
    /// <summary>Returned capability value (<c>value</c>).</summary>
    public ulong Value;
}

/// <summary>
/// Linux kernel UAPI <c>struct drm_mode_create_dumb</c> (32 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrmModeCreateDumb
{
    /// <summary>Buffer height in pixels (<c>height</c>).</summary>
    public uint Height;
    /// <summary>Buffer width in pixels (<c>width</c>).</summary>
    public uint Width;
    /// <summary>Bits per pixel (<c>bpp</c>).</summary>
    public uint BitsPerPixel;
    /// <summary>Creation flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Returned GEM buffer handle (<c>handle</c>).</summary>
    public uint Handle;
    /// <summary>Returned row stride in bytes (<c>pitch</c>).</summary>
    public uint Pitch;
    /// <summary>Returned total buffer size in bytes (<c>size</c>).</summary>
    public ulong Size;
}

/// <summary>
/// Linux kernel UAPI <c>struct drm_mode_map_dumb</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrmModeMapDumb
{
    /// <summary>GEM handle of dumb buffer to map (<c>handle</c>).</summary>
    public uint Handle;
    private uint _pad;
    /// <summary>Returned fake offset to pass to <c>mmap(2)</c> on the DRM FD (<c>offset</c>).</summary>
    public ulong Offset;
}

/// <summary>
/// Linux kernel UAPI <c>struct drm_mode_destroy_dumb</c> (4 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrmModeDestroyDumb
{
    /// <summary>GEM handle of dumb buffer to destroy (<c>handle</c>).</summary>
    public uint Handle;
}

/// <summary>What <c>DRM_IOCTL_MODE_CURSOR2</c> changes.</summary>
[Flags]
public enum DrmCursorChanges : uint
{
    /// <summary>The picture and its hotspot (<c>DRM_MODE_CURSOR_BO</c>).</summary>
    Picture = 0x1,
    /// <summary>The position (<c>DRM_MODE_CURSOR_MOVE</c>).</summary>
    Position = 0x2,
}

/// <summary>
/// Linux kernel UAPI <c>struct drm_mode_cursor2</c> (36 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrmModeCursor2
{
    /// <summary>What to change (<c>flags</c>).</summary>
    public DrmCursorChanges Changes;
    /// <summary>Number of the CRTC whose cursor it is (<c>crtc_id</c>).</summary>
    public uint CrtcId;
    /// <summary>Position of the left column of the picture, without regard to the hotspot. It can be negative (<c>x</c>).</summary>
    public int X;
    /// <summary>Position of the top row of the picture, without regard to the hotspot. It can be negative (<c>y</c>).</summary>
    public int Y;
    /// <summary>Picture width in pixels (<c>width</c>).</summary>
    public uint Width;
    /// <summary>Picture height in pixels (<c>height</c>).</summary>
    public uint Height;
    /// <summary>GEM handle of the picture, whose lines follow each other without a gap, or 0 to hide the cursor (<c>handle</c>).</summary>
    public uint Handle;
    /// <summary>Column of the picture that points at something. Only a virtual card uses it (<c>hot_x</c>).</summary>
    public int HotspotX;
    /// <summary>Row of the picture that points at something. Only a virtual card uses it (<c>hot_y</c>).</summary>
    public int HotspotY;
}

/// <summary>
/// Linux kernel UAPI <c>struct drm_prime_handle</c> (12 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DrmPrimeHandle
{
    /// <summary>DRM GEM handle (<c>handle</c>).</summary>
    public uint Handle;
    /// <summary>Flags (for example <c>O_CLOEXEC | O_RDWR</c> when exporting) (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Exported or imported <c>dma-buf</c> file descriptor (<c>fd</c>).</summary>
    public int Fd;
}

/// <summary>
/// Minimal versioned Linux DRM dumb-buffer and PRIME <c>ioctl(2)</c> constants and typed wrappers.
/// </summary>
public static class DrmIoctl
{
    private const byte DrmMagic = (byte)'d';

    /// <summary><c>DRM_IOCTL_VERSION</c> (<c>0xC0406400</c>).</summary>
    public static readonly uint Version = LinuxIoctl.IoWR<DrmVersion>(DrmMagic, 0x00);

    /// <summary><c>DRM_IOCTL_GET_CAP</c> (<c>0xC010640C</c>).</summary>
    public static readonly uint GetCap = LinuxIoctl.IoWR<DrmGetCap>(DrmMagic, 0x0C);

    /// <summary><c>DRM_IOCTL_PRIME_HANDLE_TO_FD</c> (<c>0xC00C642D</c>).</summary>
    public static readonly uint PrimeHandleToFd = LinuxIoctl.IoWR<DrmPrimeHandle>(DrmMagic, 0x2D);

    /// <summary><c>DRM_IOCTL_PRIME_FD_TO_HANDLE</c> (<c>0xC00C642E</c>).</summary>
    public static readonly uint PrimeFdToHandle = LinuxIoctl.IoWR<DrmPrimeHandle>(DrmMagic, 0x2E);

    /// <summary><c>DRM_IOCTL_MODE_CREATE_DUMB</c> (<c>0xC02064B2</c>).</summary>
    public static readonly uint ModeCreateDumb = LinuxIoctl.IoWR<DrmModeCreateDumb>(DrmMagic, 0xB2);

    /// <summary><c>DRM_IOCTL_MODE_MAP_DUMB</c> (<c>0xC01064B3</c>).</summary>
    public static readonly uint ModeMapDumb = LinuxIoctl.IoWR<DrmModeMapDumb>(DrmMagic, 0xB3);

    /// <summary><c>DRM_IOCTL_MODE_DESTROY_DUMB</c> (<c>0xC00464B4</c>).</summary>
    public static readonly uint ModeDestroyDumb = LinuxIoctl.IoWR<DrmModeDestroyDumb>(DrmMagic, 0xB4);

    /// <summary><c>DRM_IOCTL_MODE_CURSOR2</c> (<c>0xC02464BB</c>).</summary>
    public static readonly uint ModeCursor2 = LinuxIoctl.IoWR<DrmModeCursor2>(DrmMagic, 0xBB);

    /// <summary>Gets the name of the DRM driver of a device, such as <c>virtio_gpu</c> or <c>i915</c>, via <c>DRM_IOCTL_VERSION</c>. The driver in sysfs can be the one of the bus.</summary>
    public static unsafe LinuxResult<string> GetDriverName(BorrowedFd drmFd)
    {
        byte* name = stackalloc byte[64];
        var req = new DrmVersion { Name = (nint)name, NameLen = 64 };
        var res = LinuxIoctl.InvokeReadWrite(drmFd, Version, ref req);
        return res.IsError ? res.Error : LinuxResult<string>.Success(Encoding.ASCII.GetString(name, (int)Math.Min(req.NameLen, 64)));
    }

    /// <summary>Queries a DRM device capability via <c>DRM_IOCTL_GET_CAP</c>.</summary>
    public static LinuxResult<ulong> GetCapability(BorrowedFd drmFd, DrmCapability capability)
    {
        var req = new DrmGetCap { Capability = (ulong)capability };
        var res = LinuxIoctl.InvokeReadWrite(drmFd, GetCap, ref req);
        return res.IsError ? res.Error : LinuxResult<ulong>.Success(req.Value);
    }

    /// <summary>Creates a dumb scanout buffer via <c>DRM_IOCTL_MODE_CREATE_DUMB</c>.</summary>
    public static LinuxResult<DrmModeCreateDumb> CreateDumbBuffer(BorrowedFd drmFd, uint width, uint height, uint bitsPerPixel = 32)
    {
        var req = new DrmModeCreateDumb { Width = width, Height = height, BitsPerPixel = bitsPerPixel };
        var res = LinuxIoctl.InvokeReadWrite(drmFd, ModeCreateDumb, ref req);
        return res.IsError ? res.Error : LinuxResult<DrmModeCreateDumb>.Success(req);
    }

    /// <summary>Prepares a dumb buffer for <c>mmap(2)</c> and returns the mapping offset via <c>DRM_IOCTL_MODE_MAP_DUMB</c>.</summary>
    public static LinuxResult<ulong> MapDumbBuffer(BorrowedFd drmFd, uint handle)
    {
        var req = new DrmModeMapDumb { Handle = handle };
        var res = LinuxIoctl.InvokeReadWrite(drmFd, ModeMapDumb, ref req);
        return res.IsError ? res.Error : LinuxResult<ulong>.Success(req.Offset);
    }

    /// <summary>Destroys a dumb buffer via <c>DRM_IOCTL_MODE_DESTROY_DUMB</c>.</summary>
    public static LinuxResult DestroyDumbBuffer(BorrowedFd drmFd, uint handle)
    {
        var req = new DrmModeDestroyDumb { Handle = handle };
        return LinuxIoctl.InvokeReadWrite(drmFd, ModeDestroyDumb, ref req);
    }

    /// <summary>
    /// Changes the cursor of a CRTC via <c>DRM_IOCTL_MODE_CURSOR2</c>. The picture, its hotspot and the position change in one step, which two calls of <c>libdrm</c> cannot do. With some drivers, the
    /// call waits until the screen shows the last picture that was sent to it.
    /// </summary>
    public static LinuxResult SetCursor(BorrowedFd drmFd, in DrmModeCursor2 cursor)
    {
        // Like drmIoctl: a signal ends the call before it has changed something.
        LinuxResult result;
        do
        {
            DrmModeCursor2 req = cursor;
            result = LinuxIoctl.InvokeReadWrite(drmFd, ModeCursor2, ref req);
        }
        while (result.IsError && (result.Error == LinuxError.Interrupted || result.Error == LinuxError.TryAgain));
        return result;
    }

    /// <summary>Exports a DRM GEM handle as an owned <c>dma-buf</c> FD (marked <c>O_CLOEXEC</c>) via <c>DRM_IOCTL_PRIME_HANDLE_TO_FD</c>.</summary>
    public static LinuxResult<OwnedFd> ExportPrimeFd(BorrowedFd drmFd, uint handle, bool readWrite = true)
    {
        const uint OCloExec = 0x80000u;
        const uint ORdWr = 2u;
        var req = new DrmPrimeHandle
        {
            Handle = handle,
            Flags = OCloExec | (readWrite ? ORdWr : 0u),
            Fd = -1,
        };
        var res = LinuxIoctl.InvokeReadWrite(drmFd, PrimeHandleToFd, ref req);
        return res.IsError ? res.Error : LinuxResult<OwnedFd>.Success(new OwnedFd(req.Fd));
    }

    /// <summary>Imports a <c>dma-buf</c> FD into a DRM device as a GEM handle via <c>DRM_IOCTL_PRIME_FD_TO_HANDLE</c>.</summary>
    public static LinuxResult<uint> ImportPrimeFd(BorrowedFd drmFd, BorrowedFd dmaBufFd)
    {
        var req = new DrmPrimeHandle { Fd = dmaBufFd.RawFd };
        var res = LinuxIoctl.InvokeReadWrite(drmFd, PrimeFdToHandle, ref req);
        return res.IsError ? res.Error : LinuxResult<uint>.Success(req.Handle);
    }
}
