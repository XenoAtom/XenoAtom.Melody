// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Stage 1 NativeAOT PID 1 (<c>/init</c>) entry point for Melody OS.
/// </summary>
public static class Program
{
    /// <summary>
    /// Entry point invoked by the Linux kernel as <c>/init</c> (PID 1).
    /// </summary>
    public static async Task<int> Main()
    {
        var logger = new BoundedRingLogger(capacity: 512, serialWriter: Console.Out);
        // Mount /proc before reading /proc/cmdline so kernel boot flags (melody.*) are visible at PID 1.
        _ = EarlySystemInit.EnsureProcMounted();
        BootConfig config = BootConfig.LoadFromProcCmdline();

        var generationStore = new GenerationStore("/melody/bin", config.MaxAttempts);
        var buildOptions = new BuildWorkerOptions();
        var platform = new LinuxBootstrapPlatform(generationStore, buildOptions, logger);

        var controller = new BootstrapController(
            config,
            generationStore,
            platform,
            logger,
            Console.In,
            Console.Out);

        using var cts = new CancellationTokenSource();
        using PosixSignalRegistration? sigTerm = TryRegisterSignal(PosixSignal.SIGTERM, () =>
        {
            logger.Info("bootstrap", "Received SIGTERM; initiating clean poweroff.");
            controller.RequestShutdown(RebootCommand.PowerOff);
        });
        using PosixSignalRegistration? sigInt = TryRegisterSignal(PosixSignal.SIGINT, () =>
        {
            logger.Info("bootstrap", "Received SIGINT (Ctrl-Alt-Del / power button); initiating clean reboot.");
            controller.RequestShutdown(RebootCommand.Restart);
        });

        // PosixSignalRegistration initializes .NET's System.Native signal handler, which installs a SIGCHLD
        // reaper that races with PidFd.WaitId(P_PIDFD). PID 1 owns all child reaping explicitly via pidfd/waitid,
        // so reset SIGCHLD (17) back to SIG_DFL.
        if (OperatingSystem.IsLinux())
        {
            _ = LinuxProcess.ResetSignalToDefault(17);
        }

        try
        {
            int result = await controller.RunAsync(cts.Token).ConfigureAwait(false);
            if (OperatingSystem.IsLinux() && Environment.ProcessId == 1)
                await KeepInitAliveAsync(platform, controller, logger).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            // PID 1 must never exit with an unhandled exception (which would panic Linux).
            logger.Error("bootstrap", $"Fatal PID 1 exception: {ex}");
            platform.SyncFilesystems();
            if (OperatingSystem.IsLinux() && Environment.ProcessId == 1)
                await KeepInitAliveAsync(platform, controller, logger).ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task KeepInitAliveAsync(LinuxBootstrapPlatform platform, BootstrapController controller, BoundedRingLogger logger)
    {
        logger.Error("bootstrap", "PID 1 cannot exit. Remaining alive to reap children and handle reboot signals.");
        while (true)
        {
            platform.ReapOrphanedChildren();
            _ = platform.PollHotplugEvents();
            if (controller.RequestedShutdownCommand is { } command) platform.ExecuteReboot(command);
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
    }

    private static PosixSignalRegistration? TryRegisterSignal(PosixSignal signal, Action callback)
    {
        try
        {
            return PosixSignalRegistration.Create(signal, ctx =>
            {
                ctx.Cancel = true;
                callback();
            });
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }
}
