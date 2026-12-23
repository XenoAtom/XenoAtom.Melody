// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Sdk.Tests;
using XenoAtom.Melody.Tool.Tests;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The profilers of .NET on this PC look into a service or an app of the machine, through the command <c>melody</c>, and only when somebody wants it.
/// </summary>
[TestClass]
public sealed class ProfilerTests : VmTest
{
    private const string Deployed = "test.probe", OfTheImage = "melody.time", App = "melody.demo";

    [TestMethod]
    public async Task A_trace_is_taken_from_the_PC()
    {
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices });
        await vm.Device.WaitForStartAsync(cancellationToken: TestContext.CancellationToken);
        DeploymentState state = await vm.Device.DeployAsync(BuiltService.Copy("XenoAtom.Melody.ProbeService", "probe"), cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);

        // One that the PC has sent has its diagnostics already.
        int? process = await GetProcessAsync(vm, Deployed);
        await TraceAsync(Deployed);
        Assert.AreEqual(process, await GetProcessAsync(vm, Deployed));

        // An agent gets the functions. This is a call that changes nothing, so it does not claim the machine.
        await using (McpClient agent = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "dotnet",
            Arguments = ["exec", BuiltService.GetTool(), "mcp"],
            EnvironmentVariables = new Dictionary<string, string?> { [MelodyHome.Variable] = VmTestFolder.Current.Home, ["MELODY_DOTNET_TRACE"] = TraceTool.Path },
        }), cancellationToken: TestContext.CancellationToken))
        {
            CallToolResult result = await agent.CallToolAsync("service_trace", new Dictionary<string, object?> { ["service"] = Deployed, ["seconds"] = 2 }, cancellationToken: TestContext.CancellationToken);
            string text = ((TextContentBlock)result.Content[0]).Text;
            TestContext.WriteLine(text);
            Assert.AreNotEqual(true, result.IsError, text);
            JsonElement trace = JsonElement.Parse(text).GetProperty("data");
            Assert.IsGreaterThan(0, trace.GetProperty("functions").GetArrayLength());
            Assert.IsTrue(File.Exists(trace.GetProperty("file").GetString()));
        }

        // One of the image starts again for it, and only when somebody wants it.
        process = await GetProcessAsync(vm, OfTheImage);
        Assert.IsFalse(await vm.Device.HasDiagnosticsAsync(OfTheImage, TestContext.CancellationToken));
        InvalidOperationException refusal = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RunDotnetAsync(["exec", BuiltService.GetTool(), "diagnostics", OfTheImage, "--json"]));
        Assert.Contains("'--restart'", refusal.Message);
        Assert.AreEqual(process, await GetProcessAsync(vm, OfTheImage));
        await TraceAsync(OfTheImage, "--restart");
        Assert.AreNotEqual(process, await GetProcessAsync(vm, OfTheImage));
        Assert.IsTrue(await vm.Device.HasDiagnosticsAsync(OfTheImage, TestContext.CancellationToken));

        // Its next start is a normal one.
        ServiceChange change = await vm.Device.RestartServiceAsync(OfTheImage, TestContext.CancellationToken);
        Assert.IsNull(change.Error);
        Assert.IsFalse(await vm.Device.HasDiagnosticsAsync(OfTheImage, TestContext.CancellationToken));

        // An app is the same.
        await vm.Device.StartServiceAsync(App, TestContext.CancellationToken);
        await TraceAsync(App, "--restart");
        await WaitForFrontAsync(vm, App);
    }

    /// <summary>
    /// Each process of .NET has a socket for its diagnostics when nobody switches them off. The probe sees those of System and of all services with the network, and System itself tells about the others.
    /// </summary>
    [TestMethod]
    public async Task The_image_opens_nothing()
    {
        const string Failing = "test.failing", Granted = "test.granted", Name = "dotnet-diagnostic", None = "allowed: ";
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk });
        await vm.Device.WaitForStartAsync(cancellationToken: TestContext.CancellationToken);
        IServices services = vm.Open<IServices>();
        IGrantedProbe probe = vm.Open<IGrantedProbe>();
        string[] all = [.. (await services.ListAsync(TestContext.CancellationToken)).Select(static service => service.Id).Where(static id => id != Failing)];
        CollectionAssert.IsSubsetOf(new[] { App, "melody.dashboard", "melody.devlink", "melody.display", "melody.input", "melody.storage" }, all);
        foreach (string service in all) await services.StartAsync(service, TestContext.CancellationToken);
        await AssertNothingIsOpenAsync();

        // The probe sees one when there is one.
        Assert.IsTrue(await vm.Device.EnsureDiagnosticsAsync(OfTheImage, canRestart: true, TestContext.CancellationToken));
        Assert.StartsWith($"{None}/run/melody/diagnostics/{OfTheImage}/{Name}-", await probe.TryAsync("unix-sockets", Name, TestContext.CancellationToken));

        // A service can ask System to keep something for its next process, but not what it could open only now.
        Assert.IsTrue(await vm.Device.EnsureDiagnosticsAsync(Granted, canRestart: true, TestContext.CancellationToken));
        foreach (string kind in new[] { "socket", "memory" }) Assert.AreEqual("allowed", await probe.TryAsync("keep", kind, TestContext.CancellationToken));
        foreach (string service in new[] { OfTheImage, Granted }) await services.RestartAsync(service, TestContext.CancellationToken);
        await AssertNothingIsOpenAsync();
        Assert.AreEqual("allowed: nothing", await probe.TryAsync("take", "socket", TestContext.CancellationToken));
        Assert.AreEqual("allowed: it", await probe.TryAsync("take", "memory", TestContext.CancellationToken));

        async Task AssertNothingIsOpenAsync()
        {
            Assert.AreEqual(None, await probe.TryAsync("unix-sockets", Name, TestContext.CancellationToken));
            foreach (string service in all) Assert.IsFalse(await vm.Device.HasDiagnosticsAsync(service, TestContext.CancellationToken), service);
        }
    }

    /// <summary>
    /// Opens the port of a service with the command, records it with the real <c>dotnet-trace</c>, and ends the command with Ctrl+C.
    /// </summary>
    private async Task TraceAsync(string service, params string[] options)
    {
        using Process command = MelodyPackages.CreateDotnet(VmTestFolder.Current.Path, ["exec", BuiltService.GetTool(), "diagnostics", service, "--json", .. options]);
        command.StartInfo.Environment[MelodyHome.Variable] = VmTestFolder.Current.Home;
        TerminalKey.Prepare(command.StartInfo);
        long start = Stopwatch.GetTimestamp();
        command.Start();
        try
        {
            command.StandardInput.Close();
            Task<string> error = command.StandardError.ReadToEndAsync(TestContext.CancellationToken);
            string? line = await command.StandardOutput.ReadLineAsync(TestContext.CancellationToken);
            Assert.IsNotNull(line, line is null ? await error : null);
            string port = JsonElement.Parse(line).GetProperty("diagnosticPort").GetString()!;
            TestContext.WriteLine($"{service}: the port {port} is open after {GetTime(start)}");

            string file = Path.Combine(VmTestFolder.Current.Path, $"{service}.nettrace");
            start = Stopwatch.GetTimestamp();
            Task<string> collect = RunDotnetAsync(["exec", TraceTool.Path, "collect", "--diagnostic-port", port, "--duration", "00:00:00:03", "--output", file]);
            while (!collect.IsCompleted && new FileInfo(file) is not { Exists: true, Length: > 0 }) await Task.Delay(5, TestContext.CancellationToken);
            string first = GetTime(start);
            string output = await collect;
            TestContext.WriteLine($"{output}{service}: the first bytes after {first}, and {new FileInfo(file).Length} bytes after {GetTime(start)}");
            string report = await RunDotnetAsync(["exec", TraceTool.Path, "report", file, "topN", "--number", "5"]);
            TestContext.WriteLine(report);
            Assert.Contains("1. ", report);

            start = Stopwatch.GetTimestamp();
            TerminalKey.PressCtrlC(command, isStarter: false);
            await command.WaitForExitAsync(TestContext.CancellationToken);
            TestContext.WriteLine($"{service}: the command has ended {GetTime(start)} after Ctrl+C");
            Assert.AreEqual(0, command.ExitCode, await error);
            Assert.AreEqual("", await error);
            string address = port[..^",connect".Length];
            Assert.IsFalse(OperatingSystem.IsWindows() ? Directory.EnumerateFiles(@"\\.\pipe\", address).Any() : Directory.Exists(Path.GetDirectoryName(address)));
        }
        finally
        {
            if (!command.HasExited) command.Kill(entireProcessTree: true);
        }
    }

    private Task<string> RunDotnetAsync(string[] arguments) => NativeAotCrossBuilder.RunProcessAsync(NativeAotCrossBuilder.ResolveDotNetExecutable(), arguments, VmTestFolder.Current.Path,
        new() { [MelodyHome.Variable] = VmTestFolder.Current.Home }, TestContext.CancellationToken);

    private async Task<int?> GetProcessAsync(MelodyVm vm, string service) => (await vm.Device.Open<IServices>().ExplainAsync(service, TestContext.CancellationToken)).Status.ProcessId;

    private static string GetTime(long start) => $"{Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms";
}
