// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;

namespace XenoAtom.Melody.DevicesService.Tests;

[TestClass]
public sealed class DriverLoaderTests
{
    [TestMethod]
    public void Drivers_ThatHang_DoNotTakeAllThreads()
    {
        using var end = new ManualResetEventSlim();
        int started = 0;
        var loader = new DriverLoader(path =>
        {
            Interlocked.Increment(ref started);
            if (path != "good.ko") end.Wait();
            return path == "bad.ko" ? LinuxError.NoSuchDevice : LinuxResult.Success;
        }, TimeSpan.FromMilliseconds(20), LogManager.GetLogger("test"));

        Assert.AreEqual(LinuxError.TimedOut, loader.Load("bad.ko").Error);
        for (int i = 1; i < DriverLoader.MaxLate; i++) Assert.AreEqual(LinuxError.TimedOut, loader.Load($"{i}.ko").Error);
        Assert.AreEqual(LinuxError.Busy, loader.Load("good.ko").Error);
        Assert.AreEqual(LinuxError.TimedOut, loader.Load("1.ko").Error, "It still starts.");
        Assert.AreEqual(DriverLoader.MaxLate, started);
        Assert.StartsWith("These drivers have not started: 1.ko, 2.ko, ", loader.Describe());

        // The next one who needs a driver that has ended gets its result.
        end.Set();
        Assert.IsTrue(SpinWait.SpinUntil(() => loader.Describe() == "No driver is starting.", TimeSpan.FromSeconds(10)));
        Assert.IsTrue(loader.Load("1.ko").IsSuccess);
        Assert.AreEqual(LinuxError.NoSuchDevice, loader.Load("bad.ko").Error);
        Assert.IsTrue(loader.Load("good.ko").IsSuccess);
    }
}
