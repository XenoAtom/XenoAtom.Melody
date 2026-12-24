// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Client;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Sdk.Tests;
using XenoAtom.Melody.Tool.Tests;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The command <c>melody</c> as a developer and an agent start it: another process, which knows the machine only from the folder of the user.
/// </summary>
[TestClass]
public sealed class ToolTests : VmTest
{
    private const string ProbeProject = "XenoAtom.Melody.ProbeService", Probe = "test.probe";

    [TestMethod]
    public async Task dotnet_run_deploys_to_the_VM()
    {
        // Outside of the repository, so nothing of its build has an effect.
        string folder = Directory.CreateTempSubdirectory("melody-hello-").FullName;
        try
        {
            string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
            Task<MelodyPackages> packing = MelodyPackages.PackAsync(folder, Path.Combine(VmRun.Current.RepositoryRoot, "src", "XenoAtom.Melody.slnx"), configuration, TestContext.CancellationToken);
            await using var vm = await MelodyVm.StartAsync(new());
            MelodyPackages packages = await packing;
            await RunAsync(await packages.CreateServiceAsync(), async (process, lines) =>
            {
                await WaitForLineAsync(process, lines, "sample.hello  Hello from outside of the repository.");

                // No image knows this service or its contract. It got the network because it has asked for it. Only the IPv6 router of QEMU makes this machine online, a moment after the PC reaches it.
                await RetryAsync("the answer of the service", async cancellationToken =>
                {
                    ContractAnswer answer = await vm.Device.CallAsync("sample.hello/greet", JsonElement.Parse("""{ "name": "PC" }"""), 1, TimeSpan.FromSeconds(10), cancellationToken);
                    string? text = answer.Values.Single().GetString();
                    return (text == "Hello PC, the machine is online.", text);
                });

                TerminalKey.PressCtrlC(process);
                await process.WaitForExitAsync(TestContext.CancellationToken);
                Assert.AreEqual(0, process.ExitCode);
                Assert.AreEqual("The installed version of sample.hello is back.", lines.Last());
                Assert.DoesNotContain("sample.hello", (await vm.Device.Open<IServices>().ListAsync(TestContext.CancellationToken)).Select(static service => service.Id));
            });

            // An app, which ends by itself, and `dotnet run` with it.
            await RunAsync(await packages.CreateAppAsync(), async (process, lines) =>
            {
                await RetryAsync("a blue screen", async _ => ((await vm.ScreenshotAsync()).ColorCount == 1 && (await vm.Open<IDisplay>().ListSurfacesAsync()) is [{ App: "sample.blue", HasFocus: true }, ..], 0));
                await vm.PressKeysAsync("esc");
                await process.WaitForExitAsync(TestContext.CancellationToken);
                Assert.AreEqual(0, process.ExitCode);
                string[] last = [.. lines.TakeLast(2)];
                Assert.AreSequenceEqual(["sample.blue has ended.", "The installed version of sample.blue is back."], last);
                Assert.ContainsSingle(static line => line.EndsWith("sample.blue  No more blue.", StringComparison.Ordinal), lines);
            });

            async Task RunAsync(string project, Func<Process, ConcurrentQueue<string>, Task> check)
            {
                string projectFolder = Path.GetDirectoryName(project)!;
                await MelodyPackages.RunDotnetAsync(projectFolder, ["build"], TestContext.CancellationToken);
                var lines = new ConcurrentQueue<string>();
                using Process process = MelodyPackages.CreateDotnet(projectFolder, ["run", "--no-build"]);
                process.StartInfo.Environment[MelodyHome.Variable] = VmTestFolder.Current.Home;
                process.StartInfo.Environment["MelodyTool"] = BuiltService.GetTool();
                TerminalKey.Prepare(process.StartInfo);
                process.OutputDataReceived += OnLine;
                process.ErrorDataReceived += OnLine;
                process.Start();
                try
                {
                    process.StandardInput.Close();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    await check(process, lines);
                }
                finally
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    TestContext.WriteLine(string.Join('\n', lines));
                }

                void OnLine(object sender, DataReceivedEventArgs line)
                {
                    if (line.Data is not null) lines.Enqueue(line.Data);
                }
            }

            async Task WaitForLineAsync(Process process, ConcurrentQueue<string> lines, string end)
            {
                while (!lines.Any(line => line.EndsWith(end, StringComparison.Ordinal)))
                {
                    Assert.IsFalse(process.HasExited && process.WaitForExit(0) && !lines.Any(line => line.EndsWith(end, StringComparison.Ordinal)), $"dotnet run has ended without '{end}'.");
                    await Task.Delay(50, TestContext.CancellationToken);
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task The_command_line_and_the_MCP_server_answer()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk, KernelArguments = ["melody.set=Melody.time:servers=7c1e0b52", "melody.set=melody.time:Servers=7c1e0b52"] });
        await vm.Device.WaitForStartAsync(cancellationToken: TestContext.CancellationToken);

        // The commands are read by a person, and with --json by a program.
        Assert.Contains("test.probe", await RunAsync("services", "why", "test.probe"));
        Assert.Contains("melody.devlink", (await RunForJsonAsync("services")).EnumerateArray().Select(static service => service.GetProperty("id").GetString()));
        Assert.Contains("melody.devlink is ready", await RunAsync("logs"));
        JsonElement answer = await RunForJsonAsync("call", "test.probe/getVersion");
        Assert.AreEqual("The first version.", answer.GetProperty("values")[0].GetProperty("text").GetString());

        // The PC can change a setting. The log tells it without the value.
        Assert.Contains("servers is '10.0.2.2:1123', from: machine.", await RunAsync("settings", "set", "melody.time", "servers=10.0.2.2:1123"));
        Assert.Contains("10.0.2.2:1123", await RunAsync("settings", "get", "melody.time"));
        List<LogEntry> messages = await ReadAsync(vm.Open<ILog>(), new LogQuery(Component: "melody.system", Count: 1000));
        Assert.ContainsSingle(static entry => entry.Text == "melody.devlink changes 'servers' of melody.time.", messages);

        // A capital letter makes the first kernel parameter invalid, and the second one is for a setting that does not exist. The warnings of System name them without their values.
        Assert.DoesNotContain(static entry => entry.Text.Contains("7c1e0b52", StringComparison.Ordinal), messages);
        Assert.Contains(static entry => entry.Text == "The kernel parameter 'melody.set=Melody.time:servers' has no effect, because it is not valid.", messages);
        Assert.Contains(static entry => entry.Text == "What the kernel command line sets for 'Servers' of melody.time does not count. There is no such setting. There are: servers.", messages);

        await RunAsync("release"); // The change has claimed the machine for this person, and the agent is somebody else.

        // An agent sees only the MCP server. A broken version does not start: the answer has the reason, and the version from before runs.
        await using McpClient agent = await StartAgentAsync();
        JsonElement result = await CallToolAsync(agent, "service_deploy", new() { ["folder"] = CreateProbe("The wrong version.") }, isError: true);
        Assert.AreEqual("Undone", result.GetProperty("result").GetString());
        Assert.Contains("This version of the probe never starts.", result.GetRawText());
        result = await CallToolAsync(agent, "service_deploy", new() { ["folder"] = CreateProbe("The newer version.") });
        Assert.AreEqual("Done", result.GetProperty("result").GetString());
        result = await CallToolAsync(agent, "contract_call", new() { ["method"] = "test.probe/getVersion" });
        Assert.AreEqual("The newer version.", result.GetProperty("values")[0].GetProperty("text").GetString());
        string view = (await CallToolAsync(agent, "settings_get", new() { ["group"] = "melody.time" })).GetProperty("state").GetProperty("view").GetString()!;
        result = await CallToolAsync(agent, "settings_undo", new() { ["group"] = "melody.time", ["view"] = view });
        Assert.AreEqual("default", result.GetProperty("state").GetProperty("values").EnumerateArray().Single().GetProperty("source").GetString());
    }

