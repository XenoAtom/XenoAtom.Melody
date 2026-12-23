// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux.Devices;

namespace XenoAtom.Melody.Linux.Tests;

/// <summary>
/// The hardware watchdog. The boot tests run them on a machine that has one, with the kernel of Melody. A mistake here resets that
/// machine some seconds later.
/// </summary>
[TestClass]
public sealed class WatchdogTests
{
    private const string Class = "/sys/class/watchdog/watchdog0/";

    [TestMethod]
    public void A_watchdog_runs_until_it_is_stopped()
    {
        if (!File.Exists(Watchdog.DefaultPath) || Environment.UserName != "root") Assert.Inconclusive("Requires root and a hardware watchdog.");
        Assert.AreEqual("inactive", Read("state"));

        using (Watchdog watchdog = Watchdog.Open().ThrowIfError())
        {
            Assert.AreEqual(Read("identity"), watchdog.Identity);
            Assert.IsFalse(watchdog.HasResetMachine);
            Assert.AreEqual("active", Read("state"));
            Assert.AreEqual(LinuxError.Busy, Watchdog.Open().Error);

            Assert.AreEqual(TimeSpan.FromSeconds(30), watchdog.SetTimeout(TimeSpan.FromSeconds(30)).ThrowIfError());
            Assert.AreEqual("30", Read("timeout"));
            Assert.AreEqual(LinuxError.InvalidArgument, watchdog.SetTimeout(TimeSpan.Zero).Error);
            Assert.AreEqual(LinuxError.InvalidArgument, watchdog.SetTimeout(TimeSpan.FromDays(1)).Error);
            watchdog.Feed().ThrowIfError();
        }

        // Closing it is no stop: the end of a process must not switch it off.
        Assert.AreEqual("active", Read("state"));
        using (Watchdog watchdog = Watchdog.Open().ThrowIfError())
        {
            watchdog.Stop().ThrowIfError();
            Assert.AreEqual("inactive", Read("state"));
        }

        static string Read(string attribute) => File.ReadAllText(Class + attribute).Trim();
    }

    [TestMethod]
    public void A_machine_without_a_watchdog_is_no_exception()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Requires Linux.");
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, Watchdog.Open("/dev/watchdog-missing").Error);
    }
}
