using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace XenoAtom.Melody.Graphics;

/// <summary>
/// Fast, bounds-checked, row-stride-aware pixel conversion and copy helpers for CPU scanout presentation
/// (for example, Vulkan RGBA8 readback buffers copied into DRM KMS dumb buffers with distinct row pitches).
/// Exact in-place operations are supported. Partially overlapping strided/converting views are rejected
/// before writing; tightly packed raw copies have <see cref="Span{T}.CopyTo"/> overlap semantics.
/// </summary>
public static class PixelBlit
{
    private static readonly Vector128<byte> SwizzleRgbaBgraMask = Vector128.Create(
        (byte)2, 1, 0, 3,
        6, 5, 4, 7,
        10, 9, 8, 11,
        14, 13, 12, 15);

    private static readonly Vector128<byte> OpaqueAlphaMask = Vector128.Create(
        (byte)0x00, 0x00, 0x00, 0xFF,
        0x00, 0x00, 0x00, 0xFF,
        0x00, 0x00, 0x00, 0xFF,
        0x00, 0x00, 0x00, 0xFF);

    /// <summary>
    /// Validates source and destination 2D row-strided byte buffer bounds without integer overflow.
    /// </summary>
    /// <param name="srcLength">Source buffer length in bytes.</param>
    /// <param name="srcStride">Source row pitch in bytes.</param>
    /// <param name="dstLength">Destination buffer length in bytes.</param>
    /// <param name="dstStride">Destination row pitch in bytes.</param>
    /// <param name="rowBytes">Active byte width of a single pixel row.</param>
    /// <param name="height">Number of rows to copy.</param>
    /// <returns><see langword="true"/> if all dimensions, strides, and byte extents are valid; otherwise <see langword="false"/>.</returns>
    public static bool TryValidateLayout(
        int srcLength,
        int srcStride,
        int dstLength,
        int dstStride,
        long rowBytes,
        int height)
    {
        if (rowBytes <= 0 || height <= 0 || srcLength < 0 || dstLength < 0)
        {
            return false;
        }

        if (srcStride < rowBytes || dstStride < rowBytes)
        {
            return false;
        }

        try
        {
            long requiredSrc = checked((long)(height - 1) * srcStride + rowBytes);
            long requiredDst = checked((long)(height - 1) * dstStride + rowBytes);
            return requiredSrc <= srcLength && requiredDst <= dstLength;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies raw pixel rows from <paramref name="src"/> to <paramref name="dst"/> respecting distinct row strides.
    /// </summary>
    /// <param name="src">Source pixel bytes.</param>
    /// <param name="srcStride">Source row pitch in bytes.</param>
    /// <param name="dst">Destination pixel bytes.</param>
    /// <param name="dstStride">Destination row pitch in bytes.</param>
    /// <param name="rowBytes">Active bytes per row to copy.</param>
    /// <param name="height">Number of rows to copy.</param>
    /// <returns>Total active bytes copied (<c>rowBytes * height</c>).</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when dimensions or strides are invalid.</exception>
    /// <exception cref="ArgumentException">Thrown when source or destination buffers are too small.</exception>
    public static long CopyRows(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int rowBytes,
        int height)
    {
        ValidateLayoutOrThrow(src.Length, srcStride, dst.Length, dstStride, rowBytes, height);

        long totalBytes = (long)rowBytes * height;
        if (srcStride == rowBytes && dstStride == rowBytes && totalBytes <= int.MaxValue)
        {
            src.Slice(0, (int)totalBytes).CopyTo(dst.Slice(0, (int)totalBytes));
            return totalBytes;
        }

        ValidateOverlap(src, srcStride, dst, dstStride, rowBytes, height);
        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * srcStride;
            int dstOffset = y * dstStride;
            src.Slice(srcOffset, rowBytes).CopyTo(dst.Slice(dstOffset, rowBytes));
        }

        return totalBytes;
    }

    /// <summary>
    /// Converts 32-bit RGBA8 pixels (<c>[R, G, B, A]</c>) to DRM <c>XRGB8888</c> (<c>[B, G, R, 0xFF]</c>),
    /// honoring distinct Vulkan source pitch and KMS dumb-buffer destination stride.
    /// </summary>
    /// <param name="srcRgba">Source RGBA8 bytes.</param>
    /// <param name="srcStride">Source row pitch in bytes.</param>
    /// <param name="dstXrgb">Destination XRGB8888 bytes.</param>
    /// <param name="dstStride">Destination row pitch in bytes.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>Total active bytes written (<c>width * 4 * height</c>).</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when dimensions or strides are invalid or overflow.</exception>
    /// <exception cref="ArgumentException">Thrown when source or destination buffers are too small.</exception>
    public static long CopyRgba8ToXrgb8888(
        ReadOnlySpan<byte> srcRgba,
        int srcStride,
        Span<byte> dstXrgb,
        int dstStride,
        int width,
        int height)
    {
        long rowBytes = ComputeRowBytes32OrThrow(width, height);
        ValidateLayoutOrThrow(srcRgba.Length, srcStride, dstXrgb.Length, dstStride, rowBytes, height);
        ValidateOverlap(srcRgba, srcStride, dstXrgb, dstStride, (int)rowBytes, height);

        int rowBytesInt = (int)rowBytes;
        for (int y = 0; y < height; y++)
        {
            var srcRow = srcRgba.Slice(y * srcStride, rowBytesInt);
            var dstRow = dstXrgb.Slice(y * dstStride, rowBytesInt);
            SwizzleRow32(srcRow, dstRow, forceOpaqueAlpha: true);
        }

        return rowBytes * height;
    }

    /// <summary>
    /// Converts 32-bit RGBA8 pixels (<c>[R, G, B, A]</c>) to BGRA8 / DRM <c>ARGB8888</c> (<c>[B, G, R, A]</c>),
    /// preserving the alpha channel and honoring distinct source and destination strides.
    /// </summary>
    /// <param name="srcRgba">Source RGBA8 bytes.</param>
    /// <param name="srcStride">Source row pitch in bytes.</param>
    /// <param name="dstBgra">Destination BGRA8 bytes.</param>
    /// <param name="dstStride">Destination row pitch in bytes.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>Total active bytes written (<c>width * 4 * height</c>).</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when dimensions or strides are invalid or overflow.</exception>
    /// <exception cref="ArgumentException">Thrown when source or destination buffers are too small.</exception>
    public static long CopyRgba8ToBgra8(
        ReadOnlySpan<byte> srcRgba,
        int srcStride,
        Span<byte> dstBgra,
        int dstStride,
        int width,
        int height)
    {
        long rowBytes = ComputeRowBytes32OrThrow(width, height);
        ValidateLayoutOrThrow(srcRgba.Length, srcStride, dstBgra.Length, dstStride, rowBytes, height);
        ValidateOverlap(srcRgba, srcStride, dstBgra, dstStride, (int)rowBytes, height);

        int rowBytesInt = (int)rowBytes;
        for (int y = 0; y < height; y++)
        {
            var srcRow = srcRgba.Slice(y * srcStride, rowBytesInt);
            var dstRow = dstBgra.Slice(y * dstStride, rowBytesInt);
            SwizzleRow32(srcRow, dstRow, forceOpaqueAlpha: false);
        }

        return rowBytes * height;
    }

    /// <summary>
    /// Converts 32-bit BGRA8 / DRM <c>ARGB8888</c> pixels (<c>[B, G, R, A]</c>) to RGBA8 (<c>[R, G, B, A]</c>),
    /// honoring distinct source and destination strides.
    /// </summary>
    /// <param name="srcBgra">Source BGRA8 bytes.</param>
    /// <param name="srcStride">Source row pitch in bytes.</param>
    /// <param name="dstRgba">Destination RGBA8 bytes.</param>
    /// <param name="dstStride">Destination row pitch in bytes.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>Total active bytes written (<c>width * 4 * height</c>).</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when dimensions or strides are invalid or overflow.</exception>
    /// <exception cref="ArgumentException">Thrown when source or destination buffers are too small.</exception>
    public static long CopyBgra8ToRgba8(
        ReadOnlySpan<byte> srcBgra,
        int srcStride,
        Span<byte> dstRgba,
        int dstStride,
        int width,
        int height) =>
        // Swapping channels 0 and 2 is self-inverse.
        CopyRgba8ToBgra8(srcBgra, srcStride, dstRgba, dstStride, width, height);

    /// <summary>
    /// Copies and converts 32-bit RGBA8 pixels into a destination buffer formatted as <paramref name="dstFormat"/>.
    /// </summary>
    /// <param name="srcRgba">Source RGBA8 bytes.</param>
    /// <param name="srcStride">Source row pitch in bytes.</param>
    /// <param name="dst">Destination pixel bytes.</param>
    /// <param name="dstStride">Destination row pitch in bytes.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="dstFormat">Target 32-bit DRM scanout pixel format.</param>
    /// <returns>Total active bytes written.</returns>
    /// <exception cref="NotSupportedException">Thrown when <paramref name="dstFormat"/> is not a supported 32-bit scanout format.</exception>
    public static long CopyRgba8ToFormat(
        ReadOnlySpan<byte> srcRgba,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        DrmPixelFormat dstFormat)
    {
        return dstFormat switch
        {
            DrmPixelFormat.Xrgb8888 => CopyRgba8ToXrgb8888(srcRgba, srcStride, dst, dstStride, width, height),
            DrmPixelFormat.Argb8888 => CopyRgba8ToBgra8(srcRgba, srcStride, dst, dstStride, width, height),
            DrmPixelFormat.Abgr8888 => CopyRows(srcRgba, srcStride, dst, dstStride, checked((int)ComputeRowBytes32OrThrow(width, height)), height),
            DrmPixelFormat.Xbgr8888 => CopyRgba8ToXbgr8888(srcRgba, srcStride, dst, dstStride, width, height),
            _ => throw new NotSupportedException($"Unsupported destination scanout format: {DrmPixelFormatInfo.ToFourCcString(dstFormat)}."),
        };
    }

    private static long CopyRgba8ToXbgr8888(
        ReadOnlySpan<byte> srcRgba,
        int srcStride,
        Span<byte> dstXbgr,
        int dstStride,
        int width,
        int height)
    {
        long rowBytes = ComputeRowBytes32OrThrow(width, height);
        ValidateLayoutOrThrow(srcRgba.Length, srcStride, dstXbgr.Length, dstStride, rowBytes, height);
        ValidateOverlap(srcRgba, srcStride, dstXbgr, dstStride, (int)rowBytes, height);

        int rowBytesInt = (int)rowBytes;
        for (int y = 0; y < height; y++)
        {
            var srcRow = srcRgba.Slice(y * srcStride, rowBytesInt);
            var dstRow = dstXbgr.Slice(y * dstStride, rowBytesInt);

            int i = 0;
            if (Vector128.IsHardwareAccelerated && rowBytesInt >= Vector128<byte>.Count)
            {
                ref byte srcRef = ref MemoryMarshal.GetReference(srcRow);
                ref byte dstRef = ref MemoryMarshal.GetReference(dstRow);
                int simdEnd = rowBytesInt - Vector128<byte>.Count;
                for (; i <= simdEnd; i += Vector128<byte>.Count)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                    Vector128.StoreUnsafe(v | OpaqueAlphaMask, ref dstRef, (nuint)i);
                }
            }

            for (; i < rowBytesInt; i += 4)
            {
                dstRow[i] = srcRow[i];
                dstRow[i + 1] = srcRow[i + 1];
                dstRow[i + 2] = srcRow[i + 2];
                dstRow[i + 3] = 0xFF;
            }
        }

        return rowBytes * height;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SwizzleRow32(ReadOnlySpan<byte> srcRow, Span<byte> dstRow, bool forceOpaqueAlpha)
    {
        int length = srcRow.Length;
        int i = 0;

        if (Vector128.IsHardwareAccelerated && length >= Vector128<byte>.Count)
        {
            ref byte srcRef = ref MemoryMarshal.GetReference(srcRow);
            ref byte dstRef = ref MemoryMarshal.GetReference(dstRow);
            var mask = SwizzleRgbaBgraMask;
            int simdEnd = length - Vector128<byte>.Count;

            if (forceOpaqueAlpha)
            {
                var alpha = OpaqueAlphaMask;
                for (; i <= simdEnd; i += Vector128<byte>.Count)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                    var swizzled = Vector128.Shuffle(v, mask) | alpha;
                    Vector128.StoreUnsafe(swizzled, ref dstRef, (nuint)i);
                }
            }
            else
            {
                for (; i <= simdEnd; i += Vector128<byte>.Count)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                    var swizzled = Vector128.Shuffle(v, mask);
                    Vector128.StoreUnsafe(swizzled, ref dstRef, (nuint)i);
                }
            }
        }

