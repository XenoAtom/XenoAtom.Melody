// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Compression;
using System.Reflection;
using System.Xml.Linq;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>What a release publishes: everything of the solution that can be packed.</summary>
[TestClass]
public sealed class PackageTests
{
    private static string s_folder = "";
    private static MelodyPackages s_packages = null!;

    public required TestContext TestContext { get; init; }

    [ClassInitialize]
    public static async Task PackAsync(TestContext context)
    {
        s_folder = Directory.CreateTempSubdirectory("melody-packages-").FullName;
        s_packages = await MelodyPackages.PackAsync(s_folder, Path.Combine(GetMetadata("MelodySdkDirectory"), "..", "..", "XenoAtom.Melody.slnx"), GetMetadata("Configuration"), context.CancellationToken);
    }

    [ClassCleanup]
    public static void DeletePackages() => Directory.Delete(s_folder, recursive: true);

    [TestMethod]
    public void Release_PublishesTheseNames_WithOneVersion()
    {
        XElement[] packages = [.. s_packages.Files.Select(static file =>
        {
            using ZipArchive package = ZipFile.OpenRead(file);
            using Stream specification = package.Entries.Single(static entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
            return XDocument.Load(specification).Root!.Elements().Single();
        })];
        string[] names = [.. packages.Select(static package => Get(package, "id")).Order(StringComparer.Ordinal)];
        Assert.AreSequenceEqual(File.ReadAllLines("Packages.txt"), names, "A new package belongs in Packages.txt. A sample, a service of the image or a test has <IsPackable>false</IsPackable>.");
        foreach (XElement package in packages)
        {
            Assert.AreEqual(s_packages.Version, Get(package, "version"), $"{Get(package, "id")} has a version of its own, because its project does not use MinVer.");
            Assert.AreEqual("BSD-2-Clause", Get(package, "license"), Get(package, "id"));
            Assert.AreEqual("https://github.com/XenoAtom/XenoAtom.Melody", Get(package, "projectUrl"), Get(package, "id"));

            // What they need of Melody is published too.
            foreach (string dependency in package.Descendants().Where(static element => element.Name.LocalName == "dependency").Select(static element => (string)element.Attribute("id")!))
            {
                if (dependency.StartsWith("XenoAtom.Melody", StringComparison.Ordinal)) Assert.Contains(dependency, names, Get(package, "id"));
            }
        }

        static string Get(XElement package, string name) => package.Elements().Single(element => element.Name.LocalName == name).Value;
    }

    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task Service_OutsideOfTheRepository_NeedsOnlyThePackages()
    {
        string project = await s_packages.CreateServiceAsync();
        string output = Path.Combine(Path.GetDirectoryName(project)!, "out");
        await MelodyPackages.RunDotnetAsync(Path.GetDirectoryName(project)!, ["build", project, "--output", output, "-nologo", "-nodeReuse:false", "-warnaserror"], TestContext.CancellationToken);

        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(output, ServiceManifest.FileName)));
        Assert.AreEqual("sample.hello", manifest.Id);
        Assert.Contains("melody.network", File.ReadAllText(Path.Combine(output, ServiceManifest.FileName)));
        Assert.IsTrue(File.Exists(Path.Combine(output, "XenoAtom.Melody.Contracts.dll")));
    }

    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task App_OutsideOfTheRepository_NeedsOnlyThePackages()
    {
        string project = await s_packages.CreateAppAsync();
        string output = Path.Combine(Path.GetDirectoryName(project)!, "out");
        await MelodyPackages.RunDotnetAsync(Path.GetDirectoryName(project)!, ["build", project, "--output", output, "-nologo", "-nodeReuse:false", "-warnaserror"], TestContext.CancellationToken);

        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(output, ServiceManifest.FileName)));
        Assert.AreEqual(("sample.blue", ServiceKind.App), (manifest.Id, manifest.Kind));
        Assert.Contains("melody.display", manifest.Use.Contracts.Select(static contract => contract.Contract));
    }

    /// <summary>.NET reads this switch once, at the first use of TLS. A program that has used HTTPS before its first connection to a machine would have no TLS 1.3 on macOS.</summary>
    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task ProgramForThePC_HasTls13OnMacOS_FromItsStart()
    {
        string folder = Directory.CreateDirectory(Path.Combine(s_packages.Folder, "Lab")).FullName, output = Path.Combine(folder, "out");
        await File.WriteAllTextAsync(Path.Combine(folder, "Lab.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="XenoAtom.Melody.Remote" Version="{s_packages.Version}" />
              </ItemGroup>
            </Project>
            """, TestContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, "Program.cs"), """
            await using XenoAtom.Melody.Remote.MelodyDevice device = await XenoAtom.Melody.Remote.MelodyDevice.ConnectAsync();
            """, TestContext.CancellationToken);
        await MelodyPackages.RunDotnetAsync(folder, ["build", "--output", output, "-nologo", "-nodeReuse:false", "-warnaserror"], TestContext.CancellationToken);
        Assert.Contains("\"System.Net.Security.UseNetworkFramework\": true", File.ReadAllText(Path.Combine(output, "Lab.runtimeconfig.json")));
    }

    private static string GetMetadata(string name) => typeof(PackageTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == name).Value!;
}
