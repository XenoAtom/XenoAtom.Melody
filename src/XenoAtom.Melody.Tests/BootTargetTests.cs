// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class BootTargetTests
{
    [TestMethod]
    public void Target_ReachesStage2()
    {
        foreach (BootTarget target in new[] { BootTarget.Normal, BootTarget.Setup("/dev/nvme0n1"), BootTarget.Rescue("The last 3 boots ended with a kernel panic."), BootTarget.Rescue("") })
        {
            var environment = new Dictionary<string, string>();
            target.AddTo(environment);
            Assert.AreEqual(target, BootTarget.Read(environment.GetValueOrDefault));
        }
        Assert.IsTrue(BootTarget.Normal.IsNormal);
        Assert.IsFalse(BootTarget.Rescue("").IsNormal);
    }

    // The first is a mistake of PID 1. It is no reason to format anything, and the normal system would hide it.
    [TestMethod]
    [DataRow("setup", null, "rescue")]
    [DataRow("setup", "", "rescue")]
    [DataRow("rescue", "/dev/vda", "rescue")]
    [DataRow("desktop", "/dev/vda", null)]
    [DataRow("Setup", "/dev/vda", null)]
    [DataRow("", null, null)]
    public void OtherVariables_PrepareNoDisk(string name, string? disk, string? expected)
    {
        BootTarget target = BootTarget.Read(variable => variable switch { BootTarget.TargetVariable => name, BootTarget.DiskVariable => disk, _ => null });
        Assert.AreEqual(expected, target.Name);
        Assert.IsNull(target.Disk);
    }

    [TestMethod]
    public void Reason_IsOneShortLine()
    {
        Assert.AreEqual("a  b", BootTarget.Rescue(" a\r\nb\0").Reason);
        Assert.HasCount(1000, BootTarget.Rescue(new string('x', 5000)).Reason!);
    }
}
