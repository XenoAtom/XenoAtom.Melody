// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The settings of the services: which value wins, what a process checks before its start, and what a change does.</summary>
[TestClass]
public sealed class SettingsManagerTests
{
    private const string Card = "52:54:00:12:34:56", OtherCard = "52:54:00:12:34:57", ThirdCard = "52:54:00:12:34:58";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private static async Task AssertSavedAsync(Task<SettingsChange> change)
    {
        SettingsChange end = await change;
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
    }

    [TestMethod]
    public async Task Sources_WinInTheirOrder()
    {
        await using (SettingsMachine machine = new(_folder))
        {
            Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
            Assert.AreEqual("{}", await machine.StartAsync());
        }

        const string Image = """{ "zone": "image", "place": "image" }""";
        await using (SettingsMachine machine = new(_folder, Image))
        {
            Assert.AreEqual(("image", "image"), await machine.FindAsync("zone"));
            Assert.AreEqual("""{"zone":"image","place":"image"}""", await machine.StartAsync());
            await AssertSavedAsync(machine.ChangeAsync("zone", "machine"));
            Assert.AreEqual(("machine", "machine"), await machine.FindAsync("zone"));
            Assert.AreEqual("""{"zone":"machine","place":"image"}""", machine.Harness.Launcher.Last(Clock).StartSettings![Clock]);
        }

        await using (SettingsMachine machine = new(_folder, Image, new BootSetting(Clock, "zone", "kernel")))
        {
            Assert.AreEqual(("kernel", "command-line"), await machine.FindAsync("zone"));
            Assert.AreEqual("""{"zone":"kernel","place":"image"}""", await machine.StartAsync());

            // It is saved for the next start without this command line, and the service does not have to start again.
            await AssertSavedAsync(machine.ChangeAsync("zone", "later"));
            Assert.AreEqual(("kernel", "command-line"), await machine.FindAsync("zone"));
            Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
        }

        await using (SettingsMachine machine = new(_folder, Image))
        {
            Assert.AreEqual(("later", "machine"), await machine.FindAsync("zone"));
            await machine.StartAsync();
            await AssertSavedAsync(machine.ChangeAsync("zone", null));
            Assert.AreEqual(("image", "image"), await machine.FindAsync("zone"));

            // Somebody has set it, so it stays when the image changes.
            await AssertSavedAsync(machine.ChangeAsync("zone", "image"));
            Assert.AreEqual(("image", "machine"), await machine.FindAsync("zone"));
            Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        }
    }

