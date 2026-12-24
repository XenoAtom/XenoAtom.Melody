// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SystemServicesTests
{
    [TestMethod]
    [DataRow(true, true, "bin/gen-built")]
    [DataRow(true, false, "bin/gen-built")]
    [DataRow(false, true, "image/gen-os")]
    [DataRow(false, false, null)]
    [DataRow(false, null, null)]
    public void Services_ComeFromTheGenerationOrFromTheImage(bool ofGeneration, bool? ofImage, string? expected)
    {
        string root = Directory.CreateTempSubdirectory("melody-services-").FullName;
        try
        {
            string generation = CreateGeneration("bin/gen-built", ofGeneration);
            if (ofImage is { } hasServices) CreateGeneration("image/gen-os", hasServices);
            var generations = new GenerationStore(Path.Combine(root, "bin"));
            generations.UseImage(Path.Combine(root, "image"));

            string? found = SystemServices.FindServices(generation, generations);
            Assert.AreEqual(expected, found is null ? null : Path.GetRelativePath(root, found).Replace('\\', '/'));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        string CreateGeneration(string name, bool hasServices)
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            if (hasServices) File.WriteAllText(Path.Combine(folder, BootPlan.FileName), "{}");
            return folder;
        }
    }

    [TestMethod]
    public void OnlyANormalStartWithThePlanAndTheDiskCanConsumeTheTransfer()
    {
        Assert.IsTrue(SystemServices.CanImportSettings(BootTarget.Normal, isStored: true, hasPlan: true));
        Assert.IsFalse(SystemServices.CanImportSettings(BootTarget.Normal, isStored: true, hasPlan: false));
        Assert.IsFalse(SystemServices.CanImportSettings(BootTarget.Normal, isStored: false, hasPlan: true));
        Assert.IsFalse(SystemServices.CanImportSettings(BootTarget.Rescue("test"), isStored: true, hasPlan: true));
        Assert.IsFalse(SystemServices.CanImportSettings(BootTarget.Setup("/dev/test"), isStored: true, hasPlan: true));
    }

    [TestMethod]
    public void SettingThatTheKernelRefuses_IsLoggedAndDoesNotEndTheStart()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Only on Linux.");
        if (LinuxProcess.GetEuid() == 0) Assert.Inconclusive("Needs an ordinary user: the kernel refuses nothing to root.");
        using var logs = new TestLog();
        SystemServices.PrepareKernel();

        // Each one is tried, whatever has happened to the one before.
        string[] errors = [.. logs.Entries.Where(static entry => entry.Level == LogLevel.Error).Select(static entry => entry.Message)];
        foreach (string name in new[] { "first port for everybody", "largest send buffer" })
            Assert.ContainsSingle(message => message.Contains($"The kernel has refused a setting, so some services may fail: {name}.", StringComparison.Ordinal), errors);
    }

    // The option of the kernel is for the normal system. PID 1 starts another mode because that one does not work.
    [TestMethod]
    [DataRow("", null, "desktop")]
    [DataRow("melody.target=headless", null, "headless")]
    [DataRow("melody.target=server", null, "desktop")]
    [DataRow("melody.target=headless", "rescue", "rescue")]
    [DataRow("melody.target=headless", "setup", null)]
    public void Target_IsTheOneThatPid1AsksFor(string commandLine, string? asked, string? expected)
    {
        var plan = new BootPlan { DefaultTarget = "desktop", Targets = new() { ["desktop"] = new(), ["headless"] = new(), ["rescue"] = new() }, Services = [] };
        BootTarget target = asked switch { null => BootTarget.Normal, "rescue" => BootTarget.Rescue("test"), _ => BootTarget.Setup("/dev/vda") };
        Assert.AreEqual(expected, SystemServices.GetTarget(BootConfig.Parse(commandLine), plan, target));
    }

    [TestMethod]
    public void OnlyTheNormalSystem_CanBeReplaced()
    {
        Assert.IsNull(SystemServices.DescribeRefusal(BootTarget.Normal));
        Assert.AreEqual("Nothing can be deployed in the rescue mode, because the System and the services of the read-only image run there. The normal system does not run: It has crashed 3 times. Restart the machine to try it again.",
            SystemServices.DescribeRefusal(BootTarget.Rescue("It has crashed 3 times.")));
        Assert.AreEqual("Nothing can be deployed in the setup mode, because the System and the services of the read-only image run there. The normal system starts when the disk '/dev/vda' is prepared.",
            SystemServices.DescribeRefusal(BootTarget.Setup("/dev/vda")));
    }
}
