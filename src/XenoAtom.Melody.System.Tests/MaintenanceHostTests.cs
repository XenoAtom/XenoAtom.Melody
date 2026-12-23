// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class MaintenanceHostTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly StringWriter _console = new();

    [TestMethod]
    public async Task PreparedDisk_StartsTheNormalSystem()
    {
        using MaintenanceHost host = Create(BootTarget.Setup("/dev/vda"), static disk => disk == "/dev/vda" ? null : "Another one.");
        Assert.AreEqual(SystemEnd.Restart, await host.RunAsync().WaitAsync(Timeout));
        Assert.AreEqual("", _console.ToString());
    }

    [TestMethod]
    public async Task DiskThatIsNotReady_IsShown_AndSomebodyDecides()
    {
        using MaintenanceHost host = Create(BootTarget.Setup("/dev/vda"), static _ => "It has data.");
        Task<SystemEnd> run = host.RunAsync();
        Assert.IsTrue(SpinWait.SpinUntil(() => _console.ToString().Contains("The disk '/dev/vda' is not ready: It has data.", StringComparison.Ordinal), Timeout));
        Assert.IsFalse(run.IsCompleted);
        host.RequestShutdown(SystemEnd.Reboot);
        host.RequestShutdown(SystemEnd.PowerOff);
        Assert.AreEqual(SystemEnd.Reboot, await run.WaitAsync(Timeout), "Only the first one counts.");
    }

    [TestMethod]
    public async Task RescueMode_SaysWhyAndWhatHelps()
    {
        using MaintenanceHost host = Create(BootTarget.Rescue("Generation 'os-1' ended."), static _ => throw new InvalidOperationException("There is no disk to prepare."));
        Task<SystemEnd> run = host.RunAsync();
        Assert.IsTrue(SpinWait.SpinUntil(() => _console.ToString().Contains("'retry' starts the normal system", StringComparison.Ordinal), Timeout));
        string text = _console.ToString();
        Assert.Contains("RESCUE MODE", text);
        Assert.Contains("The normal system does not run: Generation 'os-1' ended.", text);
        host.RequestShutdown();
        Assert.AreEqual(SystemEnd.Stop, await run.WaitAsync(Timeout));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PowerButton_SwitchesOff(bool isPreparing)
    {
        var pressed = new TaskCompletionSource<bool>();
        BootTarget target = isPreparing ? BootTarget.Setup("/dev/vda") : BootTarget.Rescue("test");
        using var host = new MaintenanceHost(target, _console, static async (_, cancellationToken) =>
        {
            await Task.Delay(global::System.Threading.Timeout.Infinite, cancellationToken);
            return null;
        }, cancellationToken => pressed.Task.WaitAsync(cancellationToken));
        Task<SystemEnd> run = host.RunAsync();
        pressed.SetResult(true);
        Assert.AreEqual(SystemEnd.PowerOff, await run.WaitAsync(Timeout));
    }

    [TestMethod]
    public async Task PowerButtonThatDoesNotWork_IsNoReasonToEnd()
    {
        using var host = new MaintenanceHost(BootTarget.Rescue("test"), _console, static (_, _) => Task.FromResult<string?>(null), static _ => throw new IOException("There is no input."));
        Task<SystemEnd> run = host.RunAsync();
        Assert.IsTrue(SpinWait.SpinUntil(() => _console.ToString().Contains("RESCUE MODE", StringComparison.Ordinal), Timeout));
        Assert.IsFalse(run.IsCompleted);
        host.RequestShutdown(SystemEnd.Reboot);
        Assert.AreEqual(SystemEnd.Reboot, await run.WaitAsync(Timeout));
    }

    // PID 1 counts it, and opens its console in the end.
    [TestMethod]
    public async Task Exception_IsAFailure()
    {
        using MaintenanceHost host = Create(BootTarget.Setup("/dev/vda"), static _ => throw new InvalidOperationException("a mistake"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.RunAsync().WaitAsync(Timeout));
        Assert.AreEqual(SystemEnd.Failure, host.End);
        Assert.IsTrue(host.ShutdownToken.IsCancellationRequested);
    }

    private MaintenanceHost Create(BootTarget target, Func<string, string?> prepareDisk) => new(target, _console, async (disk, _) =>
    {
        await Task.Yield();
        return prepareDisk(disk);
    }, static async cancellationToken =>
    {
        await Task.Delay(global::System.Threading.Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return false;
    });
}
