using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Graphics.Compositor;

/// <summary>
/// Failure classification returned by <see cref="ClientSurfaceValidator"/>.
/// </summary>
public enum SurfaceValidationError
{
    /// <summary>Surface metadata passed all validation checks.</summary>
    None = 0,

    /// <summary>Client ID or surface ID is zero/invalid.</summary>
    InvalidIdentifier,

    /// <summary>Width or height is non-positive, exceeds configured maximums, or violates format alignment (e.g. odd NV12).</summary>
    InvalidDimensions,

    /// <summary>Pixel format is unsupported or disallowed by policy.</summary>
    UnsupportedFormat,

    /// <summary>DRM format modifier is invalid or incompatible with the backing transport.</summary>
    InvalidModifier,

    /// <summary>Plane count is outside <c>[1..4]</c> or does not match the format/modifier requirements.</summary>
    InvalidPlaneCount,

    /// <summary>A plane's stride is zero, smaller than the minimum row bytes, or exceeds maximum stride.</summary>
    InvalidStride,

    /// <summary>A plane's offset/stride/height overflowed, exceeded the backing FD size, or overlapped another linear plane.</summary>
    ExtentOverflowOrOutOfBounds,

    /// <summary>A plane references an out-of-range backing FD index.</summary>
    InvalidFdIndex,

    /// <summary>A <c>memfd</c> backing buffer lacks required file seals (<c>F_SEAL_SHRINK | F_SEAL_GROW</c>) preventing <c>SIGBUS</c>.</summary>
    MissingRequiredMemFdSeals,

    /// <summary>Submitting the surface would exceed per-client surface count, per-client byte quota, or global byte quota.</summary>
    QuotaExceeded,
}

/// <summary>
/// Configurable security and resource-quota policy for V1b client surface validation.
/// </summary>
public sealed class SurfaceQuotaPolicy
{
    /// <summary>Maximum allowed surface width in pixels (default <c>8192</c>).</summary>
    public int MaxWidth { get; set; } = 8192;

    /// <summary>Maximum allowed surface height in pixels (default <c>8192</c>).</summary>
    public int MaxHeight { get; set; } = 8192;

    /// <summary>Maximum allowed plane count per surface (default <c>4</c>).</summary>
    public int MaxPlanes { get; set; } = 4;

    /// <summary>Maximum allowed stride in bytes for a single plane (default <c>65536</c>).</summary>
    public uint MaxStride { get; set; } = 65536;

    /// <summary>Maximum number of live surfaces allowed per client (default <c>64</c>).</summary>
    public int MaxSurfacesPerClient { get; set; } = 64;

    /// <summary>Maximum total surface byte footprint allowed per client (default 256 MiB).</summary>
    public ulong MaxBytesPerClient { get; set; } = 256UL * 1024UL * 1024UL;

    /// <summary>Maximum total surface byte footprint across all clients (default 1 GiB).</summary>
    public ulong MaxTotalBytes { get; set; } = 1024UL * 1024UL * 1024UL;

    /// <summary>Required Linux <see cref="FileSeals"/> for <see cref="SurfaceBackingKind.SealedMemFd"/> buffers (default <c>Shrink | Grow</c>).</summary>
    public FileSeals RequiredMemFdSeals { get; set; } = FileSeals.Shrink | FileSeals.Grow;

    /// <summary>Whether <see cref="DrmFormatModifiers.Invalid"/> is rejected on <c>dma-buf</c> submissions (default <see langword="true"/>).</summary>
    public bool RejectInvalidModifierOnDmaBuf { get; set; } = true;
}

