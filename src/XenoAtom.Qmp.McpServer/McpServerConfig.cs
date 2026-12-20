// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Server-level configuration for <see cref="QemuSessionManager"/> and the MCP tools.
/// </summary>
public sealed class McpServerConfig
{
    /// <summary>
    /// Default serial console ring buffer capacity (1 MiB).
    /// </summary>
    public const int DefaultSerialBufferCapacityBytes = 1024 * 1024;

    /// <summary>
    /// Default maximum total payload size allowed per <c>guest_sync</c> call (8 MiB).
    /// </summary>
    public const int DefaultMaxSyncTotalBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Gets or sets the optional pre-existing QMP endpoint (<c>host:port</c> or <c>unix:/path</c>).
    /// </summary>
    public string? QmpEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the optional pre-existing serial console endpoint (<c>host:port</c> or <c>unix:/path</c>).
    /// </summary>
    public string? SerialEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the optional pre-existing Melody guest channel (<c>virtio-serial</c>) endpoint.
    /// </summary>
    public string? GuestChannelEndpoint { get; set; }

    /// <summary>
    /// Gets or sets an optional explicit path to the QEMU system binary.
    /// Configured at server startup only; never accepted from untrusted MCP tool calls.
    /// </summary>
    public string? QemuBinaryPath { get; set; }

    /// <summary>
    /// Gets or sets the default typed QEMU VM profile used by <c>vm_start</c>.
    /// </summary>
    public QemuProfileKind DefaultProfile { get; set; } = QemuProfileKind.X64Headless;

    /// <summary>
    /// Gets or sets the default VM RAM allocation in MiB.
    /// </summary>
    public int DefaultMemoryMb { get; set; } = 512;

    /// <summary>
    /// Gets or sets the default vCPU count.
    /// </summary>
    public int DefaultCpuCount { get; set; } = 2;

    /// <summary>
    /// Gets or sets the optional default kernel image path.
    /// </summary>
    public string? DefaultKernelPath { get; set; }

    /// <summary>
    /// Gets or sets the optional default initrd/initramfs image path.
    /// </summary>
    public string? DefaultInitrdPath { get; set; }

    /// <summary>
    /// Gets or sets the optional default disk image path.
    /// </summary>
    public string? DefaultDiskImagePath { get; set; }

    /// <summary>
    /// Gets or sets the optional default kernel command line.
    /// </summary>
    public string? DefaultKernelAppend { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether hardware virtualization acceleration is requested by default.
    /// </summary>
    public bool DefaultUseAccelerator { get; set; }

    /// <summary>
    /// Gets or sets the initial display width in pixels used for pointer coordinate scaling until updated by a screenshot.
    /// </summary>
    public int DefaultDisplayWidth { get; set; } = 1280;

    /// <summary>
    /// Gets or sets the initial display height in pixels used for pointer coordinate scaling until updated by a screenshot.
    /// </summary>
    public int DefaultDisplayHeight { get; set; } = 720;

    /// <summary>
    /// Gets or sets a value indicating whether dev-only guest sync and rebuild operations (<c>guest_sync</c>, <c>guest_rebuild</c>)
    /// are enabled. Disabled by default; must be explicitly opted into via <c>--enable-dev-channel</c>.
    /// </summary>
    public bool EnableDevChannel { get; set; }

    /// <summary>
    /// Gets or sets the host workspace root directory allowed for <c>guest_sync</c> reads.
    /// </summary>
    public string WorkspaceRoot { get; set; } = Environment.CurrentDirectory;

    /// <summary>
    /// Gets or sets an optional parent directory for a private per-session screenshot directory.
    /// The generated child is removed on disposal; existing parent contents are never removed.
    /// When <see langword="null"/>, a private system-temp child is created automatically.
    /// </summary>
    public string? ScreenshotDirectory { get; set; }

    /// <summary>
    /// Gets or sets the bounded capacity in bytes of the serial console ring buffer.
    /// </summary>
    public int SerialBufferCapacityBytes { get; set; } = DefaultSerialBufferCapacityBytes;

    /// <summary>
    /// Gets or sets the maximum aggregate file payload size allowed in a single <c>guest_sync</c> request.
    /// </summary>
    public int MaxSyncTotalBytes { get; set; } = DefaultMaxSyncTotalBytes;
}
