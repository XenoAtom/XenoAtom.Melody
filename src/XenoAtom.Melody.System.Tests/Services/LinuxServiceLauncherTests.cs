// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class LinuxServiceLauncherTests
{
    /// <summary>A package names the framework without a version. It gets the one of System, also beside another one that a generation from the PC has brought.</summary>
    [TestMethod]
    public void FrameworkVersion_IsTheOneOfSystem()
    {
        string assemblies = string.Join(Path.PathSeparator, "/usr/share/dotnet/shared/Microsoft.NETCore.App/11.0.1/System.Runtime.dll", "/melody/shared/XenoAtom.Melody.App/0.0.0-alpha.0.190/XenoAtom.Melody.dll");
        Assert.AreEqual("0.0.0-alpha.0.190", LinuxServiceLauncher.FindFrameworkVersion(assemblies));
        Assert.IsNull(LinuxServiceLauncher.FindFrameworkVersion("/usr/share/dotnet/shared/Microsoft.NETCore.App/11.0.1/System.Runtime.dll"));
        Assert.IsNull(LinuxServiceLauncher.FindFrameworkVersion(null));
    }
}
