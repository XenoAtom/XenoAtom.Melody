// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>How <c>melody deploy --system</c> calls the builder, with a small program in its place.</summary>
[TestClass]
public sealed class SystemBuildTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-build-").FullName;

    public required TestContext TestContext { get; init; }

    private string Builder => Path.Combine(_root, "src", "XenoAtom.Melody.Builder");

    [TestInitialize]
    public void Initialize()
    {
        Directory.CreateDirectory(Path.Combine(Builder, "Properties"));
        File.WriteAllText(Path.Combine(_root, "substrate.lock.json"), "{}");
        File.WriteAllText(Path.Combine(Builder, "Properties", "launchSettings.json"), """{ "profiles": { "Dev": { "commandName": "Project", "commandLineArgs": "dev", "environmentVariables": { "PROFILE": "used" } } } }""");
        File.WriteAllText(Path.Combine(Builder, "XenoAtom.Melody.Builder.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        WriteProgram("first");
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    /// <summary>On Windows, a program that runs locks its files. The builder runs as long as its machine, and that is the one to deploy to.</summary>
    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task System_IsBuilt_WhileTheBuilderRunsAMachine()
    {
        using Process dev = DotnetRunTests.CreateDotnet(_root, ["run", "--project", Builder, "-c", "Release", "--no-launch-profile", "--", "dev"]);
        dev.Start();
        try
        {
            Assert.AreEqual("first: dev", await dev.StandardOutput.ReadLineAsync(TestContext.CancellationToken));
            WriteProgram("second");

            var lines = new List<string>();
            string output = await SystemBuild.RunAsync(Path.Combine(_root, "src"), line => { lock (lines) lines.Add(line); }, TestContext.CancellationToken);
            Assert.AreEqual(Path.Combine(_root, "out", "deploy"), output);
            Assert.AreSequenceEqual([$"second: generation --out {output}"], lines);
            Assert.IsFalse(dev.HasExited);
        }
        finally
        {
            dev.StandardInput.Close();
            await dev.WaitForExitAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task ErrorOfTheBuild_IsTold()
    {
        File.WriteAllText(Path.Combine(Builder, "Program.cs"), "#warning Not this one\nint number = \"text\";\nreturn number + missing;\n");
        var told = new List<string>();
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => SystemBuild.RunAsync(_root, line => { lock (told) told.Add(line); }, TestContext.CancellationToken));
        Assert.IsFalse(told.Any(static line => line.Contains("error CS")), "The person at the PC would read each error twice.");
        string[] lines = exception.Message.Split('\n');
        Assert.HasCount(3, lines, exception.Message);
        Assert.AreEqual("System was not built. The machine runs as before.", lines[0]);
        Assert.Contains("Program.cs(2,14): error CS0029", exception.Message);
        Assert.Contains("Program.cs(3,17): error CS0103", exception.Message);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task ErrorOfTheBuilder_IsTold()
    {
        File.WriteAllText(Path.Combine(Builder, "Program.cs"), "Console.WriteLine(\"Builds.\");\nConsole.Error.WriteLine(\"The image has a mistake.\");\nreturn 1;\n");
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => SystemBuild.RunAsync(_root, static _ => { }, TestContext.CancellationToken));
        Assert.Contains("The image has a mistake.", exception.Message);
    }

    /// <summary>With <c>dev</c>, the program waits like the builder does for its machine.</summary>
    private void WriteProgram(string version) => File.WriteAllText(Path.Combine(Builder, "Program.cs"), $$"""
        Console.WriteLine($"{{version}}: {string.Join(' ', args)}{Environment.GetEnvironmentVariable("PROFILE")}");
        if (args[0] == "dev") Console.ReadLine();
        """);
}
