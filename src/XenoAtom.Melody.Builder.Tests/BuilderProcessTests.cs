// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.IO;
using XenoAtom.Melody.Builder.Native;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>
/// The end of a <c>dotnet</c> command that builds a part of an image. MSBuild starts nodes, which are processes that stay for the next
/// build.
/// </summary>
[TestClass]
public sealed class BuilderProcessTests
{
    // Much more than it takes, for a computer with other work.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private const string Project = """
        <Project>
          <Target Name="Build">
            <WriteLinesToFile File="$(MSBuildProjectDirectory)/node.tmp" Lines="$([System.Diagnostics.Process]::GetCurrentProcess().Id)" />
            <Move SourceFiles="$(MSBuildProjectDirectory)/node.tmp" DestinationFiles="$(MSBuildProjectDirectory)/node.txt" />
            <Exec Command="$(Command)" Condition="'$(Command)' != ''" />
          </Target>
        </Project>
        """;

    [TestMethod]
    public Task RunProcess_EndsWhenANodeOfMSBuildStays() => WithProjectAsync(async (run, readNodeAsync) =>
    {
        await run("", CancellationToken.None).WaitAsync(Patience);

        using var node = await readNodeAsync();
        Assert.IsFalse(node.HasExited, "The test needs a node that stays.");
    });

    [TestMethod]
    public Task RunProcess_CancellationEndsTheCommandAndItsChildren() => WithProjectAsync(async (run, readNodeAsync) =>
    {
        using var cancellation = new CancellationTokenSource();
        var command = run(OperatingSystem.IsWindows() ? "ping -n 300 127.0.0.1" : "sleep 300", cancellation.Token);
        using var node = await readNodeAsync();

        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => command.WaitAsync(Patience));

        Assert.Contains("nodes.proj", failure.Message);
        Assert.IsTrue(node.WaitForExit(TimeSpan.FromSeconds(5)), "The node still runs.");
    });

    private static async Task WithProjectAsync(Func<Func<string, CancellationToken, Task>, Func<Task<Process>>, Task> action)
    {
        var root = Directory.CreateTempSubdirectory("melody-nodes-").FullName;
        var nodePath = Path.Combine(root, "node.txt");
        try
        {
            var projectPath = Path.Combine(root, "nodes.proj");
            await File.WriteAllTextAsync(projectPath, Project);
            var environment = new Dictionary<string, string>
            {
                ["MSBUILDENSURESTDOUTFORTASKPROCESSES"] = "1", // As "dotnet test" does.
                ["MSBUILDNODEHANDSHAKESALT"] = Guid.NewGuid().ToString("N"), // No node of another build fits, so a new one starts.
                ["MSBUILDNOINPROCNODE"] = "1",
                ["MSBUILDENABLEALLPROPERTYFUNCTIONS"] = "1",
            };
            await action(
                (command, token) => NativeAotCrossBuilder.RunProcessAsync(NativeAotCrossBuilder.ResolveDotNetExecutable(),
                    ["msbuild", projectPath, "-nologo", "-nodeReuse:true", $"-p:Command={command}"], root, environment, token),
                ReadNodeAsync);
        }
        finally
        {
            if (File.Exists(nodePath))
            {
                try
                {
                    using var node = await ReadNodeAsync();
                    node.Kill(entireProcessTree: true);
                    node.WaitForExit(TimeSpan.FromSeconds(10));
                }
                catch (ArgumentException)
                {
                    // It has ended.
                }
            }

            // Windows gives the folder of a process back a moment after its end.
            for (var attempt = 1; Directory.Exists(root); attempt++)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch (IOException) when (attempt < 50)
                {
                    await Task.Delay(100);
                }
            }
        }

        async Task<Process> ReadNodeAsync()
        {
            var clock = Stopwatch.StartNew();
            while (!File.Exists(nodePath) && clock.Elapsed < Patience) await Task.Delay(50);
            return Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(nodePath), CultureInfo.InvariantCulture));
        }
    }
}
