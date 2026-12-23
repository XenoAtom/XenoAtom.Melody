// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Runtime.InteropServices;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Stage 2 CoreCLR entry point for <c>XenoAtom.Melody.System</c>.
/// Wires POSIX termination signals (<c>SIGTERM</c> / <c>SIGINT</c>) to clean teardown and delegates
/// all OS host orchestration to <see cref="MelodySystemHost"/>.
/// </summary>
public static class Program
{
    // PID 1 gives System 5 seconds to end.
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(4);

    private static readonly Logger Log = LogManager.GetLogger("system");

    /// <summary>
    /// Stage 2 process entry point invoked by <c>XenoAtom.Melody.Bootstrap</c> (PID 1).
    /// </summary>
    public static async Task<int> Main()
    {
        // The log service reads the kernel log, also when it starts later. The process id tells one System of this boot from the next.
        KernelLog? kernelLog = KernelLog.TryOpen(string.Create(CultureInfo.InvariantCulture, $"{KernelLog.SystemSource}[{Environment.ProcessId}]"));
        _ = SystemLog.Start(Console.Out, kernelLog);
        if (kernelLog is null) Log.Warn("The kernel log is not available: the messages of this process are not stored.");
        AppDomain.CurrentDomain.UnhandledException += static (_, e) => Log.Fatal(e.ExceptionObject, "Unhandled exception.");
        var options = new MelodySystemHostOptions
        {
            RunStartupVerification = true,
            ShowDemoApp = true,
            LogLandlockDenials = true,
            ExitOnRebuildRequest = true,
        };

        SystemServices? services = null;
        bool isBootOver = false;
        try
        {
            BootConfig bootConfig = BootConfig.LoadFromProcCmdline();
            string generationId = ReadinessSignaler.ReadGenerationIdFromEnvironment();
            SystemTestCrash.CrashAtStart(bootConfig, generationId);
            // First, so that the log has what happens to the display and the devices.
            services = await SystemServices.StartAsync(bootConfig, generationId).ConfigureAwait(false);
            options.LogQuery = services.ReadLogAsync;
            options.UpdateExecutor = (disk, extraArguments, cancellationToken) => SystemUpdate.RunAsync(bootConfig, generationId, disk, extraArguments, cancellationToken);
            await using var host = new MelodySystemHost(options);
            using var cts = new CancellationTokenSource();
            using PosixSignalRegistration? sigTerm = TryRegisterSignal(PosixSignal.SIGTERM, () =>
            {
                Log.Info("Received SIGTERM; initiating clean Stage 2 shutdown.");
                cts.Cancel();
            });
            using PosixSignalRegistration? sigInt = TryRegisterSignal(PosixSignal.SIGINT, () =>
            {
                Log.Info("Received SIGINT; initiating clean Stage 2 shutdown.");
                cts.Cancel();
            });

            _ = SystemTestCrash.CrashWhenReadyAsync(bootConfig, host.GenerationId, () => host.IsReadySignaled, services.KillLogService, cts.Token);
            await SystemTestCrash.HangAtStartAsync(bootConfig, host.GenerationId, cts.Token).ConfigureAwait(false);
            int exitCode = await host.RunAsync(cts.Token).ConfigureAwait(false);
            // PID 1 asked, so the machine stops. System also ends by itself, for a rebuild. PID 1 also stops a System that did not get
            // ready. After both, the boot goes on.
            isBootOver = host.IsReadySignaled && (cts.IsCancellationRequested || exitCode == (int)SystemExitCode.MachineRestartRequested);
            return exitCode;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Stage 2 cannot continue.");
            return (int)SystemExitCode.FatalError;
        }
        finally
        {
            if (services is not null) await services.StopAsync(isBootOver, s_stopTimeout).ConfigureAwait(false);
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
