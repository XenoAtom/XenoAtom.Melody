// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.DisplayService.Tests;

[TestClass]
public class StoppedGpusTests
{
    [TestMethod]
    public void AppThatHasStoppedTheGpu_WaitsForIt_AndTheOthersDoNot()
    {
        var gpus = new StoppedGpus();
        bool hasEnded = false;
        gpus.Add(1, () => hasEnded);
        Assert.IsTrue(gpus.WaitsFor(1));
        Assert.IsFalse(gpus.WaitsFor(2));
        hasEnded = true;
        Assert.IsFalse(gpus.WaitsFor(1));
    }

    [TestMethod]
    public void TooManyStoppedGpus_LeaveNoMemoryForAnother()
    {
        var gpus = new StoppedGpus();
        bool hasEnded = false;
        gpus.Add(1, () => hasEnded);
        gpus.Add(2, static () => false);
        Assert.IsFalse(gpus.IsFull);
        gpus.Add(3, static () => false);
        Assert.IsTrue(gpus.IsFull);
        hasEnded = true;
        Assert.IsFalse(gpus.IsFull);
    }
}
