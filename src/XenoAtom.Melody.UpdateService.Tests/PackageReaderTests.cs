// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>Each rule of <see cref="PackageReader"/> with a package that breaks it.</summary>
[TestClass]
public sealed class PackageReaderTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "melody-reader-" + Guid.NewGuid().ToString("N"));
    private readonly List<SafeFileHandle> _handles = [];

    [TestInitialize]
    public void Initialize() => Directory.CreateDirectory(_folder);

    [TestCleanup]
    public void Cleanup()
    {
        foreach (SafeFileHandle handle in _handles) handle.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [TestMethod]
    public void Package_IsReadAndExtracted()
    {
        var package = new TestPackage();
        package.Others.Add(new TestZipEntry { Name = "melody/contracts/sample.clock.openrpc.json", Content = "{}"u8.ToArray() });
        package.Others.Add(new TestZipEntry { Name = "melody/contracts/sample.clock.v2.openrpc.json", Content = "{}"u8.ToArray() });
        package = package with { ChangeManifest = static manifest => manifest with { Provides = [Provided(1), Provided(2)] } };
        (PackageArchive archive, PackageContent content) = Read(package.Build());

        Assert.AreEqual("sample.clock", content.Manifest.Id);
        Assert.AreEqual("it is not signed", content.Signature.Problem);
        CollectionAssert.AreEquivalent(
            new[] { "service.json", "app/Clock.Service.dll", "app/Clock.Service.deps.json", "app/Clock.Service.runtimeconfig.json", "app/runtimes/linux-x64/native/libclock.so", "contracts/sample.clock.openrpc.json", "contracts/sample.clock.v2.openrpc.json" },
            content.Files.Select(static file => file.Path).ToArray());

        string folder = Path.Combine(_folder, "extracted");
        Directory.CreateDirectory(folder);
        var written = new List<long>();
        PackageReader.Extract(archive, content, folder, written.Add, CancellationToken.None);

        Assert.AreEqual("ELF a library", File.ReadAllText(Path.Combine(folder, "app", "runtimes", "linux-x64", "native", "libclock.so")));
        Assert.AreEqual(content.Length, written[^1]);
        Assert.IsFalse(File.Exists(Path.Combine(folder, "sample.clock.nuspec")), "Only the folder melody is kept.");
        if (!OperatingSystem.IsWindows())
        {
            Assert.AreEqual(ModuleFile.Readable, File.GetUnixFileMode(Path.Combine(folder, "app", "Clock.Service.dll")));
            Assert.AreEqual(ModuleFile.Executable, File.GetUnixFileMode(Path.Combine(folder, "app", "runtimes", "linux-x64")));
        }
    }

    [TestMethod]
    public void SignedPackage_HasItsSigner()
    {
        (_, PackageContent content) = Read(TestNuGetSigner.Sign(new TestPackage().Build(), ["XenoAtom"]), [TestNuGetSigner.CertificateSha256]);

        CollectionAssert.AreEqual(new[] { "XenoAtom" }, content.Signature.Signer!.Owners);
    }

    [TestMethod]
    public void OtherIdInTheNuspec_IsRefused()
    {
        AssertRefused(new TestPackage { NuspecId = "Sample.Other" }, "the id 'Sample.Other'");
        Read(new TestPackage { NuspecId = "SAMPLE.clock" }.Build()); // Upper and lower case do not count, as in NuGet.
    }

    [TestMethod]
    public void OtherVersionInTheNuspec_IsRefused() => AssertRefused(new TestPackage { NuspecVersion = "1.2.1" }, "the version '1.2.1'");

    [TestMethod]
    public void PackageThatIsNotAService_IsRefused()
    {
        AssertRefused(new TestPackage { PackageTypes = string.Empty }, "package type MelodyService");
        AssertRefused(new TestPackage { PackageTypes = """<packageTypes><packageType name="Dependency" /></packageTypes>""" }, "package type MelodyService");
        AssertRefused(new TestPackage { PackageTypes = """<packageTypes><packageType name="MelodyService" /><packageType name="DotnetTool" /></packageTypes>""" }, "package type MelodyService");
    }

    [TestMethod]
    public void PackageWithDependencies_IsRefused() =>
        AssertRefused(new TestPackage { Dependencies = """<dependencies><group targetFramework="net11.0"><dependency id="Other" version="1.0.0" /></group></dependencies>""" }, "names dependencies");

    [TestMethod]
    public void App_IsRead()
    {
        (_, PackageContent content) = Read(new TestPackage { ChangeManifest = static manifest => manifest with { Kind = ServiceKind.App } }.Build());

        Assert.AreEqual(ServiceKind.App, content.Manifest.Kind);
    }

    [TestMethod]
    public void PackageWithoutServiceJson_IsRefused()
    {
        TestZip zip = new TestPackage().ToZip();
        zip.Entries.RemoveAll(static entry => entry.Name == "melody/service.json");

        AssertRefused(zip.Build(), "no melody/service.json");
    }

    [TestMethod]
    [DataRow(4, null, DisplayName = "As large as the settings of a machine can be")]
    [DataRow(5, "at most 131072", DisplayName = "Larger")]
    public void SettingsInServiceJson_AreKept_UpToTheLimit(int groups, string? error)
    {
        var package = new TestPackage { ChangeManifest = manifest => manifest with { Settings = new(Enumerable.Range(0, groups).ToDictionary(static i => $"sample.clock.g{i}", static i => CreateSchema($"sample.clock.g{i}")), StringComparer.Ordinal) } };
        if (error is not null)
        {
            AssertRefused(package, error);
            return;
        }

        ServiceManifest manifest = Read(package.Build()).Content.Manifest;
        Assert.AreEqual(2, manifest.Format);
        Assert.IsTrue(JsonElement.DeepEquals(CreateSchema("sample.clock.g3"), manifest.Settings["sample.clock.g3"]));

        static JsonElement CreateSchema(string name) => JsonElement.Parse($$"""
            {"$schema":"http://json-schema.org/draft-07/schema#","title":"{{name}}","x-jsonrpc-schema":true,"description":"{{new string('a', 31 * 1024)}}","type":"object","properties":{},"additionalProperties":false}
            """);
    }

    [TestMethod]
    public void UnknownFileOfMelody_IsRefused()
    {
        var package = new TestPackage();
        package.Others.Add(new TestZipEntry { Name = "melody/hooks/install.sh", Content = "rm -rf /"u8.ToArray() });

        AssertRefused(package, "does not know. Update the image");
    }

    [TestMethod]
    public void DescriptionOfAContractThatTheServiceDoesNotOffer_IsRefused()
    {
        var package = new TestPackage();
        package.Others.Add(new TestZipEntry { Name = "melody/contracts/melody.time.openrpc.json", Content = "{}"u8.ToArray() });

        AssertRefused(package, "melody/contracts/melody.time.openrpc.json");
    }

    [TestMethod]
    public void FilesOutsideOfMelody_AreIgnored()
    {
        var package = new TestPackage();
        package.Others.Add(new TestZipEntry { Name = "lib/net11.0/Other.dll", Content = "x"u8.ToArray() });
        package.Others.Add(new TestZipEntry { Name = "readme.md", Content = "x"u8.ToArray() });

        Assert.IsFalse(Read(package.Build()).Content.Files.Any(static file => file.Path.Contains("Other") || file.Path.Contains("readme")));
    }

    [TestMethod]
    public void PackageWithoutItsProgram_IsRefused()
    {
        foreach (string file in new[] { "Clock.Service.dll", "Clock.Service.deps.json", "Clock.Service.runtimeconfig.json" })
        {
            var package = new TestPackage();
            package.AppFiles.Remove(file);
            AssertRefused(package, $"no '{file}'");
        }
    }

    [TestMethod]
    public void ProgramForAnotherFramework_IsRefused()
    {
        AssertRefused(WithRuntimeConfig("""{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0" } } }"""), "does not name the framework XenoAtom.Melody.App");
        AssertRefused(WithRuntimeConfig("""{ "runtimeOptions": { "frameworks": [ { "name": "XenoAtom.Melody.App" }, { "name": "Microsoft.WindowsDesktop.App" } ] } }"""), "Microsoft.WindowsDesktop.App");
        AssertRefused(WithRuntimeConfig("""{ "runtimeOptions": { "includedFrameworks": [ { "name": "Microsoft.NETCore.App" } ] } }"""), "self-contained");
        AssertRefused(WithRuntimeConfig("not json"), "cannot be read");
    }

    [TestMethod]
    public void ProgramWithAspNetCore_NeedsAnImageWithIt()
    {
        TestPackage package = WithRuntimeConfig("""{ "runtimeOptions": { "frameworks": [ { "name": "XenoAtom.Melody.App" }, { "name": "Microsoft.AspNetCore.App" } ] } }""");

        AssertRefused(package, "which this image does not have");
        Read(package.Build(), hasAspNetCore: true);
    }

    [TestMethod]
    public void TooLargePackage_IsRefused()
    {
        var package = new TestPackage();
        package.Others.Add(new TestZipEntry { Name = "melody/app/large.bin", Content = new byte[1000], DeclaredLength = PackageReader.MaxLength });

        AssertRefused(package, "at most 1073741824");
    }

    [TestMethod]
    public void NuspecWithADocumentType_IsRefused()
    {
        // An entity could read a file of the machine.
        TestZip zip = new TestPackage().ToZip();
        int index = zip.Entries.FindIndex(static entry => entry.Name.EndsWith(".nuspec", StringComparison.Ordinal));
        zip.Entries[index] = new TestZipEntry { Name = zip.Entries[index].Name, Content = """<?xml version="1.0"?><!DOCTYPE package [<!ENTITY e SYSTEM "file:///etc/passwd">]><package><metadata><id>&e;</id></metadata></package>"""u8.ToArray() };

        AssertRefused(zip.Build(), "cannot be read");
    }

    [TestMethod]
    public void TwoNuspecs_AreRefused()
    {
        TestZip zip = new TestPackage().ToZip();
        zip.Add("Other.nuspec", "<package />");

        AssertRefused(zip.Build(), "more than one .nuspec");
    }

    [TestMethod]
    public void HostileTextInTheManifest_IsShownWithoutControlCharacters()
    {
        string message = AssertRefused(new TestPackage { ServiceJson = "{ \"format\": 1, \"id\": \"evil\\u001b[2Jname\", \"version\": \"1.0.0\", \"entry\": \"Clock.Service.dll\", \"start\": \"boot\" }" }, "is not a valid name");

        Assert.IsFalse(message.Any(char.IsControl), message);
    }

    private static ProvidedContract Provided(int major) => new() { Contract = "sample.clock", Version = new ContractVersion(major, 0), Hash = new string('a', 64) };

    private static TestPackage WithRuntimeConfig(string json)
    {
        var package = new TestPackage();
        package.AppFiles["Clock.Service.runtimeconfig.json"] = json;
        return package;
    }

    private string AssertRefused(TestPackage package, string reason) => AssertRefused(package.Build(), reason);

    private string AssertRefused(byte[] file, string reason)
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => Read(file));
        Assert.Contains(reason, exception.Message);
        return exception.Message;
    }

    private (PackageArchive Archive, PackageContent Content) Read(byte[] file, string[]? certificates = null, bool hasAspNetCore = false)
    {
        string path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".nupkg");
        File.WriteAllBytes(path, file);
        SafeFileHandle handle = File.OpenHandle(path);
        _handles.Add(handle);
        PackageArchive archive = PackageArchive.Open(handle);
        return (archive, PackageReader.Read(archive, certificates ?? NuGetSignature.Certificates, hasAspNetCore));
    }
}
