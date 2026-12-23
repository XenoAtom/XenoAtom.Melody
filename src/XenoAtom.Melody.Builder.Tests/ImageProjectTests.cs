// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Native;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>The image projects and their services, as MSBuild sees them.</summary>
[TestClass]
public sealed class ImageProjectTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-image-").FullName;

    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task Read_GivesTheBaseImageFirstAndEachProjectOnce()
    {
        WriteService("one");
        WriteService("two");
        WriteService("app");
        Write("library", isImage: false, references: ["missing"]);
        Write("base", services: ["one"], references: ["library"]);
        Write("left", services: ["two"], references: ["base"]);
        Write("right", services: ["one"], references: ["base"], apps: ["app"]);
        string product = Write("product", references: ["left", "right", "base"]);

        ImageProject[] images = await ImageProject.ReadAsync(product, artifactsDirectory: null, TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "base", "left", "right", "product" }, images.Select(static image => Path.GetFileNameWithoutExtension(image.Path)).ToArray());
        CollectionAssert.AreEqual(new[] { GetPath("one"), GetPath("two"), GetPath("app") }, ImageProject.GetServices(images));
        Assert.AreEqual(Path.Combine(_root, "Release", "base.dll"), images[0].AssemblyPath);
    }

    [TestMethod]
    public async Task Read_FindsTheAssemblyBelowTheArtifacts()
    {
        string image = Write("base");
        string artifacts = Path.Combine(_root, "artifacts");

        ImageProject[] images = await ImageProject.ReadAsync(image, artifacts, TestContext.CancellationToken);

        Assert.AreEqual(Path.Combine(artifacts, "Release", "base.dll"), images.Single().AssemblyPath);
    }

    [TestMethod]
    public async Task Read_RefusesWhatIsNoImage()
    {
        string library = Write("library", isImage: false);
        var exception = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ImageProject.ReadAsync(library, null, TestContext.CancellationToken));
        Assert.Contains("library.proj", exception.Message);
        Assert.Contains("<IsMelodyImage>true</IsMelodyImage>", exception.Message);

        // Its services would be missing in the product.
        WriteService("one");
        Write("base", isImage: false, services: ["one"]);
        string product = Write("product", references: ["base"]);
        exception = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ImageProject.ReadAsync(product, null, TestContext.CancellationToken));
        Assert.Contains("base.proj", exception.Message);
    }

    [TestMethod]
    public async Task Read_NamesWhatDoesNotExist()
    {
        string image = Write("base", services: ["one"]);
        var exception = await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => ImageProject.ReadAsync(image, null, TestContext.CancellationToken));
        Assert.Contains("one.proj", exception.Message);
        Assert.Contains("base.proj", exception.Message);

        exception = await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => ImageProject.ReadAsync(GetPath("other"), null, TestContext.CancellationToken));
        Assert.Contains("other.proj", exception.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Service_IsBuiltWithTheSdkOfTheSameBuild(bool hasArtifacts)
    {
        string[] options = NativeAotCrossBuilder.GetReleaseProperties(hasArtifacts ? Path.Combine(_root, "artifacts") : null);

        string written = await GetPropertyAsync(Path.Combine(Source, "XenoAtom.Melody.Sdk", "XenoAtom.Melody.Sdk.csproj"), "TargetPath", options);
        string used = await GetPropertyAsync(Path.Combine(Source, "XenoAtom.Melody.SampleNetworkService", "XenoAtom.Melody.SampleNetworkService.csproj"), "MelodySdkAssembly", options);

        Assert.AreEqual(written, Path.GetFullPath(used));
    }

    [TestMethod]
    public async Task ServiceWithItsOwnArtifacts_DoesNotLookThereForTheSdk()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project><PropertyGroup><ArtifactsPath>$(MSBuildThisFileDirectory)artifacts</ArtifactsPath></PropertyGroup></Project>");
        string sdk = Path.Combine(Source, "XenoAtom.Melody.Sdk", "Sdk");
        string project = Path.Combine(_root, "Own.Service.csproj");
        File.WriteAllText(project, $"""
            <Project>
              <Import Project="{sdk}/Sdk.props" />
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>MelodyService</OutputType>
              </PropertyGroup>
              <Import Project="{sdk}/Sdk.targets" />
            </Project>
            """);

        Assert.StartsWith(Path.Combine(_root, "artifacts"), await GetPropertyAsync(project, "TargetPath", "-p:Configuration=Release"));
        string used = await GetPropertyAsync(project, "MelodySdkAssembly", "-p:Configuration=Release");

        Assert.AreEqual(Path.Combine(Source, "XenoAtom.Melody.Sdk", "bin", "Release", "netstandard2.0", "XenoAtom.Melody.Sdk.dll"), Path.GetFullPath(used));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Contracts_AreBuiltWithTheJsonRpcOfTheSameBuild(bool hasArtifacts)
    {
        // A copy of the sources of XenoAtom.JsonRpc, as far as the evaluation needs it.
        string targets = Path.Combine(_root, "jsonrpc", "XenoAtom.JsonRpc", "buildTransitive", "XenoAtom.JsonRpc.targets");
        Directory.CreateDirectory(Path.GetDirectoryName(targets)!);
        File.WriteAllText(targets, "<Project />");
        string artifacts = Path.Combine(_root, "artifacts");

        string used = await GetPropertyAsync(Path.Combine(Source, "XenoAtom.Melody.Contracts", "XenoAtom.Melody.Contracts.csproj"), "JsonRpcBuildAssembly",
            [$"-p:XenoAtomJsonRpcPath={Path.Combine(_root, "jsonrpc")}/", .. NativeAotCrossBuilder.GetReleaseProperties(hasArtifacts ? artifacts : null)]);

        string folder = hasArtifacts ? Path.Combine(artifacts, "bin", "XenoAtom.JsonRpc.Build", "release") : Path.Combine(_root, "jsonrpc", "XenoAtom.JsonRpc.Build", "bin", "Release", "netstandard2.0");
        Assert.AreEqual(Path.Combine(folder, "XenoAtom.JsonRpc.Build.dll"), Path.GetFullPath(used));
    }

    private static string Source { get; } = Path.GetFullPath(Path.Combine(GetFolder(), ".."));

    private async Task<string> GetPropertyAsync(string project, string property, params string[] options) =>
        (await NativeAotCrossBuilder.RunDotNetAsync(["msbuild", project, $"-getProperty:{property}", "-nologo", .. options], Source, TestContext.CancellationToken)).Trim();

    private static string GetFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private string GetPath(string name) => Path.Combine(_root, $"{name}.proj");

    private void WriteService(string name) => File.WriteAllText(GetPath(name), "<Project />");

    // Without the SDK of .NET, which only costs time here.
    private string Write(string name, bool isImage = true, string[]? services = null, string[]? references = null, string[]? apps = null)
    {
        File.WriteAllText(GetPath(name), $"""
            <Project>
              <PropertyGroup>
                <IsMelodyImage>{(isImage ? "true" : "")}</IsMelodyImage>
                <ArtifactsPath Condition="'$(ArtifactsPath)' == ''">$(MSBuildProjectDirectory)</ArtifactsPath>
                <TargetPath>$([System.IO.Path]::Combine('$(ArtifactsPath)', '$(Configuration)', '{name}.dll'))</TargetPath>
              </PropertyGroup>
              <ItemGroup>
                {string.Concat((services ?? []).Select(static service => $"<MelodyService Include=\"./{service}.proj\" />"))}
                {string.Concat((apps ?? []).Select(static app => $"<MelodyApp Include=\"./{app}.proj\" />"))}
                {string.Concat((references ?? []).Select(static reference => $"<ProjectReference Include=\"{reference}.proj\" />"))}
              </ItemGroup>
            </Project>
            """);
        return GetPath(name);
    }
}
