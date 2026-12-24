// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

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

/// <summary>Settings that newer ones replace, from the file to the process. The service has the settings of <see cref="ReplacedSettings"/>, where <c>x1</c> is the old name of <c>x</c>.</summary>
[TestClass]
public sealed class SettingsReplacingTests
{
    // One value for each old setting, and what the service gets for them.
    private const string Old = """{"label1":"a","servers1":["b","c"],"last1":"d","cards1":{"e":{"ip":"1"}},"other":true}""";
    private const string New = """{"other":true,"label":"a","sources":{"b":{"order":1},"c":{"order":2},"d":{"order":9}},"nets":{"e":{"address":"1"}}}""";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private SettingsMachine Create(string? machine = null, string image = "{}", BootSetting[]? commandLine = null, SettingRisk risk = SettingRisk.None, SettingsMode mode = SettingsMode.Normal)
    {
        var result = new SettingsMachine(_folder, image, commandLine: commandLine, risk: risk, members: ReplacedSettings.Members, mode: mode) { Replace = static (_, values) => Task.FromResult(ReplacedSettings.Convert(values)) };
        if (machine is not null) result.Store(machine);
        return result;
    }

    private static void AssertJson(string expected, string? actual, string? message = null) =>
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), $"{message} Expected {expected}, and got {actual}.");

    /// <summary>Gets all files of the settings with their bytes.</summary>
    private static string ReadFiles(SettingsMachine machine) =>
        string.Join('\n', Directory.GetFiles(machine.Root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(static file => $"{file} {Convert.ToHexString(File.ReadAllBytes(file))}"));

    private static string Describe(SettingsState state) => string.Join(' ', state.Values.Where(static value => value.Source != "default").Select(static value => $"{value.Path}={SettingText.Write(JsonNode.Parse(value.Value))}@{value.Source}"));

    private static string GetStartSettings(SettingsMachine machine) => machine.Harness.Launcher.Last(Clock).StartSettings![Clock];

    private static async Task<SettingsChange> ChangeAsync(SettingsMachine machine, ISettings client, params SettingEdit[] edits) => await EndAsync(machine, client, await BeginAsync(client, edits));

    private static async Task<SettingsChange> EndAsync(SettingsMachine machine, ISettings client, string id)
    {
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        return end;
    }

    private static SettingEdit Set(string path, string json) => new(path, SettingEditKind.Set, json);

    private static SettingEdit Reset(string path) => new(path, SettingEditKind.Reset);

    /// <summary>Another version of the service runs, with other settings or other code.</summary>
    private static Task UpdateAsync(SettingsMachine machine, string path, string members) => machine.Harness.RunAsync(manager =>
    {
        BootPlan plan = manager.Plan;
        ServiceEntry service = plan.Services[0];
        ServiceEntry other = service with { Path = path, Manifest = service.Manifest with { Settings = new() { [Clock] = TestSettings.Json(TestSettings.Schema(Clock, members)) } } };
        manager.ChangePlan(plan with { Services = [other, .. plan.Services[1..]] }, manager.Policy);
    });

    [TestMethod]
    public async Task OldValues_ReachTheServiceAsNewOnes_AndNoFileChanges()
    {
        await using SettingsMachine machine = Create(Old);
        string files = ReadFiles(machine);

        // No service starts only because somebody reads the settings.
        SettingsState before = await machine.ReadAsync();
        Assert.AreEqual("other=true@machine", Describe(before));
        Assert.DoesNotContain(static value => value.Path is "label" or "sources" or "nets" || value.Path.Contains('1'), before.Values);
        Assert.Contains("'label' replaces 'label1', which this machine sets. The service has not converted this yet, so the value of 'label' is known after its next start.", before.Notice!);
        Assert.Contains("'sources' replaces 'servers1' and 'last1', which this machine sets.", before.Notice!);
        Assert.IsEmpty(before.Problems);
        Assert.IsEmpty(machine.Harness.Launcher.Processes);

        AssertJson(New, await machine.StartAsync());
        Assert.HasCount(3, machine.Conversions);
        AssertJson(New, machine.Checks.Single());
        SettingsState after = await machine.ReadAsync();
        Assert.AreEqual("label=a@machine sources/b/order=1@machine sources/c/order=2@machine sources/d/order=9@machine nets/e/address=1@machine other=true@machine", Describe(after));
        Assert.Contains("'label' replaces 'label1', which this machine sets, and has the converted value.", after.Notice!);
        AssertJson(Old, after.Overrides);
        Assert.AreEqual((before.Revision, before.Overrides), (after.Revision, after.Overrides));
        Assert.AreNotEqual(before.View, after.View);
        Assert.IsEmpty(after.Problems);
        Assert.AreEqual(files, ReadFiles(machine));
    }

    /// <summary>Absent is not empty: each of these values counts, and hides the one of the weaker source.</summary>
    [TestMethod]
    [DataRow("label1", "", "label", "\"\"")]
    [DataRow("label1", "old", "label", "\"old\"", DisplayName = "The default of the old setting")]
    [DataRow("label1", "a", "label", "\"a\"")]
    [DataRow("host1", "null", "hosts", "[]")]
    [DataRow("host1", "a", "hosts", "[\"a\"]")]
    [DataRow("servers1", "[]", "sources", "{}")]
    [DataRow("servers1", "[\"a\"]", "sources", """{"a":{"order":1}}""")]
    [DataRow("last1", "null", "sources", "{}")]
    [DataRow("cards1", """{"a":{"ip":"1"}}""", "nets", """{"a":{"address":"1"}}""")]
    public async Task AnOldValue_CountsInEachSource(string old, string value, string name, string expected)
    {
        JsonNode? json = value is "null" or [not ('[' or '{'), ..] or "" ? value == "null" ? null : JsonValue.Create(value) : JsonNode.Parse(value);
        string layer = new JsonObject { [old] = json }.ToJsonString(), weaker = """{"label":"img","hosts":["img"],"sources":{"img":{}},"nets":{"img":{"address":"9"}}}""";
        var fromKernel = json is JsonObject ? new BootSetting(Clock, "cards1/a/ip", "1") : new BootSetting(Clock, old, SettingText.Write(json));
        foreach ((string source, Func<SettingsMachine> create) in new (string, Func<SettingsMachine>)[]
        {
            ("image", () => Create(image: layer)),
            ("machine", () => Create(layer, weaker)),
            ("command-line", () => Create("{}", weaker, [fromKernel])),
            ("command-line", () => Create(weaker, commandLine: [fromKernel])),
        })
        {
            await using SettingsMachine machine = create();
            JsonObject values = JsonNode.Parse(await machine.StartAsync())!.AsObject();

            // The service gets no empty dictionary, because this is what it has without one.
            AssertJson(expected, values[name]?.ToJsonString() ?? "{}", source);
            SettingsState state = await machine.ReadAsync();

            // A member of an entry that nobody has set has its default. An empty dictionary has no value at all.
            string[] sources = [.. state.Values.Where(setting => SettingPath.Parse(setting.Path)![0] == name && setting.Source != SettingsLayers.Default).Select(static setting => setting.Source).Distinct()];
            CollectionAssert.AreEqual(expected == "{}" ? [] : new[] { source }, sources);
            Assert.DoesNotContain(setting => setting.Path.StartsWith(old, StringComparison.Ordinal), state.Values);
            Assert.HasCount(1, machine.Conversions);
            if (Directory.Exists(machine.Root)) Directory.Delete(machine.Root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OnlyTheNewSettings_HaveDefaults()
    {
        await using SettingsMachine machine = Create();
        Assert.AreEqual("{}", await machine.StartAsync());
        SettingsState state = await machine.ReadAsync();
        CollectionAssert.AreEqual(new SettingValue[] { new("label", "\"new\"", "default"), new("hosts", "[]", "default"), new("other", "false", "default") }, state.Values);
        Assert.IsEmpty(machine.Conversions);
        Assert.IsEmpty(state.Problems);
        Assert.IsNull(state.Notice);
    }

    [TestMethod]
    [DataRow("image", false)]
    [DataRow("image", true)]
    [DataRow("machine", false)]
    [DataRow("machine", true)]
    [DataRow("command-line", false)]
    [DataRow("command-line", true)]
    public async Task ASourceWithNewSettings_NeedsNoConversion(string source, bool hasOld)
    {
        const string Values = """{"label":"new","hosts":["h"],"sources":{"s":{"order":3}},"nets":{"n":{"address":"2"}}}""";
        string layer = hasOld ? Values[..^1] + "," + AllOld[1..] : Values;
        BootSetting[] kernel = [new(Clock, "label", "new"), new(Clock, "hosts", "h"), new(Clock, "sources/s/order", "3"), new(Clock, "nets/n/address", "2")];
        if (hasOld) kernel = [.. kernel, .. OldKernelSettings()];
        await using SettingsMachine machine = source switch
        {
            "image" => Create(image: layer),
            "machine" => Create(layer),
            _ => Create(commandLine: kernel),
        };
        AssertJson(Values, await machine.StartAsync());
        SettingsState state = await machine.ReadAsync();
        Assert.AreEqual($"label=new@{source} hosts=h@{source} sources/s/order=3@{source} nets/n/address=2@{source}", Describe(state));
        Assert.IsEmpty(machine.Conversions);
        Assert.IsEmpty(state.Problems);
        if (!hasOld) Assert.IsNull(state.Notice);
        else foreach (string old in new[] { "label1", "host1", "servers1", "last1", "cards1" }) Assert.Contains($"'{old}'", state.Notice!);
    }

    [TestMethod]
    public async Task TheKernelWarning_NamesSettingsButNotEntriesOrValues()
    {
        using var logs = new TestLog();
        await using SettingsMachine machine = Create(commandLine: [new(Clock, "cards1/private-key/ip", "private-value")]);
        await machine.StartAsync();
        string[] messages = [.. logs.Entries.Select(static entry => entry.Message)];
        Assert.Contains("'cards1' of sample.clock, which the kernel command line sets, is an old setting. Use 'nets' there instead.", messages);
        Assert.DoesNotContain(static message => message.Contains("private-key", StringComparison.Ordinal) || message.Contains("private-value", StringComparison.Ordinal), messages);
    }

    private static BootSetting[] OldKernelSettings() =>
        [new(Clock, "label1", "a"), new(Clock, "host1", "b"), new(Clock, "servers1", "c"), new(Clock, "last1", "d"), new(Clock, "cards1/e/ip", "1")];

    private const string AllOld = """{"label1":"a","host1":"b","servers1":["c"],"last1":"d","cards1":{"e":{"ip":"1"}}}""";
    private const string AllConverted = """{"label":"a","hosts":["b"],"sources":{"c":{"order":1},"d":{"order":9}},"nets":{"e":{"address":"1"}}}""";

    [TestMethod]
    [DataRow("image")]
    [DataRow("machine")]
    [DataRow("command-line")]
    public async Task FailedConversions_LeaveTheWeakerValuesAlone(string source)
    {
        const string Weaker = """{"label":"w","hosts":["w"],"sources":{"w":{}},"nets":{"w":{"address":"2"}}}""";
        await using SettingsMachine machine = source switch
        {
            "image" => Create(image: AllOld),
            "machine" => Create(AllOld, Weaker),
            _ => Create(Weaker, commandLine: OldKernelSettings()),
        };
        machine.Replace = static (_, _) => Task.FromResult("""{"other":true}""");
        string files = Directory.Exists(machine.Root) ? ReadFiles(machine) : "";
        AssertJson(source == "image" ? "{}" : Weaker, await machine.StartAsync());
        SettingsState state = await machine.ReadAsync();
        CollectionAssert.AreEquivalent(new[] { "label1", "host1", "servers1", "last1", "cards1" }, state.Problems.Select(static problem => problem.Path).ToArray());
        Assert.AreEqual(source switch { "image" => "default", "machine" => "image", _ => "machine" }, state.Values.Single(static item => item.Path == "label").Source);
        Assert.HasCount(4, machine.Conversions);
        Assert.AreEqual(files, Directory.Exists(machine.Root) ? ReadFiles(machine) : "");
    }

    [TestMethod]
    public async Task WithoutAnOldValue_NothingIsConverted()
    {
        // A program that was built before does not even have the method.
        const string values = """{"label":"a","sources":{"b":{}}}""";
        await using SettingsMachine machine = new(_folder, members: ReplacedSettings.Members);
        machine.Store(values);
        Assert.AreEqual("""{"label":"a","sources":{"b":{}}}""", await machine.StartAsync());
        Assert.IsEmpty(machine.Conversions);
        SettingsState state = await machine.ReadAsync();
        Assert.IsNull(state.Notice);
        Assert.IsEmpty(state.Problems);
    }

    [TestMethod]
    public async Task AnOldValueBesideTheNewOne_IsIgnored()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","label":"b","servers1":["c"],"sources":{}}""");
        Assert.AreEqual("""{"label":"b"}""", await machine.StartAsync());
        Assert.IsEmpty(machine.Conversions);
        SettingsState state = await machine.ReadAsync();
        Assert.AreEqual("'label1', which this machine sets, has no effect, because 'label' is set there too. 'servers1', which this machine sets, has no effect, because 'sources' is set there too.", state.Notice);
        Assert.IsEmpty(state.Problems);
    }

    [TestMethod]
    public async Task TheSameValues_AreConvertedOnce()
    {
        await using (SettingsMachine machine = Create("""{"servers1":["a"]}"""))
        {
            string first = await machine.StartAsync();
            await machine.StopAsync();
            Assert.AreEqual(first, await machine.StartAsync());
            Assert.HasCount(1, machine.Conversions);

            // A change of something else keeps the result too.
            await ChangeAsync(machine, machine.OpenEditor(), Set("other", "true"));
            AssertJson("""{"other":true,"sources":{"a":{"order":1}}}""", GetStartSettings(machine));
            Assert.HasCount(1, machine.Conversions);

            // Another version of the program can have another conversion.
            await machine.StopAsync();
            await UpdateAsync(machine, "other", ReplacedSettings.Members);
            await machine.StartAsync();
            Assert.HasCount(2, machine.Conversions);
        }

        // Nothing has written the result.
        await using SettingsMachine next = Create();
        AssertJson("""{"other":true,"sources":{"a":{"order":1}}}""", await next.StartAsync());
        Assert.HasCount(1, next.Conversions);
    }

    [TestMethod]
    [DataRow(null, JsonRpcErrorCodes.InternalError, "The service could not convert this to 'sources'. Its log can have more.")]
    [DataRow(null, JsonRpcErrorCodes.MethodNotFound, "The program has no conversion to 'sources'.")]
    [DataRow(null, JsonRpcErrorCodes.NotFound, "The program has no conversion to 'sources'.")]
    [DataRow(null, JsonRpcErrorCodes.Exhausted, "The service could not convert this to 'sources'. Its log can have more.")]
    [DataRow("no", 0, "The service has not converted this to 'sources'.")]
    [DataRow("""{"label":"b"}""", 0, "The service has not converted this to 'sources'.")]
    [DataRow("""{"sources":{"secret":{"order":"x"}},"label":"b"}""", 0, "The service has converted this to something that 'sources' cannot have. This must be a whole number.")]
    public async Task AFailedConversion_CostsOnlyItsSource(string? answer, int code, string expected)
    {
        const string values = """{"servers1":["secret"],"last1":null,"other":true}""";
        using var logs = new TestLog();
        await using SettingsMachine machine = Create(values, """{"servers1":["image"],"label":"i"}""");
        string files = ReadFiles(machine);
        machine.Replace = (_, old) => !old.Contains("secret", StringComparison.Ordinal) ? Task.FromResult(ReplacedSettings.Convert(old))
            : answer is null ? throw new JsonRpcException(code, "private-text of secret") : Task.FromResult(answer);

        // The value of the image needs a conversion too, and this one works.
        AssertJson("""{"label":"i","other":true,"sources":{"image":{"order":1}}}""", await machine.StartAsync());
        Assert.HasCount(2, machine.Conversions);
        SettingsState state = await machine.ReadAsync();
        CollectionAssert.AreEquivalent(new SettingProblem[] { new("servers1", $"What this machine sets does not count: {expected}"), new("last1", $"What this machine sets does not count: {expected}") }, state.Problems);
        Assert.Contains("'sources' replaces 'servers1', which the image sets, and has the converted value.", state.Notice!);
        AssertJson(values, state.Overrides);
        Assert.AreEqual(files, ReadFiles(machine));

        // The next start does not try it again.
        await machine.StopAsync();
        await machine.StartAsync();
        Assert.HasCount(2, machine.Conversions);
        string[] messages = [.. logs.Entries.Select(static entry => entry.Message)];
        Assert.Contains($"What this machine sets for 'servers1' of sample.clock does not count. {expected}", messages);
        Assert.Contains("'servers1' of sample.clock, which the image sets, is an old setting. Use 'sources' there instead.", messages);
        foreach (string message in messages)
        {
            Assert.DoesNotContain("secret", message);
            Assert.DoesNotContain("private-text", message);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AProcessThatHangsOrEnds_StartsAgainWithoutTheOldValue(bool ends)
    {
        await using SettingsMachine machine = Create("""{"servers1":["bad"],"label1":"a","other":true}""");
        await machine.ReadAsync();
        machine.Replace = (process, old) =>
        {
            if (!old.Contains("bad", StringComparison.Ordinal)) return Task.FromResult(ReplacedSettings.Convert(old));
            if (ends) process.End(signal: 11);
            return ends ? Task.FromException<string>(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection has ended.")) : new TaskCompletionSource<string>().Task;
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        if (!ends)
        {
            await machine.Harness.AdvanceAsync(4.9);
            Assert.AreEqual(ServiceState.Starting, await machine.Harness.GetStateAsync(Clock));
            await machine.Harness.AdvanceAsync(0.2);
        }
        await machine.Harness.AdvanceAsync(2);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        AssertJson("""{"label":"a","other":true}""", GetStartSettings(machine));
        string expected = ends ? "The service has ended while it converted this to 'sources'." : "The service has not converted this to 'sources' within 5 seconds.";
        Assert.AreEqual(new SettingProblem("servers1", $"What this machine sets does not count: {expected}"), (await machine.ReadAsync()).Problems.Single());
        await machine.StopAsync();
    }

    /// <summary>The manager gives a service up after some failures in a short time. It has to start before that, whatever its conversions do.</summary>
    [TestMethod]
    public async Task AServiceWhoseConversionsAllEndIt_StillStarts()
    {
        await using SettingsMachine machine = Create("""{"label1":"earlier"}""");
        machine.Store("""{"servers1":["a"],"label1":"a","host1":"a","cards1":{"a":{"ip":"1"}},"other":true}""");
        await machine.ReadAsync();
        machine.Replace = static (process, _) =>
        {
            process.End(signal: 11);
            return Task.FromException<string>(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection has ended."));
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        for (int i = 0; i < 30 && await machine.Harness.GetStateAsync(Clock) != ServiceState.Ready; i++) await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
        Assert.HasCount(SettingsManager.MaxLostProcesses, machine.Conversions);
        Assert.AreEqual("""{"other":true}""", GetStartSettings(machine));
        Assert.HasCount(4, (await machine.ReadAsync()).Problems);

        // A client cannot make the next process try another old value either.
        ISettings client = machine.OpenEditor();
        SettingProblem[] problems = await client.UndoAsync(new UndoRequest(CreateId(), Clock, (await ReadAsync(client)).View, 1));
        Assert.Contains("3 times", Assert.ContainsSingle(problems).Text);
        Assert.HasCount(SettingsManager.MaxLostProcesses, machine.Conversions);
        await machine.StopAsync();
    }

    [TestMethod]
    public async Task TheConversionAndTheCheck_ShareTheirTime()
    {
        await using SettingsMachine machine = Create("""{"label1":"a"}""");
        await machine.ReadAsync();
        machine.Harness.Launcher.Prepare = process =>
        {
            process.OnReplaceSettings = async (_, old) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3), machine.Harness.Time);
                return ReplacedSettings.Convert(old);
            };
            process.OnCheckSettings = async (_, _) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3), machine.Harness.Time);
                return [];
            };
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        await machine.Harness.AdvanceAsync(4.9);
        Assert.AreEqual(ServiceState.Starting, await machine.Harness.GetStateAsync(Clock));
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(0.2);
        Assert.AreEqual("It has not checked its settings within 5 seconds.", (await machine.Harness.ExplainAsync(Clock)).LastFailure);

        // The conversion was in time, so its result stays.
        await machine.Harness.AdvanceAsync(2);
        Assert.AreEqual("""{"label":"a"}""", GetStartSettings(machine));
        await machine.StopAsync();
    }

    [TestMethod]
    public async Task AStoppedProcess_CannotAnswerForTheNextOne()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","host1":"b"}""");
        await machine.ReadAsync();
        var answer = new TaskCompletionSource<string>();
        machine.Replace = (_, _) => answer.Task;
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        await machine.StopAsync();
        await machine.Harness.RunAsync(_ => answer.SetResult("""{"label":"b"}"""));
        Assert.HasCount(1, machine.Conversions, "Nobody asks a stopped process for the next conversion.");
        Assert.IsNull(machine.Harness.Launcher.Last(Clock).StartSettings);

        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        AssertJson("""{"label":"a","hosts":["b"]}""", await machine.StartAsync());
        Assert.HasCount(3, machine.Conversions);
    }

    [TestMethod]
    public async Task AConversionThatFinishesAfterTheBudget_DoesNotCount()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","other":true}""");
        await machine.ReadAsync();
        machine.Replace = (_, old) =>
        {
            machine.Harness.Time.DelayTimers(SettingsManager.CheckTimeout);
            return Task.FromResult(ReplacedSettings.Convert(old));
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        await machine.Harness.AdvanceAsync(2);
        Assert.AreEqual("""{"other":true}""", GetStartSettings(machine));
        Assert.Contains("within 5 seconds", (await machine.ReadAsync()).Problems.Single().Text);
        Assert.HasCount(1, machine.Conversions);
    }

    [TestMethod]
    public async Task AProcessCanEndBeforeTheConversionCallFails()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","other":true}""");
        await machine.ReadAsync();
        var answer = new TaskCompletionSource<string>();
        machine.Replace = (process, _) =>
        {
            process.End(signal: 11);
            return answer.Task;
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        Assert.AreEqual(ServiceState.Backoff, await machine.Harness.GetStateAsync(Clock));
        await machine.Harness.RunAsync(_ => answer.SetException(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection has ended.")));
        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        await machine.Harness.AdvanceAsync(2);
        Assert.AreEqual("""{"other":true}""", GetStartSettings(machine));
        Assert.HasCount(1, machine.Conversions);
        Assert.Contains("has ended", (await machine.ReadAsync()).Problems.Single().Text);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AStoppedProcess_CannotLeaveItsPreviewForTheNextOne(bool hangs)
    {
        await using SettingsMachine machine = Create("""{"label":"machine"}""", """{"label1":"image"}""");
        await machine.StartAsync();
        var answer = new TaskCompletionSource<string>();
        machine.Replace = (_, _) => answer.Task;
        Task preview = await machine.Harness.RunAsync(_ => machine.Settings.CheckAsync(Clock, [Reset("label")]));
        await machine.StopAsync();
        await machine.Harness.RunAsync(_ =>
        {
            if (hangs) answer.SetException(new JsonRpcException(JsonRpcErrorCodes.DeadlineExceeded, "There was no answer in time."));
            else answer.SetResult("""{"label":"stale"}""");
        });
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => preview);

        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        await machine.StartAsync();
        await ChangeAsync(machine, machine.OpenEditor(), Reset("label"));
        Assert.AreEqual("""{"label":"image"}""", GetStartSettings(machine));
        Assert.HasCount(2, machine.Conversions);
    }

    [TestMethod]
    public async Task AProcessLostDuringAPreview_DoesNotGetTheSameOldValueAgain()
    {
        await using SettingsMachine machine = Create("""{"label":"machine"}""", """{"label1":"image"}""");
        await machine.StartAsync();
        machine.Replace = static (process, _) =>
        {
            process.End(signal: 11);
            throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection has ended.");
        };
        ISettings client = machine.OpenEditor();
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.CheckAsync(Clock, [Reset("label")]));
        await machine.Harness.AdvanceAsync(2);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));

        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        SettingProblem problem = Assert.ContainsSingle(await client.CheckAsync(Clock, [Reset("label")]));
        Assert.AreEqual("label1", problem.Path);
        Assert.Contains("has ended", problem.Text);
        Assert.HasCount(1, machine.Conversions);
        Assert.AreEqual((1, """{"label":"machine"}"""), machine.ReadFile());
    }

    [TestMethod]
    public async Task APreviewThatFinishesSeveralConversions_RefusesTheOldViewOnce()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","host1":"b","servers1":["c"]}""");
        await machine.StartAsync();

        // Another owner had the service meanwhile. System reads the file again, and the process has not converted its values yet.
        machine.Owner = machine.Owner with { IsTemporary = true };
        await machine.ReadAsync();
        machine.Owner = machine.Owner with { IsTemporary = false };
        machine.Conversions.Clear();
        ISettings client = machine.OpenEditor();
        string view = (await ReadAsync(client)).View;

        await RefusedAsync(SettingsErrorCodes.OldRevision, () => client.CheckAsync(Clock, [Set("other", "true")]));
        Assert.HasCount(3, machine.Conversions);
        SettingsState state = await ReadAsync(client);
        Assert.AreNotEqual(view, state.View);
        Assert.AreEqual("label=a@machine hosts=b@machine sources/c/order=1@machine", Describe(state));
        Assert.IsEmpty(await client.CheckAsync(Clock, [Set("other", "true")]));
        Assert.HasCount(3, machine.Conversions);
    }

    [TestMethod]
    public async Task OtherClients_SeeTheResultsOfAPreviewOnlyWithANewView()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","host1":"b"}""");
        await machine.StartAsync();
        machine.Owner = machine.Owner with { IsTemporary = true };
        await machine.ReadAsync();
        machine.Owner = machine.Owner with { IsTemporary = false };
        SettingsState before = await machine.ReadAsync();

        var second = new TaskCompletionSource<string>();
        machine.Replace = (_, old) => old.Contains("host1", StringComparison.Ordinal) ? second.Task : Task.FromResult(ReplacedSettings.Convert(old));
        machine.Conversions.Clear();
        Task preview = await machine.Harness.RunAsync(_ => machine.Settings.CheckAsync(Clock, [Set("other", "true")]));
        Assert.HasCount(2, machine.Conversions, "The first conversion is done, and the second one waits.");
        SettingsState meanwhile = await machine.ReadAsync();
        Assert.AreEqual((before.View, Describe(before), before.Notice), (meanwhile.View, Describe(meanwhile), meanwhile.Notice));

        await machine.Harness.RunAsync(_ => second.SetResult("""{"hosts":["b"]}"""));
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => preview);
        SettingsState after = await machine.ReadAsync();
        Assert.AreNotEqual(before.View, after.View);
        Assert.AreEqual("label=a@machine hosts=b@machine", Describe(after));
    }

    [TestMethod]
    public async Task AConversionThatHangsInAPreview_IsNotTriedAgain()
    {
        await using SettingsMachine machine = Create("""{"label":"machine"}""", """{"label1":"image"}""");
        await machine.StartAsync();
        var answer = new TaskCompletionSource<string>();
        machine.Replace = (_, _) => answer.Task;
        ISettings client = machine.OpenEditor();
        Task preview = client.CheckAsync(Clock, [Reset("label")]);
        await machine.Harness.AdvanceAsync(5);
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => preview);
        await machine.Harness.RunAsync(_ => answer.SetException(new JsonRpcException(JsonRpcErrorCodes.DeadlineExceeded, "There was no answer in time.")));

        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        SettingProblem problem = Assert.ContainsSingle(await client.CheckAsync(Clock, [Reset("label")]));
        Assert.AreEqual("label1", problem.Path);
        Assert.Contains("within 5 seconds", problem.Text);
        Assert.HasCount(1, machine.Conversions);
    }

    [TestMethod]
    public async Task AFailedCall_IsNoLostProcessAsLongAsItRuns()
    {
        await using SettingsMachine machine = Create("""{"label":"m","hosts":["m"]}""", """{"label1":"a","host1":"b"}""");
        await machine.StartAsync();
        machine.Replace = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "This is what the process says.");
        ISettings client = machine.OpenEditor();

        // More often than System accepts lost processes.
        string[] names = ["label", "hosts", "label", "hosts"];
        foreach (string name in names) await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.CheckAsync(Clock, [Reset(name)]));

        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        foreach (string name in names) Assert.IsEmpty(await client.CheckAsync(Clock, [Reset(name)]));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
    }

    [TestMethod]
    [DataRow("ping")]
    [DataRow("check")]
    [DataRow("check for nobody")]
    public async Task AProcessThatStillAnswersAfterAFailedCall_DoesNotEndBecauseOfIt(string answer)
    {
        await using SettingsMachine machine = Create("""{"label":"m"}""", """{"label1":"a"}""");
        await machine.StartAsync();
        machine.Replace = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "This is what the process says.");
        ISettings client = machine.OpenEditor();
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.CheckAsync(Clock, [Reset("label")]));

        // System asks each process every few seconds whether it still works. Another answer tells the same.
        if (answer == "ping") await machine.Harness.AdvanceAsync(6);
        if (answer == "check") Assert.IsEmpty(await client.CheckAsync(Clock, [Set("other", "true")]));
        if (answer == "check for nobody")
        {
            var late = new TaskCompletionSource<SettingProblem[]>();
            machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => late.Task;
            string id = CreateId();
            Task change = client.ChangeAsync(new(id, Clock, (await ReadAsync(client)).View, [Set("other", "true")]));
            await UntilAsync(client, id, "checking");
            await machine.GrantAsync("sample.editor", "read");
            await machine.Harness.RunAsync(_ => late.SetResult([]));
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => change);
        }
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(2);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        Assert.IsEmpty(await client.CheckAsync(Clock, [Reset("label")]));
        Assert.HasCount(2, machine.Conversions);
    }

    [TestMethod]
    public async Task AStartThatLosesItsOwner_CannotUseTheConversion()
    {
        await using SettingsMachine machine = Create("""{"label1":"a"}""");
        await machine.ReadAsync();
        var answer = new TaskCompletionSource<string>();
        machine.Replace = (_, _) => answer.Task;
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        machine.Owner = machine.Owner with { IsTemporary = true };
        await machine.Harness.RunAsync(_ => answer.SetResult("""{"label":"stale"}"""));
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        await machine.Harness.ProcessAsync(Clock, static current => current.End(exitCode: 0));
        Assert.IsNull(process.StartSettings);
        Assert.IsEmpty(machine.Checks);
    }

    [TestMethod]
    public async Task APreviewThatLosesItsOwner_CannotKeepTheConversion()
    {
        await using SettingsMachine machine = Create("""{"label":"machine"}""", """{"label1":"image"}""");
        await machine.StartAsync();
        var answer = new TaskCompletionSource<string>();
        machine.Replace = (_, _) => answer.Task;
        Task preview = await machine.Harness.RunAsync(_ => machine.Settings.CheckAsync(Clock, [Reset("label")]));
        machine.Owner = machine.Owner with { IsTemporary = true };
        await machine.Harness.RunAsync(_ => answer.SetResult("""{"label":"stale"}"""));
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => preview);

        machine.Owner = machine.Owner with { IsTemporary = false };
        machine.Replace = static (_, old) => Task.FromResult(ReplacedSettings.Convert(old));
        await ChangeAsync(machine, machine.OpenEditor(), Reset("label"));
        Assert.AreEqual("""{"label":"image"}""", GetStartSettings(machine));
    }

    [TestMethod]
    public async Task ARefusedResult_LetsTheWeakerSourceCount()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a","bad"],"label1":"bad"}""", """{"label1":"image","sources":{"i":{}}}""");
        machine.Check = static (_, values) =>
        [
            .. values.Contains("\"bad\":{", StringComparison.Ordinal) ? (SettingProblem[])[new("sources/bad/order", "No.")] : [],
            .. values.Contains("\"label\":\"bad\"", StringComparison.Ordinal) ? (SettingProblem[])[new("label", "No.")] : [],
        ];
        AssertJson("""{"label":"image","sources":{"a":{"order":1}}}""", await machine.StartAsync());
        SettingsState state = await machine.ReadAsync();
        CollectionAssert.AreEquivalent(new SettingProblem[]
        {
            new("sources/bad/order", "What this machine sets with 'servers1' does not count: No."),
            new("label", "What this machine sets with 'label1' does not count: No."),
        }, state.Problems);

        // A change of something else does not try it again.
        int checks = machine.Checks.Count;
        await ChangeAsync(machine, machine.OpenEditor(), Set("other", "true"));
        AssertJson("""{"label":"image","other":true,"sources":{"a":{"order":1}}}""", GetStartSettings(machine));
        Assert.IsFalse(machine.Checks.Skip(checks).Any(static values => values.Contains("bad", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RefusingEveryConvertedEntry_RestoresTheWeakerDictionary()
    {
        await using SettingsMachine machine = Create("""{"cards1":{"a":{"ip":"1"},"b":{"ip":"2"}}}""", """{"nets":{"i":{"address":"3"}}}""");
        machine.Check = static (_, values) => values.Contains("\"a\":", StringComparison.Ordinal) ? [new("nets/a", "No."), new("nets/b", "No.")] : [];
        const string Expected = """{"nets":{"i":{"address":"3"}}}""";
        AssertJson(Expected, await machine.StartAsync());
        Assert.HasCount(2, (await machine.ReadAsync()).Problems);
        await ChangeAsync(machine, machine.OpenEditor(), Set("other", "true"));
        AssertJson("""{"nets":{"i":{"address":"3"}},"other":true}""", GetStartSettings(machine));
        Assert.HasCount(1, machine.Conversions);
    }

    [TestMethod]
    public async Task AResultThatIsTooLarge_CostsOnlyItsSource()
    {
        await using SettingsMachine machine = Create("""{"host1":"a","label":"b","other":true}""");
        machine.Replace = static (_, _) => Task.FromResult(new JsonObject { ["hosts"] = new JsonArray([.. Enumerable.Range(0, 20).Select(static _ => JsonValue.Create(new string('x', 3000)))]) }.ToJsonString());
        AssertJson("""{"label":"b","other":true}""", await machine.StartAsync());
        Assert.Contains("to more than the 49152 bytes", (await machine.ReadAsync()).Problems.Single().Text);
    }

    [TestMethod]
    public async Task WhenTheStartMessageIsTooLarge_ConvertedValuesGiveWayFirst()
    {
        await using SettingsMachine machine = Create("""{"host1":"a","label":"retained","other":true}""");
        var hosts = new JsonArray(new string('x', SettingsChecker.MaxBytes - 80));
        Assert.IsTrue(SettingsChecker.GetSizeInMessage(hosts) < SettingsChecker.MaxBytes);
        machine.Replace = (_, _) => Task.FromResult(new JsonObject { ["hosts"] = hosts }.ToJsonString());
        AssertJson("""{"label":"retained","other":true}""", await machine.StartAsync());
        SettingProblem problem = Assert.ContainsSingle((await machine.ReadAsync()).Problems);
        Assert.AreEqual("host1", problem.Path);
        Assert.Contains("All settings of the service together", problem.Text);
    }

    // The second table of the plan.
    [TestMethod]
    [DataRow("label1", "\"b\"", "label")]
    [DataRow("servers1", "[]", "sources")]
    [DataRow("cards1/e/ip", "\"2\"", "nets")]
    [DataRow("cards1/e", null, "nets")]
    public async Task AnOldSetting_CannotChange(string path, string? json, string name)
    {
        await using SettingsMachine machine = Create(Old);
        await machine.StartAsync();
        string files = ReadFiles(machine);
        ISettings client = machine.OpenEditor();
        string expected = $"'{name}' replaces this setting. Change '{name}' instead.";
        foreach (SettingEdit edit in new[] { json is null ? new SettingEdit(path, SettingEditKind.Remove) : Set(path, json), Reset(path) })
        {
            Assert.AreEqual(expected, (await client.CheckAsync(Clock, [edit])).Single().Text);
            Assert.AreEqual(expected, (await client.ChangeAsync(new SettingsRequest(CreateId(), Clock, (await ReadAsync(client)).View, [edit]))).Single().Text);
        }
        Assert.AreEqual(files, ReadFiles(machine));
    }

    [TestMethod]
    public async Task TheNewValue_IsWrittenBesideTheOldOne()
    {
        await using SettingsMachine machine = Create("""{"label1":"a"}""");
        await machine.StartAsync();
        await ChangeAsync(machine, machine.OpenEditor(), Set("label", "\"b\""));
        Assert.AreEqual((2, """{"label1":"a","label":"b"}"""), machine.ReadFile());
        Assert.AreEqual("""{"label":"b"}""", GetStartSettings(machine));
        Assert.Contains("'label1', which this machine sets, has no effect", (await machine.ReadAsync()).Notice!);
    }

    [TestMethod]
    public async Task TheSameValueWithTheNewName_IsSavedWithoutARestart()
    {
        await using SettingsMachine machine = Create("""{"label1":"a"}""");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        string id = await BeginAsync(client, Set("label", "\"a\""));
        Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(client, id)).Result);
        Assert.AreEqual((2, """{"label1":"a","label":"a"}"""), machine.ReadFile());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    public async Task AReset_RemovesBothNames()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","other":true}""");
        await machine.StartAsync();
        await ChangeAsync(machine, machine.OpenEditor(), Reset("label"));
        Assert.AreEqual((2, """{"other":true}"""), machine.ReadFile());
        Assert.AreEqual("""{"other":true}""", GetStartSettings(machine));
        Assert.IsNull((await machine.ReadAsync()).Notice);
    }

    [TestMethod]
    public async Task OneEntry_ChangesNothingElse()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a","b"]}""", """{"sources":{"i":{},"b":{"order":7}}}""");
        AssertJson("""{"sources":{"a":{"order":1},"b":{"order":2}}}""", await machine.StartAsync());
        ISettings client = machine.OpenEditor();
        Assert.IsEmpty(await client.CheckAsync(Clock, [Set("sources/b/order", "5")]));
        await ChangeAsync(machine, client, Set("sources/b/order", "5"));
        AssertJson("""{"sources":{"a":{"order":1},"b":{"order":5}}}""", GetStartSettings(machine));
        AssertJson("""{"servers1":["a","b"],"sources":{"a":{"order":1},"b":{"order":5},"i":null}}""", machine.ReadFile()!.Value.Values);
        await ChangeAsync(machine, client, new SettingEdit("sources/a", SettingEditKind.Remove));
        AssertJson("""{"sources":{"b":{"order":5}}}""", GetStartSettings(machine));

        // The old values go too. Otherwise they would come back at once.
        await ChangeAsync(machine, client, Reset("sources"));
        Assert.AreEqual((4, "{}"), machine.ReadFile());
        AssertJson("""{"sources":{"i":{},"b":{"order":7}}}""", GetStartSettings(machine));
        Assert.HasCount(1, machine.Conversions);
    }

    [TestMethod]
    public async Task TheLastEntry_TakesTheOldValueWithIt()
    {
        await using SettingsMachine machine = Create("""{"cards1":{"a":{"ip":"1"}},"other":true}""");
        await machine.StartAsync();
        await ChangeAsync(machine, machine.OpenEditor(), Reset("nets/a"));
        Assert.AreEqual((2, """{"other":true}"""), machine.ReadFile());
        Assert.AreEqual("""{"other":true}""", GetStartSettings(machine));
    }

    [TestMethod]
    public async Task AnEntryEdit_ConvertsTheSameImageValueOnlyOnce()
    {
        await using SettingsMachine machine = Create(image: """{"servers1":["image"]}""", commandLine: [new(Clock, "servers1", "kernel")]);
        await machine.StartAsync();
        machine.Conversions.Clear();
        Assert.IsEmpty(await machine.OpenEditor().CheckAsync(Clock, [Set("sources/image/order", "2")]));
        Assert.AreEqual("""{"servers1":["image"]}""", Assert.ContainsSingle(machine.Conversions));
    }

    [TestMethod]
    public async Task AnEntryEdit_DoesNotConvertAnUnrelatedHiddenSetting()
    {
        await using SettingsMachine machine = Create("""{"label":"machine","servers1":["a"]}""", """{"label1":"image"}""");
        await machine.StartAsync();
        await ChangeAsync(machine, machine.OpenEditor(), Set("sources/b/order", "2"));
        Assert.AreEqual("""{"servers1":["a"]}""", Assert.ContainsSingle(machine.Conversions));
    }

    [TestMethod]
    [DataRow("image")]
    [DataRow("command-line")]
    public async Task AnEntryEdit_WaitsForTheOtherSourcesToo(string source)
    {
        await using SettingsMachine machine = source == "image" ? Create(image: """{"servers1":["a"]}""") : Create(commandLine: [new(Clock, "servers1", "a")]);
        ISettings client = machine.OpenEditor();
        foreach (SettingEdit edit in new[] { Set("sources/b", "{}"), new SettingEdit("sources/b", SettingEditKind.Remove), Reset("sources/b") })
            await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.CheckAsync(Clock, [edit]));
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    public async Task AnEntry_CannotChangeBeforeTheConversion()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""");
        ISettings client = machine.OpenEditor();
        JsonRpcException exception = await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.CheckAsync(Clock, [Set("sources/b/order", "5")]));
        Assert.AreEqual("sample.clock has not converted its old settings 'servers1' yet, so an entry of 'sources' cannot change. Start it first.", exception.Message);

        // The whole setting and a reset need no conversion.
        Assert.IsEmpty(await client.CheckAsync(Clock, [Reset("sources")]));
        Assert.IsEmpty(machine.Conversions);
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    public async Task AFailedTrial_BringsTheOldValuesBack_WithoutAnotherConversion()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""");
        string first = await machine.StartAsync(), files = ReadFiles(machine);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = () => process.StartSettings![Clock].Contains("\"b\"", StringComparison.Ordinal) ? FakeProcess.Fail("It does not work.") : Task.CompletedTask;
        ISettings client = machine.OpenEditor();
        string id = await BeginAsync(client, Set("sources/b/order", "5"));
        await AdvanceUntilEndAsync(machine, client, id);
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Undone, end.Result, end.Error);
        Assert.AreEqual(first, GetStartSettings(machine));
        Assert.IsFalse(machine.Harness.Launcher.Last(Clock).IsTrial);
        Assert.HasCount(1, machine.Conversions);
        Assert.AreEqual(files, ReadFiles(machine));
        Assert.AreEqual("sources/a/order=1@machine", Describe(await machine.ReadAsync()));
    }

    /// <summary>The service has failed with a value that somebody changes now, so nobody has converted the old settings yet.</summary>
    [TestMethod]
    public async Task ATrialOfAFailedService_ConvertsToo()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"],"label":"bad"}""");
        await machine.ReadAsync();
        await FailAsync(machine);
        await ChangeAsync(machine, machine.OpenEditor(), Set("label", "\"good\""));
        AssertJson("""{"label":"good","sources":{"a":{"order":1}}}""", GetStartSettings(machine));
        Assert.HasCount(1, machine.Conversions);
        AssertJson("""{"servers1":["a"],"label":"good"}""", machine.ReadFile()!.Value.Values);
        Assert.AreEqual("label=good@machine sources/a/order=1@machine", Describe(await machine.ReadAsync()));
    }

    [TestMethod]
    public async Task ATrial_ShowsTheConversionsOfAnotherGroupTogether()
    {
        const string Display = SettingsMachine.Display;
        await using var machine = new SettingsMachine(_folder, hasDisplay: true, members: ReplacedSettings.Members);
        machine.Store("""{"label1":"a","host1":"b"}""");
        await machine.ReadAsync();
        await FailAsync(machine);
        SettingsState before = await machine.ReadAsync();

        var second = new TaskCompletionSource<string>();
        machine.Replace = (_, old) => old.Contains("host1", StringComparison.Ordinal) ? second.Task : Task.FromResult(ReplacedSettings.Convert(old));
        ISettings client = machine.OpenEditor();
        string id = await SettingsMachine.BeginAsync(client, Display, Set("place", "\"hall\""));
        await UntilAsync(client, id, "starting");
        for (int i = 0; i < 100 && machine.Conversions.Count < 2; i++) await machine.Harness.AdvanceAsync(0.01);
        Assert.HasCount(2, machine.Conversions, "The first conversion is done, and the second one waits.");
        await AssertUnchangedAsync();

        // A preview has no process now, and must not take a part of the results either.
        Assert.IsEmpty(await client.CheckAsync(Clock, [Set("other", "true")]));
        await AssertUnchangedAsync();

        await machine.Harness.RunAsync(_ => second.SetResult("""{"hosts":["b"]}"""));
        await EndAsync(machine, client, id);
        SettingsState after = await machine.ReadAsync();
        Assert.AreNotEqual(before.View, after.View);
        Assert.AreEqual("label=a@machine hosts=b@machine", Describe(after));
        AssertJson("""{"label":"a","hosts":["b"]}""", GetStartSettings(machine));

        async Task AssertUnchangedAsync()
        {
            SettingsState meanwhile = await machine.ReadAsync();
            Assert.AreEqual((before.View, Describe(before), before.Notice), (meanwhile.View, Describe(meanwhile), meanwhile.Notice));
        }
    }

    [TestMethod]
    public async Task ATrial_ShowsItsOwnConversionsTogether()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","host1":"b"}""");
        await machine.ReadAsync();
        await FailAsync(machine);
        var second = new TaskCompletionSource<string>();
        machine.Replace = (_, old) => old.Contains("host1", StringComparison.Ordinal) ? second.Task : Task.FromResult(ReplacedSettings.Convert(old));
        ISettings client = machine.OpenEditor();
        string id = await BeginAsync(client, Set("other", "true"));
        await UntilAsync(client, id, "starting");
        for (int i = 0; i < 100 && machine.Conversions.Count < 2; i++) await machine.Harness.AdvanceAsync(0.01);
        Assert.HasCount(2, machine.Conversions, "The first conversion is done, and the second one waits.");
        SettingsState meanwhile = await machine.ReadAsync();
        Assert.AreEqual("other=true@machine", Describe(meanwhile));
        Assert.Contains("'label' replaces 'label1', which this machine sets. The service has not converted this yet", meanwhile.Notice!);

        await machine.Harness.RunAsync(_ => second.SetResult("""{"hosts":["b"]}"""));
        await UntilAsync(client, id, "watching");
        SettingsState converted = await machine.ReadAsync();
        Assert.AreNotEqual(meanwhile.View, converted.View);
        Assert.AreEqual("label=a@machine hosts=b@machine other=true@machine", Describe(converted));
        await EndAsync(machine, client, id);
        AssertJson("""{"label":"a","hosts":["b"],"other":true}""", GetStartSettings(machine));
        Assert.HasCount(2, machine.Conversions);
    }

    [TestMethod]
    public async Task ATrialThatFails_LeavesNoPartOfItsConversions()
    {
        await using SettingsMachine machine = Create("""{"label1":"a","host1":"b"}""");
        await machine.ReadAsync();
        await FailAsync(machine);
        SettingsState before = await machine.ReadAsync();
        machine.Replace = (process, old) =>
        {
            if (!old.Contains("host1", StringComparison.Ordinal)) return Task.FromResult(ReplacedSettings.Convert(old));

            // The next process does not even answer.
            machine.Harness.Launcher.Prepare = static next => next.OnPing = static () => throw new JsonRpcException(JsonRpcErrorCodes.InternalError, "It does not work.");
            process.End(signal: 11);
            throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection has ended.");
        };
        ISettings client = machine.OpenEditor();
        string id = await BeginAsync(client, Set("other", "true"));
        await AdvanceUntilEndAsync(machine, client, id);
        SettingsChange end = await UntilAsync(client, id);
        SettingsState after = await machine.ReadAsync();
        await WaitUntilFailedAsync(machine);
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.HasCount(2, machine.Conversions);
        Assert.AreNotEqual(before.View, after.View);
        Assert.AreEqual((Describe(before), before.Notice), (Describe(after), after.Notice));
    }

    /// <summary>The service fails until System gives it up. No process has converted anything.</summary>
    private static async Task FailAsync(SettingsMachine machine)
    {
        machine.Harness.Launcher.Prepare = static process => process.OnPing = static () => throw new JsonRpcException(JsonRpcErrorCodes.InternalError, "It does not work.");
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        await WaitUntilFailedAsync(machine);
        Assert.IsEmpty(machine.Conversions);
        machine.Harness.Launcher.Prepare = null;
    }

    private static async Task WaitUntilFailedAsync(SettingsMachine machine)
    {
        for (int i = 0; i < 60 && await machine.Harness.GetStateAsync(Clock) != ServiceState.Failed; i++) await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Failed, await machine.Harness.GetStateAsync(Clock));
    }

    [TestMethod]
    [DataRow("default")]
    [DataRow("image")]
    [DataRow("machine")]
    [DataRow("command-line")]
    public async Task MachineEditsAndUndo_KeepTheOtherSources(string source)
    {
        await using SettingsMachine machine = source switch
        {
            "default" => Create("{}"),
            "image" => Create("{}", AllOld),
            "machine" => Create(AllOld),
            _ => Create("{}", commandLine: OldKernelSettings()),
        };
        string original = source == "machine" ? AllOld : "{}";
        string initial = source == "default" ? "{}" : AllConverted;
        AssertJson(initial, await machine.StartAsync());
        ISettings client = machine.OpenEditor();
        foreach ((string old, string value, string replacement) in new[]
        {
            ("label1", "\"x\"", "label"), ("host1", "null", "hosts"), ("servers1", "[]", "sources"), ("last1", "null", "sources"), ("cards1/e", """{"ip":"2"}""", "nets"),
        })
        {
            foreach (SettingEdit edit in new[] { Set(old, value), new SettingEdit(old, SettingEditKind.Remove), Reset(old) })
            {
                SettingProblem problem = Assert.ContainsSingle(await client.CheckAsync(Clock, [edit]));
                Assert.AreEqual($"'{replacement}' replaces this setting. Change '{replacement}' instead.", problem.Text);
            }
        }
        foreach (string dictionary in new[] { "sources", "nets" })
            Assert.AreEqual("This has entries. Set each of them for itself.", Assert.ContainsSingle(await client.CheckAsync(Clock, [Set(dictionary, "{}")])).Text);

        // Entries of the image count without being copied. Entries converted from this machine are written beside the old names.
        await SaveAsync(await BeginAsync(client, Set("label", "\"x\""), Set("hosts", "[\"y\"]"), Set("sources/c/order", "4"), Set("nets/e/address", "\"2\"")));
        const string Edited = """{"label":"x","hosts":["y"],"sources":{"c":{"order":4}},"nets":{"e":{"address":"2"}}}""";
        const string WithLast = """{"label":"x","hosts":["y"],"sources":{"c":{"order":4},"d":{"order":9}},"nets":{"e":{"address":"2"}}}""";
        string stored = source == "machine" ? AllOld[..^1] + "," + WithLast[1..] : Edited;
        AssertJson(stored, machine.ReadFile()!.Value.Values);
        AssertJson(source switch { "default" => Edited, "command-line" => initial, _ => WithLast }, GetStartSettings(machine));

        await SaveAsync(await BeginAsync(client, new SettingEdit("sources/c", SettingEditKind.Remove), new SettingEdit("nets/e", SettingEditKind.Remove)));
        JsonObject removed = JsonNode.Parse(stored)!.AsObject();
        removed["sources"]!["c"] = null;
        removed["nets"]!["e"] = null;
        AssertJson(removed.ToJsonString(), machine.ReadFile()!.Value.Values);
        await SaveAsync(await BeginAsync(client, Reset("label"), Reset("hosts"), Reset("sources"), Reset("nets/e")));
        AssertJson("{}", machine.ReadFile()!.Value.Values);
        AssertJson(source == "machine" ? "{}" : initial, GetStartSettings(machine));

        foreach ((int revision, string overrides) in new[] { (2, stored), (1, original) })
        {
            string id = CreateId();
            Assert.IsEmpty(await client.UndoAsync(new UndoRequest(id, Clock, (await ReadAsync(client)).View, revision)));
            await SaveAsync(id);
            AssertJson(overrides, machine.ReadFile()!.Value.Values);
        }
        AssertJson(initial, GetStartSettings(machine));
        Assert.HasCount(source == "default" ? 0 : 4, machine.Conversions);

        async Task SaveAsync(string id)
        {
            await AdvanceUntilEndAsync(machine, client, id);
            SettingsChange end = await machine.EndAsync(client, id);
            Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
            Assert.AreEqual(source == "command-line", end.Notice?.Contains("kernel command line", StringComparison.Ordinal) == true);
        }
    }

    [TestMethod]
    public async Task Undo_BringsBackWhatWasStored()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        await ChangeAsync(machine, client, Set("sources/b/order", "5"));
        await ChangeAsync(machine, client, Reset("sources"));
        foreach ((int earlier, string stored, string values) in new[]
        {
            (1, """{"servers1":["a"]}""", """{"sources":{"a":{"order":1}}}"""),
            (2, """{"servers1":["a"],"sources":{"a":{"order":1},"b":{"order":5}}}""", """{"sources":{"a":{"order":1},"b":{"order":5}}}"""),
        })
        {
            string id = CreateId();
            Assert.IsEmpty(await client.UndoAsync(new UndoRequest(id, Clock, (await ReadAsync(client)).View, earlier)));
            await EndAsync(machine, client, id);
            AssertJson(stored, machine.ReadFile()!.Value.Values);
            AssertJson(values, GetStartSettings(machine));
        }
        Assert.HasCount(1, machine.Conversions);
    }

    [TestMethod]
    public async Task UndoCannotRestoreAnOldValueThatFailsConversion()
    {
        await using SettingsMachine machine = Create(AllOld);
        machine.Store("""{"label":"good"}""");
        await machine.StartAsync();
        string files = ReadFiles(machine);
        machine.Replace = static (_, _) => Task.FromResult("{}");
        ISettings client = machine.OpenEditor();
        SettingProblem[] problems = await client.UndoAsync(new UndoRequest(CreateId(), Clock, (await ReadAsync(client)).View, 1));
        CollectionAssert.AreEquivalent(new[] { "label1", "host1", "servers1", "last1", "cards1" }, problems.Select(static problem => problem.Path).ToArray());
        Assert.AreEqual(files, ReadFiles(machine));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    public async Task AQuestion_ShowsTheConvertedValues()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""", risk: SettingRisk.WeakensSecurity);
        await machine.StartAsync();
        ISettings asker = machine.OpenAsker(), person = machine.OpenEditor();
        string view = (await ReadAsync(asker)).View;
        Assert.IsEmpty(await asker.ProposeAsync(new SettingsRequest(CreateId(), Clock, view, [Set("sources/b/order", "5")])));
        SettingsQuestion question = await person.GetProposalAsync(1);
        SettingDifference added = question.Changes.Single(static change => change.Path == "sources/b");
        Assert.AreEqual((null, new SettingValue("sources/b", """{"order":5}""", "machine")), (added.Before, added.After));
        Assert.DoesNotContain(static change => change.Before != change.After && change.Path != "sources/b", question.Changes);
        string id = CreateId();
        Assert.IsEmpty(await person.AllowAsync(1, question.View, id));
        await EndAsync(machine, person, id);
        AssertJson("""{"sources":{"a":{"order":1},"b":{"order":5}}}""", GetStartSettings(machine));
        Assert.HasCount(1, machine.Conversions);
    }

    /// <summary>The other version of the service converts in another way, so a person would allow something that nobody has shown.</summary>
    [TestMethod]
    public async Task AQuestion_EndsWhenTheConversionIsAnother()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""", risk: SettingRisk.WeakensSecurity);
        await machine.StartAsync();
        ISettings asker = machine.OpenAsker(), person = machine.OpenEditor();
        string id = CreateId();
        Assert.IsEmpty(await asker.ProposeAsync(new SettingsRequest(id, Clock, (await ReadAsync(asker)).View, [Set("sources/b/order", "5")])));
        SettingsQuestion question = await person.GetProposalAsync(1);
        await machine.StopAsync();
        await UpdateAsync(machine, "other", ReplacedSettings.Members);
        machine.Replace = static (_, _) => Task.FromResult("""{"sources":{"z":{}}}""");
        await machine.StartAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => person.AllowAsync(1, question.View, CreateId()));
        Assert.IsTrue(exception.Code is SettingsErrorCodes.OldRevision or JsonRpcErrorCodes.NotFound, exception.Message);
        Assert.AreEqual(SettingsResult.Expired, (await UntilAsync(asker, id)).Result);
        Assert.AreEqual((1, """{"servers1":["a"]}"""), machine.ReadFile());
    }

    [TestMethod]
    [DataRow("label1", "a", "label", "\"b\"", "'label1'")]
    [DataRow("host1", "a", "hosts", "[]", "'host1'")]
    [DataRow("servers1", "[\"a\"]", "sources/b/order", "5", "'servers1'")]
    [DataRow("cards1/a/ip", "1", "nets", null, "'cards1'")]
    public async Task AnOldNameOnTheKernelCommandLine_HidesAChange(string path, string text, string changed, string? json, string expected)
    {
        await using SettingsMachine machine = Create("""{"nets":{"m":{"address":"2"}}}""", commandLine: [new BootSetting(Clock, path, text)], risk: SettingRisk.LosesConnection);
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        SettingEdit edit = json is null ? Reset(changed) : Set(changed, json);
        JsonRpcException exception = await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(Clock, [edit]));
        Assert.Contains($"The kernel command line of this start sets {expected},", exception.Message);
    }

    [TestMethod]
    public async Task TheCommandLineCanHideAResetOfOneConvertedEntry()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a","b"]}""", commandLine: [new(Clock, "sources/a/order", "9")], risk: SettingRisk.LosesConnection);
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();

        // The first edit writes every remaining entry. The entry that is reset is not among them.
        Assert.IsEmpty(await client.CheckAsync(Clock, [Reset("sources/b")]));
        await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(Clock, [Reset("sources/a")]));
        await RefusedAsync(SettingsErrorCodes.Hidden, () => BeginAsync(client, Reset("sources/a")));
        Assert.AreEqual((1, """{"servers1":["a","b"]}"""), machine.ReadFile());
    }

    [TestMethod]
    [DataRow("a", "sources/a", SettingEditKind.Reset, true)]
    [DataRow("b", "sources/a", SettingEditKind.Reset, false, DisplayName = "The last entry goes, and the command line has another one")]
    [DataRow("a", "sources", SettingEditKind.Reset, true)]
    [DataRow("b", "sources", SettingEditKind.Reset, false)]
    [DataRow("b", "sources/b", SettingEditKind.Remove, true, DisplayName = "Only the command line has the entry that is removed")]
    [DataRow("b", "sources/a", SettingEditKind.Remove, false)]
    public async Task TheCommandLineHidesOnlyTheEntriesThatItHas(string key, string path, SettingEditKind kind, bool hidden)
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""", commandLine: [new(Clock, $"sources/{key}/order", "9")], risk: SettingRisk.LosesConnection);
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        var edit = new SettingEdit(path, kind);
        if (hidden) await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(Clock, [edit]));
        else Assert.IsEmpty(await client.CheckAsync(Clock, [edit]));
    }

    [TestMethod]
    [DataRow("a", true)]
    [DataRow("b", false)]
    public async Task AnOldValueThatCannotBeConverted_HidesNothing(string key, bool hidden)
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""", commandLine: [new(Clock, $"sources/{key}/order", "9")], risk: SettingRisk.LosesConnection);
        machine.Replace = static (_, _) => Task.FromResult("{}");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        if (hidden) await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(Clock, [Set("sources/a/order", "2")]));
        else Assert.IsEmpty(await client.CheckAsync(Clock, [Set("sources/a/order", "2")]));
    }

    [TestMethod]
    [DataRow("a", true)]
    [DataRow("b", false)]
    public async Task WhatTheCommandLineHides_NeedsNoOtherConversion(string key, bool hidden)
    {
        await using SettingsMachine machine = Create("""{"label":"m","sources":{"a":{}}}""", """{"label1":"image"}""", [new(Clock, $"sources/{key}/order", "9")], SettingRisk.LosesConnection);
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        if (hidden) await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(Clock, [Set("sources/a/order", "2")]));
        else Assert.IsEmpty(await client.CheckAsync(Clock, [Set("sources/a/order", "2")]));
        Assert.IsEmpty(machine.Conversions);
    }

    [TestMethod]
    public async Task UndoCannotRestoreAValueThatFailsBehindTheCommandLine()
    {
        await using SettingsMachine machine = Create("""{"servers1":["bad"]}""", commandLine: [new(Clock, "servers1", "kernel")]);
        machine.Store("{}");
        machine.Replace = static (_, old) => Task.FromResult(old.Contains("bad", StringComparison.Ordinal) ? "{}" : ReplacedSettings.Convert(old));
        await machine.StartAsync();
        string files = ReadFiles(machine);
        ISettings client = machine.OpenEditor();
        SettingProblem problem = Assert.ContainsSingle(await client.UndoAsync(new UndoRequest(CreateId(), Clock, (await ReadAsync(client)).View, 1)));
        Assert.AreEqual(("servers1", "The service has not converted this to 'sources'."), (problem.Path, problem.Text));
        Assert.AreEqual(files, ReadFiles(machine));
    }

    [TestMethod]
    public async Task AChangeBehindTheCommandLine_NeedsNoValueOfTheImage()
    {
        await using SettingsMachine machine = Create("""{"label":"machine"}""", """{"label1":"image"}""", [new(Clock, "label", "kernel")]);
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        SettingsChange end = await machine.EndAsync(client, await BeginAsync(client, Set("label", "\"new\"")));
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        Assert.Contains("The kernel command line of this start sets 'label'", end.Notice!);
        Assert.IsEmpty(machine.Conversions);
    }

    [TestMethod]
    public async Task AChangeBehindTheCommandLine_NeedsNoValueOfAnotherSetting()
    {
        await using SettingsMachine machine = Create("""{"servers1":["good"]}""", """{"servers1":["bad"]}""", [new(Clock, "label", "kernel")]);
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        SettingsChange end = await machine.EndAsync(client, await BeginAsync(client, Set("label", "\"new\"")));
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        Assert.Contains("good", Assert.ContainsSingle(machine.Conversions));
    }

    /// <summary>An old dictionary without entries is a value like each other one, and the service makes something of it.</summary>
    [TestMethod]
    public async Task AResetOfAnEmptyOldDictionary_CanBeHidden()
    {
        await using var machine = new SettingsMachine(_folder, commandLine: [new(Clock, "open", "true")], risk: SettingRisk.LosesConnection, members: """
            "ports1": {
              "description": "The open ports.", "type": "object", "default": {}, "deprecated": true, "x-replaced-by": "open",
              "additionalProperties": { "description": "A port.", "type": "object", "properties": { "number": { "description": "The number.", "type": "integer", "format": "int32", "default": 0 } }, "additionalProperties": false }
            },
            "open": { "description": "Whether a port is open.", "type": "boolean", "default": true }
            """)
        {
            Replace = static (_, _) => Task.FromResult("""{"open":false}"""),
        };
        machine.Store("""{"ports1":{}}""");
        await machine.StartAsync();
        JsonRpcException refusal = await RefusedAsync(SettingsErrorCodes.Hidden, () => machine.OpenEditor().CheckAsync(Clock, [Reset("open")]));
        Assert.Contains("'open'", refusal.Message);
    }

    [TestMethod]
    [DataRow("""{"servers1":[]}""")]
    [DataRow("""{"servers1":["a"],"sources":{}}""")]
    public async Task AResetWithoutEntries_IsNotHidden(string values)
    {
        await using SettingsMachine machine = Create(values, commandLine: [new(Clock, "sources/b/order", "9")], risk: SettingRisk.LosesConnection);
        await machine.StartAsync();
        Assert.IsEmpty(await machine.OpenEditor().CheckAsync(Clock, [Reset("sources")]));
    }

    [TestMethod]
    [DataRow("a", true)]
    [DataRow("b", false)]
    public async Task UndoOfTheLastReset_LooksAtTheConvertedEntries(string key, bool hidden)
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"]}""", commandLine: [new(Clock, $"sources/{key}/order", "9")], risk: SettingRisk.LosesConnection);
        machine.Store("""{"other":true}""");
        machine.Store("{}");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        var request = new UndoRequest(CreateId(), Clock, (await ReadAsync(client)).View, 1);
        if (hidden) await RefusedAsync(SettingsErrorCodes.Hidden, () => client.UndoAsync(request));
        else Assert.IsEmpty(await client.UndoAsync(request));
    }

    [TestMethod]
    [DataRow("a", true)]
    [DataRow("b", false)]
    public async Task UndoChecksWhichConvertedEntryTheCommandLineHides(string key, bool hidden)
    {
        await using SettingsMachine machine = Create("""{"servers1":["a","b"]}""", commandLine: [new(Clock, $"sources/{key}/order", "9")], risk: SettingRisk.LosesConnection);
        machine.Store("""{"servers1":["a","b"],"sources":{"b":{"order":2}}}""");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        string id = CreateId();
        var request = new UndoRequest(id, Clock, (await ReadAsync(client)).View, 1);
        if (hidden) await RefusedAsync(SettingsErrorCodes.Hidden, () => client.UndoAsync(request));
        else
        {
            Assert.IsEmpty(await client.UndoAsync(request));
            await UntilAsync(client, id, "watching");
            await machine.Harness.AdvanceAsync(3);
            await UntilAsync(client, id, "confirming");
            await client.ConfirmAsync(id);
            Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(client, id)).Result);
        }
    }

    [TestMethod]
    public async Task RescueMode_CanResetTheWholeSetting()
    {
        await using SettingsMachine machine = Create("""{"servers1":["a"],"other":true}""", """{"servers1":["i"]}""", mode: SettingsMode.Rescue);
        AssertJson("""{"sources":{"i":{"order":1}}}""", await machine.StartAsync());
        ISettings client = machine.OpenEditor();
        SettingProblem problem = (await client.ChangeAsync(new SettingsRequest(CreateId(), Clock, (await ReadAsync(client)).View, [Reset("sources/a")]))).Single();
        Assert.AreEqual("This machine sets this with an old setting. In the rescue mode, it can only be reset as a whole.", problem.Text);
        string id = await BeginAsync(client, Reset("sources"));
        Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(client, id)).Result);
        Assert.AreEqual((2, """{"other":true}"""), machine.ReadFile());
    }

    /// <summary>The way of a package: an update, a change, the version from before, another change there, and the update again. At the end, the old setting is gone.</summary>
    [TestMethod]
    public async Task TwoVersionsOfTheService_KeepTheirOwnValue()
    {
        const string first = """ "label1": { "description": "A name.", "type": "string", "maxLength": 9, "default": "old" } """;
        await using SettingsMachine machine = Create("""{"label1":"a"}""");
        await UpdateAsync(machine, "v1", first);
        Assert.AreEqual("""{"label1":"a"}""", await machine.StartAsync());

        await SwitchAsync("v2", ReplacedSettings.Members, """{"label":"a"}""", changes: false);
        await machine.ChangeAsync("label", "b");
        await SwitchAsync("v1", first, """{"label1":"a"}""", changes: false);
        Assert.AreEqual(new SettingProblem("label", "What this machine sets does not count: There is no such setting."), (await machine.ReadAsync()).Problems.Single());
        await machine.ChangeAsync("label1", "c");
        Assert.AreEqual((3, """{"label1":"c","label":"b"}"""), machine.ReadFile());
        await SwitchAsync("v2", ReplacedSettings.Members, """{"label":"b"}""", changes: false);

        // Without the old setting, its value stays in the file, and it does not count.
        const string last = """ "label": { "description": "A name.", "type": "string", "maxLength": 9, "default": "new" } """;
        await SwitchAsync("v3", last, """{"label":"b"}""", changes: false);
        Assert.AreEqual(new SettingProblem("label1", "What this machine sets does not count: There is no such setting."), (await machine.ReadAsync()).Problems.Single());

        async Task SwitchAsync(string version, string members, string expected, bool changes)
        {
            string files = ReadFiles(machine);
            await machine.StopAsync();
            await UpdateAsync(machine, version, members);
            Assert.AreEqual(expected, await machine.StartAsync(), version);
            Assert.AreEqual(changes, files != ReadFiles(machine), version);
        }
    }

    [TestMethod]
    public async Task ARemovedSetting_StaysInTheFile_AndIsAProblem()
    {
        await using SettingsMachine machine = Create("""{"label1":"a"}""");
        string files = ReadFiles(machine);
        await UpdateAsync(machine, "v3", """ "label": { "description": "A name.", "type": "string", "maxLength": 9, "default": "new" } """);
        Assert.AreEqual("{}", await machine.StartAsync());
        SettingsState state = await machine.ReadAsync();
        Assert.AreEqual(new SettingProblem("label1", "What this machine sets does not count: There is no such setting."), state.Problems.Single());
        Assert.AreEqual("""{"label1":"a"}""", state.Overrides);
        Assert.AreEqual(files, ReadFiles(machine));
    }

    [TestMethod]
    public async Task Search_LeadsFromTheOldNameToTheNewOne()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        Assert.AreEqual(new SettingMatch(Clock, "sources", "This replaces 'servers1'. Sources."), (await client.SearchAsync("servers1")).Single());
        Assert.AreEqual(new SettingMatch(Clock, "nets", "This replaces 'cards1'. Networks."), (await client.SearchAsync("cards1 ip")).Single());

        // Each one is there once, and none with its old name.
        SettingMatch[] all = await client.SearchAsync("a");
        CollectionAssert.AllItemsAreUnique(all.Select(static match => match.Path).ToArray());
        Assert.DoesNotContain(static match => match.Path.Contains('1'), all);
    }
}
