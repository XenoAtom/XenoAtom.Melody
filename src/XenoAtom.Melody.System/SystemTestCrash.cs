// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Crashes Stage 2 on purpose when <c>melody.test_crash=system-start</c> or <c>system-ready</c> asks, to check that PID 1 reports
/// the crash and starts Stage 2 again or goes back to the previous generation. With <c>system-start-normal</c>, the setup and the rescue mode work. <c>system-ready</c> crashes only once per boot, and
/// <c>system-ready-always</c> each time. With <c>system-hang</c> it never gets ready, to check that
/// PID 1 ends it, and with <c>system-freeze</c> it says nothing to PID 1 any more. With <c>services</c> it kills the log, crash and devices services, to check that nothing is lost until they run again,
/// with <c>kernel</c> it brings the kernel down, to check that the next boot has the reason, with <c>kernel-start</c> before Stage 2 is ready, to check what PID 1 does after several of them, and with <c>update-1</c> to <c>update-6</c>
/// it stops an update after one of its steps, to cut the power there. With <c>package-extracted</c> and so on, <c>melody.update</c> does the same with a change of the packages. With <c>service-signals</c>, a test says itself which service dies or hangs, and when, and asks what one has used.
/// </summary>
internal static class SystemTestCrash
{
    // On a tmpfs, so a new boot crashes again.
    internal const string MarkerPath = "/run/melody-test-crash";

    /// <summary>The state directory of a service of the test image. A file <c>melody.time.kill</c> or <c>melody.time.stop</c> in it is a signal for that service, and <c>melody.time.usage</c> asks what it has used.</summary>
    internal const string SignalDirectory = "/melody/state/test.granted";

    private static readonly Logger Log = LogManager.GetLogger("system");

    /// <summary>
    /// Crashes the process at once if <c>system-start</c> asks, or <c>system-start-normal</c> and this is the normal system, or the kernel if <c>kernel-start</c> asks.
    /// </summary>
    public static void CrashAtStart(BootConfig config, string generationId, bool isNormal)
    {
        if (IsAsked(config, "system-start", generationId)) Crash("system-start");
        if (isNormal && IsAsked(config, "system-start-normal", generationId)) Crash("system-start-normal");
        if (IsAsked(config, "kernel-start", generationId)) CrashKernel("kernel-start");
    }

    /// <summary>
    /// Gets whether <c>system-hang</c> asks that PID 1 never hears that this process is ready.
    /// </summary>
    public static bool NeverGetsReady(BootConfig config, string generationId)
    {
        if (!IsAsked(config, "system-hang", generationId)) return false;
        Log.Warn("Stage 2 does not get ready as melody.test_crash=system-hang asks.");
        return true;
    }

    /// <summary>
    /// Crashes the process if <c>system-ready</c> asks, some services if <c>services</c> asks, or the kernel if <c>kernel</c>
    /// asks, or freezes the process if <c>system-freeze</c> asks, one second after PID 1 was told that Stage 2 is ready. All but <c>system-ready-always</c> do it once per boot.
    /// </summary>
    public static async Task CrashWhenReadyAsync(BootConfig config, string generationId, Func<bool> isConfirmed, Action killServices, Action freeze, CancellationToken cancellationToken)
    {
        if (!Array.Exists(["services", "kernel", "system-freeze", "system-ready", "system-ready-always"], crash => IsAsked(config, crash, generationId))) return;
        try
        {
            if (config.TestCrash != "system-ready-always" && !TryClaim(MarkerPath)) return;
            while (!isConfirmed()) await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, $"Cannot create '{MarkerPath}', so there is no test crash.");
            return;
        }

        switch (config.TestCrash)
        {
            case "services":
                Log.Warn("Killing the log, crash and devices services as melody.test_crash=services asks.");
                killServices();
                break;
            case "system-freeze":
                Log.Warn("Freezing Stage 2 as melody.test_crash=system-freeze asks.");
                freeze();
                break;
            case "kernel":
                CrashKernel("kernel");
                break;
            default:
                Crash(config.TestCrash!);
                break;
        }
    }

    /// <summary>
    /// Sends the signals that a test asks for with files in <paramref name="directory"/>, and logs what a service has used, if <c>service-signals</c> asks for it.
    /// </summary>
    public static async Task SendSignalsAsync(BootConfig config, string generationId, string directory, Action<string, int> send, Action<string> logUsage, CancellationToken cancellationToken)
    {
        if (!IsAsked(config, "service-signals", generationId)) return;
        try
        {
            // It exists once its service has started. Tests also measure what System uses while nothing happens, so after that nobody looks for files again and again.
            while (!Directory.Exists(directory)) await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            using var changes = new SemaphoreSlim(1); // Some files can be there already.
            using var watcher = new FileSystemWatcher(directory);
            watcher.Created += (_, _) => changes.Release();
            watcher.EnableRaisingEvents = true;
            while (true)
            {
                await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
                foreach (string path in Directory.GetFiles(directory))
                {
                    int signal = Path.GetExtension(path) switch { ".kill" => 9 /* SIGKILL */, ".stop" => 19 /* SIGSTOP */, ".usage" => 0, _ => -1 };
                    if (signal < 0) continue;
                    File.Delete(path);
                    string service = Path.GetFileNameWithoutExtension(path);
                    if (signal == 0)
                    {
                        logUsage(service);
                        continue;
                    }
                    Log.Warn($"Sending the signal {signal} to {service} as melody.test_crash=service-signals asks.");
                    send(service, signal);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // System ends.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Error(exception, $"The signals of the test cannot be read from {directory}.");
        }
    }

    /// <summary>
    /// Waits for ever after a step of an update if <c>update-N</c> asks.
    /// </summary>
    public static async Task StopUpdateAsync(BootConfig config, string generationId, int step, CancellationToken cancellationToken)
    {
        if (!IsAsked(config, $"update-{step}", generationId)) return;
        Log.Warn($"Stopping the update after step {step} as melody.test_crash asks.");
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the step after which <c>melody.update</c> stops each change of the installed packages if <c>package-&lt;step&gt;</c> asks, or <see langword="null"/>.
    /// </summary>
    public static string? FindPackageStep(BootConfig config, string generationId) =>
        config.TestCrash is { } crash && crash.StartsWith("package-", StringComparison.Ordinal) && IsAsked(config, crash, generationId) ? crash["package-".Length..] : null;

    internal static bool IsAsked(BootConfig config, string crash, string generationId) =>
        config.TestCrash == crash && (config.TestCrashGeneration is null || config.TestCrashGeneration == generationId);

    // Only the first Stage 2 of a boot creates the file.
    internal static bool TryClaim(string markerPath)
    {
        if (File.Exists(markerPath)) return false;
        using FileStream marker = new(markerPath, FileMode.CreateNew);
        return true;
    }

    private static void Crash(string kind)
    {
        Log.Warn($"Crashing Stage 2 as melody.test_crash={kind} asks.");
        Environment.FailFast($"Test crash of Stage 2 ({kind}).");
    }

    private static void CrashKernel(string kind)
    {
        Log.Warn($"Crashing the kernel as melody.test_crash={kind} asks.");
        File.WriteAllText("/proc/sysrq-trigger", "c");
    }
}
