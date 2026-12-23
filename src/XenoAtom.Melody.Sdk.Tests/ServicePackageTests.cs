// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Build;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>What <c>dotnet pack</c> makes of a service outside of the repository, and whether it runs with the shared framework of a machine.</summary>
[TestClass]
public sealed class ServicePackageTests
{
    private const string Framework = "XenoAtom.Melody.App", OldFramework = "0.1.0-g01234567", NewFramework = "0.1.0-gfedcba98", Shim = "libxenoatom_melody_linux.so", Native = "runtimes/linux-musl-x64/native/libtest.so";

    private static readonly string[] s_quiet = ["-nologo", "-nodeReuse:false", "-warnaserror"];

    private static string s_folder = "", s_project = "", s_system = "";

    public required TestContext TestContext { get; init; }

    [ClassInitialize]
    public static async Task PackAsync(TestContext context)
    {
        s_folder = Directory.CreateTempSubdirectory("melody-service-package-").FullName;
        // This is a link on macOS. MSBuild compares paths as texts, and would leave the folder of a file out when it sees both forms.
        if (OperatingSystem.IsMacOS() && s_folder.StartsWith("/var/", StringComparison.Ordinal)) s_folder = "/private" + s_folder;
        string source = Path.Combine(GetMetadata("MelodySdkDirectory"), "..", ".."), configuration = GetMetadata("Configuration");
        MelodyPackages packages = await MelodyPackages.PackAsync(s_folder, Path.Combine(source, "XenoAtom.Melody.slnx"), configuration, context.CancellationToken);
        s_project = WriteProject(packages);
        s_system = Path.Combine(s_folder, "system");
        await Task.WhenAll(
            MelodyPackages.RunDotnetAsync(Path.GetDirectoryName(s_project)!, ["pack", s_project, "--output", Path.Combine(s_folder, "first"), .. s_quiet], context.CancellationToken),
            MelodyPackages.RunDotnetAsync(s_folder, ["publish", Path.Combine(source, "XenoAtom.Melody.System"), "--configuration", configuration, "--no-build", "--output", s_system, .. s_quiet], context.CancellationToken));
    }

    [ClassCleanup]
    public static void DeleteFolder() => Directory.Delete(s_folder, recursive: true);