    /// <summary>The wrong value stays in the file, and the client sees why it does not count.</summary>
    [TestMethod]
    public async Task StoredEntryThatTheServiceRefuses_LeavesTheOneOfTheImage()
    {
        const string Image = $$"""{ "zone": "image", "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image);
        machine.Store($$"""{"place":"here","cards":{"{{Card}}":{"address":"10.0.0.2/8","gateway":"10.0.0.2"} } }""");
        machine.Check = static (_, values) => values.Contains("gateway")
            ? [new SettingProblem($"cards/{Card}/gateway", "This is the machine itself."), new SettingProblem($"cards/{Card}", "The card is wrong.")]
            : [];

        Assert.AreEqual($$$$"""{"zone":"image","place":"here","cards":{"{{{{Card}}}}":{"address":"10.0.0.1/8"}}}""", await machine.StartAsync());
        Assert.HasCount(2, machine.Checks);
        SettingsState state = await machine.ReadAsync();
        Assert.AreEqual(new SettingValue($"cards/{Card}/address", "\"10.0.0.1/8\"", "image"), state.Values.Single(static value => value.Path.EndsWith("address")));
        Assert.AreEqual(new SettingValue($"cards/{Card}/gateway", "null", "default"), state.Values.Single(static value => value.Path.EndsWith("gateway")));
        Assert.AreSequenceEqual(
        [
            new SettingProblem($"cards/{Card}", "What this machine sets does not count: The card is wrong."),
            new SettingProblem($"cards/{Card}/gateway", "What this machine sets does not count: This is the machine itself."),
        ], state.Problems);

        // The next process checks the file again, and a correction counts.
        await machine.StopAsync();
        machine.Check = static (_, _) => [];
        Assert.Contains("10.0.0.2/8", await machine.StartAsync());
        Assert.IsEmpty((await machine.ReadAsync()).Problems);
    }

    [TestMethod]
    public async Task ServiceThatRefusesEverything_StartsWithItsDefaults()
    {
        const string Image = $$"""{ "zone": "image", "place": "image", "cards": { "{{Card}}": { "address": "10.0.0.1/8" }, "{{OtherCard}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image, new BootSetting(Clock, "zone", "kernel"));
        machine.Store("""{"place":"here"}""");

        // Without a path, all of the strongest source goes. It is the same for a path that nobody knows, and for an answer that is none.
        int count = 0;
        machine.Check = (_, _) => (count++) switch
        {
            0 => [new SettingProblem(string.Empty, "Not like this.")],
            1 => [new SettingProblem("nothing/at=all", "Not like this.")],
            2 => [null!],
            _ => throw new InvalidOperationException("Only the defaults are left."),
        };
        Assert.AreEqual("{}", await machine.StartAsync());
        CollectionAssert.AreEqual(new[] { "kernel here image", "image here image", "image image image" }, machine.Checks.Select(static values => Describe(values)).ToArray());

        // What the machine has saved is still known, so a person can export and correct it.
        SettingsState refused = await machine.ReadAsync();
        Assert.Contains("What this machine sets does not count: Not like this.", refused.Problems.Single(static problem => problem.Path.Length == 0).Text);
        Assert.AreEqual(("""{"place":"here"}""", false), (refused.Overrides, refused.IsUncertain));

        // When each answer names another setting, the attempts have an end.
        await machine.StopAsync();
        machine.Checks.Clear();
        machine.Check = static (_, values) => [new SettingProblem(values.Contains("zone") ? "zone" : values.Contains("place") ? "place" : "cards", "Not like this.")];
        Assert.AreEqual("{}", await machine.StartAsync());
        Assert.HasCount(SettingsManager.MaxChecks, machine.Checks);
        Assert.AreEqual("What the image sets does not count: The service refuses these values too.", (await machine.ReadAsync()).Problems.Single(static problem => problem.Path.Length == 0).Text);

        static string Describe(string values)
        {
            JsonNode node = JsonNode.Parse(values)!;
            return $"{node["zone"]} {node["place"]} {(node["cards"] is null ? "" : "image")}";
        }
    }

    [TestMethod]
    public async Task DefaultsAlone_AreNotChecked()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Check = static (_, _) => throw new InvalidOperationException("Nobody has set anything.");
        Assert.AreEqual("{}", await machine.StartAsync());
        Assert.IsEmpty(machine.Harness.Launcher.Last(Clock).Pings);
    }

    /// <summary>The start of a program on a slow machine is not a part of the 5 seconds.</summary>
    [TestMethod]
    public async Task ProcessThatNeedsTimeToStart_HasTheWholeTimeForItsChecks()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ReadAsync();
        var started = new TaskCompletionSource();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Prepare = process =>
        {
            process.OnPing = () => started.Task;
            process.OnCheckSettings = (_, _) => answer.Task;
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        await machine.Harness.AdvanceAsync(20);
        await machine.Harness.ProcessAsync(Clock, _ => started.SetResult());
        await machine.Harness.AdvanceAsync(4.5);
        Assert.AreEqual(ServiceState.Starting, await machine.Harness.GetStateAsync(Clock));
        await machine.Harness.ProcessAsync(Clock, _ => answer.SetResult([]));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
        await machine.StopAsync();
    }

    [TestMethod]
    public async Task ProcessThatDoesNotCheckInTime_IsKilled()
    {
        await using SettingsMachine machine = new(_folder, $$"""{ "zone": "image" }""", hasDisplay: true, commandLine: [new BootSetting(Display, "place", "x")]);
        await machine.ReadAsync();

        // The time is the one of both groups together.
        machine.Harness.Launcher.Prepare = process => process.OnCheckSettings = async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), machine.Harness.Time);
            return [];
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        await machine.Harness.AdvanceAsync(4.9);
        Assert.AreEqual(ServiceState.Starting, await machine.Harness.GetStateAsync(Clock));
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(0.2);
        Assert.Contains("abort sample.clock", machine.Harness.Launcher.Journal);
        Assert.AreEqual("It has not checked its settings within 5 seconds.", (await machine.Harness.ExplainAsync(Clock)).LastFailure);
        await machine.StopAsync();
    }

    [TestMethod]
    public async Task ProcessThatCannotCheck_DoesNotStart()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ReadAsync();
        machine.Harness.Launcher.Prepare = static process =>
        {
            process.OnCheckSettings = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "The program has no such settings.");
            process.OnStart = static () => throw new InvalidOperationException("It must not start.");
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        Assert.AreEqual("The program has no such settings.", (await machine.Harness.ExplainAsync(Clock)).LastFailure);
        Assert.IsNull(machine.Harness.Launcher.Last(Clock).StartSettings);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 1));
    }

    [TestMethod]
    public async Task AnotherOwnerDuringTheCheck_EndsTheStart()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ReadAsync();
        machine.Check = (_, _) =>
        {
            machine.Owner = machine.Owner with { Signer = "somebody else" };
            return [];
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        Assert.AreEqual("sample.clock belongs to another owner now, and so do its settings.", (await machine.Harness.ExplainAsync(Clock)).LastFailure);
        Assert.IsNull(machine.Harness.Launcher.Last(Clock).StartSettings);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 1));
    }

    [TestMethod]
    public async Task ErrorOfTheCheck_DoesNotGoToTheLog()
    {
        using var logs = new TestLog();
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ReadAsync();
        machine.Check = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "private-check-text");
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        string? failure = (await machine.Harness.ExplainAsync(Clock)).LastFailure;
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 1));
        Assert.AreEqual("The program has no such settings.", failure);
        Assert.DoesNotContain("private-check-text", SystemLog.FormatRecent());
    }

    [TestMethod]
    public async Task MissingAnswerOfTheCheck_DoesNotAcceptTheValues()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        machine.Check = static (_, _) => null!;
        Assert.AreEqual("{}", await machine.StartAsync());
        Assert.IsNotEmpty((await machine.ReadAsync()).Problems);
    }

    [TestMethod]
    public async Task StopDuringTheCheck_StartsNothing()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ReadAsync();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Prepare = process =>
        {
            process.OnCheckSettings = (_, _) => answer.Task;
            process.OnStop = static (_, _) => Task.CompletedTask;
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        Task stopped = await machine.Harness.RunAsync(static manager => manager.StopAsync(Clock));
        await machine.Harness.ProcessAsync(Clock, _ => answer.SetResult([]));
        Assert.IsNull(machine.Harness.Launcher.Last(Clock).StartSettings);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 0));
        await stopped;
    }

    [TestMethod]
    public async Task AStoppedProcessCannotRefuseValuesOrCheckAnotherGroup()
    {
        await using SettingsMachine machine = new(_folder, """{"zone":"image"}""", hasDisplay: true, commandLine: [new BootSetting(Display, "place", "x")]);
        await machine.ReadAsync();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        int asked = 0;
        machine.Harness.Launcher.Prepare = process => process.OnCheckSettings = (_, _) =>
        {
            asked++;
            return answer.Task;
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        await machine.StopAsync();
        await machine.Harness.RunAsync(_ => answer.SetResult([new("zone", "Too late.")]));
        Assert.AreEqual(1, asked);
        Assert.AreEqual(("image", "image"), await machine.FindAsync("zone"));
    }

    [TestMethod]
    public async Task ChangeDuringTheCheck_IsCheckedToo()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ReadAsync();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        var checks = new List<string>();
        machine.Harness.Launcher.Prepare = process => process.OnCheckSettings = (_, values) =>
        {
            checks.Add(values);
            return answer.Task;
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));

        // The process cannot try another value before it is ready. The same value from another source needs no process.
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.ChangeAsync("zone", "new"));
        await AssertSavedAsync(machine.ChangeAsync("zone", "image"));
        Assert.AreEqual(("image", "machine"), await machine.FindAsync("zone"));

        // The first answer is about the value of the image only.
        await machine.Harness.ProcessAsync(Clock, _ => answer.SetResult([new SettingProblem("zone", "Not this one.")]));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
        Assert.AreEqual("{}", machine.Harness.Launcher.Last(Clock).StartSettings![Clock]);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"), "This is what the service has.");
        Assert.AreEqual("What this machine sets does not count: Not this one. What the image sets does not count: Not this one.", (await machine.ReadAsync()).Problems.Single().Text);
        Assert.HasCount(3, checks);
        await machine.StopAsync();
    }

    [TestMethod]
    public async Task WrongNamesAndValues_ChangeNothing()
    {
        await using SettingsMachine machine = new(_folder, $$"""{ "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""", hasDisplay: true);
        ISettings client = machine.OpenEditor();
        string view = (await ReadAsync(client)).View;
        foreach (Func<Task> call in (Func<Task>[])[() => machine.ReadAsync("sample.nobody"), () => client.ChangeAsync(new SettingsRequest(CreateId(), "sample.nobody", view, [new("zone", SettingEditKind.Reset)]))])
            Assert.AreEqual("No service of this machine has the settings 'sample.nobody'.", (await RefusedAsync(JsonRpcErrorCodes.NotFound, call)).Message);
        await AssertWrongAsync("nothing", "x", "nothing", "There is no such setting. There are: zone, place, cards.");
        await AssertWrongAsync("nothing", null, "nothing", "There is no such setting.");
        await AssertWrongAsync("zone", new string('x', 21), "zone", "This must have at most 20 characters.");
        await AssertWrongAsync($"cards/{OtherCard}/gateway", "10.0.0.9", $"cards/{OtherCard}/address", "This is missing.");
        await AssertWrongAsync($"cards/{Card}/address", null, $"cards/{Card}/address", "An entry comes from one place as a whole.");
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "state")));

        async Task AssertWrongAsync(string path, string? value, string wrong, string text)
        {
            var edit = value is null ? new SettingEdit(path, SettingEditKind.Reset) : new SettingEdit(path, SettingEditKind.Set, $"\"{value}\"");
            SettingProblem problem = (await client.ChangeAsync(new SettingsRequest(CreateId(), Clock, view, [edit])).WaitAsync(ManagerHarness.Timeout)).Single();
            Assert.AreEqual(wrong, problem.Path);
            Assert.StartsWith(text, problem.Text);
        }
    }

    [TestMethod]
    public async Task EntriesOfAllSourcesTogether_HaveALimit()
    {
        const string Image = $$"""{ "cards": { "{{Card}}": { "address": "10.0.0.1/8" }, "{{OtherCard}}": { "address": "10.0.0.2/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image);
        await machine.StartAsync();
        SettingProblem problem = (await machine.OpenEditor().CheckAsync(Clock, [new($"cards/{ThirdCard}/address", SettingEditKind.Set, "\"10.0.0.3/8\"")])).Single();
        Assert.AreEqual(new SettingProblem("cards", "This can have at most 2 entries."), problem);

        // The image had fewer of them when this was saved.
        await machine.StopAsync();
        machine.Store($$"""{"cards":{"{{ThirdCard}}":{"address":"10.0.0.3/8"} } }""");
        await using SettingsMachine later = new(_folder, Image);
        Assert.HasCount(2, JsonNode.Parse(await later.StartAsync())!["cards"]!.AsObject());
        Assert.AreEqual(problem with { Text = $"What this machine sets does not count: {problem.Text}" }, (await later.ReadAsync()).Problems.Single());
    }

    [TestMethod]
    public async Task ValuesThatDoNotFitIntoAMessage_AreRefused()
    {
        // Each quotation mark is an escape in the message.
        string half = new('"', 5000);
        await using (SettingsMachine machine = new(_folder, hasDisplay: true))
        {
            machine.Store(new JsonObject { ["place"] = half }.ToJsonString());
            await machine.StartAsync();
            ISettings client = machine.OpenEditor();
            var request = new SettingsRequest(CreateId(), Display, (await ReadAsync(client, Display)).View, [new("place", SettingEditKind.Set, JsonValue.Create(half).ToJsonString())]);
            Assert.AreEqual(new SettingProblem(string.Empty, "With this change, the settings of sample.clock would not fit into the 49152 bytes that a service can get at its start."), (await client.ChangeAsync(request)).Single());

            // Another version of Melody can have saved them.
            machine.Store(new JsonObject { ["place"] = half + "\"" }.ToJsonString(), Display);
        }
        await using SettingsMachine later = new(_folder, hasDisplay: true);
        Assert.Contains("\\u0022", await later.StartAsync());
        Assert.AreEqual("{}", later.Harness.Launcher.Last(Clock).StartSettings![Display]);
        Assert.StartsWith("What this machine sets does not count: All settings of the service together", (await later.ReadAsync(Display)).Problems.Single().Text);
    }

    [TestMethod]
    public async Task GroupNamesAndQuotes_CountTowardsTheMessageLimit()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        await machine.StartAsync();
        int overhead = SettingsChecker.GetSizeInMessage(new JsonObject { ["place"] = "" });
        string value = $"\"{new string('x', SettingsChecker.MaxBytes - overhead - 2)}\"";
        Assert.StartsWith("With this change, the settings of sample.clock would not fit", (await machine.OpenEditor().CheckAsync(Clock, [new("place", SettingEditKind.Set, value)])).Single().Text);
    }

    [TestMethod]
    public async Task ValueThatCannotBeSaved_DoesNotCount()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.StartAsync();
        File.WriteAllText(Path.Combine(_folder, "state"), "This is not a folder.");
        SettingsChange end = await machine.ChangeAsync("zone", "new");
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.StartsWith("The new settings cannot be saved: ", end.Error);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        Assert.AreEqual("{}", machine.Harness.Launcher.Last(Clock).StartSettings![Clock]);

        // The next change is not blocked by the one that failed.
        File.Delete(Path.Combine(_folder, "state"));
        await AssertSavedAsync(machine.ChangeAsync("zone", "new"));
        Assert.AreEqual(("new", "machine"), await machine.FindAsync("zone"));
    }

    [TestMethod]
    public async Task AReplacedFile_DoesNotLoseWhatTheOtherCopyHasWritten()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"here"}""");
        await machine.StartAsync();
        string path = Path.Combine(machine.Root, Clock, "main.json");
        JsonNode file = JsonNode.Parse(File.ReadAllBytes(path))!;
        file["values"]!["new"] = 42;
        File.WriteAllText(path, file.ToJsonString());

        Assert.AreEqual(SettingsResult.Undone, (await machine.ChangeAsync("place", "there")).Result);
        Assert.AreEqual(file.ToJsonString(), File.ReadAllText(path));
        await AssertSavedAsync(machine.ChangeAsync("place", "there"));
        Assert.AreEqual(42, JsonNode.Parse(File.ReadAllBytes(path))!["values"]!["new"]!.GetValue<int>());
    }

    [TestMethod]
    public async Task ADeploymentDuringTheFirstRead_StopsTheChange()
    {
        await using SettingsMachine machine = new(_folder);
        int asked = 0;
        var settings = new SettingsManager(machine.Harness.Manager, machine.Gate, FindOwner, [], new SettingsStore(machine.Root, TimeProvider.System), machine.Root + ".json", machine.Harness.Time);
        SettingsState state = await machine.RunAsync(async _ =>
        {
            await foreach (SettingsState state in settings.WatchAsync(Clock)) return state;
            throw new InvalidOperationException("The stream has ended.");
        });
        Assert.IsTrue(machine.Owner.IsTemporary);
        Assert.StartsWith("The version of sample.clock that runs was deployed from the PC", state.Notice);
        await RefusedAsync(JsonRpcErrorCodes.WrongState,
            () => machine.RunAsync(_ => settings.ChangeAsync(new SettingsRequest(CreateId(), Clock, state.View, [new("zone", SettingEditKind.Set, "\"UTC\"")]), new SettingsCaller("test"), CancellationToken.None)));
        Assert.IsFalse(Directory.Exists(machine.Root));

        // The first lookups see the installed service. By the time the file has been read, the PC has deployed a version.
        SettingsOwner FindOwner(string service)
        {
            SettingsOwner owner = machine.Owner;
            if (++asked == 2) machine.Owner = owner with { IsTemporary = true };
            return owner;
        }
    }

    [TestMethod]
    public async Task AReplacementDuringTheWrite_IsNotRestartedForTheOldVersion()
    {
        await using SettingsMachine machine = new(_folder);
        ServiceManager manager = machine.Harness.Manager;
        BootPlan before = manager.Plan;
        BootPlan after = before with { Services = [before.Services[0] with { Path = "other" }, .. before.Services[1..]] };
        machine.OnSave = step =>
        {
            if (step != SettingsSaveStep.Written) return;
            manager.Loop.InvokeAsync(() =>
            {
                manager.ChangePlan(after, manager.Policy);
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        };

        // The default as a value of this machine needs no process.
        await AssertSavedAsync(machine.ChangeAsync("zone", "UTC"));
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
        Assert.AreEqual((1, """{"zone":"UTC"}"""), machine.ReadFile());
        Assert.AreEqual(("UTC", "machine"), await machine.FindAsync("zone"));
    }

    [TestMethod]
    public async Task AFailedSave_DoesNotForgetWhatTheServiceRefusedInAnotherGroup()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        machine.Store("""{"zone":"here"}""");
        machine.Check = static (_, values) => values.Contains("zone") ? [new SettingProblem("zone", "This zone is not available.")] : [];
        Assert.AreEqual("{}", await machine.StartAsync());

        machine.Store("""{"place":"elsewhere"}""", Display);
        SettingsChange end = await machine.ChangeAsync("place", "there", Display);
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.Contains("The disk has the revision 1 now.", end.Error!);
        Assert.AreEqual("\"elsewhere\"", (await machine.ReadAsync(Display)).Values.Single().Value);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        Assert.AreEqual(new SettingProblem("zone", "What this machine sets does not count: This zone is not available."), (await machine.ReadAsync()).Problems.Single());
    }

    [TestMethod]
    public async Task ARepeatedChange_StillChecksTheFile()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"here"}""");
        await machine.ReadAsync();
        machine.Store("""{"zone":"there"}""");

        Assert.AreEqual(SettingsResult.Undone, (await machine.ChangeAsync("zone", "here")).Result);
        Assert.AreEqual(("there", "machine"), await machine.FindAsync("zone"));
        Assert.AreEqual((2, """{"zone":"there"}"""), machine.ReadFile());
        await AssertSavedAsync(machine.ChangeAsync("zone", "there"));
        Assert.AreEqual((2, """{"zone":"there"}"""), machine.ReadFile());
    }

    [TestMethod]
    public async Task AWholeNumber_CanReplaceAnInvalidSpellingWithTheSameValue()
    {
        await using SettingsMachine machine = new(_folder);
        BootPlan plan = machine.Harness.Manager.Plan;
        ServiceEntry service = plan.Services[0];
        const string Count = """ "count": { "description": "How many.", "type": "integer", "format": "int32", "default": 1 } """;
        ServiceEntry changed = service with { Manifest = service.Manifest with { Settings = new() { [Clock] = TestSettings.Json(TestSettings.Schema(Clock, Count)) } } };
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan with { Services = [changed, .. plan.Services[1..]] }, manager.Policy));

        machine.Store("""{"count":3.0}""");
        Assert.AreEqual(("1", "default"), await machine.FindAsync("count"));
        Assert.AreEqual("{}", await machine.StartAsync());
        await AssertSavedAsync(machine.ChangeAsync("count", 3));
        Assert.AreEqual(("3", "machine"), await machine.FindAsync("count"));
        Assert.AreEqual("""{"count":3}""", machine.Harness.Launcher.Last(Clock).StartSettings![Clock]);
    }

    [TestMethod]
    public async Task DamagedFile_IsAProblemOfTheGroup()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"new"}""");
        File.WriteAllText(Path.Combine(machine.Root, Clock, "main.json"), "{");
        SettingsState state = await machine.ReadAsync();
        SettingProblem problem = state.Problems.Single();
        Assert.AreEqual(string.Empty, problem.Path);
        Assert.IsFalse(string.IsNullOrEmpty(problem.Text));
        Assert.AreEqual((true, false), (state.IsUncertain, state.IsReadOnly), "A change writes a new file.");
    }

    /// <summary>A version that the PC has deployed is gone after the next start, and nobody has checked whose it is.</summary>
    [TestMethod]
    public async Task DeployedVersion_ChangesNoFile()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"installed"}""");
        machine.Owner = new SettingsOwner("image", IsTemporary: true);
        Assert.AreEqual(("installed", "machine"), await machine.FindAsync("zone"));
        JsonRpcException exception = await RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.ChangeAsync("zone", "new"));
        Assert.StartsWith("The version of sample.clock that runs was deployed from the PC", exception.Message);
        SettingsState state = await machine.ReadAsync();
        Assert.AreEqual((true, exception.Message), (state.IsReadOnly, state.Notice));

        // Another service with the same name does not get what the first one had.
        machine.Owner = new SettingsOwner(null, IsTemporary: true);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        machine.Owner = new SettingsOwner("nuget.org/Somebody", IsTemporary: false);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        machine.Owner = new SettingsOwner("image", IsTemporary: false);
        Assert.AreEqual(("installed", "machine"), await machine.FindAsync("zone"));
        Assert.IsFalse((await machine.ReadAsync()).IsReadOnly);
    }

    [TestMethod]
    public async Task AnUninstalledService_DoesNotGetValuesFromTheKernel()
    {
        await using SettingsMachine machine = new(_folder, "{}", new BootSetting(Clock, "zone", "kernel"));
        machine.Owner = new SettingsOwner(null, IsTemporary: true);
        Assert.AreEqual("{}", await machine.StartAsync());
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        Assert.IsEmpty(machine.Checks);
    }

    [TestMethod]
    public async Task AnotherVersionOfTheService_HasItsOwnGroup()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"stored","place":"here"}""");
        BootPlan plan = machine.Harness.Manager.Plan;
        ServiceEntry service = plan.Services[0];
        ServiceEntry changed = service with { Path = "other", Manifest = service.Manifest with { Settings = new() { [Clock] = TestSettings.Json(TestSettings.Schema(Clock, TestSettings.Place)) } } };
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan with { Services = [changed, .. plan.Services[1..]] }, manager.Policy));

        // The other copy of the system can still have the setting, so it stays in the file.
        SettingsState state = await machine.ReadAsync();
        Assert.AreEqual(new SettingValue("place", "\"here\"", "machine"), state.Values.Single());
        Assert.AreEqual(new SettingProblem("zone", "What this machine sets does not count: There is no such setting."), state.Problems.Single());
        Assert.AreEqual("""{"place":"here"}""", await machine.StartAsync());
    }

    [TestMethod]
    public async Task Delete_ForgetsTheValues()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"new"}""");
        Assert.AreEqual(("new", "machine"), await machine.FindAsync("zone"));
        Assert.IsTrue(await machine.RunAsync(static settings => settings.DeleteAsync(Clock)));
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        Assert.IsFalse(await machine.RunAsync(static settings => settings.DeleteAsync(Clock)));
    }

    /// <summary>Programs without the right to read the settings can read the log, such as the dashboard.</summary>
    [TestMethod]
    public async Task Log_TellsWhoHasChangedWhat_ButNoValueAndNoKey()
    {
        const string Value = "7c1e0b52", Other = "e94fa3d6";
        using var logs = new TestLog();
        await using SettingsMachine machine = new(_folder, $$"""{ "place": "{{Other}}" }""", new BootSetting(Clock, "nothing", Value), new BootSetting(Clock, $"cards/{Card}/address", Value), new BootSetting(Clock, "zone", Value + new string('x', 20)));
        await machine.StartAsync();
        await AssertSavedAsync(machine.ChangeAsync("zone", Value));
        await AssertSavedAsync(machine.ChangeAsync("zone", null));
        await AssertSavedAsync(machine.ChangeAsync($"cards/{OtherCard}/address", "10.0.0.2/8"));
        await machine.StopAsync();
        machine.Check = static (_, _) => [new SettingProblem("place", $"This is {Other}."), new SettingProblem($"cards/{OtherCard}", "This is 10.0.0.2/8.")];
        await machine.StartAsync();

        // Each start of a process tells again what does not count.
        string[] messages = [.. logs.Entries.Select(static entry => entry.Message).Where(static message => message.Contains("What ") || message.Contains(" changes ") || message.StartsWith("The settings of ")).Distinct()];
        CollectionAssert.AreEqual(new[]
        {
            "What the kernel command line sets for 'nothing' of sample.clock does not count. There is no such setting. There are: zone, place, cards.",
            "What the kernel command line sets for 'cards' of sample.clock does not count. This must be the IPv4 address of a machine with the length of its prefix, such as 192.168.1.50/24.",
            "What the kernel command line sets for 'zone' of sample.clock does not count. This must have at most 20 characters.",
            "sample.editor changes 'zone' of sample.clock.",
            "The settings of sample.clock are saved.",
            "sample.editor changes 'cards' of sample.clock.",
            "What the image sets for 'place' of sample.clock does not count. The service refuses it.",
            "What this machine sets for 'cards' of sample.clock does not count. The service refuses it.",
        }, messages);
        foreach (string secret in new[] { Value, Other, Card, OtherCard, "10.0.0.2" }) Assert.DoesNotContain(secret, SystemLog.FormatRecent());
    }

    [TestMethod]
    public async Task AServiceCannotRemoveTwoLayersOfOneEntryInOneAnswer()
    {
        const string Image = $$"""{ "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image);
        machine.Store($$"""{"cards":{"{{Card}}":{"address":"10.0.0.2/8"} } }""");
        machine.Check = static (_, values) => values.Contains("10.0.0.2/8", StringComparison.Ordinal)
            ? [new("cards", "The dictionary is wrong."), new($"cards/{Card}/address", "The entry is wrong.")]
            : [];
        Assert.Contains("10.0.0.1/8", await machine.StartAsync());
        Assert.HasCount(2, machine.Checks);
    }

    [TestMethod]
    public async Task AnEmptyDictionary_DoesNotCostACheckOrBlameTheWrongSource()
    {
        const string Image = $$"""{ "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image);
        machine.Store("""{"cards":{}}""");
        machine.Check = static (_, _) => [new SettingProblem("cards", "The dictionary is wrong.")];
        Assert.AreEqual("{}", await machine.StartAsync());
        Assert.HasCount(1, machine.Checks);
        Assert.AreEqual(new SettingProblem("cards", "What the image sets does not count: The dictionary is wrong."), (await machine.ReadAsync()).Problems.Single());
    }

    [TestMethod]
    public async Task ProblemsOfAllSourcesTogether_HaveALimit()
    {
        BootSetting[] wrong = [.. Enumerable.Range(1, SettingProblems.MaxCount + 3).Select(i => new BootSetting(Clock, $"unknown{i}", "value"))];
        await using SettingsMachine machine = new(_folder, "{}", wrong);
        machine.Store("""{"zone":"here"}""");
        machine.Check = static (_, _) => [new SettingProblem("zone", new string('x', 500))];
        Assert.AreEqual("{}", await machine.StartAsync());
        SettingProblem[] problems = (await machine.ReadAsync()).Problems;
        Assert.HasCount(SettingProblems.MaxCount, problems);
        Assert.IsTrue(problems.All(static problem => problem.Text.Length <= SettingProblems.MaxTextLength));
        Assert.Contains(static problem => problem.Path == "zone", problems, "What the service says comes first.");
    }

    [TestMethod]
    public async Task KernelParameterForNoService_IsInTheLogOnce()
    {
        const string Value = "7c1e0b52";
        using var logs = new TestLog();
        await using SettingsMachine machine = new(_folder, "{}", hasDisplay: true,
        [
            new BootSetting("sample.nobody", $"cards/{Card}/address", Value), new BootSetting("sample.nobody", $"cards/{OtherCard}/address", Value),
            new BootSetting($"{Clock}.sound", "volume", Value), new BootSetting(Clock, "zone", "Asia/Tokyo"),
        ]);
        await machine.StartAsync();

        CollectionAssert.AreEqual(new[]
        {
            "The kernel parameter 'melody.set=sample.nobody:cards' has no effect. No service of this machine has the settings 'sample.nobody'.",
            "The kernel parameter 'melody.set=sample.clock.sound:volume' has no effect. No service of this machine has the settings 'sample.clock.sound'.",
        }, logs.Entries.Select(static entry => entry.Message).Where(static message => message.Contains("kernel")).ToArray());
        Assert.AreEqual(("Asia/Tokyo", "command-line"), await machine.FindAsync("zone"));
        foreach (string secret in new[] { Value, Card, OtherCard }) Assert.DoesNotContain(secret, SystemLog.FormatRecent());
    }
}
