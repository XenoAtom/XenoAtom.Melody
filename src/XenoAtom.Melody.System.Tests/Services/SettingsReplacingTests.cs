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
        await using SettingsMachine machine = Create("""{"servers1":["a"],"label1":"a","host1":"a","cards1":{"a":{"ip":"1"}},"other":true}""");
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
    public async Task AResultThatIsTooLarge_CostsOnlyItsSource()
    {
        await using SettingsMachine machine = Create("""{"host1":"a","label":"b","other":true}""");
        machine.Replace = static (_, _) => Task.FromResult(new JsonObject { ["hosts"] = new JsonArray([.. Enumerable.Range(0, 20).Select(static _ => JsonValue.Create(new string('x', 3000)))]) }.ToJsonString());
        AssertJson("""{"label":"b","other":true}""", await machine.StartAsync());
        Assert.Contains("to more than the 49152 bytes", (await machine.ReadAsync()).Problems.Single().Text);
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
        machine.Harness.Launcher.Prepare = static process =>
        {
            process.OnPing = static () => throw new JsonRpcException(JsonRpcErrorCodes.InternalError, "It does not work.");
        };
        await machine.Harness.RunAsync(static manager => manager.Request(Clock, StartReason.Demand, "test"));
        for (int i = 0; i < 60 && await machine.Harness.GetStateAsync(Clock) != ServiceState.Failed; i++) await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Failed, await machine.Harness.GetStateAsync(Clock));
        Assert.IsEmpty(machine.Conversions);
        machine.Harness.Launcher.Prepare = null;
        await ChangeAsync(machine, machine.OpenEditor(), Set("label", "\"good\""));
        AssertJson("""{"label":"good","sources":{"a":{"order":1}}}""", GetStartSettings(machine));
        Assert.HasCount(1, machine.Conversions);
        AssertJson("""{"servers1":["a"],"label":"good"}""", machine.ReadFile()!.Value.Values);
        Assert.AreEqual("label=good@machine sources/a/order=1@machine", Describe(await machine.ReadAsync()));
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
