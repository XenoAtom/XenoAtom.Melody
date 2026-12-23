using System.Runtime.CompilerServices;
using XenoAtom.Interop;

namespace XenoAtom.Melody.Graphics;

/// <summary>
/// Linux DRM FourCC pixel format codes used by KMS framebuffers, GBM buffers, and client surfaces.
/// </summary>
public enum DrmPixelFormat : uint
{
    /// <summary>Invalid or unspecified pixel format (<c>DRM_FORMAT_INVALID</c>).</summary>
    Invalid = libdrm.DRM_FORMAT_INVALID,

    /// <summary>16-bit RGB 5:6:5 little-endian (<c>DRM_FORMAT_RGB565</c>).</summary>
    Rgb565 = libdrm.DRM_FORMAT_RGB565,

    /// <summary>32-bit X:R:G:B 8:8:8:8 little-endian (<c>DRM_FORMAT_XRGB8888</c>; memory bytes B, G, R, X).</summary>
    Xrgb8888 = libdrm.DRM_FORMAT_XRGB8888,

    /// <summary>32-bit A:R:G:B 8:8:8:8 little-endian (<c>DRM_FORMAT_ARGB8888</c>; memory bytes B, G, R, A).</summary>
    Argb8888 = libdrm.DRM_FORMAT_ARGB8888,

    /// <summary>32-bit X:B:G:R 8:8:8:8 little-endian (<c>DRM_FORMAT_XBGR8888</c>; memory bytes R, G, B, X).</summary>
    Xbgr8888 = libdrm.DRM_FORMAT_XBGR8888,

    /// <summary>32-bit A:B:G:R 8:8:8:8 little-endian (<c>DRM_FORMAT_ABGR8888</c>; memory bytes R, G, B, A).</summary>
    Abgr8888 = libdrm.DRM_FORMAT_ABGR8888,

    /// <summary>32-bit R:G:B:X 8:8:8:8 little-endian (<c>DRM_FORMAT_RGBX8888</c>).</summary>
    Rgbx8888 = libdrm.DRM_FORMAT_RGBX8888,

    /// <summary>32-bit R:G:B:A 8:8:8:8 little-endian (<c>DRM_FORMAT_RGBA8888</c>).</summary>
    Rgba8888 = libdrm.DRM_FORMAT_RGBA8888,

    /// <summary>32-bit B:G:R:X 8:8:8:8 little-endian (<c>DRM_FORMAT_BGRX8888</c>).</summary>
    Bgrx8888 = libdrm.DRM_FORMAT_BGRX8888,

    /// <summary>32-bit B:G:R:A 8:8:8:8 little-endian (<c>DRM_FORMAT_BGRA8888</c>).</summary>
    Bgra8888 = libdrm.DRM_FORMAT_BGRA8888,

    /// <summary>Semi-planar 4:2:0 Y + interleaved UV (<c>DRM_FORMAT_NV12</c>).</summary>
    Nv12 = libdrm.DRM_FORMAT_NV12,
}

/// <summary>
/// Well-known Linux DRM format modifier constants and helpers.
/// </summary>
public static class DrmFormatModifiers
{
    /// <summary>Linear (non-tiled) memory layout (<c>DRM_FORMAT_MOD_LINEAR</c> = 0).</summary>
    public const ulong Linear = libdrm.DRM_FORMAT_MOD_LINEAR;

    /// <summary>Invalid/unspecified modifier sentinel (<c>DRM_FORMAT_MOD_INVALID</c>).</summary>
    public const ulong Invalid = libdrm.DRM_FORMAT_MOD_INVALID;

    /// <summary>Gets the 8-bit vendor prefix encoded in the top byte of a DRM format modifier.</summary>
    /// <param name="modifier">The 64-bit DRM format modifier.</param>
    /// <returns>The vendor code byte.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte GetVendor(ulong modifier) => (byte)(modifier >> 56);
}

