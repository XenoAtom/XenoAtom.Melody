// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Interop;

namespace XenoAtom.Melody.Graphics.Drm;

/// <summary>What a card has: its connectors with their monitors, and what can feed them.</summary>
/// <param name="Connectors">The connectors.</param>
/// <param name="Encoders">The encoders.</param>
/// <param name="Crtcs">The CRTCs. Each one feeds a screen.</param>
/// <param name="Planes">The planes. Each one reads a picture.</param>
/// <param name="Modes">The modes of each connector, as the kernel wants them back.</param>
internal sealed unsafe record DrmResources(
    List<DrmConnectorSnapshot> Connectors, List<DrmEncoderSnapshot> Encoders, List<DrmCrtcSnapshot> Crtcs, List<DrmPlaneSnapshot> Planes, Dictionary<uint, libdrm.drmModeModeInfo[]> Modes)
{
    /// <summary>Reads them. It can take some time, because the kernel asks each monitor what it can show.</summary>
    /// <param name="fd">The descriptor of the card.</param>
    /// <returns>What the card has.</returns>
    /// <exception cref="InvalidOperationException">It is not a card with screens.</exception>
    internal static DrmResources Read(int fd)
    {
        libdrm.drmModeRes* res = libdrm.drmModeGetResources(fd);
        if (res is null) throw new InvalidOperationException("The card has no screens (drmModeGetResources).");
        try
        {
            return Read(fd, res);
        }
        finally
        {
            libdrm.drmModeFreeResources(res);
        }
    }

    internal static DrmResources Read(int fd, libdrm.drmModeRes* res)
    {
        var crtcs = new List<DrmCrtcSnapshot>(res->count_crtcs);
        for (int i = 0; i < res->count_crtcs; i++)
        {
            uint crtcId = res->crtcs[i];
            var props = ReadObjectProperties(fd, crtcId, (uint)libdrm.DRM_MODE_OBJECT_CRTC);
            crtcs.Add(new DrmCrtcSnapshot(crtcId, i, props));
        }

        var encoders = new List<DrmEncoderSnapshot>(res->count_encoders);
        for (int i = 0; i < res->count_encoders; i++)
        {
            libdrm.drmModeEncoder* enc = libdrm.drmModeGetEncoder(fd, res->encoders[i]);
            if (enc is null)
            {
                continue;
            }

            try
            {
                encoders.Add(new DrmEncoderSnapshot(enc->encoder_id, enc->crtc_id, enc->possible_crtcs));
            }
            finally
            {
                libdrm.drmModeFreeEncoder(enc);
            }
        }

        var connectors = new List<DrmConnectorSnapshot>(res->count_connectors);
        var nativeModesByConnector = new Dictionary<uint, libdrm.drmModeModeInfo[]>();
        for (int i = 0; i < res->count_connectors; i++)
        {
            libdrm.drmModeConnector* conn = libdrm.drmModeGetConnector(fd, res->connectors[i]);
            if (conn is null)
            {
                continue;
            }

            try
            {
                var modeList = new List<DrmModeSnapshot>(conn->count_modes);
                var rawModes = new libdrm.drmModeModeInfo[conn->count_modes];
                for (int m = 0; m < conn->count_modes; m++)
                {
                    ref var mi = ref conn->modes[m];
                    rawModes[m] = mi;
                    bool isPreferred = (mi.type & libdrm.DRM_MODE_TYPE_PREFERRED) != 0;
                    modeList.Add(new DrmModeSnapshot(mi.Name, mi.hdisplay, mi.vdisplay, (int)mi.vrefresh, isPreferred, m));
                }

                var encIds = new uint[conn->count_encoders];
                for (int e = 0; e < conn->count_encoders; e++)
                {
                    encIds[e] = conn->encoders[e];
                }

                var connProps = ReadObjectProperties(fd, conn->connector_id, (uint)libdrm.DRM_MODE_OBJECT_CONNECTOR);
                string typeName = libdrm.drmModeGetConnectorTypeName((uint)conn->connector_type) ?? "Unknown";

                connectors.Add(new DrmConnectorSnapshot(
                    conn->connector_id,
                    typeName,
                    conn->connection,
                    conn->encoder_id,
                    encIds,
                    modeList,
                    connProps) { TypeNumber = conn->connector_type_id });
                nativeModesByConnector[conn->connector_id] = rawModes;
            }
            finally
            {
                libdrm.drmModeFreeConnector(conn);
            }
        }

        return new DrmResources(connectors, encoders, crtcs, ReadPlanes(fd), nativeModesByConnector);
    }

    internal static Dictionary<string, uint> ReadObjectProperties(int fd, uint objectId, uint objectType)
    {
        var map = new Dictionary<string, uint>(StringComparer.Ordinal);
        libdrm.drmModeObjectProperties* objProps = libdrm.drmModeObjectGetProperties(fd, objectId, objectType);
        if (objProps is null)
        {
            return map;
        }

        try
        {
            for (uint i = 0; i < objProps->count_props; i++)
            {
                libdrm.drmModePropertyRes* prop = libdrm.drmModeGetProperty(fd, objProps->props[i]);
                if (prop is null)
                {
                    continue;
                }

                try
                {
                    string name = prop->Name;
                    if (!string.IsNullOrEmpty(name))
                    {
                        map[name] = prop->prop_id;
                    }
                }
                finally
                {
                    libdrm.drmModeFreeProperty(prop);
                }
            }
        }
        finally
        {
            libdrm.drmModeFreeObjectProperties(objProps);
        }

        return map;
    }

    private static List<DrmPlaneSnapshot> ReadPlanes(int fd)
    {
        var planes = new List<DrmPlaneSnapshot>();
        libdrm.drmModePlaneRes* planeRes = libdrm.drmModeGetPlaneResources(fd);
        if (planeRes is null)
        {
            return planes;
        }

        try
        {
            for (uint i = 0; i < planeRes->count_planes; i++)
            {
                uint planeId = planeRes->planes[i];
                libdrm.drmModePlane* plane = libdrm.drmModeGetPlane(fd, planeId);
                if (plane is null)
                {
                    continue;
                }

                try
                {
                    var formats = new List<DrmPixelFormat>((int)plane->count_formats);
                    for (uint f = 0; f < plane->count_formats; f++)
                    {
                        formats.Add((DrmPixelFormat)plane->formats[f]);
                    }

                    int planeType = -1;
                    DrmFormatModifierSet formatModifiers = DrmFormatModifierSet.Empty;
                    bool hasInFormats = false;
                    var props = new Dictionary<string, uint>(StringComparer.Ordinal);

                    libdrm.drmModeObjectProperties* objProps = libdrm.drmModeObjectGetProperties(
                        fd, planeId, (uint)libdrm.DRM_MODE_OBJECT_PLANE);
                    if (objProps is not null)
                    {
                        try
                        {
                            for (uint p = 0; p < objProps->count_props; p++)
                            {
                                uint propId = objProps->props[p];
                                ulong propVal = objProps->prop_values[p];
                                libdrm.drmModePropertyRes* prop = libdrm.drmModeGetProperty(fd, propId);
                                if (prop is null)
                                {
                                    continue;
                                }

                                try
                                {
                                    string name = prop->Name;
                                    if (!string.IsNullOrEmpty(name))
                                    {
                                        props[name] = propId;
                                        if (name == "type")
                                        {
                                            planeType = (int)propVal;
                                        }
                                        else if (name == "IN_FORMATS")
                                        {
                                            hasInFormats = true;
                                            if (propVal != 0 && propVal <= uint.MaxValue)
                                            {
                                                formatModifiers = ReadInFormatsBlob(fd, (uint)propVal);
                                            }
                                        }
                                    }
                                }
                                finally
                                {
                                    libdrm.drmModeFreeProperty(prop);
                                }
                            }
                        }
                        finally
                        {
                            libdrm.drmModeFreeObjectProperties(objProps);
                        }
                    }

                    // If IN_FORMATS was absent, advertise advertised formats with DRM_FORMAT_MOD_LINEAR.
                    if (!hasInFormats && formats.Count > 0)
                    {
                        var linearPairs = new List<DrmFormatModifierPair>(formats.Count);
                        foreach (var fmt in formats)
                        {
                            linearPairs.Add(new DrmFormatModifierPair(fmt, DrmFormatModifiers.Linear));
                        }

                        formatModifiers = new DrmFormatModifierSet(linearPairs);
                    }

                    planes.Add(new DrmPlaneSnapshot(
                        planeId,
                        planeType,
                        plane->possible_crtcs,
                        formats,
                        formatModifiers,
                        props));
                }
                finally
                {
                    libdrm.drmModeFreePlane(plane);
                }
            }
        }
        finally
        {
            libdrm.drmModeFreePlaneResources(planeRes);
        }

        return planes;
    }

    private static DrmFormatModifierSet ReadInFormatsBlob(int fd, uint blobId)
    {
        libdrm.drmModePropertyBlobRes* blob = libdrm.drmModeGetPropertyBlob(fd, blobId);
        if (blob is null)
        {
            return DrmFormatModifierSet.Empty;
        }

        try
        {
            if (blob->data is null || blob->length == 0 || blob->length > int.MaxValue)
            {
                return DrmFormatModifierSet.Empty;
            }

            var span = new ReadOnlySpan<byte>(blob->data, (int)blob->length);
            return DrmModeSelector.ParseInFormatsBlob(span);
        }
        finally
        {
            libdrm.drmModeFreePropertyBlob(blob);
        }
    }
}
