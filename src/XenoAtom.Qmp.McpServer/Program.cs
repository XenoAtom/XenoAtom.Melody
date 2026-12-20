// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XenoAtom.CommandLine;
using XenoAtom.Qmp.McpServer;

const string Blank = "";

var config = new McpServerConfig();

var commandApp = new CommandApp("xenoatom-qmp-mcp")
{
    new CommandUsage(),
    Blank,
    "QEMU & Melody OS MCP Server (stdio transport; logs strictly to stderr).",
    Blank,
    "Options:",
    { "qmp=", "Pre-existing QMP {ENDPOINT} (host:port, tcp://host:port, or unix:/path)", v => config.QmpEndpoint = v },
    { "serial=", "Pre-existing serial console {ENDPOINT} (host:port or unix:/path)", v => config.SerialEndpoint = v },
    { "guest-channel=", "Pre-existing Melody virtio-serial {ENDPOINT} (host:port or unix:/path)", v => config.GuestChannelEndpoint = v },
    { "qemu-binary=", "Explicit {PATH} to the QEMU system binary", v => config.QemuBinaryPath = v },
    { "profile=", "Default VM {PROFILE} (minimal-none, x64-headless, x64-virtio-gpu, arm64-virt)", v => { if (v is not null) config.DefaultProfile = QemuLaunchRequest.ParseProfile(v); } },
    { "memory-mb=", "Default VM RAM in {MIB} (64..65536)", (int v) => config.DefaultMemoryMb = v },
    { "cpus=", "Default vCPU {COUNT} (1..64)", (int v) => config.DefaultCpuCount = v },
    { "kernel=", "Default Linux kernel {PATH}", v => config.DefaultKernelPath = v },
    { "initrd=", "Default initrd/initramfs {PATH}", v => config.DefaultInitrdPath = v },
    { "disk=", "Default raw virtio disk image {PATH}", v => config.DefaultDiskImagePath = v },
    { "append=", "Default Linux kernel {CMDLINE}", v => config.DefaultKernelAppend = v },
    { "accel", "Enable host virtualization acceleration by default (WHPX/KVM/HVF with TCG fallback)", v => config.DefaultUseAccelerator = v is not null },
    { "display-width=", "Default display {WIDTH} in pixels", (int v) => config.DefaultDisplayWidth = v },
    { "display-height=", "Default display {HEIGHT} in pixels", (int v) => config.DefaultDisplayHeight = v },
    { "enable-dev-channel", "Explicitly enable dev-only guest_sync and guest_rebuild tools", v => config.EnableDevChannel = v is not null },
    { "workspace-root=", "Host workspace {DIR} allowed for guest_sync reads", v => { if (v is not null) config.WorkspaceRoot = Path.GetFullPath(v); } },
    { "screenshot-dir=", "Parent {DIR} for a private per-session screenshot directory", v => { if (v is not null) config.ScreenshotDirectory = Path.GetFullPath(v); } },
    { "serial-buffer-bytes=", "Bounded serial ring buffer capacity in {BYTES}", (int v) => config.SerialBufferCapacityBytes = v },
    { "max-sync-bytes=", "Maximum total bytes allowed per guest_sync call ({BYTES})", (int v) => config.MaxSyncTotalBytes = v },
    new HelpOption(),

    async (_, _) =>
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            ApplicationName = "XenoAtom.Qmp.McpServer",
            DisableDefaults = true,
        });

        // Strictly route ALL logs to stderr so MCP JSON-RPC frames on stdout are never corrupted.
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton<QemuSessionManager>();

        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "XenoAtom.Qmp.McpServer",
                    Version = "0.1.0",
                };
            })
            .WithStdioServerTransport()
            .WithTools<MelodyMcpTools>();

        using IHost host = builder.Build();
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    },
};

var runConfig = new CommandRunConfig
{
    // Route CLI usage/errors to stderr so stdout remains reserved for MCP stdio JSON-RPC framing.
    Out = Console.Error,
    Error = Console.Error,
};

return await commandApp.RunAsync(args, runConfig).ConfigureAwait(false);