/// <summary>
/// Describes a single supported DRM pixel format and format modifier pair.
/// </summary>
/// <param name="Format">The DRM FourCC pixel format.</param>
/// <param name="Modifier">The 64-bit DRM format modifier.</param>
public readonly record struct DrmFormatModifierPair(DrmPixelFormat Format, ulong Modifier);

/// <summary>
/// Metadata and conversion helpers for <see cref="DrmPixelFormat"/>.
/// </summary>
public static class DrmPixelFormatInfo
{
    /// <summary>
    /// Builds a DRM FourCC code from four ASCII characters.
    /// </summary>
    /// <param name="a">First character (least significant byte).</param>
    /// <param name="b">Second character.</param>
    /// <param name="c">Third character.</param>
    /// <param name="d">Fourth character (most significant byte).</param>
    /// <returns>The packed 32-bit FourCC value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint FourCc(byte a, byte b, byte c, byte d) =>
        a | ((uint)b << 8) | ((uint)c << 16) | ((uint)d << 24);

    /// <summary>
    /// Formats a DRM pixel format code as a 4-character ASCII FourCC string.
    /// </summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>A 4-character FourCC string or <c>"INVALID"</c> for <see cref="DrmPixelFormat.Invalid"/>.</returns>
    public static string ToFourCcString(DrmPixelFormat format)
    {
        uint v = (uint)format;
        if (v == 0)
        {
            return "INVALID";
        }

        Span<char> chars = stackalloc char[4];
        chars[0] = ToPrintableAscii((byte)(v & 0xFF));
        chars[1] = ToPrintableAscii((byte)((v >> 8) & 0xFF));
        chars[2] = ToPrintableAscii((byte)((v >> 16) & 0xFF));
        chars[3] = ToPrintableAscii((byte)((v >> 24) & 0xFF));
        return new string(chars);
    }

    /// <summary>
    /// Returns the number of logical planes required by <paramref name="format"/> in a linear layout.
    /// </summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>The logical plane count, or <c>0</c> if the format is unknown.</returns>
    public static int GetLinearPlaneCount(DrmPixelFormat format) => format switch
    {
        DrmPixelFormat.Xrgb8888 or
        DrmPixelFormat.Argb8888 or
        DrmPixelFormat.Xbgr8888 or
        DrmPixelFormat.Abgr8888 or
        DrmPixelFormat.Rgbx8888 or
        DrmPixelFormat.Rgba8888 or
        DrmPixelFormat.Bgrx8888 or
        DrmPixelFormat.Bgra8888 or
        DrmPixelFormat.Rgb565 => 1,
        DrmPixelFormat.Nv12 => 2,
        _ => 0,
    };

    /// <summary>
    /// Returns the bits-per-pixel for single-plane packed RGB/RGBA formats.
    /// </summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>Bits per pixel (<c>32</c> or <c>16</c>), or <c>0</c> for multi-planar/unknown formats.</returns>
    public static int GetBitsPerPixel(DrmPixelFormat format) => format switch
    {
        DrmPixelFormat.Xrgb8888 or
        DrmPixelFormat.Argb8888 or
        DrmPixelFormat.Xbgr8888 or
        DrmPixelFormat.Abgr8888 or
        DrmPixelFormat.Rgbx8888 or
        DrmPixelFormat.Rgba8888 or
        DrmPixelFormat.Bgrx8888 or
        DrmPixelFormat.Bgra8888 => 32,
        DrmPixelFormat.Rgb565 => 16,
        _ => 0,
    };

    /// <summary>
    /// Returns the bytes-per-pixel for single-plane packed formats.
    /// </summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>Bytes per pixel, or <c>0</c> if not a packed single-plane format.</returns>
    public static int GetBytesPerPixel(DrmPixelFormat format) => GetBitsPerPixel(format) / 8;

