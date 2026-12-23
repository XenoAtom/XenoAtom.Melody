// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Stage 1 NativeAOT PID 1 (<c>/init</c>) entry point for Melody OS.
/// </summary>
public static class Program
{
    private static readonly Logger Log = LogManager.GetLogger("bootstrap");

    /// <summary>
    /// Entry point invoked by the Linux kernel as <c>/init</c> (PID 1).
    /// </summary>
    /// <returns>It only returns when it is not PID 1: 0, or 1 after a failure.</returns>
    public static int Main()
    {
        // The kernel log first, without XenoAtom.Logging: whatever ends PID 1, the kernel panics and saves it for the next boot.
        KernelLog? kernelLog = KernelLog.TryOpen(KernelLog.InitSource);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => kernelLog?.Write(LogLevel.Fatal, FormatUnhandledException(e.ExceptionObject));
        _ = SystemLog.Start(Console.Out, kernelLog);

        // The main thread runs no async method: with NativeAOT on musl, runtime async does not know how much stack is left there.
        int result = 1;
        var thread = new Thread(() => result = RunAsync().GetAwaiter().GetResult()) { Name = "init" };
        thread.Start();
        thread.Join();
        return result;
    }

    private static async Task<int> RunAsync()
    {
        // Mount /proc before reading /proc/cmdline so kernel boot flags (melody.*) are visible at PID 1.
        _ = EarlySystemInit.EnsureProcMounted();
        BootConfig config = BootConfig.LoadFromProcCmdline();

        var generationStore = new GenerationStore("/melody/bin", config.MaxAttempts);
        var platform = new LinuxBootstrapPlatform(generationStore);

        var controller = new BootstrapController(
            config,
            generationStore,
            platform,
            Console.In,
            Console.Out);

        using var cts = new CancellationTokenSource();
        using PosixSignalRegistration? sigTerm = TryRegisterSignal(PosixSignal.SIGTERM, () =>
        {
            Log.Info("Received SIGTERM; initiating clean poweroff.");
            controller.RequestShutdown(RebootCommand.PowerOff);
        });
        using PosixSignalRegistration? sigInt = TryRegisterSignal(PosixSignal.SIGINT, () =>
        {
            Log.Info("Received SIGINT (Ctrl-Alt-Del / power button); initiating clean reboot.");
            controller.RequestShutdown(RebootCommand.Restart);
        });

        try
        {
            int result = await controller.RunAsync(cts.Token).ConfigureAwait(false);
            if (OperatingSystem.IsLinux() && Environment.ProcessId == 1)
                await KeepInitAliveAsync(platform, controller).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            // PID 1 must never exit with an unhandled exception (which would panic Linux).
            Log.Fatal(BootEvents.Fatal, ex, "PID 1 cannot continue.");
            platform.SyncFilesystems();
            if (OperatingSystem.IsLinux() && Environment.ProcessId == 1)
                await KeepInitAliveAsync(platform, controller).ConfigureAwait(false);
            return 1;
        }
    }

    internal static string FormatUnhandledException(object error)
    {
        // Do not call an arbitrary ToString or build an unbounded chain of inner exceptions while PID 1 is dying.
        var text = new StringBuilder("Unhandled exception: ").Append(error.GetType());
        try
        {
            if (error is Exception exception)
            {
                for (int depth = 0; depth < 4; depth++)
                {
                    string message = exception.Message;
                    text.Append(": ").Append(message.AsSpan(0, Math.Min(message.Length, 1024)));
                    if (depth == 3 || exception.InnerException is not { } inner) break;
                    exception = inner;
                    text.Append("\nCaused by: ").Append(inner.GetType());
                }

                if (exception.StackTrace is { } stack) text.Append('\n').Append(stack.AsSpan(0, Math.Min(stack.Length, 4096)));
            }
        }
        catch (Exception)
        {
            // Message and StackTrace are virtual. At least the type is available.
        }
        return text.ToString();
    }

    private static async Task KeepInitAliveAsync(LinuxBootstrapPlatform platform, BootstrapController controller)
    {
        Log.Error("PID 1 cannot exit. Remaining alive to reap children and handle reboot signals.");
        for (int second = 0; ; second++)
        {
            // Also why PID 1 cannot continue: nobody else stores it before the power is cut.
            if (second % 10 == 0) platform.CopyKernelLog();
            platform.FeedWatchdog();
            platform.ReapOrphanedChildren();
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
