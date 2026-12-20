// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Explicit fixed-width, little-endian binary wire codec for the V1b confined demo app
/// <c>SOCK_SEQPACKET</c> + <c>SCM_RIGHTS</c> surface submission protocol.
/// Matches <c>XenoAtom.Melody.DemoApp</c> byte-for-byte without unmanaged struct casting.
/// </summary>
public static class DemoAppIpcCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    /// <summary>Protocol version for the V1b demo IPC handshake and surface submission messages.</summary>
    public const uint ProtocolVersion = 1;

    /// <summary>Default inherited child FD slot for the <c>SOCK_SEQPACKET</c> endpoint (slot 3 is readiness pipe).</summary>
    public const int DefaultIpcFd = 4;

    /// <summary>Environment variable name optionally carrying the inherited IPC socket FD.</summary>
    public const string IpcFdEnvVar = "MELODY_IPC_FD";

    /// <summary>Client -> Broker handshake message carrying negative sandbox self-check results.</summary>
    public const ushort MsgHello = 0x0101;

    /// <summary>Broker -> Client handshake acknowledgment assigning a compositor client ID.</summary>
    public const ushort MsgHelloAck = 0x0102;

    /// <summary>Client -> Broker surface submission message accompanied by 1 sealed <c>memfd</c> via <c>SCM_RIGHTS</c>.</summary>
    public const ushort MsgSubmitSurface = 0x0103;

    /// <summary>Broker -> Client surface registration acknowledgment.</summary>
    public const ushort MsgSubmitSurfaceAck = 0x0104;

    /// <summary>Decoded client handshake payload.</summary>
    public readonly record struct HelloPayload(
        uint ProtocolVersion,
        bool SandboxProbePassed,
        int SandboxProbeErrno,
        string ProbedPath);

    /// <summary>Decoded broker handshake acknowledgment payload.</summary>
    public readonly record struct HelloAckPayload(
        uint ProtocolVersion,
        uint AssignedClientId,
        uint StatusCode);

    /// <summary>Decoded surface submission payload.</summary>
    public readonly record struct SubmitSurfacePayload(
        uint SurfaceId,
        int Width,
        int Height,
        DrmPixelFormat Format,
        ulong Modifier,
        SurfaceBackingKind BackingKind,
        SurfacePlaneDescriptor[] Planes);

    /// <summary>Decoded broker surface acknowledgment payload.</summary>
    public readonly record struct SubmitSurfaceAckPayload(
        uint SurfaceId,
        SurfaceValidationError ValidationError,
        ulong AccountedBytes);

    /// <summary>Decodes a <see cref="MsgHello"/> payload.</summary>
    public static bool TryDecodeHello(ReadOnlySpan<byte> payload, out HelloPayload decoded)
    {
        decoded = default;
        if (payload.Length < 14)
        {
            return false;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        uint passed = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
        int errno = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
        ushort pathLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(12, 2));

        if (version != ProtocolVersion || passed > 1 || pathLen is 0 or > 256 || payload.Length != 14 + pathLen)
        {
            return false;
        }

        string path;
        try
        {
            path = StrictUtf8.GetString(payload.Slice(14, pathLen));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (path.Contains('\0')) return false;
        decoded = new HelloPayload(version, passed != 0, errno, path);
        return true;
    }

    /// <summary>Encodes a <see cref="MsgHelloAck"/> payload.</summary>
    public static byte[] EncodeHelloAck(uint assignedClientId, uint statusCode)
    {
        byte[] buf = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), ProtocolVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), assignedClientId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), statusCode);
        return buf;
    }

    /// <summary>Decodes a <see cref="MsgSubmitSurface"/> payload.</summary>
    public static bool TryDecodeSubmitSurface(ReadOnlySpan<byte> payload, out SubmitSurfacePayload decoded)
    {
        decoded = default;
        if (payload.Length < 32)
        {
            return false;
        }

        uint surfaceId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        int width = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        int height = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
        uint formatRaw = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
        ulong modifier = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(16, 8));
        uint backingRaw = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(24, 4));
        uint planeCount = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(28, 4));

        if (planeCount is < 1 or > 4 || surfaceId == 0 || width <= 0 || height <= 0 ||
            backingRaw != (uint)SurfaceBackingKind.SealedMemFd)
        {
            return false;
        }

        int expectedLen = 32 + ((int)planeCount * 16);
        if (payload.Length != expectedLen)
        {
            return false;
        }

        var planes = new SurfacePlaneDescriptor[planeCount];
        int offset = 32;
        for (int i = 0; i < planes.Length; i++)
        {
            ulong planeOffset = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(offset, 8));
            uint stride = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 8, 4));
            int fdIndex = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset + 12, 4));
            planes[i] = new SurfacePlaneDescriptor(planeOffset, stride, fdIndex);
            offset += 16;
        }

        decoded = new SubmitSurfacePayload(
            surfaceId,
            width,
            height,
            (DrmPixelFormat)formatRaw,
            modifier,
            (SurfaceBackingKind)backingRaw,
            planes);
        return true;
    }

    /// <summary>Encodes a <see cref="MsgSubmitSurfaceAck"/> payload.</summary>
    public static byte[] EncodeSubmitSurfaceAck(uint surfaceId, SurfaceValidationError error, ulong accountedBytes)
    {
        byte[] buf = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), surfaceId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)error);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), accountedBytes);
        return buf;
    }
}