        if (forceOpaqueAlpha)
        {
            for (; i < length; i += 4)
            {
                byte r = srcRow[i];
                byte g = srcRow[i + 1];
                byte b = srcRow[i + 2];
                dstRow[i] = b;
                dstRow[i + 1] = g;
                dstRow[i + 2] = r;
                dstRow[i + 3] = 0xFF;
            }
        }
        else
        {
            for (; i < length; i += 4)
            {
                byte r = srcRow[i];
                byte g = srcRow[i + 1];
                byte b = srcRow[i + 2];
                byte a = srcRow[i + 3];
                dstRow[i] = b;
                dstRow[i + 1] = g;
                dstRow[i + 2] = r;
                dstRow[i + 3] = a;
            }
        }
    }

    private static void ValidateOverlap(
        ReadOnlySpan<byte> src, int srcStride, Span<byte> dst, int dstStride, int rowBytes, int height)
    {
        // Layout validation has already bounded both extents by the span lengths.
        src = src[..checked((height - 1) * srcStride + rowBytes)];
        dst = dst[..checked((height - 1) * dstStride + rowBytes)];
        if (src.Overlaps(dst, out int offset) && (offset != 0 || srcStride != dstStride))
        {
            throw new ArgumentException("Overlapping strided buffers must have identical origins and strides.", nameof(dst));
        }
    }

    internal static int GetRgbaByteCount(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        long pixels = (long)width * height;
        if (pixels > int.MaxValue / 4)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The frame must fit in an RGBA byte span.");
        }
        return (int)(pixels * 4);
    }

    private static long ComputeRowBytes32OrThrow(int width, int height)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Image width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Image height must be positive.");
        }

        long rowBytes = (long)width * 4L;
        if (rowBytes > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Row byte size exceeds Int32.MaxValue.");
        }

        return rowBytes;
    }

    private static void ValidateLayoutOrThrow(
        int srcLength,
        int srcStride,
        int dstLength,
        int dstStride,
        long rowBytes,
        int height)
    {
        if (rowBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowBytes), rowBytes, "Row byte count must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Image height must be positive.");
        }

        if (srcStride < rowBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(srcStride), srcStride, $"Source stride ({srcStride}) must be at least row byte width ({rowBytes}).");
        }

        if (dstStride < rowBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(dstStride), dstStride, $"Destination stride ({dstStride}) must be at least row byte width ({rowBytes}).");
        }

        long requiredSrc;
        long requiredDst;
        try
        {
            requiredSrc = checked((long)(height - 1) * srcStride + rowBytes);
            requiredDst = checked((long)(height - 1) * dstStride + rowBytes);
        }
        catch (OverflowException)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Buffer byte extent calculation overflowed.");
        }

        if (srcLength < requiredSrc)
        {
            throw new ArgumentException($"Source buffer length ({srcLength}) is smaller than required ({requiredSrc} bytes).", "src");
        }

        if (dstLength < requiredDst)
        {
            throw new ArgumentException($"Destination buffer length ({dstLength}) is smaller than required ({requiredDst} bytes).", "dst");
        }
    }
}
