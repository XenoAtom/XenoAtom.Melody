// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Tests;

/// <summary>The files that a crashed process leaves while no service receives its dump.</summary>
[TestClass]
public sealed class CrashFileTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-crash-files-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void Dumps_AreFoundInTheirOrder_AndTheOldestMakeRoom()
    {
        string folder = Path.Combine(_root, "early");
        Assert.IsEmpty(CoreDumpFiles.Find(folder));
        CoreDumpFiles.Prepare(folder);
        CoreDumpFiles.Prepare(folder);
        for (int i = 1; i <= CoreDumpFiles.MaxCount + 2; i++) Write(folder, $"core.{100 - i}", i);
        Write(folder, "core.x", 20);
        Write(folder, "core.0", 20);
        Write(folder, "other.7", 20);

        CollectionAssert.AreEqual(new[] { 99, 98, 97, 96, 95, 94 }, CoreDumpFiles.Find(folder).Select(static file => file.ProcessId).ToArray());
        CoreDumpFiles.Prepare(folder);
        CollectionAssert.AreEqual(new[] { (Path.Combine(folder, "core.96"), 96), (Path.Combine(folder, "core.95"), 95), (Path.Combine(folder, "core.94"), 94) }, CoreDumpFiles.Find(folder).ToArray(), "The rescue mode finds the three crashes before it, with room for one more.");
        Assert.IsTrue(File.Exists(Path.Combine(folder, "other.7")));
    }

    [TestMethod]
    public void Reports_AreFoundWithTheirProcess()
    {
        Assert.IsEmpty(DotnetCrashFiles.Find(_root));
        string folder = Directory.CreateDirectory(Path.Combine(_root, ".dotnet", "crash-reports")).FullName;
        Write(folder, "report-1798000002-20.crashreport.json", 2);
        Write(folder, "report-1798000001-30.crashreport.json", 1);
        Write(folder, "report-1798000003-x.crashreport.json", 3);
        Write(folder, "report-1798000003-40.crashreport.json.tmp", 3);
        CollectionAssert.AreEqual(new[] { 30, 20 }, DotnetCrashFiles.Find(_root).Select(static file => file.ProcessId).ToArray());
        Assert.HasCount(3, Directory.GetFiles(folder), ".NET could not complete the last one.");
    }

    [TestMethod]
    public void Variables_ReachTheProcess()
    {
        var environment = new Dictionary<string, string>();
        DotnetCrashFiles.AddVariables(environment, "/run/a");
        CollectionAssert.IsSubsetOf(new[] { "DOTNET_CrashReportRootPath=/run/a", "DOTNET_EnableCrashReportOnly=1" }, Runtime.EnvironmentAllowlist.Build(environment).ToArray());
    }

    private static void Write(string folder, string name, int second)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, "");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 23, 0, 0, second, DateTimeKind.Utc));
    }
}
