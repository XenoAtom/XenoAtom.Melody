using System.Runtime.InteropServices;
using XenoAtom.Interop;

namespace XenoAtom.Melody.Graphics.Drm;

/// <summary>
/// Snapshot of a DRM display mode (<c>drmModeModeInfo</c>).
/// </summary>
/// <param name="Name">Mode name (for example <c>"1280x720"</c>).</param>
/// <param name="Width">Horizontal active pixels (<c>hdisplay</c>).</param>
/// <param name="Height">Vertical active pixels (<c>vdisplay</c>).</param>
/// <param name="RefreshHz">Vertical refresh rate in Hz (<c>vrefresh</c>).</param>
/// <param name="IsPreferred">Whether <c>DRM_MODE_TYPE_PREFERRED</c> is set.</param>
/// <param name="ModeIndex">Zero-based index in the connector's mode array.</param>
public sealed record DrmModeSnapshot(
    string Name,
    int Width,
    int Height,
    int RefreshHz,
    bool IsPreferred,
    int ModeIndex);

/// <summary>
/// Snapshot of a DRM connector (<c>drmModeConnector</c>).
/// </summary>
/// <param name="ConnectorId">DRM connector object ID.</param>
/// <param name="ConnectorTypeName">Connector type name (for example <c>"Virtual"</c>, <c>"HDMI-A"</c>, <c>"DP"</c>).</param>
/// <param name="Connection">Current connector link state.</param>
/// <param name="CurrentEncoderId">Currently bound encoder ID, or 0.</param>
/// <param name="EncoderIds">IDs of encoders compatible with this connector.</param>
/// <param name="Modes">Advertised display modes.</param>
/// <param name="Properties">Connector DRM property name-to-ID map.</param>
public sealed record DrmConnectorSnapshot(
    uint ConnectorId,
    string ConnectorTypeName,
    libdrm.drmModeConnection Connection,
    uint CurrentEncoderId,
    IReadOnlyList<uint> EncoderIds,
    IReadOnlyList<DrmModeSnapshot> Modes,
    IReadOnlyDictionary<string, uint> Properties)
{
    /// <summary>Gets the number of the connector among those of its type.</summary>
    public uint TypeNumber { get; init; } = 1;

    /// <summary>Gets the name that people know, such as <c>HDMI-A-1</c>.</summary>
    public string Name => $"{ConnectorTypeName}-{TypeNumber}";
}

/// <summary>
/// Snapshot of a DRM encoder (<c>drmModeEncoder</c>).
/// </summary>
/// <param name="EncoderId">DRM encoder object ID.</param>
/// <param name="CurrentCrtcId">Currently bound CRTC ID, or 0.</param>
/// <param name="PossibleCrtcsMask">Bitmask of compatible CRTC indices in the resources CRTC array.</param>
public sealed record DrmEncoderSnapshot(
    uint EncoderId,
    uint CurrentCrtcId,
    uint PossibleCrtcsMask);

/// <summary>
/// Snapshot of a DRM CRTC (<c>drmModeCrtc</c>) and its atomic property IDs.
/// </summary>
/// <param name="CrtcId">DRM CRTC object ID.</param>
/// <param name="CrtcIndex">Zero-based index in the resources CRTC array (used with <c>possible_crtcs</c> bitmasks).</param>
/// <param name="Properties">CRTC DRM property name-to-ID map.</param>
public sealed record DrmCrtcSnapshot(
    uint CrtcId,
    int CrtcIndex,
    IReadOnlyDictionary<string, uint> Properties);

/// <summary>
/// Snapshot of a DRM plane (<c>drmModePlane</c>), its type, supported formats/modifiers, and atomic property IDs.
/// </summary>
/// <param name="PlaneId">DRM plane object ID.</param>
/// <param name="PlaneType">Plane type (<c>DRM_PLANE_TYPE_PRIMARY</c>, <c>OVERLAY</c>, or <c>CURSOR</c>).</param>
/// <param name="PossibleCrtcsMask">Bitmask of CRTC indices this plane can attach to.</param>
/// <param name="Formats">Advertised FourCC pixel formats.</param>
/// <param name="FormatsWithModifiers">Parsed <c>IN_FORMATS</c> format/modifier set (or linear fallback).</param>
/// <param name="Properties">Plane DRM property name-to-ID map.</param>
public sealed record DrmPlaneSnapshot(
    uint PlaneId,
    int PlaneType,
    uint PossibleCrtcsMask,
    IReadOnlyList<DrmPixelFormat> Formats,
    DrmFormatModifierSet FormatsWithModifiers,
    IReadOnlyDictionary<string, uint> Properties);

