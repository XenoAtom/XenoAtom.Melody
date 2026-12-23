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
/// It runs the services of the machine, and beside them <see cref="DevelopmentHost"/>, or <see cref="MaintenanceHost"/> in the setup and the rescue mode. PID 1 ends it over the <see cref="SystemLink"/>, or with <c>SIGTERM</c>.
/// </summary>
public static class Program
{
    // PID 1 gives System 15 seconds to end, and the services have 10 of them.
    private static readonly TimeSpan s_hostTimeout = TimeSpan.FromSeconds(4);

    private static readonly Logger Log = LogManager.GetLogger("system");

    /// <summary>
    /// Stage 2 process entry point invoked by <c>XenoAtom.Melody.Bootstrap</c> (PID 1).
    /// </summary>
    /// <returns>0, or 1 after a failure.</returns>
    public static async Task<int> Main()
    {
        // The log service reads the kernel log, also when it starts later. The process id tells one System of this boot from the next.
        KernelLog? kernelLog = KernelLog.TryOpen(string.Create(CultureInfo.InvariantCulture, $"{KernelLog.SystemSource}[{Environment.ProcessId}]"));
        _ = SystemLog.Start(Console.Out, kernelLog);
        if (kernelLog is null) Log.Warn("The kernel log is not available: the messages of this process are not stored.");
        AppDomain.CurrentDomain.UnhandledException += static (_, e) => Log.Fatal(e.ExceptionObject, "Unhandled exception.");
        try
        {
            SystemEnd end = await RunAsync().ConfigureAwait(false);
            return end == SystemEnd.Failure ? 1 : 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Stage 2 cannot continue.");
            return 1;
        }
    }

    private static async Task<SystemEnd> RunAsync()
    {
        BootConfig bootConfig = BootConfig.LoadFromProcCmdline();
        string generationId = Environment.GetEnvironmentVariable("MELODY_GENERATION") is { } id && !string.IsNullOrWhiteSpace(id) ? id.Trim() : "gen-dev";
        BootTarget target = BootTarget.Read(Environment.GetEnvironmentVariable);
        SystemTestCrash.CrashAtStart(bootConfig, generationId, target.IsNormal);
        SystemLink? link = SystemLink.TryOpenInherited();
        if (link is null) Log.Warn("There is no link to PID 1, so nobody confirms this generation.");

        SystemCompiler? compiler = target.IsNormal && bootConfig.CanSelfHostRebuild ? new SystemCompiler(generationId, SystemUpdate.OpenGenerations(), new BuildWorkerOptions()) : null;

        // The host uses the services only while it runs.
        SystemServices services = null!;
        var sdkTest = new DotNetSelfTestService();
        SystemHostBase host = target.IsNormal
            ? new DevelopmentHost(new DevelopmentHostOptions
            {
                Config = bootConfig,
                GenerationId = generationId,
                ListServices = cancellationToken => services.ListAsync(cancellationToken),
                ReadLog = (boot, warningsOnly, count, cancellationToken) => services.ReadLogAsync(boot, warningsOnly, count, cancellationToken),
                Compile = compiler is null ? null : compiler.CompileAsync,
                Update = (disk, extraArguments, cancellationToken) => SystemUpdate.RunAsync(bootConfig, generationId, disk, extraArguments, cancellationToken),
                SdkTest = DotNetSelfTestService.IsSdkInstalled(sdkTest.Options.DotnetRoot) ? sdkTest : null,
            })
            : new MaintenanceHost(target, Console.Out, (disk, cancellationToken) => services.CreateSetup(bootConfig).RunAsync(disk, cancellationToken));
        using PosixSignalRegistration? sigTerm = TryRegisterSignal(PosixSignal.SIGTERM, () => host.RequestShutdown());
        using PosixSignalRegistration? sigInt = TryRegisterSignal(PosixSignal.SIGINT, () => host.RequestShutdown());

        services = await SystemServices.StartAsync(bootConfig, generationId, target, link, host.RequestShutdown).ConfigureAwait(false);
        SystemEnd end = SystemEnd.Failure;
        try
        {
            // The setup mode ends by itself, so nobody could say whether it crashes before that.
            if (target.Disk is null) _ = SystemTestCrash.CrashWhenReadyAsync(bootConfig, generationId, () => services.IsConfirmed, services.KillServices, services.Freeze, host.ShutdownToken);
            _ = SystemTestCrash.SendSignalsAsync(bootConfig, generationId, SystemTestCrash.SignalDirectory, services.SendSignal, services.LogUsage, host.ShutdownToken);
            if (compiler is not null) _ = compiler.CompileChangesAsync(() => services.IsConfirmed, generation => host.RequestShutdown(SystemEnd.Restart, generation), host.ShutdownToken);
            end = await RunHostAsync(host).ConfigureAwait(false);
        }
        finally
        {
            await services.StopAsync(end).ConfigureAwait(false);
        }

        // PID 1 ends what is left of this process, so nothing may follow.
        SystemMessage? message = end switch
        {
            // Without a generation, PID 1 chooses one as at the start of the machine.
            SystemEnd.Restart => new(SystemMessageKind.Restart, host.NextGeneration ?? (target.IsNormal ? generationId : null)),
            SystemEnd.Reboot => new(SystemMessageKind.Reboot),
            SystemEnd.PowerOff => new(SystemMessageKind.PowerOff),
            _ => null,
        };
        if (link is not null && message is { } last && !link.TrySend(last)) Log.Error($"PID 1 does not get the message '{last.ToString()}'.");
        return end;
    }

    // What does not end must not keep the machine from being switched off.
    private static async Task<SystemEnd> RunHostAsync(SystemHostBase host)
    {
        Task<SystemEnd> run = host.RunAsync();
        Task tooLate = WaitAsync();
        if (await Task.WhenAny(run, tooLate).ConfigureAwait(false) == run) return await run.ConfigureAwait(false);
        Log.Error($"This work does not end within {s_hostTimeout.TotalSeconds:0} s: {host.Work}.");
        return host.End;

        async Task WaitAsync()
        {
            await Task.Delay(Timeout.Infinite, host.ShutdownToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.Delay(s_hostTimeout).ConfigureAwait(false);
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
