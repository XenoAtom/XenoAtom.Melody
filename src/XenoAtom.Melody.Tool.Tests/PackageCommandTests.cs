// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The commands for packages, and where the PC finds a package. Nothing is downloaded: NuGet only knows a folder of the test.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and the folders of the user are environment variables.
public sealed class PackageCommandTests
{
    private const string CacheVariable = "NUGET_PACKAGES";

    private readonly string? _previousCache = Environment.GetEnvironmentVariable(CacheVariable);

    public required TestContext TestContext { get; init; }

    [TestCleanup]
    public void Cleanup() => Environment.SetEnvironmentVariable(CacheVariable, _previousCache);

    [TestMethod]
    public async Task Packages_AreShown()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, _) = await ToolHome.RunAsync(["packages"]);
        Assert.AreEqual(0, exitCode);
        Assert.StartsWith("No package is installed.", output);
        home.Update.Packages = [new("sample.clock", "1.2.0", "pc", ["listen:7000"], null), new("sample.old", "1.0.0", "nuget.org/Somebody", [], "It needs sample.gone 1.0, which nobody offers.")];
        (_, output, _) = await ToolHome.RunAsync(["packages"]);
        Assert.MatchesRegex(@"^PACKAGE +VERSION +FROM +ACCEPTED RIGHTS\nsample\.clock +1\.2\.0 +pc +listen:7000\nsample\.old +1\.0\.0 +nuget\.org/Somebody\nsample\.old does not run: It needs sample\.gone", output);
        (_, output, _) = await ToolHome.RunAsync(["packages", "--json"]);
        Assert.AreEqual("sample.clock", JsonElement.Parse(output)[0].GetProperty("id").GetString());
    }

    [TestMethod]
    public async Task AFile_IsInstalled_WithoutAQuestion_WhenItAsksForNothingSpecial()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = WritePackage(home.Machine.Folder, "Sample.Clock.1.2.0.nupkg");
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["install", file]);
        Assert.AreEqual(0, exitCode, error);
        Assert.AreEqual("Done: install sample.clock 1.2.0.", output);
        Assert.StartsWith("sample.clock 1.2.0, from pc, asks for these rights:\n", error);
        Assert.EndsWith("\n  checking\n  extracting 40 %", error);
        Assert.AreSequenceEqual([$"install {Hash(file)} []"], home.Update.Calls);

        home.Update.Watch = static (operation, _) => new[] { FakeUpdate.Create(operation, DeploymentResult.Undone, UpdateSteps.Done) with { Error = "It does not start. Look at its log." } }.ToAsyncEnumerable();
        (exitCode, output, _) = await ToolHome.RunAsync(["install", file]);
        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("Not done: install sample.clock 1.2.0. It does not start. Look at its log.", output);
        home.Update.Check = home.Update.Check with { Errors = ["PLAN001 Nobody offers sample.gone."] };
        (exitCode, _, error) = await ToolHome.RunAsync(["install", file]);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("PLAN001 Nobody offers sample.gone.", error);
        Assert.HasCount(2, home.Update.Calls);
    }

    [TestMethod]
    [DataRow("y", true)]
    [DataRow("YES", true)]
    [DataRow("", false)]
    [DataRow("n", false)]
    public async Task APerson_IsAskedForTheRights(string answer, bool isInstalled)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = WritePackage(home.Machine.Folder, "a.nupkg");
        home.Update.Check = home.Update.Check with { InstalledVersion = "1.1.0", Rights = [FakeUpdate.Network, FakeUpdate.Listen, FakeUpdate.Memory] };
        (int exitCode, _, string error) = await ToolHome.RunAsync(["install", file, "--accept", "memory:1024"], $"{answer}\n", isInteractive: true);
        Assert.Contains("sample.clock 1.2.0, from pc, in the place of 1.1.0, asks for these rights:", error);
        Assert.MatchesRegex(@"\nnetwork +Normal +Connects to other machines\nlisten:7000 +Sensitive +to accept +Other machines can connect to the port 7000\n", error);
        Assert.Contains("Do you accept listen:7000, and install it? [y/N] ", error, "The limit that was accepted includes the lower one.");
        Assert.AreEqual(isInstalled ? 0 : 1, exitCode);
        Assert.AreSequenceEqual(isInstalled ? [$"install {Hash(file)} [memory:1024 listen:7000]"] : [], home.Update.Calls);
        if (!isInstalled) Assert.EndsWith("Nothing was installed.", error);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AScript_GetsTheCommandThatAccepts(bool isJson)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = WritePackage(Directory.CreateDirectory(Path.Combine(home.Machine.Folder, "with space")).FullName, "a.nupkg");
        home.Update.Check = home.Update.Check with { Rights = [FakeUpdate.Network, FakeUpdate.Listen, FakeUpdate.Memory] };
        // With --json, a person at the terminal is not asked either.
        (int exitCode, _, string error) = await ToolHome.RunAsync(["install", file, "--device", "test-vm", .. isJson ? ["--json"] : (string[])[]], "y\n", isInteractive: isJson);
        Assert.AreEqual(1, exitCode);
        Assert.IsEmpty(home.Update.Calls);
        string nextStep = $"When you accept them, run: melody install \"{file}\" --accept listen:7000 --accept memory:512 --device test-vm", message = isJson ? JsonElement.Parse(error).GetProperty("error").GetString()! : error;
        Assert.Contains("  listen:7000 (Sensitive): Other machines can connect to the port 7000.\n  memory:512 (Sensitive): Uses up to 512 MiB of memory.\nNothing was installed.", message);
        if (isJson) Assert.AreEqual(nextStep, JsonElement.Parse(error).GetProperty("nextStep").GetString());
        else Assert.EndsWith(nextStep, error);

        (exitCode, string output, _) = await ToolHome.RunAsync(["install", file, "--accept", "listen:7000", "--accept", "memory:512", "--json"]);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual("Done", JsonElement.Parse(output).GetProperty("result").GetString());
        Assert.AreSequenceEqual([$"install {Hash(file)} [listen:7000 memory:512]"], home.Update.Calls);
    }

    [TestMethod]
    public async Task APackage_IsRemoved_AndTheChangeIsTakenBack()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        Assert.AreEqual(0, (await ToolHome.RunAsync(["remove", "sample.clock"])).ExitCode);
        Assert.AreEqual(0, (await ToolHome.RunAsync(["remove", "sample.clock", "--delete-state"])).ExitCode);
        Assert.AreEqual(0, (await ToolHome.RunAsync(["undo"])).ExitCode);
        Assert.AreSequenceEqual(["remove sample.clock", "remove sample.clock with its data", "undo"], home.Update.Calls);
        home.Update.Refusal = new JsonRpcException(JsonRpcErrorCodes.NotFound, "The package sample.clock is not installed.");
        (int exitCode, _, string error) = await ToolHome.RunAsync(["remove", "sample.clock"]);
        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("The package sample.clock is not installed.\n'melody packages --device test-vm' lists the installed packages.", error);
    }

    /// <summary>NuGet names the folders with lower case letters, and a version can be written in more than one way.</summary>
    [TestMethod]
    public async Task AnId_IsFoundInTheCacheOfNuGet()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string cache = Path.Combine(home.Machine.Folder, "cache");
        Environment.SetEnvironmentVariable(CacheVariable, cache);
        string Add(string version) => WritePackage(Directory.CreateDirectory(Path.Combine(cache, "sample.clock", version)).FullName, $"sample.clock.{version}.nupkg");
        string beta = Add("1.10.0-beta.1"), old = Add("1.2.0"), older = Add("1.1.0");
        Directory.CreateDirectory(Path.Combine(cache, "sample.clock", "2.0.0")); // NuGet has not finished it.
        foreach ((string package, string expected) in ((string, string)[])[("Sample.Clock", beta), ("Sample.Clock@1.2.0", old), ("sample.clock@1.1", older), ("Sample.Clock@1.10.0-BETA.1+abc", beta)])
        {
            home.Update.Calls.Clear();
            (int exitCode, _, string error) = await ToolHome.RunAsync(["install", package]);
            Assert.AreEqual(0, exitCode, error);
            Assert.AreEqual($"install {Hash(expected)} []", home.Update.Calls.Single(), package);
        }
    }

    [TestMethod]
    public async Task SomethingThatIsNoPackage_IsAnErrorThatTellsWhatToDo()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        Environment.SetEnvironmentVariable(CacheVariable, Path.Combine(home.Machine.Folder, "cache"));
        string text = Path.Combine(home.Machine.Folder, "text.txt"), empty = Directory.CreateDirectory(Path.Combine(home.Machine.Folder, "empty")).FullName;
        await File.WriteAllTextAsync(text, "a text", TestContext.CancellationToken);
        foreach ((string package, string message, string nextStep) in ((string, string, string)[])
        [
            ("Sample.Clock", "This PC has no version of the package Sample.Clock in ", "'melody install Sample.Clock@<version>'"),
            ("Sample.Clock@new", "'new' is not a version.", "Sample.Clock@1.2.0"),
            ("Sample.Clock@1.0.0@2", "There is no file or folder 'Sample.Clock@1.0.0@2'.", ".nupkg"),
            ("../../Sample", "There is no file or folder '../../Sample'.", ".nupkg"),
            ("Gone.1.0.0.nupkg", "There is no file or folder 'Gone.1.0.0.nupkg'.", ".nupkg"),
            (text, "is no package.", ".nupkg"),
            (empty, "has no project.", "not the one of its output"),
        ])
        {
            (int exitCode, _, string error) = await ToolHome.RunAsync(["install", package]);
            Assert.AreEqual(1, exitCode);
            Assert.Contains(message, error);
            Assert.Contains(nextStep, error);
        }
        Assert.IsEmpty(home.Update.Calls);
    }

    /// <summary>The whole way with the real <c>dotnet</c>: a project becomes a package, and NuGet gets the package from its source, which is a folder here.</summary>
    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task AProject_IsPacked_AndAnId_IsDownloaded()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string feed = Directory.CreateDirectory(Path.Combine(home.Machine.Folder, "feed")).FullName, project = Directory.CreateDirectory(Path.Combine(home.Machine.Folder, "Sample.Clock")).FullName;
        Environment.SetEnvironmentVariable(CacheVariable, Path.Combine(home.Machine.Folder, "cache"));
        // It is above the folders of the project and of the download, so NuGet asks nobody else.
        await File.WriteAllTextAsync(Path.Combine(home.Machine.Folder, "nuget.config"), """<configuration><packageSources><clear /><add key="feed" value="feed" /></packageSources></configuration>""", TestContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(project, "Sample.Clock.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Version>1.2.0</Version>
                <PackageType>MelodyService</PackageType>
                <PackageOutputPath>$(MSBuildProjectDirectory)/packages</PackageOutputPath>
              </PropertyGroup>
            </Project>
            """, TestContext.CancellationToken);

        (int exitCode, _, string error) = await ToolHome.RunAsync(["install", project], cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(0, exitCode, error);
        Assert.Contains($"  packing {project}\n", error);
        Assert.HasCount(1, home.Update.Calls);
        Assert.IsFalse(Directory.Exists(Path.Combine(project, "packages")), "The package is only for the machine.");

        await DotnetCommand.RunAsync(project, ["pack", "--no-build", "--output", feed, "-nologo"], static _ => { }, "failed", "", TestContext.CancellationToken);
        string package = Directory.GetFiles(feed).Single();
        (exitCode, _, error) = await ToolHome.RunAsync(["install", "Sample.Clock@1.2.0"], cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(0, exitCode, error);
        Assert.Contains("  downloading Sample.Clock 1.2.0", error);
        Assert.AreEqual($"install {Hash(package)} []", home.Update.Calls[^1]);
        (exitCode, _, error) = await ToolHome.RunAsync(["install", "Sample.Clock@1.2.1"], cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("  downloading Sample.Clock 1.2.1\nNuGet does not get the package Sample.Clock 1.2.1.\n", error);
        Assert.Contains("error NU1", error);

        await File.WriteAllTextAsync(Path.Combine(project, "Broken.cs"), "This is no C#.", TestContext.CancellationToken);
        (exitCode, _, error) = await ToolHome.RunAsync(["install", Path.Combine(project, "Sample.Clock.csproj")], cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("The project was not packed. Nothing was changed.\n", error);
        Assert.Contains("Broken.cs(1,", error);
        Assert.HasCount(2, home.Update.Calls);
        Assert.IsEmpty(Directory.GetDirectories(home.Machine.Folder, "package-*"), "Nothing temporary stays.");
    }

    private static string WritePackage(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, $"the package {path}");
        return path;
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