/// <summary>
/// Atomic KMS property IDs required to perform atomic modeset and page flips.
/// </summary>
/// <param name="ConnectorCrtcId">Connector <c>CRTC_ID</c> property ID.</param>
/// <param name="CrtcActive">CRTC <c>ACTIVE</c> property ID.</param>
/// <param name="CrtcModeId">CRTC <c>MODE_ID</c> property ID.</param>
/// <param name="CrtcOutFencePtr">Optional CRTC <c>OUT_FENCE_PTR</c> property ID (0 if unavailable).</param>
/// <param name="PlaneFbId">Plane <c>FB_ID</c> property ID.</param>
/// <param name="PlaneCrtcId">Plane <c>CRTC_ID</c> property ID.</param>
/// <param name="PlaneSrcX">Plane <c>SRC_X</c> property ID.</param>
/// <param name="PlaneSrcY">Plane <c>SRC_Y</c> property ID.</param>
/// <param name="PlaneSrcW">Plane <c>SRC_W</c> property ID.</param>
/// <param name="PlaneSrcH">Plane <c>SRC_H</c> property ID.</param>
/// <param name="PlaneCrtcX">Plane <c>CRTC_X</c> property ID.</param>
/// <param name="PlaneCrtcY">Plane <c>CRTC_Y</c> property ID.</param>
/// <param name="PlaneCrtcW">Plane <c>CRTC_W</c> property ID.</param>
/// <param name="PlaneCrtcH">Plane <c>CRTC_H</c> property ID.</param>
/// <param name="PlaneInFenceFd">Optional plane <c>IN_FENCE_FD</c> property ID (0 if unavailable).</param>
public sealed record KmsAtomicPropertyIds(
    uint ConnectorCrtcId,
    uint CrtcActive,
    uint CrtcModeId,
    uint CrtcOutFencePtr,
    uint PlaneFbId,
    uint PlaneCrtcId,
    uint PlaneSrcX,
    uint PlaneSrcY,
    uint PlaneSrcW,
    uint PlaneSrcH,
    uint PlaneCrtcX,
    uint PlaneCrtcY,
    uint PlaneCrtcW,
    uint PlaneCrtcH,
    uint PlaneInFenceFd)
{
    /// <summary>Gets whether all mandatory atomic modeset/flip properties were resolved.</summary>
    public bool IsComplete =>
        ConnectorCrtcId != 0 &&
        CrtcActive != 0 &&
        CrtcModeId != 0 &&
        PlaneFbId != 0 &&
        PlaneCrtcId != 0 &&
        PlaneSrcX != 0 &&
        PlaneSrcY != 0 &&
        PlaneSrcW != 0 &&
        PlaneSrcH != 0 &&
        PlaneCrtcX != 0 &&
        PlaneCrtcY != 0 &&
        PlaneCrtcW != 0 &&
        PlaneCrtcH != 0;

    /// <summary>Gets whether explicit fence submission via <c>IN_FENCE_FD</c> is available on the primary plane.</summary>
    public bool SupportsInFence => PlaneInFenceFd != 0;

    /// <summary>Gets whether explicit fence export via <c>OUT_FENCE_PTR</c> is available on the CRTC.</summary>
    public bool SupportsOutFence => CrtcOutFencePtr != 0;
}

/// <summary>
/// Selected DRM/KMS output pipeline (connector, mode, CRTC, primary plane, and atomic property table).
/// </summary>
/// <param name="Connector">Selected connected connector.</param>
/// <param name="Mode">Selected display mode.</param>
/// <param name="Crtc">Selected CRTC.</param>
/// <param name="PrimaryPlane">Selected primary plane (may be <see langword="null"/> only on legacy KMS without universal planes).</param>
/// <param name="AtomicProperties">Resolved atomic property IDs (may be incomplete on legacy KMS).</param>
/// <param name="CanUseAtomic">Whether atomic modesetting has all required properties and client capability.</param>
public sealed record KmsSelectionResult(
    DrmConnectorSnapshot Connector,
    DrmModeSnapshot Mode,
    DrmCrtcSnapshot Crtc,
    DrmPlaneSnapshot? PrimaryPlane,
    KmsAtomicPropertyIds? AtomicProperties,
    bool CanUseAtomic);

