// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What the clients of <c>melody.settings</c> read, and the check of a change that nobody makes.</summary>
[TestClass]
public sealed class SettingsReadingTests
{
    private const string Card = "52:54:00:12:34:56", OtherCard = "52:54:00:12:34:57";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task Declarations_NeedNoPermission_AndNoProcess()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        ISettings client = machine.Open();
        Assert.AreSequenceEqual([new SettingsGroup(Clock, Clock, "The settings.", "None", false), new SettingsGroup(Display, Clock, "The settings.", "None", false)], await client.ListAsync());
        Assert.AreEqual(Display, (await client.ListAsync(Clock)).Single().Name);
        Assert.IsEmpty(await client.ListAsync(Display));

        JsonNode schema = JsonNode.Parse(await client.DescribeAsync(Clock))!;
        Assert.AreEqual("The time zone.", schema["properties"]!["zone"]!["description"]!.GetValue<string>());
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => client.DescribeAsync("sample.nobody"));

        await RefusedAsync(JsonRpcErrorCodes.Denied, () => client.CheckAsync(Clock, [new("zone", SettingEditKind.Reset)]));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => FirstAsync(client.WatchAsync(Clock)));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => client.ChangeAsync(new SettingsRequest(new string('0', 32), Clock, "", [])));
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    public async Task Search_FindsNamesAndDescriptions()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        ISettings client = machine.Open();
        Assert.AreSequenceEqual([new SettingMatch(Clock, "cards/*/address", "The address.")], await client.SearchAsync("ADDR"));
        Assert.AreSequenceEqual([$"{Clock}:zone"], (await client.SearchAsync("  time zone ")).Select(static match => $"{match.Group}:{match.Path}"));

        // The name of the group counts more than a description.
        Assert.AreSequenceEqual([$"{Display}:place", $"{Clock}:place"], (await client.SearchAsync("place")).Select(static match => $"{match.Group}:{match.Path}").OrderByDescending(static match => match.Length));
        Assert.IsEmpty(await client.SearchAsync("zone gateway"));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.SearchAsync("  "));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.SearchAsync(new string('a', SettingsManager.MaxWordsLength + 1)));
    }

    /// <summary>The schema travels as a text, so each quotation mark of it needs an escape.</summary>
    [TestMethod]
    public async Task LargestSchema_FitsIntoAMessage()
    {
        string members = string.Join(", ", Enumerable.Range(0, 330).Select(static i => $$""" "s{{i:000}}": { "description": "x", "type": "string", "maxLength": 9, "x-format": "TimeZone", "default": "UTC" }"""));
        await using SettingsMachine machine = new(_folder, members: members);
        Assert.IsGreaterThan(SettingsSchema.MaxBytes * 9 / 10, (await machine.Open().DescribeAsync(Clock)).Length);
        Assert.HasCount(SettingsManager.MaxMatches, await machine.Open().SearchAsync("s"));
        SettingsState state = await FirstAsync(machine.Open(permissions: "read").WatchAsync(Clock));
        Assert.HasCount(330, state.Values);
    }

    [TestMethod]
    public async Task State_HasTheValuesTheirSourceAndWhatIsWrong()
    {
        const string Image = $$"""{ "place": "image", "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, Image, new BootSetting(Clock, "zone", new string('x', 21)));
        ISettings client = machine.Open(permissions: "read");
        SettingsState state = await FirstAsync(client.WatchAsync(Clock));
        Assert.AreEqual((Clock, 0, "{}"), (state.Group, state.Revision, state.Overrides));
        Assert.IsNull(state.Trial);
        Assert.IsNull(state.Notice);
        Assert.AreSequenceEqual(
        [
            new SettingValue("zone", "\"UTC\"", "default"), new SettingValue("place", "\"image\"", "image"),
            new SettingValue($"cards/{Card}/address", "\"10.0.0.1/8\"", "image"), new SettingValue($"cards/{Card}/gateway", "null", "default"),
        ], state.Values);
        Assert.AreSequenceEqual([new SettingProblem("zone", "What the kernel command line sets does not count: This must have at most 20 characters.")], state.Problems);

        machine.Owner = machine.Owner with { IsTemporary = true };
        StringAssert.Contains((await FirstAsync(client.WatchAsync(Clock))).Notice, "deployed from the PC");
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => FirstAsync(client.WatchAsync("sample.nobody")));
    }

    [TestMethod]
    public async Task Watch_GivesEachNewState_AndNoOther()
    {
        await using SettingsMachine machine = new(_folder, """{ "place": "image" }""", hasDisplay: true);
        var states = new List<SettingsState>();
        Task watching = WatchAsync();
        await UntilAsync(1);
        await machine.ChangeAsync("zone", "UTC");
        await UntilAsync(2);
        Assert.AreEqual((1, """{"zone":"UTC"}"""), (states[1].Revision, states[1].Overrides));

        // A change of another group and a start with the same values are nothing new.
        await machine.ChangeAsync("place", "", Display);
        await machine.StartAsync();
        await machine.StopAsync();
        machine.Check = static (_, values) => values.Contains("image") ? [new SettingProblem("place", "Not there.")] : [];
        await machine.StartAsync();
        await UntilAsync(3);
        Assert.AreEqual("\"\"", states[2].Values.Single(static value => value.Path == "place").Value);
        Assert.AreEqual("What the image sets does not count: Not there.", states[2].Problems.Single().Text);
        Assert.HasCount(3, states.Select(static state => state.View).Distinct());

        // The group stays, and belongs to somebody else.
        BootPlan plan = machine.Harness.Manager.Plan;
        await machine.StopAsync();
        machine.Owner = new SettingsOwner("nuget.org/Somebody", IsTemporary: false);
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan with { Services = [plan.Services[0] with { Path = "other" }] }, manager.Policy));
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => watching);
        Assert.HasCount(3, states);

        // The new owner begins with nothing.
        ISettings client = machine.Open(permissions: "read");
        await using IAsyncEnumerator<SettingsState> next = client.WatchAsync(Clock).GetAsyncEnumerator();
        Assert.IsTrue(await next.MoveNextAsync().AsTask().WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual("{}", next.Current.Overrides);
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan with { Targets = new() { ["test"] = new() }, Services = [] }, manager.Policy));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => next.MoveNextAsync().AsTask());
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan, manager.Policy));

        async Task WatchAsync()
        {
            await foreach (SettingsState state in machine.Open(permissions: "read").WatchAsync(Clock))
            {
                lock (states) states.Add(state);
            }
        }

        async Task UntilAsync(int count)
        {
            using var timeout = new CancellationTokenSource(ManagerHarness.Timeout);
            while (true)
            {
                lock (states)
                {
                    if (states.Count >= count) break;
                }
                await Task.Delay(1, timeout.Token);
            }
            await machine.Harness.SettleAsync();
        }
    }

    /// <summary>Another System can have the same numbers for other values.</summary>
    [TestMethod]
    public async Task ViewOfAnEarlierSystem_IsAnotherOne()
    {
        await using SettingsMachine first = new(_folder), second = new(_folder);
        Assert.AreNotEqual((await FirstAsync(first.Open(permissions: "read").WatchAsync(Clock))).View, (await FirstAsync(second.Open(permissions: "read").WatchAsync(Clock))).View);
    }

    [TestMethod]
    public async Task Check_AsksTheServiceThatRuns_AndChangesNothing()
    {
        await using SettingsMachine machine = new(_folder, $$"""{ "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""");
        ISettings client = machine.Open(permissions: "read");
        SettingEdit[] edits = [new($"cards/{Card}/address", SettingEditKind.Set, "\"10.0.0.2/8\""), new($"cards/{Card}/gateway", SettingEditKind.Set, "\"10.0.0.2\"")];

        // Nobody starts a service for this.
        Assert.IsEmpty(await client.CheckAsync(Clock, edits));
        Assert.IsEmpty(machine.Harness.Launcher.Processes);

        await machine.StartAsync();
        machine.Checks.Clear();
        machine.Check = static (_, values) => values.Contains("gateway") ? [new SettingProblem($"cards/{Card}/gateway", "This is the machine itself.")] : [];
        SettingsState before = await FirstAsync(client.WatchAsync(Clock));
        Assert.AreSequenceEqual([new SettingProblem($"cards/{Card}/gateway", "This is the machine itself.")], await client.CheckAsync(Clock, edits));
        Assert.AreSequenceEqual([$$$$"""{"cards":{"{{{{Card}}}}":{"address":"10.0.0.2/8","gateway":"10.0.0.2"}}}"""], machine.Checks);
        Assert.IsEmpty(await client.CheckAsync(Clock, edits[..1]));
        Assert.AreEqual(before.View, (await FirstAsync(client.WatchAsync(Clock))).View);
        Assert.IsFalse(Directory.Exists(machine.Root));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));

        // What the schema refuses does not reach the service.
        machine.Checks.Clear();
        Assert.AreSequenceEqual(["zone", "other", $"cards/{Card}"], (await client.CheckAsync(Clock,
            [new("zone", SettingEditKind.Set, "1"), new("other", SettingEditKind.Reset), .. edits[..1], new($"cards/{Card}", SettingEditKind.Remove)])).Select(static problem => problem.Path));
        Assert.IsEmpty(machine.Checks);
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.CheckAsync(Clock, []));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.CheckAsync(Clock, [.. Enumerable.Range(0, SettingsManager.MaxEdits + 1).Select(static i => new SettingEdit($"s{i}", SettingEditKind.Reset))]));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => client.CheckAsync("sample.nobody", edits));
    }

    /// <summary>What the service has refused at its start does not count now, so another change does not try it again.</summary>
    [TestMethod]
    public async Task Check_IsAboutTheChange_AndNotAboutWhatWasWrongBefore()
    {
        await using SettingsMachine machine = new(_folder, """{ "place": "wrong" }""");
        machine.Store($$"""{"cards":{"{{Card}}":{"address":"10.0.0.1/8"} } }""");
        machine.Check = static (_, values) => [.. values.Contains("wrong") ? [new SettingProblem("place", "Not there.")] : Array.Empty<SettingProblem>(),
            .. values.Contains("10.0.0.1") ? [new SettingProblem($"cards/{Card}", "Not this address.")] : Array.Empty<SettingProblem>()];
        Assert.AreEqual("{}", await machine.StartAsync());
        machine.Checks.Clear();

        ISettings client = machine.Open(permissions: "read");
        Assert.IsEmpty(await client.CheckAsync(Clock, [new("zone", SettingEditKind.Set, "\"new\"")]));
        Assert.AreSequenceEqual(["""{"zone":"new"}"""], machine.Checks);
        Assert.AreEqual("Not there.", (await client.CheckAsync(Clock, [new("place", SettingEditKind.Set, "\"wrong again\"")])).Single().Text);
        Assert.AreEqual("Not this address.", (await client.CheckAsync(Clock, [new($"cards/{Card}/gateway", SettingEditKind.Set, "\"10.0.0.9\"")])).Single().Text);
    }

    [TestMethod]
    public async Task Check_OfWhatTheCommandLineHides()
    {
        BootSetting[] commandLine = [new(Clock, "zone", "kernel"), new(Clock, $"cards/{Card}/address", "10.0.0.1/8")];
        await using (SettingsMachine machine = new(_folder, hasDisplay: false, commandLine: commandLine))
        {
            // Nothing breaks, so the change is possible. The service also checks the values that count later.
            await machine.StartAsync();
            machine.Checks.Clear();
            machine.Check = static (_, values) => values.Contains("wrong") ? [new SettingProblem("zone", "Not this zone.")] : [];
            ISettings client = machine.Open(permissions: "read");
            Assert.AreEqual("Not this zone.", (await client.CheckAsync(Clock, [new("zone", SettingEditKind.Set, "\"wrong\"")])).Single().Text);
            Assert.HasCount(2, machine.Checks);
        }

        await using (SettingsMachine machine = new(_folder, commandLine: commandLine, risk: SettingRisk.LosesConnection))
        {
            ISettings client = machine.Open(permissions: "read");
            StringAssert.Contains((await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(Clock, [new("zone", SettingEditKind.Set, "\"new\"")]))).Message, "'zone'");
            JsonRpcException refusal = await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(Clock, [new($"cards/{Card}", SettingEditKind.Remove)]));
            Assert.Contains("'cards'", refusal.Message);
            Assert.DoesNotContain(Card, refusal.Message);
            Assert.IsEmpty(await client.CheckAsync(Clock, [new($"cards/{OtherCard}/address", SettingEditKind.Set, "\"10.0.0.2/8\"")]));
        }
    }

    [TestMethod]
    public async Task Check_OfOneClient_IsTheOnlyOne()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.StartAsync();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await machine.Harness.ProcessAsync(Clock, process => process.OnCheckSettings = (_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        });
        ISettings client = machine.Open(permissions: "read");
        SettingEdit[] edits = [new("zone", SettingEditKind.Set, "\"new\"")];
        Task<SettingProblem[]> first = client.CheckAsync(Clock, edits);
        await asked.Task.WaitAsync(ManagerHarness.Timeout);
        await RefusedAsync(SettingsErrorCodes.Busy, () => client.CheckAsync(Clock, edits));

        // The time is over, but the process still has the values.
        await machine.Harness.AdvanceAsync(SettingsManager.CheckTimeout);
        StringAssert.Contains((await RefusedAsync(JsonRpcErrorCodes.WrongState, () => first)).Message, "within 5 seconds");
        await RefusedAsync(SettingsErrorCodes.Busy, () => client.CheckAsync(Clock, edits));
        await machine.Harness.ProcessAsync(Clock, _ => answer.SetResult([new("zone", "Too late.")]));
        await machine.Harness.ProcessAsync(Clock, static process => process.OnCheckSettings = static (_, _) => Task.FromResult<SettingProblem[]>([]));
        Assert.IsEmpty(await client.CheckAsync(Clock, edits));
    }

    [TestMethod]
    public async Task Check_WhoseProcessEnds_DoesNotUseItsLateAnswer()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.StartAsync();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await machine.Harness.ProcessAsync(Clock, process => process.OnCheckSettings = (_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        });
        ISettings client = machine.Open(permissions: "read");
        SettingEdit[] edits = [new("zone", SettingEditKind.Set, "\"new\"")];
        Task<SettingProblem[]> first = client.CheckAsync(Clock, edits);
        await asked.Task.WaitAsync(ManagerHarness.Timeout);
        await machine.StopAsync();
        await machine.StartAsync();

        // The new process owes no answer.
        Assert.IsEmpty(await client.CheckAsync(Clock, edits));
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        StringAssert.Contains((await RefusedAsync(JsonRpcErrorCodes.WrongState, () => first)).Message, "has ended");
    }

    [TestMethod]
    public async Task Check_WithAnAnswerThatIsNone()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.StartAsync();
        ISettings client = machine.Open(permissions: "read");
        SettingEdit[] edits = [new("zone", SettingEditKind.Set, "\"new\"")];
        await AnswerAsync(null!, new SettingProblem(string.Empty, "The service refuses the values, and gives no reason."));
        await AnswerAsync([null!], new SettingProblem(string.Empty, "The service refuses this, and gives no reason."));
        await AnswerAsync([new("nothing/here", "a\nb" + new string('x', 500))], new SettingProblem(string.Empty, "a b" + new string('x', SettingProblems.MaxTextLength - 3)));
        machine.Check = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.InternalError, "private");
        Assert.AreEqual("The service could not check these values.", (await client.CheckAsync(Clock, edits)).Single().Text);
        machine.Check = static (_, _) => [.. Enumerable.Repeat(new SettingProblem("zone", "Wrong."), 100)];
        Assert.HasCount(SettingProblems.MaxCount, await client.CheckAsync(Clock, edits));

        async Task AnswerAsync(SettingProblem[] answer, SettingProblem expected)
        {
            machine.Check = (_, _) => answer;
            Assert.AreEqual(expected, (await client.CheckAsync(Clock, edits)).Single());
        }
    }

    [TestMethod]
    public async Task Check_OfTooManyBytes()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        ISettings client = machine.Open(permissions: "read");
        StringAssert.Contains((await client.CheckAsync(Clock, [new("place", SettingEditKind.Set, $"\"{new string('x', SettingsChecker.MaxBytes)}\"")])).Single().Text, "at most 49152 are possible");

        // The state has the value twice: in the overrides, and as the value that counts.
        StringAssert.Contains((await client.CheckAsync(Clock, [new("place", SettingEditKind.Set, $"\"{new string('x', SettingsManager.MaxStateBytes / 2)}\"")])).Single().Text, "that an answer can have");
        Assert.IsEmpty(await client.CheckAsync(Clock, [new("place", SettingEditKind.Set, $"\"{new string('x', SettingsManager.MaxStateBytes / 3)}\"")]));
    }

    private static async Task<T> FirstAsync<T>(IAsyncEnumerable<T> items)
    {
        using var timeout = new CancellationTokenSource(ManagerHarness.Timeout);
        await foreach (T item in items.WithCancellation(timeout.Token)) return item;
        throw new AssertFailedException("The stream has nothing.");
    }
}
