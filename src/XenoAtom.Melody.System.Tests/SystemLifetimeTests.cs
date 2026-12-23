// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SystemLifetimeTests
{
    [TestMethod]
    public async Task End_KeepsTheFirstReason()
    {
        using var host = new SystemLifetime();
        Task<SystemEnd> run = host.RunAsync();
        Assert.IsFalse(run.IsCompleted, "It waits, also without any work.");
        host.RequestShutdown(SystemEnd.Restart, "os-2");
        host.RequestShutdown(SystemEnd.PowerOff);
        host.RequestShutdown(SystemEnd.Restart, "os-3");
        Assert.AreEqual(SystemEnd.Restart, await run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.AreEqual(SystemEnd.Restart, host.End);
        Assert.AreEqual("os-2", host.NextGeneration);
        Assert.IsTrue(host.ShutdownToken.IsCancellationRequested);
    }
}
