// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Runtime;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Erofs;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>A generation with System, its services and the two files that System reads. The assemblies are only a few bytes.</summary>
[TestClass]
public sealed class GenerationTests
{
    private const string RuntimeVersion = "11.0.1";

    private static readonly ServiceRule s_clockGrant = new() { Id = "test.clock", Uid = 900 }, s_networkGrant = new() { Id = "test.network", Uid = 901 };

    private readonly string _root = Directory.CreateTempSubdirectory("melody-generation-").FullName;
    private readonly string _system, _clock, _network;

    public GenerationTests()
    {
        _system = WriteProgram("system", "XenoAtom.Melody.System", "XenoAtom.Melody.Services");
        _clock = WriteService("clock", "test.clock", "Clock");
        _network = WriteService("network", "test.network", "Network");
    }

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void Pack_ContainsTheServicesAndTheirPlan()
    {
        (string id, InitramfsBuilder image) = Pack();

        Assert.IsTrue(GenerationStore.IsValidGenerationId(id));
        CollectionAssert.AreEquivalent(
            new[]
            {
                "XenoAtom.Melody.System.dll", "XenoAtom.Melody.System.deps.json", "XenoAtom.Melody.System.runtimeconfig.json",
                "boot-plan.json", "policy.json",
                "services/test.clock/Clock.dll", "services/test.clock/Clock.deps.json", "services/test.clock/Clock.runtimeconfig.json", "services/test.clock/service.json",
                "services/test.network/Network.dll", "services/test.network/Network.deps.json", "services/test.network/Network.runtimeconfig.json", "services/test.network/service.json",
            },
            ReadManifest(image, id).Files.Keys.ToArray(),
            "XenoAtom.Melody.Services.dll is in the shared framework, so no program has it.");

        BootPlan plan = BootPlan.Parse(Read(image, id, "boot-plan.json"));
        CollectionAssert.AreEqual(new[] { "services/test.clock", "services/test.network" }, plan.Services.Select(static service => service.Path).ToArray());
        Assert.AreEqual("Clock.dll", plan.Find("test.clock")!.Manifest.Entry);
        CollectionAssert.AreEqual(new[] { 900, 901 }, ServicePolicy.Parse(Read(image, id, "policy.json")).Rules.Select(static rule => rule.Uid).ToArray());

        string runtimeConfig = Encoding.UTF8.GetString(Read(image, id, "services/test.clock/Clock.runtimeconfig.json"));
        Assert.Contains(MelodySharedFrameworkPacker.DefaultFrameworkName, runtimeConfig);
        Assert.Contains("\"Disable\"", runtimeConfig);
    }

    [TestMethod]
    public void Pack_IsAcceptedByTheMachineUntilAFileChanges()
    {
        (string id, InitramfsBuilder image) = Pack();

        // As on the machine: out of the read-only image, into a folder.
        using var stream = new MemoryStream();
        ErofsImageBuilder.WriteTo(image.FileSystem, stream, new ErofsBuildOptions { InlineData = true, NormalizedTimestamp = InitramfsBuildOptions.DefaultTimestamp });
        stream.Position = 0;
        var machine = new UnixInMemoryFileSystem();
        using (var reader = new ErofsReader(stream, leaveOpen: true)) machine.ReadFrom(reader);
        string folder = Path.Combine(_root, "machine");
        Copy((UnixDirectory)machine.GetEntry($"/melody/bin/gen-{id}"), folder);

        MelodyGenerationManifest manifest = MelodyGenerationManifest.Parse(File.ReadAllText(Path.Combine(folder, "generation-manifest.json")));
        manifest.VerifyIntegrity(folder, sharedFrameworksRoot: null);
        foreach (string file in new[] { "boot-plan.json", "policy.json", "services/test.clock/service.json", "services/test.network/Network.dll" })
        {
            string path = Path.Combine(folder, file);
            byte[] content = File.ReadAllBytes(path);
            File.WriteAllBytes(path, [.. content, 32]);
            Assert.Contains(file, Assert.ThrowsExactly<InvalidDataException>(() => manifest.VerifyIntegrity(folder, sharedFrameworksRoot: null)).Message);
            File.WriteAllBytes(path, content);
        }
        manifest.VerifyIntegrity(folder, sharedFrameworksRoot: null);
    }

