// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SystemTestCrashTests
{
    [TestMethod]
    [DataRow("melody.test_crash=system-ready", true)]
    [DataRow("melody.test_crash=system-ready,dev-1", true)]
    [DataRow("melody.test_crash=system-ready,dev-2", false)]
    [DataRow("melody.test_crash=system-start", false)]
    [DataRow("melody.test_crash=managed", false)]
    [DataRow("quiet", false)]
    public void OnlyTheNamedGenerationCrashes(string commandLine, bool expected)
    {
        Assert.AreEqual(expected, SystemTestCrash.IsAsked(BootConfig.Parse(commandLine), "system-ready", "dev-1"));
    }

    [TestMethod]
    public void OnlyTheFirstProcessOfABootCrashes()
    {
        string marker = Path.Combine(Path.GetTempPath(), $"melody-test-crash-{Guid.NewGuid():N}");
        try
        {
            Assert.IsTrue(SystemTestCrash.TryClaim(marker));
            Assert.IsFalse(SystemTestCrash.TryClaim(marker));
        }
        finally { File.Delete(marker); }
    }
}
