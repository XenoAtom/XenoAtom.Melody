// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>What a person sees, and what a script gets with <c>--json</c>.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and the folder of the user is an environment variable.
public sealed partial class MelodyToolTests
{
    public required TestContext TestContext { get; init; }

    [TestMethod]
    public async Task Devices_AreAskedForTheirState()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, _) = await ToolHome.RunAsync(["devices"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"test-vm +Machine +Online +127\.0\.0\.1:\d+", output);
        Assert.Contains("melody services why test.bad --device test-vm", output);

        (_, output, _) = await ToolHome.RunAsync(["devices", "--msbuild"]);
        Assert.MatchesRegex(@"^test-vm\|Machine\|Online\|Melody \S+ at 127\.0\.0\.1:\d+$", output);
        (_, output, _) = await ToolHome.RunAsync(["devices", "--json"]);
        Assert.AreEqual("Online", JsonElement.Parse(output)[0].GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task Machines_OfTheNetwork_AreShown_WithoutBelievingThem()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        using var network = new TestNetwork();
        IPEndPoint endPoint = IPEndPoint.Parse("192.168.1.50:7700");
        // The first one says to have the key of the known machine, which has answered itself.
        network.Say(new("test-vm (2)", home.Machine.Known.MachineKey, "9.9", [endPoint]), new("lab-pc", new string('a', 64), "1.2.3", [endPoint]));
        (int exitCode, string output, _) = await ToolHome.RunAsync(["devices"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"test-vm +Machine +Online +127\.0\.0\.1:\d+", output);
        Assert.MatchesRegex(@"lab-pc +Machine +NotPaired +192\.168\.1\.50:7700 +1\.2\.3", output);
        Assert.Contains("lab-pc is in the network, and not paired with this PC.\nA PC that a machine lets in can add this one: 'melody pair show'", output);
        Assert.DoesNotContain("9.9", output);

        // The SDK can start a program only on a machine that lets this PC in.
        (_, output, _) = await ToolHome.RunAsync(["devices", "--msbuild"]);
        Assert.DoesNotContain("lab-pc", output);
    }

    [TestMethod]
    public async Task Hardware_IsShown_WithWhatDoesNotWork()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, _) = await ToolHome.RunAsync(["hardware"]);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual("""
              8086:4660  Host Bridge
              8086:15f3  Ethernet Controller I225-V  igc
            ! 8086:7a70  Wi-Fi 6 AX201               no driver in this image
            ! 046d:c52b  A keyboard              usbhid, no driver in this image
            """.ReplaceLineEndings("\n"), output);
    }

    [TestMethod]
    public async Task Services_AreShown_AndExplained()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Log.Add("test.bad", "It breaks.\u001b[2J\nSecond line", XenoAtom.Logging.LogLevel.Error);
        (int exitCode, string output, _) = await ToolHome.RunAsync(["services"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"test\.good +1\.2\.3 +Ready", output);

        (exitCode, output, _) = await ToolHome.RunAsync(["services", "why", "test.bad"]);
        Assert.AreEqual(0, exitCode);
        Assert.StartsWith("test.bad does not run. It has failed too often, and starts again only by hand.\n  test.client has called it.\n  It waits for: the network.", output);
        Assert.Contains("The last failure: It has ended with the signal 6.", output);
        Assert.MatchesRegex(@"Its latest crash was at \S.*, SIGABRT System\.InvalidOperationException: 'melody crashes 2026-12-23-2' shows the report\.", output);
        Assert.Contains("It breaks.\n    Second line", output); // Nothing that clears the terminal.
        Assert.Contains("melody services start test.bad", output);

        (_, output, _) = await ToolHome.RunAsync(["services", "why", "test.good", "--json"]);
        Assert.AreEqual("Ready", JsonElement.Parse(output).GetProperty("explanation").GetProperty("status").GetProperty("state").GetString());

        (exitCode, output, _) = await ToolHome.RunAsync(["services", "start", "test.good"]);
        Assert.AreEqual(0, exitCode);
        Assert.StartsWith("test.good 1.2.3 runs, as process 42.", output);
        Assert.Contains("test.good starts", output);
        (exitCode, output, _) = await ToolHome.RunAsync(["services", "start", "test.bad"]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("test.bad does not start: The service test.bad has ended before it was ready.", output);
        await ToolHome.RunAsync(["services", "restart", "test.good"]);
        await ToolHome.RunAsync(["services", "stop", "test.good"]);
        await ToolHome.RunAsync(["power", "reboot"]);
        Assert.AreSequenceEqual(["start test.good", "start test.bad", "restart test.good", "stop test.good", "reboot"], home.Services.Calls);
    }

    [TestMethod]
    public async Task ASetting_IsShown_AndChanged()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, _) = await ToolHome.RunAsync(["services", "settings", "test.good"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"^SETTING +VALUE +FROM +DESCRIPTION *\r?\ntext +hello +default +What it says\.\r?\nfixed +1 +command-line ", output);
        (_, output, _) = await ToolHome.RunAsync(["services", "settings", "test.bad"]);
        Assert.AreEqual("This service has no setting.", output.Trim());

        (exitCode, output, _) = await ToolHome.RunAsync(["services", "set", "test.good", "text", "good morning"]);
        Assert.AreEqual(0, exitCode);
        Assert.StartsWith("text is 'good morning', from: machine.\ntest.good 1.2.3 runs, as process 42.", output);
        Assert.Contains("It starts with 'good morning'.", output);
        (exitCode, output, _) = await ToolHome.RunAsync(["services", "set", "test.good", "text", "bad"]);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("test.good does not start: The service test.good does not like the text.", output);
        (_, output, _) = await ToolHome.RunAsync(["services", "set", "test.good", "text", "--reset"]);
        Assert.StartsWith("text is 'hello', from: default.", output);
        (_, output, _) = await ToolHome.RunAsync(["services", "set", "test.good", "fixed", "2"]);
        Assert.Contains("only counts without the kernel parameter melody.set", output);
        Assert.AreSequenceEqual(["set test.good text=good morning", "set test.good text=bad", "set test.good text=nothing", "set test.good fixed=2"], home.Services.Calls);

        home.Services.Groups["test.good.cards"] =
        [
            new("cards/one/address", "10.0.0.1", "image", "The address.", "What this machine sets does not count: This is not an address."),
            new("", null, "machine", "The cards.", "The file is damaged."),
        ];
        (_, output, _) = await ToolHome.RunAsync(["services", "settings", "test.good.cards"]);
        Assert.MatchesRegex(@"^SETTING +VALUE +FROM +DESCRIPTION *\r?\ncards/one/address +10\.0\.0\.1 +image +The address\.\r?\n\r?\ncards/one/address: What this machine sets does not count: This is not an address\.\r?\n\r?\nAll of them: The file is damaged\.$", output.Trim());
        (_, output, _) = await ToolHome.RunAsync(["services", "set", "test.good.cards", "cards/one", "--reset"]);
        Assert.StartsWith("Nothing sets it any more.\ntest.good 1.2.3 runs", output);

        foreach ((string[] arguments, string expected) in ((string[], string)[])
        [
            (["test.good", "text"], "It is not clear what to change."),
            (["test.good", "text", "x", "--reset"], "It is not clear what to change."),
            (["test.good", "color", "red"], "test.good has no setting 'color'."),
            (["test.other", "text", "x"], "The image has no service 'test.other'."),
        ])
        {
            (exitCode, _, string error) = await ToolHome.RunAsync(["services", "set", .. arguments]);
            Assert.AreEqual(1, exitCode);
            Assert.StartsWith(expected, error);
        }
    }

    [TestMethod]
    public async Task ALog_IsFiltered_AndFollowed()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Log.Add("test.good", "one");
        home.Log.Add("test.bad", "two", XenoAtom.Logging.LogLevel.Warn);
        (_, string output, _) = await ToolHome.RunAsync(["logs"]);
        Assert.MatchesRegex(@"^\S.* test\.good  one\n\S.* test\.bad  two$", output);
        (_, output, _) = await ToolHome.RunAsync(["logs", "--level", "warning", "--json"]);
        Assert.AreEqual("two", JsonElement.Parse(output).EnumerateArray().Single().GetProperty("text").GetString());
        (_, output, _) = await ToolHome.RunAsync(["services", "log", "test.good"]);
        Assert.EndsWith("one", output);
        Assert.DoesNotContain("two", output);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Task<(int ExitCode, string Output, string)> follow = ToolHome.RunAsync(["logs", "-f", "--json"], cancellationToken: stop.Token);
        await Task.Delay(500, TestContext.CancellationToken);
        home.Log.Add("test.good", "three");
        await Task.Delay(500, TestContext.CancellationToken);
        await stop.CancelAsync();
        output = (await follow).Output;
        Assert.AreSequenceEqual(["one", "two", "three"], output.Split('\n').Select(static line => JsonElement.Parse(line).GetProperty("text").GetString()));

        foreach (string[] wrong in (string[][])[["logs", "--level", "loud"], ["logs", "-n", "0"], ["logs", "-f", "--boot", "-1"]])
        {
            (int exitCode, _, string error) = await ToolHome.RunAsync(wrong);
            Assert.AreEqual(1, exitCode);
            Assert.HasCount(2, error.Split('\n')); // What is wrong, and what to do.
        }
    }

    [TestMethod]
    public async Task AContract_IsShown_AndCalled()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (_, string output, _) = await ToolHome.RunAsync(["contracts"]);
        Assert.MatchesRegex(@"melody\.services +1\.0 +melody\.system +change-settings, control, power, read-settings", output);
        (_, output, _) = await ToolHome.RunAsync(["contracts", "melody.services"]);
        Assert.Contains("\nmelody.services/explain(service: string) -> ServiceExplanation\n", output);
        Assert.Contains("\nmelody.services/watch() -> ServiceStatus[], ServiceStatus[], ...\n", output);
        Assert.Contains("\nmelody.services/stop(service: string)\n", output);
        Assert.Contains("  service: The id of the service.\n", output);
        Assert.MatchesRegex(@"\n  ServiceStatus: \{ id: string, .*state: ServiceState.*processId: integer\?", output);
        Assert.Contains("ServiceState: Stopped | Waiting | Starting", output);

        string parameters = """{ "service": "test.good" }""";
        (int exitCode, output, _) = await ToolHome.RunAsync(["call", "melody.services/explain", parameters]);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual("demand", JsonElement.Parse(output).GetProperty("reason").GetString());
        (_, output, _) = await ToolHome.RunAsync(["call", "melody.services/explain", "-", "--json"], input: parameters);
        Assert.AreEqual("demand", JsonElement.Parse(output).GetProperty("values")[0].GetProperty("reason").GetString());
        (_, output, _) = await ToolHome.RunAsync(["call", "melody.services/stop", parameters]);
        Assert.AreEqual("It is done.", output);
        (_, output, _) = await ToolHome.RunAsync(["call", "melody.services/watch", "-n", "2", "--json"]);
        Assert.AreEqual(2, JsonElement.Parse(output).GetProperty("values").GetArrayLength());

        (exitCode, _, string error) = await ToolHome.RunAsync(["call", "melody.services/explain", "{ service: 1 }"]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("The parameters are not JSON", error);
        (exitCode, _, error) = await ToolHome.RunAsync(["call", "melody.services/explain", """{ "service": "no.such" }"""]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("The image has no service 'no.such'.", error);
        (_, _, error) = await ToolHome.RunAsync(["contracts", "no.such"]);
        Assert.Contains("melody contracts --device test-vm", error);
    }

    [TestMethod]
    public async Task AService_IsDeployed_AndRemoved()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string folder = FakeDeploy.CreateService(home.Machine);
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["deploy", folder]);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual("test.sample is deployed.", output);
        Assert.MatchesRegex(@"^  starting\ntest\.sample was ready after \d+\.\d\d s\.\n  watching$", error);
        (_, output, _) = await ToolHome.RunAsync(["undeploy", "test.sample"]);
        Assert.AreEqual("The installed version of test.sample is back.", output);

        home.Deploy.Watch = static _ => new[] { FakeDeploy.Create(DeploymentResult.Undone, "undoing") with { Error = "It has ended.", CrashReport = "7", MissingGrant = "new Grant()" } }.ToAsyncEnumerable();
        (exitCode, output, _) = await ToolHome.RunAsync(["deploy", folder]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("The deployment of test.sample failed. It has ended.", output);
        Assert.Contains("melody crashes 7", output);
        Assert.DoesNotContain("new Grant()", output, "It says that the new version runs.");
        (exitCode, output, _) = await ToolHome.RunAsync(["deploy", folder, "--json"]);
        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("Undone", JsonElement.Parse(output).GetProperty("result").GetString());
        (exitCode, _, error) = await ToolHome.RunAsync(["deploy", home.Machine.Folder, "--json"]);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("has no service.json", JsonElement.Parse(error).GetProperty("error").GetString()!);
        Assert.Contains("bin/Debug", JsonElement.Parse(error).GetProperty("nextStep").GetString()!);
    }

    [TestMethod]
    [DataRow(DeploymentKind.Service)]
    [DataRow(DeploymentKind.Generation)]
    public void AFailedDeployment_DoesNotPromiseThatRollbackWorked(DeploymentKind kind)
    {
        DeploymentState state = FakeDeploy.Create(DeploymentResult.Undone, "undoing") with
        {
            Kind = kind,
            Target = kind == DeploymentKind.Service ? "test.sample" : "dev-next",
            Error = "The version from before does not start either.",
        };
        string text = ToolText.Format(state);
        Assert.DoesNotContain("The version from before is back.", text);
        Assert.Contains(state.Error, text);
        Assert.Contains(kind == DeploymentKind.Service ? "melody services why test.sample" : "melody boot", text);
        if (kind == DeploymentKind.Generation) Assert.DoesNotContain("melody services why dev-next", text);
    }

    [TestMethod]
    [DataRow(DeploymentResult.Done)]
    [DataRow(DeploymentResult.Undone)]
    public async Task ARun_ShowsTheMessages_AndLeavesTheInstalledVersion(DeploymentResult removal)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string folder = FakeDeploy.CreateService(home.Machine);
        home.Log.Add("test.sample", "from before");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Task<(int ExitCode, string Output, string)> run = ToolHome.RunAsync(["run", Path.Combine(folder, "Sample.dll")], cancellationToken: stop.Token);
        while (home.Deploy.Requests.Count == 0) await Task.Delay(20, TestContext.CancellationToken);
        home.Log.Add("test.sample", "Hello");
        home.Log.Add("test.other", "Not this one");
        await Task.Delay(500, TestContext.CancellationToken);
        Assert.IsEmpty(home.Deploy.RemovedDeployments);
        home.Deploy.Watch = _ => new[] { FakeDeploy.Create(removal, "undoing") with { Error = removal == DeploymentResult.Undone ? "It does not start." : null } }.ToAsyncEnumerable();
        await stop.CancelAsync();
        (int exitCode, string output, string error) = await run;
        Assert.AreEqual(1, home.Deploy.RemovedDeployments.Single());
        Assert.MatchesRegex(@"^\S.* test\.sample  Hello", output);
        Assert.AreEqual(removal == DeploymentResult.Done ? 0 : 1, exitCode);
        if (removal == DeploymentResult.Done) Assert.EndsWith("The installed version of test.sample is back.", error);
        else Assert.Contains("It does not start.", output);
        Assert.IsNull((await home.Machine.Device.Open<IDevlink>().GetDeviceAsync()).Claim, "Nothing of the run is left on the machine, so others can use it.");
    }

    [TestMethod]
    [DataRow(ServiceState.Stopped, null, DisplayName = "It has done its work")]
    [DataRow(ServiceState.Stopped, "The process was ended by the signal 11 (SIGSEGV).", DisplayName = "It crashes")]
    [DataRow(ServiceState.Failed, "The process was ended by the signal 11 (SIGSEGV).", DisplayName = "It belongs to the target, and has crashed too often")]
    public async Task ARunOfAnApp_EndsWithTheApp(ServiceState last, string? failure)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string folder = FakeDeploy.CreateService(home.Machine, "app");
        home.Services.Sample = (ServiceState.Ready, null);
        Task<(int ExitCode, string Output, string Error)> run = ToolHome.RunAsync(["run", Path.Combine(folder, "Sample.dll")], cancellationToken: TestContext.CancellationToken);
        while (home.Deploy.Requests.Count == 0) await Task.Delay(20, TestContext.CancellationToken);
        home.Log.Add("test.sample", "Hello");
        await Task.WhenAny(run, Task.Delay(500, TestContext.CancellationToken));
        Assert.IsFalse(run.IsCompleted, "The app still runs.");

        home.Services.Sample = (last, failure);
        home.Log.Add("test.sample", "Goodbye"); // The log can store a message after the end of its process.
        (int exitCode, string output, string error) = await run;
        Assert.AreEqual(failure is null ? 0 : 1, exitCode);
        Assert.MatchesRegex(@"^\S.* test\.sample  Hello\n\S.* test\.sample  Goodbye$", output);
        Assert.EndsWith($"test.sample has {(failure is null ? "ended." : $"failed: {failure}")}\nThe installed version of test.sample is back.", error);
        Assert.AreEqual(1, home.Deploy.RemovedDeployments.Single());
    }

    [TestMethod]
    public async Task ARunThatEndsAfterAnotherDeployment_LeavesTheOtherVersion()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string folder = FakeDeploy.CreateService(home.Machine);
        home.Deploy.OnRemoveDeployment = static () => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "It is not there.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Task<(int ExitCode, string, string Error)> run = ToolHome.RunAsync(["run", Path.Combine(folder, "Sample.dll")], cancellationToken: stop.Token);
        while (home.Deploy.Requests.Count == 0) await Task.Delay(20, TestContext.CancellationToken);
        await stop.CancelAsync();
        (int exitCode, _, string error) = await run;
        Assert.AreEqual(0, exitCode);
        Assert.EndsWith("The version of test.sample from here is not on the machine any more, so nothing was removed.", error);
        Assert.IsEmpty(home.Deploy.Removed);
        Assert.IsNull((await home.Machine.Device.Open<IDevlink>().GetDeviceAsync()).Claim, "Nothing of the run is left on the machine, so others can use it.");
    }

    /// <summary>The deployment goes on in the machine, whatever the command does. System watches a new version for some seconds, and somebody who is quick has seen enough before their end.</summary>
    [TestMethod]
    public async Task ARunThatEndsDuringTheDeployment_LeavesTheInstalledVersion()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string folder = FakeDeploy.CreateService(home.Machine);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var watching = new TaskCompletionSource();
        var end = new TaskCompletionSource();
        home.Deploy.Watch = _ => WatchAsync();
        Task<(int ExitCode, string, string Error)> run = ToolHome.RunAsync(["run", Path.Combine(folder, "Sample.dll")], cancellationToken: stop.Token);
        await watching.Task.WaitAsync(TestContext.CancellationToken);
        await stop.CancelAsync();
        await Task.WhenAny(run, Task.Delay(200, TestContext.CancellationToken));
        end.SetResult();
        (int exitCode, _, string error) = await run;
        Assert.AreEqual(1, home.Deploy.RemovedDeployments.SingleOrDefault());
        Assert.AreEqual(0, exitCode);
        Assert.EndsWith("The installed version of test.sample is back.", error);

        async IAsyncEnumerable<DeploymentState> WatchAsync()
        {
            yield return FakeDeploy.Create(DeploymentResult.Running, "watching");
            watching.TrySetResult();
            await end.Task;
            yield return FakeDeploy.Create(DeploymentResult.Done, "watching");
        }
    }

    [TestMethod]
    public async Task Crashes_AreListed_AndTheirReportIsRead()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, _) = await ToolHome.RunAsync(["crashes"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"2026-12-23-2 +\S.* +test\.bad +SIGABRT System\.InvalidOperationException +Test\.Bad\.StartAsync\(\)\s*\n2026-12-22-1 +2026-12-2\d \S+ +kernel +panic", output);

        (exitCode, output, _) = await ToolHome.RunAsync(["crashes", "2026-12-23-2"]);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual("test.bad has crashed:\n  at Test.Bad.StartAsync()", output); // Nothing that clears the terminal.

        foreach (string crash in (string[])["2026-12-22-1", "no-crash"]) // Removed meanwhile, and never there.
        {
            (exitCode, _, string error) = await ToolHome.RunAsync(["crashes", crash]);
            Assert.AreEqual(1, exitCode);
            Assert.AreEqual($"test-vm has no report of a crash '{crash}'. It only keeps the latest ones.\n'melody crashes --device test-vm' lists them.", error);
        }
    }

    [TestMethod]
    public async Task ABoot_IsATable()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (_, string output, _) = await ToolHome.RunAsync(["boot"]);
        Assert.MatchesRegex(@"test\.good +0\.100 +0\.150 +0\.400 +0\.250 +boot: normal", output);
    }

    [TestMethod]
    public async Task ACommand_IsRefused_WhileSomebodyElseWorksWithTheMachine()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        await home.Machine.Device.Open<IDevlink>().ClaimAsync("an agent", 5);
        (int exitCode, _, string error) = await ToolHome.RunAsync(["services", "stop", "test.good"]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("test-vm is used by an agent", error);
        (exitCode, _, _) = await ToolHome.RunAsync(["services", "stop", "test.good", "--force"]);
        Assert.AreEqual(0, exitCode);
    }

    [TestMethod]
    public async Task ARelease_LetsOthersUseTheMachine_AndEndsNoClaimOfThem()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        IDevlink devlink = home.Machine.Device.Open<IDevlink>();
        await ToolHome.RunAsync(["services", "stop", "test.good"]);
        Assert.IsFalse((await devlink.ClaimAsync("an agent", 5)).IsGranted);

        (int exitCode, _, string error) = await ToolHome.RunAsync(["release"]);
        Assert.AreEqual(0, exitCode, error);
        Assert.AreEqual("You have no claim on test-vm anymore, so others can change something on it.", error);
        Assert.IsTrue((await devlink.ClaimAsync("an agent", 5)).IsGranted);

        await ToolHome.RunAsync(["release"]);
        Assert.AreEqual("an agent", (await devlink.GetDeviceAsync()).Claim?.Owner);
    }

    [TestMethod]
    public async Task TheKeyboard_IsUsed_WithoutAnyOutput()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        foreach ((string[] arguments, string input) in new (string[], string)[] { (["type", "hello world"], ""), (["type", "-"], "a secret\n"), (["press", "Ctrl+Shift+t"], "") })
        {
            Assert.AreEqual((0, "", ""), await ToolHome.RunAsync(arguments, input));
        }
        CollectionAssert.AreEqual(new[] { "type hello world", "type a secret\n", "press LeftCtrl+LeftShift+T" }, home.Input.Calls.ToArray());
        foreach ((string[] arguments, string message) in new (string[], string)[]
        {
            (["press", "Hyper"], "There is no key 'Hyper'."),
            (["type", "é"], "U+00E9"),
            (["click", "1", "a"], "'a' is not possible for 'y'."),
            (["click", "1", "1", "--button", "7"], "There is no button '7'."),
            (["screenshot", "--surface", "8"], "There is no surface 8."),
            (["screenshot", "--quiet", "10001"], "'10001' is not possible for 'quiet'."),
        })
        {
            (int exitCode, string output, string error) = await ToolHome.RunAsync(arguments);
            Assert.AreEqual((1, ""), (exitCode, output));
            Assert.Contains(message, error);
        }
    }

    [TestMethod]
    public async Task AScreenshot_IsAFile_AndAClickHasItsPixels()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("The picture is a file of the kernel.");
        await using ToolHome home = await ToolHome.StartAsync();
        string path = Path.Combine(home.Machine.Folder, "a.png");
        Assert.AreEqual((0, $"{path} has 3 x 2 pixels.", ""), await ToolHome.RunAsync(["screenshot", path]));
        Assert.AreEqual((byte)'P', File.ReadAllBytes(path)[1]);
        home.Display.IsQuiet = false;
        (_, string output, _) = await ToolHome.RunAsync(["screenshot", path, "--surface=7", "--quiet=5", "--json"]);
        Assert.IsFalse(JsonElement.Parse(output).GetProperty("isQuiet").GetBoolean());
        Assert.AreEqual((0, "", ""), await ToolHome.RunAsync(["click", "2", "0", "--button=right", "--double"]));
        CollectionAssert.AreEqual(new[] { "move 0.833 0.25", "click Right", "click Right" }, home.Input.Calls.ToArray());
    }

    /// <summary>An error that names a command which does not exist sends a person, or an agent, the wrong way.</summary>
    [TestMethod]
    public async Task EveryCommandThatATextNames_Exists()
    {
        string[] commands = GetNamedCommands(["XenoAtom.Melody.Remote", "XenoAtom.Melody.Tool"], CommandInText());
        Assert.IsGreaterThan(10, commands.Length);
        foreach (string command in commands)
        {
            (int exitCode, string output, _) = await ToolHome.RunAsync([.. command.Split(' '), "--help"]);
            Assert.AreEqual(0, exitCode, command);
            Assert.StartsWith($"Usage: melody {command} ", output);
        }
    }

    /// <summary>Finds what the texts in the sources of some projects name: the last group of the expression.</summary>
    internal static string[] GetNamedCommands(string[] projects, Regex expression) => [.. projects
        .SelectMany(static project => Directory.EnumerateFiles(Path.Combine(GetSourceFolder(), project), "*.cs"))
        .SelectMany(file => expression.Matches(File.ReadAllText(file)))
        .Select(static match => match.Groups[^1].Value).Distinct().Order()];

    internal static string GetSourceFolder([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(Path.GetDirectoryName(path)!)!;

    [GeneratedRegex(@"'melody ([a-z]+(?: [a-z]+(?![a-z.]))?)")] // A name with a dot is a parameter.
    private static partial Regex CommandInText();
}