    [TestMethod]
    public void Id_ChangesWithAServiceAndWithAGrant()
    {
        string id = Pack().Id;
        Assert.AreEqual(id, Pack().Id);
        Assert.AreEqual(id, Pack(services: [_network, _clock]).Id, "The order of the services has no meaning.");

        Assert.AreNotEqual(id, Pack(grants: [s_clockGrant with { Uid = 902 }, s_networkGrant]).Id);
        Assert.AreNotEqual(id, Pack(grants: [s_networkGrant], services: [_network]).Id);

        // A documentation file is not in the image, another XML file is.
        File.WriteAllText(Path.Combine(_clock, "Clock.xml"), "<doc />");
        File.WriteAllText(Path.Combine(_clock, "Clock.pdb"), "symbols");
        Assert.AreEqual(id, Pack().Id);
        File.WriteAllText(Path.Combine(_clock, "settings.xml"), "<settings />");
        string withSettings = Pack().Id;
        Assert.AreNotEqual(id, withSettings);
        File.WriteAllText(Path.Combine(_clock, "settings.xml"), "<settings a='1' />");
        Assert.AreNotEqual(withSettings, Pack().Id);
    }

    [TestMethod]
    public void Pack_OfAnImageWithoutServices()
    {
        (string id, InitramfsBuilder image) = Pack(grants: [], services: []);

        Assert.IsEmpty(BootPlan.Parse(Read(image, id, "boot-plan.json")).Services);
        Assert.IsEmpty(ServicePolicy.Parse(Read(image, id, "policy.json")).Rules);
        Assert.IsFalse(ReadManifest(image, id).Files.Keys.Any(static file => file.StartsWith("services/", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Write_ReplacesTheGenerationInTheOutputFolder()
    {
        string output = Path.Combine(_root, "output");
        GenerationBuildResult first = Write();
        Assert.AreEqual(Pack().Id, first.Id, "The same files have the same id as in the image, so nothing has to be deployed.");
        Verify(first);
        Assert.AreEqual(first, Write());

        // Another service and another library, so both folders have another name.
        File.WriteAllText(Path.Combine(_clock, "settings.xml"), "<settings />");
        foreach (string program in new[] { _system, _clock, _network }) File.WriteAllText(Path.Combine(program, "XenoAtom.Melody.Services.dll"), "a new version");
        File.WriteAllText(Path.Combine(output, "notes.txt"), "of the developer");
        GenerationBuildResult second = Write();
        Assert.AreNotEqual(first.Id, second.Id);
        Assert.AreNotEqual(first.FrameworkVersion, second.FrameworkVersion);
        Verify(second);
        Assert.IsTrue(File.Exists(Path.Combine(output, "notes.txt")));

        GenerationBuildResult Write() => GenerationBuilder.Write(output, new GenerationPrograms(_system, CreateServices(), "linux-musl-x64", RuntimeVersion));

        void Verify(GenerationBuildResult result)
        {
            string folder = Directory.GetDirectories(Path.Combine(output, "bin")).Single(), shared = Path.Combine(output, "shared");
            Assert.AreEqual($"gen-{result.Id}", Path.GetFileName(folder));
            Assert.AreEqual(result.FrameworkVersion, Path.GetFileName(Directory.GetDirectories(Path.Combine(shared, "XenoAtom.Melody.App")).Single()));
            MelodyGenerationManifest manifest = MelodyGenerationManifest.Parse(File.ReadAllText(Path.Combine(folder, "generation-manifest.json")));
            manifest.VerifyIntegrity(folder, shared);
            Assert.AreEqual("x64", manifest.Architecture);

            FileInfo[] files = [.. new[] { "bin", "shared" }.SelectMany(name => new DirectoryInfo(Path.Combine(output, name)).GetFiles("*", SearchOption.AllDirectories))];
            Assert.AreEqual((files.Length, files.Sum(static file => file.Length)), (result.FileCount, result.Size));
        }
    }

    [TestMethod]
    public void RuntimeVersion_ComesFromTheArchiveOfTheSdk()
    {
        Assert.AreEqual("11.0.1", GenerationBuilder.ReadRuntimeVersion(WriteArchive("./dotnet", "./shared/Microsoft.AspNetCore.App/11.0.2/a.dll", "./shared/Microsoft.NETCore.App/11.0.1/b.dll")));
        Assert.Contains("Microsoft.NETCore.App", Assert.ThrowsExactly<InvalidDataException>(() => GenerationBuilder.ReadRuntimeVersion(WriteArchive("./dotnet"))).Message);

        string WriteArchive(params string[] names)
        {
            string path = Path.Combine(_root, "sdk.tar.gz");
            using var writer = new TarWriter(new GZipStream(File.Create(path), CompressionLevel.Fastest));
            foreach (string name in names) writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name));
            return path;
        }
    }

    [TestMethod]
    public void Mistakes_AreReportedAllAtOnce()
    {
        // One without a grant, one with a grant of a service that is not there.
        var exception = Assert.ThrowsExactly<InvalidDataException>(() => Pack(grants: [s_clockGrant, s_clockGrant with { Id = "test.unknown", Uid = 905 }]));

        string[] errors = [.. exception.Message.Split(Environment.NewLine).Where(static line => line.StartsWith("PLAN007: ", StringComparison.Ordinal))];
        Assert.HasCount(2, errors);
        Assert.IsTrue(errors.Any(static error => error.Contains("test.network", StringComparison.Ordinal)));
        Assert.IsTrue(errors.Any(static error => error.Contains("test.unknown", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void ServiceWithoutManifest_IsNamed()
    {
        File.Delete(Path.Combine(_network, "service.json"));
        var exception = Assert.ThrowsExactly<InvalidDataException>(() => Pack());
        Assert.Contains(_network, exception.Message);
        Assert.Contains("MelodyService", exception.Message);

        File.WriteAllText(Path.Combine(_network, "service.json"), "{}");
        Assert.Contains(_network, Assert.ThrowsExactly<InvalidDataException>(() => Pack()).Message);
    }

    [TestMethod]
    public void ServiceWithAnotherVersionOfASharedAssembly_IsRefused()
    {
        File.WriteAllText(Path.Combine(_clock, "XenoAtom.Melody.Services.dll"), "another version");
        var exception = Assert.ThrowsExactly<InvalidDataException>(() => Pack());
        Assert.Contains("XenoAtom.Melody.Services.dll", exception.Message);
        Assert.Contains(_clock, exception.Message);
    }

    [TestMethod]
    public void LibraryThatOnlyOneServiceHas_StaysWithIt()
    {
        File.WriteAllText(Path.Combine(_clock, "Private.dll"), "a library");
        File.WriteAllText(Path.Combine(_clock, "Private.xml"), "<doc />");
        File.WriteAllText(Path.Combine(_clock, "Clock.deps.json"), """
            {
              "targets": { "net": {
                "Clock/1.0.0": { "dependencies": { "XenoAtom.Melody.Services": "1.0.0", "Private": "2.0.0" }, "runtime": { "Clock.dll": {} } },
                "XenoAtom.Melody.Services/1.0.0": { "runtime": { "XenoAtom.Melody.Services.dll": {} } },
                "Private/2.0.0": { "runtime": { "lib/net11.0/Private.dll": { "localPath": "Private.dll" } } } } },
              "libraries": {}
            }
            """);

        (string id, InitramfsBuilder image) = Pack();

        string[] files = [.. ReadManifest(image, id).Files.Keys];
        CollectionAssert.Contains(files, "services/test.clock/Private.dll");
        CollectionAssert.DoesNotContain(files, "services/test.clock/Private.xml");
        string dependencies = Encoding.UTF8.GetString(Read(image, id, "services/test.clock/Clock.deps.json"));
        Assert.Contains("Private.dll", dependencies);
        Assert.DoesNotContain("XenoAtom.Melody.Services.dll", dependencies);
    }

    [TestMethod]
    public void ImageProject_CannotChangeAnExistingImage()
    {
        var options = new MelodyDevOptions { LockPath = "", CacheDirectory = _root, OutputDirectory = _root, NoBuild = true, ImageProjectPath = "Product.csproj" };
        var exception = Assert.ThrowsExactly<ArgumentException>(() => MelodyDevOrchestrator.RunAsync(options, static (_, _, _, _, _, _, _) => Task.FromResult<string?>(null),
            TextWriter.Null, TextWriter.Null, LogManager.GetLogger("GenerationTests")).GetAwaiter().GetResult());
        Assert.Contains("--image-project", exception.Message);
    }

    [TestMethod]
    public void PublishProject_ReadsPathsWithSpecialCharacters()
    {
        // MSBuild reads the file, and says what it understood.
        string image = Path.Combine(_root, "a;b", "$(c) 100%25.proj"), service = Path.Combine(_root, "it's @(d).proj"), output = Path.Combine(_root, "out;put");
        string project = Path.Combine(_root, "publish.proj");
        Stage2Publisher.CreateProject([image], [(service, output)], "linux-musl-x64").Save(project);

        string json = NativeAotCrossBuilder.RunDotNetAsync(["msbuild", project, "-nologo", "-getItem:ImageProject", "-getItem:PublishedProgram"], _root, CancellationToken.None).GetAwaiter().GetResult();

        using var document = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement items = document.RootElement.GetProperty("Items");
        Assert.AreEqual(image, items.GetProperty("ImageProject").EnumerateArray().Single().GetProperty("Identity").GetString());
        System.Text.Json.JsonElement program = items.GetProperty("PublishedProgram").EnumerateArray().Single();
        Assert.AreEqual(service, program.GetProperty("Identity").GetString());
        Assert.AreEqual($"PublishDir={output}{Path.DirectorySeparatorChar}", program.GetProperty("AdditionalProperties").GetString());
    }

    private (string Id, InitramfsBuilder Image) Pack(ServiceRule[]? grants = null, string[]? services = null)
    {
        var builder = new InitramfsBuilder();
        builder.FileSystem.CreateDirectory($"/usr/dotnet/shared/Microsoft.NETCore.App/{RuntimeVersion}", createIntermediateDirectories: true);
        MelodySharedFrameworkPackageResult framework = MelodySharedFrameworkPacker.PackSharedFramework(builder, _system, "linux-musl-x64");
        return (MelodySharedFrameworkPacker.PackGeneration(builder, "dev", _system, CreateServices(grants, services), framework).GenerationId, builder);
    }

    private ImageServices CreateServices(ServiceRule[]? grants = null, string[]? services = null) => ImageServices.Create(
        new ImageDeclaration { Targets = [new ImageTarget("desktop", []) { IsDefault = true }], Grants = grants ?? [s_clockGrant, s_networkGrant] }, services ?? [_clock, _network]);

    private string WriteService(string folder, string id, string name)
    {
        string path = WriteProgram(folder, name, "XenoAtom.Melody.Services");
        File.WriteAllText(Path.Combine(path, "service.json"), new ServiceManifest { Id = id, Version = "1.0.0", Entry = $"{name}.dll", Start = ServiceStart.Boot }.ToJson());
        return path;
    }

    private string WriteProgram(string folder, string name, string library)
    {
        string path = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        File.WriteAllText(Path.Combine(path, $"{name}.dll"), name);
        File.WriteAllText(Path.Combine(path, $"{library}.dll"), library);
        File.WriteAllText(Path.Combine(path, $"{name}.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}""");
        File.WriteAllText(Path.Combine(path, $"{name}.deps.json"), $$"""{ "targets": { "net": { "{{name}}/1.0.0": { "runtime": { "{{name}}.dll": {} } }, "{{library}}/1.0.0": { "runtime": { "{{library}}.dll": {} } } } }, "libraries": {} }""");
        return path;
    }

    private static MelodyGenerationManifest ReadManifest(InitramfsBuilder image, string id) => MelodyGenerationManifest.Parse(Encoding.UTF8.GetString(Read(image, id, "generation-manifest.json")));

    private static byte[] Read(InitramfsBuilder image, string id, string file) => Read((UnixFile)image.FileSystem.GetEntry($"/melody/bin/gen-{id}/{file}"));

    private static byte[] Read(UnixFile file)
    {
        using var content = new MemoryStream();
        file.Content.CopyTo(content);
        return content.ToArray();
    }

    private static void Copy(UnixDirectory source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (UnixFileSystemEntry entry in source.Entries)
        {
            if (entry is UnixDirectory directory) Copy(directory, Path.Combine(target, entry.Name));
            else File.WriteAllBytes(Path.Combine(target, entry.Name), Read((UnixFile)entry));
        }
    }
}