    [TestMethod]
    public void Package_HasOnlyWhatAMachineNeeds()
    {
        // The assembly is Test.Package, and the id comes from the service.
        Dictionary<string, byte[]> files = Read(Path.Combine(s_folder, "first", "Sample.Packed.1.2.0.nupkg"));
        string[] expected =
        [
            "melody/app/%41 b+c.txt", "melody/app/.settings/LICENSE", $"melody/app/{Native}",
            "melody/app/Test.Package.deps.json", "melody/app/Test.Package.dll", "melody/app/Test.Package.runtimeconfig.json", "melody/app/XenoAtom.Interop.sqlite.dll",
            "melody/contracts/sample.packed.openrpc.json", "melody/contracts/sample.packed.v2.openrpc.json", "melody/service.json", "readme.md",
        ];
        // What NuGet adds itself is not for the machine.
        string[] names = [.. files.Keys.Where(static name => name != "Sample.Packed.nuspec" && name != "[Content_Types].xml" && !name.StartsWith("_rels/", StringComparison.Ordinal) && !name.StartsWith("package/", StringComparison.Ordinal))];
        Assert.AreSequenceEqual(expected.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
        Assert.HasCount(1, Directory.GetFiles(Path.Combine(s_folder, "first")), "There is no package with symbols.");

        XElement package = XDocument.Load(new MemoryStream(files["Sample.Packed.nuspec"])).Root!.Elements().Single();
        Assert.AreEqual("Sample.Packed", Get("id")!.Value);
        Assert.AreEqual("1.2.0", Get("version")!.Value);
        XElement type = Get("packageTypes")!.Elements().Single();
        Assert.AreEqual("MelodyService", (string?)type.Attribute("name"));
        Assert.HasCount(1, type.Attributes());
        // NuGet also writes <frameworkReferences> for ASP.NET Core. The only way to avoid it would take ASP.NET Core away from the tests of the service too.
        foreach (string dependencies in new[] { "dependencies", "frameworkAssemblies", "references" }) Assert.IsNull(Get(dependencies), dependencies);

        XElement? Get(string name) => package.Elements().SingleOrDefault(element => element.Name.LocalName == name);
    }

    [TestMethod]
    public void Package_HasWhatTheBuildWrote()
    {
        Dictionary<string, byte[]> files = Read(Path.Combine(s_folder, "first", "Sample.Packed.1.2.0.nupkg"));
        string build = Path.Combine(Path.GetDirectoryName(s_project)!, "obj", "Release", "net11.0");
        Assert.AreSequenceEqual(File.ReadAllBytes(Path.Combine(build, ServiceManifest.FileName)), files["melody/service.json"]);
        Assert.AreSequenceEqual(File.ReadAllBytes(Path.Combine(build, "Test.Package.dll")), files["melody/app/Test.Package.dll"]);
        foreach (string contract in new[] { "sample.packed.openrpc.json", "sample.packed.v2.openrpc.json" })
            Assert.AreSequenceEqual(File.ReadAllBytes(Path.Combine(build, "jsonrpc", contract)), files[$"melody/contracts/{contract}"], contract);
        Assert.AreEqual("1.2.0", ServiceManifest.Parse(files["melody/service.json"]).Version);

        string deps = Encoding.UTF8.GetString(files["melody/app/Test.Package.deps.json"]);
        Assert.Contains(Native, deps);
        Assert.Contains("XenoAtom.Interop.sqlite.dll", deps);
        foreach (string assembly in ReadFrameworkList())
        {
            Assert.DoesNotContain($"{assembly}\"", deps);
            Assert.DoesNotContain($"\"{Path.GetFileNameWithoutExtension(assembly)}/", deps);
            Assert.DoesNotContain($"\"{Path.GetFileNameWithoutExtension(assembly)}\"", deps);
        }

        JsonNode options = JsonNode.Parse(files["melody/app/Test.Package.runtimeconfig.json"])!["runtimeOptions"]!;
        Assert.IsNull(options["framework"]);
        Assert.AreSequenceEqual(new[] { Framework, "Microsoft.AspNetCore.App" }, options["frameworks"]!.AsArray().Select(static framework => (string?)framework!["name"]));
        Assert.IsFalse((bool)options["configProperties"]!["System.Runtime.TieredPGO"]!, "The settings of the program stay.");
    }

    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task PackWithoutBuild_GivesTheSame()
    {
        await PackAsync(expectedExitCode: 0, "without-build");
        Dictionary<string, byte[]> first = Read(Path.Combine(s_folder, "first", "Sample.Packed.1.2.0.nupkg")), second = Read(Path.Combine(s_folder, "without-build", "Sample.Packed.1.2.0.nupkg"));
        string[] names = [.. first.Keys.Where(static name => name.StartsWith("melody/", StringComparison.Ordinal) || name.EndsWith(".nuspec", StringComparison.Ordinal))];
        foreach (string name in names) Assert.AreSequenceEqual(first[name], second[name], name);
        Assert.HasCount(first.Count, second);
        Assert.IsFalse(Directory.Exists(Path.Combine(Path.GetDirectoryName(s_project)!, "bin", "Release", "net11.0", "publish")), "A pack does not publish.");
    }

    [TestMethod]
    [DataRow("-property:PackageId=Other.Name", "MEL201", "Remove <PackageId> from the project, which gives 'Sample.Packed'")]
    [DataRow("-property:Version=2.0.0", "MEL202", "The package would have the version '2.0.0', and the service was built with '1.2.0'.")]
    [DataRow("-property:RuntimeIdentifier=linux-musl-x64", "MEL203", "Remove <RuntimeIdentifier> from the project")]
    [DataRow("-property:TargetFrameworks=net11.0", "MEL203", "Write <TargetFramework> in the project instead of <TargetFrameworks>.")]
    [DataRow("-property:Configuration=Debug", "MEL203", "The service was not built")]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task Mistake_IsAnErrorThatTellsWhatToDo(string property, string code, string message)
    {
        string output = await PackAsync(expectedExitCode: 1, "mistake", property);
        Assert.Contains($"error {code}: ", output);
        Assert.Contains(message, output);
        Assert.IsFalse(Directory.Exists(Path.Combine(s_folder, "mistake")), "There is no package.");
    }

    /// <summary>The version of the framework is another one in each image, and nobody changes the package when the image changes.</summary>
    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task Program_RunsWithTheFrameworkOfEachImage()
    {
        string folder = Path.Combine(s_folder, "installed");
        foreach ((string name, byte[] content) in Read(Path.Combine(s_folder, "first", "Sample.Packed.1.2.0.nupkg")))
        {
            if (!name.StartsWith("melody/app/", StringComparison.Ordinal)) continue;
            string path = Path.Combine(folder, name["melody/app/".Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content, TestContext.CancellationToken);
        }

        using var dotnet = new PrivateDotNet();
        string[] framework = [.. ReadFrameworkList().Where(static name => name != Shim).Select(static name => Path.Combine(s_system, name))];
        foreach (string version in new[] { OldFramework, "1.0.0", "2.3.0-g89abcdef" })
        {
            string added = dotnet.AddFramework(Framework, version, framework);
            Assert.AreEqual($"{version}, Microsoft.AspNetCore.Server.Kestrel.Core", await RunAsync());
            Directory.Delete(added, recursive: true);
        }

        // A machine has two while a generation from the PC runs. .NET takes the highest hash, which means nothing, so System has to say which one it runs with itself.
        dotnet.AddFramework(Framework, OldFramework, framework);
        dotnet.AddFramework(Framework, NewFramework, framework);
        Assert.AreEqual($"{NewFramework}, Microsoft.AspNetCore.Server.Kestrel.Core", await RunAsync());
        Assert.AreEqual($"{OldFramework}, Microsoft.AspNetCore.Server.Kestrel.Core", await RunAsync("--fx-version", OldFramework));

        async Task<string> RunAsync(params string[] options)
        {
            using Process process = MelodyPackages.CreateDotnet(folder, ["exec", .. options, Path.Combine(folder, "Test.Package.dll"), "where"]);
            process.StartInfo.FileName = dotnet.Program;
            process.StartInfo.Environment["DOTNET_ROOT"] = dotnet.Folder;
            return (await MelodyPackages.RunAsync(process, expectedExitCode: 0, TestContext.CancellationToken)).Trim();
        }
    }

    [TestMethod]
    public void FrameworkList_IsWhatAMachineHas()
    {
        // As MelodySharedFrameworkPacker of the builder does it.
        IEnumerable<string> assemblies = Directory.EnumerateFiles(s_system, "*.dll").Select(static path => Path.GetFileName(path)).Where(static name => name != "XenoAtom.Melody.System.dll");
        // The image has this one in /lib. Only a build on Linux compiles it, so it is not always in the output.
        IEnumerable<string> native = Directory.EnumerateFiles(s_system, "*.so", SearchOption.AllDirectories).Select(static path => Path.GetFileName(path)).Append(Shim).Distinct();
        Assert.AreSequenceEqual(assemblies.Concat(native).Order(StringComparer.Ordinal), ReadFrameworkList(), $"The shared framework {Framework} has changed. Write the same names into src/XenoAtom.Melody.Sdk/Sdk/Framework.txt: 'dotnet pack' of a service leaves them out.");
    }

    [TestMethod]
    [DataRow("sample.clock", "", "Clock.Service", "Sample.Clock")]
    [DataRow("sample.time-zone", null, "Clock", "Sample.Time-Zone")]
    [DataRow("xenoatom.clock", "", "XenoAtom.Clock", "XenoAtom.Clock")]
    [DataRow("xenoatom.clock", "XENOATOM.Clock", "Clock", "XENOATOM.Clock")]
    public void PackageId_IsTheServiceId(string service, string? packageId, string assembly, string expected) => Assert.AreEqual(expected, ServicePackage.GetId(service, packageId, assembly));

    [TestMethod]
    [DataRow("1.2", "1.2.0")]
    [DataRow("1", "1.0.0")]
    [DataRow("1.2.0.0", "1.2.0")]
    [DataRow("1.02.0-beta.1", "1.2.0-beta.1")]
    [DataRow("1.2.0.0+abc", "1.2.0+abc")]
    public void VersionThatNuGetChanges_IsAnError(string version, string normal)
    {
        ManifestException exception = Assert.ThrowsExactly<ManifestException>(() => ServicePackage.CheckVersion(version, version));
        Assert.AreEqual("MEL202", exception.Code);
        Assert.Contains($"Write <Version>{normal}</Version> in the project.", exception.Message);
        ServicePackage.CheckVersion(normal, normal);
    }

    [TestMethod]
    [DataRow("1.2.3.4.5")]
    [DataRow("1.x")]
    public void TextThatIsNotAVersion_IsAnError(string version) => Assert.AreEqual("MEL202", Assert.ThrowsExactly<ManifestException>(() => ServicePackage.CheckVersion(version, version)).Code);

    [TestMethod]
    [DataRow("../a.txt", "outside of the folder of the program")]
    [DataRow("C:\\a.txt", "outside of the folder of the program")]
    [DataRow("/a.txt", "outside of the folder of the program")]
    [DataRow("readme.md", "would both be 'readme.md'")]
    [DataRow("other.txt", "The program has no 'App.dll'.")]
    public void FileThatAPackageCannotHave_IsAnError(string path, string message)
    {
        string manifest = Path.Combine(s_folder, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(manifest, """{"format":1,"id":"sample.app","version":"1.0.0","entry":"App.dll","start":"boot"}""");
        string folder = Path.Combine(s_folder, "never");
        ManifestException exception = Assert.ThrowsExactly<ManifestException>(() => ServicePackage.Write(manifest, [("README.md", "a"), (path, "b")], [], folder));
        Assert.AreEqual("MEL203", exception.Code);
        Assert.Contains(message, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cannot be called 'App.dll'", Assert.ThrowsExactly<ManifestException>(() => ServicePackage.Write(manifest, [], ["app.dll"], folder)).Message);
        Assert.IsFalse(Directory.Exists(folder));
    }

    private Task<string> PackAsync(int expectedExitCode, string output, params string[] arguments) => MelodyPackages.RunAsync(
        MelodyPackages.CreateDotnet(Path.GetDirectoryName(s_project)!, ["pack", s_project, "--no-build", "--output", Path.Combine(s_folder, output), .. s_quiet, .. arguments]), expectedExitCode, TestContext.CancellationToken);

    private static string[] ReadFrameworkList() => File.ReadAllLines(Path.Combine(GetMetadata("MelodySdkDirectory"), "Framework.txt"));

    private static Dictionary<string, byte[]> Read(string package)
    {
        using ZipArchive archive = ZipFile.OpenRead(package);
        return archive.Entries.ToDictionary(static entry => entry.FullName, static entry =>
        {
            using Stream stream = entry.Open();
            using var content = new MemoryStream();
            stream.CopyTo(content);
            return content.ToArray();
        }, StringComparer.Ordinal);
    }

    /// <summary>Writes a service with all that a package can have: two versions of a contract, ASP.NET Core, a library of its own, a native one, and files with unusual names.</summary>
    private static string WriteProject(MelodyPackages packages)
    {
        const string native = "XenoAtom.Melody.TestNative";
        using (ZipArchive package = ZipFile.Open(Path.Combine(packages.Folder, "feed", $"{native}.1.0.0.nupkg"), ZipArchiveMode.Create))
        {
            Add($"{native}.nuspec", $"""<package><metadata><id>{native}</id><version>1.0.0</version><authors>Test</authors><description>Test</description></metadata></package>""");
            Add("lib/net11.0/_._", "");
            Add(Native, "native code");
            Add($"runtimes/linux-musl-x64/native/{Shim}", "The machine has it, so it is left out.");

            void Add(string name, string content)
            {
                using var writer = new StreamWriter(package.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        string folder = Path.Combine(packages.Folder, "Package"), project = Path.Combine(folder, "Test.Package.csproj");
        Write("Test.Package.csproj", $"""
            <Project Sdk="XenoAtom.Melody.Sdk/{packages.Version}">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>MelodyService</OutputType>
                <Version>1.2.0</Version>
                <PackageReadmeFile>readme.md</PackageReadmeFile>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <NoWarn>$(NoWarn);CS1591</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <PackageReference Include="XenoAtom.Melody.Contracts" Version="$(MelodyPackageVersion)" />
                <PackageReference Include="XenoAtom.Interop.sqlite" Version="{GetMetadata("SqliteVersion")}" />
                <PackageReference Include="{native}" Version="1.0.0" />
                <None Update="readme.md" Pack="true" PackagePath="/" />
                <Content Include="*.txt;.settings/LICENSE" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Project>
            """);
        Write("readme.md", "A service");
        Write("%41 b+c.txt", "A name that MSBuild and NuGet could change");
        Write(".settings/LICENSE", "A name that NuGet leaves out without a word");
        Write("Program.cs", """
            using XenoAtom.Melody.Contracts;

            if (args is ["where"])
            {
                string framework = Path.GetFileName(Path.GetDirectoryName(typeof(MelodyHost).Assembly.Location))!;
                Console.WriteLine($"{framework}, {System.Reflection.Assembly.Load("Microsoft.AspNetCore.Server.Kestrel.Core").GetName().Name}");
                return 0;
            }
            return await MelodyHost.RunAsync<PackedService>(args);

            [MelodyContract("sample.packed", 1)]
            public interface IPacked
            {
                [Idempotent]
                Task<bool> IsOnlineAsync(CancellationToken cancellationToken = default);
            }

            [MelodyContract("sample.packed", 2)]
            public interface IPacked2
            {
                [Idempotent]
                Task<int> CountAsync(CancellationToken cancellationToken = default);
            }

            [MelodyService("sample.packed")]
            internal sealed class PackedService(INetwork network) : IPacked, IPacked2
            {
                public async Task<bool> IsOnlineAsync(CancellationToken cancellationToken) => (await network.GetStateAsync(cancellationToken)).IsOnline;

                public Task<int> CountAsync(CancellationToken cancellationToken) => Task.FromResult(1);
            }
            """);
        return project;

        void Write(string name, string content)
        {
            string path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }

    private static string GetMetadata(string name) => typeof(ServicePackageTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == name).Value!;
}
