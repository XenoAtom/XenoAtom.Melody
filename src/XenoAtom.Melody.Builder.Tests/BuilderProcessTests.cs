// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.IO;
using XenoAtom.Melody.Builder.Native;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>
/// The <c>dotnet</c> commands that build a part of an image.
/// </summary>
[TestClass]
public sealed class BuilderProcessTests
{
    // Much more than it takes, for a computer with other work.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string _root = Directory.CreateTempSubdirectory("melody-process-").FullName;

    [TestCleanup]
    public async Task DeleteFolder()
    {
        for (var attempt = 1; Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(100); // Windows gives the folder of a process back a moment after its end.
            }
        }
    }

    [TestMethod]
    public async Task RunProcess_NodesOfMSBuildDoNotGetTheOutput()
    {
        // With this variable, which "dotnet test" sets, a node that stays after the build keeps the output open, and the wait for the
        // command does not end. Whether a node stays depends on the other builds of the computer, so the test looks at the cause.
        var project = await WriteProjectAsync("""
            <WriteLinesToFile File="$(MSBuildProjectDirectory)/value.txt" Lines="value=$(MSBUILDENSURESTDOUTFORTASKPROCESSES)" />
            """);
        await RunMSBuildAsync(project, new() { ["MSBUILDENSURESTDOUTFORTASKPROCESSES"] = "1" }, CancellationToken.None);

        Assert.AreEqual("value=", (await File.ReadAllTextAsync(Path.Combine(_root, "value.txt"))).Trim());
    }

    [TestMethod]
    public async Task RunProcess_CancellationEndsTheCommandAndItsChild()
    {
        // The project runs in the build server that the command starts. It writes its number and then sleeps.
        var project = await WriteProjectAsync("""
            <WriteLinesToFile File="$(MSBuildProjectDirectory)/server.tmp" Lines="$([System.Diagnostics.Process]::GetCurrentProcess().Id)" />
            <Move SourceFiles="$(MSBuildProjectDirectory)/server.tmp" DestinationFiles="$(MSBuildProjectDirectory)/server.txt" />
            <Message Text="$([System.Threading.Thread]::Sleep(300000))" />
            """);
        using var cancellation = new CancellationTokenSource();
        var command = RunMSBuildAsync(project, new()
        {
            ["MSBUILDNODEHANDSHAKESALT"] = Guid.NewGuid().ToString("N"), // Not the server of another build.
            ["MSBUILDENABLEALLPROPERTYFUNCTIONS"] = "1",
        }, cancellation.Token);

        string? number = null;
        for (var clock = Stopwatch.StartNew(); number is null;)
        {
            try
            {
                number = await File.ReadAllTextAsync(Path.Combine(_root, "server.txt"));
            }
            catch (IOException) when (clock.Elapsed < Patience)
            {
                // Not there yet, or MSBuild still uses it.
                if (command.IsCompleted) await command;
                await Task.Delay(50);
            }
        }

        using var server = Process.GetProcessById(int.Parse(number, CultureInfo.InvariantCulture));
        try
        {
            await cancellation.CancelAsync();
            var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => command.WaitAsync(Patience));

            Assert.Contains(project, failure.Message);
            Assert.IsTrue(server.WaitForExit(TimeSpan.FromSeconds(10)), "The build server still runs.");
        }
        finally
        {
            server.Kill();
            server.WaitForExit(TimeSpan.FromSeconds(10));
        }
    }

    private async Task<string> WriteProjectAsync(string tasks)
    {
        var path = Path.Combine(_root, "test.proj");
        await File.WriteAllTextAsync(path, $"<Project><Target Name=\"Build\">{tasks}</Target></Project>");
        return path;
    }

    private static Task RunMSBuildAsync(string project, Dictionary<string, string> environment, CancellationToken cancellationToken)
        => NativeAotCrossBuilder.RunProcessAsync(NativeAotCrossBuilder.ResolveDotNetExecutable(), ["msbuild", project, "-nologo"], Path.GetTempPath(), environment, cancellationToken);
}
