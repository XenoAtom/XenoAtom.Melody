// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Requests with a mistake, which must not get any further.</summary>
[TestClass]
public sealed class DeploymentCheckTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Manifest = "bin/gen-dev-1/generation-manifest.json", Framework = "shared/XenoAtom.Melody.App/0.1.0-g1/a.dll";

    [TestMethod]
    public void GoodRequests_HaveNoProblem()
    {
        Assert.IsNull(Check(Service("service.json", "Test.dll", "runtimes/linux-musl-x64/native/lib.so", "empty")));
        Assert.IsNull(Check(Generation("dev-1", Manifest, "bin/gen-dev-1/services/a/a.dll", Framework)));
        Assert.AreEqual("0.1.0-g1", DeploymentCheck.GetFrameworkVersion(Generation("dev-1", Manifest, Framework).Files));
    }

    [TestMethod]
    [DataRow("/etc/passwd", "relative")]
    [DataRow("../a", "without '.', '..'")]
    [DataRow("a/../../b", "without '.', '..'")]
    [DataRow("a/./b", "without '.', '..'")]
    [DataRow("a//b", "without '.', '..'")]
    [DataRow("a/", "without '.', '..'")]
    [DataRow("a\\b", "without '.', '..'")]
    [DataRow("a\0b", "'a?b' is not possible")]
    [DataRow("", "without '.', '..'")]
    [DataRow(null, "no path")]
    [DataRow("Service.JSON", "'service.json' and 'Service.JSON' differ only in upper and lower case")]
    [DataRow("service.json", "'service.json' is there twice")]
    [DataRow("service.json/a", "'service.json' is a file, and also the folder of 'service.json/a'")]
    public void Paths(string? path, string expected) => AssertProblem(expected, Service("service.json", path!));

    [TestMethod]
    public void LongPaths()
    {
        AssertProblem("more than 512 characters", Service("service.json", string.Join('/', Enumerable.Repeat("abcdef", 100))));
        AssertProblem("more than 200 bytes", Service("service.json", new string('é', 101)));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef")]
    [DataRow("../3456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void Hashes(string? hash) => AssertProblem("SHA-256 as 64 hexadecimal digits", Service("service.json") with { Files = [new("service.json", hash!, 1)] });

    [TestMethod]
    [DataRow("hot-reload/agent.dll", "MIIB", null)]
    [DataRow("other.dll", "MIIB", "'other.dll', is not among the files")]
    [DataRow("service.json", "MIIB", "a library (.dll) of the service")]
    [DataRow(null, "MIIB", "a library (.dll) of the service")]
    [DataRow("hot-reload/agent.dll", "a\nLD_PRELOAD=b", "has to be Base64")]
    [DataRow("hot-reload/agent.dll", null, "has to be Base64")]
    public void HotReload(string? agent, string? key, string? expected)
    {
        DeploymentRequest request = Service("service.json", "hot-reload/agent.dll") with { Launch = new(HotReload: new(agent!, key!)) };
        if (expected is null) Assert.IsNull(Check(request));
        else AssertProblem(expected, request);
        AssertProblem("Only a service", Generation("dev-1", Manifest, Framework) with { Launch = new() });
    }

    [TestMethod]
    [DataRow(-1L, "has the length -1")]
    [DataRow(128 * 1024 + 1L, "It can have 131072")]
    [DataRow(256 * 1024 * 1024 + 1L, "256 MiB of memory together, and 0 MiB of it are used")]
    [DataRow(long.MaxValue, "256 MiB of memory together, and 0 MiB of it are used")]
    public void Lengths(long length, string expected) => AssertProblem(expected, Service("service.json") with { Files = [new("service.json", Hash, length)] });

    [TestMethod]
    public void SumOfTheLengths_LeavesTheRunningVersionsTheirMemory()
    {
        DeploymentRequest request = Service("service.json") with { Files = [new("service.json", Hash, 1), new("a.dll", Hash, 100 * 1024 * 1024), new("b.dll", Hash, 100 * 1024 * 1024)] };
        Assert.IsNull(DeploymentCheck.FindProblem(request, 50 * 1024 * 1024));
        StringAssert.Contains(DeploymentCheck.FindProblem(request, 60 * 1024 * 1024), "60 MiB of it are used. Remove deployed services");

        DeploymentRequest generation = Generation("dev-1", Manifest, Framework);
        AssertProblem("A generation can have 1024 MiB", generation with { Files = [.. generation.Files, .. Enumerable.Range(0, 3).Select(static i => new DeployedFile($"bin/gen-dev-1/{i}", Hash, 400 * 1024 * 1024))] });
    }

    [TestMethod]
    public void RestOfTheRequest()
    {
        AssertProblem("not the id of a service", Service("service.json") with { Id = "../../bin" });
        AssertProblem("not the id of a service", Service("service.json") with { Id = null! });
        AssertProblem("not the id of a generation", Generation("dev/1", Manifest));
        AssertProblem("cannot deploy '7'", Service("service.json") with { Kind = (DeploymentKind)7 });
        AssertProblem("no files", Service());
        AssertProblem("no files", Service() with { Files = null! });
        AssertProblem("A file has no path", Service() with { Files = [null!] });
        AssertProblem("no service.json", Service("bin/service.json"));
        foreach (string? owner in (string?[])[null, " ", "a\u001b[2J", new string('a', 201)]) AssertProblem("The owner", Service("service.json") with { Owner = owner! });
    }

    [TestMethod]
    [DataRow("bin/gen-dev-2/a.dll", "It can only have files below 'bin/gen-dev-1/'")]
    [DataRow("bin/gen-dev-1", "It can only have files below")]
    [DataRow("bin/boot-record.json", "It can only have files below")]
    [DataRow("state/a.b/c", "It can only have files below")]
    [DataRow("shared/Microsoft.NETCore.App/11.0.0/a.dll", "It can only have files below")]
    [DataRow("shared/XenoAtom.Melody.App/a.dll", "It can only have files below")]
    [DataRow("shared/XenoAtom.Melody.App/0.1.0-g2/a.dll", "the versions 0.1.0-g1 and 0.1.0-g2")]
    [DataRow("bin/gen-dev-1/.deployed", "belongs to System")]
    [DataRow("shared/XenoAtom.Melody.App/0.1.0-g1/.Deployed", "belongs to System")]
    public void PlacesOfAGeneration(string path, string expected) => AssertProblem(expected, Generation("dev-1", Manifest, Framework, path));

    [TestMethod]
    public void MissingPartsOfAGeneration()
    {
        AssertProblem("no files below 'shared/XenoAtom.Melody.App/<version>/'", Generation("dev-1", Manifest));
        AssertProblem("There is no 'bin/gen-dev-1/generation-manifest.json'", Generation("dev-1", Framework));
        AssertProblem("cannot be the version", Generation("dev-1", Manifest, "shared/XenoAtom.Melody.App/0.1.tmp.1/a.dll"));
        AssertProblem("cannot be the version", Generation("dev-1", Manifest, "shared/XenoAtom.Melody.App/.deploy-1/a.dll"));
    }

    private static DeploymentRequest Service(params string[] paths) => new(DeploymentKind.Service, "sample.hello", [.. paths.Select(static path => new DeployedFile(path, Hash, 10))], "test in C:\\src");

    private static DeploymentRequest Generation(string id, params string[] paths) => Service(paths) with { Kind = DeploymentKind.Generation, Id = id };

    private static string? Check(DeploymentRequest request) => DeploymentCheck.FindProblem(request, 0);

    private static void AssertProblem(string expected, DeploymentRequest request) => StringAssert.Contains(Check(request) ?? "no problem", expected);
}
