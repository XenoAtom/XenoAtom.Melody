// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class RightLevelsTests
{
    private const PermissionLevel Normal = PermissionLevel.Normal, Sensitive = PermissionLevel.Sensitive, Restricted = PermissionLevel.Restricted, Development = PermissionLevel.Development;

    /// <summary>Whoever adds something that a service can ask for has to decide here how much harm it does.</summary>
    [TestMethod]
    public void EachKindOfRight_HasALevel()
    {
        var requests = new Dictionary<string, (ServiceRequests Request, string Name, PermissionLevel Level)>
        {
            [nameof(ServiceRequests.Contracts)] = (new() { Contracts = [new() { Contract = "a.clock", Version = new(1, 0) }] }, "a.clock", Normal),
            [nameof(ServiceRequests.AllContracts)] = (new() { AllContracts = true }, "*", Development),
            [nameof(ServiceRequests.Devices)] = (new() { Devices = [new() { Class = "gpu", ReadWrite = true }] }, "gpu:write", Sensitive),
            [nameof(ServiceRequests.Kernel)] = (new() { Kernel = [KernelRight.SetTime] }, "kernel:set-time", Restricted),
            [nameof(ServiceRequests.Programs)] = (new() { Programs = ["mke2fs"] }, "program:mke2fs", Restricted),
            [nameof(ServiceRequests.Network)] = (new() { Network = new() }, "network", Normal),
            [nameof(ServiceRequests.State)] = (new() { State = true }, "state", Normal),
        };
        Assert.AreSequenceEqual(GetNames(typeof(ServiceRequests)), requests.Keys.Order(StringComparer.Ordinal), "A new kind of right needs a level in RightLevels, and a line here, in the plan and in doc/02-services/05-packages-and-updates.md.");
        foreach ((string kind, (ServiceRequests request, string name, PermissionLevel level)) in requests)
        {
            PackageRight right = Assert.ContainsSingle(List(Manifest() with { Use = request }), kind);
            Assert.AreEqual($"{name}: {level}", $"{right.Name}: {right.Level}");
            Assert.IsGreaterThan(5, right.Description.Length);
        }

        var limits = new Dictionary<string, (Func<int, ResourceLimits> Create, string Name, int Normal, int Sensitive)>
        {
            [nameof(ResourceLimits.MemoryMiB)] = (static value => new() { MemoryMiB = value }, "memory", 256, 1024),
            [nameof(ResourceLimits.Processes)] = (static value => new() { Processes = value }, "processes", 32, 256),
            [nameof(ResourceLimits.CpuPercent)] = (static value => new() { CpuPercent = value }, "cpu", 100, 400),
            [nameof(ResourceLimits.OpenFiles)] = (static value => new() { OpenFiles = value }, "open-files", 512, 4096),
        };
        Assert.AreSequenceEqual(GetNames(typeof(ResourceLimits)), limits.Keys.Order(StringComparer.Ordinal), "A new limit needs levels in RightLevels too.");
        foreach ((Func<int, ResourceLimits> create, string name, int normal, int sensitive) in limits.Values)
        {
            Assert.IsEmpty(List(Manifest() with { Limits = create(normal) }), name);
            Assert.AreEqual($"{name}:{normal + 1}: Sensitive", Show(Manifest() with { Limits = create(normal + 1) }));
            Assert.AreEqual($"{name}:{sensitive}: Sensitive", Show(Manifest() with { Limits = create(sensitive) }));
            Assert.AreEqual($"{name}:{sensitive + 1}: Restricted", Show(Manifest() with { Limits = create(sensitive + 1) }));
            Assert.AreEqual($"{name}:{int.MaxValue}: Restricted", Show(Manifest() with { Limits = create(int.MaxValue) }));
        }

        // What else is in a service.json gives no right. An app offers less than a service, and is not started again after a crash.
        Assert.AreSequenceEqual(new[] { "Entry", "Format", "Id", "Kind", "Limits", "OldSettings", "Provides", "Sets", "Settings", "Start", "Use", "Version", "WaitFor" }, GetNames(typeof(ServiceManifest)), "Can a service get more than others with the new member? Then it needs a level.");

        static IEnumerable<string> GetNames(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(static property => property.Name).Order(StringComparer.Ordinal);
    }

    [TestMethod]
    public void EachRightOfTheKernelAndEachDevice_IsExplained()
    {
        foreach (KernelRight right in Enum.GetValues<KernelRight>())
        {
            PackageRight listed = List(Manifest() with { Use = new() { Kernel = [right] } }).Single();
            Assert.AreEqual(Restricted, listed.Level);
            Assert.DoesNotContain(right.ToString(), listed.Description, "It needs a text for people.");
        }
        foreach (DeviceClass device in DeviceClass.All)
        {
            foreach (bool isWritten in new[] { false, true })
            {
                PackageRight listed = List(Manifest() with { Use = new() { Devices = [new() { Class = device.Name, ReadWrite = isWritten }] } }).Single();
                Assert.AreEqual(isWritten ? $"{device.Name}:write" : device.Name, listed.Name);
                Assert.AreEqual(device.Name == "gpu" ? Sensitive : Restricted, listed.Level, device.Name);
                Assert.DoesNotContain("of the class", listed.Description, "It needs a text for people.");
            }
        }
        Assert.AreEqual("mouse: Restricted", Show(Manifest() with { Use = new() { Devices = [new() { Class = "mouse" }] } }), "What nobody knows needs the most trust.");
    }

    [TestMethod]
    [DataRow(1, Restricted)]
    [DataRow(1023, Restricted)]
    [DataRow(1024, Sensitive)]
    [DataRow(65535, Sensitive)]
    public void Port_HasALevelByItsNumber(int port, PermissionLevel level) =>
        Assert.AreEqual($"network: Normal, listen:{port}: {level}", Show(Manifest() with { Use = new() { Network = new() { Listen = [port] } } }));

    [TestMethod]
    public void OnlyTheProvider_SaysHowMuchHarmAPermissionDoes()
    {
        ServiceManifest package = Manifest() with { Use = new() { Contracts = [new() { Contract = "a.clock", Version = new(1, 0), Permissions = ["ask", "read", "set", "debug", "unknown"] }, new() { Contract = "a.missing", Version = new(1, 0), IsOptional = true, Permissions = ["set"] }] } };
        Assert.AreEqual("a.clock: Normal, a.clock/ask: Normal, a.clock/read: Sensitive, a.clock/set: Restricted, a.clock/debug: Development, a.clock/unknown: Restricted", Show(package));
    }

    [TestMethod]
    public void ReadingAndChangingSettings_NeedDifferentLevelsOfTrust()
    {
        ServiceManifest package = Manifest() with { Use = new() { Contracts = [new() { Contract = "melody.services", Version = new(1, 0), Permissions = ["read-settings", "change-settings"] }] } };
        Assert.AreEqual("melody.services: Normal, melody.services/read-settings: Sensitive, melody.services/change-settings: Restricted", Show(package));
    }

    [TestMethod]
    public void RightAskedTwice_HasItsHighestLevel()
    {
        // The same name through two major versions of a contract: the package offers the second one itself, with a lower level.
        ServiceManifest package = Manifest() with
        {
            Provides = [Provides("a.clock", ("set", Normal)) with { Version = new(2, 0) }],
            Use = new() { Contracts = [new() { Contract = "a.clock", Version = new(2, 0), Permissions = ["set"] }, new() { Contract = "a.clock", Version = new(1, 0), Permissions = ["set"] }] },
        };
        Assert.AreEqual("a.clock: Normal, a.clock/set: Restricted", Show(package));
    }

    [TestMethod]
    public void NameOfTheSystem_NeedsTheMostTrust()
    {
        ServiceManifest package = Manifest("melody.time") with { Provides = [Provides("melody.time"), Provides("melody.zone"), Provides("a.other")] };
        Assert.AreEqual("provide:melody.time: Restricted, provide:melody.zone: Restricted", Show(package));

        // What the image has under this name is replaced as a whole.
        ServiceManifest image = Manifest("melody.time") with { Provides = [Provides("melody.time")] };
        Assert.AreEqual("replace:melody.time: Restricted, provide:melody.zone: Restricted", Show(package, image));
        Assert.AreEqual("replace:a.package: Restricted", Show(Manifest(), Manifest()));
    }

    [TestMethod]
    [DataRow("a.clock/set", "a.clock/set", false)]
    [DataRow("a.clock/set", "a.clock", true)]
    [DataRow("a.clock/set", "a.clock/set2", true)]
    [DataRow("memory:300", "memory:300", false)]
    [DataRow("memory:300", "memory:512", false)]
    [DataRow("memory:300", "memory:299", true)]
    [DataRow("memory:300", "processes:512", true)]
    [DataRow("memory:300", "memory:-1", true)]
    [DataRow("memory:300", "memory:99999999999", true)]
    [DataRow("memory:300", "memory", true)]
    [DataRow("listen:7000", "listen:8000", true)]
    [DataRow("input", "input:write", false)]
    [DataRow("input:write", "input", true)]
    [DataRow("a.clock/set", "a.clock/set:write", true)]
    [DataRow("listen:7000", "listen:7000:write", true)]
    [DataRow("*", "", true)]
    public void Acceptance_IsForThisOrLess(string asked, string accepted, bool needsAcceptance)
    {
        Assert.AreEqual(needsAcceptance, RightLevels.NeedsAcceptance(new PackageRight(asked, Sensitive, ""), [accepted]));
        Assert.IsTrue(RightLevels.NeedsAcceptance(new PackageRight(asked, Restricted, ""), []));
        Assert.IsFalse(RightLevels.NeedsAcceptance(new PackageRight(asked, Normal, ""), []));
    }

    private static string Show(ServiceManifest package, ServiceManifest? replaced = null) => string.Join(", ", List(package, replaced).Select(static right => $"{right.Name}: {right.Level}"));

    private static PackageRight[] List(ServiceManifest package, ServiceManifest? replaced = null)
    {
        ServiceManifest clock = Manifest("a.clock") with { Provides = [Provides("a.clock", ("ask", Normal), ("read", Sensitive), ("set", Restricted), ("debug", Development))] };
        return RightLevels.List(new BootPlan { DefaultTarget = "main", Targets = new() { ["main"] = new() }, Services = [new() { Path = "clock", Manifest = clock }, new() { Path = "package", Manifest = package }] }, package, replaced);
    }

    private static ServiceManifest Manifest(string id = "a.package") => new() { Id = id, Version = "1.0.0", Entry = "Package.dll", Start = ServiceStart.Demand };

    private static ProvidedContract Provides(string contract, params (string Name, PermissionLevel Level)[] permissions) =>
        new() { Contract = contract, Version = new(1, 0), Hash = "sha256:0", Permissions = new(permissions.ToDictionary(static permission => permission.Name, static permission => permission.Level), StringComparer.Ordinal) };
}