/// <summary>
/// Result of validating a <see cref="ClientSurfaceDescriptor"/>.
/// </summary>
/// <param name="IsValid"><see langword="true"/> if valid; otherwise <see langword="false"/>.</param>
/// <param name="Error">Error classification (<see cref="SurfaceValidationError.None"/> when valid).</param>
/// <param name="Message">Human-readable validation diagnostic.</param>
/// <param name="ComputedByteSize">Total checked byte footprint accounted against client and global quotas.</param>
public readonly record struct SurfaceValidationResult(
    bool IsValid,
    SurfaceValidationError Error,
    string Message,
    ulong ComputedByteSize)
{
    /// <summary>Creates a successful validation result.</summary>
    public static SurfaceValidationResult Ok(ulong computedByteSize) =>
        new(true, SurfaceValidationError.None, "OK", computedByteSize);

    /// <summary>Creates a failed validation result.</summary>
    public static SurfaceValidationResult Fail(SurfaceValidationError error, string message) =>
        new(false, error, message, 0);
}

/// <summary>
/// Validates hostile/untrusted multi-process client surface submissions before importing or mapping them
/// into the Melody display host (bounds, pixel format, DRM modifier, 1..4 planes, checked offset/stride overflow,
/// <c>memfd</c> seal checks, and per-client/global memory quotas).
/// </summary>
public static class ClientSurfaceValidator
{
    /// <summary>
    /// Validates <paramref name="descriptor"/> against <paramref name="policy"/> and optional existing client/global quota usage.
    /// </summary>
    /// <param name="descriptor">Client-submitted surface descriptor.</param>
    /// <param name="policy">Optional validation and quota policy.</param>
    /// <param name="currentClientSurfaceCount">Current live surface count for <c>descriptor.ClientId</c>.</param>
    /// <param name="currentClientBytes">Current live byte footprint for <c>descriptor.ClientId</c>.</param>
    /// <param name="currentTotalBytes">Current live global byte footprint across all clients.</param>
    /// <returns>A <see cref="SurfaceValidationResult"/>.</returns>
    public static SurfaceValidationResult Validate(
        ClientSurfaceDescriptor descriptor,
        SurfaceQuotaPolicy? policy = null,
        int currentClientSurfaceCount = 0,
        ulong currentClientBytes = 0,
        ulong currentTotalBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        policy ??= new SurfaceQuotaPolicy();

        if (descriptor.ClientId == 0 || descriptor.SurfaceId == 0)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.InvalidIdentifier,
                "ClientId and SurfaceId must be non-zero.");
        }

        if (descriptor.Width <= 0 || descriptor.Height <= 0 ||
            descriptor.Width > policy.MaxWidth || descriptor.Height > policy.MaxHeight)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.InvalidDimensions,
                $"Surface dimensions {descriptor.Width}x{descriptor.Height} are outside [1..{policy.MaxWidth}]x[1..{policy.MaxHeight}].");
        }

        if (!DrmPixelFormatInfo.IsSupportedForClientSurface(descriptor.Format))
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.UnsupportedFormat,
                $"Unsupported client surface pixel format {DrmPixelFormatInfo.ToFourCcString(descriptor.Format)}.");
        }

        int maxPlanes = Math.Clamp(policy.MaxPlanes, 1, 4);
        if (descriptor.Planes is null || descriptor.Planes.Count == 0 || descriptor.Planes.Count > maxPlanes)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.InvalidPlaneCount,
                $"Plane count must be in [1..{maxPlanes}].");
        }

        if (descriptor.Planes.Count < DrmPixelFormatInfo.GetLinearPlaneCount(descriptor.Format))
        {
            return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidPlaneCount, "Required format planes are missing.");
        }

        if (descriptor.BackingKind == SurfaceBackingKind.SealedMemFd)
        {
            if (descriptor.Modifier != DrmFormatModifiers.Linear)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.InvalidModifier,
                    "Sealed memfd surfaces must use DRM_FORMAT_MOD_LINEAR (modifier 0).");
            }

            var requiredSeals = policy.RequiredMemFdSeals | FileSeals.Shrink | FileSeals.Grow;
            if ((descriptor.MemFdSeals & requiredSeals) != requiredSeals)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.MissingRequiredMemFdSeals,
                    $"Sealed memfd surface is missing required seals ({policy.RequiredMemFdSeals}); got ({descriptor.MemFdSeals}).");
            }

            int expectedLinearPlanes = DrmPixelFormatInfo.GetLinearPlaneCount(descriptor.Format);
            if (descriptor.Planes.Count != expectedLinearPlanes)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.InvalidPlaneCount,
                    $"Linear format {DrmPixelFormatInfo.ToFourCcString(descriptor.Format)} requires {expectedLinearPlanes} plane(s), got {descriptor.Planes.Count}.");
            }
        }
        else if (descriptor.BackingKind == SurfaceBackingKind.DmaBuf)
        {
            if (policy.RejectInvalidModifierOnDmaBuf && descriptor.Modifier == DrmFormatModifiers.Invalid)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.InvalidModifier,
                    "dma-buf surface must specify a valid DRM format modifier (not DRM_FORMAT_MOD_INVALID).");
            }

            if (descriptor.Modifier == DrmFormatModifiers.Linear)
            {
                int expectedLinearPlanes = DrmPixelFormatInfo.GetLinearPlaneCount(descriptor.Format);
                if (descriptor.Planes.Count != expectedLinearPlanes)
                {
                    return SurfaceValidationResult.Fail(
                        SurfaceValidationError.InvalidPlaneCount,
                        $"Linear dma-buf format {DrmPixelFormatInfo.ToFourCcString(descriptor.Format)} requires {expectedLinearPlanes} plane(s), got {descriptor.Planes.Count}.");
                }
            }
        }
        else
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.UnsupportedFormat,
                $"Unknown surface backing kind '{descriptor.BackingKind}'.");
        }

        // Validate every plane with strict 64-bit checked arithmetic.
        var maxEndPerFd = new Dictionary<int, ulong>();
        ulong totalExtentSum = 0;

        Span<ulong> planeEnds = stackalloc ulong[4];
        for (int p = 0; p < descriptor.Planes.Count; p++)
        {
            var plane = descriptor.Planes[p];
            if (plane.FdIndex < 0 || plane.FdIndex >= descriptor.Planes.Count)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.InvalidFdIndex,
                    $"Plane {p} has invalid FD index {plane.FdIndex}.");
            }

            if (descriptor.BackingFileSizes is not null && plane.FdIndex >= descriptor.BackingFileSizes.Count)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.InvalidFdIndex,
                    $"Plane {p} references FD index {plane.FdIndex}, but only {descriptor.BackingFileSizes.Count} backing FD(s) were supplied.");
            }

            if (plane.Stride == 0 || plane.Stride > policy.MaxStride)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.InvalidStride,
                    $"Plane {p} stride {plane.Stride} is outside [1..{policy.MaxStride}].");
            }

            long minRowBytes;
            int planeHeight;
            if (descriptor.Modifier == DrmFormatModifiers.Linear || p < DrmPixelFormatInfo.GetLinearPlaneCount(descriptor.Format))
            {
                if (!DrmPixelFormatInfo.TryGetLinearPlaneGeometry(
                        descriptor.Format,
                        descriptor.Width,
                        descriptor.Height,
                        p,
                        out minRowBytes,
                        out planeHeight))
                {
                    return SurfaceValidationResult.Fail(
                        SurfaceValidationError.InvalidDimensions,
                        $"Dimensions {descriptor.Width}x{descriptor.Height} are invalid for format {DrmPixelFormatInfo.ToFourCcString(descriptor.Format)} plane {p}.");
                }

                if (plane.Stride < (ulong)minRowBytes)
                {
                    return SurfaceValidationResult.Fail(
                        SurfaceValidationError.InvalidStride,
                        $"Plane {p} stride {plane.Stride} is smaller than minimum row size {minRowBytes} bytes.");
                }
            }
            else
            {
                // Auxiliary modifier metadata/compression plane (e.g. CCS plane): must still stay overflow-safe.
                planeHeight = Math.Max(1, descriptor.Height);
            }

            ulong planeBytes;
            ulong planeEnd;
            try
            {
                planeBytes = checked((ulong)plane.Stride * (ulong)(uint)planeHeight);
                planeEnd = checked(plane.Offset + planeBytes);
            }
            catch (OverflowException)
            {
                return SurfaceValidationResult.Fail(
                    SurfaceValidationError.ExtentOverflowOrOutOfBounds,
                    $"Plane {p} offset/stride/height calculation overflowed 64-bit bounds.");
            }

            planeEnds[p] = planeEnd;
            if (descriptor.Modifier == DrmFormatModifiers.Linear)
            {
                for (int previous = 0; previous < p; previous++)
                {
                    var other = descriptor.Planes[previous];
                    if (other.FdIndex == plane.FdIndex && plane.Offset < planeEnds[previous] && other.Offset < planeEnd)
                    {
                        return SurfaceValidationResult.Fail(
                            SurfaceValidationError.ExtentOverflowOrOutOfBounds, "Linear planes sharing a backing FD must not overlap.");
                    }
                }
            }

            if (descriptor.BackingFileSizes is not null)
            {
                ulong backingSize = descriptor.BackingFileSizes[plane.FdIndex];
                if (planeEnd > backingSize)
                {
                    return SurfaceValidationResult.Fail(
                        SurfaceValidationError.ExtentOverflowOrOutOfBounds,
                        $"Plane {p} extent ({planeEnd} bytes) exceeds backing FD #{plane.FdIndex} size ({backingSize} bytes).");
                }
            }

            if (maxEndPerFd.TryGetValue(plane.FdIndex, out ulong existingEnd))
            {
                if (planeEnd > existingEnd)
                {
                    maxEndPerFd[plane.FdIndex] = planeEnd;
                }
            }
            else
            {
                maxEndPerFd[plane.FdIndex] = planeEnd;
            }
        }

        // Compute total surface byte footprint across distinct backing FDs.
        try
        {
            if (descriptor.BackingFileSizes is not null)
            {
                foreach (var kv in maxEndPerFd)
                {
                    ulong fdFootprint = Math.Max(kv.Value, descriptor.BackingFileSizes[kv.Key]);
                    totalExtentSum = checked(totalExtentSum + fdFootprint);
                }
            }
            else
            {
                foreach (var kv in maxEndPerFd)
                {
                    totalExtentSum = checked(totalExtentSum + kv.Value);
                }
            }
        }
        catch (OverflowException)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.ExtentOverflowOrOutOfBounds,
                "Combined multi-plane surface byte footprint overflowed 64-bit bounds.");
        }

        // Enforce per-client surface count, per-client memory quota, and global memory quota.
        if (currentClientSurfaceCount < 0 || currentClientSurfaceCount >= policy.MaxSurfacesPerClient)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.QuotaExceeded,
                $"Client {descriptor.ClientId} reached maximum surface count ({policy.MaxSurfacesPerClient}).");
        }

        ulong nextClientBytes;
        ulong nextTotalBytes;
        try
        {
            nextClientBytes = checked(currentClientBytes + totalExtentSum);
            nextTotalBytes = checked(currentTotalBytes + totalExtentSum);
        }
        catch (OverflowException)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.QuotaExceeded,
                "Quota accounting overflowed 64-bit bounds.");
        }

        if (nextClientBytes > policy.MaxBytesPerClient)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.QuotaExceeded,
                $"Client {descriptor.ClientId} byte quota exceeded ({nextClientBytes} > {policy.MaxBytesPerClient}).");
        }

        if (nextTotalBytes > policy.MaxTotalBytes)
        {
            return SurfaceValidationResult.Fail(
                SurfaceValidationError.QuotaExceeded,
                $"Global compositor surface byte quota exceeded ({nextTotalBytes} > {policy.MaxTotalBytes}).");
        }

        return SurfaceValidationResult.Ok(totalExtentSum);
    }
}
