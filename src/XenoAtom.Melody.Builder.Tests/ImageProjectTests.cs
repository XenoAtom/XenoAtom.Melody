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
        Write("library", isImage: false, references: ["missing"]);
        Write("base", services: ["one"], references: ["library"]);
        Write("left", services: ["two"], references: ["base"]);
        Write("right", services: ["one"], references: ["base"]);
        string product = Write("product", references: ["left", "right", "base"]);

        ImageProject[] images = await ImageProject.ReadAsync(product, artifactsDirectory: null, TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "base", "left", "right", "product" }, images.Select(static image => Path.GetFileNameWithoutExtension(image.Path)).ToArray());
        CollectionAssert.AreEqual(new[] { GetPath("one"), GetPath("two") }, ImageProject.GetServices(images));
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
    [Ignore("XenoAtom.Melody.Sdk/Sdk/Sdk.targets always looks in bin/. With an artifacts folder, a service is built with an old XenoAtom.Melody.Sdk, or not at all in a new checkout.")]
    public async Task Service_IsBuiltWithTheSdkOfTheSameBuild()
    {
        string src = Path.GetFullPath(Path.Combine(GetFolder(), ".."));
        string[] options = ["-nologo", .. NativeAotCrossBuilder.GetReleaseProperties(Path.Combine(_root, "artifacts"))];

        string written = await NativeAotCrossBuilder.RunDotNetAsync(["msbuild", Path.Combine(src, "XenoAtom.Melody.Sdk", "XenoAtom.Melody.Sdk.csproj"), "-getProperty:TargetPath", .. options], src, TestContext.CancellationToken);
        string used = await NativeAotCrossBuilder.RunDotNetAsync(["msbuild", Path.Combine(src, "XenoAtom.Melody.SampleNetworkService", "XenoAtom.Melody.SampleNetworkService.csproj"), "-getProperty:MelodySdkAssembly", .. options], src, TestContext.CancellationToken);

        Assert.AreEqual(written.Trim(), Path.GetFullPath(used.Trim()));
    }

    private static string GetFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private string GetPath(string name) => Path.Combine(_root, $"{name}.proj");

    private void WriteService(string name) => File.WriteAllText(GetPath(name), "<Project />");

    // Without the SDK of .NET, which only costs time here.
    private string Write(string name, bool isImage = true, string[]? services = null, string[]? references = null)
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
                {string.Concat((references ?? []).Select(static reference => $"<ProjectReference Include=\"{reference}.proj\" />"))}
              </ItemGroup>
            </Project>
            """);
        return GetPath(name);
    }
}
