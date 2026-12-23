using System.Runtime.ExceptionServices;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Linux.Tests;

/// <summary>
/// Runs a test in an empty network, which ends with the test. Its cards are pairs (<c>veth</c>): what one card sends, the other receives.
/// </summary>
internal static class TestNetwork
{
    /// <summary>
    /// Runs an action on a thread of its own, in a network without cards. The test is inconclusive on another system than Linux, and
    /// without the rights of root.
    /// </summary>
    public static void Run(Action action)
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux live integration test skipped on non-Linux host platform.");

        ExceptionDispatchInfo? error = null;

        // The thread keeps its namespace, so it must not be one of the pool.
        var thread = new Thread(() =>
        {
            try
            {
                var created = LinuxProcess.Unshare(CloneFlags.NewNet);
                if (created.Error == LinuxError.OperationNotPermitted) Assert.Inconclusive("A network namespace needs the rights of root.");
                created.ThrowIfError();
                action();
            }
            catch (Exception exception)
            {
                error = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true, Name = "network namespace" };
        thread.Start();
        thread.Join();
        error?.Throw();
    }

    /// <summary>
    /// Runs the command <c>ip</c> in the network of the calling thread.
    /// </summary>
    public static void Ip(string arguments)
    {
        // Process.Start forks the calling thread, so the command is in the same network.
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ip", arguments) { RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, $"ip {arguments}: {error}");
    }
}
