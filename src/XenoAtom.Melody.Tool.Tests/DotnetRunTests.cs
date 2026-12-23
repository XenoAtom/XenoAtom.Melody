// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The targets of the SDK for <c>dotnet run</c>, with the real SDK of .NET, the sample of the repository and the command that was built.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and the folder of the user is an environment variable.
public sealed class DotnetRunTests
{
    public required TestContext TestContext { get; init; }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task DotnetRun_DeploysTheService_AndShowsItsMessages()
    {
        if (OperatingSystem.IsMacOS()) Assert.Inconclusive("The command runs in a process of its own and needs a server for TLS 1.3, which .NET does not have on macOS.");
        await using ToolHome home = await ToolHome.StartAsync();
        // One that is off. With two that run, `dotnet run` would ask which one to use.
        new DeviceStore().Save(home.Machine.Known with { Name = "off", Vm = new VirtualMachine { ProcessId = int.MaxValue, Started = default, Folder = home.Machine.Folder } });

        var lines = new ConcurrentQueue<string>();
        using Process process = CreateDotnet(home.Machine.Folder, ["run", "--no-build", "--project", GetService(), "-c", typeof(DotnetRunTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration]);
        TerminalKey.Prepare(process.StartInfo);
        process.OutputDataReceived += OnLine;
        process.ErrorDataReceived += OnLine;
        process.Start();
        try
        {
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await WaitAsync(() => home.Deploy.Requests.Count > 0);
            DeploymentRequest request = home.Deploy.Requests.Single();
            Assert.Contains("Clock.Service.dll", request.Files.Select(static file => file.Path));
            Assert.Contains("service.json", request.Files.Select(static file => file.Path));
            home.Log.Add("sample.clock", "It ticks.");
            await WaitAsync(() => lines.Any(static line => line.EndsWith("sample.clock  It ticks.", StringComparison.Ordinal)));

            // Nothing stays behind, neither of the command nor in the machine.
            home.Deploy.Watch = static cancellationToken => WatchSlowRemovalAsync(cancellationToken);
            TerminalKey.PressCtrlC(process);
            await process.WaitForExitAsync(TestContext.CancellationToken);
            Assert.AreEqual("sample.clock", home.Deploy.Removed.Single());
            Assert.AreEqual(0, process.ExitCode);
            Assert.AreEqual("The installed version of sample.clock is back.", lines.Last());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            Console.WriteLine(string.Join('\n', lines));
        }

        static async IAsyncEnumerable<DeploymentState> WatchSlowRemovalAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return FakeDeploy.Create(DeploymentResult.Running, "stopping");
            await Task.Delay(1000, cancellationToken);
            yield return FakeDeploy.Create(DeploymentResult.Done, "done");
        }

        void OnLine(object sender, DataReceivedEventArgs line)
        {
            if (line.Data is not null) lines.Enqueue(line.Data);
        }

        async Task WaitAsync(Func<bool> condition)
        {
            while (!condition())
            {
                Assert.IsFalse(process.HasExited, "dotnet run has ended.");
                await Task.Delay(50, TestContext.CancellationToken);
            }
        }
    }

    /// <summary><c>dotnet run</c> also evaluates the items of a project whose condition is false, which a build does not.</summary>
    [TestMethod]
    [DataRow("MelodyService")]
    [DataRow("MelodyApp")]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task AProjectWithAShortName_FindsTheMachines(string type)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string folder = Directory.CreateTempSubdirectory("melody-short-").FullName;
        try
        {
            string sdk = Path.Combine(MelodyToolTests.GetSourceFolder(), "XenoAtom.Melody.Sdk", "Sdk"), project = Path.Combine(folder, "Hello.csproj");
            File.WriteAllText(project, $"""
                <Project>
                  <Import Project="{sdk}/Sdk.props" />
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <OutputType>{type}</OutputType>
                  </PropertyGroup>
                  <Import Project="{sdk}/Sdk.targets" />
                </Project>
                """);
            using Process process = CreateDotnet(folder, ["run", "--project", project, "--list-devices", "-c", typeof(DotnetRunTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration]);
            process.Start();
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken), error = process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
            await process.WaitForExitAsync(TestContext.CancellationToken);
            Assert.AreEqual(0, process.ExitCode, $"{await output}\n{await error}");
            Assert.Contains(home.Machine.Known.Name, await output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>MSBuild gives both streams of a command as one. What the command tells a person is no machine.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task TheMachines_AreNotTakenFromTheErrorStream(bool hasMachine)
    {
        string folder = Directory.CreateTempSubdirectory("melody run-").FullName; // With a space.
        try
        {
            // A machine tells its version itself, so this can be any text.
            const string Machine = "test-vm|VM|Online|Melody 1'0;$(Version) at 127.0.0.1:7700";
            File.WriteAllLines(Path.Combine(folder, "error.txt"), ["It isn't a machine; it's $(Nothing).", "a|b"]);
            File.WriteAllLines(Path.Combine(folder, "output.txt"), hasMachine ? [Machine] : []);
            string tool = Path.Combine(folder, OperatingSystem.IsWindows() ? "melody.cmd" : "melody");
            File.WriteAllText(tool, OperatingSystem.IsWindows() ? "@type \"%~dp0error.txt\" 1>&2\r\n@type \"%~dp0output.txt\"\r\n@exit /b 0\r\n" : "#!/bin/sh\ncat \"$(dirname \"$0\")/error.txt\" >&2\ncat \"$(dirname \"$0\")/output.txt\"\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using Process process = CreateDotnet(folder, ["msbuild", GetService(), "-target:ComputeAvailableDevices", "-getItem:Devices", "-nodeReuse:false", $"-property:MelodyTool={tool}"]);
            process.Start();
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken), error = process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
            await process.WaitForExitAsync(TestContext.CancellationToken);
            string text = $"{await output}\n{await error}";
            Console.WriteLine(text);
            if (hasMachine)
            {
                JsonElement device = JsonElement.Parse(await output).GetProperty("Items").GetProperty("Devices").EnumerateArray().Single();
                string[] parts = Machine.Split('|');
                Assert.AreSequenceEqual(parts, ((string[])["Identity", "Type", "Status", "Description"]).Select(name => device.GetProperty(name).GetString()));
            }
            else
            {
                Assert.AreNotEqual(0, process.ExitCode);
                Assert.Contains("This PC knows no machine with Melody.", text);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string GetService() => Path.GetFullPath(Path.Combine(MelodyToolTests.GetSourceFolder(), "..", "samples", "Clock", "Clock.Service", "Clock.Service.csproj"));

    internal static Process CreateDotnet(string folder, string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = folder, // Without a global.json.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove("MSBUILDENSURESTDOUTFORTASKPROCESSES"); // `dotnet test` sets it, and then a node of MSBuild keeps the pipes open.
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0"; // It would be a child of the command, and end with it, in the middle of the builds of others: they fail then without a word.
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        return new Process { StartInfo = start };
    }
}
