// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>A program asks for a change of settings, and another client answers for a person.</summary>
[TestClass]
public sealed class SettingsProposalTests
{
    private const string Card = "52:54:00:12:34:56";
    private const string Paris = """{"zone":"Paris"}""", Rome = """{"zone":"Rome"}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("melody-settings-proposal-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private static SettingEdit Zone(string value) => new("zone", SettingEditKind.Set, $"\"{value}\"");

    /// <summary>Starts the service with the zone Rome, which is already saved.</summary>
    private static async Task<(ISettings Asker, ISettings Person)> StartAsync(SettingsMachine machine)
    {
        machine.Store("""{"zone":"Rome"}""");
        Assert.Contains("\"zone\":\"Rome\"", await machine.StartAsync());
        return (machine.OpenAsker(), machine.OpenEditor());
    }

    /// <summary>Asks for a change of the values that count now.</summary>
    private static async Task<string> AskAsync(ISettings asker, params SettingEdit[] edits)
    {
        string group = (await asker.ListAsync()).First().Name, id = CreateId();
        SettingProblem[] problems = await asker.ProposeAsync(new SettingsRequest(id, group, (await ReadAsync(asker, group)).View, edits, "For the test")).WaitAsync(ManagerHarness.Timeout);
        Assert.IsEmpty(problems, string.Join('|', (IEnumerable<SettingProblem>)problems));
        return id;
    }

    private static async Task<SettingsProposal[]> ListAsync(ISettings person)
    {
        await foreach (SettingsProposal[] open in person.WatchProposalsAsync().WithTimeout()) return open;
        throw new InvalidOperationException("The stream has ended.");
    }

    private static async Task<SettingsQuestion> GetAsync(ISettings person) => await person.GetProposalAsync((await ListAsync(person)).Single().Number).WaitAsync(ManagerHarness.Timeout);

    private static async Task<string> AllowAsync(ISettings person, SettingsQuestion question)
    {
        string id = CreateId();
        Assert.IsEmpty(await person.AllowAsync(question.Proposal.Number, question.View, id).WaitAsync(ManagerHarness.Timeout));
        return id;
    }

    /// <summary>The question has ended, and nothing else has happened.</summary>
    private static async Task<string?> AssertEndedAsync(SettingsMachine machine, ISettings asker, string id, ISettings person, string result = SettingsResult.Expired, int processes = 1)
    {
        SettingsChange end = await UntilAsync(asker, id);
        Assert.AreEqual((result, result), (end.Result, end.Step));
        Assert.IsNotNull(end.Proposal);
        Assert.IsEmpty(await ListAsync(person));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => person.GetProposalAsync(end.Proposal.Value));
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual(processes, machine.Harness.Launcher.Count(machine.Service));
        return end.Error;
    }

    [TestMethod]
    public async Task Question_ShowsWhatWouldChange_AndNothingChanges()
    {
        const string image = $$"""{ "zone": "Oslo", "place": "roof", "cards": { "{{Card}}": { "address": "10.0.0.1/8" } } }""";
        await using SettingsMachine machine = new(_folder, image);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        SettingsState before = await ReadAsync(person);
        string id = await AskAsync(asker, new("zone", SettingEditKind.Reset), new("place", SettingEditKind.Set, "\"roof\""), new($"cards/{Card}", SettingEditKind.Remove), new("cards/02-00-00-00-00-01/address", SettingEditKind.Set, "\"10.0.0.2/8\""));
        SettingsChange state = await UntilAsync(asker, id, "asking");
        Assert.AreEqual(new SettingsChange(SettingsResult.Running, "asking", SecondsLeft: 600, Proposal: 1), state);

        SettingsProposal proposal = (await ListAsync(person)).Single();
        Assert.AreEqual(new SettingsProposal(1, "sample.asker", null, Clock, "None"), proposal);
        SettingsQuestion question = await person.GetProposalAsync(1);
        Assert.AreEqual((proposal, before.View, "For the test"), (question.Proposal, question.View, question.Reason));
        CollectionAssert.AreEquivalent(new SettingDifference[]
        {
            new("zone", "The time zone.", "reset", new("zone", "\"Rome\"", "machine"), new("zone", "\"Oslo\"", "image"), "\"Rome\"", null),

            // The same value counts, but another image does not change it any more.
            new("place", "Where it is.", "set", new("place", "\"roof\"", "image"), new("place", "\"roof\"", "machine"), null, "\"roof\""),
            new($"cards/{Card}", "The cards.", "remove", new($"cards/{Card}", """{"address":"10.0.0.1/8"}""", "image"), null, null, "null"),
            new("cards/02:00:00:00:00:01", "The cards.", "set", null, new("cards/02:00:00:00:00:01", """{"address":"10.0.0.2/8"}""", "machine"), null, """{"address":"10.0.0.2/8"}"""),
        }, question.Changes);

        Assert.AreEqual(before.View, (await ReadAsync(person)).View);
        Assert.IsNull((await ReadAsync(person)).Trial);
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy), "Nothing waits for a person.");
    }

    /// <summary>With one entry less, one counts that was too many before. A person has to see this too.</summary>
    [TestMethod]
    public async Task Question_ShowsWhatElseWouldCountThen()
    {
        const string image = """{ "cards": { "02:00:00:00:00:01": { "address": "10.0.0.1/8" }, "02:00:00:00:00:02": { "address": "10.0.0.2/8" } } }""";
        await using SettingsMachine machine = new(_folder, image, new BootSetting(Clock, "cards/02:00:00:00:00:03/address", "10.0.0.3/8"));
        (ISettings asker, ISettings person) = await StartAsync(machine);
        SettingsState before = await ReadAsync(person);
        string[] Get(SettingsState state) => [.. state.Values.Where(static value => value.Path.EndsWith("/address", StringComparison.Ordinal)).Select(static value => value.Path)];
        await AskAsync(asker, new SettingEdit("cards/02:00:00:00:00:01", SettingEditKind.Remove));
        SettingsQuestion question = await GetAsync(person);
        string id = await AllowAsync(person, question);
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(person, id);
        string[] changed = [.. Get(before).Except(Get(await ReadAsync(person))).Concat(Get(await ReadAsync(person)).Except(Get(before))).Select(static path => path[..^"/address".Length])];
        Assert.IsNotEmpty(changed);
        foreach (string path in changed) Assert.IsTrue(Array.Exists(question.Changes, change => change.Path == path && change.Before != change.After), path);
    }

    [TestMethod]
    [DataRow(SettingRisk.None)]
    [DataRow(SettingRisk.LosesConnection)]
    [DataRow(SettingRisk.WeakensSecurity)]
    public async Task AllowedChange_RunsAsEachOther_AndNamesBoth(SettingRisk risk)
    {
        await using SettingsMachine machine = new(_folder, risk: risk);
        (_, ISettings person) = await StartAsync(machine);
        ISettings asker = machine.ConnectPc(Pc('a', "desk")).GetClient<ISettings>();
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        Assert.AreEqual(new SettingsProposal(1, "melody.devlink", "desk", Clock, risk.ToString()), question.Proposal);
        string id = await AllowAsync(person, question);
        Assert.IsEmpty(await ListAsync(person));
        Assert.AreEqual(new SettingsTrial("melody.devlink", "desk", "For the test", 10), (await ReadAsync(person)).Trial! with { SecondsLeft = 10 });

        // Both follow the change with their own ids.
        foreach ((ISettings client, string own) in new[] { (person, id), (asker, asked) }) Assert.AreEqual(1, (await UntilAsync(client, own, "watching")).Proposal);
        await machine.Harness.AdvanceAsync(3);
        if (risk == SettingRisk.LosesConnection)
        {
            Assert.IsTrue((await UntilAsync(person, id, "confirming")).NeedsConfirmation);
            Assert.IsFalse((await UntilAsync(asker, asked, "confirming")).NeedsConfirmation);
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => asker.ConfirmAsync(asked));
            await RefusedAsync(JsonRpcErrorCodes.NotFound, () => asker.ConfirmAsync(id));
            Assert.AreEqual((1, Rome), machine.ReadFile());
            await person.ConfirmAsync(id).WaitAsync(ManagerHarness.Timeout);
        }
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 2, Proposal: 1), await machine.EndAsync(person, id));
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 2, Proposal: 1), await UntilAsync(asker, asked));
        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        SettingsRevision revision = (await ReadHistoryAsync(person)).First();
        Assert.AreEqual(("melody.devlink", "desk", "For the test", "sample.editor"), (revision.By, revision.For, revision.Reason, revision.AllowedBy));

        // Each number is used once, and a new question can come now.
        await AskAsync(asker, Zone("Rome"));
        Assert.AreEqual(2, (await ListAsync(person)).Single().Number);
    }

    [TestMethod]
    public async Task ChangeThatFails_EndsForBoth()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris")), id = await AllowAsync(person, await GetAsync(person));
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(60);
        SettingsChange end = await machine.EndAsync(person, id);
        Assert.AreEqual((SettingsResult.Undone, 1), (end.Result, end.Proposal));
        Assert.AreEqual(end, await UntilAsync(asker, asked));
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    [TestMethod]
    public async Task RefusedQuestion_ChangesNothing()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string view = (await ReadAsync(person)).View, asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => person.RefuseAsync(1, "another view"));
        await person.RefuseAsync(1, question.View).WaitAsync(ManagerHarness.Timeout);
        Assert.IsNull(await AssertEndedAsync(machine, asker, asked, person, SettingsResult.Refused));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => person.AllowAsync(1, question.View, CreateId()));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => person.RefuseAsync(1, question.View));
        Assert.AreEqual(((1, Rome), view), (machine.ReadFile()!.Value, (await ReadAsync(person)).View));
        await AskAsync(asker, Zone("Oslo"));
    }

    /// <summary>A program with all three rights would otherwise be its own person.</summary>
    [TestMethod]
    public async Task Program_CannotAnswerItsOwnQuestion()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.WeakensSecurity);
        (_, ISettings person) = await StartAsync(machine);
        ISettings asker = machine.Open("sample.all", "read", "propose", "change");
        await RefusedAsync(SettingsErrorCodes.NeedsPerson, () => BeginAsync(asker, Zone("Paris")));
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(asker);

        // Another connection, such as the one of its next process
        ISettings again = machine.Open("sample.all", "read", "propose", "change");
        foreach (ISettings own in new[] { asker, again })
        {
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => own.AllowAsync(1, question.View, CreateId()));
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => own.RefuseAsync(1, question.View));
        }
        await UntilAsync(again, asked, "asking");

        string id = await AllowAsync(person, question);
        await UntilAsync(person, id, "watching");
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => again.ConfirmAsync(asked));
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(person, id)).Result);
    }

    /// <summary>All PCs come over the same service. The key counts, and not the name.</summary>
    [TestMethod]
    public async Task Pc_CannotAnswerItsOwnQuestion_ButAnotherOneCan()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        ISettings desk = machine.ConnectPc(Pc('a', "desk")).GetClient<ISettings>(), laptop = machine.ConnectPc(Pc('b', "desk")).GetClient<ISettings>();
        string asked = await AskAsync(desk, Zone("Paris"));
        SettingsQuestion question = await GetAsync(laptop);
        ISettings again = machine.ConnectPc(Pc('a', "another name")).GetClient<ISettings>();
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => again.AllowAsync(1, question.View, CreateId()));
        await RefusedAsync(JsonRpcErrorCodes.Exhausted, () => AskAsync(again, Zone("Oslo")));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => UntilAsync(laptop, asked));
        await UntilAsync(laptop, await AllowAsync(laptop, question), "watching");
        await UntilAsync(again, asked, "watching");
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(again, asked);
        SettingsRevision revision = (await ReadHistoryAsync(laptop)).First();
        Assert.AreEqual(("desk", "desk"), (revision.For, revision.AllowedBy));
    }

    [TestMethod]
    public async Task TwoAnswers_TheFirstOneCounts()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        ISettings another = machine.OpenEditor("sample.other");
        var answer = new TaskCompletionSource<SettingProblem[]>();
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        string id = CreateId();
        Task<SettingProblem[]> first = person.AllowAsync(1, question.View, id);
        await machine.Harness.SettleAsync();
        while (await machine.Harness.RunAsync(_ => machine.Gate.Busy) is null) await Task.Delay(1);

        // Each of them, while System still checks the first answer
        await RefusedAsync(SettingsErrorCodes.Busy, () => another.AllowAsync(1, question.View, CreateId()));
        await RefusedAsync(SettingsErrorCodes.Busy, () => another.RefuseAsync(1, question.View));
        await RefusedAsync(SettingsErrorCodes.Busy, () => person.AllowAsync(1, question.View, CreateId()));

        // The same one, after a lost reply
        Task<SettingProblem[]> repeated = person.AllowAsync(1, question.View, id);
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => person.AllowAsync(2, question.View, id));
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        Assert.IsEmpty(await first.WaitAsync(ManagerHarness.Timeout));
        Assert.IsEmpty(await repeated.WaitAsync(ManagerHarness.Timeout));
        Assert.IsEmpty(await person.AllowAsync(1, question.View, id).WaitAsync(ManagerHarness.Timeout));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => another.AllowAsync(1, question.View, CreateId()));
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(person, id);
        Assert.AreEqual(SettingsResult.Saved, (await UntilAsync(asker, asked)).Result);
        Assert.IsEmpty(await person.AllowAsync(1, question.View, id).WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Question_EndsAfterTenMinutes(bool isTimerLate)
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        machine.Harness.Time.ClockError = TimeSpan.FromDays(-400);
        await machine.Harness.AdvanceAsync(599.9);
        Assert.AreEqual(1, (await UntilAsync(asker, asked, "asking")).SecondsLeft);
        await GetAsync(person);
        if (isTimerLate)
        {
            machine.Harness.Time.DelayTimers(TimeSpan.FromSeconds(0.1));
            await RefusedAsync(JsonRpcErrorCodes.NotFound, () => person.AllowAsync(1, question.View, CreateId()));
        }
        else
        {
            await machine.Harness.AdvanceAsync(0.1);
        }
        Assert.Contains("10 minutes", (await AssertEndedAsync(machine, asker, asked, person))!);
        await AskAsync(asker, Zone("Paris"));
    }

    /// <summary>System can end each question while it checks the answer.</summary>
    [TestMethod]
    [DataRow("time")]
    [DataRow("right")]
    [DataRow("right of the person")]
    [DataRow("PC")]
    [DataRow("owner")]
    public async Task Question_CanEndDuringTheAnswer(string reason)
    {
        await using SettingsMachine machine = new(_folder);
        (_, ISettings person) = await StartAsync(machine);
        ISettings asker = reason == "PC" ? machine.ConnectPc(Pc('a', "desk")).GetClient<ISettings>() : machine.OpenAsker();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        if (reason == "time") await machine.Harness.AdvanceAsync(599);
        string id = CreateId();
        Task allowed = person.AllowAsync(1, question.View, id);
        while (await machine.Harness.RunAsync(_ => machine.Gate.Busy) is null) await Task.Delay(1);
        switch (reason)
        {
            case "time": await machine.Harness.AdvanceAsync(1); break;
            case "right": await machine.GrantAsync("sample.asker", "read"); break;
            case "right of the person": await machine.GrantAsync("sample.editor", "read"); break;
            case "PC": await machine.RemovePcAsync(Pc('a', "desk")); break;
            case "owner": await machine.Harness.RunAsync(_ => machine.Owner = new SettingsOwner("another", IsTemporary: false)); break;
        }
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        await RefusedAsync(reason == "right of the person" ? JsonRpcErrorCodes.Denied : JsonRpcErrorCodes.NotFound, () => allowed);
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => UntilAsync(person, id));
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
        Assert.AreEqual((1, Rome), machine.ReadFile());
        ISettings another = machine.OpenEditor("sample.other");
        if (reason == "right of the person") Assert.HasCount(1, await ListAsync(another), "Somebody else can still answer.");
        else if (reason == "PC") Assert.IsEmpty(await ListAsync(another));
        else await AssertEndedAsync(machine, asker, asked, another);
    }

    /// <summary>What the person has seen does not count any more. The view would refuse the answer too, but then the question would stay until its time is over.</summary>
    [TestMethod]
    [DataRow("change")]
    [DataRow("undone change")]
    [DataRow("package")]
    [DataRow("owner")]
    [DataRow("right")]
    [DataRow("asker")]
    public async Task Question_EndsWhenItDoesNotFitAnyMore(string reason)
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        int processes = 1;
        switch (reason)
        {
            case "change":
            case "undone change":
                string id = await BeginAsync(person, Zone("Oslo"));
                await UntilAsync(person, id, "watching");
                if (reason == "undone change") await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
                await machine.Harness.AdvanceAsync(3);
                await machine.EndAsync(person, id);
                processes = reason == "change" ? 2 : 3;
                break;
            case "package":
                await machine.StopAsync();
                await machine.Harness.RunAsync(manager => manager.ChangePlan(manager.Plan with { Services = [manager.Plan.Services[0] with { }, .. manager.Plan.Services[1..]] }, manager.Policy));
                await machine.StartAsync();
                processes = 2;
                break;
            case "owner":
                await machine.Harness.RunAsync(_ => machine.Owner = new SettingsOwner("another", IsTemporary: false));
                break;
            case "right":
                await machine.GrantAsync("sample.asker", "read");
                break;
            case "asker":
                await machine.GrantAsync("sample.asker", null);
                break;
        }
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => person.AllowAsync(1, question.View, CreateId()));
        Assert.Contains(reason is "right" or "asker" ? "may not ask" : "have changed", (await AssertEndedAsync(machine, asker, asked, person, processes: processes))!);
    }

    /// <summary>A restart of the service, a change elsewhere and another plan leave the question open, and so does everything that can be over in a moment.</summary>
    [TestMethod]
    public async Task Question_StaysAsLongAsItFits()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        Task Allow() => person.AllowAsync(1, question.View, CreateId());

        string id = CreateId();
        Assert.IsEmpty(await person.ChangeAsync(new SettingsRequest(id, Display, (await ReadAsync(person, Display)).View, [new("place", SettingEditKind.Set, "\"here\"")])));
        await RefusedAsync(SettingsErrorCodes.Busy, Allow);
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(person, id);
        await machine.GrantAsync("sample.other", "read");

        machine.FindTrial = static () => Task.FromResult<string?>("A package is tried now.");
        await RefusedAsync(JsonRpcErrorCodes.WrongState, Allow);
        machine.FindTrial = static () => Task.FromResult<string?>(null);
        await machine.StopAsync();
        await RefusedAsync(JsonRpcErrorCodes.WrongState, Allow);
        await machine.StartAsync();
        Assert.AreEqual(question.View, (await GetAsync(person)).View);

        id = await AllowAsync(person, question);
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(person, id);
        Assert.AreEqual(SettingsResult.Saved, (await UntilAsync(asker, asked)).Result);
        Assert.AreEqual((2, Paris), machine.ReadFile());
    }

    [TestMethod]
    public async Task ServiceThatRefusesTheValuesNow_EndsTheQuestion()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        machine.Check = static (_, _) => [new SettingProblem("zone", "Not now.")];
        Assert.AreEqual(new SettingProblem("zone", "Not now."), (await person.AllowAsync(1, question.View, CreateId())).Single());
        Assert.Contains("Not now.", (await AssertEndedAsync(machine, asker, asked, person))!);
    }

    /// <summary>The first question of the next System has the same number.</summary>
    [TestMethod]
    public async Task AnswerForAnEarlierSystem_IsRefused()
    {
        string view;
        await using (SettingsMachine machine = new(_folder))
        {
            (ISettings asker, ISettings person) = await StartAsync(machine);
            await AskAsync(asker, Zone("Paris"));
            view = (await GetAsync(person)).View;
        }
        await using SettingsMachine next = new(_folder);
        await next.StartAsync();
        ISettings another = next.OpenEditor();
        Assert.IsEmpty(await ListAsync(another));
        await AskAsync(next.OpenAsker(), Zone("Oslo"));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => another.AllowAsync(1, view, CreateId()));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => another.RefuseAsync(1, view));
        Assert.HasCount(1, await ListAsync(another));
    }

    [TestMethod]
    public async Task UnpairedPc_LosesItsQuestion_AndItsConnections()
    {
        await using SettingsMachine machine = new(_folder);
        (_, ISettings person) = await StartAsync(machine);
        JsonRpcConnection connection = machine.ConnectPc(Pc('a', "desk"));
        ISettings desk = connection.GetClient<ISettings>(), laptop = machine.ConnectPc(Pc('b', "laptop")).GetClient<ISettings>();
        await AskAsync(desk, Zone("Paris"));
        await AskAsync(laptop, Zone("Oslo"));
        Assert.HasCount(2, await ListAsync(person));

        // Losing a connection is not the same as losing the right to ask.
        await machine.ConnectPc(Pc('a', "desk")).CloseAsync();
        Assert.HasCount(2, await ListAsync(person));
        await machine.RemovePcAsync(Pc('a', "desk"));
        Assert.AreEqual("laptop", (await ListAsync(person)).Single().For);
        await connection.Completion.WaitAsync(ManagerHarness.Timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Assert.IsTrue(connection.Completion.IsCompleted);

        // During the check
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        string view = (await ReadAsync(person)).View;
        Task<SettingProblem[]> asked = await machine.Harness.RunAsync(_ => machine.Settings.ProposeAsync(new SettingsRequest(CreateId(), Clock, view, [Zone("Paris")]), new SettingsCaller("melody.devlink", new string('c', 64), "tablet"), CancellationToken.None));
        Assert.IsFalse(asked.IsCompleted);
        await machine.RemovePcAsync(Pc('c', "tablet"));
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => asked);
        Assert.HasCount(1, await ListAsync(person));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnpairingDuringValidation_WithdrawsTheAnswerOrChange(bool isAnswer)
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string view = (await ReadAsync(person)).View;
        if (isAnswer) await AskAsync(asker, Zone("Paris"));
        var pc = new SettingsCaller("melody.devlink", new string('b', 64), "laptop");
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        string id = CreateId();
        Task checking = await machine.Harness.RunAsync(_ => isAnswer
            ? machine.Settings.AllowAsync(1, view, id, pc, CancellationToken.None)
            : machine.Settings.ChangeAsync(new(id, Clock, view, [Zone("Paris")]), pc, CancellationToken.None));
        Assert.IsFalse(checking.IsCompleted);
        await machine.RemovePcAsync(Pc('b', "laptop"));
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => checking);
        Assert.AreEqual(isAnswer ? 1 : 0, (await ListAsync(person)).Length);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    public async Task UnpairingDuringATrial_DoesNotWithdrawAnAcceptedAnswer()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        (ISettings asker, _) = await StartAsync(machine);
        ISettings pc = machine.ConnectPc(Pc('b', "desk")).GetClient<ISettings>();
        string asked = await AskAsync(asker, Zone("Paris"));
        string id = await AllowAsync(pc, await GetAsync(pc));
        await UntilAsync(pc, id, "watching");
        await machine.RemovePcAsync(Pc('b', "desk"));
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(asker, asked, "confirming");
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => machine.OpenEditor().ConfirmAsync(id));
        await machine.Harness.AdvanceAsync(57);
        Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(asker, asked)).Result);
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    [TestMethod]
    public async Task ARemovedGrantCannotReturnDuringTheCheck()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string view = (await ReadAsync(person)).View;
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        string id = CreateId();
        Task checking = asker.ProposeAsync(new(id, Clock, view, [Zone("Paris")]));
        await UntilAsync(asker, id, "checking");
        await machine.GrantAsync("sample.asker", null);
        await machine.GrantAsync("sample.asker", "read", "propose");
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => checking);
        Assert.IsEmpty(await ListAsync(person));
    }

    [TestMethod]
    public async Task AQuestionListDoesNotWaitForALateTimer()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string id = await AskAsync(asker, Zone("Paris"));
        machine.Harness.Time.DelayTimers(SettingsManager.QuestionTime);
        Assert.IsEmpty(await ListAsync(person));
        await AssertEndedAsync(machine, asker, id, person);
    }

    [TestMethod]
    public async Task ARejectionAfterExpiryDoesNotReplaceTheExpiry()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        await machine.Harness.AdvanceAsync(599);
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        string id = CreateId();
        Task allowing = person.AllowAsync(1, question.View, id);
        await UntilAsync(person, id, "checking");
        await machine.Harness.AdvanceAsync(1);
        await machine.Harness.RunAsync(_ => answer.SetResult([new("zone", "Too late.")]));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => allowing);
        Assert.Contains("10 minutes", (await AssertEndedAsync(machine, asker, asked, person))!);
    }

    [TestMethod]
    public async Task ResetOfAmbiguousKeys_ShowsEverythingThatWouldBeLost()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"cards":{"52-54-00-12-34-56":{"address":"10.0.0.1/8"},"52:54:00:12:34:56":{"address":"10.0.0.2/8"}}}""");
        await machine.StartAsync();
        await AskAsync(machine.OpenAsker(), new SettingEdit("cards", SettingEditKind.Reset));
        SettingsQuestion question = await GetAsync(machine.OpenEditor());
        string removed = string.Join(' ', question.Changes.Select(static change => change.OverrideBefore));
        Assert.Contains("10.0.0.1/8", removed);
        Assert.Contains("10.0.0.2/8", removed);
    }

    [TestMethod]
    public async Task AQuestionAboutTheGroupOnTrial_IsRefused()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string id = await BeginAsync(person, Zone("Paris"));
        await UntilAsync(person, id, "watching");
        await RefusedAsync(SettingsErrorCodes.Busy, () => AskAsync(asker, Zone("Oslo")));
        Assert.IsEmpty(await ListAsync(person));
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(person, id);
        await AskAsync(asker, Zone("Oslo"));
    }

    [TestMethod]
    public async Task AnAnswerWithoutAViewCannotReferToAnEarlierQuestion()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        await AskAsync(asker, Zone("Paris"));
        var client = new SettingsCaller("sample.editor");
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => machine.Harness.RunAsync(_ => machine.Settings.Refuse(1, null!, client)));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => machine.RunAsync(settings => settings.AllowAsync(1, null!, CreateId(), client, CancellationToken.None)));
        Assert.HasCount(1, await ListAsync(person));
    }

    [TestMethod]
    public async Task AnOldConnectionDoesNotKeepAChangeGrant()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris"));
        SettingsQuestion question = await GetAsync(person);
        await machine.GrantAsync("sample.editor", "read");
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => person.RefuseAsync(1, question.View));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => BeginAsync(person, Zone("Oslo")));
        ISettings another = machine.OpenEditor("sample.other");
        string id = await AllowAsync(another, question);
        await UntilAsync(another, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(another, id, "confirming");
        await machine.GrantAsync("sample.other", "read");
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => another.ConfirmAsync(id));
        await machine.Harness.AdvanceAsync(57);
        Assert.AreEqual(SettingsResult.Undone, (await UntilAsync(asker, asked)).Result);
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    [TestMethod]
    public async Task Questions_HaveLimits()
    {
        await using SettingsMachine machine = new(_folder);
        (_, ISettings person) = await StartAsync(machine);
        var answer = new TaskCompletionSource<SettingProblem[]>();
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        process.OnCheckSettings = (_, _) => answer.Task;
        string view = (await ReadAsync(person)).View;
        Task<SettingProblem[]> Ask(char pc) => machine.Settings.ProposeAsync(new SettingsRequest(CreateId(), Clock, view, [Zone("Paris")]), new SettingsCaller("melody.devlink", new string(pc, 64), "desk"), CancellationToken.None);

        // Also while the service still checks the first one
        Task<SettingProblem[]> first = await machine.Harness.RunAsync(_ => Ask('0'));
        await RefusedAsync(JsonRpcErrorCodes.Exhausted, async () => await await machine.Harness.RunAsync(_ => Ask('0')));
        await RefusedAsync(SettingsErrorCodes.Busy, async () => await await machine.Harness.RunAsync(_ => Ask('1')));
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        Assert.IsEmpty(await first);
        process.OnCheckSettings = static (_, _) => Task.FromResult<SettingProblem[]>([]);
        foreach (char pc in "123456789abcdef") Assert.IsEmpty(await await machine.Harness.RunAsync(_ => Ask(pc)));
        ISettings asker = machine.OpenAsker();
        await RefusedAsync(JsonRpcErrorCodes.Exhausted, () => AskAsync(asker, Zone("Paris")));
        SettingsProposal[] all = await ListAsync(person);
        CollectionAssert.AreEqual(Enumerable.Range(1, SettingsManager.MaxQuestions).ToArray(), all.Select(static proposal => proposal.Number).ToArray());

        await person.RefuseAsync(5, view).WaitAsync(ManagerHarness.Timeout);
        await AskAsync(asker, Zone("Paris"));
        Assert.AreEqual(17, (await ListAsync(person))[^1].Number);
    }

    [TestMethod]
    public async Task Request_IsJoined_ButNotWithAChange()
    {
        await using SettingsMachine machine = new(_folder);
        (_, ISettings person) = await StartAsync(machine);
        ISettings asker = machine.Open("sample.all", "read", "propose", "change");
        var request = new SettingsRequest(CreateId(), Clock, (await ReadAsync(asker)).View, [Zone("Paris")]);
        Assert.IsEmpty(await asker.ProposeAsync(request));
        Assert.IsEmpty(await asker.ProposeAsync(request));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => asker.ChangeAsync(request));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => asker.ProposeAsync(request with { Edits = [Zone("Oslo")] }));
        Assert.HasCount(1, await ListAsync(person));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    /// <summary>What is wrong with a request is said before anybody is asked.</summary>
    [TestMethod]
    public async Task WrongRequest_AsksNobody()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "Oslo" }""", hasDisplay: false, commandLine: [new BootSetting(Clock, "place", "here")], risk: SettingRisk.LosesConnection);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string view = (await ReadAsync(asker)).View;
        async Task<string> GetProblemAsync(params SettingEdit[] edits) => (await asker.ProposeAsync(new SettingsRequest(CreateId(), Clock, view, edits))).Single().Text;
        Assert.Contains("nothing", await GetProblemAsync(Zone("Rome")));
        Assert.IsNotEmpty(await GetProblemAsync(new SettingEdit("nothing", SettingEditKind.Reset)));
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => asker.ProposeAsync(new SettingsRequest(CreateId(), Clock, "old", [Zone("Paris")])));
        await RefusedAsync(SettingsErrorCodes.Hidden, () => AskAsync(asker, new SettingEdit("place", SettingEditKind.Set, "\"there\"")));
        machine.Check = static (_, _) => [new SettingProblem("zone", "No.")];
        Assert.AreEqual("No.", await GetProblemAsync(Zone("Paris")));
        machine.Check = static (_, _) => [];
        await machine.StopAsync();
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => AskAsync(asker, Zone("Paris")));
        Assert.IsEmpty(await ListAsync(person));

        // Nothing of it counts against the limit.
        await machine.StartAsync();
        await AskAsync(asker, Zone("Paris"));
    }

    [TestMethod]
    public async Task EachMethod_NeedsItsPermissions()
    {
        await using SettingsMachine machine = new(_folder);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        string asked = await AskAsync(asker, Zone("Paris"));
        string view = (await ReadAsync(asker)).View;
        SettingsQuestion question = await GetAsync(person);
        var request = new SettingsRequest(CreateId(), Clock, view, [Zone("Paris")]);
        foreach (ISettings blind in new[] { machine.Open("sample.asker", "propose"), machine.Open("sample.asker", "propose", "change"), machine.Open("sample.asker", "read") })
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => blind.ProposeAsync(request));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => person.ProposeUndoAsync(new UndoRequest(CreateId(), Clock, view, 0)));
        foreach (ISettings other in new[] { asker, machine.Open("sample.other", "change"), machine.Open("sample.other", "read") })
        {
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => ListAsync(other));
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => other.GetProposalAsync(1));
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => other.AllowAsync(1, question.View, CreateId()));
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => other.RefuseAsync(1, question.View));
        }

        // The status can show a value too, and it needs what the request needed.
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => UntilAsync(machine.Open("sample.asker", "propose"), asked));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => UntilAsync(machine.Open("sample.asker", "read", "change"), asked));
        await UntilAsync(asker, asked, "asking");
    }

    /// <summary>Not even the way back is open to a program when a group can make the machine less safe.</summary>
    [TestMethod]
    public async Task Undo_NeedsAPersonToo_AndKeepsWhatWasShown()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.WeakensSecurity);
        (ISettings asker, ISettings person) = await StartAsync(machine);
        await RefusedAsync(SettingsErrorCodes.NeedsPerson, () => BeginAsync(person, Zone("Paris")));
        await AskAsync(asker, Zone("Paris"));
        string id = await AllowAsync(person, await GetAsync(person));
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(person, id);

        string view = (await ReadAsync(person)).View;
        await RefusedAsync(SettingsErrorCodes.NeedsPerson, () => person.UndoAsync(new UndoRequest(CreateId(), Clock, view, 1)));
        string asked = CreateId();
        Assert.IsEmpty(await asker.ProposeUndoAsync(new UndoRequest(asked, Clock, view, 1, "It was better")));
        SettingsQuestion question = await GetAsync(person);
        Assert.AreEqual(("\"Paris\"", "\"Rome\"", "set"), (question.Changes.Single().OverrideBefore, question.Changes.Single().OverrideAfter, question.Changes.Single().Action));

        // The person allows the values and not the number, so the file does not matter any more.
        foreach (string file in Directory.GetFiles(Path.Combine(machine.Root, Clock, "earlier"))) File.Delete(file);
        id = await AllowAsync(person, question);
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(3, (await machine.EndAsync(person, id)).Revision);
        Assert.AreEqual((3, Rome), machine.ReadFile());
    }

    private static async Task<SettingsRevision[]> ReadHistoryAsync(ISettings client)
    {
        var revisions = new List<SettingsRevision>();
        await foreach (SettingsRevision revision in client.GetHistoryAsync(Clock).WithTimeout()) revisions.Add(revision);
        return [.. revisions];
    }
}
