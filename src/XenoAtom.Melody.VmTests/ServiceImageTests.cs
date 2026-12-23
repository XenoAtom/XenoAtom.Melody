// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;
using XenoAtom.UnixTools.Erofs;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// An image with services: its files, and that Melody accepts them.
/// </summary>
[TestClass]
public sealed class ServiceImageTests : VmTest
{
    [TestMethod]
    public async Task Boots_with_the_services_of_the_test_image()
    {
        VmImage image = await VmImage.WithTestServices;
        var files = new UnixInMemoryFileSystem();
        using (var reader = new ErofsReader(File.OpenRead(image.Files.OsImagePath!))) files.ReadFrom(reader);
        string generation = $"/melody/bin/gen-{image.GenerationId}";
        BootPlan plan = BootPlan.Parse(Read($"{generation}/{BootPlan.FileName}"));
        ServicePolicy policy = ServicePolicy.Parse(Read($"{generation}/{ServicePolicy.FileName}"));
        Assert.IsNotNull(plan.Find("sample.clock"));

        // System loads these. A second copy in a service would be another type, and memory for nothing.
        string[] shared = [.. Names("/usr/dotnet/shared/XenoAtom.Melody.App").SelectMany(version => Names($"/usr/dotnet/shared/XenoAtom.Melody.App/{version}")).Where(static name => name.EndsWith(".dll", StringComparison.Ordinal))];
        CollectionAssert.Contains(shared, "XenoAtom.Melody.Services.dll");
        foreach (ServiceEntry service in plan.Services)
        {
            Assert.IsNotNull(policy.Find(service.Id), $"{service.Id} has no rights.");
            string[] names = Names($"{generation}/{service.Path}");
            CollectionAssert.Contains(names, service.Manifest.Entry);
            CollectionAssert.Contains(names, ServiceManifest.FileName);
            Assert.IsEmpty(names.Intersect(shared), $"{service.Id} contains assemblies of the shared framework.");
        }

        // The machine compares every file of a generation with its hash before it starts System. Nothing starts the services yet.
        using var disk = VmDisk.CreateBlank();
        await using var vm = await MelodyVm.StartAsync(new() { Image = image, Disk = disk });
        await vm.Console.WaitForAsync($"Confirmed active generation '{image.GenerationId}'");

        string[] Names(string folder) => [.. ((UnixDirectory)files.GetEntry(folder)).Entries.Select(static entry => entry.Name)];

        byte[] Read(string path)
        {
            using var content = new MemoryStream();
            ((UnixFile)files.GetEntry(path)).Content.CopyTo(content);
            return content.ToArray();
        }
    }
}
