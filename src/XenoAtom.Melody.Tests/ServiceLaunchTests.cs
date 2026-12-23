// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class ServiceLaunchTests
{
    /// <summary>The runtimeconfig of a package names the framework of Melody without its version, so .NET would take the highest one that the machine has.</summary>
    [TestMethod]
    public void Package_StartsWithTheFrameworkOfSystem()
    {
        var manifest = new ServiceManifest { Id = "a.service", Version = "1.0.0", Entry = "A.dll", Start = ServiceStart.Demand };
        BootPlanResult result = BootPlanBuilder.Build(new ImageDeclaration { Grants = [new() { Id = "a.service", Uid = 900 }], Targets = [new("main", ["a.service"]) { IsDefault = true }] },
            [new() { Path = "services/a.service", Manifest = manifest }]);
        using OwnedFd control = OwnedFd.CreateForTesting(100, static _ => 0);
        var service = new ServiceLaunchSpec
        {
            Id = manifest.Id, Folder = "/state/packages/a.service/app", Entry = manifest.Entry, Rights = ServiceRights.Compute(result.Plan!, manifest, result.Policy!.Find(manifest.Id)!), Control = control, Group = "system/a.service",
        };

        ComponentLaunchSpec image = ComponentSupervisor.CreateComponentSpec(service);
        Assert.HasCount(2, image.Arguments);
        StringAssert.EndsWith(image.Arguments[1], "/a.service/A.dll");

        ComponentLaunchSpec package = ComponentSupervisor.CreateComponentSpec(new ServiceLaunchSpec
        {
            Id = service.Id, Folder = service.Folder, Entry = service.Entry, Rights = service.Rights, Control = control, Group = service.Group, FrameworkVersion = "1.2.0",
        });
        CollectionAssert.AreEqual(new[] { image.Arguments[0], "exec", "--fx-version", "1.2.0", image.Arguments[1] }, package.Arguments.ToArray());
    }
}
