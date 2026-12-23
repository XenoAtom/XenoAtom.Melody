// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>Prepares small programs and starts some of them, with a .NET that has a shared framework like the one of Melody.</summary>
[TestClass]
public sealed class ModuleFilesTests
{
    private const string Framework = "XenoAtom.Melody.App", FrameworkVersion = "0.1.0-g01234567", Program = "System.Console.Write(Shared.Text.Get());";
    private const string NetCoreConfig = """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"},"configProperties":{"System.GC.Concurrent":false}}}""";
    private const string WebConfig = """{"runtimeOptions":{"tfm":"net11.0","frameworks":[{"name":"Microsoft.NETCore.App","version":"11.0.0"},{"name":"Microsoft.AspNetCore.App","version":"11.0.0"}]}}""";

    private const string Deps = """
        {
          "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0", "signature": "" },
          "targets": {
            ".NETCoreApp,Version=v11.0": {
              "App/1.0.0": { "dependencies": { "Shared": "1.0.0" }, "runtime": { "App.dll": {} } },
              "Shared/1.0.0": { "runtime": { "lib/net11.0/Shared.dll": { "assemblyVersion": "1.0.0.0", "fileVersion": "1.0.0.0" } } }
            }
          },
          "libraries": { "App/1.0.0": { "type": "project", "serviceable": false, "sha512": "" }, "Shared/1.0.0": { "type": "package", "serviceable": true, "sha512": "" } }
        }
        """;

    private static string s_root = null!;
    private static byte[] s_shared = null!;
    private static ModuleFramework s_framework = null!;

    private string _folder = null!;

    /// <summary>A copy of the .NET that runs these tests, with one more shared framework.</summary>
    [ClassInitialize]
    public static void CreateDotNet(TestContext context)
    {
        s_root = Directory.CreateTempSubdirectory("melody-dotnet-").FullName;
        string runtime = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()), version = Path.GetFileName(runtime), installed = Path.GetFullPath("../../..", runtime);
        string host = Directory.EnumerateDirectories(Path.Combine(installed, "host", "fxr")).Single(folder => Path.GetFileName(folder) == version);
        foreach (string folder in new[] { runtime, Path.Combine(installed, "shared", ModuleFiles.AspNetCoreFramework, version), host }) Copy(folder, Path.Combine(s_root, Path.GetRelativePath(installed, folder)));
        string program = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        File.Copy(Path.Combine(installed, program), Path.Combine(s_root, program));

