// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Source-generated JSON serialization context for guest-channel frames and MCP tool responses.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(GuestChannelRequestEnvelope))]
[JsonSerializable(typeof(GuestChannelResponseEnvelope))]
[JsonSerializable(typeof(GuestInspectRequestPayload))]
[JsonSerializable(typeof(GuestInspectResult))]
[JsonSerializable(typeof(GuestDisplayInfo))]
[JsonSerializable(typeof(GuestServiceInfo))]
[JsonSerializable(typeof(GuestLogsRequestPayload))]
[JsonSerializable(typeof(GuestLogsResult))]
[JsonSerializable(typeof(GuestSyncRequestPayload))]
[JsonSerializable(typeof(GuestSyncFileEntry))]
[JsonSerializable(typeof(GuestSyncResult))]
[JsonSerializable(typeof(GuestSyncFileAck))]
[JsonSerializable(typeof(GuestRebuildRequestPayload))]
[JsonSerializable(typeof(GuestRebuildResult))]
[JsonSerializable(typeof(GuestUpdateRequestPayload))]
[JsonSerializable(typeof(GuestUpdateResult))]
[JsonSerializable(typeof(VmStatusSnapshot))]
[JsonSerializable(typeof(ScreenshotMetadata))]
[JsonSerializable(typeof(SerialConsoleReadResult))]
[JsonSerializable(typeof(SimpleToolAck))]
internal sealed partial class McpJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Simple structured acknowledgment returned by MCP tools.
/// </summary>
/// <param name="Ok">Whether the operation succeeded.</param>
/// <param name="Message">Summary message.</param>
internal sealed record SimpleToolAck(bool Ok, string Message);

/// <summary>
/// Structured metadata accompanying a <c>vm_screenshot</c> image content block.
/// </summary>
/// <param name="Width">Screenshot width in pixels.</param>
/// <param name="Height">Screenshot height in pixels.</param>
/// <param name="MimeType">Image MIME type (<c>image/png</c>).</param>
/// <param name="ByteLength">Encoded PNG payload size in bytes.</param>
/// <param name="ConvertedFromPpm"><see langword="true"/> if QEMU produced PPM and the server converted it to PNG.</param>
public sealed record ScreenshotMetadata(
    int Width,
    int Height,
    string MimeType,
    int ByteLength,
    bool ConvertedFromPpm);

/// <summary>
/// Combined VM status and transport health returned by <c>vm_status</c>.
/// </summary>
/// <param name="QmpConnected">Whether the QMP control connection is active.</param>
/// <param name="SerialConnected">Whether the serial console transport is active.</param>
/// <param name="GuestChannelConnected">Whether the Melody virtio-serial guest channel is connected.</param>
/// <param name="DevChannelEnabled">Whether dev-only <c>guest_sync</c> and <c>guest_rebuild</c> operations are enabled.</param>
/// <param name="ManagedProcessRunning">Whether a QEMU process launched by this server is currently running.</param>
/// <param name="DisplayWidth">Current display width used for pointer coordinate scaling.</param>
/// <param name="DisplayHeight">Current display height used for pointer coordinate scaling.</param>
/// <param name="Running">QMP VM running flag, when connected.</param>
/// <param name="Status">QMP VM run-state string, when connected.</param>
/// <param name="Singlestep">QMP VM single-step flag, when connected.</param>
/// <param name="QemuVersion">QEMU version string from the QMP greeting, when connected.</param>
public sealed record VmStatusSnapshot(
    bool QmpConnected,
    bool SerialConnected,
    bool GuestChannelConnected,
    bool DevChannelEnabled,
    bool ManagedProcessRunning,
    int DisplayWidth,
    int DisplayHeight,
    bool? Running,
    string? Status,
    bool? Singlestep,
    string? QemuVersion);
