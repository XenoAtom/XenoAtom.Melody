// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Build;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>Runs the SDK's real targets without rebuilding the service or its dependencies.</summary>
[TestClass]
public sealed class ManifestBuildTests
{
    [TestMethod]
    public void Service_KeepsTheConcurrentGarbageCollector()
    {
        string manifest = typeof(ManifestBuildTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static attribute => attribute.Key == "ClockManifest").Value!;
        JsonNode settings = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(manifest)!, "Clock.Service.runtimeconfig.json")))!["runtimeOptions"]!["configProperties"]!;
        Assert.IsFalse((bool)settings["System.Runtime.TieredPGO"]!, "The other settings of the SDK are there.");

        // .NET turns it on when nothing is set. Without it, a full collection stops the service.
        Assert.IsTrue((bool?)settings["System.GC.Concurrent"] ?? true);
    }

    [TestMethod]
    public async Task VersionChange_UpdatesTheManifestWithoutRecompiling()
    {
        string folder = Directory.CreateTempSubdirectory("melody-manifest-build-").FullName;
        try
        {
            string assembly = Path.Combine(folder, "Service.dll");
            string[] references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            CSharpCompilation compilation = CSharpCompilation.Create("Service",
                [CSharpSyntaxTree.ParseText("""[XenoAtom.Melody.Services.MelodyService("test.build")] class Service { }""")],
                references.Select(static path => MetadataReference.CreateFromFile(path)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using (FileStream output = File.Create(assembly))
            {
                var result = compilation.Emit(output);
                Assert.IsTrue(result.Success, string.Join("\n", result.Diagnostics));
            }

            string sdk = typeof(ManifestBuildTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static attribute => attribute.Key == "MelodySdkDirectory").Value!;
            string intermediate = Directory.CreateDirectory(Path.Combine(folder, "obj")).FullName + Path.DirectorySeparatorChar;
            string project = Path.Combine(folder, "Service.proj");
            new XDocument(new XElement("Project",
                new XElement("Import", new XAttribute("Project", Path.Combine(sdk, "Sdk.props"))),
                new XElement("PropertyGroup",
                    new XElement("TargetFramework", "net11.0"),
                    new XElement("OutputType", "MelodyService"),
                    new XElement("IntermediateOutputPath", intermediate),
                    new XElement("AppendTargetFrameworkToOutputPath", "false"),
                    new XElement("MelodySdkAssembly", typeof(ManifestReader).Assembly.Location)),
                new XElement("Import", new XAttribute("Project", Path.Combine(sdk, "Sdk.targets"))),
                new XElement("ItemGroup",
                    new XElement("IntermediateAssembly", new XAttribute("Remove", "@(IntermediateAssembly)")),
                    new XElement("IntermediateAssembly", new XAttribute("Include", assembly)))))
                .Save(project);

            string manifest = Path.Combine(intermediate, ServiceManifest.FileName);
            await BuildAsync("1.2.3");
            Assert.AreEqual("1.2.3", ServiceManifest.Parse(File.ReadAllBytes(manifest)).Version);
            DateTime written = File.GetLastWriteTimeUtc(manifest);
            await BuildAsync("1.2.3");
            Assert.AreEqual(written, File.GetLastWriteTimeUtc(manifest), "An unchanged build should not rewrite the manifest.");
            await BuildAsync("2.0.0");
            Assert.AreEqual("2.0.0", ServiceManifest.Parse(File.ReadAllBytes(manifest)).Version);

            async Task BuildAsync(string version)
            {
                var start = new ProcessStartInfo("dotnet", ["msbuild", project, "-target:WriteServiceManifest", "-nodeReuse:false", "-verbosity:minimal", $"-property:Version={version}"])
                {
                    WorkingDirectory = folder,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                using var process = Process.Start(start)!;
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                    throw;
                }
                Assert.AreEqual(0, process.ExitCode, await stdout + await stderr);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
