// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>How <c>melody deploy --system</c> calls the builder, with a small program in its place.</summary>
[TestClass]
public sealed class SystemBuildTests
{
    private readonly FakeSources _sources = new(CreateProgram("first"));

    public required TestContext TestContext { get; init; }

    [TestCleanup]
    public void Cleanup() => _sources.Dispose();

    /// <summary>On Windows, a program that runs locks its files. The builder runs as long as its machine, and that is the one to deploy to.</summary>
    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task System_IsBuilt_WhileTheBuilderRunsAMachine()
    {
        using Process dev = DotnetRunTests.CreateDotnet(_sources.Root, ["run", "--project", _sources.Builder, "-c", "Release", "--no-launch-profile", "--", "dev"]);
        dev.Start();
        try
        {
            Assert.AreEqual("first: dev", await dev.StandardOutput.ReadLineAsync(TestContext.CancellationToken));
            _sources.WriteProgram(CreateProgram("second"));

            await using PairedMachine machine = await PairedMachine.StartAsync();
            var lines = new List<string>();
            string output = await SystemBuild.RunAsync(Path.Combine(_sources.Root, "src"), machine.Device, line => { lock (lines) lines.Add(line); }, TestContext.CancellationToken);
            Assert.AreEqual(Path.Combine(_sources.Root, "out", "deploy"), output);
            Assert.AreSequenceEqual([$"second: generation --out {output} --arch {SystemImageInfo.CurrentArchitecture}"], lines);
            Assert.IsFalse(dev.HasExited);
        }
        finally
        {
            dev.StandardInput.Close();
            await dev.WaitForExitAsync(CancellationToken.None);
        }
    }

    /// <summary>A Mac with Apple Silicon can have a real machine with an x64 processor, and its builder makes a System for the Mac unless somebody says it.</summary>
    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task System_IsBuilt_ForTheProcessorOfTheMachine()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        machine.Architecture = SystemImageInfo.CurrentArchitecture == "x64" ? "arm64" : "x64";
        await machine.RestartAsync();
        var lines = new List<string>();
        string output = await SystemBuild.RunAsync(_sources.Root, machine.Device, line => { lock (lines) lines.Add(line); }, TestContext.CancellationToken);
        Assert.AreSequenceEqual([$"first: generation --out {output} --arch {machine.Architecture}"], lines);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task ErrorOfTheBuild_IsTold()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        _sources.WriteProgram("#warning Not this one\nint number = \"text\";\nreturn number + missing;\n");
        var told = new List<string>();
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => SystemBuild.RunAsync(_sources.Root, machine.Device, line => { lock (told) told.Add(line); }, TestContext.CancellationToken));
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
        await using PairedMachine machine = await PairedMachine.StartAsync();
        _sources.WriteProgram("Console.WriteLine(\"Builds.\");\nConsole.Error.WriteLine(\"The image has a mistake.\");\nreturn 1;\n");
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => SystemBuild.RunAsync(_sources.Root, machine.Device, static _ => { }, TestContext.CancellationToken));
        Assert.Contains("The image has a mistake.", exception.Message);
    }

    /// <summary>With <c>dev</c>, the program waits like the builder does for its machine.</summary>
    private static string CreateProgram(string version) => $$"""
        Console.WriteLine($"{{version}}: {string.Join(' ', args)}{Environment.GetEnvironmentVariable("PROFILE")}");
        if (args[0] == "dev") Console.ReadLine();
        """;
}
