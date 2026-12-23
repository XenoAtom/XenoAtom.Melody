// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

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
        await using ToolHome home = await ToolHome.StartAsync();
        // One that is off. With two that run, `dotnet run` would ask which one to use.
        new DeviceStore().Save(home.Machine.Known with { Name = "off", Vm = new VirtualMachine { ProcessId = int.MaxValue, Started = default, Folder = home.Machine.Folder } });

        var start = new ProcessStartInfo("dotnet", ["run", "--no-build", "--project", Path.Combine(MelodyToolTests.GetSourceFolder(), "..", "samples", "Clock", "Clock.Service"), "-c", typeof(DotnetRunTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration])
        {
            WorkingDirectory = home.Machine.Folder, // Without a global.json.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove("MSBUILDENSURESTDOUTFORTASKPROCESSES"); // `dotnet test` sets it, and then a node of MSBuild keeps the pipes open.
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        var lines = new ConcurrentQueue<string>();
        using var process = new Process { StartInfo = start };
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
            home.Log.Add("test.sample", "It ticks."); // The name that the fake gives to everything that it deploys.
            await WaitAsync(() => lines.Any(static line => line.EndsWith("test.sample  It ticks.", StringComparison.Ordinal)));
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            Console.WriteLine(string.Join('\n', lines));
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
}