    /// <summary>
    /// Computes the minimum row byte width and height for plane <paramref name="planeIndex"/> of a linear image.
    /// </summary>
    /// <param name="format">The DRM pixel format.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="planeIndex">Zero-based plane index.</param>
    /// <param name="minRowBytes">Receives the minimum valid stride in bytes for the plane.</param>
    /// <param name="planeHeight">Receives the plane height in rows.</param>
    /// <returns><see langword="true"/> if the plane geometry is valid; otherwise <see langword="false"/>.</returns>
    public static bool TryGetLinearPlaneGeometry(
        DrmPixelFormat format,
        int width,
        int height,
        int planeIndex,
        out long minRowBytes,
        out int planeHeight)
    {
        minRowBytes = 0;
        planeHeight = 0;

        if (width <= 0 || height <= 0 || planeIndex < 0)
        {
            return false;
        }

        if (format == DrmPixelFormat.Nv12)
        {
            if ((width & 1) != 0 || (height & 1) != 0)
            {
                return false;
            }

            if (planeIndex == 0)
            {
                minRowBytes = width;
                planeHeight = height;
                return true;
            }

            if (planeIndex == 1)
            {
                minRowBytes = width; // Interleaved U+V at half width = width bytes
                planeHeight = height / 2;
                return true;
            }

            return false;
        }

        int bpp = GetBytesPerPixel(format);
        if (bpp <= 0 || planeIndex != 0)
        {
            return false;
        }

        minRowBytes = (long)width * bpp;
        planeHeight = height;
        return true;
    }

    /// <summary>Gets the same format without alpha. The memory is the same, and the alpha of each pixel counts as 1.</summary>
    /// <param name="format">The format.</param>
    /// <returns>The format, or <paramref name="format"/> when it has no alpha.</returns>
    public static DrmPixelFormat GetOpaque(DrmPixelFormat format) => format switch
    {
        DrmPixelFormat.Argb8888 => DrmPixelFormat.Xrgb8888,
        DrmPixelFormat.Abgr8888 => DrmPixelFormat.Xbgr8888,
        _ => format,
    };

    /// <summary>
    /// Returns whether <paramref name="format"/> is supported as a scanout framebuffer format in Melody V1.
    /// </summary>
    /// <param name="format">The DRM pixel format.</param>
    /// <returns><see langword="true"/> if supported for primary scanout.</returns>
    public static bool IsSupportedForScanout(DrmPixelFormat format) => format is
        DrmPixelFormat.Xrgb8888 or
        DrmPixelFormat.Argb8888 or
        DrmPixelFormat.Xbgr8888 or
        DrmPixelFormat.Abgr8888;

    /// <summary>
    /// Returns whether <paramref name="format"/> is supported for V1b multi-process client surfaces.
    /// </summary>
    /// <param name="format">The DRM pixel format.</param>
    /// <returns><see langword="true"/> if accepted by the client surface protocol.</returns>
    public static bool IsSupportedForClientSurface(DrmPixelFormat format) => format is
        DrmPixelFormat.Xrgb8888 or
        DrmPixelFormat.Argb8888 or
        DrmPixelFormat.Xbgr8888 or
        DrmPixelFormat.Abgr8888 or
        DrmPixelFormat.Rgb565 or
        DrmPixelFormat.Nv12;

    /// <summary>
    /// Attempts to map a <see cref="DrmPixelFormat"/> to the corresponding Vulkan <see cref="vulkan.VkFormat"/>.
    /// </summary>
    /// <param name="format">The DRM pixel format.</param>
    /// <param name="vkFormat">Receives the matching <see cref="vulkan.VkFormat"/>.</param>
    /// <returns><see langword="true"/> if a direct Vulkan mapping exists; otherwise <see langword="false"/>.</returns>
    public static bool TryGetVulkanFormat(DrmPixelFormat format, out vulkan.VkFormat vkFormat)
    {
        switch (format)
        {
            case DrmPixelFormat.Xrgb8888:
            case DrmPixelFormat.Argb8888:
                vkFormat = vulkan.VK_FORMAT_B8G8R8A8_UNORM;
                return true;
            case DrmPixelFormat.Xbgr8888:
            case DrmPixelFormat.Abgr8888:
                vkFormat = vulkan.VK_FORMAT_R8G8B8A8_UNORM;
                return true;
            case DrmPixelFormat.Rgb565:
                vkFormat = vulkan.VK_FORMAT_R5G6B5_UNORM_PACK16;
                return true;
            default:
                vkFormat = vulkan.VK_FORMAT_UNDEFINED;
                return false;
        }
    }