/// <summary>
/// Pure, testable KMS connector/mode/CRTC/plane selection and <c>IN_FORMATS</c> blob parser.
/// </summary>
public static class DrmModeSelector
{
    /// <summary>
    /// Selects the best connected output, preferred display mode, compatible CRTC, primary plane, and atomic property IDs.
    /// </summary>
    /// <param name="connectors">Available DRM connectors.</param>
    /// <param name="encoders">Available DRM encoders.</param>
    /// <param name="crtcs">Available DRM CRTCs.</param>
    /// <param name="planes">Available DRM planes.</param>
    /// <param name="atomicCapEnabled">Whether <c>DRM_CLIENT_CAP_ATOMIC</c> succeeded on the DRM FD.</param>
    /// <param name="preferredWidth">Optional target width hint (0 to prefer the connector's preferred mode).</param>
    /// <param name="preferredHeight">Optional target height hint (0 to prefer the connector's preferred mode).</param>
    /// <returns>The selected <see cref="KmsSelectionResult"/>, or <see langword="null"/> if no usable display output exists.</returns>
    public static KmsSelectionResult? SelectOutput(
        IReadOnlyList<DrmConnectorSnapshot> connectors,
        IReadOnlyList<DrmEncoderSnapshot> encoders,
        IReadOnlyList<DrmCrtcSnapshot> crtcs,
        IReadOnlyList<DrmPlaneSnapshot> planes,
        bool atomicCapEnabled,
        int preferredWidth = 0,
        int preferredHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(connectors);
        ArgumentNullException.ThrowIfNull(encoders);
        ArgumentNullException.ThrowIfNull(crtcs);
        ArgumentNullException.ThrowIfNull(planes);

        var encoderById = new Dictionary<uint, DrmEncoderSnapshot>(encoders.Count);
        foreach (var encoder in encoders)
        {
            encoderById[encoder.EncoderId] = encoder;
        }

        // First try DRM_MODE_CONNECTED connectors; fall back to DRM_MODE_UNKNOWNCONNECTION per libdrm contract.
        var result = TrySelectForConnectionState(
            connectors, encoderById, crtcs, planes, atomicCapEnabled,
            libdrm.DRM_MODE_CONNECTED, preferredWidth, preferredHeight);

        return result ?? TrySelectForConnectionState(
            connectors, encoderById, crtcs, planes, atomicCapEnabled,
            libdrm.DRM_MODE_UNKNOWNCONNECTION, preferredWidth, preferredHeight);
    }

    /// <summary>
    /// Selects the best display mode from a connector's mode list.
    /// Prefers an exact match to <paramref name="preferredWidth"/>/<paramref name="preferredHeight"/> if requested and available;
    /// otherwise selects the mode marked <c>DRM_MODE_TYPE_PREFERRED</c>, or the highest-resolution mode.
    /// </summary>
    /// <param name="modes">Available display modes on the connector.</param>
    /// <param name="preferredWidth">Optional requested width (0 for connector default).</param>
    /// <param name="preferredHeight">Optional requested height (0 for connector default).</param>
    /// <returns>The selected <see cref="DrmModeSnapshot"/>, or <see langword="null"/> if <paramref name="modes"/> is empty.</returns>
    public static DrmModeSnapshot? SelectMode(
        IReadOnlyList<DrmModeSnapshot> modes,
        int preferredWidth = 0,
        int preferredHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(modes);
        if (modes.Count == 0)
        {
            return null;
        }

        if (preferredWidth > 0 && preferredHeight > 0)
        {
            DrmModeSnapshot? exactBest = null;
            foreach (var mode in modes)
            {
                if (mode.Width == preferredWidth && mode.Height == preferredHeight)
                {
                    if (exactBest is null ||
                        (mode.IsPreferred && !exactBest.IsPreferred) ||
                        (mode.IsPreferred == exactBest.IsPreferred && mode.RefreshHz > exactBest.RefreshHz))
                    {
                        exactBest = mode;
                    }
                }
            }

            if (exactBest is not null)
            {
                return exactBest;
            }
        }

        DrmModeSnapshot? preferred = null;
        DrmModeSnapshot? largest = null;

        foreach (var mode in modes)
        {
            if (mode.Width <= 0 || mode.Height <= 0)
            {
                continue;
            }

            if (mode.IsPreferred &&
                (preferred is null || mode.RefreshHz > preferred.RefreshHz))
            {
                preferred = mode;
            }

            long area = (long)mode.Width * mode.Height;
            long largestArea = largest is null ? -1 : (long)largest.Width * largest.Height;
            if (area > largestArea || (area == largestArea && mode.RefreshHz > (largest?.RefreshHz ?? 0)))
            {
                largest = mode;
            }
        }

        return preferred ?? largest;
    }

