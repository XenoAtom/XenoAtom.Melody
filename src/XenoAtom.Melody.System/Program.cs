// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Stage 2 CoreCLR entry point for <c>XenoAtom.Melody.System</c>.
/// Wires POSIX termination signals (<c>SIGTERM</c> / <c>SIGINT</c>) to clean teardown and delegates
/// all OS host orchestration to <see cref="MelodySystemHost"/>.
/// </summary>
public static class Program
{
    /// <summary>
    /// Stage 2 process entry point invoked by <c>XenoAtom.Melody.Bootstrap</c> (PID 1).
    /// </summary>
    public static async Task<int> Main()
    {
        var logger = new BoundedRingLogger(capacity: 512, serialWriter: Console.Out);
        var options = new MelodySystemHostOptions
        {
            Logger = logger,
            RunStartupVerification = true,
            ShowDemoApp = true,
            LogLandlockDenials = true,
            ExitOnRebuildRequest = true,
        };

        try
        {
            await using var host = new MelodySystemHost(options);
            using var cts = new CancellationTokenSource();
            using PosixSignalRegistration? sigTerm = TryRegisterSignal(PosixSignal.SIGTERM, () =>
            {
                logger.Info("system", "Received SIGTERM; initiating clean Stage 2 shutdown.");
                cts.Cancel();
            });
            using PosixSignalRegistration? sigInt = TryRegisterSignal(PosixSignal.SIGINT, () =>
            {
                logger.Info("system", "Received SIGINT; initiating clean Stage 2 shutdown.");
                cts.Cancel();
            });

            // Stage 2 manages child processes exclusively via LinuxSpawn + PidFd.WaitId; reset SIGCHLD (17)
            // back to SIG_DFL so .NET's System.Native SIGCHLD handler does not reap pidfd-tracked children.
            if (OperatingSystem.IsLinux())
            {
                _ = LinuxProcess.ResetSignalToDefault(17);
            }

            return await host.RunAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Error("system", $"Fatal Stage 2 exception: {ex}");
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
