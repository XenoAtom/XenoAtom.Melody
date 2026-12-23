// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// MCP tool definitions exposing QEMU VM lifecycle, display capture, input injection,
/// serial console log streaming, and Melody guest telemetry/dev-channel operations.
/// </summary>
[McpServerToolType]
public sealed class MelodyMcpTools
{
    private readonly QemuSessionManager _session;

    /// <summary>
    /// Initializes a new instance of the <see cref="MelodyMcpTools"/> class.
    /// </summary>
    /// <param name="session">The active QEMU session manager.</param>
    public MelodyMcpTools(QemuSessionManager session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>
    /// Queries QMP VM status and connection health.
    /// </summary>
    [McpServerTool(Name = "vm_status", ReadOnly = true, Idempotent = true)]
    [Description("Query QEMU VM run-state via QMP and inspect QMP, serial console, guest channel, and display connection health.")]
    public async Task<CallToolResult> VmStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            VmStatusSnapshot snapshot = await _session.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(snapshot, McpJsonContext.Default.VmStatusSnapshot);
            return TextResult(json);
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Starts a QEMU VM using a typed profile or connects to configured endpoints.
    /// </summary>
    [McpServerTool(Name = "vm_start", Destructive = false, OpenWorld = false)]
    [Description("Start a QEMU VM using a safe typed profile ('minimal-none', 'x64-headless', 'x64-virtio-gpu', 'arm64-virt') or attach to pre-configured endpoints.")]
    public async Task<CallToolResult> VmStartAsync(
        [Description("Optional VM profile: 'minimal-none', 'x64-headless', 'x64-virtio-gpu', or 'arm64-virt'. Omit to attach to configured --qmp or use server defaults.")]
        string? profile = null,
        [Description("Optional guest RAM size in MiB (64..65536).")]
        int? memoryMb = null,
        [Description("Optional vCPU count (1..64).")]
        int? cpuCount = null,
        [Description("Optional host path to a Linux kernel image.")]
        string? kernelPath = null,
        [Description("Optional host path to an initrd/initramfs image.")]
        string? initrdPath = null,
        [Description("Optional host path to a raw virtio disk image.")]
        string? diskImagePath = null,
        [Description("Optional Linux kernel command line (-append). Requires kernelPath.")]
        string? kernelAppend = null,
        [Description("Optional flag to request host virtualization acceleration (WHPX/KVM/HVF with TCG fallback).")]
        bool? useAccelerator = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            QemuLaunchRequest? request = null;
            bool hasOverrides = profile is not null || memoryMb is not null || cpuCount is not null ||
                kernelPath is not null || initrdPath is not null || diskImagePath is not null ||
                kernelAppend is not null || useAccelerator is not null;

            if (hasOverrides || string.IsNullOrWhiteSpace(_session.Config.QmpEndpoint))
            {
                request = new QemuLaunchRequest
                {
                    Profile = profile is not null ? QemuLaunchRequest.ParseProfile(profile) : _session.Config.DefaultProfile,
                    MemoryMb = memoryMb ?? _session.Config.DefaultMemoryMb,
                    CpuCount = cpuCount ?? _session.Config.DefaultCpuCount,
                    KernelPath = kernelPath ?? _session.Config.DefaultKernelPath,
                    InitrdPath = initrdPath ?? _session.Config.DefaultInitrdPath,
                    DiskImagePath = diskImagePath ?? _session.Config.DefaultDiskImagePath,
                    KernelAppend = kernelAppend ?? _session.Config.DefaultKernelAppend,
                    UseAccelerator = useAccelerator ?? _session.Config.DefaultUseAccelerator,
                    AttachGuestChannel = _session.Config.EnableDevChannel,
                    DisplayWidth = _session.Config.DefaultDisplayWidth,
                    DisplayHeight = _session.Config.DefaultDisplayHeight,
                };
            }

            VmStatusSnapshot snapshot = await _session.StartAsync(request, cancellationToken).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(snapshot, McpJsonContext.Default.VmStatusSnapshot);
            return TextResult(json);
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Stops the running VM cleanly via QMP quit and tears down any managed QEMU process.
    /// </summary>
    [McpServerTool(Name = "vm_stop", Destructive = true, Idempotent = true)]
    [Description("Cleanly stop the running VM via QMP quit and tear down any managed QEMU process and sockets.")]
    public async Task<CallToolResult> VmStopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _session.StopAsync(cancellationToken).ConfigureAwait(false);
            return TextResult(JsonSerializer.Serialize(new SimpleToolAck(true, "VM stopped."), McpJsonContext.Default.SimpleToolAck));
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Performs a hard reset of the running VM via QMP system_reset.
    /// </summary>
    [McpServerTool(Name = "vm_reset", Destructive = true)]
    [Description("Perform a hard reset of the running QEMU VM via QMP system_reset.")]
    public async Task<CallToolResult> VmResetAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _session.ResetAsync(cancellationToken).ConfigureAwait(false);
            return TextResult(JsonSerializer.Serialize(new SimpleToolAck(true, "VM reset issued."), McpJsonContext.Default.SimpleToolAck));
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Captures a VM screenshot into a runner-owned temp file (PNG with automatic PPM-to-PNG fallback) and returns an MCP image block plus metadata.
    /// </summary>
    [McpServerTool(Name = "vm_screenshot", ReadOnly = true)]
    [Description("Capture the VM framebuffer via QMP screendump into a private runner-owned temp file (PNG with automatic PPM-to-PNG fallback) and return an image/png MCP image block plus dimensions metadata.")]
    public async Task<CallToolResult> VmScreenshotAsync(
        [Description("Optional QOM display device ID.")]
        string? device = null,
        [Description("Optional display head index (requires device).")]
        int? head = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ScreenshotCaptureResult capture = await _session.CaptureScreenshotAsync(device, head, cancellationToken).ConfigureAwait(false);
            string metadataJson = JsonSerializer.Serialize(capture.Metadata, McpJsonContext.Default.ScreenshotMetadata);

            return new CallToolResult
            {
                IsError = false,
                Content =
                [
                    ImageContentBlock.FromBytes(capture.PngBytes, "image/png"),
                    new TextContentBlock { Text = metadataJson },
                ],
            };
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Sends a keyboard key press, release, or chord combination via QMP input-send-event.
    /// </summary>
    [McpServerTool(Name = "vm_key")]
    [Description("Send a keyboard key or key combination (for example ['ctrl', 'alt', 'delete'] or ['enter']) to the guest via QMP input-send-event.")]
    public async Task<CallToolResult> VmKeyAsync(
        [Description("One or more QEMU QKeyCode names or common aliases (such as 'enter', 'esc', 'space', 'ctrl', 'alt', 'shift', 'super', 'a'..'z', 'f1'..'f12').")]
        string[] keys,
        [Description("Key action: 'tap' (press in order then release in reverse, default), 'down', or 'up'.")]
        string action = "tap",
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _session.SendKeysAsync(keys, action, cancellationToken).ConfigureAwait(false);
            return TextResult(JsonSerializer.Serialize(new SimpleToolAck(true, $"Sent key {action}: {string.Join('+', keys)}"), McpJsonContext.Default.SimpleToolAck));
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Types US ASCII text into the guest via QMP key events with shift handling.
    /// </summary>
    [McpServerTool(Name = "vm_type")]
    [Description("Type US QWERTY ASCII text into the guest via QMP QKeyCode press/release sequences with shift handling. Rejects non-ASCII characters.")]
    public async Task<CallToolResult> VmTypeAsync(
        [Description("US ASCII text to type (max 4096 characters).")]
        string text,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _session.TypeTextAsync(text, cancellationToken).ConfigureAwait(false);
            return TextResult(JsonSerializer.Serialize(new SimpleToolAck(true, $"Typed {text.Length} ASCII characters."), McpJsonContext.Default.SimpleToolAck));
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Performs display-aware absolute pointer move, click, double-click, drag, or scroll via QMP input-send-event.
    /// </summary>
    [McpServerTool(Name = "vm_pointer")]
    [Description("Send display-aware absolute pointer events ('move', 'click', 'double_click', 'down', 'up', 'drag', 'scroll') scaled from pixel coordinates to QEMU's 0..32767 absolute range.")]
    public async Task<CallToolResult> VmPointerAsync(
        [Description("Pointer action: 'move', 'click', 'double_click', 'down', 'up', 'drag', or 'scroll'.")]
        string action,
        [Description("Target X coordinate in display pixels.")]
        int x,
        [Description("Target Y coordinate in display pixels.")]
        int y,
        [Description("Pointer button: 'left' (default), 'right', 'middle', 'wheel-up', 'wheel-down', 'side', or 'extra'.")]
        string button = "left",
        [Description("Destination X coordinate in pixels (required for 'drag').")]
        int? toX = null,
        [Description("Destination Y coordinate in pixels (required for 'drag').")]
        int? toY = null,
        [Description("Optional display width in pixels (defaults to last screenshot or configured width).")]
        int? displayWidth = null,
        [Description("Optional display height in pixels (defaults to last screenshot or configured height).")]
        int? displayHeight = null,
        [Description("Scroll wheel tick count for 'scroll' (1..50, default 1).")]
        int scrollSteps = 1,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _session.SendPointerAsync(action, x, y, button, toX, toY, displayWidth, displayHeight, scrollSteps, cancellationToken).ConfigureAwait(false);
            return TextResult(JsonSerializer.Serialize(new SimpleToolAck(true, $"Pointer '{action}' at ({x},{y}) completed."), McpJsonContext.Default.SimpleToolAck));
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Reads bounded serial console / dmesg / build output with cursor tracking and truncation reporting.
    /// </summary>
    [McpServerTool(Name = "vm_console_read", ReadOnly = true)]
    [Description("Read bounded VM serial console output starting at a monotonic byte cursor, reporting nextCursor, truncated/droppedBytes, and hasMore.")]
    public CallToolResult VmConsoleRead(
        [Description("Monotonic byte offset to start reading from (default 0). Pass previous nextCursor for incremental tailing.")]
        long cursor = 0,
        [Description("Maximum bytes to return in one call (1..65536, default 16384).")]
        int maxBytes = 16384)
    {
        try
        {
            SerialConsoleReadResult result = _session.ReadConsole(cursor, maxBytes);
            string json = JsonSerializer.Serialize(result, McpJsonContext.Default.SerialConsoleReadResult);
            return TextResult(json);
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Queries Melody guest telemetry over the virtio-serial guest channel.
    /// </summary>
    [McpServerTool(Name = "guest_inspect", ReadOnly = true)]
    [Description("Query Melody OS guest telemetry over virtio-serial (active generation, display state, running services, and optional UI tree).")]
    public async Task<CallToolResult> GuestInspectAsync(
        [Description("Whether to include the structured UI tree snapshot in the telemetry response (default false).")]
        bool includeUiTree = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            GuestInspectResult result = await _session.InspectGuestAsync(includeUiTree, cancellationToken).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(result, McpJsonContext.Default.GuestInspectResult);
            return TextResult(json);
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Reads the log that the Melody guest stored for a boot.
    /// </summary>
    [McpServerTool(Name = "guest_logs", ReadOnly = true)]
    [Description("Read the stored log of Melody OS over virtio-serial: the latest messages of PID 1, System, the kernel and the services, in the order of their time. It also has the boots before.")]
    public async Task<CallToolResult> GuestLogsAsync(
        [Description("0 for the running boot (default), -1 for the one before, and so on.")]
        int boot = 0,
        [Description("Whether to return only warnings and errors (default false).")]
        bool warningsOnly = false,
        [Description("Maximum number of messages, the latest ones (default 100, at most 1000).")]
        int count = 100,
        CancellationToken cancellationToken = default)
    {
        try
        {
            GuestLogsResult result = await _session.ReadGuestLogsAsync(boot, warningsOnly, count, cancellationToken).ConfigureAwait(false);
            return TextResult(result.Text);
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Dev-only bounded staged file transfer over virtio-serial with path/symlink escape rejection and SHA-256 verification.
    /// </summary>
    [McpServerTool(Name = "guest_sync", Destructive = true)]
    [Description("Dev-only (requires --enable-dev-channel): synchronize a bounded list of workspace-relative source files to the Melody guest staging tree with path/symlink escape rejection and SHA-256 verification.")]
    public async Task<CallToolResult> GuestSyncAsync(
        [Description("List of workspace-relative file paths to stage and verify (must stay within the configured workspace root; no '..' or symlinks).")]
        string[] relativePaths,
        CancellationToken cancellationToken = default)
    {
        try
        {
            GuestSyncResult result = await _session.SyncGuestFilesAsync(relativePaths, cancellationToken).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(result, McpJsonContext.Default.GuestSyncResult);
            return TextResult(json);
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Dev-only incremental guest rebuild trigger over virtio-serial.
    /// </summary>
    [McpServerTool(Name = "guest_rebuild", Destructive = true)]
    [Description("Dev-only (requires --enable-dev-channel): trigger an incremental Melody OS rebuild inside the guest over virtio-serial.")]
    public async Task<CallToolResult> GuestRebuildAsync(
        [Description("Optional build target identifier.")]
        string? target = null,
        [Description("Whether to activate/restart the newly built generation on success (default true).")]
        bool restartAfterBuild = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            GuestRebuildResult result = await _session.RebuildGuestAsync(target, restartAfterBuild, cancellationToken).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(result, McpJsonContext.Default.GuestRebuildResult);
            return TextResult(json);
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    private static CallToolResult TextResult(string text) => new()
    {
        IsError = false,
        Content = [new TextContentBlock { Text = text }],
    };

    private static CallToolResult ErrorResult(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}