    /// <summary>
    /// Parses a Linux DRM <c>IN_FORMATS</c> property blob (<c>struct drm_format_modifier_blob</c>) into a <see cref="DrmFormatModifierSet"/>.
    /// Validates all offsets and lengths safely against <paramref name="blobData"/>.
    /// </summary>
    /// <param name="blobData">Raw bytes of the DRM property blob.</param>
    /// <returns>The parsed <see cref="DrmFormatModifierSet"/> (or <see cref="DrmFormatModifierSet.Empty"/> if empty or malformed).</returns>
    public static unsafe DrmFormatModifierSet ParseInFormatsBlob(ReadOnlySpan<byte> blobData)
    {
        int headerSize = sizeof(libdrm.drm_format_modifier_blob);
        if (blobData.Length < headerSize)
        {
            return DrmFormatModifierSet.Empty;
        }

        var header = MemoryMarshal.Read<libdrm.drm_format_modifier_blob>(blobData);
        if (header.version != 1 || header.flags != 0 || header.count_formats == 0 || header.count_modifiers == 0)
        {
            return DrmFormatModifierSet.Empty;
        }

        long formatsEnd;
        long modifiersEnd;
        try
        {
            formatsEnd = checked((long)header.formats_offset + (long)header.count_formats * sizeof(uint));
            modifiersEnd = checked((long)header.modifiers_offset + (long)header.count_modifiers * sizeof(libdrm.drm_format_modifier));
        }
        catch (OverflowException)
        {
            return DrmFormatModifierSet.Empty;
        }

        if (header.formats_offset < (uint)headerSize ||
            header.modifiers_offset < (uint)headerSize ||
            (header.formats_offset & 3) != 0 ||
            (header.modifiers_offset & 7) != 0 ||
            formatsEnd > blobData.Length ||
            modifiersEnd > blobData.Length ||
            (header.formats_offset < modifiersEnd && header.modifiers_offset < formatsEnd))
        {
            return DrmFormatModifierSet.Empty;
        }

        var pairs = new List<DrmFormatModifierPair>();
        for (int m = 0; m < header.count_modifiers; m++)
        {
            // Read unaligned: the caller's span can itself start at an unaligned address.
            var modEntry = MemoryMarshal.Read<libdrm.drm_format_modifier>(
                blobData.Slice((int)header.modifiers_offset + m * sizeof(libdrm.drm_format_modifier)));
            if (modEntry.pad != 0 || modEntry.modifier == DrmFormatModifiers.Invalid)
            {
                return DrmFormatModifierSet.Empty;
            }
            ulong bitmask = modEntry.formats;
            uint baseOffset = modEntry.offset;

            for (int bit = 0; bit < 64; bit++)
            {
                if ((bitmask & (1UL << bit)) == 0)
                {
                    continue;
                }

                ulong fmtIndex = (ulong)baseOffset + (uint)bit;
                if (fmtIndex >= header.count_formats)
                {
                    return DrmFormatModifierSet.Empty;
                }

                var fmt = (DrmPixelFormat)MemoryMarshal.Read<uint>(
                    blobData.Slice((int)header.formats_offset + (int)fmtIndex * sizeof(uint)));
                if (fmt != DrmPixelFormat.Invalid)
                {
                    pairs.Add(new DrmFormatModifierPair(fmt, modEntry.modifier));
                }
            }
        }

        return pairs.Count == 0 ? DrmFormatModifierSet.Empty : new DrmFormatModifierSet(pairs);
    }

