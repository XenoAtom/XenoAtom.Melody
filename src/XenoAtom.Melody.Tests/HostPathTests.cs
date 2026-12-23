// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class HostPathTests
{
    [TestMethod]
    [DataRow("/var/folders/a", "/private/var/folders/a")]
    [DataRow("/tmp", "/private/tmp")]
    [DataRow("/etc/hosts", "/private/etc/hosts")]
    [DataRow("/private/tmp/a", "/private/tmp/a")]
    [DataRow("/variable/a", "/variable/a")]
    [DataRow("/Users/a/tmp", "/Users/a/tmp")]
    [DataRow("/", "/")]
    public void LinksOfMacOS_HaveTheirTarget(string path, string expected) => Assert.AreEqual(expected, HostPath.ReplaceLinksOfMacOS(path));

    [TestMethod]
    public void OtherSystems_KeepThePath()
    {
        if (OperatingSystem.IsMacOS()) Assert.Inconclusive("Needs Windows or Linux.");
        Assert.AreEqual(Path.GetFullPath("/var/a"), HostPath.GetFullPath("/var/a"));
    }
}
