using System.Runtime.CompilerServices;
using XenoAtom.Interop;

namespace XenoAtom.Melody.Graphics;

/// <summary>
/// Linux DRM FourCC codes of the pixel formats that apps and screens use here. A card can have others, with values that have no name.
/// </summary>
public enum DrmPixelFormat : uint
{
    /// <summary>Invalid or unspecified pixel format (<c>DRM_FORMAT_INVALID</c>).</summary>
    Invalid = libdrm.DRM_FORMAT_INVALID,

    /// <summary>32-bit X:R:G:B 8:8:8:8 little-endian (<c>DRM_FORMAT_XRGB8888</c>; memory bytes B, G, R, X).</summary>
    Xrgb8888 = libdrm.DRM_FORMAT_XRGB8888,

    /// <summary>32-bit A:R:G:B 8:8:8:8 little-endian (<c>DRM_FORMAT_ARGB8888</c>; memory bytes B, G, R, A).</summary>
    Argb8888 = libdrm.DRM_FORMAT_ARGB8888,

    /// <summary>32-bit X:B:G:R 8:8:8:8 little-endian (<c>DRM_FORMAT_XBGR8888</c>; memory bytes R, G, B, X).</summary>
    Xbgr8888 = libdrm.DRM_FORMAT_XBGR8888,

    /// <summary>32-bit A:B:G:R 8:8:8:8 little-endian (<c>DRM_FORMAT_ABGR8888</c>; memory bytes R, G, B, A).</summary>
    Abgr8888 = libdrm.DRM_FORMAT_ABGR8888,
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

    /// <summary>Gets the same format without alpha. The memory is the same, and the alpha of each pixel counts as 1.</summary>
    /// <param name="format">The format.</param>
    /// <returns>The format, or <paramref name="format"/> when it has no alpha.</returns>
    public static DrmPixelFormat GetOpaque(DrmPixelFormat format) => format switch
    {
        DrmPixelFormat.Argb8888 => DrmPixelFormat.Xrgb8888,
        DrmPixelFormat.Abgr8888 => DrmPixelFormat.Xbgr8888,
        _ => format,
    };

    private static char ToPrintableAscii(byte b) => b is >= 0x20 and <= 0x7E ? (char)b : '?';
}

/// <summary>
/// Immutable set of the DRM pixel formats and modifiers that a plane can show.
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
}