    private static KmsSelectionResult? TrySelectForConnectionState(
        IReadOnlyList<DrmConnectorSnapshot> connectors,
        Dictionary<uint, DrmEncoderSnapshot> encoderById,
        IReadOnlyList<DrmCrtcSnapshot> crtcs,
        IReadOnlyList<DrmPlaneSnapshot> planes,
        bool atomicCapEnabled,
        libdrm.drmModeConnection targetState,
        int preferredWidth,
        int preferredHeight)
    {
        foreach (var connector in connectors)
        {
            if (connector.Connection != targetState || connector.Modes.Count == 0)
            {
                continue;
            }

            var mode = SelectMode(connector.Modes, preferredWidth, preferredHeight);
            if (mode is null)
            {
                continue;
            }

            var crtc = SelectCrtcForConnector(connector, encoderById, crtcs);
            if (crtc is null)
            {
                continue;
            }

            var primaryPlane = SelectPrimaryPlaneForCrtc(planes, crtc);
            var atomicProps = primaryPlane is not null
                ? ResolveAtomicProperties(connector.Properties, crtc.Properties, primaryPlane.Properties)
                : null;

            bool canUseAtomic = atomicCapEnabled && atomicProps is not null && atomicProps.IsComplete;
            return new KmsSelectionResult(connector, mode, crtc, primaryPlane, atomicProps, canUseAtomic);
        }

        return null;
    }

    private static DrmCrtcSnapshot? SelectCrtcForConnector(
        DrmConnectorSnapshot connector,
        Dictionary<uint, DrmEncoderSnapshot> encoderById,
        IReadOnlyList<DrmCrtcSnapshot> crtcs)
    {
        // Prefer the CRTC already attached to the connector's current encoder.
        if (connector.CurrentEncoderId != 0 &&
            encoderById.TryGetValue(connector.CurrentEncoderId, out var activeEncoder) &&
            activeEncoder.CurrentCrtcId != 0)
        {
            foreach (var crtc in crtcs)
            {
                if (crtc.CrtcId == activeEncoder.CurrentCrtcId)
                {
                    return crtc;
                }
            }
        }

        // Otherwise pick the first compatible CRTC allowed by any encoder attached to this connector.
        foreach (uint encoderId in connector.EncoderIds)
        {
            if (!encoderById.TryGetValue(encoderId, out var encoder))
            {
                continue;
            }

            foreach (var crtc in crtcs)
            {
                if (crtc.CrtcIndex >= 0 && crtc.CrtcIndex < 32 &&
                    (encoder.PossibleCrtcsMask & (1u << crtc.CrtcIndex)) != 0)
                {
                    return crtc;
                }
            }
        }

        return null;
    }

    private static DrmPlaneSnapshot? SelectPrimaryPlaneForCrtc(
        IReadOnlyList<DrmPlaneSnapshot> planes,
        DrmCrtcSnapshot crtc)
    {
        if (crtc.CrtcIndex is < 0 or >= 32)
        {
            return null;
        }

        uint crtcBit = 1u << crtc.CrtcIndex;
        foreach (var plane in planes)
        {
            if (plane.PlaneType == libdrm.DRM_PLANE_TYPE_PRIMARY &&
                (plane.PossibleCrtcsMask & crtcBit) != 0)
            {
                return plane;
            }
        }

        return null;
    }

    private static KmsAtomicPropertyIds ResolveAtomicProperties(
        IReadOnlyDictionary<string, uint> connectorProps,
        IReadOnlyDictionary<string, uint> crtcProps,
        IReadOnlyDictionary<string, uint> planeProps)
    {
        static uint Get(IReadOnlyDictionary<string, uint> map, string name) =>
            map.TryGetValue(name, out uint id) ? id : 0u;

        return new KmsAtomicPropertyIds(
            ConnectorCrtcId: Get(connectorProps, "CRTC_ID"),
            CrtcActive: Get(crtcProps, "ACTIVE"),
            CrtcModeId: Get(crtcProps, "MODE_ID"),
            CrtcOutFencePtr: Get(crtcProps, "OUT_FENCE_PTR"),
            PlaneFbId: Get(planeProps, "FB_ID"),
            PlaneCrtcId: Get(planeProps, "CRTC_ID"),
            PlaneSrcX: Get(planeProps, "SRC_X"),
            PlaneSrcY: Get(planeProps, "SRC_Y"),
            PlaneSrcW: Get(planeProps, "SRC_W"),
            PlaneSrcH: Get(planeProps, "SRC_H"),
            PlaneCrtcX: Get(planeProps, "CRTC_X"),
            PlaneCrtcY: Get(planeProps, "CRTC_Y"),
            PlaneCrtcW: Get(planeProps, "CRTC_W"),
            PlaneCrtcH: Get(planeProps, "CRTC_H"),
            PlaneInFenceFd: Get(planeProps, "IN_FENCE_FD"));
    }
}
