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

namespace XenoAtom.Melody.System.Tests;

/// <summary>The settings of the services: which value wins, what a process checks before its start, and what a change does.</summary>
[TestClass]
public sealed class SettingsManagerTests
{
    private const string Clock = "sample.clock", Display = "sample.clock.display";
    private const string Card = "52:54:00:12:34:56", OtherCard = "52:54:00:12:34:57", ThirdCard = "52:54:00:12:34:58";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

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
            Assert.AreEqual(Clock, await machine.ChangeAsync("zone", "machine"));
            Assert.AreEqual(("machine", "machine"), await machine.FindAsync("zone"));
            Assert.AreEqual("""{"zone":"machine","place":"image"}""", await machine.StartAsync());
        }

        await using (SettingsMachine machine = new(_folder, Image, new BootSetting(Clock, "zone", "kernel")))
        {
            Assert.AreEqual(("kernel", "command-line"), await machine.FindAsync("zone"));
            Assert.AreEqual("""{"zone":"kernel","place":"image"}""", await machine.StartAsync());

            // It is saved for the next start without this command line, and the service does not have to start again.
            Assert.IsNull(await machine.ChangeAsync("zone", "later"));
            Assert.AreEqual(("kernel", "command-line"), await machine.FindAsync("zone"));
        }

        await using (SettingsMachine machine = new(_folder, Image))
        {
            Assert.AreEqual(("later", "machine"), await machine.FindAsync("zone"));
            Assert.AreEqual(Clock, await machine.ChangeAsync("zone", null));
            Assert.AreEqual(("image", "image"), await machine.FindAsync("zone"));

            // Somebody has set it, so it stays when the image changes.
            Assert.IsNull(await machine.ChangeAsync("zone", "image"));
            Assert.AreEqual(("image", "machine"), await machine.FindAsync("zone"));
        }
    }

    /// <summary>The wrong value stays in the file, and the client sees why it does not count.</summary>
    [TestMethod]
    public async Task StoredEntryThatTheServiceRefuses_LeavesTheOneOfTheImage()
    {
        const string Image = $$"""{ "zone": "image", "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image);
        await machine.ChangeAsync($"cards/{Card}/address", "10.0.0.2/8");
        await machine.ChangeAsync($"cards/{Card}/gateway", "10.0.0.2");
        await machine.ChangeAsync("place", "here");
        machine.Check = static (_, values) => values.Contains("gateway")
            ? [new SettingProblem($"cards/{Card}/gateway", "This is the machine itself."), new SettingProblem($"cards/{Card}", "The card is wrong.")]
            : [];

        Assert.AreEqual($$$$"""{"zone":"image","place":"here","cards":{"{{{{Card}}}}":{"address":"10.0.0.1/8"}}}""", await machine.StartAsync());
        Assert.HasCount(2, machine.Checks);
        ServiceSetting[] settings = await machine.ListAsync();
        Assert.AreEqual(new ServiceSetting($"cards/{Card}/address", "10.0.0.1/8", "image", "The address."), settings.Single(static setting => setting.Name.EndsWith("address")));
        Assert.AreEqual(new ServiceSetting($"cards/{Card}/gateway", null, "default", "The router.", "What this machine sets does not count: This is the machine itself."), settings.Single(static setting => setting.Name.EndsWith("gateway")));
        Assert.AreEqual("What this machine sets does not count: The card is wrong.", settings.Single(static setting => setting.Name == $"cards/{Card}").Problem);
        Assert.AreEqual($"cards/{Card}/gateway: This is the machine itself. cards/{Card}: The card is wrong.", machine.Settings.FindRefusal(Clock, $"cards/{Card}/address"));
        Assert.IsNull(machine.Settings.FindRefusal(Clock, "zone"));
        Assert.IsNull(machine.Settings.FindRefusal(Clock, $"cards/{OtherCard}/address"));

        // The next process checks the file again, and a correction counts.
        await machine.StopAsync();
        machine.Check = static (_, _) => [];
        Assert.Contains("10.0.0.2/8", await machine.StartAsync());
        Assert.IsTrue((await machine.ListAsync()).All(static setting => setting.Problem is null));
    }

    [TestMethod]
    public async Task ServiceThatRefusesEverything_StartsWithItsDefaults()
    {
        const string Image = $$"""{ "zone": "image", "place": "image", "cards": { "{{Card}}": { "address": "10.0.0.1/8" }, "{{OtherCard}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image, new BootSetting(Clock, "zone", "kernel"));
        await machine.ChangeAsync("place", "here");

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

        // When each answer names another setting, the attempts have an end.
        await machine.StopAsync();
        machine.Checks.Clear();
        machine.Check = static (_, values) => [new SettingProblem(values.Contains("zone") ? "zone" : values.Contains("place") ? "place" : "cards", "Not like this.")];
        Assert.AreEqual("{}", await machine.StartAsync());
        Assert.HasCount(SettingsManager.MaxChecks, machine.Checks);
        ServiceSetting all = (await machine.ListAsync())[^1];
        Assert.AreEqual((string.Empty, "What the image sets does not count: The service refuses these values too."), (all.Name, all.Problem));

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
        await machine.ListAsync();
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
        await machine.ListAsync();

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
        await machine.ListAsync();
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
    public async Task ErrorOfTheCheck_DoesNotGoToTheLog()
    {
        using var logs = new TestLog();
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ListAsync();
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
        Assert.IsNotNull((await machine.ListAsync())[^1].Problem);
    }

    [TestMethod]
    public async Task StopDuringTheCheck_StartsNothing()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ListAsync();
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
        await machine.ListAsync();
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
    public async Task ChangeDuringTheCheck_Counts()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "image" }""");
        await machine.ListAsync();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Prepare = process => process.OnCheckSettings = (_, _) => answer.Task;
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        Assert.AreEqual(Clock, await machine.ChangeAsync("zone", "new"));

        // The answer is about the old values.
        await machine.Harness.ProcessAsync(Clock, _ => answer.SetResult([new SettingProblem("zone", "Not this one.")]));
        Assert.AreEqual(("new", "machine"), await machine.FindAsync("zone"));
        await machine.StopAsync();
    }

    [TestMethod]
    public async Task WrongNamesAndValues_ChangeNothing()
    {
        await using SettingsMachine machine = new(_folder, $$"""{ "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""", hasDisplay: true);
        await RefusedAsync("sample.nobody", "zone", "x", JsonRpcErrorCodes.NotFound, "No service of this machine has the settings 'sample.nobody'.");
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.RunAsync(settings => settings.ListSettingsAsync("sample.nobody")))).Code);
        await RefusedAsync(Clock, "nothing", "x", JsonRpcErrorCodes.NotFound, "sample.clock: nothing: There is no such setting. There are: zone, place, cards.");
        await RefusedAsync(Clock, "nothing", null, JsonRpcErrorCodes.NotFound, "sample.clock: nothing: There is no such setting.");
        await RefusedAsync(Clock, "zone", new string('x', 21), JsonRpcErrorCodes.InvalidParams, "sample.clock: zone: This must have at most 20 characters.");
        await RefusedAsync(Clock, $"cards/{OtherCard}/gateway", "10.0.0.9", JsonRpcErrorCodes.InvalidParams, $"sample.clock: cards/{OtherCard}/address: This is missing.");
        await RefusedAsync(Clock, $"cards/{Card}/address", null, JsonRpcErrorCodes.InvalidParams, "An entry comes from one place as a whole.");
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "state")));

        async Task RefusedAsync(string group, string path, string? value, int code, string message)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync(path, value, group));
            Assert.AreEqual(code, exception.Code);
            Assert.StartsWith(message, exception.Message[(message.StartsWith("An entry") ? exception.Message.IndexOf("An entry") : 0)..]);
        }
    }

    [TestMethod]
    public async Task EntriesOfAllSourcesTogether_HaveALimit()
    {
        const string Image = $$"""{ "cards": { "{{Card}}": { "address": "10.0.0.1/8" }, "{{OtherCard}}": { "address": "10.0.0.2/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image);
        await machine.ChangeAsync($"cards/{ThirdCard}/address", "10.0.0.3/8");
        ServiceSetting[] settings = await machine.ListAsync();
        Assert.AreEqual("What this machine sets does not count: This can have at most 2 entries.", settings.Single(static setting => setting.Name == "cards").Problem);
        Assert.HasCount(2, JsonNode.Parse(await machine.StartAsync())!["cards"]!.AsObject());
    }

    [TestMethod]
    public async Task ValuesThatDoNotFitIntoAMessage_AreRefused()
    {
        // Each quotation mark is an escape in the message.
        string half = new('"', 5000);
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        await machine.ChangeAsync("place", half);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync("place", half, Display));
        Assert.AreEqual((JsonRpcErrorCodes.InvalidParams, "With this value, the settings of sample.clock would not fit into the 49152 bytes that a service can get at its start."), (exception.Code, exception.Message));

        // Another version of Melody can have saved them.
        new SettingsStore(machine.Root, TimeProvider.System).Save(Clock, Display, "image", new JsonObject { ["place"] = half + "\"" }, new SettingsAuthor("test"), []);
        await using SettingsMachine later = new(_folder, hasDisplay: true);
        Assert.Contains("\\u0022", await later.StartAsync());
        Assert.AreEqual("{}", later.Harness.Launcher.Last(Clock).StartSettings![Display]);
        Assert.StartsWith("What this machine sets does not count: All settings of the service together", (await later.ListAsync(Display))[^1].Problem!);
    }

    [TestMethod]
    public async Task GroupNamesAndQuotes_CountTowardsTheMessageLimit()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        int overhead = SettingsChecker.GetSizeInMessage(new JsonObject { ["place"] = "" });
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync("place", new string('x', SettingsChecker.MaxBytes - overhead - 2)));
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, error.Code);
    }

    [TestMethod]
    public async Task ValueThatCannotBeSaved_DoesNotCount()
    {
        await using SettingsMachine machine = new(_folder);
        File.WriteAllText(Path.Combine(_folder, "state"), "This is not a folder.");
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync("zone", "new"));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
        Assert.StartsWith("The setting was not saved: ", exception.Message);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));

        // The next change is not blocked by the one that failed.
        File.Delete(Path.Combine(_folder, "state"));
        Assert.AreEqual(Clock, await machine.ChangeAsync("zone", "new"));
        Assert.AreEqual(("new", "machine"), await machine.FindAsync("zone"));
    }

    [TestMethod]
    public async Task AReplacedFile_DoesNotLoseWhatTheOtherCopyHasWritten()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.ChangeAsync("zone", "here");
        string path = Path.Combine(machine.Root, Clock, "main.json");
        JsonNode file = JsonNode.Parse(File.ReadAllBytes(path))!;
        file["values"]!["new"] = 42;
        File.WriteAllText(path, file.ToJsonString());

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync("place", "there"));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
        Assert.AreEqual(file.ToJsonString(), File.ReadAllText(path));
        Assert.AreEqual(Clock, await machine.ChangeAsync("place", "there"));
        Assert.AreEqual(42, JsonNode.Parse(File.ReadAllBytes(path))!["values"]!["new"]!.GetValue<int>());
    }

    [TestMethod]
    public async Task ADeploymentDuringTheFirstRead_StopsTheChange()
    {
        await using SettingsMachine machine = new(_folder);
        var settings = new SettingsManager(machine.Harness.Manager, machine.Gate, FindOwner, [], new SettingsStore(machine.Root, TimeProvider.System), machine.Root + ".json", machine.Harness.Time);
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.RunAsync(_ => settings.ChangeSettingAsync(Clock, "zone", "here", new SettingsAuthor("test"), CancellationToken.None)));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, error.Code);
        Assert.IsFalse(Directory.Exists(machine.Root));

        // The first lookup sees the installed service. By the time the file has been read the PC has deployed a version.
        SettingsOwner FindOwner(string service)
        {
            SettingsOwner owner = machine.Owner;
            machine.Owner = owner with { IsTemporary = true };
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
        var store = new SettingsStore(machine.Root, TimeProvider.System, step =>
        {
            if (step != SettingsSaveStep.Written) return;
            manager.Loop.InvokeAsync(() =>
            {
                manager.ChangePlan(after, manager.Policy);
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        });
        var settings = new SettingsManager(manager, machine.Gate, _ => machine.Owner, [], store, machine.Root + ".json", machine.Harness.Time);

        string? restart = await machine.RunAsync(_ => settings.ChangeSettingAsync(Clock, "zone", "here", new SettingsAuthor("test"), CancellationToken.None));
        Assert.IsNull(restart);
        Assert.AreEqual("here", store.Load(Clock, Clock, "image").Current!.Values["zone"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task AFailedSave_DoesNotForgetWhatTheServiceRefusedInAnotherGroup()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        await machine.ChangeAsync("zone", "here");
        machine.Check = static (_, _) => [new SettingProblem("zone", "This zone is not available.")];
        Assert.AreEqual("{}", await machine.StartAsync());

        var store = new SettingsStore(machine.Root, TimeProvider.System);
        store.Save(Clock, Display, "image", new JsonObject { ["place"] = "elsewhere" }, new SettingsAuthor("test"), []);
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync("place", "there", Display));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, error.Code);
        Assert.AreEqual("elsewhere", (await machine.ListAsync(Display)).Single().Value);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        Assert.AreEqual("zone: This zone is not available.", machine.Settings.FindRefusal(Clock, "zone"));
    }

    [TestMethod]
    public async Task ARepeatedChange_StillChecksTheFile()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.ChangeAsync("zone", "here");
        var store = new SettingsStore(machine.Root, TimeProvider.System);
        store.Save(Clock, Clock, "image", new JsonObject { ["zone"] = "there" }, new SettingsAuthor("test"), []);

        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync("zone", "here"));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, error.Code);
        Assert.AreEqual(("there", "machine"), await machine.FindAsync("zone"));
        Assert.AreEqual(2, store.Load(Clock, Clock, "image").Current!.Revision);
        Assert.IsNull(await machine.ChangeAsync("zone", "there"));
        Assert.AreEqual(2, store.Load(Clock, Clock, "image").Current!.Revision);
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

        var store = new SettingsStore(machine.Root, TimeProvider.System);
        store.Save(Clock, Clock, "image", JsonNode.Parse("""{"count":3.0}""")!.AsObject(), new SettingsAuthor("test"), []);
        Assert.AreEqual(("1", "default"), await machine.FindAsync("count"));
        Assert.AreEqual(Clock, await machine.ChangeAsync("count", "3"));
        Assert.AreEqual(("3", "machine"), await machine.FindAsync("count"));
        Assert.AreEqual("""{"count":3}""", await machine.StartAsync());
    }

    [TestMethod]
    public async Task DamagedFile_IsAProblemOfTheGroup()
    {
        await using (SettingsMachine machine = new(_folder)) await machine.ChangeAsync("zone", "new");
        File.WriteAllText(Path.Combine(_folder, "state", "settings", Clock, "main.json"), "{");
        await using SettingsMachine later = new(_folder);
        ServiceSetting last = (await later.ListAsync())[^1];
        Assert.AreEqual((string.Empty, "machine"), (last.Name, last.Source));
        Assert.IsFalse(string.IsNullOrEmpty(last.Problem));
    }

    /// <summary>A version that the PC has deployed is gone after the next start, and nobody has checked whose it is.</summary>
    [TestMethod]
    public async Task DeployedVersion_ChangesNoFile()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.ChangeAsync("zone", "installed");
        machine.Owner = new SettingsOwner("image", IsTemporary: true);
        Assert.AreEqual(("installed", "machine"), await machine.FindAsync("zone"));
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.ChangeAsync("zone", "new"));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
        Assert.StartsWith("The version of sample.clock that runs was deployed from the PC", exception.Message);

        // Another service with the same name does not get what the first one had.
        machine.Owner = new SettingsOwner(null, IsTemporary: true);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        machine.Owner = new SettingsOwner("nuget.org/Somebody", IsTemporary: false);
        Assert.AreEqual(("UTC", "default"), await machine.FindAsync("zone"));
        machine.Owner = new SettingsOwner("image", IsTemporary: false);
        Assert.AreEqual(("installed", "machine"), await machine.FindAsync("zone"));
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
        await machine.ChangeAsync("zone", "stored");
        await machine.ChangeAsync("place", "here");
        BootPlan plan = machine.Harness.Manager.Plan;
        ServiceEntry service = plan.Services[0];
        ServiceEntry changed = service with { Path = "other", Manifest = service.Manifest with { Settings = new() { [Clock] = TestSettings.Json(TestSettings.Schema(Clock, TestSettings.Place)) } } };
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan with { Services = [changed, .. plan.Services[1..]] }, manager.Policy));

        // The other copy of the system can still have the setting, so it stays in the file.
        ServiceSetting[] settings = await machine.ListAsync();
        Assert.AreEqual(new ServiceSetting("place", "here", "machine", "Where it is."), settings[0]);
        Assert.AreEqual(new ServiceSetting("zone", null, "machine", "The settings.", "What this machine sets does not count: There is no such setting."), settings[1]);
        Assert.AreEqual("""{"place":"here"}""", await machine.StartAsync());
    }

    [TestMethod]
    public async Task Delete_ForgetsTheValues()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.ChangeAsync("zone", "new");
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
        await machine.ChangeAsync("zone", Value);
        await machine.ChangeAsync("zone", null);
        await machine.ChangeAsync($"cards/{OtherCard}/address", "10.0.0.2/8");
        machine.Check = static (_, _) => [new SettingProblem("place", $"This is {Other}."), new SettingProblem($"cards/{OtherCard}", "This is 10.0.0.2/8.")];
        await machine.StartAsync();

        string[] messages = [.. logs.Entries.Select(static entry => entry.Message).Where(static message => message.Contains("What ") || message.StartsWith("test "))];
        CollectionAssert.AreEqual(new[]
        {
            "test sets 'zone' of sample.clock.",
            "test removes what this machine sets for 'zone' of sample.clock.",
            "test sets 'cards' of sample.clock.",
            "What the kernel command line sets for 'nothing' of sample.clock does not count. There is no such setting. There are: zone, place, cards.",
            "What the kernel command line sets for 'cards' of sample.clock does not count. This must be the IPv4 address of a machine with the length of its prefix, such as 192.168.1.50/24.",
            "What the kernel command line sets for 'zone' of sample.clock does not count. This must have at most 20 characters.",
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
        await machine.ChangeAsync($"cards/{Card}/address", "10.0.0.2/8");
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
        new SettingsStore(machine.Root, TimeProvider.System).Save(Clock, Clock, "image", new JsonObject { ["cards"] = new JsonObject() }, new SettingsAuthor("test"), []);
        machine.Check = static (_, _) => [new SettingProblem("cards", "The dictionary is wrong.")];
        Assert.AreEqual("{}", await machine.StartAsync());
        Assert.HasCount(1, machine.Checks);
        Assert.IsNull(machine.Settings.FindRefusal(Clock, $"cards/{Card}/address"));
        Assert.AreEqual("What the image sets does not count: The dictionary is wrong.", (await machine.ListAsync()).Single(static setting => setting.Name == "cards").Problem);
    }

    [TestMethod]
    public async Task ProblemsOfAllSourcesTogether_HaveALimit()
    {
        BootSetting[] wrong = [.. Enumerable.Range(1, SettingProblems.MaxCount + 3).Select(i => new BootSetting(Clock, $"unknown{i}", "value"))];
        await using SettingsMachine machine = new(_folder, "{}", wrong);
        await machine.ChangeAsync("zone", "here");
        machine.Check = static (_, _) => [new SettingProblem("zone", new string('x', 500))];
        Assert.AreEqual("{}", await machine.StartAsync());
        ServiceSetting[] problems = [.. (await machine.ListAsync()).Where(static setting => setting.Problem is not null)];
        Assert.HasCount(SettingProblems.MaxCount, problems);
        Assert.IsTrue(problems.All(static setting => setting.Problem!.Length <= SettingProblems.MaxTextLength));
        Assert.IsNotNull(machine.Settings.FindRefusal(Clock, "zone"));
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
