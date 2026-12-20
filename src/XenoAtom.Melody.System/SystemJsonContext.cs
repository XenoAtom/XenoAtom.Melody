// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Interactive button bounding box entry included in the <c>guest_inspect</c> UI tree snapshot.
/// </summary>
/// <param name="Id">Logical button identifier (<c>ping</c>, <c>cycle-theme</c>, <c>self-test</c>, <c>rebuild</c>).</param>
/// <param name="Label">Display label rendered on the dashboard.</param>
/// <param name="X">Left X coordinate in pixels.</param>
/// <param name="Y">Top Y coordinate in pixels.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
public sealed record UiButtonBoundsSnapshot(
    string Id,
    string Label,
    int X,
    int Y,
    int Width,
    int Height);

/// <summary>
/// Pointer state snapshot included in the <c>guest_inspect</c> UI tree.
/// </summary>
/// <param name="X">Pointer X coordinate in pixels.</param>
/// <param name="Y">Pointer Y coordinate in pixels.</param>
/// <param name="Down">Whether the primary pointer button is currently pressed.</param>
/// <param name="HoveredButton">Logical ID of the hovered button, if any.</param>
public sealed record UiPointerSnapshot(
    int X,
    int Y,
    bool Down,
    string? HoveredButton);

/// <summary>
/// Structured UI tree and live diagnostic telemetry snapshot returned inside <c>GuestInspectResult.UiTree</c>.
/// </summary>
public sealed record SystemUiTreeSnapshot(
    string Root,
    int Width,
    int Height,
    string Theme,
    ulong FrameCount,
    double Fps,
    double LastFrameTimeMs,
    string VulkanBackend,
    string GpuDevice,
    string DrmMode,
    string RuntimeVersion,
    string KernelSummary,
    string SelfTestStatus,
    string DemoAppStatus,
    int PingCount,
    int RebuildRequestCount,
    string TypedText,
    string LastActionMessage,
    UiPointerSnapshot Pointer,
    IReadOnlyList<UiButtonBoundsSnapshot> Buttons);

/// <summary>
/// Source-generated AOT-safe JSON serializer context for <c>XenoAtom.Melody.System</c> telemetry payloads.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(SystemUiTreeSnapshot))]
[JsonSerializable(typeof(UiPointerSnapshot))]
[JsonSerializable(typeof(UiButtonBoundsSnapshot))]
internal sealed partial class SystemJsonContext : JsonSerializerContext
{
}