    [TestMethod]
    public async Task The_PC_sees_and_types()
    {
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, KernelArguments = ["melody.test_crash=service-signals"], IsVirtualForTools = true });
        await vm.Device.WaitForStartAsync(cancellationToken: TestContext.CancellationToken);
        IProbe probe = vm.Open<IProbe>();
        string picture = Path.Combine(VmTestFolder.Current.Path, "picture.png");
        var events = new List<SurfaceEvent>();

        // The picture has each pixel that QEMU shows. The dashboard draws again when something changes, so both have to be from the same time.
        int dashboard = (await WaitForFrontAsync(vm, "melody.dashboard")).Id;
        await RetryAsync("the picture of the screen", async _ =>
        {
            await RunAsync("screenshot", picture, "--quiet=200");
            VmScreenshot seen = await vm.ScreenshotAsync();
            return (File.ReadAllBytes(picture).AsSpan().SequenceEqual(File.ReadAllBytes(seen.Path)), 0);
        });

        await probe.ShowAsync(0xFF8000);
        SurfaceInfo surface = await WaitForFrontAsync(vm, Probe);
        await RunAsync("type", "hi");
        await RunAsync("press", "Ctrl+Enter");
        await RunAsync("click", "100", "200", "--button=right");
        await WaitForEventAsync("the text", static e => e.Key is { IsDown: true, Text: "h" });
        await WaitForEventAsync("the key", static e => e.Key is { IsDown: true, Key: KeyNames.Enter, Modifiers: KeyModifiers.Ctrl });
        await WaitForEventAsync("the pointer", static e => e.Pointer is { } place && (int)place.X == 100 && (int)place.Y == 200);
        await WaitForEventAsync("the click", static e => e.Button is { IsDown: false, Button: PointerButton.Right });
        JsonElement behind = await RunForJsonAsync("screenshot", picture, $"--surface={dashboard}");
        Assert.AreEqual((surface.Width, surface.Height), (behind.GetProperty("width").GetInt32(), behind.GetProperty("height").GetInt32()));
        Assert.IsGreaterThan(10_000, new FileInfo(picture).Length); // The one in front has only one color.
        await RunAsync("release");

        await using McpClient agent = await StartAgentAsync();
        await CallToolAsync(agent, "screen_type", new() { ["text"] = "x" });
        await CallToolAsync(agent, "screen_key", new() { ["keys"] = new[] { "F2" } });
        await CallToolAsync(agent, "screen_pointer", new() { ["action"] = "scroll", ["x"] = 1, ["y"] = 2, ["steps"] = 3 });
        await WaitForEventAsync("the text", static e => e.Key is { IsDown: true, Text: "x" });
        await WaitForEventAsync("the key", static e => e.Key is { IsDown: true, Key: "F2" });
        await WaitForEventAsync("the wheel", static e => e.Scroll is not null);
        JsonElement screen = await CallToolAsync(agent, "screen_capture", new() { ["quiet"] = 100 });
        Assert.IsFalse(screen.TryGetProperty("whyQemu", out _), screen.GetRawText());

        // While the access from the PC hangs, QEMU does the same, and the answer says so.
        try
        {
            await vm.Open<IGrantedProbe>().TryAsync("create", "{state}/melody.devlink.stop").WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or JsonRpcException)
        {
            // It hangs before it has sent the answer.
        }
        await RetryAsync("a picture of QEMU", async cancellationToken => ((screen = await CallToolAsync(agent, "screen_capture", [])).TryGetProperty("whyQemu", out _), 0));
        Assert.AreEqual((surface.Width, surface.Height), (screen.GetProperty("width").GetInt32(), screen.GetProperty("height").GetInt32()));
        await CallToolAsync(agent, "screen_key", new() { ["keys"] = new[] { "F3" } });
        await WaitForEventAsync("the key of QEMU", static e => e.Key is { IsDown: true, Key: "F3" });
        await RetryAsync("a picture of Melody", async cancellationToken => (!(screen = await CallToolAsync(agent, "screen_capture", [])).TryGetProperty("whyQemu", out _), 0));

        Task WaitForEventAsync(string what, Predicate<SurfaceEvent> condition) => RetryAsync(what, async cancellationToken =>
        {
            events.AddRange(await probe.GetEventsAsync(cancellationToken));
            return (events.Exists(condition), string.Join(", ", events));
        });
    }

    private static string CreateProbe(string version)
    {
        string folder = BuiltService.Copy(ProbeProject, version.Split(' ')[1]);
        BuiltService.ReplaceText(Path.Combine(folder, $"{ProbeProject}.dll"), "The first version.", version);
        return folder;
    }

    private async Task<JsonElement> RunForJsonAsync(params string[] arguments) => JsonElement.Parse(await RunAsync([.. arguments, "--json"]));

    private async Task<string> RunAsync(params string[] arguments)
    {
        using Process process = MelodyPackages.CreateDotnet(VmTestFolder.Current.Path, ["exec", BuiltService.GetTool(), .. arguments]);
        process.StartInfo.Environment[MelodyHome.Variable] = VmTestFolder.Current.Home;
        process.Start();
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken), error = process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
        await process.WaitForExitAsync(TestContext.CancellationToken);
        TestContext.WriteLine($"> melody {string.Join(' ', arguments)}\n{await output}{await error}");
        Assert.AreEqual(0, process.ExitCode, await error);
        return await output;
    }
}
