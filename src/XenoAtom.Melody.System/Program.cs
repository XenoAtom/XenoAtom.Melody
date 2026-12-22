// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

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
    private static readonly Logger Log = LogManager.GetLogger("system");

    /// <summary>
    /// Stage 2 process entry point invoked by <c>XenoAtom.Melody.Bootstrap</c> (PID 1).
    /// </summary>
    public static async Task<int> Main()
    {
        _ = SystemLog.Start(Console.Out, service: LogServiceWriter.FromEnvironment());
        AppDomain.CurrentDomain.UnhandledException += static (_, e) => Log.Fatal(e.ExceptionObject, "Unhandled exception.");
        var options = new MelodySystemHostOptions
        {
            RunStartupVerification = true,
            ShowDemoApp = true,
            LogLandlockDenials = true,
            ExitOnRebuildRequest = true,
        };

        try
        {
            BootConfig bootConfig = BootConfig.LoadFromProcCmdline();
            SystemTestCrash.CrashAtStart(bootConfig, ReadinessSignaler.ReadGenerationIdFromEnvironment());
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

            _ = SystemTestCrash.CrashWhenReadyAsync(bootConfig, host.GenerationId, () => host.IsReadySignaled, cts.Token);
            return await host.RunAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Stage 2 cannot continue.");
            return (int)SystemExitCode.FatalError;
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