        s_shared = Compile("Shared", """namespace Shared; public static class Text { public static string Get() => "of the framework"; }""");
        s_framework = new ModuleFramework(Framework, FrameworkVersion, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Shared.dll"] = Convert.ToHexStringLower(SHA256.HashData(s_shared)) });
        string shared = Directory.CreateDirectory(Path.Combine(s_root, "shared", Framework, FrameworkVersion)).FullName;
        File.WriteAllBytes(Path.Combine(shared, "Shared.dll"), s_shared);
        File.WriteAllText(Path.Combine(shared, $"{Framework}.runtimeconfig.json"), $$$$"""{"runtimeOptions":{"tfm":"net11.0","rollForward":"LatestPatch","framework":{"name":"Microsoft.NETCore.App","version":"{{{{version}}}}"}}}""");
        File.WriteAllText(Path.Combine(shared, $"{Framework}.deps.json"), """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0", "signature": "" },
              "targets": { ".NETCoreApp,Version=v11.0": { "Shared/1.0.0": { "runtime": { "Shared.dll": { "assemblyVersion": "1.0.0.0", "fileVersion": "1.0.0.0" } } } } },
              "libraries": { "Shared/1.0.0": { "type": "package", "serviceable": true, "sha512": "" } }
            }
            """);

        static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.EnumerateFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }
    }

    [ClassCleanup]
    public static void DeleteDotNet() => Directory.Delete(s_root, recursive: true);

    [TestInitialize]
    public void Initialize()
    {
        _folder = Directory.CreateTempSubdirectory("melody-module-").FullName;
        Write("App.dll", Compile("App", Program, s_shared));
        Write("App.runtimeconfig.json", NetCoreConfig);
        Write("App.deps.json", Deps);
        Write("Shared.dll", s_shared);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task AssemblyOfTheFramework_IsLeftOut()
    {
        List<ModuleFile> files = Read();
        CollectionAssert.AreEqual(new[] { "App.deps.json", "App.dll", "App.runtimeconfig.json" }, files.Select(static file => file.Path).ToArray());
        Assert.DoesNotContain("Shared", GetText(files, "App.deps.json"));
        Assert.Contains("System.GC.Concurrent", GetText(files, "App.runtimeconfig.json"), "The settings of the program stay.");
        foreach (ModuleFile file in files) Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(file.Content)), file.ComputeSha256(), file.Path);
        Assert.AreEqual("of the framework", await RunAsync(files));
    }

    [TestMethod]
    public async Task ChangedAssemblyOfTheFramework_IsUsed()
    {
        Write("Shared.dll", Compile("Shared", """namespace Shared; public static class Text { public static string Get() => "changed"; }"""));
        InvalidDataException exception = Assert.ThrowsExactly<InvalidDataException>(() => Read());
        StringAssert.StartsWith(exception.Message, $"'Shared.dll' in '{_folder}' is not the one of the shared framework {Framework} {FrameworkVersion}");

        List<ModuleFile> files = Read(new ModuleReadOptions { ReplacesFramework = true });
        Assert.Contains(static file => file.Path == "Shared.dll", files);
        Assert.AreEqual("changed", await RunAsync(files));

        // Why the versions have to change: with those of the build, .NET takes the copy of the framework and says nothing.
        int index = files.FindIndex(static file => file.Path == "App.deps.json");
        files[index] = files[index] with { Content = Encoding.UTF8.GetBytes(GetText(files, "App.deps.json").Replace("65535.0.0.0", "1.0.0.0")) };
        Assert.AreEqual("of the framework", await RunAsync(files));
    }

    [TestMethod]
    public void OneFramework_IsNamedAsTheSdkDoes()
    {
        // System compares it with the manifest of an app before it starts the app.
        JsonNode options = JsonNode.Parse(GetText(Read(), "App.runtimeconfig.json"))!["runtimeOptions"]!;
        Assert.AreEqual(Framework, (string?)options["framework"]?["name"]);
        Assert.AreEqual(FrameworkVersion, (string?)options["framework"]?["version"]);
        Assert.IsNull(options["frameworks"]);
    }

    [TestMethod]
    public async Task AspNetCore_IsASecondFramework()
    {
        Write("App.dll", Compile("App", """System.Console.Write(Shared.Text.Get() + ", " + System.Reflection.Assembly.Load("Microsoft.AspNetCore.Server.Kestrel.Core").GetName().Name);""", s_shared));
        Assert.IsFalse(ModuleFiles.UsesAspNetCore(_folder, "App.dll"));
        Write("App.runtimeconfig.json", WebConfig);
        Assert.IsTrue(ModuleFiles.UsesAspNetCore(_folder, "App.dll"));
        // A program of a generation runs only with its own framework of Melody, but with each patch of .NET.
        Assert.AreEqual("of the framework, Microsoft.AspNetCore.Server.Kestrel.Core", await RunAsync(Read(new ModuleReadOptions { RollForward = "Disable" })));
    }

    [TestMethod]
    public void ChangedAssemblyThatNobodyWouldLoad_IsRefused()
    {
        Write("Shared.dll", [1, 2, 3]);
        Write("App.deps.json", """{"targets":{},"libraries":{}}""");
        InvalidDataException exception = Assert.ThrowsExactly<InvalidDataException>(() => Read(new ModuleReadOptions { ReplacesFramework = true }));
        Assert.AreEqual("The .deps.json does not name Shared.dll, so .NET would use the copy of the shared framework instead.", exception.Message);
    }

    [TestMethod]
    public void WhatTheMachineDoesNotNeed_IsLeftOut()
    {
        Write("App", "native program");
        Write("App.exe", "native program");
        Write("App.xml", "documentation");
        Write("App.pdb", "symbols");
        Write("Shared.pdb", "symbols");
        Write("settings.xml", "data");
        Write("de/App.resources.dll", "resources");
        string[] expected = ["App.deps.json", "App.dll", "App.runtimeconfig.json", "de/App.resources.dll", "settings.xml"];
        CollectionAssert.AreEqual(expected, Read().Select(static file => file.Path).ToArray());
        CollectionAssert.AreEqual(expected.Append("App.pdb").Order(StringComparer.Ordinal).ToArray(), Read(new ModuleReadOptions { IncludesSymbols = true }).Select(static file => file.Path).ToArray());
    }

    [TestMethod]
    public void LibraryWithOtherFiles_StaysWithoutItsAssembly()
    {
        Write("App.deps.json", Deps.Replace("""} } }""", """} }, "runtimeTargets": { "runtimes/linux-musl-x64/native/libshared.so": { "rid": "linux-musl-x64", "assetType": "native" } } }"""));
        string deps = GetText(Read(), "App.deps.json");
        Assert.DoesNotContain("Shared.dll", deps);
        Assert.Contains("libshared.so", deps);
        Assert.Contains("\"Shared\": \"1.0.0\"", deps, "The program still depends on it.");
    }

    [TestMethod]
    [DataRow("App.runtimeconfig.json", """{"runtimeOptions":{"tfm":"net11.0"}}""", "The .runtimeconfig.json names no framework. A self-contained program cannot run with the framework of Melody.")]
    [DataRow("App.runtimeconfig.json", """{"runtimeOptions":{"frameworks":[]}}""", "The .runtimeconfig.json names no framework.")]
    [DataRow("App.runtimeconfig.json", """{"runtimeOptions":{"framework":{"name":"Microsoft.WindowsDesktop.App","version":"11.0.0"}}}""", "The .runtimeconfig.json names the framework 'Microsoft.WindowsDesktop.App'.")]
    [DataRow("App.runtimeconfig.json", "[]", "The .runtimeconfig.json has no object 'runtimeOptions'.")]
    [DataRow("App.runtimeconfig.json", "{", "'App.runtimeconfig.json' in ")]
    [DataRow("App.deps.json", "[]", "The .deps.json is not an object.")]
    [DataRow("App.deps.json", "", " is not complete: 'App.deps.json' is empty.")]
    [DataRow("App.dll", null, " is not complete: 'App.dll' is missing.")]
    public void FolderThatCannotRun_IsRefusedWithTheReason(string file, string? content, string message)
    {
        if (content is null) File.Delete(Path.Combine(_folder, file));
        else Write(file, content);
        StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => Read()).Message, message);
    }

    [TestMethod]
    public void WrongEntry_IsRefused()
    {
        Assert.ThrowsExactly<ArgumentException>(() => ModuleFiles.Read(_folder, "App.exe", s_framework, new()));
        Assert.ThrowsExactly<ArgumentException>(() => ModuleFiles.Read(_folder, "../App.dll", s_framework, new()));
        Assert.ThrowsExactly<InvalidDataException>(() => ModuleFiles.Read(_folder, "Shared.dll", s_framework, new()));
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => ModuleFiles.Read(Path.Combine(_folder, "missing"), "App.dll", s_framework, new()));
    }

    private List<ModuleFile> Read(ModuleReadOptions? options = null) => ModuleFiles.Read(_folder, "App.dll", s_framework, options ?? new());

    private static string GetText(List<ModuleFile> files, string path) => Encoding.UTF8.GetString(files.Single(file => file.Path == path).Content);

    private void Write(string path, string content) => Write(path, Encoding.UTF8.GetBytes(content));

    private void Write(string path, byte[] content)
    {
        string file = Path.Combine(_folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
    }

    private async Task<string> RunAsync(List<ModuleFile> files)
    {
        string folder = Path.Combine(_folder, $"run-{Guid.NewGuid():N}");
        foreach (ModuleFile file in files)
        {
            string path = Path.Combine(folder, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Content);
        }
        var environment = new Dictionary<string, string> { ["DOTNET_ROOT"] = s_root };
        return (await NativeAotCrossBuilder.RunProcessAsync(Path.Combine(s_root, "dotnet"), [Path.Combine(folder, "App.dll")], folder, environment, CancellationToken.None)).Trim();
    }

    private static byte[] Compile(string name, string code, params byte[][] references)
    {
        IEnumerable<MetadataReference> system = Directory.EnumerateFiles(RuntimeEnvironment.GetRuntimeDirectory(), "System.*.dll").Where(static path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Console.dll" or "System.Private.CoreLib.dll")
            .Select(static path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText($"[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")]\n{(name == "App" ? $"static class Program {{ static void Main() {{ {code} }} }}" : code.Replace("namespace Shared;", "namespace Shared {") + "}")}")],
            [.. system, .. references.Select(static reference => MetadataReference.CreateFromImage(reference))], new CSharpCompilationOptions(name == "App" ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        Assert.AreEqual("", string.Join("\n", compilation.Emit(stream).Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        return stream.ToArray();
    }
}