    private static char ToPrintableAscii(byte b) => b is >= 0x20 and <= 0x7E ? (char)b : '?';
}

/// <summary>
/// Immutable set of supported DRM pixel format and modifier combinations, supporting intersection between
/// KMS plane capabilities and Vulkan physical device capabilities.
/// </summary>
public sealed class DrmFormatModifierSet
{
    private readonly DrmFormatModifierPair[] _pairs;

    /// <summary>
    /// Gets an empty <see cref="DrmFormatModifierSet"/>.
    /// </summary>
    public static DrmFormatModifierSet Empty { get; } = new(Array.Empty<DrmFormatModifierPair>());

    /// <summary>
    /// Initializes a new <see cref="DrmFormatModifierSet"/> with the specified pairs (deduplicated preserving order).
    /// </summary>
    /// <param name="pairs">The format/modifier pairs.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="pairs"/> is <see langword="null"/>.</exception>
    public DrmFormatModifierSet(IEnumerable<DrmFormatModifierPair> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        var list = new List<DrmFormatModifierPair>();
        var seen = new HashSet<DrmFormatModifierPair>();
        foreach (var pair in pairs)
        {
            if (pair.Format != DrmPixelFormat.Invalid && seen.Add(pair))
            {
                list.Add(pair);
            }
        }

        _pairs = list.ToArray();
    }

    /// <summary>Gets all distinct format/modifier pairs in this set.</summary>
    public ReadOnlySpan<DrmFormatModifierPair> Pairs => _pairs;

    /// <summary>Gets the number of pairs in this set.</summary>
    public int Count => _pairs.Length;

    /// <summary>Gets a value indicating whether the set contains no pairs.</summary>
    public bool IsEmpty => _pairs.Length == 0;

    /// <summary>
    /// Returns whether the set contains the specified format and modifier.
    /// </summary>
    /// <param name="format">The pixel format.</param>
    /// <param name="modifier">The DRM format modifier.</param>
    /// <returns><see langword="true"/> if present; otherwise <see langword="false"/>.</returns>
    public bool Contains(DrmPixelFormat format, ulong modifier)
    {
        var target = new DrmFormatModifierPair(format, modifier);
        foreach (var pair in _pairs)
        {
            if (pair == target)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns all supported modifiers for <paramref name="format"/>.
    /// </summary>
    /// <param name="format">The pixel format to filter by.</param>
    /// <returns>An array of matching DRM format modifiers.</returns>
    public ulong[] GetModifiersForFormat(DrmPixelFormat format)
    {
        var result = new List<ulong>();
        foreach (var pair in _pairs)
        {
            if (pair.Format == format)
            {
                result.Add(pair.Modifier);
            }
        }

        return result.ToArray();
    }

    /// <summary>
    /// Computes the intersection of this set with <paramref name="other"/>, preserving the ordering of this set.
    /// </summary>
    /// <param name="other">The other format/modifier set.</param>
    /// <returns>A new <see cref="DrmFormatModifierSet"/> containing only pairs present in both sets.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="other"/> is <see langword="null"/>.</exception>
    public DrmFormatModifierSet Intersect(DrmFormatModifierSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (_pairs.Length == 0 || other._pairs.Length == 0)
        {
            return Empty;
        }

        var result = new List<DrmFormatModifierPair>();
        foreach (var pair in _pairs)
        {
            if (other.Contains(pair.Format, pair.Modifier))
            {
                result.Add(pair);
            }
        }

        return result.Count == 0 ? Empty : new DrmFormatModifierSet(result);
    }
}
