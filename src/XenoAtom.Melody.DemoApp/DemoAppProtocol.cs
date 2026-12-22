// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// Explicit fixed-width, little-endian binary wire codec for the confined V1b demo app
/// <c>SOCK_SEQPACKET</c> + <c>SCM_RIGHTS</c> protocol.
/// Matches <c>XenoAtom.Melody.SystemHost.DemoAppIpcCodec</c> byte-for-byte.
/// </summary>
public static class DemoAppProtocol
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    /// <summary>Protocol version (1).</summary>
    public const uint ProtocolVersion = 1;

    /// <summary>Default inherited capability FD slot for the <c>SOCK_SEQPACKET</c> endpoint.</summary>
    public const int DefaultIpcFd = 4;

    /// <summary>Environment variable optionally naming the inherited IPC socket FD.</summary>
    public const string IpcFdEnvVar = "MELODY_IPC_FD";

    /// <summary>Client -> Broker handshake carrying the result of the sandbox probe.</summary>
    public const ushort MsgHello = 0x0101;

    /// <summary>Broker -> Client handshake acknowledgment carrying assigned client ID.</summary>
    public const ushort MsgHelloAck = 0x0102;

    /// <summary>Client -> Broker surface submission accompanied by 1 sealed <c>memfd</c> FD.</summary>
    public const ushort MsgSubmitSurface = 0x0103;

    /// <summary>Broker -> Client surface validation acknowledgment.</summary>
    public const ushort MsgSubmitSurfaceAck = 0x0104;

    /// <summary>Decoded broker <see cref="MsgHelloAck"/> payload.</summary>
    public readonly record struct HelloAckPayload(
        uint ProtocolVersion,
        uint AssignedClientId,
        uint StatusCode);

    /// <summary>Decoded broker <see cref="MsgSubmitSurfaceAck"/> payload.</summary>
    public readonly record struct SubmitSurfaceAckPayload(
        uint SurfaceId,
        SurfaceValidationError ValidationError,
        ulong AccountedBytes);

    /// <summary>Encodes a <see cref="MsgHello"/> payload.</summary>
    /// <exception cref="ArgumentException">The probe path is empty, oversized, contains NUL, or is not valid UTF-16.</exception>
    public static byte[] EncodeHello(bool sandboxProbePassed, int sandboxProbeErrno, string probedPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(probedPath);
        byte[] pathBytes = StrictUtf8.GetBytes(probedPath);
        if (pathBytes.Length > 256 || probedPath.Contains('\0'))
        {
            throw new ArgumentException("Probe path must be NUL-free UTF-8 of at most 256 bytes.", nameof(probedPath));
        }

        byte[] buf = new byte[14 + pathBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), ProtocolVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), sandboxProbePassed ? 1u : 0u);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), sandboxProbeErrno);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), (ushort)pathBytes.Length);
        pathBytes.CopyTo(buf.AsSpan(14));
        return buf;
    }

    /// <summary>Decodes a <see cref="MsgHelloAck"/> payload.</summary>
    public static bool TryDecodeHelloAck(ReadOnlySpan<byte> payload, out HelloAckPayload decoded)
    {
        decoded = default;
        if (payload.Length != 12)
        {
            return false;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        if (version != ProtocolVersion)
        {
            return false;
        }

        uint assignedClientId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
        uint statusCode = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
        if (statusCode > 1 || assignedClientId == 0) return false;
        decoded = new HelloAckPayload(version, assignedClientId, statusCode);
        return true;
    }

    /// <summary>Encodes a <see cref="MsgSubmitSurface"/> payload from a <see cref="ClientSurfaceDescriptor"/>.</summary>
    public static byte[] EncodeSubmitSurface(ClientSurfaceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Planes is null || descriptor.Planes.Count is < 1 or > 4)
        {
            throw new ArgumentException("Surface descriptor must declare between 1 and 4 planes.", nameof(descriptor));
        }

        int planeCount = descriptor.Planes.Count;
        byte[] buf = new byte[32 + (planeCount * 16)];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), descriptor.SurfaceId);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), descriptor.Width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), descriptor.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)descriptor.Format);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), descriptor.Modifier);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), (uint)descriptor.BackingKind);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), (uint)planeCount);

        int offset = 32;
        for (int i = 0; i < planeCount; i++)
        {
            SurfacePlaneDescriptor p = descriptor.Planes[i];
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), p.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset + 8, 4), p.Stride);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset + 12, 4), p.FdIndex);
            offset += 16;
        }

        return buf;
    }

    /// <summary>Decodes a <see cref="MsgSubmitSurfaceAck"/> payload.</summary>
    public static bool TryDecodeSubmitSurfaceAck(ReadOnlySpan<byte> payload, out SubmitSurfaceAckPayload decoded)
    {
        decoded = default;
        if (payload.Length != 16)
        {
            return false;
        }

        uint surfaceId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        uint errRaw = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
        if (surfaceId == 0 || errRaw > (uint)SurfaceValidationError.QuotaExceeded) return false;
        ulong accountedBytes = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(8, 8));
        decoded = new SubmitSurfaceAckPayload(surfaceId, (SurfaceValidationError)errRaw, accountedBytes);
        return true;
    }
}
